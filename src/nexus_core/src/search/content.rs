//! Search inside files: a word index of the folders the user chose (documents, notes, code, PDFs and, with
//! on-device OCR, pictures and scans).
//!
//! The index is built here, not with Tantivy: Tantivy pulls in C code that breaks the 32-bit and ARM64 builds.
//! Each word keeps the documents it is in with how often, and where in them (word positions), so an update only
//! reads files that changed and an "exact phrase" is checked in the index, without reading the files (plan E6).
//! Results are ranked with BM25, with a bonus when the file name matches too.
//!
//! The text of PDFs and OCR'd files is stored in the index, compressed, for previews: reading it again is slow, and
//! the PDF reader can write to the console, which the MCP server uses for its protocol. Other files are read again
//! (never recalling an online-only cloud file) for the preview of a result.

use crate::search::extract::{self, Kind};
use crate::search::name_index::{self, Query};
use crate::{NexusError, Result};
use rayon::prelude::*;
use std::collections::{HashMap, HashSet};
use std::io::{BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Instant, UNIX_EPOCH};

const MAGIC: &[u8; 8] = b"WFSCONT1";
const VERSION: u32 = 5;
/// Files of this version have no word positions. They still load: their phrases are checked against the text of
/// the files until the next update adds the positions (see [`ContentIndex::needs_upgrade`]).
pub(crate) const VERSION_PACKED: u32 = 4;
/// Files of this version keep each document's words with the document; they still load (plan B14).
const VERSION_DOC_TERMS: u32 = 3;
/// What the self-check says about an index made before word positions were kept.
pub const UPGRADE_NOTE: &str =
    "made by an earlier version without word positions; its next update adds them (until \
then exact phrases are checked by reading the files)";
/// Ends every saved file, followed by the xxh3 of all bytes before it (2.0, plan B8). Files saved before it have
/// no footer and still load.
const FOOTER: &[u8; 8] = b"WFSCEND1";
/// Start of every message about a damaged content index file (see [`is_damage`]).
const DAMAGED: &str = "the content index file is damaged";
/// Bytes of a PDF's or picture's text kept (compressed) for previews and "exact phrase" checks.
pub const STORED_TEXT: usize = 8 << 20;
/// Distinct words kept per document (a word list or a dump has no more useful ones).
const MAX_TERMS_PER_DOC: usize = 200_000;
/// Word positions are kept for documents of up to this many words (about 1.5 MB of text, and never more distinct
/// words than [`MAX_TERMS_PER_DOC`]); an exact phrase in a longer one is checked against its text.
const MAX_POSITIONS: u32 = MAX_TERMS_PER_DOC as u32;
const MIN_WORD: usize = 2;
const MAX_WORD: usize = 40;
/// A modification time that could not be read.
pub const NO_TIME: i64 = i64::MIN;

const ATTR_HIDDEN: u32 = 0x2;
const ATTR_SYSTEM: u32 = 0x4;
const ATTR_OFFLINE: u32 = 0x1000;
const ATTR_RECALL_ON_OPEN: u32 = 0x40000;
const ATTR_RECALL_ON_DATA_ACCESS: u32 = 0x400000;
const ONLINE_ONLY: u32 = ATTR_OFFLINE | ATTR_RECALL_ON_OPEN | ATTR_RECALL_ON_DATA_ACCESS;

/// Folder names never entered: tools' caches, version control, system folders and app data.
const SKIP_FOLDERS: &[&str] = &[
    "node_modules",
    "__pycache__",
    "appdata",
    "$recycle.bin",
    "system volume information",
    "windows",
    "program files",
    "program files (x86)",
    "programdata",
    "bin",
    "obj",
    "target",
];

/// Calls `f` for each run of letters and digits, lower-cased, with its length in characters.
fn tokens(text: &str, mut f: impl FnMut(&str, usize)) {
    let mut buf = String::new();
    let mut chars = 0usize;
    for ch in text.chars() {
        if ch.is_alphanumeric() {
            for l in ch.to_lowercase() {
                buf.push(l);
            }
            chars += 1;
        } else if chars > 0 {
            f(&buf, chars);
            buf.clear();
            chars = 0;
        }
    }
    if chars > 0 {
        f(&buf, chars);
    }
}

/// Splits text into the lower-case words that are indexed: 2 to 40 letters or digits.
pub fn words(text: &str, mut f: impl FnMut(&str)) {
    tokens(text, |w, n| {
        if (MIN_WORD..=MAX_WORD).contains(&n) {
            f(w)
        }
    });
}

/// How the last read of a file went.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ReadState {
    #[default]
    Read,
    /// Failed for a reason that may pass (locked, I/O error): read again at the next build.
    Retry,
    /// Failed for a reason in the file itself (encrypted, damaged): read again only when the file changes.
    Failed,
    /// Partly read (OCR stopped at a page that could not be read): its text is used, and it is read again at the
    /// next build to finish it.
    Partial,
}

impl ReadState {
    fn to_u8(self) -> u8 {
        match self {
            ReadState::Read => 0,
            ReadState::Retry => 1,
            ReadState::Failed => 2,
            ReadState::Partial => 3,
        }
    }

    fn from_u8(v: u8) -> ReadState {
        match v {
            1 => ReadState::Retry,
            2 => ReadState::Failed,
            3 => ReadState::Partial,
            _ => ReadState::Read,
        }
    }
}

/// One indexed file.
#[derive(Debug, Clone, Default)]
pub struct Doc {
    pub path: String,
    pub size: u64,
    /// Nanoseconds since 1970 (negative before), or [`NO_TIME`].
    pub modified_ns: i64,
    pub kind: u8,
    pub state: ReadState,
    /// Words in the file (all of them, not distinct).
    pub words: u32,
    /// Why the file has no text, or how it was read ("read with OCR").
    pub note: Option<String>,
    /// Stored text of PDFs and pictures, deflate-compressed.
    pub text_z: Option<Vec<u8>>,
    /// The positions of its words are in the index (exact phrases are checked there, not in its text). False for a
    /// document of more than [`MAX_POSITIONS`] words and for one from an index made before positions were kept.
    pub positions: bool,
}

impl Doc {
    pub fn kind(&self) -> Kind {
        Kind::from_u8(self.kind)
    }

    pub fn name(&self) -> &str {
        self.path.rsplit(['\\', '/']).next().unwrap_or(&self.path)
    }

    /// Unix seconds of the last change, or None when unknown.
    pub fn modified(&self) -> Option<i64> {
        (self.modified_ns != NO_TIME).then(|| self.modified_ns.div_euclid(1_000_000_000))
    }

    /// The stored text (PDFs and pictures).
    pub fn text(&self) -> Option<String> {
        self.text_z.as_deref().and_then(inflate)
    }

    /// Its word positions are missing only because an earlier version made the index: an update adds them.
    fn needs_positions(&self) -> bool {
        !self.positions && self.words > 0 && self.words <= MAX_POSITIONS
    }
}

fn deflate(text: &str) -> Vec<u8> {
    let mut e = flate2::write::DeflateEncoder::new(Vec::new(), flate2::Compression::fast());
    let _ = e.write_all(text.as_bytes());
    e.finish().unwrap_or_default()
}

fn inflate(data: &[u8]) -> Option<String> {
    let mut out = Vec::new();
    flate2::read::DeflateDecoder::new(data)
        .take(STORED_TEXT as u64 + 4)
        .read_to_end(&mut out)
        .ok()?;
    String::from_utf8(out).ok()
}

#[derive(Default)]
pub struct ContentIndex {
    /// The folders as the user listed them.
    pub folders: Vec<String>,
    /// Each folder's real path (long names, real case, alias resolved) when it was last reached.
    pub roots: Vec<String>,
    pub ocr: bool,
    /// Unix seconds of the last build.
    pub built: i64,
    pub docs: Vec<Doc>,
    /// Sorted words; a word's id is its position.
    pub vocab: Vec<String>,
    /// Each word's documents, in one buffer: the word's (document number, count) pairs as variable-length numbers
    /// (the number as the gap from the previous one), from `post_at[id]` to `post_at[id + 1]`. Plan B14: kept
    /// once and packed, about a quarter of the memory of a list per document plus a list per word.
    post_data: Vec<u8>,
    post_at: Vec<u64>,
    /// How many documents contain each word.
    post_df: Vec<u32>,
    /// Each word's positions in the documents of its list that keep them ([`Doc::positions`]), in list order: for
    /// each such document, as many positions as its count, as variable-length gaps from the previous one (the first
    /// from 0), from `pos_at[id]` to `pos_at[id + 1]`. A position counts every run of letters and digits, one-letter
    /// words too, so the words of a phrase are at consecutive positions.
    pos_data: Vec<u8>,
    pos_at: Vec<u64>,
    avg_words: f64,
}

/// Collects word-to-documents lists while documents are added in order; `finish` packs them into one buffer.
struct PostingsBuilder {
    lists: Vec<Vec<u8>>,
    positions: Vec<Vec<u8>>,
    last: Vec<u32>,
    df: Vec<u32>,
}

/// Packed word lists: (lists, where each starts, documents per word, positions, where each word's start).
type Packed = (Vec<u8>, Vec<u64>, Vec<u32>, Vec<u8>, Vec<u64>);

impl PostingsBuilder {
    fn new(words: usize) -> Self {
        PostingsBuilder {
            lists: vec![Vec::new(); words],
            positions: vec![Vec::new(); words],
            last: vec![0; words],
            df: vec![0; words],
        }
    }

    /// Adds `doc` (never lower than the previous document added for this word) to the word's list, with the bytes
    /// of its positions (empty for a document without positions).
    fn add(&mut self, word: u32, doc: u32, count: u32, positions: &[u8]) -> bool {
        let w = word as usize;
        let Some(list) = self.lists.get_mut(w) else {
            return false;
        };
        let gap = if self.df[w] == 0 {
            doc
        } else {
            doc - self.last[w]
        };
        push_uv(list, gap as u64);
        push_uv(list, count as u64);
        self.positions[w].extend_from_slice(positions);
        self.last[w] = doc;
        self.df[w] += 1;
        true
    }

    fn finish(self) -> Packed {
        let (data, at) = pack(self.lists);
        let (pos_data, pos_at) = pack(self.positions);
        (data, at, self.df, pos_data, pos_at)
    }
}

/// Lists in one buffer, and where each starts (one more: where the last ends).
fn pack(lists: Vec<Vec<u8>>) -> (Vec<u8>, Vec<u64>) {
    let total: usize = lists.iter().map(Vec::len).sum();
    let mut data = Vec::with_capacity(total);
    let mut at = Vec::with_capacity(lists.len() + 1);
    at.push(0);
    for list in lists {
        data.extend_from_slice(&list);
        at.push(data.len() as u64);
    }
    (data, at)
}

fn push_uv(out: &mut Vec<u8>, mut v: u64) {
    loop {
        let b = (v & 0x7F) as u8;
        v >>= 7;
        if v == 0 {
            out.push(b);
            return;
        }
        out.push(b | 0x80);
    }
}

/// The (document number, count) pairs of one packed list.
struct Postings<'a> {
    r: Reader<'a>,
    doc: u32,
    first: bool,
}

impl Iterator for Postings<'_> {
    type Item = (u32, u32);

    fn next(&mut self) -> Option<(u32, u32)> {
        let gap = self.r.uv()? as u32;
        let count = self.r.uv()? as u32;
        self.doc = if self.first { gap } else { self.doc + gap };
        self.first = false;
        Some((self.doc, count))
    }
}

/// Progress and cancellation of a build, shared with the caller.
#[derive(Default)]
pub struct BuildControl {
    pub cancel: AtomicBool,
    /// Files found so far, then files to read.
    pub total: AtomicU64,
    /// Files read (or reused) so far.
    pub done: AtomicU64,
    /// 0 = finding files, 1 = reading them, 2 = saving.
    pub phase: AtomicU64,
}

#[derive(Debug, Clone, Default, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BuildReport {
    pub files: u64,
    /// Files read now (new or changed).
    pub read: u64,
    /// Unchanged files whose words were kept.
    pub reused: u64,
    /// Files that were in the index and are gone.
    pub removed: u64,
    /// Files that could not be read (encrypted, damaged, no OCR language).
    pub failed: u64,
    /// Of `failed`: pictures and scans not read because Windows has no OCR language for the user (plan S4), so
    /// the app can say why instead of "could not be read". Read again at each build until a language is added.
    pub no_ocr_language: u64,
    /// Online-only cloud files (OneDrive and others), not downloaded.
    pub online_only: u64,
    /// Files over the size read for their kind (`Kind::max_size`), left out (plan B9: limits say so).
    pub too_large: u64,
    /// Files read with OCR in this build.
    pub ocr_read: u64,
    /// Files kept as they were because their folder could not be read this time.
    pub kept_unreadable: u64,
    /// Unchanged files of an index made by an earlier version that were given their word positions (read again,
    /// or for PDFs and pictures taken from their stored text), so exact phrases are checked in the index. Files
    /// read again are counted in `read` too.
    pub upgraded: u64,
    pub words: u64,
    pub seconds: f64,
    /// A few "path: reason" lines for files that could not be read.
    pub problems: Vec<String>,
}

pub struct BuildOptions {
    pub folders: Vec<String>,
    pub ocr: bool,
    /// The OCR language picked in the app ("de-DE"); None for Windows' default (the user's languages). Pictures
    /// and scans read with OCR in another language are read again.
    pub ocr_language: Option<String>,
}

/// A search result.
#[derive(Debug, Clone, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ContentHit {
    pub path: String,
    pub name: String,
    pub size: u64,
    /// Unix seconds (negative before 1970), or null when unknown.
    pub modified: Option<i64>,
    pub kind: &'static str,
    pub score: f64,
    /// Text around the first match, on one line.
    pub snippet: String,
    pub note: Option<String>,
    /// The page of a PDF the snippet is on (1 is the first), when the text knows its pages.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub page: Option<u32>,
}

#[derive(Debug, Clone, Default, serde::Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ContentQuery {
    pub query: String,
    /// "text", "html", "rtf", "office", "pdf", "image", "mail", "archive", "media"; empty = all.
    pub kinds: Vec<String>,
    /// Only files below this folder.
    pub folder: Option<String>,
    pub limit: usize,
}

#[derive(Debug, Clone, Default, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ContentAnswer {
    pub hits: Vec<ContentHit>,
    pub total: usize,
    /// The words searched for (for highlighting).
    pub words: Vec<String>,
}

/// A parsed query (plan D3: the same syntax as the file-name search). Words must all appear (in the file or its
/// name; the last may be a word being typed, so words of 3+ letters also match longer words); "exact phrases" must
/// appear in that order; `a OR b` needs one of them; `!word` / `NOT word` (and `!"a phrase"`) leave out files that
/// have it; `ext:`, `folder:`, `size:`, `dm:` and `regex:` filter as they do for file names.
#[derive(Debug, Default, PartialEq)]
pub struct ParsedQuery {
    /// Every word searched for (for highlighting), OR alternatives included, NOT words left out.
    pub terms: Vec<(String, bool)>,
    /// Each phrase as its words (every word, even one letter long) joined by single spaces.
    pub phrases: Vec<String>,
    /// What a file must have: each group needs one of its clauses (one clause unless `OR` joined them).
    pub groups: Vec<Vec<Clause>>,
    /// Words a file must not have (in its text or its name).
    pub not_words: Vec<String>,
    /// Phrases a file must not have.
    pub not_phrases: Vec<String>,
    /// The filters (`ext:`, `folder:`, `size:`, `dm:`, `regex:`), parsed by the file-name search; a filter it does
    /// not understand sets its `error`.
    pub filters: Query,
}

/// One thing a file can have: all of `words` and, for a quoted phrase, the phrase itself.
#[derive(Debug, Default, Clone, PartialEq)]
pub struct Clause {
    pub words: Vec<(String, bool)>,
    pub phrase: Option<String>,
}

