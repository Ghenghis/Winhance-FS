//! Search inside files: a word index of the folders the user chose (documents, notes, code, PDFs and, with
//! on-device OCR, pictures and scans).
//!
//! The index is built here, not with Tantivy: Tantivy pulls in C code that breaks the 32-bit and ARM64 builds.
//! Each document keeps its words with their counts (a forward index), so an update only reads files that changed;
//! the word-to-documents lists are rebuilt in memory when the index loads. Results are ranked with BM25, with a bonus
//! when the file name matches too.
//!
//! Text of PDFs and OCR'd files is stored in the index (up to [`STORED_TEXT`]) for previews: reading it again is
//! slow, and the PDF reader can write to the console, which the MCP server uses for its protocol. Other files are
//! read again for the preview of a result.

use crate::search::extract::{self, Kind};
use crate::{NexusError, Result};
use rayon::prelude::*;
use std::collections::{BTreeSet, HashMap};
use std::io::{BufWriter, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Instant, UNIX_EPOCH};

const MAGIC: &[u8; 8] = b"WFSCONT1";
const VERSION: u32 = 1;
/// Characters of a PDF's or picture's text kept for previews and "exact phrase" checks.
pub const STORED_TEXT: usize = 64 * 1024;
/// Distinct words kept per document (a word list or a dump has no more useful ones).
const MAX_TERMS_PER_DOC: usize = 200_000;
const MIN_WORD: usize = 2;
const MAX_WORD: usize = 40;

const ATTR_HIDDEN: u32 = 0x2;
const ATTR_SYSTEM: u32 = 0x4;
const ATTR_REPARSE: u32 = 0x400;
const ATTR_OFFLINE: u32 = 0x1000;
const ATTR_RECALL_ON_OPEN: u32 = 0x40000;
const ATTR_RECALL_ON_DATA_ACCESS: u32 = 0x400000;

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

/// Splits text into lower-case words of 2 to 40 letters or digits.
pub fn words(text: &str, mut f: impl FnMut(&str)) {
    let mut buf = String::new();
    let mut chars = 0usize;
    for ch in text.chars() {
        if ch.is_alphanumeric() {
            for l in ch.to_lowercase() {
                buf.push(l);
            }
            chars += 1;
        } else if chars > 0 {
            if (MIN_WORD..=MAX_WORD).contains(&chars) {
                f(&buf);
            }
            buf.clear();
            chars = 0;
        }
    }
    if (MIN_WORD..=MAX_WORD).contains(&chars) {
        f(&buf);
    }
}

/// One indexed file.
#[derive(Debug, Clone, Default)]
pub struct Doc {
    pub path: String,
    pub size: u64,
    pub modified: i64,
    pub kind: u8,
    /// Words in the file (all of them, not distinct).
    pub words: u32,
    /// Why the file has no text, or how it was read ("read with OCR").
    pub note: Option<String>,
    /// Stored text of PDFs and pictures.
    pub text: Option<String>,
    /// (word id, count), by word id.
    pub terms: Vec<(u32, u32)>,
}

impl Doc {
    pub fn kind(&self) -> Kind {
        Kind::from_u8(self.kind)
    }

    pub fn name(&self) -> &str {
        self.path.rsplit(['\\', '/']).next().unwrap_or(&self.path)
    }
}

#[derive(Default)]
pub struct ContentIndex {
    pub folders: Vec<String>,
    pub ocr: bool,
    /// Unix seconds of the last build.
    pub built: i64,
    pub docs: Vec<Doc>,
    /// Sorted words; a word's id is its position.
    pub vocab: Vec<String>,
    postings: Vec<Vec<(u32, u32)>>,
    avg_words: f64,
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
    /// Online-only cloud files (OneDrive and others), not downloaded.
    pub online_only: u64,
    /// Files read with OCR in this build.
    pub ocr_read: u64,
    pub words: u64,
    pub seconds: f64,
    /// A few "path: reason" lines for files that could not be read.
    pub problems: Vec<String>,
}

pub struct BuildOptions {
    pub folders: Vec<String>,
    pub ocr: bool,
}

/// A search result.
#[derive(Debug, Clone, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ContentHit {
    pub path: String,
    pub name: String,
    pub size: u64,
    pub modified: i64,
    pub kind: &'static str,
    pub score: f64,
    /// Text around the first match, on one line.
    pub snippet: String,
    pub note: Option<String>,
}