impl ParsedQuery {
    /// Whether nothing is searched for (filters and NOT words alone find nothing inside files).
    pub fn is_empty(&self) -> bool {
        self.groups.is_empty()
    }
}

/// Splits a query at spaces outside quotes: (text without the quotes, had quotes).
fn query_tokens(q: &str) -> Vec<(String, bool)> {
    let mut out = Vec::new();
    let mut current = String::new();
    let mut raw = String::new();
    let mut quoted = false;
    let mut push = |current: &mut String, raw: &mut String| {
        if !raw.is_empty() {
            out.push((std::mem::take(current), raw.contains('"')));
            raw.clear();
        }
    };
    for c in q.chars() {
        if c.is_whitespace() && !quoted {
            push(&mut current, &mut raw);
            continue;
        }
        raw.push(c);
        if c == '"' {
            quoted = !quoted;
        } else {
            current.push(c);
        }
    }
    push(&mut current, &mut raw);
    out
}

pub fn parse_query(q: &str) -> ParsedQuery {
    let mut out = ParsedQuery::default();
    let mut chain: Vec<Clause> = Vec::new();
    let (mut or_next, mut not_next) = (false, false);
    for (raw, quoted) in query_tokens(q) {
        if raw.is_empty() {
            continue;
        }
        if !quoted && (raw == "OR" || raw == "|" || raw == "||") {
            or_next = !chain.is_empty();
            continue;
        }
        if !quoted && raw == "NOT" {
            not_next = true;
            continue;
        }
        let mut negate = std::mem::take(&mut not_next);
        let mut body = raw.as_str();
        if let Some(rest) = body.strip_prefix('!').filter(|r| !r.is_empty()) {
            negate = true;
            body = rest;
        }
        // Filters, quoted or not, as in the file-name search (`"folder:C:\My Docs"`).
        let token = if negate && body.to_ascii_lowercase().starts_with("regex:") {
            format!("!{body}")
        } else {
            body.to_owned()
        };
        if name_index::apply_filter(&mut Query::default(), &token) {
            if negate && !token.starts_with('!') {
                out.filters.error = Some(format!("NOT works before a word, not before {body}"));
            } else {
                name_index::apply_filter(&mut out.filters, &token);
            }
            continue;
        }
        // The words, and the phrase when the token was quoted and has two or more words.
        let mut all = Vec::new();
        tokens(body, |w, _| all.push(w.to_owned()));
        let phrase = (quoted && all.len() > 1).then(|| all.join(" "));
        let mut words: Vec<(String, bool)> = Vec::new();
        self::words(body, |w| {
            if !words.iter().any(|(t, _)| t == w) {
                words.push((w.to_owned(), !quoted && w.chars().count() >= 3));
            }
        });
        if negate {
            match phrase {
                Some(p) => out.not_phrases.push(p),
                None => out.not_words.extend(words.into_iter().map(|(w, _)| w)),
            }
            continue;
        }
        if words.is_empty() && phrase.is_none() {
            continue;
        }
        add_terms(body, !quoted, &mut out);
        if let Some(p) = &phrase {
            out.phrases.push(p.clone());
        }
        let clause = Clause { words, phrase };
        if std::mem::take(&mut or_next) {
            chain.push(clause);
        } else {
            if !chain.is_empty() {
                out.groups.push(std::mem::take(&mut chain));
            }
            chain.push(clause);
        }
    }
    if !chain.is_empty() {
        out.groups.push(chain);
    }
    out
}

fn add_terms(text: &str, prefix: bool, out: &mut ParsedQuery) {
    words(text, |w| {
        let p = prefix && w.chars().count() >= 3;
        if let Some(t) = out.terms.iter_mut().find(|(t, _)| t == w) {
            t.1 &= p; // quoted anywhere: exact
        } else {
            out.terms.push((w.to_owned(), p));
        }
    });
}

/// A folder path compared case-insensitively with `\` separators and no trailing separator.
fn folder_key(path: &str) -> String {
    path_key(path).to_lowercase()
}

/// A path with `\` separators and no trailing separator, letter case kept.
fn path_key(path: &str) -> String {
    path.replace('/', "\\").trim_end_matches('\\').to_owned()
}

/// Whether two listed folders are the same however they were typed ("C:/Docs/", "c:\docs").
pub fn same_folder(a: &str, b: &str) -> bool {
    folder_key(a) == folder_key(b)
}

/// Whether `path` is below folder `dir` (letter case kept).
fn under(path: &str, dir: &str) -> bool {
    let (p, d) = (path_key(path), path_key(dir));
    p.len() > d.len() && p.starts_with(&d) && p[d.len()..].starts_with('\\')
}

impl ContentIndex {
    pub fn doc_count(&self) -> usize {
        self.docs.len()
    }

    /// Takes the word-to-documents lists (unless they were loaded packed) and works out the average length.
    fn finish(&mut self, postings: Option<PostingsBuilder>) {
        if let Some(p) = postings {
            (
                self.post_data,
                self.post_at,
                self.post_df,
                self.pos_data,
                self.pos_at,
            ) = p.finish();
        }
        if self.pos_at.len() != self.vocab.len() + 1 {
            // Loaded from a file without positions: every word has none.
            self.pos_data = Vec::new();
            self.pos_at = vec![0; self.vocab.len() + 1];
        }
        let total: u64 = self.docs.iter().map(|d| d.words as u64).sum();
        self.avg_words = if self.docs.is_empty() {
            1.0
        } else {
            (total as f64 / self.docs.len() as f64).max(1.0)
        };
    }

    /// The documents containing word `id`, with how often each contains it, in document order.
    fn postings(&self, id: u32) -> Postings<'_> {
        let (a, b) = (
            self.post_at.get(id as usize).copied().unwrap_or(0) as usize,
            self.post_at.get(id as usize + 1).copied().unwrap_or(0) as usize,
        );
        Postings {
            r: Reader {
                b: self.post_data.get(a..b).unwrap_or(&[]),
                at: 0,
            },
            doc: 0,
            first: true,
        }
    }

    /// [`Self::postings`] with the bytes of each document's positions of the word (empty for a document without
    /// positions).
    fn positions(&self, id: u32) -> impl Iterator<Item = (u32, u32, &[u8])> + '_ {
        let (a, b) = (
            self.pos_at.get(id as usize).copied().unwrap_or(0) as usize,
            self.pos_at.get(id as usize + 1).copied().unwrap_or(0) as usize,
        );
        let mut r = Reader {
            b: self.pos_data.get(a..b).unwrap_or(&[]),
            at: 0,
        };
        self.postings(id).map(move |(d, c)| {
            let start = r.at;
            if self.docs.get(d as usize).is_some_and(|doc| doc.positions) {
                r.skip_uvs(c);
            }
            let b = r.b;
            (d, c, &b[start..r.at])
        })
    }

    /// Bytes held by the word lists and positions (for the memory report).
    pub fn postings_bytes(&self) -> usize {
        self.post_data.capacity()
            + self.post_at.capacity() * 8
            + self.post_df.capacity() * 4
            + self.pos_data.capacity()
            + self.pos_at.capacity() * 8
    }

    /// Some documents lack the word positions only because an earlier version made the index; the next update
    /// adds them ([`UPGRADE_NOTE`]).
    pub fn needs_upgrade(&self) -> bool {
        self.docs.iter().any(Doc::needs_positions)
    }

    /// For each document with `want[d]`, whether it contains `phrase` (its words joined by single spaces), as its
    /// word positions show: `Some(true)` or `Some(false)`, or `None` when they cannot tell and its text must be
    /// read (a document without positions, or a phrase with a word too short or too long to be indexed, which the
    /// positions only narrow down). Other documents get `None`.
    fn phrase_in(&self, phrase: &str, want: &[bool]) -> Vec<Option<bool>> {
        let mut out = vec![None; self.docs.len()];
        // The indexed words of the phrase: (place in the phrase, word id).
        let mut keyed: Vec<(u32, u32)> = Vec::new();
        let (mut unindexed, mut missing) = (false, false);
        for (i, t) in phrase.split(' ').enumerate() {
            let n = t.chars().count();
            // A dotted capital I lower-cases to two characters, so the length indexed may differ: not used.
            if !(MIN_WORD..=MAX_WORD).contains(&n) || t.contains('\u{307}') {
                unindexed = true;
            } else if let Ok(id) = self.vocab.binary_search_by(|v| v.as_str().cmp(t)) {
                keyed.push((i as u32, id as u32));
            } else {
                missing = true;
            }
        }
        if keyed.is_empty() && !missing {
            return out;
        }
        let mut alive: Vec<u32> = (0..self.docs.len())
            .filter(|&d| want.get(d).copied().unwrap_or(false) && self.docs[d].positions)
            .map(|d| d as u32)
            .collect();
        for &d in &alive {
            out[d as usize] = Some(false);
        }
        if missing {
            return out;
        }
        // Rarest word first, so the documents still possible shrink fast.
        keyed.sort_by_key(|&(_, id)| self.post_df[id as usize]);
        // Where the phrase can still start in each document of `alive`: `starts[at[k]..at[k + 1]]`, ascending.
        let (mut starts, mut at): (Vec<u32>, Vec<usize>) = (Vec::new(), Vec::new());
        let mut here: Vec<u32> = Vec::new();
        for (step, &(offset, id)) in keyed.iter().enumerate() {
            let (mut next_alive, mut next_starts, mut next_at) = (Vec::new(), Vec::new(), vec![0]);
            let mut k = 0;
            for (d, _, pos) in self.positions(id) {
                while k < alive.len() && alive[k] < d {
                    k += 1;
                }
                if k == alive.len() {
                    break;
                }
                if alive[k] != d {
                    continue;
                }
                here.clear();
                let mut r = Reader { b: pos, at: 0 };
                let mut p = 0u64;
                while let Some(g) = r.uv() {
                    p += g;
                    if p >= offset as u64 {
                        here.push((p - offset as u64) as u32);
                    }
                }
                let before = next_starts.len();
                if step == 0 {
                    next_starts.extend_from_slice(&here);
                } else {
                    let prev = &starts[at[k]..at[k + 1]];
                    let (mut i, mut j) = (0, 0);
                    while i < prev.len() && j < here.len() {
                        match prev[i].cmp(&here[j]) {
                            std::cmp::Ordering::Less => i += 1,
                            std::cmp::Ordering::Greater => j += 1,
                            std::cmp::Ordering::Equal => {
                                next_starts.push(prev[i]);
                                i += 1;
                                j += 1;
                            }
                        }
                    }
                }
                if next_starts.len() > before {
                    next_alive.push(d);
                    next_at.push(next_starts.len());
                }
                k += 1;
            }
            (alive, starts, at) = (next_alive, next_starts, next_at);
            if alive.is_empty() {
                break;
            }
        }
        for d in alive {
            out[d as usize] = if unindexed { None } else { Some(true) };
        }
        out
    }

    /// Word ids equal to `term` or, for a prefix term, starting with it (all of them).
    fn matching_terms(&self, term: &str, prefix: bool) -> Vec<(u32, f64)> {
        let start = self.vocab.partition_point(|v| v.as_str() < term);
        let mut out = Vec::new();
        for (i, v) in self.vocab[start..].iter().enumerate() {
            if v == term {
                out.push(((start + i) as u32, 1.0));
            } else if prefix && v.starts_with(term) {
                out.push(((start + i) as u32, 0.6));
            } else {
                break;
            }
        }
        out
    }

    /// The files containing `term` (or, for a prefix term, a word starting with it) with their scores; a file whose
    /// name contains it scores more.
    fn word_scores(&self, term: &str, prefix: bool, n: f64) -> HashMap<u32, f64> {
        let mut this: HashMap<u32, f64> = HashMap::new();
        for (id, weight) in self.matching_terms(term, prefix) {
            let df = self.post_df[id as usize] as f64;
            let idf = (1.0 + (n - df + 0.5) / (df + 0.5)).ln();
            for (d, tf) in self.postings(id) {
                let len = self.docs[d as usize].words.max(1) as f64;
                let tf = tf as f64;
                let s = weight * idf * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * len / self.avg_words));
                let e = this.entry(d).or_insert(0.0);
                if s > *e {
                    *e = s;
                }
            }
        }
        for (d, doc) in self.docs.iter().enumerate() {
            if doc.name().to_lowercase().contains(term) {
                *this.entry(d as u32).or_insert(0.0) += 2.0;
            }
        }
        this
    }

    pub fn search(&self, q: &ContentQuery) -> ContentAnswer {
        self.search_until(q, &AtomicBool::new(false))
            .unwrap_or_default()
    }

    /// [`Self::search`] that gives up (`None`) once `stop` is set. It is checked between words and before each
    /// file whose text is read, which is where a search spends its time.
    pub fn search_until(&self, q: &ContentQuery, stop: &AtomicBool) -> Option<ContentAnswer> {
        let stopped = || stop.load(Ordering::Relaxed);
        let parsed = parse_query(&q.query);
        let words_searched: Vec<String> = parsed.terms.iter().map(|(t, _)| t.clone()).collect();
        if parsed.is_empty() || self.docs.is_empty() || parsed.filters.folders_only {
            return Some(ContentAnswer {
                words: words_searched,
                ..Default::default()
            });
        }
        let n = self.docs.len() as f64;
        let kinds: Vec<&str> = q.kinds.iter().map(|k| k.as_str()).collect();
        // The folder as stored (real path: long names, real case), however it was typed ("RUNNER~1", "/").
        let folder = q
            .folder
            .as_deref()
            .map(|f| {
                canonical(Path::new(&f.replace('/', "\\")))
                    .to_string_lossy()
                    .into_owned()
            })
            .as_deref()
            .map(folder_key)
            .filter(|f| !f.is_empty());
        // `folder:` as stored too (real path), however it was typed.
        let mut filters = parsed.filters.clone();
        if let Some(dir) = filters.under.take() {
            let dir = if dir.ends_with(':') {
                format!("{dir}\\")
            } else {
                dir
            };
            let real = canonical(Path::new(&dir)).to_string_lossy().into_owned();
            filters.under = Some(folder_key(&real)).filter(|k| !k.is_empty());
        }
        let filters = &filters;
        let allowed = |d: usize| {
            let doc = &self.docs[d];
            (kinds.is_empty() || kinds.contains(&doc.kind().as_str()))
                && folder.as_ref().is_none_or(|f| {
                    let p = doc.path.replace('/', "\\").to_lowercase();
                    p.starts_with(f.as_str()) && p[f.len()..].starts_with('\\')
                })
                && filters.matches_item(&doc.path, false, doc.size, doc.modified())
        };

        // Every group must match; a group matches when one of its clauses does (all the clause's words in the file
        // or its name). Each file keeps, per group, which clauses matched: those with a phrase are checked against
        // the text below. Groups with a clause of no indexed words (a phrase such as "a b") match every file, so
        // they come last.
        let gcount = parsed.groups.len();
        let mut order: Vec<usize> = (0..gcount).collect();
        order.sort_by_key(|&g| parsed.groups[g].iter().any(|c| c.words.is_empty()));
        let mut found: Option<HashMap<u32, (f64, Vec<u64>)>> = None;
        for &g in &order {
            let group = &parsed.groups[g];
            let mut this: HashMap<u32, (f64, u64)> = HashMap::new();
            let mut every: u64 = 0;
            for (ci, clause) in group.iter().enumerate().take(64) {
                if clause.words.is_empty() {
                    every |= 1 << ci;
                    continue;
                }
                let mut matched: Option<HashMap<u32, f64>> = None;
                for (term, prefix) in &clause.words {
                    if stopped() {
                        return None;
                    }
                    let scores = self.word_scores(term, *prefix, n);
                    matched = Some(match matched {
                        None => scores,
                        Some(prev) => prev
                            .into_iter()
                            .filter_map(|(d, s)| scores.get(&d).map(|t| (d, s + t)))
                            .collect(),
                    });
                    if matched.as_ref().is_some_and(|m| m.is_empty()) {
                        break;
                    }
                }
                for (d, s) in matched.unwrap_or_default() {
                    let e = this.entry(d).or_insert((0.0, 0));
                    e.0 = e.0.max(s);
                    e.1 |= 1 << ci;
                }
            }
            let fresh = |d: u32, s: f64, m: u64| {
                let mut masks = vec![0u64; gcount];
                masks[g] = m;
                (d, (s, masks))
            };
            found = Some(match found {
                None if every != 0 => (0..self.docs.len() as u32)
                    .map(|d| {
                        let (s, m) = this.get(&d).copied().unwrap_or((0.0, 0));
                        fresh(d, s, m | every)
                    })
                    .collect(),
                None => this.into_iter().map(|(d, (s, m))| fresh(d, s, m)).collect(),
                Some(prev) => prev
                    .into_iter()
                    .filter_map(|(d, (s, mut masks))| {
                        let (t, m) = this.get(&d).copied().unwrap_or((0.0, 0));
                        let m = m | every;
                        (m != 0).then(|| {
                            masks[g] = m;
                            (d, (s + t, masks))
                        })
                    })
                    .collect(),
            });
            if found.as_ref().is_some_and(|f| f.is_empty()) {
                break;
            }
        }
        let mut found = found.unwrap_or_default();

        // NOT words: in the file (as a whole word) or in its name.
        for w in &parsed.not_words {
            for (id, _) in self.matching_terms(w, false) {
                for (d, _) in self.postings(id) {
                    found.remove(&d);
                }
            }
        }
        if !parsed.not_words.is_empty() {
            found.retain(|d, _| {
                let name = self.docs[*d as usize].name().to_lowercase();
                !parsed.not_words.iter().any(|w| name.contains(w.as_str()))
            });
        }

        let mut ranked: Vec<(u32, f64, Vec<u64>)> = found
            .into_iter()
            .filter(|(d, _)| allowed(*d as usize))
            .map(|(d, (s, m))| (d, s, m))
            .collect();
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1).then(a.0.cmp(&b.0)));
        let limit = if q.limit == 0 { 100 } else { q.limit.min(5000) };

        // Exact phrases (and NOT phrases): checked with the word positions in the index (plan E6). A file without
        // positions, or a phrase with a word too short or too long to index, is checked against the file's text, on
        // all cores (reading files is where the time goes; plan B9 measured it). Only the short preview of each
        // phrase hit is kept, never its whole text, and only for the hits that will be returned; a hit the index
        // decided gets its preview below, when it is returned.
        let clause_has = |m: u64, ci: usize| ci < 64 && (m >> ci) & 1 == 1;
        let needs_text = |masks: &[u64]| {
            !parsed.not_phrases.is_empty()
                || parsed.groups.iter().zip(masks).any(|(g, &m)| {
                    !g.iter()
                        .enumerate()
                        .any(|(ci, c)| clause_has(m, ci) && c.phrase.is_none())
                })
        };
        enum Shown<'p> {
            /// The preview, made from the text read for the phrase check.
            Ready(String, Option<u32>),
            /// Made when the hit is returned, at the first phrase that matched.
            At(Option<&'p str>),
        }
        let mut previews: HashMap<u32, Shown> = HashMap::new();
        if ranked.iter().any(|(_, _, m)| needs_text(m)) {
            let mut want = vec![false; self.docs.len()];
            for (d, _, m) in &ranked {
                want[*d as usize] |= needs_text(m);
            }
            let mut decided: HashMap<&str, Vec<Option<bool>>> = HashMap::new();
            for p in parsed
                .groups
                .iter()
                .flatten()
                .filter_map(|c| c.phrase.as_deref())
                .chain(parsed.not_phrases.iter().map(String::as_str))
            {
                if stopped() {
                    return None;
                }
                if !decided.contains_key(p) {
                    decided.insert(p, self.phrase_in(p, &want));
                }
            }
            type Checked<'p> = Option<Option<Shown<'p>>>;
            let checked: Vec<Checked> = ranked
                .par_iter()
                .map(|(d, _, masks)| {
                    if !needs_text(masks) {
                        return Some(None);
                    }
                    if stopped() {
                        return None;
                    }
                    let d = *d as usize;
                    // The text is read only when the index cannot decide a phrase.
                    let text: std::cell::OnceCell<Option<String>> = std::cell::OnceCell::new();
                    let norm: std::cell::OnceCell<Option<String>> = std::cell::OnceCell::new();
                    let has = |p: &str| match decided.get(p).and_then(|v| v[d]) {
                        Some(yes) => yes,
                        None => norm
                            .get_or_init(|| {
                                text.get_or_init(|| self.text_of(d))
                                    .as_deref()
                                    .map(normalized)
                            })
                            .as_deref()
                            .is_some_and(|n| contains_words(n, p)),
                    };
                    let mut first: Option<&str> = None;
                    for (g, &m) in parsed.groups.iter().zip(masks) {
                        let ok = g.iter().enumerate().any(|(ci, c)| {
                            clause_has(m, ci)
                                && match &c.phrase {
                                    None => true,
                                    Some(p) if has(p) => {
                                        first.get_or_insert(p.as_str());
                                        true
                                    }
                                    Some(_) => false,
                                }
                        });
                        if !ok {
                            return None;
                        }
                    }
                    if parsed.not_phrases.iter().any(|p| has(p)) {
                        return None;
                    }
                    Some(match text.into_inner() {
                        Some(t) => t.map(|t| {
                            let at = first.and_then(|p| find_phrase(&t, p));
                            let (s, page) = snippet_and_page(&t, &parsed, at);
                            Shown::Ready(s, page)
                        }),
                        None => Some(Shown::At(first)),
                    })
                })
                .collect();
            let mut kept = 0usize;
            ranked = ranked
                .into_iter()
                .zip(checked)
                .filter_map(|((d, score, masks), preview)| {
                    if let Some(p) = preview? {
                        if kept < limit {
                            kept += 1;
                            previews.insert(d, p);
                        }
                    }
                    Some((d, score, masks))
                })
                .collect();
        }

        let total = ranked.len();
        let hits: Vec<ContentHit> = ranked
            .into_iter()
            .take(limit)
            .map_while(|(d, score, _)| {
                if stopped() {
                    return None;
                }
                let doc = &self.docs[d as usize];
                let phrase = match previews.remove(&d) {
                    Some(Shown::Ready(s, page)) => Ok((s, page)),
                    Some(Shown::At(p)) => Err(p),
                    None => Err(None),
                };
                let (preview, page) = phrase.unwrap_or_else(|p| {
                    self.text_of(d as usize)
                        .map(|t| {
                            let at = p.and_then(|p| find_phrase(&t, p));
                            snippet_and_page(&t, &parsed, at)
                        })
                        .unwrap_or_default()
                });
                Some(ContentHit {
                    path: doc.path.clone(),
                    name: doc.name().to_owned(),
                    size: doc.size,
                    modified: doc.modified(),
                    kind: doc.kind().as_str(),
                    score: (score * 1000.0).round() / 1000.0,
                    snippet: preview,
                    note: doc.note.clone(),
                    page,
                })
            })
            .collect();
        if stopped() {
            return None;
        }
        Some(ContentAnswer {
            hits,
            total,
            words: words_searched,
        })
    }

    /// The text of a document for previews and phrases: stored for PDFs and pictures, read again for the rest (never
    /// running the PDF reader or OCR, and never reading a file that has become online-only, which would download it).
    /// Every place (up to `max`) where the words of `query` appear in the file at `path`, each with its page:
    /// why the file matched. `None` when the file is not in the index or cannot be read now.
    pub fn preview(&self, path: &str, query: &str, max: usize) -> Option<Preview> {
        let d = self
            .docs
            .iter()
            .position(|doc| doc.path.eq_ignore_ascii_case(path))?;
        let text = self.text_of(d)?;
        Some(places(&text, &parse_query(query), max))
    }

    /// The text of document `d` (plan D11 embeds it too): stored, or read again; None when it cannot be read now.
    pub fn text_of(&self, d: usize) -> Option<String> {
        let doc = &self.docs[d];
        if doc.text_z.is_some() {
            return doc.text();
        }
        let kind = doc.kind();
        if kind.stores_text() {
            return None;
        }
        let path = Path::new(&doc.path);
        let meta = std::fs::metadata(path).ok()?;
        if attributes(&meta) & ONLINE_ONLY != 0 {
            return None;
        }
        let opts = extract::Options {
            ocr: false,
            max_ocr_pages: 0,
            ocr_language: None,
        };
        extract::extract(path, kind, &opts).ok().map(|e| e.text)
    }

    // ----- build -----

    /// Builds (or updates) the index of `opts.folders`, reusing the words of files that have not changed since
    /// `previous` was built. Files in folders no longer listed are dropped; files in folders that could not be read
    /// this time are kept as they were.
    pub fn build(
        previous: Option<&ContentIndex>,
        opts: &BuildOptions,
        ctrl: &BuildControl,
    ) -> Result<(ContentIndex, BuildReport)> {
        let started = Instant::now();
        let mut report = BuildReport::default();
        let cancelled = || NexusError::Index("cancelled".into());

        ctrl.phase.store(0, Ordering::Relaxed);
        let mut found: Vec<Found> = Vec::new();
        let mut unreadable: Vec<String> = Vec::new();
        // Each folder's real path. A folder that cannot be reached now keeps the real path it had at the last build
        // (it may have been typed differently, or be an alias of the folder its files were found in).
        let mut roots: Vec<String> = Vec::with_capacity(opts.folders.len());
        for folder in &opts.folders {
            let root = canonical(Path::new(folder));
            if !root.is_dir() {
                let known = previous.and_then(|p| {
                    p.folders
                        .iter()
                        .zip(&p.roots)
                        .find(|(f, _)| folder_key(f) == folder_key(folder))
                        .map(|(_, r)| r.clone())
                });
                let resolved = known.unwrap_or_else(|| root.to_string_lossy().into_owned());
                unreadable.push(path_key(&resolved));
                roots.push(resolved);
                continue;
            }
            roots.push(root.to_string_lossy().into_owned());
            walk(&root, ctrl, &mut found, &mut unreadable, &mut report);
        }
        // The same file found through overlapping folders is read once. Paths keep their case (case-sensitive
        // folders can hold "Budget.txt" and "budget.txt"); the roots are canonical, so overlapping roots agree.
        let mut seen = HashSet::new();
        found.retain(|f| seen.insert(f.path.to_string_lossy().into_owned()));
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(cancelled());
        }

        let old: HashMap<&str, (usize, &Doc)> = previous
            .map(|p| {
                p.docs
                    .iter()
                    .enumerate()
                    .map(|(i, d)| (d.path.as_str(), (i, d)))
                    .collect()
            })
            .unwrap_or_default();
        let ocr_was = previous.is_some_and(|p| p.ocr);
        // The language OCR reads in this time, and the one files read before the language was noted were read in.
        let ocr_language = if opts.ocr {
            crate::search::ocr::resolve(opts.ocr_language.as_deref())
        } else {
            None
        };
        let profile_language = match (&ocr_language, &opts.ocr_language) {
            (Some(l), None) => Some(l.clone()),
            (Some(_), Some(_)) => crate::search::ocr::resolve(None),
            _ => None,
        };
        let other_language = |d: &Doc| {
            let Some(now) = ocr_language.as_deref() else {
                return false;
            };
            let Some(note) = d.note.as_deref().filter(|n| n.contains("with OCR")) else {
                return false;
            };
            extract::ocr_language_of(note).or(profile_language.as_deref()) != Some(now)
        };
        let mut reuse: Vec<(Doc, usize)> = Vec::new(); // with its number in the previous index
        let mut todo: Vec<usize> = Vec::new();
        for (i, f) in found.iter().enumerate() {
            let path = f.path.to_string_lossy();
            match old.get(path.as_ref()) {
                Some(&(at, d))
                    if d.size == f.size
                        && d.modified_ns == f.modified_ns
                        && d.kind == f.kind.to_u8()
                        && !matches!(d.state, ReadState::Retry | ReadState::Partial)
                        && !(opts.ocr && !ocr_was && needs_ocr_retry(d))
                        && !other_language(d) =>
                {
                    // From an earlier version without word positions: the file is read again to add them, unless
                    // its text is stored (PDFs and pictures: no PDF reader or OCR again).
                    if d.needs_positions() && d.text_z.is_none() {
                        report.upgraded += 1;
                        todo.push(i);
                    } else {
                        reuse.push((d.clone(), at))
                    }
                }
                _ => todo.push(i),
            }
        }
        // Files below a folder that could not be read keep their old entries: the folder may be locked or offline,
        // not deleted.
        let found_paths: HashSet<String> = found
            .iter()
            .map(|f| f.path.to_string_lossy().into_owned())
            .collect();
        if let Some(p) = previous {
            for (at, d) in p.docs.iter().enumerate() {
                if found_paths.contains(&d.path) {
                    continue;
                }
                // Compared with the letter case kept: a case-sensitive folder can hold both "Work" and "work".
                if unreadable.iter().any(|u| under(&d.path, u))
                    && roots.iter().any(|r| under(&d.path, r))
                {
                    report.kept_unreadable += 1;
                    reuse.push((d.clone(), at));
                }
            }
        }
        report.reused = reuse.len() as u64;

        ctrl.phase.store(1, Ordering::Relaxed);
        ctrl.total.store(
            (found.len() + report.kept_unreadable as usize) as u64,
            Ordering::Relaxed,
        );
        ctrl.done.store(reuse.len() as u64, Ordering::Relaxed);
        let ex_opts = extract::Options {
            ocr: opts.ocr,
            max_ocr_pages: 30,
            ocr_language,
        };
        // Each worker turns its file into word counts at once, so a build never holds all the files' text, and its
        // words into numbers from one shared list of distinct words, so a build holds each word once (plan B9:
        // 100,000 documents peaked at about 1 GB while every document kept its own copy of its words).
        let words = Interner::default();
        let read: Vec<(usize, Processed, WordIds, Vec<u8>)> = todo
            .par_iter()
            .filter_map(|&i| {
                if ctrl.cancel.load(Ordering::Relaxed) {
                    return None;
                }
                let f = &found[i];
                // A reader that panics on one file fails that file only, never the build.
                let mut p = std::panic::catch_unwind(|| process(&f.path, f.kind, &ex_opts))
                    .unwrap_or_else(|_| Processed {
                        note: Some("the reader crashed on this file".into()),
                        state: ReadState::Failed,
                        words: DocWords::NONE,
                        ..Default::default()
                    });
                let counts = words.intern(std::mem::take(&mut p.words.counts));
                let pos = std::mem::take(&mut p.words.pos);
                ctrl.done.fetch_add(1, Ordering::Relaxed);
                Some((i, p, counts, pos))
            })
            .collect();
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(cancelled());
        }

        // Every document's words as numbers in this build's list (unchanged files bring theirs from the last
        // build), then renumbered in sorted order.
        let prev_vocab = previous.map(|p| p.vocab.as_slice()).unwrap_or(&[]);
        let mut moved: Vec<Option<u32>> = vec![None; prev_vocab.len()]; // last build's number -> this build's
        let mut pending: Vec<(Doc, WordIds, Vec<u8>)> =
            Vec::with_capacity(reuse.len() + read.len());
        if let Some(p) = previous.filter(|_| !reuse.is_empty()) {
            // One pass over the previous word lists gives every reused document its words and their positions.
            let mut slot = vec![u32::MAX; p.docs.len()];
            for (i, (_, at)) in reuse.iter().enumerate() {
                slot[*at] = i as u32;
            }
            let mut counts: Vec<WordIds> = vec![Vec::new(); reuse.len()];
            let mut pos: Vec<Vec<u8>> = vec![Vec::new(); reuse.len()];
            for (t, word) in prev_vocab.iter().enumerate() {
                for (d, c, at) in p.positions(t as u32) {
                    let Some(&i) = slot.get(d as usize).filter(|&&i| i != u32::MAX) else {
                        continue;
                    };
                    let id = *moved[t].get_or_insert_with(|| words.intern_one(word));
                    counts[i as usize].push((id, c, at.len() as u32));
                    pos[i as usize].extend_from_slice(at);
                }
            }
            let mut docs: Vec<(Doc, WordIds, Vec<u8>)> = reuse
                .into_iter()
                .zip(counts.into_iter().zip(pos))
                .map(|((d, _), (c, p))| (d, c, p))
                .collect();
            // From an earlier version without word positions, with stored text: the words and their positions
            // come from that text (it is what they were counted from).
            let upgrade = |d: &Doc| d.needs_positions() && d.text_z.is_some();
            let before = docs.iter().filter(|(d, _, _)| upgrade(d)).count();
            docs.par_iter_mut()
                .filter(|(d, _, _)| upgrade(d))
                .for_each(|(d, counts, pos)| {
                    if let Some(text) = d.text() {
                        let mut w = doc_words(&text);
                        *counts = words.intern(std::mem::take(&mut w.counts));
                        *pos = w.pos;
                        d.positions = w.positions;
                    }
                });
            let after = docs.iter().filter(|(d, _, _)| upgrade(d)).count();
            report.upgraded += (before - after) as u64;
            pending.extend(docs);
        }
        for (i, p, counts, pos) in read {
            let f = &found[i];
            let doc = Doc {
                path: f.path.to_string_lossy().into_owned(),
                size: f.size,
                modified_ns: f.modified_ns,
                kind: f.kind.to_u8(),
                state: p.state,
                words: p.words.words,
                note: p.note,
                text_z: p.text_z,
                positions: p.words.positions,
            };
            // A picture whose details were read but not its text (no OCR language) counts as not read too.
            let no_language = doc
                .note
                .as_deref()
                .is_some_and(|n| n.contains(crate::search::ocr::NO_LANGUAGE));
            if matches!(doc.state, ReadState::Retry | ReadState::Failed)
                || (doc.state == ReadState::Partial && no_language)
            {
                report.failed += 1;
                if doc
                    .note
                    .as_deref()
                    .is_some_and(|n| n.contains(crate::search::ocr::NO_LANGUAGE))
                {
                    report.no_ocr_language += 1;
                }
                if report.problems.len() < 20 {
                    report.problems.push(format!(
                        "{}: {}",
                        doc.path,
                        doc.note.as_deref().unwrap_or("could not be read")
                    ));
                }
            }
            if p.ocr {
                report.ocr_read += 1;
            }
            report.read += 1;
            pending.push((doc, counts, pos));
        }
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(cancelled());
        }

        ctrl.phase.store(2, Ordering::Relaxed);
        let (vocab, renumber) = words.sorted();
        // Documents in path order, then their words into the word lists (document numbers rise as each is added).
        pending.sort_by_cached_key(|(d, _, _)| d.path.to_lowercase());
        let mut postings = PostingsBuilder::new(vocab.len());
        let mut docs = Vec::with_capacity(pending.len());
        for (n, (doc, counts, pos)) in pending.into_iter().enumerate() {
            let mut at = 0usize;
            for (id, c, len) in counts {
                let end = at + len as usize;
                postings.add(renumber[id as usize], n as u32, c, &pos[at..end]);
                at = end;
            }
            report.words += doc.words as u64;
            docs.push(doc);
        }
        drop(renumber);
        report.files = docs.len() as u64;
        let kept: HashSet<&str> = docs.iter().map(|d| d.path.as_str()).collect();
        report.removed = previous
            .map(|p| {
                p.docs
                    .iter()
                    .filter(|d| !kept.contains(d.path.as_str()))
                    .count() as u64
            })
            .unwrap_or(0);
        drop(kept);
        let mut index = ContentIndex {
            folders: opts.folders.clone(),
            roots,
            ocr: opts.ocr,
            built: chrono::Utc::now().timestamp(),
            docs,
            vocab,
            ..Default::default()
        };
        index.finish(Some(postings));
        report.seconds = (started.elapsed().as_secs_f64() * 10.0).round() / 10.0;
        Ok((index, report))
    }

    // ----- file -----

    pub fn save(&self, file: &Path) -> Result<()> {
        self.save_as(file, VERSION)
    }

    /// Saves in the given format version (tests write the older ones to check they still load).
    pub(crate) fn save_as(&self, file: &Path, version: u32) -> Result<()> {
        // The older format keeps each document's words with the document.
        let mut doc_terms: Vec<Vec<(u32, u32)>> = Vec::new();
        if version == VERSION_DOC_TERMS {
            doc_terms = vec![Vec::new(); self.docs.len()];
            for t in 0..self.vocab.len() {
                for (d, c) in self.postings(t as u32) {
                    doc_terms[d as usize].push((t as u32, c));
                }
            }
        }
        if let Some(dir) = file.parent() {
            std::fs::create_dir_all(dir)?;
        }
        let tmp = file.with_extension("tmp");
        let written = (|| -> Result<()> {
            let mut w = BufWriter::new(Summed {
                inner: std::fs::File::create(&tmp)?,
                sum: xxhash_rust::xxh3::Xxh3::new(),
            });
            w.write_all(MAGIC)?;
            w.write_all(&version.to_le_bytes())?;
            w.write_all(&self.built.to_le_bytes())?;
            w.write_all(&[self.ocr as u8])?;
            put_uv(&mut w, self.folders.len() as u64)?;
            for f in &self.folders {
                put_str(&mut w, f)?;
            }
            for i in 0..self.folders.len() {
                put_str(&mut w, self.roots.get(i).unwrap_or(&self.folders[i]))?;
            }
            put_uv(&mut w, self.vocab.len() as u64)?;
            for v in &self.vocab {
                put_str(&mut w, v)?;
            }
            put_uv(&mut w, self.docs.len() as u64)?;
            for (n, d) in self.docs.iter().enumerate() {
                put_str(&mut w, &d.path)?;
                put_uv(&mut w, d.size)?;
                w.write_all(&d.modified_ns.to_le_bytes())?;
                w.write_all(&[d.kind, d.state.to_u8()])?;
                if version == VERSION {
                    w.write_all(&[d.positions as u8])?;
                }
                put_uv(&mut w, d.words as u64)?;
                put_opt(&mut w, d.note.as_deref().map(str::as_bytes))?;
                put_opt(&mut w, d.text_z.as_deref())?;
                if let Some(terms) = doc_terms.get(n) {
                    put_uv(&mut w, terms.len() as u64)?;
                    let mut last = 0u32;
                    for &(t, c) in terms {
                        put_uv(&mut w, (t - last) as u64)?;
                        put_uv(&mut w, c as u64)?;
                        last = t;
                    }
                }
            }
            // Each word's documents, packed as they are held, then its positions.
            for id in (0..self.vocab.len()).filter(|_| version != VERSION_DOC_TERMS) {
                let (a, b) = (self.post_at[id] as usize, self.post_at[id + 1] as usize);
                put_uv(&mut w, self.post_df[id] as u64)?;
                put_uv(&mut w, (b - a) as u64)?;
                w.write_all(&self.post_data[a..b])?;
                if version == VERSION {
                    let (a, b) = (self.pos_at[id] as usize, self.pos_at[id + 1] as usize);
                    put_uv(&mut w, (b - a) as u64)?;
                    w.write_all(&self.pos_data[a..b])?;
                }
            }
            w.flush()?;
            let mut out = w.into_inner().map_err(|e| e.into_error())?;
            let sum = out.sum.digest();
            out.inner.write_all(FOOTER)?;
            out.inner.write_all(&sum.to_le_bytes())?;
            out.inner.sync_all()?;
            Ok(())
        })();
        if let Err(e) = written.and_then(|()| std::fs::rename(&tmp, file).map_err(Into::into)) {
            // A half-written file would hold what room is left on a full disk until the next start (plan S4).
            let _ = std::fs::remove_file(&tmp);
            return Err(e);
        }
        Ok(())
    }

    pub fn load(file: &Path) -> Result<ContentIndex> {
        let all = std::fs::read(file)?;
        let bad = || NexusError::Index(format!("{DAMAGED}; build it again"));
        let bytes = body(&all)?;
        let mut r = Reader { b: bytes, at: 0 };
        if r.take(8).ok_or_else(bad)? != MAGIC {
            return Err(bad());
        }
        let version = u32::from_le_bytes(r.take(4).ok_or_else(bad)?.try_into().map_err(|_| bad())?);
        if !matches!(version, VERSION | VERSION_PACKED | VERSION_DOC_TERMS) {
            return Err(NexusError::Index(
                "the content index was made by another version; build it again".into(),
            ));
        }
        let built = i64::from_le_bytes(r.take(8).ok_or_else(bad)?.try_into().map_err(|_| bad())?);
        let ocr = r.take(1).ok_or_else(bad)?[0] != 0;
        let mut index = ContentIndex {
            built,
            ocr,
            ..Default::default()
        };
        let n = r.uv().ok_or_else(bad)?;
        for _ in 0..n {
            index.folders.push(r.string().ok_or_else(bad)?);
        }
        for _ in 0..n {
            index.roots.push(r.string().ok_or_else(bad)?);
        }
        let n = r.uv().ok_or_else(bad)? as usize;
        index.vocab.reserve(n.min(bytes.len()));
        for _ in 0..n {
            index.vocab.push(r.string().ok_or_else(bad)?);
        }
        let n = r.uv().ok_or_else(bad)? as usize;
        index.docs.reserve(n.min(bytes.len()));
        let vocab_len = index.vocab.len();
        let mut postings = (version == VERSION_DOC_TERMS).then(|| PostingsBuilder::new(vocab_len));
        for d in 0..n {
            let path = r.string().ok_or_else(bad)?;
            let size = r.uv().ok_or_else(bad)?;
            let modified_ns =
                i64::from_le_bytes(r.take(8).ok_or_else(bad)?.try_into().map_err(|_| bad())?);
            let kb = r.take(2).ok_or_else(bad)?;
            let (kind, state) = (kb[0], ReadState::from_u8(kb[1]));
            // Older files have no positions: each document gets them at the next update.
            let positions = version == VERSION && r.take(1).ok_or_else(bad)?[0] != 0;
            let words = r.uv().ok_or_else(bad)? as u32;
            let note = match r.opt().ok_or_else(bad)? {
                Some(b) => Some(String::from_utf8(b).map_err(|_| bad())?),
                None => None,
            };
            let text_z = r.opt().ok_or_else(bad)?;
            if let Some(postings) = postings.as_mut() {
                let nt = r.uv().ok_or_else(bad)? as usize;
                let mut last = 0u64;
                for _ in 0..nt {
                    last += r.uv().ok_or_else(bad)?;
                    let c = r.uv().ok_or_else(bad)? as u32;
                    if last as usize >= vocab_len || !postings.add(last as u32, d as u32, c, &[]) {
                        return Err(bad());
                    }
                }
            }
            index.docs.push(Doc {
                path,
                size,
                modified_ns,
                kind,
                state,
                words,
                note,
                text_z,
                positions,
            });
        }
        if version != VERSION_DOC_TERMS {
            // The word lists (and positions) as saved; each is checked (document numbers in range, as many positions
            // as each count) so damage cannot mislead a search.
            let mut data = Vec::new();
            let mut at = Vec::with_capacity(vocab_len + 1);
            let mut df = Vec::with_capacity(vocab_len);
            let mut pos_data = Vec::new();
            let mut pos_at = Vec::with_capacity(vocab_len + 1);
            at.push(0u64);
            pos_at.push(0u64);
            for _ in 0..vocab_len {
                let count = r.uv().ok_or_else(bad)?;
                let len = r.uv().ok_or_else(bad)? as usize;
                let list = r.take(len).ok_or_else(bad)?;
                let pos = if version == VERSION {
                    let len = r.uv().ok_or_else(bad)? as usize;
                    r.take(len).ok_or_else(bad)?
                } else {
                    &[]
                };
                let mut pr = Reader { b: pos, at: 0 };
                let mut seen = 0u64;
                let mut last = 0u64;
                let mut lr = Reader { b: list, at: 0 };
                while lr.at < list.len() {
                    let gap = lr.uv().ok_or_else(bad)?;
                    let c = lr.uv().ok_or_else(bad)?;
                    last = if seen == 0 { gap } else { last + gap };
                    seen += 1;
                    if last >= n as u64 {
                        return Err(bad());
                    }
                    if index.docs[last as usize].positions
                        && (c > u32::MAX as u64 || !pr.skip_uvs(c as u32))
                    {
                        return Err(bad());
                    }
                }
                if seen != count || pr.at != pos.len() {
                    return Err(bad());
                }
                data.extend_from_slice(list);
                at.push(data.len() as u64);
                df.push(count as u32);
                pos_data.extend_from_slice(pos);
                pos_at.push(pos_data.len() as u64);
            }
            data.shrink_to_fit();
            pos_data.shrink_to_fit();
            (index.post_data, index.post_at, index.post_df) = (data, at, df);
            if version == VERSION {
                (index.pos_data, index.pos_at) = (pos_data, pos_at);
            }
        }
        if r.at != bytes.len() {
            return Err(NexusError::Index(format!(
                "{DAMAGED} (unexpected data at the end)"
            )));
        }
        index.finish(postings);
        Ok(index)
    }
}