#[derive(Debug, Clone, Default, serde::Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ContentQuery {
    pub query: String,
    /// "text", "html", "rtf", "office", "pdf", "image"; empty = all.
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

/// A parsed query: words (the last may be a word being typed, so words of 3+ letters also match longer words)
/// and "exact phrases".
#[derive(Debug, Default, PartialEq)]
pub struct ParsedQuery {
    pub terms: Vec<(String, bool)>,
    pub phrases: Vec<String>,
}

pub fn parse_query(q: &str) -> ParsedQuery {
    let mut out = ParsedQuery::default();
    let mut rest = q;
    while !rest.is_empty() {
        if let Some(start) = rest.find('"') {
            add_terms(&rest[..start], true, &mut out);
            let after = &rest[start + 1..];
            let end = after.find('"').unwrap_or(after.len());
            let phrase = &after[..end];
            let before = out.terms.len();
            add_terms(phrase, false, &mut out);
            if out.terms.len() - before > 1 {
                let mut norm = Vec::new();
                words(phrase, |w| norm.push(w.to_owned()));
                out.phrases.push(norm.join(" "));
            }
            rest = if end < after.len() {
                &after[end + 1..]
            } else {
                ""
            };
        } else {
            add_terms(rest, true, &mut out);
            break;
        }
    }
    out
}

fn add_terms(text: &str, prefix: bool, out: &mut ParsedQuery) {
    words(text, |w| {
        let p = prefix && w.chars().count() >= 3;
        if !out.terms.iter().any(|(t, _)| t == w) {
            out.terms.push((w.to_owned(), p));
        }
    });
}

impl ContentIndex {
    pub fn doc_count(&self) -> usize {
        self.docs.len()
    }

    /// Rebuilds the word-to-documents lists after loading or building.
    fn finish(&mut self) {
        let mut postings: Vec<Vec<(u32, u32)>> = vec![Vec::new(); self.vocab.len()];
        let mut total = 0u64;
        for (d, doc) in self.docs.iter().enumerate() {
            total += doc.words as u64;
            for &(t, tf) in &doc.terms {
                if let Some(p) = postings.get_mut(t as usize) {
                    p.push((d as u32, tf));
                }
            }
        }
        self.avg_words = if self.docs.is_empty() {
            1.0
        } else {
            (total as f64 / self.docs.len() as f64).max(1.0)
        };
        self.postings = postings;
    }