/// The saved bytes without the footer, after checking its checksum. A file without a footer (saved before 2.0)
/// is taken whole.
fn body(all: &[u8]) -> Result<&[u8]> {
    let n = all.len();
    if n >= 16 && &all[n - 16..n - 8] == FOOTER {
        let sum = xxhash_rust::xxh3::xxh3_64(&all[..n - 16]);
        if all[n - 8..] != sum.to_le_bytes() {
            return Err(NexusError::Index(format!(
                "{DAMAGED} (its checksum does not match)"
            )));
        }
        return Ok(&all[..n - 16]);
    }
    Ok(all)
}

/// The error says the file is damaged (not missing, unreadable or from another version).
pub fn is_damage(e: &NexusError) -> bool {
    matches!(e, NexusError::Index(m) if m.starts_with(DAMAGED))
}

/// The folders (and the OCR choice) named at the start of a saved index, read even when the rest is damaged, so
/// the same folders can be built again. None when not even that much can be read.
pub fn saved_folders(file: &Path) -> Option<(Vec<String>, bool)> {
    let mut head = Vec::new();
    std::fs::File::open(file)
        .ok()?
        .take(1 << 20)
        .read_to_end(&mut head)
        .ok()?;
    let mut r = Reader { b: &head, at: 0 };
    if r.take(8)? != MAGIC
        || !matches!(
            u32::from_le_bytes(r.take(4)?.try_into().ok()?),
            VERSION | VERSION_PACKED | VERSION_DOC_TERMS
        )
    {
        return None;
    }
    r.take(8)?;
    let ocr = r.take(1)?[0] != 0;
    let n = r.uv()?;
    let mut folders = Vec::new();
    for _ in 0..n.min(10_000) {
        folders.push(r.string()?);
    }
    Some((folders, ocr))
}

/// The file a save writes before it replaces the index; one left behind is from a save that never finished.
pub fn temp_file(file: &Path) -> PathBuf {
    file.with_extension("tmp")
}

/// Moves a damaged index to `<file>.damaged` (replacing an older one) and returns where it went.
pub fn set_aside(file: &Path) -> Result<PathBuf> {
    let mut to = file.as_os_str().to_owned();
    to.push(".damaged");
    let to = PathBuf::from(to);
    let _ = std::fs::remove_file(&to);
    std::fs::rename(file, &to)?;
    Ok(to)
}

/// A writer that also sums what goes through it.
struct Summed<W: Write> {
    inner: W,
    sum: xxhash_rust::xxh3::Xxh3,
}

impl<W: Write> Write for Summed<W> {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        let n = self.inner.write(buf)?;
        self.sum.update(&buf[..n]);
        Ok(n)
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.inner.flush()
    }
}

/// A file found by the folder walk.
struct Found {
    path: PathBuf,
    size: u64,
    modified_ns: i64,
    kind: Kind,
}

/// A document's words as (word number, count, bytes of its positions in the document's position buffer).
type WordIds = Vec<(u32, u32, u32)>;

/// A document's words: each distinct word with its count and the bytes of its positions, which are in `pos` in the
/// same order (each as variable-length gaps from the previous one, the first from 0).
#[derive(Default)]
struct DocWords {
    counts: Vec<(String, u32, u32)>,
    pos: Vec<u8>,
    /// Words in the document (all of them, not distinct).
    words: u32,
    /// The positions are kept (not over [`MAX_POSITIONS`] words).
    positions: bool,
}

impl DocWords {
    /// No words (a file that could not be read): nothing to check a phrase against.
    const NONE: DocWords = DocWords {
        counts: Vec::new(),
        pos: Vec::new(),
        words: 0,
        positions: true,
    };
}

/// The indexed words of `text` with their counts and positions. A position counts every run of letters and digits
/// (as [`normalized`] does for phrases), indexed or not.
fn doc_words(text: &str) -> DocWords {
    // Per word: (count, last position, positions).
    let mut map: HashMap<String, (u32, u32, Vec<u8>)> = HashMap::new();
    let (mut n, mut at) = (0u32, 0u32);
    let mut keep = true;
    tokens(text, |w, chars| {
        if (MIN_WORD..=MAX_WORD).contains(&chars) {
            n = n.saturating_add(1);
            if keep && n > MAX_POSITIONS {
                keep = false;
                for v in map.values_mut() {
                    v.2 = Vec::new();
                }
            }
            let room = map.len() < MAX_TERMS_PER_DOC;
            let e = if map.contains_key(w) {
                map.get_mut(w)
            } else if room {
                Some(map.entry(w.to_owned()).or_insert((0, 0, Vec::new())))
            } else {
                None
            };
            if let Some(e) = e {
                e.0 += 1;
                if keep {
                    push_uv(&mut e.2, (at - e.1) as u64);
                    e.1 = at;
                }
            }
        }
        at = at.saturating_add(1);
    });
    let mut pos = Vec::new();
    let counts = map
        .into_iter()
        .map(|(w, (c, _, p))| {
            pos.extend_from_slice(&p);
            (w, c, p.len() as u32)
        })
        .collect();
    DocWords {
        counts,
        pos,
        words: n,
        positions: keep,
    }
}

/// The distinct words of one build, numbered in the order they were first seen; shared by the reading workers.
#[derive(Default)]
struct Interner {
    ids: std::sync::Mutex<HashMap<String, u32>>,
}

impl Interner {
    /// One document's word counts as numbers (one lock per document).
    fn intern(&self, counts: Vec<(String, u32, u32)>) -> WordIds {
        let mut ids = self.ids.lock().unwrap_or_else(|e| e.into_inner());
        counts
            .into_iter()
            .map(|(word, c, len)| {
                let next = ids.len() as u32;
                (*ids.entry(word).or_insert(next), c, len)
            })
            .collect()
    }

    fn intern_one(&self, word: &str) -> u32 {
        let mut ids = self.ids.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(&id) = ids.get(word) {
            return id;
        }
        let next = ids.len() as u32;
        ids.insert(word.to_owned(), next);
        next
    }

    /// The words in sorted order, and for each number given out, its place in that order.
    fn sorted(self) -> (Vec<String>, Vec<u32>) {
        let mut all: Vec<(String, u32)> = self
            .ids
            .into_inner()
            .unwrap_or_else(|e| e.into_inner())
            .into_iter()
            .collect();
        all.sort_unstable_by(|a, b| a.0.cmp(&b.0));
        let mut renumber = vec![0u32; all.len()];
        let vocab = all
            .into_iter()
            .enumerate()
            .map(|(pos, (word, id))| {
                renumber[id as usize] = pos as u32;
                word
            })
            .collect();
        (vocab, renumber)
    }
}

/// One file turned into what the index keeps.
#[derive(Default)]
struct Processed {
    words: DocWords,
    note: Option<String>,
    text_z: Option<Vec<u8>>,
    state: ReadState,
    ocr: bool,
}

fn process(path: &Path, kind: Kind, opts: &extract::Options) -> Processed {
    #[cfg(test)]
    if path.to_string_lossy().contains("panic-in-reader") {
        panic!("test: reader panic");
    }
    match extract::extract(path, kind, opts) {
        Ok(e) => {
            // Stored text is cut at STORED_TEXT; its words are counted from the same text, so exact phrases and
            // words always agree.
            let text = if kind.stores_text() {
                cap_text(&e.text, STORED_TEXT)
            } else {
                e.text.as_str()
            };
            let words = doc_words(text);
            let n = words.words;
            let ocr = e.note.as_deref().is_some_and(|n| {
                n.contains("OCR") && !n.contains("failed") && !n.contains("OCR is off")
            });
            let note = if n == 0 && e.note.is_none() {
                Some("no text".to_string())
            } else {
                e.note
            };
            let text_z = kind.stores_text().then(|| deflate(text));
            // OCR that stopped at a page: keep what was read, finish it at the next build.
            let partial = note
                .as_deref()
                .is_some_and(|n| n.contains("could not be read") || n.contains("OCR failed"));
            Processed {
                words,
                note,
                text_z,
                state: if partial {
                    ReadState::Partial
                } else {
                    ReadState::Read
                },
                ocr,
            }
        }
        Err(why) => {
            let state = if permanent_failure(&why) {
                ReadState::Failed
            } else {
                ReadState::Retry
            };
            Processed {
                note: Some(why),
                state,
                words: DocWords::NONE,
                ..Default::default()
            }
        }
    }
}

/// Failures that come from the file itself, so reading it again unchanged would fail the same way.
fn permanent_failure(why: &str) -> bool {
    let w = why.to_ascii_lowercase();
    [
        "encrypted",
        "not a text file",
        "not a valid office file",
        "the pdf could not be read",
        "not a picture",
        "ocr is off",
    ]
    .iter()
    .any(|m| w.contains(m))
}

fn needs_ocr_retry(d: &Doc) -> bool {
    d.note.as_deref().is_some_and(|n| n.contains("OCR is off"))
        || (d.kind() == Kind::Pdf && d.words < 10)
}

fn cap_text(text: &str, max: usize) -> &str {
    &text[..floor_boundary(text, max)]
}

/// Text as all its words (even one letter long) joined by single spaces, for phrase checks.
fn normalized(text: &str) -> String {
    let mut out = String::with_capacity(text.len() + 2);
    out.push(' ');
    tokens(text, |w, _| {
        out.push_str(w);
        out.push(' ');
    });
    out
}

fn contains_words(norm: &str, phrase: &str) -> bool {
    norm.contains(&format!(" {phrase} "))
}

/// Byte offset where `phrase` (words joined by single spaces, lower case) starts in `text`, matching word by word as
/// [`normalized`] does.
fn find_phrase(text: &str, phrase: &str) -> Option<usize> {
    let want: Vec<&str> = phrase.split(' ').collect();
    let mut window: std::collections::VecDeque<(usize, String)> = std::collections::VecDeque::new();
    let mut buf = String::new();
    let mut start = None;
    // Adds a word; the phrase's start once the last words read are the phrase.
    let mut push = |s: usize, w: String| {
        window.push_back((s, w));
        if window.len() > want.len() {
            window.pop_front();
        }
        (window.len() == want.len() && window.iter().zip(&want).all(|(a, b)| a.1 == *b))
            .then(|| window[0].0)
    };
    // Stops at the first match (a long file was read to its end for every preview, and `places` searched it again
    // from each match).
    for (i, ch) in text.char_indices() {
        if ch.is_alphanumeric() {
            start.get_or_insert(i);
            buf.extend(ch.to_lowercase());
        } else if let Some(s) = start.take() {
            if let Some(found) = push(s, std::mem::take(&mut buf)) {
                return Some(found);
            }
        }
    }
    start.and_then(|s| push(s, buf))
}

/// What separates the pages of a PDF in its text (a form feed: not a word, read as a space).
pub const PAGE_BREAK: char = '\u{c}';
pub const PAGE_BREAK_STR: &str = "\u{c}";

/// The page `at` (a byte offset) is on, 1 for the first, when `text` knows its pages.
pub fn page_at(text: &str, at: usize) -> Option<u32> {
    text.contains(PAGE_BREAK)
        .then(|| text[..floor_boundary(text, at)].matches(PAGE_BREAK).count() as u32 + 1)
}

/// [`snippet_at`] and the page the match is on.
pub fn snippet_and_page(text: &str, q: &ParsedQuery, at: Option<usize>) -> (String, Option<u32>) {
    let at = match_at(text, q, at);
    (snippet_at(text, q, Some(at)), page_at(text, at))
}

/// One place a file matched: the text around it and its page.
#[derive(Debug, Clone, PartialEq, serde::Serialize)]
pub struct Place {
    pub text: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub page: Option<u32>,
}

/// Why a file matched: the places its words appear, and how many matches there are in all.
#[derive(Debug, Clone, Default, serde::Serialize)]
pub struct Preview {
    pub places: Vec<Place>,
    pub matches: usize,
}

/// Up to `max` places where the words or phrases of `q` appear in `text`, in reading order; matches closer than a
/// snippet apart share one place.
pub fn places(text: &str, q: &ParsedQuery, max: usize) -> Preview {
    const MOST: usize = 10_000;
    let scan = &text[..floor_boundary(text, 8 << 20)];
    let mut found: Vec<usize> = Vec::new();
    let next = |s: &str, i: usize| i + s[i..].chars().next().map_or(1, char::len_utf8);
    for p in &q.phrases {
        let mut from = 0;
        while from < scan.len() && found.len() < MOST {
            let Some(i) = find_phrase(&scan[from..], p) else {
                break;
            };
            found.push(from + i);
            from = next(scan, from + i);
        }
    }
    // Words that are part of a quoted phrase are shown where the phrase is, not on their own.
    let in_phrase = |t: &str| q.phrases.iter().any(|p| p.split(' ').any(|w| w == t));
    for (t, _) in q.terms.iter().filter(|(t, _)| !in_phrase(t)) {
        let mut from = 0;
        while from < scan.len() && found.len() < MOST {
            let Some(i) = find_word_ci(&scan[from..], t) else {
                break;
            };
            found.push(from + i);
            from = next(scan, from + i);
        }
    }
    found.sort_unstable();
    found.dedup();
    let matches = found.len();
    let mut places = Vec::new();
    let mut last: Option<usize> = None;
    for at in found {
        if places.len() >= max {
            break;
        }
        if last.is_some_and(|l| at < l + 150) {
            continue;
        }
        last = Some(at);
        places.push(Place {
            text: snippet_at(text, q, Some(at)),
            page: page_at(text, at),
        });
    }
    Preview { places, matches }
}

/// Where the snippet is centred: `at` when given, else the first place a searched word appears.
fn match_at(text: &str, q: &ParsedQuery, at: Option<usize>) -> usize {
    let scan = &text[..floor_boundary(text, 4 << 20)];
    let mut needles: Vec<&str> = q
        .phrases
        .iter()
        .map(|p| p.split(' ').next().unwrap_or(""))
        .collect();
    needles.extend(q.terms.iter().map(|(t, _)| t.as_str()));
    at.filter(|&a| text.is_char_boundary(a)).unwrap_or_else(|| {
        needles
            .iter()
            .filter(|n| !n.is_empty())
            .find_map(|n| find_word_ci(scan, n))
            .unwrap_or(0)
    })
}

/// About 200 characters around the first place a searched word (or phrase) appears, on one line.
pub fn snippet(text: &str, q: &ParsedQuery) -> String {
    snippet_at(text, q, None)
}

/// [`snippet`] around `at` (the byte offset of a verified phrase match) when given.
pub fn snippet_at(text: &str, q: &ParsedQuery, at: Option<usize>) -> String {
    let at = match_at(text, q, at);
    let start = floor_boundary(text, at.saturating_sub(70));
    // Begin at a word: just after the first whitespace character (of any width) before the match.
    let start = if start > 0 {
        text[start..at.max(start)]
            .char_indices()
            .find(|(_, c)| c.is_whitespace())
            .map(|(s, c)| start + s + c.len_utf8())
            .filter(|&s| s <= at)
            .unwrap_or(start)
    } else {
        0
    };
    let end = floor_boundary(text, (at + 160).min(text.len()));
    let mut out = String::new();
    if start > 0 {
        out.push('…');
    }
    let mut space = false;
    for ch in text[start..end].chars() {
        if ch.is_whitespace() || ch.is_control() {
            space = !out.is_empty() && !out.ends_with('…');
        } else {
            if space {
                out.push(' ');
                space = false;
            }
            out.push(ch);
        }
    }
    if end < text.len() {
        out.push('…');
    }
    out
}

fn floor_boundary(text: &str, mut i: usize) -> usize {
    if i >= text.len() {
        return text.len();
    }
    while !text.is_char_boundary(i) {
        i -= 1;
    }
    i
}

/// Byte offset of the first place `needle` (lower case) starts a word in `hay`, ignoring case; else the first
/// place it appears at all.
fn find_word_ci(hay: &str, needle: &str) -> Option<usize> {
    let mut first_any = None;
    let mut prev_alnum = false;
    for (i, c) in hay.char_indices() {
        let starts =
            c.to_lowercase().next() == needle.chars().next() && matches_at(&hay[i..], needle);
        if starts {
            if !prev_alnum {
                return Some(i);
            }
            first_any.get_or_insert(i);
        }
        prev_alnum = c.is_alphanumeric();
    }
    first_any
}

fn matches_at(hay: &str, needle: &str) -> bool {
    let mut h = hay.chars().flat_map(char::to_lowercase);
    needle.chars().all(|n| h.next() == Some(n))
}

// ----- walking folders -----

/// The folder's real path (actual letter case, no `\\?\` prefix), or the path as given when it cannot be resolved.
pub(crate) fn canonical(path: &Path) -> PathBuf {
    match std::fs::canonicalize(path) {
        Ok(p) => {
            let s = p.to_string_lossy();
            if let Some(rest) = s.strip_prefix(r"\\?\UNC\") {
                PathBuf::from(format!(r"\\{rest}"))
            } else if let Some(rest) = s.strip_prefix(r"\\?\") {
                PathBuf::from(rest)
            } else {
                p
            }
        }
        Err(_) => path.to_path_buf(),
    }
}

fn modified_ns(meta: &std::fs::Metadata) -> i64 {
    let Ok(t) = meta.modified() else {
        return NO_TIME;
    };
    match t.duration_since(UNIX_EPOCH) {
        Ok(d) => i64::try_from(d.as_nanos()).unwrap_or(i64::MAX),
        Err(e) => i64::try_from(e.duration().as_nanos())
            .map(|n| -n)
            .unwrap_or(NO_TIME + 1),
    }
}