    /// Word ids equal to `term` or, for a prefix term, starting with it (at most 500).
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
            if out.len() >= 500 {
                break;
            }
        }
        out
    }

    pub fn search(&self, q: &ContentQuery) -> ContentAnswer {
        let parsed = parse_query(&q.query);
        let words_searched: Vec<String> = parsed.terms.iter().map(|(t, _)| t.clone()).collect();
        if parsed.terms.is_empty() || self.docs.is_empty() {
            return ContentAnswer {
                words: words_searched,
                ..Default::default()
            };
        }
        let n = self.docs.len() as f64;
        let kinds: Vec<&str> = q.kinds.iter().map(|k| k.as_str()).collect();
        let folder = q
            .folder
            .as_ref()
            .map(|f| f.trim_end_matches(['\\', '/']).to_lowercase());
        let allowed = |d: usize| {
            let doc = &self.docs[d];
            (kinds.is_empty() || kinds.contains(&doc.kind().as_str()))
                && folder.as_ref().is_none_or(|f| {
                    let p = doc.path.to_lowercase();
                    p.starts_with(f.as_str()) && p[f.len()..].starts_with(['\\', '/'])
                })
        };

        // Every word must be in the file or its name.
        let mut scores: Option<HashMap<u32, f64>> = None;
        for (term, prefix) in &parsed.terms {
            let mut this: HashMap<u32, f64> = HashMap::new();
            for (id, weight) in self.matching_terms(term, *prefix) {
                let list = &self.postings[id as usize];
                let df = list.len() as f64;
                let idf = (1.0 + (n - df + 0.5) / (df + 0.5)).ln();
                for &(d, tf) in list {
                    let len = self.docs[d as usize].words.max(1) as f64;
                    let tf = tf as f64;
                    let s =
                        weight * idf * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * len / self.avg_words));
                    let e = this.entry(d).or_insert(0.0);
                    if s > *e {
                        *e = s;
                    }
                }
            }
            for (d, doc) in self.docs.iter().enumerate() {
                if doc.name().to_lowercase().contains(term.as_str()) {
                    *this.entry(d as u32).or_insert(0.0) += 2.0;
                }
            }
            scores = Some(match scores {
                None => this,
                Some(prev) => prev
                    .into_iter()
                    .filter_map(|(d, s)| this.get(&d).map(|t| (d, s + t)))
                    .collect(),
            });
            if scores.as_ref().is_some_and(|s| s.is_empty()) {
                break;
            }
        }
        let mut ranked: Vec<(u32, f64)> = scores
            .unwrap_or_default()
            .into_iter()
            .filter(|(d, _)| allowed(*d as usize))
            .collect();
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1).then(a.0.cmp(&b.0)));

        // Exact phrases: checked against the text of the best candidates.
        if !parsed.phrases.is_empty() {
            ranked.truncate(2000);
            ranked.retain(|(d, _)| {
                let Some(text) = self.text_of(*d as usize) else {
                    return false;
                };
                let norm = normalized(&text);
                parsed.phrases.iter().all(|p| contains_words(&norm, p))
            });
        }

        let total = ranked.len();
        let limit = if q.limit == 0 { 100 } else { q.limit.min(5000) };
        let hits = ranked
            .into_iter()
            .take(limit)
            .map(|(d, score)| {
                let doc = &self.docs[d as usize];
                let snippet = self
                    .text_of(d as usize)
                    .map(|t| snippet(&t, &parsed))
                    .unwrap_or_default();
                ContentHit {
                    path: doc.path.clone(),
                    name: doc.name().to_owned(),
                    size: doc.size,
                    modified: doc.modified,
                    kind: doc.kind().as_str(),
                    score: (score * 1000.0).round() / 1000.0,
                    snippet,
                    note: doc.note.clone(),
                }
            })
            .collect();
        ContentAnswer {
            hits,
            total,
            words: words_searched,
        }
    }

    /// The text of a document for previews: stored for PDFs and pictures, read again for the rest (never runs the
    /// PDF reader or OCR).
    fn text_of(&self, d: usize) -> Option<String> {
        let doc = &self.docs[d];
        if let Some(t) = &doc.text {
            return Some(t.clone());
        }
        let kind = doc.kind();
        if kind.stores_text() {
            return None;
        }
        let path = Path::new(&doc.path);
        let opts = extract::Options {
            ocr: false,
            max_ocr_pages: 0,
        };
        extract::extract(path, kind, &opts).ok().map(|e| e.text)
    }

    // ----- build -----

    /// Builds (or updates) the index of `opts.folders`, reusing the words of files that have not changed since
    /// `previous` was built. Files in folders no longer listed are dropped.
    pub fn build(
        previous: Option<&ContentIndex>,
        opts: &BuildOptions,
        ctrl: &BuildControl,
    ) -> Result<(ContentIndex, BuildReport)> {
        let started = Instant::now();
        let mut report = BuildReport::default();
        let cancelled = || NexusError::Index("cancelled".into());

        ctrl.phase.store(0, Ordering::Relaxed);
        let mut found: Vec<(PathBuf, u64, i64, Kind)> = Vec::new();
        let mut seen = BTreeSet::new();
        for folder in &opts.folders {
            let root = PathBuf::from(folder);
            if !root.is_dir() {
                continue;
            }
            walk(&root, ctrl, &mut found, &mut report)?;
        }
        found.retain(|(p, ..)| seen.insert(p.to_string_lossy().to_lowercase()));
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(cancelled());
        }

        // Unchanged files keep their words. A file that failed only because OCR was off is read again once it is on.
        let old: HashMap<String, &Doc> = previous
            .map(|p| p.docs.iter().map(|d| (d.path.to_lowercase(), d)).collect())
            .unwrap_or_default();
        let ocr_was = previous.is_some_and(|p| p.ocr);
        let mut reuse: Vec<(usize, &Doc)> = Vec::new();
        let mut todo: Vec<usize> = Vec::new();
        for (i, (path, size, modified, kind)) in found.iter().enumerate() {
            match old.get(&path.to_string_lossy().to_lowercase()) {
                Some(d)
                    if d.size == *size
                        && d.modified == *modified
                        && d.kind == kind.to_u8()
                        && !(opts.ocr && !ocr_was && needs_ocr_retry(d)) =>
                {
                    reuse.push((i, d))
                }
                _ => todo.push(i),
            }
        }
        report.reused = reuse.len() as u64;
        report.removed = old.len().saturating_sub(reuse.len()) as u64;
        report.removed = report.removed.saturating_sub(
            todo.iter()
                .filter(|&&i| old.contains_key(&found[i].0.to_string_lossy().to_lowercase()))
                .count() as u64,
        );

        ctrl.phase.store(1, Ordering::Relaxed);
        ctrl.total.store(found.len() as u64, Ordering::Relaxed);
        ctrl.done.store(reuse.len() as u64, Ordering::Relaxed);
        let ex_opts = extract::Options {
            ocr: opts.ocr,
            max_ocr_pages: 30,
        };
        let read: Vec<(usize, Option<extract::Extracted>, Option<String>)> = todo
            .par_iter()
            .map(|&i| {
                if ctrl.cancel.load(Ordering::Relaxed) {
                    return (i, None, None);
                }
                let (path, _, _, kind) = &found[i];
                let r = extract::extract(path, *kind, &ex_opts);
                ctrl.done.fetch_add(1, Ordering::Relaxed);
                match r {
                    Ok(e) => (i, Some(e), None),
                    Err(e) => (i, None, Some(e)),
                }
            })
            .collect();
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(cancelled());
        }

        // Words of every document as strings, then ids in sorted order.
        struct Pending {
            doc: Doc,
            counts: Vec<(String, u32)>,
        }
        let prev_vocab = previous.map(|p| p.vocab.as_slice()).unwrap_or(&[]);
        let mut pending: Vec<Pending> = Vec::with_capacity(found.len());
        for (i, d) in reuse {
            let counts = d
                .terms
                .iter()
                .filter_map(|&(t, c)| prev_vocab.get(t as usize).map(|w| (w.clone(), c)))
                .collect();
            let mut doc = d.clone();
            doc.path = found[i].0.to_string_lossy().into_owned();
            doc.terms = Vec::new();
            pending.push(Pending { doc, counts });
        }
        for (i, extracted, problem) in read {
            let (path, size, modified, kind) = &found[i];
            let mut doc = Doc {
                path: path.to_string_lossy().into_owned(),
                size: *size,
                modified: *modified,
                kind: kind.to_u8(),
                ..Default::default()
            };
            let mut counts: HashMap<String, u32> = HashMap::new();
            match extracted {
                Some(e) => {
                    let mut n = 0u32;
                    words(&e.text, |w| {
                        n = n.saturating_add(1);
                        if counts.len() < MAX_TERMS_PER_DOC || counts.contains_key(w) {
                            *counts.entry(w.to_owned()).or_insert(0) += 1;
                        }
                    });
                    doc.words = n;
                    if e.note
                        .as_deref()
                        .is_some_and(|n| n.contains("OCR") && !n.contains("failed"))
                    {
                        report.ocr_read += 1;
                    }
                    doc.note = e.note;
                    if n == 0 && doc.note.is_none() {
                        doc.note = Some("no text".into());
                    }
                    if kind.stores_text() {
                        doc.text = Some(cap_text(&e.text, STORED_TEXT));
                    }
                }
                None => {
                    report.failed += 1;
                    let why = problem.unwrap_or_else(|| "could not be read".into());
                    if report.problems.len() < 20 {
                        report.problems.push(format!("{}: {why}", doc.path));
                    }
                    doc.note = Some(why);
                }
            }
            report.read += 1;
            pending.push(Pending {
                doc,
                counts: counts.into_iter().collect(),
            });
        }

        ctrl.phase.store(2, Ordering::Relaxed);
        let vocab: Vec<String> = pending
            .iter()
            .flat_map(|p| p.counts.iter().map(|(w, _)| w.as_str()))
            .collect::<BTreeSet<&str>>()
            .into_iter()
            .map(str::to_owned)
            .collect();
        let ids: HashMap<&str, u32> = vocab
            .iter()
            .enumerate()
            .map(|(i, w)| (w.as_str(), i as u32))
            .collect();
        let mut docs = Vec::with_capacity(pending.len());
        for p in &pending {
            let mut doc = p.doc.clone();
            doc.terms = p
                .counts
                .iter()
                .filter_map(|(w, c)| ids.get(w.as_str()).map(|&id| (id, *c)))
                .collect();
            doc.terms.sort_unstable();
            report.words += doc.words as u64;
            docs.push(doc);
        }
        drop(ids);
        docs.sort_by_cached_key(|d| d.path.to_lowercase());
        report.files = docs.len() as u64;
        let mut index = ContentIndex {
            folders: opts.folders.clone(),
            ocr: opts.ocr,
            built: chrono::Utc::now().timestamp(),
            docs,
            vocab,
            ..Default::default()
        };
        index.finish();
        report.seconds = (started.elapsed().as_secs_f64() * 10.0).round() / 10.0;
        Ok((index, report))
    }

    // ----- file -----

    pub fn save(&self, file: &Path) -> Result<()> {
        if let Some(dir) = file.parent() {
            std::fs::create_dir_all(dir)?;
        }
        let tmp = file.with_extension("tmp");
        {
            let mut w = BufWriter::new(std::fs::File::create(&tmp)?);
            w.write_all(MAGIC)?;
            w.write_all(&VERSION.to_le_bytes())?;
            w.write_all(&self.built.to_le_bytes())?;
            w.write_all(&[self.ocr as u8])?;
            put_uv(&mut w, self.folders.len() as u64)?;
            for f in &self.folders {
                put_str(&mut w, f)?;
            }
            put_uv(&mut w, self.vocab.len() as u64)?;
            for v in &self.vocab {
                put_str(&mut w, v)?;
            }
            put_uv(&mut w, self.docs.len() as u64)?;
            for d in &self.docs {
                put_str(&mut w, &d.path)?;
                put_uv(&mut w, d.size)?;
                w.write_all(&d.modified.to_le_bytes())?;
                w.write_all(&[d.kind])?;
                put_uv(&mut w, d.words as u64)?;
                put_opt(&mut w, d.note.as_deref())?;
                put_opt(&mut w, d.text.as_deref())?;
                put_uv(&mut w, d.terms.len() as u64)?;
                let mut last = 0u32;
                for &(t, c) in &d.terms {
                    put_uv(&mut w, (t - last) as u64)?;
                    put_uv(&mut w, c as u64)?;
                    last = t;
                }
            }
            w.flush()?;
            w.get_ref().sync_all()?;
        }
        std::fs::rename(&tmp, file)?;
        Ok(())
    }

    pub fn load(file: &Path) -> Result<ContentIndex> {
        let bytes = std::fs::read(file)?;
        let bad = || NexusError::Index("the content index file is damaged; build it again".into());
        let mut r = Reader { b: &bytes, at: 0 };
        if r.take(8).ok_or_else(bad)? != MAGIC {
            return Err(bad());
        }
        let version = u32::from_le_bytes(r.take(4).ok_or_else(bad)?.try_into().map_err(|_| bad())?);
        if version != VERSION {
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
        let n = r.uv().ok_or_else(bad)? as usize;
        index.vocab.reserve(n.min(bytes.len()));
        for _ in 0..n {
            index.vocab.push(r.string().ok_or_else(bad)?);
        }
        let n = r.uv().ok_or_else(bad)? as usize;
        index.docs.reserve(n.min(bytes.len()));
        for _ in 0..n {
            let path = r.string().ok_or_else(bad)?;
            let size = r.uv().ok_or_else(bad)?;
            let modified =
                i64::from_le_bytes(r.take(8).ok_or_else(bad)?.try_into().map_err(|_| bad())?);
            let kind = r.take(1).ok_or_else(bad)?[0];
            let words = r.uv().ok_or_else(bad)? as u32;
            let note = r.opt().ok_or_else(bad)?;
            let text = r.opt().ok_or_else(bad)?;
            let nt = r.uv().ok_or_else(bad)? as usize;
            let mut terms = Vec::with_capacity(nt.min(MAX_TERMS_PER_DOC));
            let mut last = 0u64;
            for _ in 0..nt {
                last += r.uv().ok_or_else(bad)?;
                let c = r.uv().ok_or_else(bad)? as u32;
                if last as usize >= index.vocab.len() {
                    return Err(bad());
                }
                terms.push((last as u32, c));
            }
            index.docs.push(Doc {
                path,
                size,
                modified,
                kind,
                words,
                note,
                text,
                terms,
            });
        }
        index.finish();
        Ok(index)
    }
}

fn needs_ocr_retry(d: &Doc) -> bool {
    d.note.as_deref().is_some_and(|n| n.contains("OCR is off"))
        || (d.kind() == Kind::Pdf && d.words < 10)
}

fn cap_text(text: &str, max: usize) -> String {
    if text.len() <= max {
        return text.to_owned();
    }
    let mut end = max;
    while !text.is_char_boundary(end) {
        end -= 1;
    }
    text[..end].to_owned()
}

/// Text as its words joined by single spaces, for phrase checks.
fn normalized(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    words(text, |w| {
        if !out.is_empty() {
            out.push(' ');
        }
        out.push_str(w);
    });
    format!(" {out} ")
}

fn contains_words(norm: &str, phrase: &str) -> bool {
    norm.contains(&format!(" {phrase} "))
}

/// About 200 characters around the first place a searched word (or phrase) appears, on one line.
pub fn snippet(text: &str, q: &ParsedQuery) -> String {
    let scan = &text[..floor_boundary(text, 4 << 20)];
    let mut needles: Vec<&str> = q
        .phrases
        .iter()
        .map(|p| p.split(' ').next().unwrap_or(""))
        .collect();
    needles.extend(q.terms.iter().map(|(t, _)| t.as_str()));
    let at = needles
        .iter()
        .filter(|n| !n.is_empty())
        .find_map(|n| find_word_ci(scan, n))
        .unwrap_or(0);
    let start = floor_boundary(text, at.saturating_sub(70));
    // Begin at a word.
    let start = if start > 0 {
        text[start..at.max(start)]
            .find(char::is_whitespace)
            .map(|s| start + s + 1)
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

fn walk(
    root: &Path,
    ctrl: &BuildControl,
    out: &mut Vec<(PathBuf, u64, i64, Kind)>,
    report: &mut BuildReport,
) -> Result<()> {
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Ok(());
        }
        let Ok(entries) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let Ok(meta) = entry.metadata() else {
                continue;
            };
            let attrs = attributes(&meta);
            if attrs & ATTR_REPARSE != 0 {
                continue; // junctions and links: never followed (cloud placeholders are checked below)
            }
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
            if attrs & (ATTR_OFFLINE | ATTR_RECALL_ON_OPEN | ATTR_RECALL_ON_DATA_ACCESS) != 0 {
                report.online_only += 1;
                continue;
            }
            let size = meta.len();
            if size == 0 || size > kind.max_size() || (kind == Kind::Image && size < 2048) {
                continue;
            }
            let modified = meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                .map(|d| d.as_secs() as i64)
                .unwrap_or(0);
            out.push((path, size, modified, kind));
            ctrl.total.fetch_add(1, Ordering::Relaxed);
        }
    }
    Ok(())
}