fn walk(
    root: &Path,
    ctrl: &BuildControl,
    out: &mut Vec<Found>,
    unreadable: &mut Vec<String>,
    report: &mut BuildReport,
) {
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        if ctrl.cancel.load(Ordering::Relaxed) {
            return;
        }
        let entries = match std::fs::read_dir(&dir) {
            Ok(e) => e,
            Err(_) => {
                unreadable.push(path_key(&dir.to_string_lossy()));
                continue;
            }
        };
        for entry in entries {
            let Ok(entry) = entry else {
                unreadable.push(path_key(&dir.to_string_lossy()));
                continue;
            };
            let Ok(meta) = entry.metadata() else {
                continue;
            };
            // Links and junctions are never followed. Cloud folders (OneDrive) are reparse points too, but not links:
            // they are walked, and their online-only files are skipped below.
            if meta.file_type().is_symlink() {
                continue;
            }
            let attrs = attributes(&meta);
            let name = entry.file_name();
            let name = name.to_string_lossy();
            if meta.is_dir() {
                let lower = name.to_lowercase();
                if lower.starts_with('.')
                    || lower.starts_with('$')
                    || SKIP_FOLDERS.contains(&lower.as_str())
                    || attrs & ATTR_SYSTEM != 0
                {
                    continue;
                }
                stack.push(entry.path());
                continue;
            }
            if name.starts_with("~$")
                || name.starts_with(".~lock.")
                || attrs & (ATTR_HIDDEN | ATTR_SYSTEM) == (ATTR_HIDDEN | ATTR_SYSTEM)
            {
                continue;
            }
            let path = entry.path();
            let Some(kind) = extract::kind_of(&path) else {
                continue;
            };
            if attrs & ONLINE_ONLY != 0 {
                report.online_only += 1;
                continue;
            }
            let size = meta.len();
            if size > kind.max_size() {
                report.too_large += 1;
                continue;
            }
            if size == 0 || (kind == Kind::Image && size < 2048) {
                continue;
            }
            out.push(Found {
                path,
                size,
                modified_ns: modified_ns(&meta),
                kind,
            });
            ctrl.total.fetch_add(1, Ordering::Relaxed);
        }
    }
}

#[cfg(windows)]
pub(crate) fn attributes(meta: &std::fs::Metadata) -> u32 {
    use std::os::windows::fs::MetadataExt;
    meta.file_attributes()
}

#[cfg(not(windows))]
pub(crate) fn attributes(_meta: &std::fs::Metadata) -> u32 {
    0
}

// ----- binary format helpers -----

fn put_uv(w: &mut impl Write, mut v: u64) -> std::io::Result<()> {
    loop {
        let b = (v & 0x7F) as u8;
        v >>= 7;
        if v == 0 {
            return w.write_all(&[b]);
        }
        w.write_all(&[b | 0x80])?;
    }
}

fn put_str(w: &mut impl Write, s: &str) -> std::io::Result<()> {
    put_uv(w, s.len() as u64)?;
    w.write_all(s.as_bytes())
}

fn put_opt(w: &mut impl Write, s: Option<&[u8]>) -> std::io::Result<()> {
    match s {
        None => w.write_all(&[0]),
        Some(s) => {
            w.write_all(&[1])?;
            put_uv(w, s.len() as u64)?;
            w.write_all(s)
        }
    }
}

struct Reader<'a> {
    b: &'a [u8],
    at: usize,
}