#[cfg(windows)]
fn attributes(meta: &std::fs::Metadata) -> u32 {
    use std::os::windows::fs::MetadataExt;
    meta.file_attributes()
}

#[cfg(not(windows))]
fn attributes(meta: &std::fs::Metadata) -> u32 {
    if meta.file_type().is_symlink() {
        ATTR_REPARSE
    } else {
        0
    }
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

fn put_opt(w: &mut impl Write, s: Option<&str>) -> std::io::Result<()> {
    match s {
        None => w.write_all(&[0]),
        Some(s) => {
            w.write_all(&[1])?;
            put_str(w, s)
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

    fn opt(&mut self) -> Option<Option<String>> {
        match self.take(1)?[0] {
            0 => Some(None),
            1 => Some(Some(self.string()?)),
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
        };
        ContentIndex::build(prev, &opts, &BuildControl::default()).unwrap()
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
        assert!(pdf_doc.text.as_deref().unwrap().contains("4471"));
        assert!(idx
            .docs
            .iter()
            .find(|d| d.path.ends_with("notes.txt"))
            .unwrap()
            .text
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
        assert_eq!(find_word_ci("unbudgeted budget", "budget"), Some(11));
        assert_eq!(find_word_ci("unbudgeted", "budget"), Some(2));
    }
}