impl<'a> Reader<'a> {
    fn take(&mut self, n: usize) -> Option<&'a [u8]> {
        let end = self.at.checked_add(n)?;
        let s = self.b.get(self.at..end)?;
        self.at = end;
        Some(s)
    }

    /// Moves past `n` variable-length numbers; false when the bytes end first.
    fn skip_uvs(&mut self, mut n: u32) -> bool {
        while n > 0 {
            let Some(&byte) = self.b.get(self.at) else {
                return false;
            };
            self.at += 1;
            if byte & 0x80 == 0 {
                n -= 1;
            }
        }
        true
    }

    fn uv(&mut self) -> Option<u64> {
        let mut v = 0u64;
        for shift in (0..64).step_by(7) {
            let b = *self.b.get(self.at)?;
            self.at += 1;
            v |= ((b & 0x7F) as u64) << shift;
            if b & 0x80 == 0 {
                return Some(v);
            }
        }
        None
    }

    fn string(&mut self) -> Option<String> {
        let n = self.uv()? as usize;
        String::from_utf8(self.take(n)?.to_vec()).ok()
    }

    fn opt(&mut self) -> Option<Option<Vec<u8>>> {
        match self.take(1)?[0] {
            0 => Some(None),
            1 => {
                let n = self.uv()? as usize;
                Some(Some(self.take(n)?.to_vec()))
            }
            _ => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn write(dir: &Path, name: &str, text: &str) -> PathBuf {
        let p = dir.join(name);
        if let Some(parent) = p.parent() {
            fs::create_dir_all(parent).unwrap();
        }
        fs::write(&p, text).unwrap();
        p
    }

    fn build(dir: &Path, prev: Option<&ContentIndex>) -> (ContentIndex, BuildReport) {
        let opts = BuildOptions {
            folders: vec![dir.to_string_lossy().into_owned()],
            ocr: false,
            ocr_language: None,
        };
        ContentIndex::build(prev, &opts, &BuildControl::default()).unwrap()
    }

    #[test]
    fn a_reader_that_panics_fails_its_file_only() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("good.txt"), "the harbour ledger").unwrap();
        fs::write(dir.path().join("panic-in-reader.txt"), "the harbour ledger").unwrap();
        let (idx, report) = build(dir.path(), None);
        assert_eq!(names(&idx, "harbour"), vec!["good.txt"]);
        assert_eq!(report.failed, 1, "{:?}", report.problems);
        // The crashed file is not read again while it is unchanged.
        let (_, again) = build(dir.path(), Some(&idx));
        assert_eq!(again.read, 0);
    }

    #[test]
    fn files_over_the_size_limit_are_counted_not_read() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("small.txt"), "the harbour ledger").unwrap();
        let big = fs::File::create(dir.path().join("huge.log")).unwrap();
        big.set_len(Kind::Text.max_size() + 1).unwrap(); // sparse: no 32 MB written
        let (idx, report) = build(dir.path(), None);
        assert_eq!(report.too_large, 1);
        assert_eq!(report.files, 1);
        assert_eq!(names(&idx, "harbour"), vec!["small.txt"]);
    }

    #[test]
    fn a_stopped_search_gives_no_answer() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("a.txt"), "the harbour ledger").unwrap();
        let (idx, _) = build(dir.path(), None);
        let q = ContentQuery {
            query: "harbour".into(),
            ..Default::default()
        };
        assert!(idx.search_until(&q, &AtomicBool::new(true)).is_none());
        assert_eq!(
            idx.search_until(&q, &AtomicBool::new(false)).unwrap().total,
            1
        );
    }

    fn names(idx: &ContentIndex, q: &str) -> Vec<String> {
        idx.search(&ContentQuery {
            query: q.into(),
            ..Default::default()
        })
        .hits
        .into_iter()
        .map(|h| h.name)
        .collect()
    }

    /// A minimal .docx: a zip with word/document.xml.
    fn docx(path: &Path, body: &str) {
        let f = fs::File::create(path).unwrap();
        let mut z = zip::ZipWriter::new(f);
        let o = zip::write::SimpleFileOptions::default();
        z.start_file("[Content_Types].xml", o).unwrap();
        z.write_all(b"<Types/>").unwrap();
        z.start_file("word/document.xml", o).unwrap();
        z.write_all(
            format!(
                "<w:document><w:body><w:p><w:r><w:t>{body}</w:t></w:r></w:p></w:body></w:document>"
            )
            .as_bytes(),
        )
        .unwrap();
        z.finish().unwrap();
    }

    /// A one-page PDF with a line of text in Helvetica.
    fn pdf(path: &Path, text: &str) {
        let content = format!("BT /F1 18 Tf 72 720 Td ({text}) Tj ET");
        let objects = [
            "<< /Type /Catalog /Pages 2 0 R >>".to_string(),
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>".to_string(),
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>".to_string(),
            format!("<< /Length {} >>\nstream\n{content}\nendstream", content.len()),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>".to_string(),
        ];
        let mut out = b"%PDF-1.4\n".to_vec();
        let mut offsets = Vec::new();
        for (i, o) in objects.iter().enumerate() {
            offsets.push(out.len());
            out.extend(format!("{} 0 obj\n{o}\nendobj\n", i + 1).as_bytes());
        }
        let xref = out.len();
        out.extend(format!("xref\n0 {}\n0000000000 65535 f \n", objects.len() + 1).as_bytes());
        for o in offsets {
            out.extend(format!("{o:010} 00000 n \n").as_bytes());
        }
        out.extend(
            format!(
                "trailer\n<< /Size {} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n",
                objects.len() + 1
            )
            .as_bytes(),
        );
        fs::write(path, out).unwrap();
    }

    #[test]
    fn words_are_split_and_lowercased() {
        let mut v = Vec::new();
        words("Hello, WORLD! a x_y Café 2026-11-30 naïve", |w| {
            v.push(w.to_owned())
        });
        assert_eq!(v, ["hello", "world", "café", "2026", "11", "30", "naïve"]);
    }

    #[test]
    fn queries_are_parsed() {
        let q = parse_query(r#"invoice "Acme Corp" to"#);
        assert_eq!(
            q.terms,
            [
                ("invoice".into(), true),
                ("acme".into(), false),
                ("corp".into(), false),
                ("to".into(), false)
            ]
        );
        assert_eq!(q.phrases, ["acme corp"]);
        assert_eq!(parse_query("\"one\"").phrases, Vec::<String>::new());
        assert!(parse_query("  ,, ").terms.is_empty());
    }

    #[test]
    fn finds_words_in_text_office_html_rtf_and_pdf_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(
            d,
            "notes.txt",
            "Remember the quarterly budget meeting with Acme Corp on Friday.",
        );
        write(d, "sub/page.html", "<html><body><p>Holiday <b>itinerary</b> for Lisbon</p><script>budget</script></body></html>");
        write(
            d,
            "letter.rtf",
            r"{\rtf1\ansi{\fonttbl{\f0 Arial;}}\f0 Dear landlord, the heating is broken.\par}",
        );
        write(d, "code.rs", "fn quarterly_report() { /* budget */ }");
        write(d, "image.exe", "budget");
        docx(
            &d.join("contract.docx"),
            "This rental agreement starts in March",
        );
        pdf(&d.join("invoice.pdf"), "Invoice 4471 total due 99 euros");

        let (idx, report) = build(d, None);
        assert_eq!(report.files, 6, "{report:?}");
        assert_eq!(report.failed, 0, "{:?}", report.problems);

        let budget = names(&idx, "budget");
        assert!(
            budget.contains(&"notes.txt".to_string())
                && budget.contains(&"code.rs".to_string())
                && budget.len() == 2,
            "{budget:?}"
        );
        assert_eq!(names(&idx, "itinerary lisbon"), ["page.html"]);
        assert_eq!(names(&idx, "landlord heating"), ["letter.rtf"]);
        assert_eq!(names(&idx, "rental agreement"), ["contract.docx"]);
        assert_eq!(names(&idx, "4471"), ["invoice.pdf"]);
        assert_eq!(names(&idx, "budget zebra"), Vec::<String>::new()); // every word must be there
        assert_eq!(names(&idx, "quarter").len(), 2); // a word being typed matches longer words

        // The PDF's text is stored (never read again at search time); a text file's is not.
        let pdf_doc = idx
            .docs
            .iter()
            .find(|d| d.path.ends_with("invoice.pdf"))
            .unwrap();
        assert!(pdf_doc.text().unwrap().contains("4471"));
        assert!(idx
            .docs
            .iter()
            .find(|d| d.path.ends_with("notes.txt"))
            .unwrap()
            .text_z
            .is_none());

        let hit = &idx
            .search(&ContentQuery {
                query: "acme".into(),
                ..Default::default()
            })
            .hits[0];
        assert!(hit.snippet.contains("Acme Corp"), "{}", hit.snippet);
        assert_eq!(hit.kind, "text");
    }

    #[test]
    fn places_list_every_match_with_its_page() {
        let filler = "x ".repeat(200);
        let text =
            format!("Invoice 1{filler}\u{c}more{filler} invoice 2 and invoice 3\u{c}{filler}");
        let q = parse_query("invoice");
        let p = places(&text, &q, 5);
        assert_eq!(p.matches, 3);
        assert_eq!(
            p.places.len(),
            2,
            "two matches close together share a place"
        );
        assert_eq!(p.places[0].page, Some(1));
        assert_eq!(p.places[1].page, Some(2));
        assert!(p.places[1].text.contains("invoice 2"), "{:?}", p.places[1]);
        assert_eq!(places(&text, &q, 1).places.len(), 1);
        let phrase = places(&text, &parse_query("\"invoice 3\""), 5);
        assert_eq!(phrase.places.len(), 1);
        assert_eq!(places("nothing", &q, 5).matches, 0);
    }

    #[test]
    fn phrases_kinds_folders_and_names() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, "a.txt", "red apple green pear");
        write(d, "b.txt", "green apple red pear");
        write(d, "deep/c.md", "red apple again");
        write(d, "apple-notes.txt", "nothing about fruit here, just pear");
        let (idx, _) = build(d, None);

        let mut both = names(&idx, "red apple");
        both.sort();
        assert_eq!(both, ["a.txt", "b.txt", "c.md"]);
        let mut exact = names(&idx, "\"red apple\"");
        exact.sort();
        assert_eq!(exact, ["a.txt", "c.md"]);

        let q = ContentQuery {
            query: "apple".into(),
            kinds: vec!["text".into()],
            folder: Some(d.join("deep").to_string_lossy().into()),
            ..Default::default()
        };
        assert_eq!(
            idx.search(&q)
                .hits
                .iter()
                .map(|h| h.name.as_str())
                .collect::<Vec<_>>(),
            ["c.md"]
        );

        // A word in the file name counts, and ranks the file higher.
        let pear = names(&idx, "apple pear");
        assert_eq!(pear[0], "apple-notes.txt");
    }

    #[test]
    fn updates_reuse_unchanged_files_and_drop_deleted_ones() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, "one.txt", "alpha");
        write(d, "two.txt", "beta");
        let (idx, r) = build(d, None);
        assert_eq!((r.read, r.reused), (2, 0));

        fs::remove_file(d.join("two.txt")).unwrap();
        write(d, "three.txt", "gamma");
        std::thread::sleep(std::time::Duration::from_millis(1100));
        write(d, "one.txt", "alpha delta");
        let (idx2, r2) = build(d, Some(&idx));
        assert_eq!((r2.read, r2.reused, r2.removed), (2, 0, 1), "{r2:?}");
        assert_eq!(names(&idx2, "delta"), ["one.txt"]);
        assert!(names(&idx2, "beta").is_empty());

        let (idx3, r3) = build(d, Some(&idx2));
        assert_eq!((r3.read, r3.reused, r3.removed), (0, 2, 0));
        assert_eq!(names(&idx3, "gamma"), ["three.txt"]);
    }

    #[test]
    #[cfg(windows)]
    fn a_failed_save_keeps_the_old_index_and_leaves_no_half_written_file() {
        use std::os::windows::fs::OpenOptionsExt;
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "x.txt", "pelican");
        let (idx, _) = build(&d, None);
        let file = dir.path().join("content-index.bin");
        idx.save(&file).unwrap();
        let before = std::fs::read(&file).unwrap();
        {
            // Held open without sharing: the new file cannot be moved into place, as when the disk is full.
            let _held = std::fs::OpenOptions::new()
                .read(true)
                .share_mode(0)
                .open(&file)
                .unwrap();
            assert!(idx.save(&file).is_err());
        }
        assert!(
            !file.with_extension("tmp").exists(),
            "half-written file left"
        );
        assert_eq!(
            std::fs::read(&file).unwrap(),
            before,
            "the old index is kept"
        );
    }

    #[test]
    fn saved_and_loaded_indexes_answer_the_same() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "x.txt", "Zürich weather report for Tuesday");
        pdf(&d.join("y.pdf"), "Tuesday shipment");
        let (idx, _) = build(&d, None);
        let file = dir.path().join("content-index.bin");
        idx.save(&file).unwrap();
        let back = ContentIndex::load(&file).unwrap();
        assert_eq!(back.docs.len(), 2);
        assert_eq!(back.folders, idx.folders);
        assert_eq!(names(&back, "tuesday").len(), 2);
        assert_eq!(names(&back, "zürich"), ["x.txt"]);
        assert_eq!(names(&back, "ZURICH"), Vec::<String>::new()); // accents are kept

        let mut bytes = fs::read(&file).unwrap();
        bytes.truncate(bytes.len() - 3);
        fs::write(&file, &bytes).unwrap();
        assert!(ContentIndex::load(&file).is_err());
        fs::write(&file, b"nonsense").unwrap();
        assert!(ContentIndex::load(&file).is_err());
    }

    #[test]
    fn an_index_saved_by_the_previous_version_still_loads_and_updates() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "a.txt", "quarterly budget for the harbour office");
        write(&d, "b.txt", "harbour pilots and the budget meeting");
        write(&d, "c.md", "nothing related here at all");
        let (idx, _) = build(&d, None);
        let file = dir.path().join("content-index.bin");
        idx.save_as(&file, VERSION_DOC_TERMS).unwrap();
        let old = ContentIndex::load(&file).unwrap();
        for q in [
            "harbour",
            "budget harbour",
            "nothing",
            "\"harbour pilots\"",
            "zzz",
        ] {
            assert_eq!(names(&old, q), names(&idx, q), "{q}");
        }
        assert_eq!(old.post_data, idx.post_data);
        assert_eq!(old.post_df, idx.post_df);

        // An update from it reads the unchanged files again for their word positions, and saves the current format.
        write(&d, "d.txt", "a new harbour note");
        let (next, r) = build(&d, Some(&old));
        assert_eq!((r.read, r.reused, r.upgraded), (4, 0, 3), "{r:?}");
        assert_eq!(names(&next, "budget"), ["a.txt", "b.txt"]);
        assert_eq!(names(&next, "harbour").len(), 3);
        next.save(&file).unwrap();
        let back = ContentIndex::load(&file).unwrap();
        assert_eq!(names(&back, "harbour"), names(&next, "harbour"));
        assert!(saved_folders(&file).is_some());

        // A changed byte inside a word list is caught as damage (the checksum, then the list check).
        let mut bytes = fs::read(&file).unwrap();
        let at = bytes.len() - 20;
        bytes[at] ^= 0x55;
        fs::write(&file, &bytes).unwrap();
        assert!(is_damage(&ContentIndex::load(&file).err().unwrap()));
    }

    /// Plan E6: exact phrases are checked with the word positions in the index, without reading the files.
    #[test]
    fn phrases_are_checked_in_the_index_without_reading_the_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "a.txt", "Red apple, green pear.");
        write(&d, "b.txt", "green apple; red pear");
        write(&d, "c.txt", "the plan a now and then; red   APPLE pie");
        write(&d, "d.txt", "apple red apple red");
        let (idx, _) = build(&d, None);
        assert!(idx.docs.iter().all(|doc| doc.positions));
        assert!(!idx.needs_upgrade());
        let sorted = |idx: &ContentIndex, q: &str| {
            let mut v = names(idx, q);
            v.sort();
            v
        };
        let expect = |idx: &ContentIndex| {
            assert_eq!(sorted(idx, r#""red apple""#), ["a.txt", "c.txt", "d.txt"]);
            assert_eq!(sorted(idx, r#""apple red apple""#), ["d.txt"]);
            assert_eq!(sorted(idx, r#""red apple pie""#), ["c.txt"]);
            assert_eq!(sorted(idx, r#""green pear""#), ["a.txt"]);
            assert!(sorted(idx, r#""pear green""#).is_empty());
            assert!(
                sorted(idx, r#""red banana""#).is_empty(),
                "a word not indexed"
            );
            assert_eq!(sorted(idx, r#"apple NOT "red apple""#), ["b.txt"]);
            assert_eq!(
                sorted(idx, r#""green pear" OR "apple pie""#),
                ["a.txt", "c.txt"]
            );
            assert_eq!(
                sorted(idx, r#""red apple" ext:txt !pie"#),
                ["a.txt", "d.txt"]
            );
        };
        expect(&idx);
        // A one-letter word between indexed ones is checked against the text.
        assert_eq!(sorted(&idx, r#""plan a now""#), ["c.txt"]);
        assert!(sorted(&idx, r#""plan b now""#).is_empty());

        let file = dir.path().join("content-index.bin");
        idx.save(&file).unwrap();
        let back = ContentIndex::load(&file).unwrap();
        assert_eq!(back.pos_data, idx.pos_data);
        expect(&back);
        // The previews come from the text of the hits returned.
        let a = back.search(&ContentQuery {
            query: r#""red apple""#.into(),
            ..Default::default()
        });
        assert!(a
            .hits
            .iter()
            .all(|h| h.snippet.to_lowercase().contains("red")));

        // With the files gone, the index alone still answers (only previews need the text).
        fs::remove_dir_all(&d).unwrap();
        expect(&back);
    }

    #[test]
    fn a_document_too_long_for_positions_is_checked_against_its_text() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        let long = format!(
            "{} closing rental agreement",
            "filler words ".repeat(MAX_POSITIONS as usize / 2 + 10)
        );
        write(d, "long.txt", &long);
        write(d, "short.txt", "rental agreement");
        let (idx, _) = build(d, None);
        let long_doc = idx.docs.iter().find(|x| x.name() == "long.txt").unwrap();
        assert!(!long_doc.positions && !long_doc.needs_positions());
        assert!(!idx.needs_upgrade());
        let mut v = names(&idx, r#""rental agreement""#);
        v.sort();
        assert_eq!(v, ["long.txt", "short.txt"]);
        assert!(names(&idx, r#""agreement rental""#).is_empty());
        let (_, r) = build(d, Some(&idx));
        assert_eq!((r.read, r.upgraded), (0, 0), "not read again for positions");
    }

    #[test]
    fn an_index_without_positions_loads_answers_and_gets_them_at_its_next_update() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "a.txt", "quarterly budget for the harbour office");
        write(&d, "b.txt", "harbour pilots and the budget meeting");
        pdf(&d.join("p.pdf"), "the harbour pilots report");
        let (idx, _) = build(&d, None);
        let file = dir.path().join("content-index.bin");
        for version in [VERSION_PACKED, VERSION_DOC_TERMS] {
            idx.save_as(&file, version).unwrap();
            let old = ContentIndex::load(&file).unwrap();
            assert!(old.docs.iter().all(|doc| !doc.positions));
            assert!(old.needs_upgrade());
            assert!(saved_folders(&file).is_some());
            // Phrases still work: checked against the files' text.
            let mut v = names(&old, r#""harbour pilots""#);
            v.sort();
            assert_eq!(v, ["b.txt", "p.pdf"], "{version}");

            // The next update adds the positions: text files are read again, the PDF's stored text is used.
            let (next, r) = build(&d, Some(&old));
            assert_eq!(
                (r.read, r.reused, r.upgraded),
                (2, 1, 3),
                "{version}: {r:?}"
            );
            assert!(next.docs.iter().all(|doc| doc.positions), "{version}");
            assert!(!next.needs_upgrade());
            assert_eq!(next.pos_data, idx.pos_data, "{version}");
            next.save(&file).unwrap();
            let (_, again) = build(&d, Some(&ContentIndex::load(&file).unwrap()));
            assert_eq!((again.read, again.upgraded), (0, 0));
        }
        fs::remove_dir_all(&d).unwrap();
        let back = ContentIndex::load(&file).unwrap();
        let mut v = names(&back, r#""harbour pilots""#);
        v.sort();
        assert_eq!(v, ["b.txt", "p.pdf"], "from the index alone");
    }

    #[test]
    fn a_damaged_content_index_is_caught_and_its_folders_are_still_known() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path().join("docs");
        write(&d, "x.txt", "quarterly budget figures");
        let (idx, _) = build(&d, None);
        let file = dir.path().join("content-index.bin");
        idx.save(&file).unwrap();
        let good = fs::read(&file).unwrap();
        assert_eq!(
            &good[good.len() - 16..good.len() - 8],
            FOOTER,
            "saved files end with the checksum"
        );
        assert!(!temp_file(&file).exists());

        // A changed byte inside a word: the file still reads, only the checksum knows.
        let mut flipped = good.clone();
        let at = flipped.windows(6).rposition(|w| w == b"budget").unwrap();
        flipped[at] = b'n';
        fs::write(&file, &flipped).unwrap();
        let e = ContentIndex::load(&file)
            .err()
            .expect("a changed byte is caught");
        assert!(is_damage(&e) && e.to_string().contains("checksum"), "{e}");
        assert_eq!(
            saved_folders(&file),
            Some((idx.folders.clone(), idx.ocr)),
            "the folders are still known"
        );

        // Cut short, junk after it, or not an index at all.
        for bad in [
            &good[..good.len() / 2],
            &[&good[..], b"extra"].concat()[..],
            b"nonsense",
        ] {
            fs::write(&file, bad).unwrap();
            let e = ContentIndex::load(&file).err().expect("damage is caught");
            assert!(is_damage(&e), "{e}");
        }
        assert_eq!(saved_folders(&file), None);

        // A file saved before the checksum (no footer) still loads.
        fs::write(&file, &good[..good.len() - 16]).unwrap();
        assert_eq!(
            names(&ContentIndex::load(&file).unwrap(), "budget"),
            ["x.txt"]
        );

        // Set aside: the newest damaged file replaces an older one.
        fs::write(&file, &flipped).unwrap();
        let moved = dir.path().join("content-index.bin.damaged");
        fs::write(&moved, b"older").unwrap();
        assert_eq!(set_aside(&file).unwrap(), moved);
        assert!(!file.exists());
        assert_eq!(fs::read(&moved).unwrap(), flipped);

        // Missing is not damaged.
        assert!(!is_damage(&ContentIndex::load(&file).err().unwrap()));
    }

    #[test]
    fn skipped_folders_and_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, ".git/config.txt", "secret");
        write(d, "node_modules/x/readme.md", "secret");
        write(d, "AppData/Local/x.txt", "secret");
        write(d, "~$draft.docx", "secret");
        write(d, "ok.txt", "secret");
        let (idx, _) = build(d, None);
        assert_eq!(names(&idx, "secret"), ["ok.txt"]);
    }

    #[test]
    fn snippets_show_the_match_on_one_line() {
        let text = format!(
            "{}\n\nThe   quarterly\tbudget was approved.\n{}",
            "intro ".repeat(40),
            "outro ".repeat(60)
        );
        let q = parse_query("budget");
        let s = snippet(&text, &q);
        assert!(s.starts_with('…') && s.ends_with('…'), "{s}");
        assert!(s.contains("The quarterly budget was approved."), "{s}");
        assert!(!s.contains('\n') && !s.contains('\t'));
        assert_eq!(snippet("Budget first", &q), "Budget first");

        // PDF pages are separated by form feeds: the snippet says its page, and every place is listed.
        let pdf = "Cover page\u{c}Nothing here\u{c}The budget is on page three. More budget text.";
        let (s, page) = snippet_and_page(pdf, &q, None);
        assert!(s.contains("budget"), "{s}");
        assert_eq!(page, Some(3));
        assert_eq!(
            snippet_and_page("budget", &q, None).1,
            None,
            "plain text has no pages"
        );
        assert!(!s.contains('\u{c}'), "a page break reads as a space");
        assert_eq!(find_word_ci("unbudgeted budget", "budget"), Some(11));
        assert_eq!(find_word_ci("unbudgeted", "budget"), Some(2));
    }

    #[test]
    fn phrases_count_every_word_in_the_quotes() {
        let q = parse_query(r#"red "red apple""#);
        assert_eq!(q.phrases, ["red apple"]);
        assert_eq!(q.terms, [("red".into(), false), ("apple".into(), false)]);
        assert_eq!(parse_query(r#""red x apple""#).phrases, ["red x apple"]);

        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, "one.txt", "red x apple");
        write(d, "two.txt", "red apple pie");
        write(d, "three.txt", "apple red");
        let (idx, _) = build(d, None);
        assert_eq!(names(&idx, r#"red "red apple""#), ["two.txt"]);
        assert_eq!(names(&idx, r#""red x apple""#), ["one.txt"]);
    }

    /// Plan D3: the file-name syntax works inside files too, with OR and NOT.
    #[test]
    fn the_name_search_syntax_works_inside_files() {
        let q =
            parse_query(r#"invoice OR receipt NOT draft !"old copy" ext:pdf;txt size:<1mb "OR""#);
        assert_eq!(q.groups.len(), 2, "{q:?}");
        assert_eq!(q.groups[0].len(), 2);
        assert_eq!(q.not_words, ["draft"]);
        assert_eq!(q.not_phrases, ["old copy"]);
        assert_eq!(q.filters.extensions, ["pdf", "txt"]);
        assert!(q.filters.size.is_some());
        assert!(q.filters.error.is_none());
        assert_eq!(
            q.groups[1][0].words,
            [("or".into(), false)],
            "a quoted OR is a word"
        );
        assert!(parse_query("tax regex:(").filters.error.is_some());
        assert!(parse_query("tax NOT ext:pdf").filters.error.is_some());
        assert!(
            parse_query("ext:pdf").is_empty(),
            "filters alone search for nothing inside files"
        );
        assert!(
            parse_query(r#""ext:pdf""#).is_empty(),
            "quoted too, as for file names"
        );
        let quoted = parse_query(r#"tax "folder:C:\My Docs""#);
        assert_eq!(quoted.filters.under.as_deref(), Some(r"c:\my docs"));

        let dir = tempfile::tempdir().unwrap();
        let d = canonical(dir.path());
        write(&d, "a.txt", "the invoice for march");
        write(&d, "b.txt", "a receipt for april");
        write(&d, "c.md", "an invoice draft");
        write(&d, "Sub/d.txt", "invoice, old copy");
        write(&d, "e.txt", "nothing here");
        let (idx, _) = build(&d, None);
        let sorted = |q: &str| {
            let mut v = names(&idx, q);
            v.sort();
            v
        };
        assert_eq!(
            sorted("invoice OR receipt"),
            ["a.txt", "b.txt", "c.md", "d.txt"]
        );
        assert_eq!(sorted("invoice | receipt"), sorted("invoice OR receipt"));
        assert_eq!(sorted("invoice !draft"), ["a.txt", "d.txt"]);
        assert_eq!(sorted("invoice NOT draft"), ["a.txt", "d.txt"]);
        assert_eq!(sorted(r#"invoice NOT "old copy""#), ["a.txt", "c.md"]);
        assert_eq!(sorted("invoice ext:txt"), ["a.txt", "d.txt"]);
        assert_eq!(sorted("invoice ext:md"), ["c.md"]);
        let sub = format!(r#"invoice "folder:{}""#, d.join("Sub").display());
        assert_eq!(sorted(&sub), ["d.txt"]);
        assert_eq!(
            sorted("invoice size:<1kb dm:today"),
            ["a.txt", "c.md", "d.txt"]
        );
        assert!(sorted("invoice size:>1mb").is_empty());
        assert!(sorted("invoice dm:2001").is_empty());
        assert!(sorted("invoice folder:").is_empty(), "folders have no text");
        assert_eq!(sorted("invoice file:"), ["a.txt", "c.md", "d.txt"]);
        assert_eq!(sorted(r#""old copy" OR april"#), ["b.txt", "d.txt"]);
        assert_eq!(sorted("march OR april NOT receipt"), ["a.txt"]);
        // Highlighting covers every word of an OR, none of a NOT.
        let a = idx.search(&ContentQuery {
            query: "march OR april !draft".into(),
            ..Default::default()
        });
        assert_eq!(a.words, ["march", "april"]);
    }

    #[test]
    fn every_exact_phrase_match_is_found_and_previewed_from_its_text() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        for i in 0..30 {
            write(
                d,
                &format!("decoy{i}.txt"),
                "apple red, red pear, apple pie",
            );
        }
        write(d, "match.txt", "only here: red apple");
        let (idx, _) = build(d, None);
        let a = idx.search(&ContentQuery {
            query: r#""red apple""#.into(),
            ..Default::default()
        });
        assert_eq!((a.total, a.hits.len()), (1, 1));
        assert!(
            a.hits[0].snippet.contains("red apple"),
            "{}",
            a.hits[0].snippet
        );
    }

    #[test]
    fn folder_filters_accept_forward_slashes() {
        let dir = tempfile::tempdir().unwrap();
        let d = canonical(dir.path());
        write(&d, "Sub/a.txt", "kiwi");
        write(&d, "Submarine/b.txt", "kiwi");
        let (idx, _) = build(&d, None);
        let folder = d.join("Sub").to_string_lossy().replace('\\', "/") + "/";
        let q = ContentQuery {
            query: "kiwi".into(),
            folder: Some(folder),
            ..Default::default()
        };
        assert_eq!(
            idx.search(&q)
                .hits
                .iter()
                .map(|h| h.name.as_str())
                .collect::<Vec<_>>(),
            ["a.txt"]
        );
    }

    #[test]
    fn snippets_start_after_a_wide_space() {
        let text = format!("{}\u{a0}budget follows", "x".repeat(69));
        let s = snippet(&text, &parse_query("budget"));
        assert!(s.contains("budget follows"), "{s}");
        let text = format!("{}\u{3000}budget", "あ".repeat(30));
        assert!(snippet(&text, &parse_query("budget")).contains("budget"));
    }

    #[test]
    fn a_change_within_the_same_second_is_read_again() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, "note.txt", "alpha");
        let (idx, _) = build(d, None);
        // Same size, same second. (The clock behind file times moves in ticks of up to about 16 ms; two writes
        // within one tick get the same time, which no index based on file times can tell apart.)
        std::thread::sleep(std::time::Duration::from_millis(40));
        write(d, "note.txt", "omega");
        let (idx2, r) = build(d, Some(&idx));
        assert_eq!(r.read, 1, "{r:?}");
        assert_eq!(names(&idx2, "omega"), ["note.txt"]);
        assert!(names(&idx2, "alpha").is_empty());
    }

    #[cfg(windows)]
    #[test]
    fn a_file_locked_during_a_build_is_read_at_the_next_one() {
        use std::os::windows::fs::OpenOptionsExt;
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        let p = write(d, "busy.txt", "lockedword");
        let lock = std::fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&p)
            .unwrap();
        let (idx, r) = build(d, None);
        assert_eq!(r.failed, 1, "{r:?}");
        assert_eq!(idx.docs[0].state, ReadState::Retry);
        drop(lock);
        let (idx2, r2) = build(d, Some(&idx));
        assert_eq!((r2.read, r2.failed), (1, 0), "{r2:?}");
        assert_eq!(names(&idx2, "lockedword"), ["busy.txt"]);

        // A file that is damaged stays failed until it changes.
        write(d, "bad.docx", "not a zip");
        let (idx3, r3) = build(d, Some(&idx2));
        assert_eq!(r3.failed, 1);
        let (_, r4) = build(d, Some(&idx3));
        assert_eq!((r4.read, r4.failed), (0, 0), "{r4:?}");
    }

    #[cfg(windows)]
    #[test]
    fn a_folder_that_cannot_be_read_keeps_its_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = canonical(dir.path());
        write(&d, "open/a.txt", "visible");
        write(&d, "closed/b.txt", "hidden");
        let (idx, _) = build(&d, None);
        assert_eq!(names(&idx, "hidden"), ["b.txt"]);

        let closed = d.join("closed");
        let user = std::env::var("USERNAME").unwrap();
        let icacls = |args: &[&str]| {
            std::process::Command::new("icacls")
                .arg(&closed)
                .args(args)
                .output()
                .unwrap()
        };
        let denied = icacls(&["/deny", &format!("{user}:(RX)")]);
        assert!(denied.status.success(), "{denied:?}");
        if std::fs::read_dir(&closed).is_ok() {
            // This account can read through a deny rule (an administrator's backup rights): nothing to test here.
            icacls(&["/remove:d", &user]);
            return;
        }
        let result = std::panic::catch_unwind(|| build(&d, Some(&idx)));
        icacls(&["/remove:d", &user]);
        let (idx2, r) = result.unwrap();
        assert_eq!(r.kept_unreadable, 1, "{r:?}");
        assert_eq!(r.removed, 0);
        assert_eq!(
            names(&idx2, "hidden"),
            ["b.txt"],
            "kept, not treated as deleted"
        );

        std::fs::remove_dir_all(&closed).unwrap();
        let (idx3, r3) = build(&d, Some(&idx2));
        assert_eq!(
            r3.removed, 1,
            "a folder that is really gone drops its files"
        );
        assert!(names(&idx3, "hidden").is_empty());
    }

    #[test]
    fn a_listed_folder_that_cannot_be_reached_keeps_its_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = canonical(dir.path());
        let usb = d.join("usb");
        write(&d, "home/a.txt", "local");
        write(&usb, "b.txt", "portable");
        let opts = |folders: Vec<&Path>| BuildOptions {
            folders: folders
                .iter()
                .map(|f| f.to_string_lossy().into_owned())
                .collect(),
            ocr: false,
            ocr_language: None,
        };
        let ctrl = BuildControl::default();
        let both = opts(vec![&d.join("home"), &usb]);
        let (idx, _) = ContentIndex::build(None, &both, &ctrl).unwrap();

        std::fs::rename(&usb, d.join("unplugged")).unwrap();
        let (idx2, r) = ContentIndex::build(Some(&idx), &both, &ctrl).unwrap();
        assert_eq!((r.kept_unreadable, r.removed), (1, 0), "{r:?}");
        assert_eq!(names(&idx2, "portable"), ["b.txt"]);

        let (idx3, r3) =
            ContentIndex::build(Some(&idx2), &opts(vec![&d.join("home")]), &ctrl).unwrap();
        assert_eq!(
            r3.removed, 1,
            "removing the folder from the list drops its files"
        );
        assert!(names(&idx3, "portable").is_empty());
    }

    #[test]
    fn long_stored_text_survives_compression_and_phrases_reach_its_end() {
        let big = format!(
            "{} closing rental agreement",
            "filler words here ".repeat(20_000)
        );
        let z = deflate(&big);
        assert!(z.len() < big.len() / 10);
        assert_eq!(inflate(&z).unwrap(), big);
        assert!(contains_words(&normalized(&big), "rental agreement"));
        let doc = Doc {
            text_z: Some(z),
            modified_ns: -1_500_000_000,
            ..Default::default()
        };
        assert_eq!(doc.text().unwrap().len(), big.len());
        assert_eq!(doc.modified(), Some(-2), "before 1970 stays before 1970");
        assert_eq!(
            Doc {
                modified_ns: NO_TIME,
                ..Default::default()
            }
            .modified(),
            None
        );
    }

    #[test]
    fn phrases_of_short_words_and_previews_at_the_match() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        write(d, "grades.txt", "Plan B: a b c; then the rest");
        write(d, "other.txt", "nothing here");
        let filler = "words ".repeat(60);
        write(
            d,
            "fruit.txt",
            &format!("red pear first. {filler} later on the red apple pie"),
        );
        let (idx, _) = build(d, None);
        assert_eq!(
            names(&idx, r#""a b c""#),
            ["grades.txt"],
            "a phrase of words too short to index"
        );

        let hit = &idx
            .search(&ContentQuery {
                query: r#""red apple""#.into(),
                ..Default::default()
            })
            .hits[0];
        assert!(hit.snippet.contains("red apple pie"), "{}", hit.snippet);
        assert_eq!(find_phrase("Red  Pear, red\tAPPLE", "red apple"), Some(11));
        assert_eq!(find_phrase("red pear", "red apple"), None);
    }

    #[test]
    fn a_pdf_with_scan_pages_read_without_ocr_is_read_again_when_ocr_is_on() {
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        pdf(&d.join("empty.pdf"), ""); // a page without text, as a scan looks to the text reader
        let (idx, report) = build(d, None);
        assert_eq!(report.ocr_read, 0, "OCR was off: nothing was read with OCR");
        let doc = &idx.docs[0];
        assert!(
            doc.note.as_deref().unwrap().contains("OCR is off"),
            "{:?}",
            doc.note
        );
        assert!(needs_ocr_retry(doc));
    }

    #[test]
    fn an_offline_folder_typed_another_way_keeps_its_files() {
        let dir = tempfile::tempdir().unwrap();
        let d = canonical(dir.path());
        let usb = d.join("Usb");
        write(&usb, "b.txt", "portable");
        let ctrl = BuildControl::default();
        // Typed with "/" and a trailing separator; on Windows also in other letter case (a case-sensitive file
        // system elsewhere would see another folder).
        let typed = usb.to_string_lossy().replace('\\', "/") + "/";
        #[cfg(windows)]
        let typed = typed.to_lowercase();
        let opts = BuildOptions {
            folders: vec![typed.clone()],
            ocr: false,
            ocr_language: None,
        };
        let (idx, _) = ContentIndex::build(None, &opts, &ctrl).unwrap();
        assert_eq!(
            idx.roots,
            [usb.to_string_lossy().into_owned()],
            "the real path is kept with the folder"
        );

        std::fs::rename(&usb, d.join("away")).unwrap();
        let (idx2, r) = ContentIndex::build(Some(&idx), &opts, &ctrl).unwrap();
        assert_eq!((r.kept_unreadable, r.removed), (1, 0), "{r:?}");
        assert_eq!(names(&idx2, "portable"), ["b.txt"]);
        assert!(same_folder(&typed, &usb.to_string_lossy()));

        let file = d.join("index.bin");
        idx2.save(&file).unwrap();
        assert_eq!(ContentIndex::load(&file).unwrap().roots, idx2.roots);
    }
    /// Plan D2: files of the new formats are found by their words, and filtered by their kinds.
    #[test]
    fn new_formats_are_indexed_and_found() {
        use crate::search::{mail, media, ole};
        let dir = tempfile::tempdir().unwrap();
        let d = dir.path();
        fs::write(
            d.join("old.doc"),
            ole::tests::word_doc(&[("Quokka ledger\r", true)]),
        )
        .unwrap();
        fs::write(
            d.join("old.xls"),
            ole::tests::excel_xls("Wombat", &["Numbat"], "splitacross"),
        )
        .unwrap();
        fs::write(
            d.join("old.ppt"),
            ole::tests::powerpoint_ppt("Albatross", "deck"),
        )
        .unwrap();
        fs::write(
            d.join("mail.msg"),
            ole::tests::outlook_msg("Platypus", "body"),
        )
        .unwrap();
        fs::write(d.join("mail.eml"), mail::tests::SAMPLE).unwrap();
        fs::write(d.join("song.mp3"), media::tests::mp3_with_id3()).unwrap();
        // A photo must be 2 KB or more to be indexed.
        let mut jpg = media::tests::jpeg_with_exif();
        let at = jpg.len() - 2;
        jpg.splice(at..at, vec![0u8; 3000]);
        fs::write(d.join("photo.jpg"), jpg).unwrap();
        let mut z = zip::ZipWriter::new(fs::File::create(d.join("backup.zip")).unwrap());
        z.start_file(
            "kangaroo/report.txt",
            zip::write::SimpleFileOptions::default(),
        )
        .unwrap();
        z.finish().unwrap();
        let (idx, report) = build(d, None);
        assert_eq!(report.failed, 0, "{:?}", report.problems);
        for (word, file) in [
            ("quokka", "old.doc"),
            ("numbat", "old.xls"),
            ("albatross", "old.ppt"),
            ("platypus", "mail.msg"),
            ("marmite", "mail.eml"),
            ("nocturne", "song.mp3"),
            ("kangaroo", "backup.zip"),
            ("canon", "photo.jpg"),
        ] {
            assert_eq!(names(&idx, word), [file], "{word}");
        }
        let only = |kind: &str, q: &str| {
            idx.search(&ContentQuery {
                query: q.into(),
                kinds: vec![kind.into()],
                ..Default::default()
            })
            .hits
            .len()
        };
        assert_eq!(only("mail", "platypus"), 1);
        assert_eq!(only("media", "nocturne"), 1);
        assert_eq!(only("archive", "kangaroo"), 1);
        assert_eq!(only("office", "kangaroo"), 0);
    }

    #[test]
    fn the_ocr_language_is_read_from_notes() {
        assert_eq!(
            extract::ocr_language_of("read with OCR (de-DE)"),
            Some("de-DE")
        );
        assert_eq!(
            extract::ocr_language_of(
                "scanned; read with OCR (fr-FR) up to a page that could not be read (x)"
            ),
            Some("fr-FR")
        );
        assert_eq!(extract::ocr_language_of("read with OCR"), None);
        let opts = extract::Options {
            ocr_language: Some("en-US".into()),
            ..Default::default()
        };
        assert_eq!(opts.ocr_note("read with OCR"), "read with OCR (en-US)");
    }

    /// Plan D1: pictures read with OCR in another language than the one asked for now are read again; those read
    /// in it are not. Needs an OCR language installed; passes without checking anything on a PC that has none.
    #[test]
    fn pictures_are_read_again_when_the_ocr_language_changes() {
        let Some(lang) = crate::search::ocr::resolve(None) else {
            eprintln!("skipped: no OCR language installed");
            return;
        };
        let dir = tempfile::tempdir().unwrap();
        // A 64 x 64 white BMP (no text in it).
        let mut bmp = b"BM".to_vec();
        let size = 54 + 64 * 64 * 3;
        bmp.extend((size as u32).to_le_bytes());
        bmp.extend([0u8; 4]);
        bmp.extend(54u32.to_le_bytes());
        bmp.extend(40u32.to_le_bytes());
        bmp.extend(64i32.to_le_bytes());
        bmp.extend(64i32.to_le_bytes());
        bmp.extend(1u16.to_le_bytes());
        bmp.extend(24u16.to_le_bytes());
        bmp.extend([0u8; 24]);
        bmp.resize(size, 0xFF);
        fs::write(dir.path().join("blank.bmp"), &bmp).unwrap();
        let opts = |language: Option<&str>| BuildOptions {
            folders: vec![dir.path().to_string_lossy().into_owned()],
            ocr: true,
            ocr_language: language.map(str::to_owned),
        };
        let ctrl = BuildControl::default();
        let (idx, r) = ContentIndex::build(None, &opts(None), &ctrl).unwrap();
        assert_eq!(r.read, 1);
        let note = idx.docs[0].note.clone().unwrap();
        assert_eq!(
            extract::ocr_language_of(&note),
            Some(lang.as_str()),
            "{note}"
        );
        // The same language, by default or picked: nothing is read again.
        let (idx, r) = ContentIndex::build(Some(&idx), &opts(None), &ctrl).unwrap();
        assert_eq!((r.read, r.reused), (0, 1));
        let (mut idx, r) = ContentIndex::build(Some(&idx), &opts(Some(&lang)), &ctrl).unwrap();
        assert_eq!((r.read, r.reused), (0, 1));
        // Read in another language (or before the language was noted, while the profile had another one).
        idx.docs[0].note = Some("read with OCR (xx-XX)".into());
        let (idx, r) = ContentIndex::build(Some(&idx), &opts(Some(&lang)), &ctrl).unwrap();
        assert_eq!((r.read, r.reused), (1, 0), "read again in {lang}");
        assert_eq!(
            extract::ocr_language_of(idx.docs[0].note.as_deref().unwrap()),
            Some(lang.as_str())
        );
    }
}
