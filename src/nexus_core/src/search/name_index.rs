//! Instant file-name search index.
//!
//! Every file and folder name under the indexed roots is kept in memory as a compact table (name, parent,
//! flags, size, modified time), so a query is a parallel scan over names: typically a few milliseconds for a
//! million entries. Whole NTFS drives are read from the Master File Table (the technique "Everything" uses),
//! which lists a drive in seconds; folders and non-NTFS drives are walked. The table is saved to a small
//! binary file so the index is available immediately the next time.
//!
//! Drives read from the Master File Table can be kept up to date from the NTFS change journal (see
//! [`NameIndex::apply_changes`]): creates are appended, deletes become tombstones (skipped everywhere and dropped
//! when the index is saved or compacted), renames rewrite the name, and a move into a folder created later
//! re-appends the moved subtree, so a parent always comes before its children in the table.

use super::activity;
use super::kinds;
use super::usn::{self, Journal, UsnChange};
use crate::{NexusError, Result};
use rayon::prelude::*;
use serde::Serialize;
use std::collections::HashMap;
use std::fs;
use std::io::{BufReader, BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::OnceLock;
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// Plan H10: problem finders over the index (a child module, so it reads the tables directly).
#[path = "problems.rs"]
mod problems;
pub use problems::{ProblemItem, ProblemList, ProblemOptions, ProblemReport, CROWDED, LONG_PATH};

const NONE: u32 = u32::MAX;
const FLAG_DIR: u8 = 1;
const FLAG_HIDDEN: u8 = 2;
const FLAG_SYSTEM: u8 = 4;
const FLAG_ROOT: u8 = 8;
const FLAG_NO_STAT: u8 = 16; // size/modified unknown (read from the MFT); filled in when shown
const FLAG_DELETED: u8 = 32; // removed by a live update; skipped everywhere, dropped on save
const UNKNOWN_TIME: i64 = i64::MIN;
/// Format 1: names, parents, flags, sizes, times.
const MAGIC_V1: &[u8; 8] = b"WFSIDX01";
/// Format 2 (1.9.0): also each entry's file reference number and each root's change-journal position.
const MAGIC: &[u8; 8] = b"WFSIDX02";
/// Plan H6: the compact format. The same header, then the entries as compressed columns (see `write_columns`).
const MAGIC_V3: &[u8; 8] = b"WFSIDX03";
/// 2.0: after the last entry, this marker and a checksum of everything before it. Files saved before it have
/// no footer and are still read; older readers stop after the last entry and never see it.
const FOOTER: &[u8; 8] = b"WFSEND02";

const ATTR_HIDDEN: u32 = 0x2;
const ATTR_SYSTEM: u32 = 0x4;
const ATTR_DIRECTORY: u32 = 0x10;
const ATTR_REPARSE: u32 = 0x400;

/// Cancellation and progress shared with the caller while an index is built.
#[derive(Default)]
pub struct BuildControl {
    pub cancel: AtomicBool,
    pub progress: AtomicU64,
}

/// How one root was indexed.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RootInfo {
    pub path: String,
    /// "mft" (read from the NTFS Master File Table) or "scan" (folder walk).
    pub method: String,
    pub entries: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    /// For drives read from the drive table: the change journal and the next change the index has not seen.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub journal: Option<Journal>,
    /// Why the change journal could not be used when the drive was read (not saved).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub journal_error: Option<String>,
}

/// One search hit.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Hit {
    pub path: String,
    pub name: String,
    pub folder: String,
    pub is_dir: bool,
    pub size: u64,
    /// Unix seconds; absent when unknown.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub modified: Option<i64>,
    /// True when the item was deleted or moved after the index was built.
    pub missing: bool,
}

/// Search results.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchOutcome {
    pub total: u64,
    pub ms: u64,
    pub results: Vec<Hit>,
}

/// Result order.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SortBy {
    /// Best name match first.
    #[default]
    Relevance,
    /// Largest first.
    Size,
    /// Most recently modified first.
    Modified,
}

impl SortBy {
    pub fn parse(text: &str) -> SortBy {
        match text.to_ascii_lowercase().as_str() {
            "size" | "largest" => SortBy::Size,
            "modified" | "newest" | "date" => SortBy::Modified,
            _ => SortBy::Relevance,
        }
    }
}

/// Parsed query. Terms are ANDed; see [`Query::parse`].
#[derive(Debug, Clone, Default, PartialEq)]
pub struct Query {
    pub terms: Vec<Term>,
    /// Terms joined by `OR`: each group needs one of its terms (`invoice OR receipt`). Groups are ANDed with each
    /// other and with [`Self::terms`].
    pub any_of: Vec<Vec<Term>>,
    pub extensions: Vec<String>,
    pub files_only: bool,
    pub folders_only: bool,
    /// Only items below this folder (`folder:C:\Projects`): lower case, `\` separators, no trailing `\`.
    pub under: Option<String>,
    /// Inclusive size range in bytes (`size:`). Folders use the total size of everything inside.
    pub size: Option<(u64, u64)>,
    /// Modified time range in Unix seconds, `[start, end)` (`dm:`).
    pub modified: Option<(i64, i64)>,
    /// `regex:` patterns on the name (case-insensitive).
    pub patterns: Vec<Pattern>,
    /// Plan H9: `kind:pictures;video` keeps files of those kinds (ids in [`super::kinds::KINDS`]), as Drive Atlas
    /// counts them.
    pub kinds: Vec<u8>,
    /// Set when part of the query could not be understood, e.g. a bad regex or size.
    pub error: Option<String>,
}

/// A compiled `regex:` term.
#[derive(Debug, Clone)]
pub struct Pattern {
    pub regex: regex::Regex,
    pub negate: bool,
}

impl PartialEq for Pattern {
    fn eq(&self, other: &Self) -> bool {
        self.negate == other.negate && self.regex.as_str() == other.regex.as_str()
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct Term {
    pub text: String,
    pub kind: TermKind,
    pub negate: bool,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum TermKind {
    /// Name contains the text.
    Contains,
    /// Whole name matches a pattern with `*` and `?`.
    Wildcard,
    /// Full path contains the text (the term had a `\` or `/`).
    Path,
}

impl Query {
    /// Parses a query. Rules (all case-insensitive):
    /// - words must all appear in the name: `tax 2024` finds `2024 Tax Return.pdf`;
    /// - `"quoted text"` is one term, spaces included;
    /// - `*` and `?` match the whole name: `*.iso`, `IMG_????.jpg`;
    /// - a term with `\` or `/` matches the full path: `projects\ readme`;
    /// - `!word` or `NOT word` excludes names containing word;
    /// - `invoice OR receipt` (or `invoice | receipt`) needs one of the words;
    /// - `ext:pdf;docx` keeps only those extensions; `file:` / `folder:` keep only files or folders;
    ///   `folder:C:\Projects` keeps only items below that folder;
    /// - `size:>1gb`, `size:<=500kb`, `size:10mb..2gb`, `size:empty` filter by size (folders: total size);
    /// - `dm:today`, `dm:yesterday`, `dm:thisweek`, `dm:7d` (last 7 days; also `h`, `w`, `m`, `y`),
    ///   `dm:2024`, `dm:2024-03`, `dm:>2024-01-15`, `dm:2024-01..2024-06` filter by modified date
    ///   (`dm:>30d` means older than 30 days);
    /// - `regex:^IMG_\d+\.jpe?g$` matches the name with a regular expression (`!regex:` excludes);
    /// - `kind:pictures;video` keeps files of those kinds (Drive Atlas kinds, or words like `photos`, `movies`).
    ///
    /// `OR` and `NOT` are operators only in capitals and outside quotes (`"OR"` and `or` are words).
    pub fn parse(text: &str) -> Query {
        let mut query = Query::default();
        // The terms joined by OR so far: one term is an ordinary term, more become a group.
        let mut chain: Vec<Term> = Vec::new();
        let mut or_next = false;
        let mut not_next = false;
        for (raw, quoted) in tokenize_marked(text) {
            if !quoted && (raw == "OR" || raw == "|" || raw == "||") {
                or_next = !chain.is_empty();
                continue;
            }
            if !quoted && raw == "NOT" {
                not_next = true;
                continue;
            }
            let negated = std::mem::take(&mut not_next);
            if negated
                && !raw.to_ascii_lowercase().starts_with("regex:")
                && apply_filter(&mut Query::default(), &raw)
            {
                query.error = Some(format!("NOT works before a word, not before {raw}"));
                continue;
            }
            let raw = if negated && !raw.starts_with('!') {
                format!("!{raw}")
            } else {
                raw
            };
            if apply_filter(&mut query, &raw) {
                continue;
            }
            let lower = raw.to_lowercase();
            let (negate, body) = match lower.strip_prefix('!') {
                Some(rest) if !rest.is_empty() => (true, rest.to_string()),
                _ => (false, lower),
            };
            if body.is_empty() {
                continue;
            }
            let kind = if body.contains('\\') || body.contains('/') {
                TermKind::Path
            } else if body.contains('*') || body.contains('?') {
                TermKind::Wildcard
            } else {
                TermKind::Contains
            };
            let text = if kind == TermKind::Path {
                body.replace('/', "\\")
            } else {
                body
            };
            let term = Term { text, kind, negate };
            if std::mem::take(&mut or_next) {
                chain.push(term);
            } else {
                query.end_chain(&mut chain);
                chain.push(term);
            }
        }
        query.end_chain(&mut chain);
        query
    }

    /// Files away the terms joined by OR: one term as an ordinary term, two or more as a group.
    fn end_chain(&mut self, chain: &mut Vec<Term>) {
        match chain.len() {
            0 => {}
            1 => self.terms.append(chain),
            _ => self.any_of.push(std::mem::take(chain)),
        }
    }

    pub fn is_empty(&self) -> bool {
        self.terms.iter().all(|t| t.negate)
            && self.any_of.iter().all(|g| g.iter().all(|t| t.negate))
            && self.extensions.is_empty()
            && self.kinds.is_empty()
            && !self.files_only
            && !self.folders_only
            && self.under.is_none()
            && self.size.is_none()
            && self.modified.is_none()
            && self.patterns.iter().all(|p| p.negate)
    }

    /// Whether an item passes the checks on its name and path (everything but size and date). `terms` are
    /// [`Self::terms`] in the order to try them; `lower_path` (the full path in lower case) is called at most once.
    pub(crate) fn name_matches(
        &self,
        terms: &[&Term],
        name: &str,
        is_dir: bool,
        mut lower_path: impl FnMut() -> String,
    ) -> bool {
        if (self.files_only && is_dir) || (self.folders_only && !is_dir) {
            return false;
        }
        if !self.extensions.is_empty() {
            if is_dir {
                return false;
            }
            let ext = name.rsplit_once('.').map(|(_, e)| e).unwrap_or("");
            if !self
                .extensions
                .iter()
                .any(|e| ext.eq_ignore_ascii_case(e) || ext.to_lowercase() == *e)
            {
                return false;
            }
        }
        let mut path: Option<String> = None;
        let mut hit = |t: &Term, path: &mut Option<String>| match t.kind {
            TermKind::Contains => contains_ci(name, &t.text),
            TermKind::Wildcard => wildcard_match(&t.text, name),
            TermKind::Path => path
                .get_or_insert_with(&mut lower_path)
                .contains(t.text.as_str()),
        };
        for t in terms {
            if hit(t, &mut path) == t.negate {
                return false;
            }
        }
        for group in &self.any_of {
            if !group.iter().any(|t| hit(t, &mut path) != t.negate) {
                return false;
            }
        }
        for p in &self.patterns {
            if p.regex.is_match(name) == p.negate {
                return false;
            }
        }
        if let Some(dir) = &self.under {
            let p = path.get_or_insert_with(&mut lower_path);
            if !below(p, dir) {
                return false;
            }
        }
        true
    }

    /// Whether one file or folder matches, from what is known of it (plan D13: a new file checked against a
    /// saved search). `path` is its full path; `modified` is in Unix seconds, None when unknown.
    pub fn matches_item(&self, path: &str, is_dir: bool, size: u64, modified: Option<i64>) -> bool {
        let path = path.replace('/', "\\");
        let trimmed = if path.len() > 3 {
            path.trim_end_matches('\\')
        } else {
            path.as_str()
        };
        let name = trimmed.rsplit('\\').next().unwrap_or(trimmed);
        let mut terms: Vec<&Term> = self.terms.iter().collect();
        terms.sort_by_key(|t| t.kind as u8);
        if !self.kinds.is_empty()
            && (is_dir || !self.kinds.contains(&kinds::kind_of_name(name, false)))
        {
            return false;
        }
        if !self.name_matches(&terms, name, is_dir, || trimmed.to_lowercase()) {
            return false;
        }
        if let Some((lo, hi)) = self.size {
            if size < lo || size > hi {
                return false;
            }
        }
        if let Some((from, to)) = self.modified {
            match modified {
                Some(m) if m >= from && m < to => {}
                _ => return false,
            }
        }
        true
    }
}

/// Whether lower-case `path` is below folder `dir` (lower case, no trailing `\`).
fn below(path: &str, dir: &str) -> bool {
    path.len() > dir.len() && path.starts_with(dir) && path[dir.len()..].starts_with('\\')
}

/// Applies one filter token to `query`: `ext:`, `file:`, `folder:` (with or without a folder), `size:`, `dm:`
/// (`modified:`) or `regex:` (`!regex:`). False when `raw` is not a filter. Shared with search inside files
/// (plan D3), so one query string means the same in both.
pub(crate) fn apply_filter(query: &mut Query, raw: &str) -> bool {
    let lower = raw.to_lowercase();
    if let Some(body) = lower.strip_prefix("size:") {
        match parse_size_filter(body) {
            Some(r) => query.size = Some(intersect(query.size, r)),
            None => query.error = Some(format!("Size not understood: {raw}")),
        }
        return true;
    }
    if let Some(body) = lower
        .strip_prefix("dm:")
        .or_else(|| lower.strip_prefix("modified:"))
    {
        match parse_date_filter(body, chrono::Local::now()) {
            Some(r) => query.modified = Some(intersect(query.modified, r)),
            None => query.error = Some(format!("Date not understood: {raw}")),
        }
        return true;
    }
    let (re_negate, re_body) = match raw.strip_prefix('!') {
        Some(rest) => (true, rest),
        None => (false, raw),
    };
    if re_body.len() > 6
        && re_body
            .get(..6)
            .is_some_and(|p| p.eq_ignore_ascii_case("regex:"))
    {
        match regex::RegexBuilder::new(&re_body[6..])
            .case_insensitive(true)
            .size_limit(1 << 20)
            .build()
        {
            Ok(regex) => query.patterns.push(Pattern {
                regex,
                negate: re_negate,
            }),
            Err(e) => query.error = Some(format!("Regular expression not valid: {e}")),
        }
        return true;
    }
    if lower == "file:" || lower == "files:" {
        query.files_only = true;
        return true;
    }
    if lower == "folder:" || lower == "folders:" {
        query.folders_only = true;
        return true;
    }
    if let Some(dir) = lower.strip_prefix("folder:") {
        let dir = dir.replace('/', "\\");
        let dir = dir.trim_end_matches('\\');
        if dir.is_empty() {
            query.error = Some(format!("Folder not understood: {raw}"));
        } else {
            query.under = Some(dir.to_owned());
        }
        return true;
    }
    if let Some(list) = lower
        .strip_prefix("kind:")
        .or_else(|| lower.strip_prefix("kinds:"))
    {
        for word in list.split([';', ',', '|']).filter(|w| !w.trim().is_empty()) {
            match kinds::kind_named(word) {
                Some(k) if !query.kinds.contains(&k) => query.kinds.push(k),
                Some(_) => {}
                None => {
                    query.error = Some(format!(
                        "Kind not understood: {word} (use one of: {})",
                        kinds::KINDS.join(", ")
                    ))
                }
            }
        }
        return true;
    }
    if let Some(list) = lower.strip_prefix("ext:") {
        query.extensions.extend(
            list.split([';', ',', '|'])
                .map(|e| {
                    e.trim()
                        .trim_start_matches("*.")
                        .trim_start_matches('.')
                        .to_string()
                })
                .filter(|e| !e.is_empty()),
        );
        return true;
    }
    false
}

fn intersect<T: Ord + Copy>(current: Option<(T, T)>, new: (T, T)) -> (T, T) {
    match current {
        Some((a, b)) => (a.max(new.0), b.min(new.1)),
        None => new,
    }
}

/// `1.5gb`, `200`, `10k` (1024-based units).
fn parse_size_value(s: &str) -> Option<u64> {
    let s = s.trim();
    let split = s
        .find(|c: char| !(c.is_ascii_digit() || c == '.'))
        .unwrap_or(s.len());
    let (num, unit) = s.split_at(split);
    let n: f64 = num.parse().ok()?;
    let mult: u64 = match unit.trim() {
        "" | "b" => 1,
        "k" | "kb" => 1 << 10,
        "m" | "mb" => 1 << 20,
        "g" | "gb" => 1 << 30,
        "t" | "tb" => 1 << 40,
        _ => return None,
    };
    (n >= 0.0).then_some((n * mult as f64) as u64)
}

/// Inclusive byte range for a `size:` value.
fn parse_size_filter(s: &str) -> Option<(u64, u64)> {
    if s == "empty" {
        return Some((0, 0));
    }
    if let Some((a, b)) = s.split_once("..") {
        let lo = if a.is_empty() {
            0
        } else {
            parse_size_value(a)?
        };
        let hi = if b.is_empty() {
            u64::MAX
        } else {
            parse_size_value(b)?
        };
        return Some((lo, hi));
    }
    if let Some(v) = s.strip_prefix(">=") {
        return Some((parse_size_value(v)?, u64::MAX));
    }
    if let Some(v) = s.strip_prefix("<=") {
        return Some((0, parse_size_value(v)?));
    }
    if let Some(v) = s.strip_prefix('>') {
        return Some((parse_size_value(v)?.saturating_add(1), u64::MAX));
    }
    if let Some(v) = s.strip_prefix('<') {
        let v = parse_size_value(v)?;
        return Some(if v == 0 { (1, 0) } else { (0, v - 1) });
    }
    let v = parse_size_value(s)?;
    Some((v, v))
}

/// Local midnight of a date as Unix seconds.
fn local_ts(date: chrono::NaiveDate) -> Option<i64> {
    use chrono::TimeZone;
    chrono::Local
        .from_local_datetime(&date.and_hms_opt(0, 0, 0)?)
        .earliest()
        .map(|t| t.timestamp())
}

/// `[start, end)` of an absolute date (`2024`, `2024-03`, `2024-03-15`) or named day/period.
fn date_interval(s: &str, now: chrono::DateTime<chrono::Local>) -> Option<(i64, i64)> {
    use chrono::{Datelike, Duration, NaiveDate};
    let today = now.date_naive();
    let day = |d: NaiveDate| Some((local_ts(d)?, local_ts(d + Duration::days(1))?));
    match s {
        "today" => return day(today),
        "yesterday" => return day(today - Duration::days(1)),
        "thisweek" => {
            let monday = today - Duration::days(today.weekday().num_days_from_monday() as i64);
            return Some((local_ts(monday)?, local_ts(monday + Duration::days(7))?));
        }
        "thismonth" => {
            let first = today.with_day(1)?;
            let next = first.checked_add_months(chrono::Months::new(1))?;
            return Some((local_ts(first)?, local_ts(next)?));
        }
        "thisyear" => {
            let first = NaiveDate::from_ymd_opt(today.year(), 1, 1)?;
            let next = NaiveDate::from_ymd_opt(today.year() + 1, 1, 1)?;
            return Some((local_ts(first)?, local_ts(next)?));
        }
        _ => {}
    }
    let parts: Vec<&str> = s.split(['-', '/', '.']).collect();
    let nums: Option<Vec<u32>> = parts.iter().map(|p| p.parse().ok()).collect();
    let nums = nums?;
    match nums.as_slice() {
        [y] if parts[0].len() == 4 => {
            let a = NaiveDate::from_ymd_opt(*y as i32, 1, 1)?;
            let b = NaiveDate::from_ymd_opt(*y as i32 + 1, 1, 1)?;
            Some((local_ts(a)?, local_ts(b)?))
        }
        [y, m] if parts[0].len() == 4 => {
            let a = NaiveDate::from_ymd_opt(*y as i32, *m, 1)?;
            let b = a.checked_add_months(chrono::Months::new(1))?;
            Some((local_ts(a)?, local_ts(b)?))
        }
        [y, m, d] if parts[0].len() == 4 => day(NaiveDate::from_ymd_opt(*y as i32, *m, *d)?),
        _ => None,
    }
}

/// `7d`, `12h`, `2w`, `6m`, `1y` as seconds.
fn relative_secs(s: &str) -> Option<i64> {
    let unit = s.chars().last()?;
    let n: i64 = s[..s.len() - unit.len_utf8()].parse().ok()?;
    let secs = match unit {
        'h' => 3_600,
        'd' => 86_400,
        'w' => 7 * 86_400,
        'm' => 30 * 86_400,
        'y' => 365 * 86_400,
        _ => return None,
    };
    n.checked_mul(secs).filter(|v| *v >= 0)
}

/// `[start, end)` in Unix seconds for a `dm:` value.
fn parse_date_filter(s: &str, now: chrono::DateTime<chrono::Local>) -> Option<(i64, i64)> {
    let (op, body) = ["<=", ">=", "<", ">"]
        .iter()
        .find_map(|op| s.strip_prefix(op).map(|b| (*op, b)))
        .unwrap_or(("", s));
    if let Some(secs) = relative_secs(body) {
        let cut = now.timestamp() - secs;
        return Some(match op {
            ">" | ">=" => (i64::MIN, cut), // older than
            _ => (cut, i64::MAX),          // within the last ...
        });
    }
    if op.is_empty() {
        if let Some((a, b)) = body.split_once("..") {
            let start = if a.is_empty() {
                i64::MIN
            } else {
                date_interval(a, now)?.0
            };
            let end = if b.is_empty() {
                i64::MAX
            } else {
                date_interval(b, now)?.1
            };
            return Some((start, end));
        }
    }
    let (start, end) = date_interval(body, now)?;
    Some(match op {
        ">" => (end, i64::MAX),
        ">=" => (start, i64::MAX),
        "<" => (i64::MIN, start),
        "<=" => (i64::MIN, end),
        _ => (start, end),
    })
}

/// Splits a query at spaces outside quotes; each token says whether it had quotes (then it is never an operator).
fn tokenize_marked(text: &str) -> Vec<(String, bool)> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    let mut had_quotes = false;
    for c in text.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                had_quotes = true;
            }
            c if c.is_whitespace() && !quoted => {
                if !current.is_empty() {
                    tokens.push((std::mem::take(&mut current), had_quotes));
                }
                had_quotes = false;
            }
            c => current.push(c),
        }
    }
    if !current.is_empty() {
        tokens.push((current, had_quotes));
    }
    tokens
}

/// Case-insensitive match of `name` against a lower-case `*` / `?` pattern.
pub fn wildcard_match(pattern: &str, name: &str) -> bool {
    if name.is_ascii() {
        return glob(pattern.as_bytes(), name.as_bytes(), |b| {
            b.to_ascii_lowercase()
        });
    }
    let p: Vec<char> = pattern.chars().collect();
    let n: Vec<char> = name.to_lowercase().chars().collect();
    glob(&p, &n, |c| c)
}

/// Case-insensitive substring test; `needle` must be lower-case. Allocation-free for ASCII names.
pub fn contains_ci(hay: &str, needle: &str) -> bool {
    if !hay.is_ascii() {
        return hay.to_lowercase().contains(needle);
    }
    let (h, n) = (hay.as_bytes(), needle.as_bytes());
    if n.is_empty() {
        return true;
    }
    if n.len() > h.len() {
        return false;
    }
    (0..=h.len() - n.len()).any(|s| {
        h[s..s + n.len()]
            .iter()
            .zip(n)
            .all(|(a, b)| a.to_ascii_lowercase() == *b)
    })
}

fn glob<T: PartialEq + Copy + From<u8>>(p: &[T], n: &[T], fold: impl Fn(T) -> T) -> bool {
    let star = T::from(b'*');
    let any = T::from(b'?');
    let (mut pi, mut ni) = (0usize, 0usize);
    let (mut star_at, mut mark) = (None::<usize>, 0usize);
    while ni < n.len() {
        if pi < p.len() && (p[pi] == any || p[pi] == fold(n[ni])) {
            pi += 1;
            ni += 1;
        } else if pi < p.len() && p[pi] == star {
            star_at = Some(pi);
            mark = ni;
            pi += 1;
        } else if let Some(s) = star_at {
            pi = s + 1;
            mark += 1;
            ni = mark;
        } else {
            return false;
        }
    }
    while pi < p.len() && p[pi] == star {
        pi += 1;
    }
    pi == p.len()
}

/// Tables with this many entries (names: eight times as many bytes) grow by a sixteenth instead of doubling.
const GROW_GENTLY_FROM: usize = 1 << 20;

/// The in-memory name table.
#[derive(Default, Clone)]
pub struct NameIndex {
    pub roots: Vec<RootInfo>,
    /// Unix seconds when the index was built.
    pub built: i64,
    pub build_ms: u64,
    /// Identifies one build (kept by live updates and their saves): tells "my own checkpoint" from "a newer
    /// index someone else built", even when both were built in the same second.
    pub build_id: u64,
    /// Bytes of `text` that belong to replaced names (reclaimed by compaction).
    dead_text: usize,
    /// All names; name i is `text[offsets[i]..offsets[i] + name_len[i]]` (a renamed entry's new name is
    /// appended, the old text stays until the index is compacted).
    text: String,
    offsets: Vec<u32>,
    name_len: Vec<u32>,
    /// File reference number (drive table) or walk key of each entry, for live updates.
    keys: Vec<u64>,
    parent: Vec<u32>,
    flags: Vec<u8>,
    size: Vec<u64>,
    mtime: Vec<i64>,
    /// Folder totals, computed on first use.
    totals: OnceLock<Totals>,
}

/// Total size and file count of everything inside each folder (files: their own size, count 1).
#[derive(Clone)]
struct Totals {
    size: Vec<u64>,
    files: Vec<u64>,
    /// Some file sizes are unknown (index read with the Windows enumeration API), so totals are low.
    incomplete: bool,
}

/// One row of a folder-size report.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FolderSize {
    pub path: String,
    pub name: String,
    pub is_dir: bool,
    /// Bytes; for folders, everything inside. Files with several names (hard links) count once per name.
    pub size: u64,
    /// Files inside (0 for a file).
    pub files: u64,
}

/// Folder-size report: the folder itself plus its children or its largest subfolders.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FolderReport {
    /// The folder the report is for; absent for "all indexed roots".
    #[serde(skip_serializing_if = "Option::is_none")]
    pub folder: Option<String>,
    pub size: u64,
    pub files: u64,
    /// False when some sizes were not in the index (they count as 0).
    pub complete: bool,
    pub ms: u64,
    pub results: Vec<FolderSize>,
}

/// Files that all have the same size: candidates for being duplicates (the caller compares their contents).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SizeGroup {
    pub size: u64,
    /// Full paths, at most the requested number per group.
    pub paths: Vec<String>,
    /// How many files have this size (can be more than `paths`).
    pub count: u64,
}

/// Same-size groups from the index, the ones that could waste the most space first.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SizeGroupReport {
    /// The folder the report is for; absent for the whole index.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub folder: Option<String>,
    pub groups: Vec<SizeGroup>,
    /// Groups found before the limit was applied.
    pub total_groups: u64,
    /// Files in those groups.
    pub total_files: u64,
    /// False when some sizes in this scope were not in the index (those files are not considered).
    pub complete: bool,
    /// Requested folders that are not in the index (not searched).
    pub missing: Vec<String>,
    pub ms: u64,
}

/// Size and file count of one kind of file (see [`kinds::KINDS`]).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct KindTotal {
    pub kind: &'static str,
    pub size: u64,
    pub files: u64,
}

/// One file type (extension) in a kind report.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TypeTotal {
    /// Lower-case extension without the dot; empty for files without one.
    pub ext: String,
    pub kind: &'static str,
    pub size: u64,
    pub files: u64,
    /// The largest file of this type.
    pub largest: u64,
    pub largest_path: String,
    /// Unix seconds of the newest file of this type (0 when unknown).
    pub newest: i64,
}

/// The kinds and types of one drive (indexed root) or folder.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct KindScope {
    pub path: String,
    /// Bytes of all files in it (the sizes the index knows).
    pub size: u64,
    pub files: u64,
    /// Every kind in display order, including kinds with no files.
    pub kinds: Vec<KindTotal>,
    /// The file types that take the most space, at most the number asked for.
    pub types: Vec<TypeTotal>,
    /// How many different file types there are (can be more than `types`).
    pub type_count: u64,
    /// Plan H3: age, copies and safe-to-clean bytes; only in [`NameIndex::child_kind_report`] (the space map).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub facts: Option<ScopeFacts>,
}

/// Plan H3: what else colours a space map box. Counts only files whose size the index knows.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ScopeFacts {
    /// Bytes last changed within 30 days, within a year, within 3 years, and earlier.
    pub ages: [u64; 4],
    /// Bytes in files of 1 MB or more that have another file of the same name and size in the index.
    pub copies: u64,
    /// Bytes in temporary files and caches (`Temp`, browser and shader caches, crash dumps, Windows Update
    /// downloads, the Recycle Bin, `.tmp` and `.dmp` files).
    pub cleanable: u64,
}

impl ScopeFacts {
    fn add(&mut self, other: &ScopeFacts) {
        for (a, b) in self.ages.iter_mut().zip(other.ages) {
            *a += b;
        }
        self.copies += other.copies;
        self.cleanable += other.cleanable;
    }
}

/// Smallest file counted as a copy (small files share names and sizes by chance: `desktop.ini`, icons).
const COPY_MIN: u64 = 1 << 20;

/// Folder names whose contents are temporary or a cache, so safe to clean (lower case).
const CLEAN_FOLDERS: &[&str] = &[
    "temp",
    "tmp",
    "$recycle.bin",
    "cache",
    "cache2",
    "caches",
    "code cache",
    "gpucache",
    "grshadercache",
    "shadercache",
    "dawncache",
    "dxcache",
    "d3dscache",
    "inetcache",
    "crashdumps",
    "_cacache",
];

/// What kinds of file take the space: per indexed root, or for one folder.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct KindReport {
    pub scopes: Vec<KindScope>,
    /// False when some sizes were not in the index (they count as 0).
    pub complete: bool,
    pub ms: u64,
}

#[derive(Clone, Copy, Default)]
struct TypeAgg {
    size: u64,
    files: u64,
    largest: u64,
    largest_at: u32,
    newest: i64,
    system_only: bool,
}

/// Raw record before parents are resolved.
pub(crate) struct Raw {
    pub key: u64,
    pub parent: u64,
    pub name: String,
    pub attrs: u32,
    pub size: u64,
    pub mtime: i64,
    /// size and mtime are known
    pub stat: bool,
}

/// Key -> record position. Keys from the MFT and the folder walk are dense, so a vector is used when possible.
enum Slots {
    Dense(Vec<u32>),
    Sparse(HashMap<u64, u32>),
}

impl Slots {
    fn new(records: &[Raw]) -> Slots {
        let max = records.iter().map(|r| r.key).max().unwrap_or(0);
        if max <= (records.len() as u64) * 4 + 1024 {
            let mut v = vec![NONE; max as usize + 1];
            for (i, r) in records.iter().enumerate() {
                v[r.key as usize] = i as u32;
            }
            Slots::Dense(v)
        } else {
            Slots::Sparse(
                records
                    .iter()
                    .enumerate()
                    .map(|(i, r)| (r.key, i as u32))
                    .collect(),
            )
        }
    }

    fn get(&self, key: u64) -> Option<u32> {
        match self {
            Slots::Dense(v) => v.get(key as usize).copied().filter(|&i| i != NONE),
            Slots::Sparse(m) => m.get(&key).copied(),
        }
    }
}

impl NameIndex {
    pub fn len(&self) -> usize {
        self.offsets.len()
    }

    pub fn is_empty(&self) -> bool {
        self.offsets.is_empty()
    }

    fn name(&self, i: u32) -> &str {
        let start = self.offsets[i as usize] as usize;
        &self.text[start..start + self.name_len[i as usize] as usize]
    }

    fn deleted(&self, i: u32) -> bool {
        self.flags[i as usize] & FLAG_DELETED != 0
    }

    /// Entries that are not deleted.
    pub fn live_len(&self) -> usize {
        self.flags.iter().filter(|f| *f & FLAG_DELETED == 0).count()
    }

    pub fn folder_count(&self) -> u64 {
        self.flags
            .iter()
            .filter(|f| *f & FLAG_DIR != 0 && *f & (FLAG_ROOT | FLAG_DELETED) == 0)
            .count() as u64
    }

    pub fn file_count(&self) -> u64 {
        self.flags
            .iter()
            .filter(|f| *f & (FLAG_DIR | FLAG_DELETED) == 0)
            .count() as u64
    }

    /// Builds an index of the given roots (drives such as `C:\` or folders). Nested roots are merged into
    /// the outer one. NTFS drive roots are read from the MFT when the process may open the volume
    /// (Administrator); otherwise, and for folders, the tree is walked without following junctions or links.
    pub fn build(roots: &[String], ctrl: &BuildControl) -> Result<NameIndex> {
        let start = Instant::now();
        let roots = normalize_roots(roots)?;
        let mut index = NameIndex::default();
        for root in &roots {
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            let before = index.len();
            let mut info = RootInfo {
                path: root.clone(),
                method: "scan".into(),
                entries: 0,
                error: None,
                journal: None,
                journal_error: None,
            };
            let mut done = false;
            if is_drive_root(root) && is_ntfs(root) {
                // Where the change journal is now, before the table is read: changes made while it is read are
                // replayed by live updates (applying one that is already in the table changes nothing).
                let journal = usn::Reader::open(root).and_then(|r| r.query());
                // Raw MFT first (fastest, with sizes, dates and hard links), then the Windows enumeration API.
                let records = super::mft_raw::read_volume(root, ctrl).or_else(|raw_err| {
                    if ctrl.cancel.load(Ordering::Relaxed) {
                        return Err(raw_err);
                    }
                    mft_records(root, ctrl).map_err(|_| raw_err)
                });
                match records {
                    Ok(records) => {
                        index.add_tree(root, records, 5);
                        info.method = "mft".into();
                        match journal {
                            Ok(j) => info.journal = Some(j),
                            Err(e) => info.journal_error = Some(e.to_string()),
                        }
                        done = true;
                    }
                    Err(e) => info.error = Some(format!("{e} — scanned folders instead")),
                }
            }
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            if !done {
                let records = walk_records(Path::new(root), ctrl);
                index.add_tree(root, records, 0);
            }
            info.entries = (index.len() - before).saturating_sub(1) as u64;
            index.roots.push(info);
        }
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(NexusError::Index("Cancelled".into()));
        }
        index.built = unix_now();
        index.build_id = new_build_id();
        index.build_ms = start.elapsed().as_millis() as u64;
        Ok(index)
    }

    /// Appends one root and its records. `root_key` is the key the records use for the root itself.
    fn add_tree(&mut self, root: &str, mut records: Vec<Raw>, root_key: u64) {
        records.retain(|r| r.key != root_key);
        let root_idx = self.push(root, NONE, FLAG_DIR | FLAG_ROOT, 0, UNKNOWN_TIME, root_key);
        let base = self.len() as u32;
        let slot = Slots::new(&records);
        // Resolve each record to a position; drop records whose parent chain does not reach the root
        // (NTFS metadata, orphans) and guard against cycles.
        const UNRESOLVED: u32 = u32::MAX - 1;
        const DROPPED: u32 = u32::MAX - 2;
        let mut keep = vec![UNRESOLVED; records.len()];
        let mut order: Vec<u32> = Vec::with_capacity(records.len());
        let mut stack: Vec<u32> = Vec::new();
        for i in 0..records.len() as u32 {
            if keep[i as usize] != UNRESOLVED {
                continue;
            }
            stack.clear();
            let mut cur = i;
            let outcome = loop {
                let state = keep[cur as usize];
                if state == DROPPED {
                    break false;
                }
                if state != UNRESOLVED {
                    break true;
                }
                if stack.len() > 4096 || stack.contains(&cur) {
                    break false;
                }
                stack.push(cur);
                let p = records[cur as usize].parent;
                if p == root_key {
                    break true;
                }
                match slot.get(p) {
                    Some(next) => cur = next,
                    None => break false,
                }
            };
            for &s in stack.iter().rev() {
                if outcome {
                    keep[s as usize] = 0; // placeholder: assigned below in parent-first order
                    order.push(s);
                } else {
                    keep[s as usize] = DROPPED;
                }
            }
        }
        // `order` lists parents before children; assign final positions.
        let mut position = vec![NONE; records.len()];
        for (n, &i) in order.iter().enumerate() {
            position[i as usize] = base + n as u32;
        }
        let bytes: usize = order.iter().map(|&i| records[i as usize].name.len()).sum();
        self.reserve(order.len(), bytes);
        for &i in &order {
            let r = &records[i as usize];
            let parent = if r.parent == root_key {
                root_idx
            } else {
                position[slot.get(r.parent).expect("resolved parent") as usize]
            };
            let mut flags = 0u8;
            if r.attrs & ATTR_DIRECTORY != 0 {
                flags |= FLAG_DIR;
            }
            if r.attrs & ATTR_HIDDEN != 0 {
                flags |= FLAG_HIDDEN;
            }
            if r.attrs & ATTR_SYSTEM != 0 {
                flags |= FLAG_SYSTEM;
            }
            if !r.stat {
                flags |= FLAG_NO_STAT;
            }
            self.push(&r.name, parent, flags, r.size, r.mtime, r.key);
        }
    }

    fn reserve(&mut self, n: usize, bytes: usize) {
        self.text.reserve_exact(bytes);
        self.offsets.reserve_exact(n);
        self.name_len.reserve_exact(n);
        self.keys.reserve_exact(n);
        self.parent.reserve_exact(n);
        self.flags.reserve_exact(n);
        self.size.reserve_exact(n);
        self.mtime.reserve_exact(n);
    }

    fn push(&mut self, name: &str, parent: u32, flags: u8, size: u64, mtime: i64, key: u64) -> u32 {
        // Large tables grow by a sixteenth, not by doubling (plan B14: the first file live updates added to a
        // loaded 7-million-entry index doubled every table, 400 MB more for a handful of new names).
        let n = self.offsets.len();
        if n == self.offsets.capacity() && n >= GROW_GENTLY_FROM {
            self.reserve(n / 16, 0);
        }
        let t = self.text.len();
        if t + name.len() > self.text.capacity() && t >= GROW_GENTLY_FROM * 8 {
            self.text.reserve_exact(t / 16 + name.len());
        }
        let idx = self.offsets.len() as u32;
        // Names are stored back to back; offsets are u32, so the table holds up to 4 GB of names.
        self.offsets
            .push(self.text.len().min(u32::MAX as usize) as u32);
        self.name_len.push(name.len() as u32);
        self.text.push_str(name);
        self.keys.push(key);
        self.parent.push(parent);
        self.flags.push(flags);
        self.size.push(size);
        self.mtime.push(mtime);
        idx
    }

    /// Full path of an entry.
    pub fn full_path(&self, idx: u32) -> String {
        let mut chain = Vec::new();
        let mut cur = idx;
        while cur != NONE && chain.len() < 4096 {
            chain.push(cur);
            cur = self.parent[cur as usize];
        }
        let mut path = String::new();
        for &i in chain.iter().rev() {
            if !path.is_empty() && !path.ends_with('\\') {
                path.push('\\');
            }
            path.push_str(self.name(i));
        }
        path
    }

    fn lower_path(&self, idx: u32) -> String {
        self.full_path(idx).to_lowercase()
    }

    /// Folder totals in one pass: parents always come before their children in the table.
    fn totals(&self) -> &Totals {
        self.totals.get_or_init(|| {
            let n = self.len();
            let mut size = vec![0u64; n];
            let mut files = vec![0u64; n];
            let mut incomplete = false;
            for i in (0..n).rev() {
                let flags = self.flags[i];
                if flags & FLAG_DELETED != 0 {
                    continue;
                }
                if flags & FLAG_DIR == 0 {
                    size[i] = self.size[i];
                    files[i] = 1;
                    if flags & FLAG_NO_STAT != 0 {
                        incomplete = true;
                    }
                }
                let p = self.parent[i];
                if p != NONE && (p as usize) < i {
                    size[p as usize] = size[p as usize].saturating_add(size[i]);
                    files[p as usize] += files[i];
                }
            }
            Totals {
                size,
                files,
                incomplete,
            }
        })
    }

    /// Size used for filters and sorting: folders use their total, unknown file sizes are read from disk.
    fn size_of(&self, i: u32) -> u64 {
        let flags = self.flags[i as usize];
        if flags & FLAG_DIR != 0 {
            return self.totals().size[i as usize];
        }
        if flags & FLAG_NO_STAT != 0 {
            return fs::symlink_metadata(long_path(&self.full_path(i)))
                .map(|m| m.len())
                .unwrap_or(0);
        }
        self.size[i as usize]
    }

    /// Modified time, read from disk when the index does not have it.
    fn mtime_of(&self, i: u32) -> i64 {
        let m = self.mtime[i as usize];
        if m == UNKNOWN_TIME && self.flags[i as usize] & FLAG_NO_STAT != 0 {
            return fs::symlink_metadata(long_path(&self.full_path(i)))
                .and_then(|m| m.modified())
                .map(to_unix)
                .unwrap_or(UNKNOWN_TIME);
        }
        m
    }

    /// Position of an indexed folder (or root) by path, case-insensitive.
    fn find_folder(&self, path: &str) -> Option<u32> {
        let mut target = path.trim().replace('/', "\\").to_lowercase();
        if target.len() == 2 && target.ends_with(':') {
            target.push('\\');
        }
        if target.len() > 3 {
            while target.ends_with('\\') {
                target.pop();
            }
        }
        let last = target.rsplit('\\').next().unwrap_or("").to_string();
        (0..self.len() as u32).into_par_iter().find_any(|&i| {
            let flags = self.flags[i as usize];
            if flags & FLAG_DIR == 0 || flags & FLAG_DELETED != 0 {
                return false;
            }
            if flags & FLAG_ROOT != 0 {
                return self.name(i).to_lowercase() == target;
            }
            self.name(i).to_lowercase() == last && self.lower_path(i) == target
        })
    }

    fn folder_row(&self, i: u32) -> FolderSize {
        let t = self.totals();
        FolderSize {
            path: self.full_path(i),
            name: self.name(i).to_string(),
            is_dir: self.flags[i as usize] & FLAG_DIR != 0,
            size: t.size[i as usize],
            files: if self.flags[i as usize] & FLAG_DIR != 0 {
                t.files[i as usize]
            } else {
                0
            },
        }
    }

    /// Folder sizes from the index, without touching the disk.
    /// - `largest == false`: what takes the space directly inside `folder` (files and subfolders), or
    ///   the indexed roots when `folder` is `None`;
    /// - `largest == true`: the largest folders anywhere under `folder` (or the whole index).
    pub fn folder_sizes(
        &self,
        folder: Option<&str>,
        largest: bool,
        limit: usize,
    ) -> Result<FolderReport> {
        let start = Instant::now();
        let t = self.totals();
        let target = match folder.filter(|f| !f.trim().is_empty()) {
            Some(f) => Some(self.find_folder(f).ok_or_else(|| {
                NexusError::InvalidPath(format!("{f} is not a folder in the search index"))
            })?),
            None => None,
        };
        let under = |mut i: u32| -> bool {
            let Some(target) = target else { return true };
            let mut depth = 0;
            while i != NONE && depth < 4096 {
                if i == target {
                    return true;
                }
                i = self.parent[i as usize];
                depth += 1;
            }
            false
        };
        let mut rows: Vec<(u64, u32)> = (0..self.len() as u32)
            .into_par_iter()
            .filter(|&i| {
                let flags = self.flags[i as usize];
                let p = self.parent[i as usize];
                if flags & FLAG_DELETED != 0 {
                    return false;
                }
                if largest {
                    flags & FLAG_DIR != 0 && flags & FLAG_ROOT == 0 && Some(i) != target && under(i)
                } else {
                    match target {
                        Some(tg) => p == tg,
                        None => flags & FLAG_ROOT != 0,
                    }
                }
            })
            .map(|i| (u64::MAX - t.size[i as usize], i))
            .collect();
        let limit = limit.clamp(1, 10_000);
        if rows.len() > limit {
            rows.select_nth_unstable(limit - 1);
            rows.truncate(limit);
        }
        rows.sort_unstable();
        let (size, files) = match target {
            Some(i) => (t.size[i as usize], t.files[i as usize]),
            None => self
                .flags
                .iter()
                .enumerate()
                .filter(|(_, f)| **f & FLAG_ROOT != 0 && **f & FLAG_DELETED == 0)
                .fold((0u64, 0u64), |(s, n), (i, _)| {
                    (s.saturating_add(t.size[i]), n + t.files[i])
                }),
        };
        Ok(FolderReport {
            folder: target.map(|i| self.full_path(i)),
            size,
            files,
            complete: !t.incomplete,
            ms: start.elapsed().as_millis() as u64,
            results: rows.iter().map(|&(_, i)| self.folder_row(i)).collect(),
        })
    }

    /// Groups the files under `folders` (or the whole index when empty) by size, keeping sizes shared by two or
    /// more files of at least `min_size` bytes: the only files that can be duplicates of each other. Groups are
    /// ordered by the space they could waste (size times (count - 1)), at most `limit` groups and `max_paths`
    /// paths per group. Folders that are not in the index are listed in `missing`. Nothing is read from the disk.
    pub fn size_groups(
        &self,
        folders: &[String],
        min_size: u64,
        limit: usize,
        max_paths: usize,
    ) -> Result<SizeGroupReport> {
        let start = Instant::now();
        let mut targets = Vec::new();
        let mut missing = Vec::new();
        for f in folders.iter().filter(|f| !f.trim().is_empty()) {
            match self.find_folder(f) {
                Some(i) => targets.push(i),
                None => missing.push(f.clone()),
            }
        }
        if !folders.is_empty() && targets.is_empty() {
            return Err(NexusError::InvalidPath(format!(
                "{} is not a folder in the search index",
                missing.join(", ")
            )));
        }
        let under = |mut i: u32| -> bool {
            if targets.is_empty() {
                return true;
            }
            let mut depth = 0;
            while i != NONE && depth < 4096 {
                if targets.contains(&i) {
                    return true;
                }
                i = self.parent[i as usize];
                depth += 1;
            }
            false
        };
        // Files in scope; sizes that are not in the index make the report incomplete (only for this scope).
        let scoped: Vec<(u64, u32, bool)> = (0..self.len() as u32)
            .into_par_iter()
            .filter(|&i| self.flags[i as usize] & (FLAG_DIR | FLAG_DELETED) == 0 && under(i))
            .map(|i| {
                let unknown = self.flags[i as usize] & FLAG_NO_STAT != 0;
                (self.size[i as usize], i, unknown)
            })
            .collect();
        let incomplete = scoped.iter().any(|&(_, _, unknown)| unknown);
        let mut by_size: HashMap<u64, Vec<u32>> = HashMap::new();
        for (size, i, unknown) in scoped {
            if !unknown && size >= min_size {
                by_size.entry(size).or_default().push(i);
            }
        }
        let mut groups: Vec<(u64, Vec<u32>)> =
            by_size.into_iter().filter(|(_, v)| v.len() > 1).collect();
        let total_groups = groups.len() as u64;
        let total_files = groups.iter().map(|(_, v)| v.len() as u64).sum();
        let waste = |g: &(u64, Vec<u32>)| g.0.saturating_mul(g.1.len() as u64 - 1);
        groups.sort_unstable_by(|a, b| waste(b).cmp(&waste(a)).then(b.0.cmp(&a.0)));
        groups.truncate(limit.clamp(1, 100_000));
        let max_paths = max_paths.clamp(2, 10_000);
        Ok(SizeGroupReport {
            folder: (targets.len() == 1).then(|| self.full_path(targets[0])),
            groups: groups
                .into_iter()
                .map(|(size, members)| SizeGroup {
                    size,
                    count: members.len() as u64,
                    paths: members
                        .iter()
                        .take(max_paths)
                        .map(|&i| self.full_path(i))
                        .collect(),
                })
                .collect(),
            total_groups,
            total_files,
            complete: !incomplete,
            missing,
            ms: start.elapsed().as_millis() as u64,
        })
    }

    /// What kinds of file (documents, pictures, video, ...) and which file types take the space: one scope per
    /// indexed root, or one scope for `folder`. At most `max_types` types per scope, largest first. Answered from
    /// the index alone; nothing is read from the disk.
    pub fn kind_report(&self, folder: Option<&str>, max_types: usize) -> Result<KindReport> {
        self.kind_report_of(folder, max_types, false)
    }

    /// [`Self::kind_report`] with one scope per item directly inside `folder` (each subfolder and each file; the
    /// indexed roots when `folder` is `None`), in one pass: what colours a space map by kind.
    pub fn child_kind_report(&self, folder: Option<&str>, max_types: usize) -> Result<KindReport> {
        self.kind_report_of(folder, max_types, true)
    }

    fn kind_report_of(
        &self,
        folder: Option<&str>,
        max_types: usize,
        children: bool,
    ) -> Result<KindReport> {
        let start = Instant::now();
        let n = self.len();
        let roots = || -> Vec<u32> {
            (0..n as u32)
                .filter(|&i| self.flags[i as usize] & FLAG_ROOT != 0 && !self.deleted(i))
                .collect()
        };
        let targets: Vec<u32> = match folder.filter(|f| !f.trim().is_empty()) {
            Some(f) => {
                let at = self.find_folder(f).ok_or_else(|| {
                    NexusError::InvalidPath(format!("{f} is not a folder in the search index"))
                })?;
                if children {
                    (0..n as u32)
                        .into_par_iter()
                        .filter(|&i| self.parent[i as usize] == at && !self.deleted(i) && i != at)
                        .collect()
                } else {
                    vec![at]
                }
            }
            None => roots(),
        };
        // The scope of every entry (which target it is under), found once by walking up and remembering.
        const UNKNOWN: u32 = u32::MAX - 1;
        let mut scope = vec![UNKNOWN; n];
        for (s, &t) in targets.iter().enumerate() {
            scope[t as usize] = s as u32;
        }
        let mut trail: Vec<u32> = Vec::new();
        for i in 0..n as u32 {
            let mut at = i;
            let mut found = NONE;
            trail.clear();
            while trail.len() < 4096 {
                if at == NONE {
                    break;
                }
                let known = scope[at as usize];
                if known != UNKNOWN {
                    found = known;
                    break;
                }
                trail.push(at);
                at = self.parent[at as usize];
            }
            for &t in &trail {
                scope[t as usize] = found;
            }
        }

        type Aggs = HashMap<(u32, [u8; 12]), TypeAgg>;
        let merge = |mut a: Aggs, b: Aggs| {
            for (k, v) in b {
                let e = a.entry(k).or_insert(TypeAgg {
                    system_only: true,
                    ..Default::default()
                });
                e.size += v.size;
                e.files += v.files;
                if v.largest > e.largest || e.files == v.files {
                    e.largest = v.largest;
                    e.largest_at = v.largest_at;
                }
                e.newest = e.newest.max(v.newest);
                e.system_only &= v.system_only;
            }
            a
        };
        let incomplete = AtomicBool::new(false);
        let aggs: Aggs = (0..n as u32)
            .into_par_iter()
            .fold(Aggs::new, |mut m, i| {
                let flags = self.flags[i as usize];
                let s = scope[i as usize];
                if flags & (FLAG_DIR | FLAG_DELETED) != 0 || s == NONE || s == UNKNOWN {
                    return m;
                }
                let known = flags & FLAG_NO_STAT == 0;
                if !known {
                    incomplete.store(true, Ordering::Relaxed);
                }
                let size = if known { self.size[i as usize] } else { 0 };
                let e = m
                    .entry((s, kinds::ext_key(self.name(i))))
                    .or_insert(TypeAgg {
                        system_only: true,
                        largest_at: i,
                        ..Default::default()
                    });
                e.size += size;
                e.files += 1;
                if size > e.largest {
                    e.largest = size;
                    e.largest_at = i;
                }
                if known {
                    e.newest = e.newest.max(self.mtime[i as usize]);
                }
                e.system_only &= flags & FLAG_SYSTEM != 0;
                m
            })
            .reduce(Aggs::new, merge);

        let max_types = max_types.clamp(1, 10_000);
        let mut scopes: Vec<KindScope> = targets
            .iter()
            .map(|&t| KindScope {
                path: self.full_path(t),
                size: 0,
                files: 0,
                kinds: kinds::KINDS
                    .iter()
                    .map(|k| KindTotal {
                        kind: k,
                        size: 0,
                        files: 0,
                    })
                    .collect(),
                types: Vec::new(),
                type_count: 0,
                facts: None,
            })
            .collect();
        if children {
            for (s, f) in scopes
                .iter_mut()
                .zip(self.scope_facts(&scope, targets.len()))
            {
                s.facts = Some(f);
            }
        }
        let mut per_scope: Vec<Vec<([u8; 12], TypeAgg)>> = vec![Vec::new(); scopes.len()];
        for ((s, key), agg) in aggs {
            per_scope[s as usize].push((key, agg));
        }
        for (scope, mut types) in scopes.iter_mut().zip(per_scope) {
            types.sort_unstable_by(|a, b| {
                b.1.size
                    .cmp(&a.1.size)
                    .then(b.1.files.cmp(&a.1.files))
                    .then(a.0.cmp(&b.0))
            });
            scope.type_count = types.len() as u64;
            for (key, agg) in &types {
                let ext = kinds::key_str(key);
                let kind = kinds::kind_of(ext, agg.system_only) as usize;
                scope.size += agg.size;
                scope.files += agg.files;
                scope.kinds[kind].size += agg.size;
                scope.kinds[kind].files += agg.files;
                if scope.types.len() < max_types {
                    scope.types.push(TypeTotal {
                        ext: ext.to_owned(),
                        kind: kinds::KINDS[kind],
                        size: agg.size,
                        files: agg.files,
                        largest: agg.largest,
                        largest_path: self.full_path(agg.largest_at),
                        newest: agg.newest,
                    });
                }
            }
        }
        Ok(KindReport {
            scopes,
            complete: !incomplete.load(Ordering::Relaxed),
            ms: start.elapsed().as_millis() as u64,
        })
    }

    /// Plan H3: [`ScopeFacts`] of each scope (`scope[i]` is the scope entry `i` is under, or past `count`).
    fn scope_facts(&self, scope: &[u32], count: usize) -> Vec<ScopeFacts> {
        let n = self.len();
        let counted = |i: usize| {
            self.flags[i] & (FLAG_DIR | FLAG_DELETED | FLAG_NO_STAT) == 0
                && (scope[i] as usize) < count
        };
        let name_key = |i: usize| {
            (
                self.size[i],
                xxhash_rust::xxh3::xxh3_64(self.name(i as u32).to_lowercase().as_bytes()),
            )
        };

        // Copies: files of 1 MB or more by name and size, over the whole index.
        let copies: HashMap<(u64, u64), u32> = (0..n)
            .into_par_iter()
            .filter(|&i| {
                self.flags[i] & (FLAG_DIR | FLAG_DELETED | FLAG_NO_STAT) == 0
                    && self.size[i] >= COPY_MIN
            })
            .fold(HashMap::new, |mut m, i| {
                *m.entry(name_key(i)).or_insert(0) += 1;
                m
            })
            .reduce(HashMap::new, |mut a, b| {
                for (k, v) in b {
                    *a.entry(k).or_insert(0) += v;
                }
                a
            });

        // Safe to clean: inside a folder named like a temporary folder or cache, found once per folder.
        const NO: u8 = 1;
        const YES: u8 = 2;
        let mut clean = vec![0u8; n];
        let mut trail: Vec<u32> = Vec::new();
        for i in 0..n as u32 {
            let mut at = i;
            let mut found = NO;
            trail.clear();
            while at != NONE && trail.len() < 4096 {
                let known = clean[at as usize];
                if known != 0 {
                    found = known;
                    break;
                }
                if self.flags[at as usize] & FLAG_DIR != 0 && self.is_clean_folder(at) {
                    clean[at as usize] = YES;
                    found = YES;
                    break;
                }
                trail.push(at);
                at = self.parent[at as usize];
            }
            for &t in &trail {
                clean[t as usize] = found;
            }
        }

        let now = unix_now();
        let band = |mtime: i64| -> usize {
            const DAY: i64 = 86_400;
            match now - mtime {
                d if d < 30 * DAY => 0,
                d if d < 365 * DAY => 1,
                d if d < 3 * 365 * DAY => 2,
                _ => 3,
            }
        };
        (0..n)
            .into_par_iter()
            .filter(|&i| counted(i))
            .fold(
                || vec![ScopeFacts::default(); count],
                |mut f, i| {
                    let size = self.size[i];
                    let e = &mut f[scope[i] as usize];
                    e.ages[band(self.mtime[i])] += size;
                    if size >= COPY_MIN && copies.get(&name_key(i)).is_some_and(|&c| c > 1) {
                        e.copies += size;
                    }
                    let name = self.name(i as u32).as_bytes();
                    let ext = |x: &[u8]| {
                        name.len() > x.len() && name[name.len() - x.len()..].eq_ignore_ascii_case(x)
                    };
                    if clean[i] == YES || ext(b".tmp") || ext(b".dmp") {
                        e.cleanable += size;
                    }
                    f
                },
            )
            .reduce(
                || vec![ScopeFacts::default(); count],
                |mut a, b| {
                    for (x, y) in a.iter_mut().zip(&b) {
                        x.add(y);
                    }
                    a
                },
            )
    }

    /// A folder whose contents are temporary or a cache ([`CLEAN_FOLDERS`], and Windows Update's
    /// `SoftwareDistribution\Download`).
    fn is_clean_folder(&self, i: u32) -> bool {
        let name = self.name(i).to_lowercase();
        if CLEAN_FOLDERS.contains(&name.as_str()) {
            return true;
        }
        let parent = self.parent[i as usize];
        name == "download"
            && parent != NONE
            && self
                .name(parent)
                .eq_ignore_ascii_case("softwaredistribution")
    }

    /// Runs a query. Results are ranked: exact name, then names starting with the first term, then names
    /// where it starts a word, then anywhere; ties go to shorter names.
    pub fn search(&self, query: &Query, limit: usize) -> SearchOutcome {
        self.search_sorted(query, limit, SortBy::Relevance)
    }

    /// Runs a query with a chosen order. With [`SortBy::Size`] or [`SortBy::Modified`] an empty query
    /// matches everything, e.g. the largest files of all indexed drives.
    pub fn search_sorted(&self, query: &Query, limit: usize, sort: SortBy) -> SearchOutcome {
        self.search_ranked(query, limit, sort, false).0
    }

    /// [`search_sorted`](Self::search_sorted) that also returns each hit's order key (lower comes first; keys of
    /// different indexes compare, so results of several indexes can be merged). With `offline` the disk is never
    /// touched: sizes and dates are the stored ones and nothing is marked missing (plan Z7: the catalog of a drive
    /// that is not connected, or whose letter now belongs to another drive).
    pub fn search_ranked(
        &self,
        query: &Query,
        limit: usize,
        sort: SortBy,
        offline: bool,
    ) -> (SearchOutcome, Vec<u64>) {
        let start = Instant::now();
        if query.is_empty() && sort == SortBy::Relevance {
            return (
                SearchOutcome {
                    total: 0,
                    ms: 0,
                    results: Vec::new(),
                },
                Vec::new(),
            );
        }
        let first = query
            .terms
            .iter()
            .chain(query.any_of.iter().flatten())
            .find(|t| !t.negate && t.kind == TermKind::Contains)
            .map(|t| t.text.as_str());
        // Cheap checks first: building a full path is the expensive part.
        let mut terms: Vec<&Term> = query.terms.iter().collect();
        terms.sort_by_key(|t| t.kind as u8);
        let mut matches: Vec<(u64, u32)> = (0..self.len() as u32)
            .into_par_iter()
            .filter_map(|i| {
                let flags = self.flags[i as usize];
                if flags & (FLAG_ROOT | FLAG_DELETED) != 0 {
                    return None;
                }
                let is_dir = flags & FLAG_DIR != 0;
                let name = self.name(i);
                if !query.kinds.is_empty()
                    && (is_dir
                        || !query
                            .kinds
                            .contains(&kinds::kind_of_name(name, flags & FLAG_SYSTEM != 0)))
                {
                    return None;
                }
                if !query.name_matches(&terms, name, is_dir, || self.lower_path(i)) {
                    return None;
                }
                // Size and date last: for some indexes they are read from disk.
                let mut size = None;
                if let Some((lo, hi)) = query.size {
                    let s = self.size_at(i, offline);
                    if s < lo || s > hi {
                        return None;
                    }
                    size = Some(s);
                }
                let mut mtime = None;
                if let Some((from, to)) = query.modified {
                    let m = self.mtime_at(i, offline);
                    if m == UNKNOWN_TIME || m < from || m >= to {
                        return None;
                    }
                    mtime = Some(m);
                }
                match sort {
                    SortBy::Size => {
                        // "Largest first" means largest files; folders rank by their total size only
                        // when the query asks for folders (`folder:`).
                        let s = if is_dir && !query.folders_only {
                            0
                        } else {
                            size.unwrap_or_else(|| self.size_at(i, offline))
                        };
                        return Some((u64::MAX - s, i));
                    }
                    SortBy::Modified => {
                        let m = mtime.unwrap_or_else(|| self.mtime_at(i, offline));
                        let key = if m == UNKNOWN_TIME {
                            u64::MAX
                        } else {
                            (i64::MAX - m) as u64
                        };
                        return Some((key, i));
                    }
                    SortBy::Relevance => {}
                }
                let name = name.to_lowercase(); // matches only: ranking needs the folded name
                let name = name.as_str();
                let rank: u64 = match first {
                    Some(t) if name == t => 0,
                    Some(t) if name.starts_with(t) => 1,
                    Some(t)
                        if name.match_indices(t).any(|(at, _)| {
                            name[..at]
                                .chars()
                                .next_back()
                                .is_some_and(|c| !c.is_alphanumeric())
                        }) =>
                    {
                        2
                    }
                    Some(_) => 3,
                    None => 1,
                };
                Some(((rank << 32) | name.chars().count() as u64, i))
            })
            .collect();
        let total = matches.len() as u64;
        let limit = limit.clamp(1, 10_000);
        if matches.len() > limit {
            matches.select_nth_unstable(limit - 1);
            matches.truncate(limit);
        }
        matches.sort_unstable();
        let results = matches
            .par_iter()
            .map(|&(_, i)| {
                if offline {
                    self.stored_hit(i)
                } else {
                    self.hit(i)
                }
            })
            .collect();
        let keys = matches.iter().map(|&(k, _)| k).collect();
        (
            SearchOutcome {
                total,
                ms: start.elapsed().as_millis() as u64,
                results,
            },
            keys,
        )
    }

    /// Size for searching: the stored one when `offline`.
    fn size_at(&self, i: u32, offline: bool) -> u64 {
        if offline && self.flags[i as usize] & FLAG_DIR == 0 {
            return self.size[i as usize];
        }
        self.size_of(i)
    }

    /// Modified time for searching: the stored one when `offline`.
    fn mtime_at(&self, i: u32, offline: bool) -> i64 {
        if offline {
            return self.mtime[i as usize];
        }
        self.mtime_of(i)
    }

    /// A hit from the table alone, without looking at the disk.
    fn stored_hit(&self, idx: u32) -> Hit {
        let flags = self.flags[idx as usize];
        let is_dir = flags & FLAG_DIR != 0;
        let modified = self.mtime[idx as usize];
        Hit {
            name: self.name(idx).to_string(),
            path: self.full_path(idx),
            folder: self.full_path(self.parent[idx as usize]),
            is_dir,
            size: if is_dir {
                self.totals().size[idx as usize]
            } else {
                self.size[idx as usize]
            },
            modified: (modified != UNKNOWN_TIME).then_some(modified),
            missing: false,
        }
    }

    fn hit(&self, idx: u32) -> Hit {
        let path = self.full_path(idx);
        let folder = self.full_path(self.parent[idx as usize]);
        let flags = self.flags[idx as usize];
        let mut size = self.size[idx as usize];
        let mut modified = self.mtime[idx as usize];
        let mut missing = false;
        if flags & FLAG_NO_STAT != 0 {
            match fs::symlink_metadata(long_path(&path)) {
                Ok(meta) => {
                    size = if meta.is_dir() { 0 } else { meta.len() };
                    modified = meta.modified().map(to_unix).unwrap_or(UNKNOWN_TIME);
                }
                Err(_) => missing = true,
            }
        } else if fs::symlink_metadata(long_path(&path)).is_err() {
            missing = true;
        }
        if flags & FLAG_DIR != 0 {
            size = self.totals().size[idx as usize];
        }
        Hit {
            name: self.name(idx).to_string(),
            path,
            folder,
            is_dir: flags & FLAG_DIR != 0,
            size,
            modified: (modified != UNKNOWN_TIME).then_some(modified),
            missing,
        }
    }

    /// Saves the index to a file (written to a temporary file first, then moved into place).
    pub fn save(&self, file: &Path) -> Result<()> {
        self.save_checked(file, false).map(|_| ())
    }

    /// Saves under a lock shared by every process that saves this file. With `only_own_build`, the save is a
    /// checkpoint of this build: it is skipped (returns `Ok(false)`) when the file now holds another build, so a
    /// newer index saved by another program is never overwritten by an older one.
    pub fn save_checked(&self, file: &Path, only_own_build: bool) -> Result<bool> {
        self.save_replacing(file, only_own_build, None)
    }

    /// [`save_checked`](Self::save_checked) that may also write over the build `or_replacing`: the build the file
    /// held when this build's own first save failed (a full disk, plan S4), so a later checkpoint saves it once
    /// there is room instead of taking the old file for a newer one.
    pub fn save_replacing(
        &self,
        file: &Path,
        only_own_build: bool,
        or_replacing: Option<u64>,
    ) -> Result<bool> {
        if let Some(dir) = file.parent() {
            fs::create_dir_all(dir)?;
        }
        let _lock = SaveLock::acquire(file)?;
        if only_own_build && file.exists() {
            let held = saved_build_id(file);
            if held != Some(self.build_id) && (or_replacing.is_none() || held != or_replacing) {
                return Ok(false);
            }
        }
        self.write_file(file)?;
        Ok(true)
    }

    fn write_file(&self, file: &Path) -> Result<()> {
        // Per-process temp name: the app and the MCP server can save at the same time without
        // writing into each other's half-finished file.
        let tmp = file.with_extension(format!("{}.tmp", std::process::id()));
        let written = (|| -> Result<()> {
            let mut w =
                self.write_to(BufWriter::with_capacity(1 << 20, fs::File::create(&tmp)?))?;
            w.flush()?;
            // On disk before it replaces the old file, so a power cut leaves the old index or the new one.
            w.get_ref().sync_all()?;
            Ok(())
        })();
        if let Err(e) = written.and_then(|()| fs::rename(&tmp, file).map_err(Into::into)) {
            // A half-written file would hold what room is left on a full disk until the next start (plan S4).
            let _ = fs::remove_file(&tmp);
            return Err(e);
        }
        Ok(())
    }

    /// Writes the index in the current file format (header, compressed columns, checksum) to `w` and gives it
    /// back unflushed. Plan H8: an exported catalog carries the same bytes after its own header.
    pub(crate) fn write_to<W: Write>(&self, w: W) -> Result<W> {
        // Tombstones and replaced names are dropped on the way out, by writing only the kept entries with their
        // new positions (plan B14: a compacted copy first doubled the memory at every save, once a minute while
        // live updates run).
        let (moved, kept) = self.kept_positions();
        let mut w = Summed::new(w);
        w.write_all(MAGIC_V3)?;
        w.write_all(&self.built.to_le_bytes())?;
        w.write_all(&self.build_ms.to_le_bytes())?;
        w.write_all(&self.build_id.to_le_bytes())?;
        w.write_all(&(self.roots.len() as u32).to_le_bytes())?;
        for r in &self.roots {
            write_str(&mut w, &r.path)?;
            write_str(&mut w, &r.method)?;
            w.write_all(&r.entries.to_le_bytes())?;
            write_str(&mut w, r.error.as_deref().unwrap_or(""))?;
            let (id, next) = r.journal.map_or((0u64, -1i64), |j| (j.id, j.next_usn));
            w.write_all(&id.to_le_bytes())?;
            w.write_all(&next.to_le_bytes())?;
        }
        w.write_all(&(kept as u32).to_le_bytes())?;
        self.write_columns(&mut w, &moved)?;
        let sum = w.sum.digest();
        let mut w = w.inner;
        w.write_all(FOOTER)?;
        w.write_all(&sum.to_le_bytes())?;
        Ok(w)
    }

    /// Compacts this index in place for live updates: rebuilds the key maps and carries the renames still waiting
    /// for their new name over to the new positions.
    pub fn compact_live(&mut self, maps: &mut Vec<KeyMap>) {
        let (compact, moved) = self.compacted_with_positions();
        // Maps only for the roots that had one (the roots followed live).
        let wanted: Vec<bool> = (0..compact.roots.len())
            .map(|r| maps.get(r).is_none_or(|m| !m.is_empty()))
            .collect();
        let mut fresh = compact.key_maps_for(&wanted);
        for (old, new) in maps.iter().zip(fresh.iter_mut()) {
            for (&key, &i) in &old.pending {
                if let Some(&j) = moved.get(i as usize).filter(|&&j| j != NONE) {
                    new.pending.insert(key, j);
                }
            }
            new.old_paths.clone_from(&old.old_paths);
        }
        *self = compact;
        *maps = fresh;
    }

    /// A copy without deleted entries and without the text of replaced names (positions change).
    pub fn compacted(&self) -> NameIndex {
        self.compacted_with_positions().0
    }

    /// [`NameIndex::compacted`], and each old position's new one (`NONE` for dropped entries).
    /// Each entry's position once deleted entries (and everything under a deleted folder) are left out, or NONE
    /// when left out; and how many are kept. The same rule as [`compacted_with_positions`](Self::compacted_with_positions).
    fn kept_positions(&self) -> (Vec<u32>, usize) {
        let mut moved = vec![NONE; self.len()];
        let mut kept = 0u32;
        for i in 0..self.len() {
            if self.deleted(i as u32) {
                continue;
            }
            let p = self.parent[i];
            if p != NONE && moved[p as usize] == NONE {
                continue; // under a deleted folder
            }
            moved[i] = kept;
            kept += 1;
        }
        (moved, kept as usize)
    }

    fn compacted_with_positions(&self) -> (NameIndex, Vec<u32>) {
        let live = self.live_len();
        let mut out = NameIndex {
            roots: self.roots.clone(),
            built: self.built,
            build_ms: self.build_ms,
            build_id: self.build_id,
            ..Default::default()
        };
        out.reserve(live, self.text.len().saturating_sub(self.dead_text));
        let mut moved = vec![NONE; self.len()];
        for i in 0..self.len() as u32 {
            if self.deleted(i) {
                continue;
            }
            let p = self.parent[i as usize];
            let parent = if p == NONE { NONE } else { moved[p as usize] };
            if p != NONE && parent == NONE {
                continue; // under a deleted folder
            }
            moved[i as usize] = out.push(
                self.name(i),
                parent,
                self.flags[i as usize],
                self.size[i as usize],
                self.mtime[i as usize],
                self.keys[i as usize],
            );
        }
        (out, moved)
    }

    /// Share of the table taken by deleted entries or by the text of replaced names, whichever is larger (live
    /// updates compact the index when it grows).
    pub fn garbage(&self) -> f64 {
        if self.is_empty() {
            return 0.0;
        }
        let rows = 1.0 - self.live_len() as f64 / self.len() as f64;
        let text = if self.text.is_empty() {
            0.0
        } else {
            self.dead_text as f64 / self.text.len() as f64
        };
        rows.max(text)
    }

    /// Loads an index saved by [`NameIndex::save`]. A file that ends early, holds something else or fails its
    /// checksum gives a [`NexusError::Index`] error that says it is damaged (see [`is_damage`]).
    pub fn load(file: &Path) -> Result<NameIndex> {
        let f = fs::File::open(file)?;
        let len = f.metadata().map(|m| m.len()).unwrap_or(0);
        let mut r = Summed::new(BufReader::with_capacity(1 << 20, f));
        Self::read_from(&mut r, len).map_err(|e| match e {
            NexusError::Io(io) if io.kind() == std::io::ErrorKind::UnexpectedEof => {
                NexusError::Index(format!("{DAMAGED} (it ends too early)"))
            }
            other => other,
        })
    }

    /// Loads an index from a reader holding exactly what [`NameIndex::save`] writes to a file (`len`: its byte
    /// count, or an upper bound). Plan H8: the index inside an exported catalog.
    pub(crate) fn read_index<R: Read>(r: R, len: u64) -> Result<NameIndex> {
        let mut r = Summed::new(r);
        Self::read_from(&mut r, len).map_err(|e| match e {
            NexusError::Io(io) if io.kind() == std::io::ErrorKind::UnexpectedEof => {
                NexusError::Index(format!("{DAMAGED} (it ends too early)"))
            }
            other => other,
        })
    }

    /// The header of a saved index: build details and roots, no entries. Returns its format (1, 2 or 3).
    fn read_head<R: Read>(r: &mut R) -> Result<(NameIndex, u8)> {
        let mut magic = [0u8; 8];
        r.read_exact(&mut magic)?;
        let format = if &magic == MAGIC_V3 {
            3
        } else if &magic == MAGIC {
            2
        } else {
            1
        };
        let v2 = format >= 2;
        if format == 1 && &magic != MAGIC_V1 {
            return Err(NexusError::Index(
                "Not a Winhance-FS search index (or an older format)".into(),
            ));
        }
        let mut index = NameIndex {
            built: read_i64(r)?,
            build_ms: read_u64(r)?,
            ..Default::default()
        };
        index.build_id = if v2 {
            read_u64(r)?
        } else {
            index.built as u64 // format 1: the build time is all there is
        };
        let roots = read_u32(r)?;
        for _ in 0..roots {
            let path = read_str(r)?;
            let method = read_str(r)?;
            let entries = read_u64(r)?;
            let error = read_str(r)?;
            let journal = if v2 {
                let id = read_u64(r)?;
                let next = read_i64(r)?;
                (next >= 0).then_some(Journal { id, next_usn: next })
            } else {
                None // format 1 has no file numbers: rebuild for live updates
            };
            index.roots.push(RootInfo {
                path,
                method,
                entries,
                error: (!error.is_empty()).then_some(error),
                journal,
                journal_error: None,
            });
        }
        Ok((index, format))
    }

    /// Reads the entries; `file_len` sizes the tables up front (each entry takes at least 25 bytes on disk), so a
    /// loaded index holds no spare room (plan B14: tables that grew by doubling held 70% more than the entries).
    fn read_from<R: Read>(r: &mut Summed<R>, file_len: u64) -> Result<NameIndex> {
        let (mut index, format) = Self::read_head(r)?;
        let v2 = format >= 2;
        let count = read_u32(r)? as usize;
        if count > 200_000_000 {
            return Err(NexusError::Index(DAMAGED.into()));
        }
        if format == 3 {
            index.read_columns(r, count, file_len)?;
            return Ok(index);
        }
        let fits = (file_len / 25) as usize;
        index.reserve(
            count.min(fits),
            (file_len as usize).saturating_sub(count.min(fits) * 25),
        );
        for i in 0..count {
            let parent = read_u32(r)?;
            let mut flags = [0u8; 1];
            r.read_exact(&mut flags)?;
            let size = read_u64(r)?;
            let mtime = read_i64(r)?;
            let key = if v2 { read_u64(r)? } else { 0 };
            let name = read_str(r)?;
            if parent != NONE && parent as usize >= i {
                return Err(NexusError::Index(DAMAGED.into()));
            }
            index.push(&name, parent, flags[0], size, mtime, key);
        }
        index.text.shrink_to_fit();
        Self::check_footer(r)?;
        Ok(index)
    }

    /// Format 2 files saved since the self-check, and all format 3 files, end with a checksum; earlier ones end
    /// where the entries end. A file without one (or edited by hand and cut before it) is still read.
    fn check_footer<R: Read>(r: &mut Summed<R>) -> Result<()> {
        let sum = r.sum.digest();
        let mut tail = Vec::with_capacity(17);
        (&mut r.inner).take(17).read_to_end(&mut tail)?;
        match tail.len() {
            0 => {}
            16 if &tail[..8] == FOOTER && tail[8..16] == sum.to_le_bytes() => {}
            16 if &tail[..8] == FOOTER => {
                return Err(NexusError::Index(format!(
                    "{DAMAGED} (its checksum does not match)"
                )))
            }
            _ => {
                return Err(NexusError::Index(format!(
                    "{DAMAGED} (unexpected data at the end)"
                )))
            }
        }
        Ok(())
    }
}

/// Plan H6: the columns of a format-3 index file, in this order. Numbers are LEB128 varints; a parent is the
/// distance back to it (0 for a root), modified times and file numbers are the zig-zag difference from the entry
/// before, which keeps most of them to one or two bytes. Names are their lengths in one column and their text back to
/// back in another, loaded as the index's own text in one piece. Each column is written as LZ4 blocks of about
/// 4 MB, so saving never holds a whole column in memory and loading unpacks every block in parallel.
const COLUMNS: usize = 7;
const COLUMN_BLOCK: usize = 4 << 20;
/// Most blocks one column may have (4 GB of raw column), so a damaged count cannot make the reader loop for long.
const MAX_BLOCKS: u32 = 1024;

fn put_varint(out: &mut Vec<u8>, mut v: u64) {
    while v >= 0x80 {
        out.push((v as u8) | 0x80);
        v >>= 7;
    }
    out.push(v as u8);
}

fn zigzag(v: i64) -> u64 {
    ((v << 1) ^ (v >> 63)) as u64
}

fn unzigzag(v: u64) -> i64 {
    ((v >> 1) as i64) ^ -((v & 1) as i64)
}

/// Reads LEB128 varints from an unpacked column; a column that ends early or holds an overlong number is damage.
struct Varints<'a> {
    bytes: &'a [u8],
    at: usize,
}

impl Varints<'_> {
    fn next(&mut self) -> Result<u64> {
        let mut v = 0u64;
        let mut shift = 0u32;
        loop {
            let b = *self
                .bytes
                .get(self.at)
                .ok_or_else(|| NexusError::Index(DAMAGED.into()))?;
            self.at += 1;
            if shift == 63 && b > 1 {
                return Err(NexusError::Index(DAMAGED.into()));
            }
            v |= u64::from(b & 0x7f) << shift;
            if b & 0x80 == 0 {
                return Ok(v);
            }
            shift += 7;
            if shift > 63 {
                return Err(NexusError::Index(DAMAGED.into()));
            }
        }
    }
}

impl NameIndex {
    /// Writes the entries kept on save (`moved[i] != NONE`) as compressed columns, one column at a time.
    fn write_columns<W: Write>(&self, w: &mut W, moved: &[u32]) -> std::io::Result<()> {
        let mut out = Vec::with_capacity(COLUMN_BLOCK + 1024);
        for c in 0..COLUMNS {
            let mut blocks: Vec<(u64, Vec<u8>)> = Vec::new();
            let mut prev = 0i64;
            let mut n = 0u64;
            for i in 0..self.len() {
                if moved[i] == NONE {
                    continue;
                }
                match c {
                    0 => {
                        let p = self.parent[i];
                        put_varint(
                            &mut out,
                            if p == NONE {
                                0
                            } else {
                                n - u64::from(moved[p as usize])
                            },
                        );
                    }
                    1 => out.push(self.flags[i]),
                    2 => put_varint(&mut out, self.size[i]),
                    3 => {
                        put_varint(&mut out, zigzag(self.mtime[i].wrapping_sub(prev)));
                        prev = self.mtime[i];
                    }
                    4 => {
                        let key = self.keys[i] as i64;
                        put_varint(&mut out, zigzag(key.wrapping_sub(prev)));
                        prev = key;
                    }
                    5 => put_varint(&mut out, u64::from(self.name_len[i])),
                    _ => out.extend_from_slice(self.name(i as u32).as_bytes()),
                }
                n += 1;
                if out.len() >= COLUMN_BLOCK {
                    blocks.push((out.len() as u64, lz4_flex::block::compress(&out)));
                    out.clear();
                }
            }
            if !out.is_empty() || blocks.is_empty() {
                blocks.push((out.len() as u64, lz4_flex::block::compress(&out)));
                out.clear();
            }
            w.write_all(&(blocks.len() as u32).to_le_bytes())?;
            for (raw, packed) in blocks {
                w.write_all(&raw.to_le_bytes())?;
                w.write_all(&(packed.len() as u64).to_le_bytes())?;
                w.write_all(&packed)?;
            }
        }
        Ok(())
    }

    /// Reads the columns of a format-3 file and fills the tables: every block unpacked and every column decoded in
    /// parallel.
    fn read_columns<R: Read>(
        &mut self,
        r: &mut Summed<R>,
        count: usize,
        file_len: u64,
    ) -> Result<()> {
        let damaged = || NexusError::Index(DAMAGED.into());
        let mut packed: Vec<(usize, usize, Vec<u8>)> = Vec::new(); // column, raw length, packed bytes
        let mut sizes = [0usize; COLUMNS];
        for (c, size) in sizes.iter_mut().enumerate() {
            let blocks = read_u32(r)?;
            if blocks > MAX_BLOCKS {
                return Err(damaged());
            }
            for _ in 0..blocks {
                let raw = read_u64(r)?;
                let len = read_u64(r)?;
                // LZ4 cannot grow data more than 255 times, and no block is larger than the file.
                if len > file_len
                    || raw > len.saturating_mul(255) + 64
                    || raw > (COLUMN_BLOCK as u64) * 2
                {
                    return Err(damaged());
                }
                let mut bytes = Vec::with_capacity(len as usize);
                (&mut *r).take(len).read_to_end(&mut bytes)?;
                if bytes.len() as u64 != len {
                    return Err(damaged());
                }
                *size += raw as usize;
                packed.push((c, raw as usize, bytes));
            }
        }
        // Plan B3: the columns end the file, so its checksum is checked before they are unpacked, and a damaged
        // file never gets the memory its columns claim. Every number column holds at least a byte per entry.
        if sizes[1] != count || sizes[..6].iter().any(|&n| n < count) {
            return Err(damaged());
        }
        Self::check_footer(r)?;
        // Each block unpacks straight into its place in its column, all blocks at once.
        let mut columns: Vec<Vec<u8>> = sizes.iter().map(|&n| vec![0u8; n]).collect();
        {
            let mut rest: Vec<&mut [u8]> = columns.iter_mut().map(|c| c.as_mut_slice()).collect();
            let mut jobs = Vec::with_capacity(packed.len());
            for (c, raw, bytes) in &packed {
                let (here, after) = std::mem::take(&mut rest[*c]).split_at_mut(*raw);
                rest[*c] = after;
                jobs.push((here, bytes));
            }
            jobs.into_par_iter().try_for_each(
                |(out, bytes)| match lz4_flex::block::decompress_into(bytes, out) {
                    Ok(n) if n == out.len() => Ok(()),
                    _ => Err(damaged()),
                },
            )?;
        }
        drop(packed);
        let text = std::mem::take(&mut columns[6]);
        let [parents, flags, sizes, mtimes, keys, lens, _]: [Vec<u8>; COLUMNS] =
            columns.try_into().map_err(|_| damaged())?;
        if flags.len() != count {
            return Err(damaged());
        }

        // kind: 0 parent distance, 1 plain number, 2 zig-zag difference from the one before
        let decode = |bytes: &[u8], kind: u8| -> Result<Vec<u64>> {
            let mut v = Varints { bytes, at: 0 };
            let mut prev = 0i64;
            let mut out = Vec::with_capacity(count);
            for n in 0..count {
                let x = v.next()?;
                out.push(match kind {
                    0 if x == 0 => u64::from(NONE),
                    0 if x as usize <= n => (n - x as usize) as u64,
                    0 => return Err(damaged()),
                    1 => x,
                    _ => {
                        prev = prev.wrapping_add(unzigzag(x));
                        prev as u64
                    }
                });
            }
            if v.at == bytes.len() {
                Ok(out)
            } else {
                Err(damaged())
            }
        };
        let names = |lens: &[u8], text: Vec<u8>| -> Result<(Vec<u32>, Vec<u32>, String)> {
            let lens = decode(lens, 1)?;
            let mut offsets = Vec::with_capacity(count);
            let mut name_len = Vec::with_capacity(count);
            let mut at = 0u64;
            for len in lens {
                if len > 65_536 || at + len > text.len() as u64 {
                    return Err(damaged());
                }
                offsets.push(at as u32);
                name_len.push(len as u32);
                at += len;
            }
            if at != text.len() as u64 || at > u64::from(u32::MAX) {
                return Err(damaged());
            }
            let text = String::from_utf8(text).map_err(|_| damaged())?;
            if offsets.iter().any(|&o| !text.is_char_boundary(o as usize)) {
                return Err(damaged());
            }
            Ok((offsets, name_len, text))
        };
        let ((p, s), ((m, k), named)) = rayon::join(
            || rayon::join(|| decode(&parents, 0), || decode(&sizes, 1)),
            || {
                rayon::join(
                    || rayon::join(|| decode(&mtimes, 2), || decode(&keys, 2)),
                    || names(&lens, text),
                )
            },
        );
        let (offsets, name_len, text) = named?;
        self.parent = p?.into_iter().map(|v| v as u32).collect();
        self.size = s?;
        self.mtime = m?.into_iter().map(|v| v as i64).collect();
        self.keys = k?;
        self.flags = flags;
        self.offsets = offsets;
        self.name_len = name_len;
        self.text = text;
        Ok(())
    }
}

/// Entries of one root by file reference number (a file with several hard links has several entries).
///
/// Plan B14: the entries present when the map is made are a list of positions sorted by file number (4 bytes per
/// file, found by binary search in the index's own numbers); only entries added since (new files, moved or
/// renamed ones) are in a table. A table of every file cost about 67 bytes per file (480 MB for a 7-million-file
/// drive) and briefly twice that each time it grew. An entry removed since is marked deleted in the index, which
/// `get` skips. Compaction makes the maps again, which empties the table.
#[derive(Default)]
pub struct KeyMap {
    /// Positions of the entries present when the map was made, sorted by file number (then position).
    base: Vec<u32>,
    /// Entries added since, by file number.
    added: HashMap<u64, Vec<u32>>,
    /// Renames whose old-name record has been seen but not the new one yet (a read can end between them).
    pending: HashMap<u64, u32>,
    /// Paths before a rename, kept until the rename's close record (activity log).
    old_paths: HashMap<u64, String>,
}

impl KeyMap {
    fn add(&mut self, key: u64, i: u32) {
        self.added.entry(key).or_default().push(i);
    }

    /// Forgets entry `i` (the caller marks it deleted in the index, which hides it in `base`).
    fn remove(&mut self, key: u64, i: u32) {
        if self.pending.get(&key) == Some(&i) {
            self.pending.remove(&key);
        }
        if let Some(v) = self.added.get_mut(&key) {
            v.retain(|&x| x != i);
            if v.is_empty() {
                self.added.remove(&key);
            }
        }
    }

    /// Entry `old` moved to position `new` (the caller marks `old` deleted).
    fn replace(&mut self, key: u64, old: u32, new: u32) {
        if self.pending.get(&key) == Some(&old) {
            self.pending.insert(key, new);
        }
        let list = self.added.entry(key).or_default();
        match list.iter_mut().find(|x| **x == old) {
            Some(x) => *x = new,
            None => list.push(new),
        }
    }

    fn is_empty(&self) -> bool {
        self.base.is_empty() && self.added.is_empty()
    }

    /// The live entries with file number `key`, oldest first.
    fn get(&self, index: &NameIndex, key: u64) -> Vec<u32> {
        let keys = &index.keys;
        let from = self.base.partition_point(|&i| keys[i as usize] < key);
        let mut out: Vec<u32> = self.base[from..]
            .iter()
            .copied()
            .take_while(|&i| keys[i as usize] == key)
            .filter(|&i| !index.deleted(i))
            .collect();
        if let Some(more) = self.added.get(&key) {
            out.extend(more.iter().copied().filter(|&i| !index.deleted(i)));
        }
        out
    }
}

impl NameIndex {
    /// One [`KeyMap`] per root (in `roots` order), for applying change-journal records.
    pub fn key_maps(&self) -> Vec<KeyMap> {
        self.key_maps_for(&vec![true; self.roots.len()])
    }

    /// Like [`key_maps`](Self::key_maps), but only roots marked in `wanted` are filled (plan B14: a root that is
    /// not followed live needs no map).
    pub fn key_maps_for(&self, wanted: &[bool]) -> Vec<KeyMap> {
        let mut maps: Vec<KeyMap> = (0..self.roots.len()).map(|_| KeyMap::default()).collect();
        let mut root_of = vec![u32::MAX; self.len()];
        let mut next_root = 0u32;
        for i in 0..self.len() {
            let flags = self.flags[i];
            let r = if flags & FLAG_ROOT != 0 {
                next_root += 1;
                next_root - 1
            } else {
                let p = self.parent[i];
                if p == NONE {
                    continue;
                }
                root_of[p as usize]
            };
            root_of[i] = r;
        }
        let mut counts = vec![0usize; maps.len()];
        for &r in &root_of {
            if let Some(c) = counts.get_mut(r as usize) {
                *c += 1;
            }
        }
        for (r, (m, n)) in maps.iter_mut().zip(counts).enumerate() {
            if wanted.get(r) == Some(&true) {
                m.base.reserve_exact(n);
            }
        }
        for (i, &r) in root_of.iter().enumerate() {
            let r = r as usize;
            if r < maps.len() && wanted.get(r) == Some(&true) && self.flags[i] & FLAG_DELETED == 0 {
                maps[r].base.push(i as u32);
            }
        }
        drop(root_of);
        for m in &mut maps {
            m.base.sort_unstable_by_key(|&i| (self.keys[i as usize], i));
        }
        maps
    }

    /// The table position of root number `root_pos`.
    fn root_index(&self, root_pos: usize) -> Option<u32> {
        (0..self.len() as u32)
            .filter(|&i| self.flags[i as usize] & FLAG_ROOT != 0)
            .nth(root_pos)
    }

    /// The first live entry of `key` with that parent and name (either can be left open).
    fn find_entry(
        &self,
        map: &KeyMap,
        key: u64,
        parent: Option<u32>,
        name: Option<&str>,
    ) -> Option<u32> {
        let candidates = map.get(self, key);
        candidates.into_iter().find(|&i| {
            !self.deleted(i)
                && parent.is_none_or(|p| self.parent[i as usize] == p)
                && name.is_none_or(|n| self.name(i).eq_ignore_ascii_case(n))
        })
    }

    /// Marks an entry and everything below it as deleted.
    fn delete_entry(&mut self, map: &mut KeyMap, i: u32) {
        let was_dir = self.flags[i as usize] & FLAG_DIR != 0;
        self.flags[i as usize] |= FLAG_DELETED;
        map.remove(self.keys[i as usize], i);
        if was_dir {
            // Parents come before children, so one forward pass finds the whole subtree.
            for j in (i + 1)..self.len() as u32 {
                let p = self.parent[j as usize];
                if p != NONE && self.deleted(p) && !self.deleted(j) {
                    self.flags[j as usize] |= FLAG_DELETED;
                    map.remove(self.keys[j as usize], j);
                }
            }
        }
    }

    fn rename_entry(&mut self, i: u32, name: &str) {
        if self.name(i) == name {
            return;
        }
        self.dead_text += self.name_len[i as usize] as usize;
        self.offsets[i as usize] = self.text.len().min(u32::MAX as usize) as u32;
        self.name_len[i as usize] = name.len() as u32;
        self.text.push_str(name);
    }

    /// Moves entry `i` under `parent`. When the new parent comes later in the table, the entry and its subtree
    /// are appended again (and the old positions deleted), so parents stay before children.
    fn move_entry(&mut self, map: &mut KeyMap, i: u32, parent: u32, touched: &mut [u32]) -> u32 {
        if self.parent[i as usize] == parent {
            return i;
        }
        // A folder cannot be inside itself: a record that says so (out of order, or the index is behind) is
        // not applied, so every live entry keeps a live parent.
        // Parents come before children, so each step up goes to a smaller position and the walk always ends,
        // however deep the tree; a broken order is treated like a cycle and the move is not applied.
        let mut up = parent;
        while up != NONE {
            if up == i {
                return i;
            }
            let next = self.parent[up as usize];
            if next != NONE && next >= up {
                return i;
            }
            up = next;
        }
        if parent < i {
            self.parent[i as usize] = parent;
            return i;
        }
        let mut subtree = vec![i];
        let mut inside = vec![false; self.len()];
        inside[i as usize] = true;
        for j in (i + 1)..self.len() as u32 {
            let p = self.parent[j as usize];
            if p != NONE && inside[p as usize] && !self.deleted(j) {
                inside[j as usize] = true;
                subtree.push(j);
            }
        }
        let mut moved: HashMap<u32, u32> = HashMap::with_capacity(subtree.len());
        for &old in &subtree {
            let new_parent = if old == i {
                parent
            } else {
                moved[&self.parent[old as usize]]
            };
            let name = self.name(old).to_owned();
            let (flags, size, mtime, key) = (
                self.flags[old as usize],
                self.size[old as usize],
                self.mtime[old as usize],
                self.keys[old as usize],
            );
            let new = self.push(&name, new_parent, flags, size, mtime, key);
            moved.insert(old, new);
            map.replace(key, old, new);
            self.flags[old as usize] |= FLAG_DELETED;
        }
        // Sizes waiting to be read again follow their entries to the new positions.
        for t in touched.iter_mut() {
            if let Some(&new) = moved.get(t) {
                *t = new;
            }
        }
        moved[&i]
    }

    /// Applies change-journal records to root number `root_pos` (drive roots read from the drive table).
    /// Returns how many records changed the index. Sizes and times of created or written files are read
    /// from the disk afterwards.
    pub fn apply_changes(
        &mut self,
        root_pos: usize,
        map: &mut KeyMap,
        changes: &[UsnChange],
    ) -> usize {
        self.apply_changes_logged(root_pos, map, changes, None)
    }

    /// [`NameIndex::apply_changes`], and when `log` is given, one activity event per close record: what
    /// happened to the file since it was opened (created, deleted, renamed, moved or modified).
    pub fn apply_changes_logged(
        &mut self,
        root_pos: usize,
        map: &mut KeyMap,
        changes: &[UsnChange],
        mut log: Option<&mut Vec<activity::Event>>,
    ) -> usize {
        let Some(root_idx) = self.root_index(root_pos) else {
            return 0;
        };
        let root_key = self.keys[root_idx as usize];
        let mut applied = 0usize;
        let mut touched: Vec<u32> = Vec::new();
        // Events whose file's size is known only after the sizes are read from the disk, by the file's key (its
        // row can move to a new position later in the same batch).
        let mut sized: Vec<(usize, u64)> = Vec::new();
        for c in changes {
            if let Some(events) = log.as_deref_mut() {
                applied +=
                    self.apply_logged(map, c, root_idx, root_key, &mut touched, events, &mut sized);
            } else {
                applied += self.apply_one(map, c, root_idx, root_key, &mut touched);
            }
        }
        touched.sort_unstable();
        touched.dedup();
        for i in touched {
            self.refresh_stat(i);
        }
        if let Some(events) = log {
            for (e, key) in sized {
                if let Some(i) = self.find_entry(map, key, None, None) {
                    if !self.deleted(i) && self.flags[i as usize] & FLAG_DIR == 0 {
                        events[e].size = self.size[i as usize];
                    }
                }
            }
        }
        if applied > 0 || !changes.is_empty() {
            self.totals = OnceLock::new();
        }
        applied
    }

    fn parent_of_change(
        &self,
        map: &KeyMap,
        c: &UsnChange,
        root_idx: u32,
        root_key: u64,
    ) -> Option<u32> {
        if c.parent == root_key {
            Some(root_idx)
        } else {
            self.find_entry(map, c.parent, None, None)
                .filter(|&p| self.flags[p as usize] & FLAG_DIR != 0)
        }
    }

    /// The entry a change record names, if the index has it.
    fn entry_of_change(
        &self,
        map: &KeyMap,
        c: &UsnChange,
        root_idx: u32,
        root_key: u64,
    ) -> Option<u32> {
        let parent = self.parent_of_change(map, c, root_idx, root_key);
        self.find_entry(map, c.frn, parent, Some(&c.name))
            .or_else(|| self.find_entry(map, c.frn, None, None))
    }

    /// Applies one record and turns a close record into an activity event.
    #[allow(clippy::too_many_arguments)]
    fn apply_logged(
        &mut self,
        map: &mut KeyMap,
        c: &UsnChange,
        root_idx: u32,
        root_key: u64,
        touched: &mut Vec<u32>,
        events: &mut Vec<activity::Event>,
        sized: &mut Vec<(usize, u64)>,
    ) -> usize {
        use activity::{Event, Kind};
        let close = c.reason & usn::REASON_CLOSE != 0;
        let created = c.reason & usn::REASON_FILE_CREATE != 0;
        let deleted = c.reason & usn::REASON_FILE_DELETE != 0;
        let hidden = c.attrs & (ATTR_HIDDEN | ATTR_SYSTEM) != 0;
        let is_dir = c.attrs & ATTR_DIRECTORY != 0;
        if c.reason & usn::REASON_RENAME_OLD_NAME != 0 {
            // The old path is the record's own folder and name: the entry found by file ID may already be at the
            // new place (the drive table can be read after the move that the journal now replays). When the folder
            // is unknown, the old path stays unknown.
            if let Some(p) = self.parent_of_change(map, c, root_idx, root_key) {
                let old = format!("{}\\{}", self.full_path(p).trim_end_matches('\\'), c.name);
                map.old_paths.entry(c.frn).or_insert(old);
            }
        }
        // A delete is described before the entry goes away.
        let gone = (close && deleted && !created).then(|| {
            match self.entry_of_change(map, c, root_idx, root_key) {
                Some(i) => Some((self.full_path(i), self.size[i as usize])),
                None => self.parent_of_change(map, c, root_idx, root_key).map(|p| {
                    (
                        format!("{}\\{}", self.full_path(p).trim_end_matches('\\'), c.name),
                        0,
                    )
                }),
            }
        });
        let applied = self.apply_one(map, c, root_idx, root_key, touched);
        if !close {
            return applied;
        }
        let old_path = map.old_paths.remove(&c.frn);
        if created && deleted {
            return applied; // created and deleted while open: a temporary file
        }
        let event = |kind: Kind, path: String, old_path: Option<String>, size: u64| Event {
            time: c.time,
            kind,
            path,
            old_path,
            is_dir,
            size,
            hidden,
        };
        if let Some(found) = gone {
            if let Some((path, size)) = found {
                events.push(event(Kind::Deleted, path, None, size));
            }
            return applied;
        }
        let renamed = c.reason & usn::REASON_RENAME_NEW_NAME != 0;
        let kind = if created {
            Kind::Created
        } else if renamed {
            Kind::Renamed
        } else if c.reason & usn::REASON_DATA != 0 {
            Kind::Modified
        } else {
            return applied; // attributes or security only
        };
        let Some(i) = self.entry_of_change(map, c, root_idx, root_key) else {
            return applied; // outside the indexed area
        };
        let path = self.full_path(i);
        let (kind, old_path) = match (kind, old_path) {
            (Kind::Renamed, Some(old)) => {
                let folder = |p: &str| p.rsplit_once('\\').map(|(f, _)| f.to_lowercase());
                let kind = if folder(&old) == folder(&path) {
                    Kind::Renamed
                } else {
                    Kind::Moved
                };
                (kind, Some(old))
            }
            (Kind::Renamed, None) => (Kind::Renamed, None),
            (k, _) => (k, None),
        };
        sized.push((events.len(), self.keys[i as usize]));
        events.push(event(kind, path, old_path, 0));
        applied
    }

    fn apply_one(
        &mut self,
        map: &mut KeyMap,
        c: &UsnChange,
        root_idx: u32,
        root_key: u64,
        touched: &mut Vec<u32>,
    ) -> usize {
        let mut applied = 0usize;
        let parent = if c.parent == root_key {
            Some(root_idx)
        } else {
            self.find_entry(map, c.parent, None, None)
                .filter(|&p| self.flags[p as usize] & FLAG_DIR != 0)
        };
        if c.reason & usn::REASON_FILE_DELETE != 0 {
            if let Some(i) = self
                .find_entry(map, c.frn, parent, Some(&c.name))
                .or_else(|| self.find_entry(map, c.frn, None, None))
            {
                self.delete_entry(map, i);
                applied += 1;
            }
            return applied;
        }
        if c.reason & usn::REASON_RENAME_OLD_NAME != 0 {
            if let Some(i) = self.find_entry(map, c.frn, parent, Some(&c.name)) {
                map.pending.insert(c.frn, i); // kept across reads until the new name arrives
            }
            return applied;
        }
        let structural = usn::REASON_FILE_CREATE | usn::REASON_RENAME_NEW_NAME;
        if c.reason & usn::REASON_HARD_LINK_CHANGE != 0 && c.reason & structural == 0 {
            // The same reason is used for a link added and a link removed: the disk says which.
            if c.reason & usn::REASON_CLOSE == 0 {
                if let Some(parent) = parent {
                    applied += self.reconcile_link(map, c, parent, touched);
                }
            }
            return applied;
        }
        if c.reason & structural != 0 {
            let Some(parent) = parent else {
                // Moved somewhere the index does not cover (or under a folder it skipped).
                if let Some(i) = map.pending.remove(&c.frn) {
                    self.delete_entry(map, i);
                    applied += 1;
                }
                return applied;
            };
            if let Some(same) = self.find_entry(map, c.frn, Some(parent), Some(&c.name)) {
                // Already there (a repeat at close, or a change the drive table already showed).
                touched.push(same);
                map.pending.remove(&c.frn);
                return applied;
            }
            let existing = map
                .pending
                .remove(&c.frn)
                .filter(|&i| !self.deleted(i))
                .or_else(|| {
                    // Without the old name only a file with one name can be identified safely.
                    let links = map.get(self, c.frn);
                    (c.reason & usn::REASON_FILE_CREATE == 0 && links.len() == 1)
                        .then(|| links[0])
                        .filter(|&i| !self.deleted(i))
                });
            let i = match existing {
                Some(i) => {
                    self.rename_entry(i, &c.name);
                    self.move_entry(map, i, parent, touched)
                }
                None => {
                    let mut flags = FLAG_NO_STAT;
                    if c.attrs & ATTR_DIRECTORY != 0 {
                        flags |= FLAG_DIR;
                    }
                    let i = self.push(&c.name, parent, flags, 0, UNKNOWN_TIME, c.frn);
                    map.add(c.frn, i);
                    i
                }
            };
            self.set_attributes(i, c.attrs);
            touched.push(i);
            applied += 1;
            return applied;
        }
        if c.reason & (usn::REASON_DATA | usn::REASON_BASIC_INFO_CHANGE) != 0 {
            let links = map.get(self, c.frn);
            for &i in &links {
                if !self.deleted(i) {
                    touched.push(i);
                }
            }
            if let Some(&i) = links.first() {
                self.set_attributes(i, c.attrs);
            }
        }
        applied
    }

    /// A hard link was added or removed: the name is indexed for this file only while it names this file on the
    /// disk (same file reference number). When the disk cannot be asked, nothing changes.
    fn reconcile_link(
        &mut self,
        map: &mut KeyMap,
        c: &UsnChange,
        parent: u32,
        touched: &mut Vec<u32>,
    ) -> usize {
        let path = format!(
            "{}\\{}",
            self.full_path(parent).trim_end_matches('\\'),
            c.name
        );
        let ours = match usn::file_reference(&path) {
            Ok(Some(frn)) => frn == c.frn,
            Ok(None) => false,  // no such name
            Err(_) => return 0, // unknown: leave the index as it is
        };
        match (
            self.find_entry(map, c.frn, Some(parent), Some(&c.name)),
            ours,
        ) {
            (Some(i), false) => {
                self.delete_entry(map, i); // removed, or the name now belongs to another file
                1
            }
            (None, true) => {
                let i = self.push(&c.name, parent, FLAG_NO_STAT, 0, UNKNOWN_TIME, c.frn);
                map.add(c.frn, i);
                self.set_attributes(i, c.attrs);
                touched.push(i);
                1
            }
            _ => 0, // already as on the disk (replayed, or seen when the drive table was read)
        }
    }

    fn set_attributes(&mut self, i: u32, attrs: u32) {
        let f = &mut self.flags[i as usize];
        *f &= !(FLAG_HIDDEN | FLAG_SYSTEM);
        if attrs & ATTR_HIDDEN != 0 {
            *f |= FLAG_HIDDEN;
        }
        if attrs & ATTR_SYSTEM != 0 {
            *f |= FLAG_SYSTEM;
        }
    }

    /// Reads a file's size and modified time from the disk (after it was created or written).
    fn refresh_stat(&mut self, i: u32) {
        if self.deleted(i) {
            return;
        }
        match fs::symlink_metadata(long_path(&self.full_path(i))) {
            Ok(meta) => {
                let is_dir = self.flags[i as usize] & FLAG_DIR != 0;
                self.size[i as usize] = if is_dir { 0 } else { meta.len() };
                self.mtime[i as usize] = meta.modified().map(to_unix).unwrap_or(UNKNOWN_TIME);
                self.flags[i as usize] &= !FLAG_NO_STAT;
            }
            Err(_) => self.flags[i as usize] |= FLAG_NO_STAT,
        }
    }
}

/// A new, practically unique build identity.
/// Plan H9: files of some kinds counted per year of their modified time.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct YearTotal {
    pub year: i32,
    pub files: u64,
    pub size: u64,
    /// The largest file of that year.
    pub largest: u64,
    pub largest_path: String,
}

/// Plan H9: "where are my photos from 2019": the files of some kinds under a folder (or everywhere), per year of
/// their modified time (local time), newest year first. Read from the index only; no file is opened.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct YearReport {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub folder: Option<String>,
    /// The kinds counted (all files when empty).
    pub kinds: Vec<&'static str>,
    pub files: u64,
    pub size: u64,
    pub years: Vec<YearTotal>,
    /// Files whose modified time the index does not have.
    pub undated: u64,
    pub ms: u64,
}

#[derive(Clone, Copy, Default)]
struct YearAgg {
    files: u64,
    size: u64,
    largest: u64,
    largest_at: u32,
}

/// The year (local time) of a Unix time, from a table of year starts; outside 1970 to 2199 the UTC year.
fn local_year(starts: &[(i32, i64)], t: i64) -> i32 {
    use chrono::Datelike;
    if starts.len() > 1 && t >= starts[0].1 && t < starts[starts.len() - 1].1 {
        let at = starts.partition_point(|&(_, s)| s <= t);
        return starts[at - 1].0;
    }
    chrono::DateTime::from_timestamp(t, 0).map_or(1970, |d| d.year())
}

/// `2024-03-15T14:02:11Z` for a Unix time (UTC), without allocating.
fn put_utc(out: &mut Vec<u8>, t: i64) {
    let days = t.div_euclid(86_400);
    let secs = t.rem_euclid(86_400);
    // Civil date from days since 1970-01-01 (H. Hinnant's algorithm).
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = yoe + era * 400 + i64::from(m <= 2);
    let _ = write!(
        out,
        "{y:04}-{m:02}-{d:02}T{:02}:{:02}:{:02}Z",
        secs / 3600,
        secs / 60 % 60,
        secs % 60
    );
}

/// A CSV cell: quoted when it holds a comma, a quote or a line break.
fn put_cell(out: &mut Vec<u8>, text: &str) {
    if text.contains([',', '"', '\n', '\r']) {
        out.push(b'"');
        for b in text.bytes() {
            if b == b'"' {
                out.push(b'"');
            }
            out.push(b);
        }
        out.push(b'"');
    } else {
        out.extend_from_slice(text.as_bytes());
    }
}

impl NameIndex {
    /// The live entries inside `target` (not `target` itself), or inside every root when `None`, parents before
    /// their children. Entries whose folder chain does not reach it (another root, deleted folders) are left out.
    fn scope_members(&self, target: Option<u32>) -> Vec<u32> {
        // 0 not decided, 1 outside, 2 inside
        let n = self.len();
        let mut state = vec![0u8; n];
        match target {
            Some(t) => state[t as usize] = 2,
            None => {
                for i in 0..n {
                    if self.flags[i] & FLAG_ROOT != 0 && self.flags[i] & FLAG_DELETED == 0 {
                        state[i] = 2;
                    }
                }
            }
        }
        let mut order = Vec::with_capacity(n);
        let mut stack: Vec<u32> = Vec::new();
        for i in 0..n as u32 {
            if state[i as usize] != 0 {
                continue;
            }
            stack.clear();
            let mut cur = i;
            let inside = loop {
                match state[cur as usize] {
                    1 => break false,
                    2 => break true,
                    _ => {}
                }
                let flags = self.flags[cur as usize];
                if flags & (FLAG_DELETED | FLAG_ROOT) != 0 || stack.len() > 4096 {
                    break false;
                }
                stack.push(cur);
                let p = self.parent[cur as usize];
                if p == NONE {
                    break false;
                }
                cur = p;
            };
            for &s in stack.iter().rev() {
                if inside {
                    state[s as usize] = 2;
                    order.push(s);
                } else {
                    state[s as usize] = 1;
                }
            }
        }
        order
    }

    /// Plan H8: a new index of one indexed folder or drive and everything in it, rooted at its full path, with the
    /// stored sizes and dates. Nothing is read from the disk. Its build id is new; its build time is this index's.
    pub fn subtree(&self, folder: &str) -> Result<NameIndex> {
        let target = self.find_folder(folder).ok_or_else(|| {
            NexusError::InvalidPath(format!("{folder} is not a folder in the search index"))
        })?;
        let order = self.scope_members(Some(target));
        let root_path = self.full_path(target);
        let bytes: usize = order
            .iter()
            .map(|&i| self.name_len[i as usize] as usize)
            .sum();
        let mut out = NameIndex::default();
        out.reserve(order.len() + 1, bytes + root_path.len());
        let mut moved = vec![NONE; self.len()];
        moved[target as usize] = out.push(
            &root_path,
            NONE,
            FLAG_DIR | FLAG_ROOT,
            0,
            UNKNOWN_TIME,
            self.keys[target as usize],
        );
        for &i in &order {
            let at = i as usize;
            let parent = moved[self.parent[at] as usize];
            moved[at] = out.push(
                self.name(i),
                parent,
                self.flags[at] & !(FLAG_ROOT | FLAG_DELETED),
                self.size[at],
                self.mtime[at],
                self.keys[at],
            );
        }
        let mut top = target;
        while self.parent[top as usize] != NONE {
            top = self.parent[top as usize];
        }
        let method = self
            .roots
            .iter()
            .find(|r| r.path.eq_ignore_ascii_case(self.name(top)))
            .map_or_else(|| "scan".to_string(), |r| r.method.clone());
        out.roots.push(RootInfo {
            path: root_path,
            method,
            entries: order.len() as u64,
            error: None,
            journal: None,
            journal_error: None,
        });
        out.built = self.built;
        out.build_id = new_build_id();
        Ok(out)
    }

    /// Plan H8: writes `path,size,modified,kind` for every file under `folder` (or the whole index) to `w`, one
    /// line each, streamed: nothing but the folder paths is held in memory. Sizes and dates are the stored ones
    /// (modified in UTC, empty when unknown). With `folders`, folders are listed too (kind `folder`, size of
    /// everything inside). Returns the number of rows; stops with an error when `cancel` is set.
    pub fn write_csv<W: Write>(
        &self,
        folder: Option<&str>,
        folders: bool,
        w: &mut W,
        cancel: &AtomicBool,
        progress: &AtomicU64,
    ) -> Result<u64> {
        let target = match folder.filter(|f| !f.trim().is_empty()) {
            Some(f) => Some(self.find_folder(f).ok_or_else(|| {
                NexusError::InvalidPath(format!("{f} is not a folder in the search index"))
            })?),
            None => None,
        };
        let order = self.scope_members(target);
        let totals = folders.then(|| self.totals());
        let mut paths: HashMap<u32, String> = HashMap::new();
        match target {
            Some(t) => {
                paths.insert(t, self.full_path(t));
            }
            None => {
                for i in 0..self.len() as u32 {
                    if self.flags[i as usize] & FLAG_ROOT != 0 {
                        paths.insert(i, self.name(i).to_string());
                    }
                }
            }
        }
        let join = |parent: &str, name: &str| -> String {
            let mut p = String::with_capacity(parent.len() + name.len() + 1);
            p.push_str(parent);
            if !parent.ends_with('\\') {
                p.push('\\');
            }
            p.push_str(name);
            p
        };
        let mut out: Vec<u8> = Vec::with_capacity(1 << 20);
        out.extend_from_slice(b"path,size,modified,kind\n");
        let mut rows = 0u64;
        for (n, &i) in order.iter().enumerate() {
            let at = i as usize;
            let flags = self.flags[at];
            let is_dir = flags & FLAG_DIR != 0;
            let parent = self.parent[at];
            let Some(parent_path) = paths.get(&parent) else {
                continue;
            };
            let path = join(parent_path, self.name(i));
            if !is_dir || folders {
                put_cell(&mut out, &path);
                out.push(b',');
                let size = match (is_dir, totals) {
                    (true, Some(t)) => t.size[at],
                    _ => self.size[at],
                };
                let _ = write!(out, "{size}");
                out.push(b',');
                let m = self.mtime[at];
                if m != UNKNOWN_TIME {
                    put_utc(&mut out, m);
                }
                out.push(b',');
                out.extend_from_slice(if is_dir {
                    b"folder"
                } else {
                    kinds::KINDS
                        [kinds::kind_of_name(self.name(i), flags & FLAG_SYSTEM != 0) as usize]
                        .as_bytes()
                });
                out.push(b'\n');
                rows += 1;
            }
            if is_dir {
                paths.insert(i, path);
            }
            if out.len() >= 1 << 20 {
                w.write_all(&out)?;
                out.clear();
            }
            if n % 65_536 == 0 {
                progress.store(n as u64, Ordering::Relaxed);
                if cancel.load(Ordering::Relaxed) {
                    return Err(NexusError::Index("Cancelled".into()));
                }
            }
        }
        w.write_all(&out)?;
        progress.store(order.len() as u64, Ordering::Relaxed);
        Ok(rows)
    }

    /// Plan H9: the files of `kinds` (all files when empty) under `folder` (or the whole index), counted per year of
    /// their modified time. Stored dates only: the disk is not read.
    pub fn year_report(&self, folder: Option<&str>, kinds: &[u8]) -> Result<YearReport> {
        let start = Instant::now();
        let target = match folder.filter(|f| !f.trim().is_empty()) {
            Some(f) => Some(self.find_folder(f).ok_or_else(|| {
                NexusError::InvalidPath(format!("{f} is not a folder in the search index"))
            })?),
            None => None,
        };
        let starts: Vec<(i32, i64)> = (1970..=2200)
            .filter_map(|y| {
                chrono::NaiveDate::from_ymd_opt(y, 1, 1)
                    .and_then(local_ts)
                    .map(|t| (y, t))
            })
            .collect();
        let under = |mut i: u32| -> bool {
            let Some(target) = target else { return true };
            let mut depth = 0;
            while i != NONE && depth < 4096 {
                if i == target {
                    return true;
                }
                i = self.parent[i as usize];
                depth += 1;
            }
            false
        };
        let (years, undated) = (0..self.len() as u32)
            .into_par_iter()
            .filter(|&i| {
                let flags = self.flags[i as usize];
                flags & (FLAG_DIR | FLAG_ROOT | FLAG_DELETED) == 0
                    && (kinds.is_empty()
                        || kinds
                            .contains(&kinds::kind_of_name(self.name(i), flags & FLAG_SYSTEM != 0)))
                    && under(i)
            })
            .fold(
                || (HashMap::<i32, YearAgg>::new(), 0u64),
                |(mut map, mut undated), i| {
                    let m = self.mtime[i as usize];
                    if m == UNKNOWN_TIME || m <= 0 {
                        undated += 1;
                    } else {
                        let size = self.size[i as usize];
                        let e = map.entry(local_year(&starts, m)).or_default();
                        e.files += 1;
                        e.size = e.size.saturating_add(size);
                        if size > e.largest || e.files == 1 {
                            e.largest = size;
                            e.largest_at = i;
                        }
                    }
                    (map, undated)
                },
            )
            .reduce(
                || (HashMap::new(), 0u64),
                |(mut a, ua), (b, ub)| {
                    for (y, v) in b {
                        let e = a.entry(y).or_default();
                        if e.files == 0 || v.largest > e.largest {
                            e.largest = v.largest;
                            e.largest_at = v.largest_at;
                        }
                        e.files += v.files;
                        e.size = e.size.saturating_add(v.size);
                    }
                    (a, ua + ub)
                },
            );
        let mut list: Vec<YearTotal> = years
            .into_iter()
            .map(|(year, a)| YearTotal {
                year,
                files: a.files,
                size: a.size,
                largest: a.largest,
                largest_path: self.full_path(a.largest_at),
            })
            .collect();
        list.sort_by_key(|y| std::cmp::Reverse(y.year));
        Ok(YearReport {
            folder: target.map(|t| self.full_path(t)),
            kinds: kinds.iter().map(|&k| kinds::KINDS[k as usize]).collect(),
            files: list.iter().map(|y| y.files).sum::<u64>() + undated,
            size: list.iter().map(|y| y.size).fold(0u64, u64::saturating_add),
            years: list,
            undated,
            ms: start.elapsed().as_millis() as u64,
        })
    }
}

fn new_build_id() -> u64 {
    use std::hash::{BuildHasher, Hasher};
    let mut h = std::collections::hash_map::RandomState::new().build_hasher();
    h.write_u128(
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0, |d| d.as_nanos()),
    );
    h.write_u32(std::process::id());
    h.finish().max(1)
}

/// The build identity in a saved index file's header (format 2), or None.
pub fn saved_build_id(file: &Path) -> Option<u64> {
    let mut f = fs::File::open(file).ok()?;
    let mut header = [0u8; 32];
    f.read_exact(&mut header).ok()?;
    (&header[0..8] == MAGIC || &header[0..8] == MAGIC_V3)
        .then(|| u64::from_le_bytes(header[24..32].try_into().unwrap()))
}

/// An exclusive lock (a `.lock` file next to the index, opened without sharing) held while an index file is
/// checked and replaced, by every process that saves it.
struct SaveLock(#[allow(dead_code)] fs::File);

impl SaveLock {
    fn acquire(file: &Path) -> Result<SaveLock> {
        let path = file.with_extension("lock");
        let mut tries = 0;
        loop {
            let mut options = fs::OpenOptions::new();
            options.write(true).create(true).truncate(false);
            #[cfg(windows)]
            {
                use std::os::windows::fs::OpenOptionsExt;
                options.share_mode(0);
            }
            match options.open(&path) {
                Ok(f) => return Ok(SaveLock(f)),
                Err(e) if tries < 100 => {
                    let _ = e;
                    tries += 1;
                    std::thread::sleep(std::time::Duration::from_millis(50));
                }
                Err(e) => {
                    return Err(NexusError::Index(format!(
                        "the index file is being saved by another program ({e})"
                    )))
                }
            }
        }
    }
}

/// The start of every "damaged" message (the app repairs such files).
const DAMAGED: &str = "Index file is damaged";

/// Whether a [`NameIndex::load`] error means the file is damaged (as opposed to missing or in use).
pub fn is_damage(e: &NexusError) -> bool {
    match e {
        NexusError::Index(m) => {
            m.starts_with(DAMAGED) || m.starts_with("Not a Winhance-FS search index")
        }
        NexusError::Io(io) => matches!(
            io.kind(),
            std::io::ErrorKind::UnexpectedEof | std::io::ErrorKind::InvalidData
        ),
        _ => false,
    }
}

/// The folders a saved index covers, read from its header (works on a file whose entries are damaged).
pub fn saved_roots(file: &Path) -> Vec<String> {
    fs::File::open(file)
        .ok()
        .and_then(|f| NameIndex::read_head(&mut BufReader::new(f)).ok())
        .map(|(index, _)| index.roots.into_iter().map(|r| r.path).collect())
        .unwrap_or_default()
}

/// What [`set_aside`] and [`clean_temps`] did.
#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Repair {
    /// The folders the damaged index covered (build them again).
    pub roots: Vec<String>,
    /// Where the damaged file was moved.
    pub moved_to: Option<String>,
    /// Half-written files left by a save that never finished, removed.
    pub temps_removed: usize,
    pub temp_bytes_removed: u64,
}

/// Removes half-written files left next to `file` by saves that never finished (the program was closed or
/// crashed mid-save). Done under the save lock, so a save in progress is never touched.
pub fn clean_temps(file: &Path) -> Result<Repair> {
    let mut out = Repair::default();
    let (Some(dir), Some(stem)) = (file.parent(), file.file_stem().and_then(|s| s.to_str())) else {
        return Ok(out);
    };
    if !dir.exists() {
        return Ok(out);
    }
    let _lock = SaveLock::acquire(file)?;
    for entry in fs::read_dir(dir)?.flatten() {
        let name = entry.file_name();
        let Some(name) = name.to_str() else { continue };
        if !is_temp_name(name, stem) {
            continue;
        }
        let bytes = entry.metadata().map(|m| m.len()).unwrap_or(0);
        if fs::remove_file(entry.path()).is_ok() {
            out.temps_removed += 1;
            out.temp_bytes_removed += bytes;
        }
    }
    Ok(out)
}

/// `<stem>.<process id>.tmp`, the name [`NameIndex::save`] writes to before moving the file into place.
fn is_temp_name(name: &str, stem: &str) -> bool {
    name.strip_prefix(stem)
        .and_then(|rest| rest.strip_prefix('.'))
        .and_then(|rest| rest.strip_suffix(".tmp"))
        .is_some_and(|pid| !pid.is_empty() && pid.bytes().all(|b| b.is_ascii_digit()))
}

/// Moves a damaged index out of the way (to `<file>.damaged`, replacing an older one) so the next build saves
/// a fresh one, and returns the folders it covered. Half-written files are removed too.
pub fn set_aside(file: &Path) -> Result<Repair> {
    let mut out = clean_temps(file)?;
    if !file.exists() {
        return Ok(out);
    }
    out.roots = saved_roots(file);
    let _lock = SaveLock::acquire(file)?;
    if file.exists() {
        let mut name = file.as_os_str().to_owned();
        name.push(".damaged");
        let to = PathBuf::from(name);
        let _ = fs::remove_file(&to);
        fs::rename(file, &to)?;
        out.moved_to = Some(to.to_string_lossy().into_owned());
    }
    Ok(out)
}

/// A reader or writer that keeps a checksum of the bytes passing through.
struct Summed<T> {
    inner: T,
    sum: xxhash_rust::xxh3::Xxh3,
}

impl<T> Summed<T> {
    fn new(inner: T) -> Self {
        Summed {
            inner,
            sum: xxhash_rust::xxh3::Xxh3::new(),
        }
    }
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

impl<R: Read> Read for Summed<R> {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        let n = self.inner.read(buf)?;
        self.sum.update(&buf[..n]);
        Ok(n)
    }
}

fn write_str<W: Write>(w: &mut W, s: &str) -> std::io::Result<()> {
    let bytes = s.as_bytes();
    w.write_all(&(bytes.len() as u32).to_le_bytes())?;
    w.write_all(bytes)
}

fn read_u32<R: Read>(r: &mut R) -> std::io::Result<u32> {
    let mut b = [0u8; 4];
    r.read_exact(&mut b)?;
    Ok(u32::from_le_bytes(b))
}

fn read_u64<R: Read>(r: &mut R) -> std::io::Result<u64> {
    let mut b = [0u8; 8];
    r.read_exact(&mut b)?;
    Ok(u64::from_le_bytes(b))
}

fn read_i64<R: Read>(r: &mut R) -> std::io::Result<i64> {
    Ok(read_u64(r)? as i64)
}

fn read_str<R: Read>(r: &mut R) -> Result<String> {
    let len = read_u32(r)? as usize;
    if len > 65_536 {
        return Err(NexusError::Index("Index file is damaged".into()));
    }
    let mut buf = vec![0u8; len];
    r.read_exact(&mut buf)?;
    String::from_utf8(buf).map_err(|_| NexusError::Index("Index file is damaged".into()))
}

fn unix_now() -> i64 {
    to_unix(SystemTime::now())
}

fn to_unix(t: SystemTime) -> i64 {
    match t.duration_since(UNIX_EPOCH) {
        Ok(d) => d.as_secs() as i64,
        Err(e) => -(e.duration().as_secs() as i64),
    }
}

/// `\\?\` prefix for paths longer than MAX_PATH.
fn long_path(path: &str) -> PathBuf {
    if path.len() >= 248 && !path.starts_with(r"\\") {
        PathBuf::from(format!(r"\\?\{path}"))
    } else {
        PathBuf::from(path)
    }
}

fn is_drive_root(root: &str) -> bool {
    let b = root.as_bytes();
    b.len() == 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && b[2] == b'\\'
}

/// Canonical form: absolute, backslashes, drive roots as `C:\`, folders without a trailing slash; nested
/// and duplicate roots removed.
fn normalize_roots(roots: &[String]) -> Result<Vec<String>> {
    let mut out: Vec<String> = Vec::new();
    for root in roots {
        let mut r = root.trim().replace('/', "\\");
        if r.is_empty() {
            continue;
        }
        if r.len() == 2 && r.ends_with(':') {
            r.push('\\');
        }
        if r.len() > 3 {
            while r.ends_with('\\') {
                r.pop();
            }
        }
        if r.as_bytes().get(1) == Some(&b':') {
            r = r[..1].to_uppercase() + &r[1..];
        }
        let meta = fs::metadata(&r).map_err(|e| NexusError::InvalidPath(format!("{r}: {e}")))?;
        if !meta.is_dir() {
            return Err(NexusError::InvalidPath(format!(
                "{r} is not a folder or drive"
            )));
        }
        out.push(r);
    }
    if out.is_empty() {
        return Err(NexusError::InvalidPath(
            "Choose at least one drive or folder to index".into(),
        ));
    }
    out.sort_by_key(|r| r.len());
    let mut kept: Vec<String> = Vec::new();
    for r in out {
        let lower = r.to_lowercase();
        let nested = kept.iter().any(|k| {
            let k = k.to_lowercase();
            lower == k
                || lower.starts_with(&if k.ends_with('\\') {
                    k.clone()
                } else {
                    format!("{k}\\")
                })
        });
        if !nested {
            kept.push(r);
        }
    }
    Ok(kept)
}

/// Walks a folder tree in parallel. Junctions and symbolic links are listed but never followed.
fn walk_records(root: &Path, ctrl: &BuildControl) -> Vec<Raw> {
    struct Node {
        name: String,
        attrs: u32,
        size: u64,
        mtime: i64,
        children: Vec<Node>,
    }

    fn read(dir: &Path, ctrl: &BuildControl) -> Vec<Node> {
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Vec::new();
        }
        let Ok(entries) = fs::read_dir(dir) else {
            return Vec::new();
        };
        let mut files = Vec::new();
        let mut dirs = Vec::new();
        for entry in entries.flatten() {
            let Ok(meta) = entry.metadata() else { continue };
            let attrs = attributes(&meta);
            let node = Node {
                name: entry.file_name().to_string_lossy().into_owned(),
                attrs,
                size: if meta.is_dir() { 0 } else { meta.len() },
                mtime: meta.modified().map(to_unix).unwrap_or(UNKNOWN_TIME),
                children: Vec::new(),
            };
            if attrs & ATTR_DIRECTORY != 0 && attrs & ATTR_REPARSE == 0 {
                dirs.push((entry.path(), node));
            } else {
                files.push(node);
            }
        }
        ctrl.progress
            .fetch_add((files.len() + dirs.len()) as u64, Ordering::Relaxed);
        let dirs: Vec<Node> = dirs
            .into_par_iter()
            .map(|(path, mut node)| {
                node.children = read(&path, ctrl);
                node
            })
            .collect();
        files.extend(dirs);
        files
    }

    fn flatten(nodes: Vec<Node>, parent: u64, next: &mut u64, out: &mut Vec<Raw>) {
        for node in nodes {
            *next += 1;
            let key = *next;
            out.push(Raw {
                key,
                parent,
                name: node.name,
                attrs: node.attrs,
                size: node.size,
                mtime: node.mtime,
                stat: true,
            });
            flatten(node.children, key, next, out);
        }
    }

    let tree = read(root, ctrl);
    let mut out = Vec::new();
    let mut next = 0u64;
    flatten(tree, 0, &mut next, &mut out);
    out
}

#[cfg(windows)]
fn attributes(meta: &fs::Metadata) -> u32 {
    use std::os::windows::fs::MetadataExt;
    meta.file_attributes()
}

#[cfg(not(windows))]
fn attributes(meta: &fs::Metadata) -> u32 {
    let mut a = 0;
    if meta.is_dir() {
        a |= ATTR_DIRECTORY;
    }
    if meta.file_type().is_symlink() {
        a |= ATTR_REPARSE;
    }
    a
}

#[cfg(windows)]
fn is_ntfs(root: &str) -> bool {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::GetVolumeInformationW;
    let wide: Vec<u16> = root.encode_utf16().chain(std::iter::once(0)).collect();
    let mut fs_name = [0u16; 32];
    let ok = unsafe {
        GetVolumeInformationW(
            PCWSTR(wide.as_ptr()),
            None,
            None,
            None,
            None,
            Some(&mut fs_name),
        )
    };
    if ok.is_err() {
        return false;
    }
    let end = fs_name
        .iter()
        .position(|&c| c == 0)
        .unwrap_or(fs_name.len());
    String::from_utf16_lossy(&fs_name[..end]).eq_ignore_ascii_case("NTFS")
}

#[cfg(not(windows))]
fn is_ntfs(_root: &str) -> bool {
    false
}

/// Lists every file record of an NTFS volume with FSCTL_ENUM_USN_DATA. Needs Administrator rights.
#[cfg(windows)]
fn mft_records(root: &str, ctrl: &BuildControl) -> Result<Vec<Raw>> {
    use std::mem::size_of;
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{CloseHandle, ERROR_HANDLE_EOF};
    use windows::Win32::Storage::FileSystem::{
        CreateFileW, FILE_FLAG_BACKUP_SEMANTICS, FILE_SHARE_DELETE, FILE_SHARE_READ,
        FILE_SHARE_WRITE, OPEN_EXISTING,
    };
    use windows::Win32::System::Ioctl::FSCTL_ENUM_USN_DATA;
    use windows::Win32::System::IO::DeviceIoControl;

    let volume: Vec<u16> = format!(r"\\.\{}", &root[..2])
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let handle = unsafe {
        CreateFileW(
            PCWSTR(volume.as_ptr()),
            0x8000_0000, // GENERIC_READ
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            None,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            None,
        )
    }
    .map_err(|_| {
        NexusError::PermissionDenied("reading the drive table needs Administrator rights".into())
    })?;

    struct Guard(windows::Win32::Foundation::HANDLE);
    impl Drop for Guard {
        fn drop(&mut self) {
            let _ = unsafe { CloseHandle(self.0) };
        }
    }
    let _guard = Guard(handle);

    #[repr(C)]
    struct MftEnumDataV0 {
        start_file_reference_number: u64,
        low_usn: i64,
        high_usn: i64,
    }
    let mut input = MftEnumDataV0 {
        start_file_reference_number: 0,
        low_usn: 0,
        high_usn: i64::MAX,
    };
    let mut buffer = vec![0u64; 128 * 1024]; // 1 MB, 8-byte aligned
    let buffer_bytes = buffer.len() * 8;
    let mut records = Vec::with_capacity(1 << 20);
    const MASK: u64 = 0x0000_FFFF_FFFF_FFFF;

    loop {
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(NexusError::Index("Cancelled".into()));
        }
        let mut returned = 0u32;
        let ok = unsafe {
            DeviceIoControl(
                handle,
                FSCTL_ENUM_USN_DATA,
                Some(&input as *const _ as *const _),
                size_of::<MftEnumDataV0>() as u32,
                Some(buffer.as_mut_ptr() as *mut _),
                buffer_bytes as u32,
                Some(&mut returned),
                None,
            )
        };
        if let Err(e) = ok {
            if e.code() == ERROR_HANDLE_EOF.to_hresult() {
                break;
            }
            if records.is_empty() {
                return Err(NexusError::Windows(format!(
                    "the drive table could not be read ({e})"
                )));
            }
            break;
        }
        let returned = returned as usize;
        if returned <= 8 {
            break;
        }
        let bytes = unsafe { std::slice::from_raw_parts(buffer.as_ptr() as *const u8, returned) };
        let next = u64::from_le_bytes(bytes[0..8].try_into().unwrap());
        let mut offset = 8usize;
        while offset + 60 <= returned {
            let rec = &bytes[offset..];
            let len = u32::from_le_bytes(rec[0..4].try_into().unwrap()) as usize;
            if len < 60 || offset + len > returned {
                break;
            }
            let major = u16::from_le_bytes(rec[4..6].try_into().unwrap());
            if major == 2 {
                let frn = u64::from_le_bytes(rec[8..16].try_into().unwrap()) & MASK;
                let parent = u64::from_le_bytes(rec[16..24].try_into().unwrap()) & MASK;
                let attrs = u32::from_le_bytes(rec[52..56].try_into().unwrap());
                let name_len = u16::from_le_bytes(rec[56..58].try_into().unwrap()) as usize;
                let name_off = u16::from_le_bytes(rec[58..60].try_into().unwrap()) as usize;
                if name_off >= 60 && name_off + name_len <= len && name_len > 0 {
                    let units: Vec<u16> = rec[name_off..name_off + name_len]
                        .as_chunks::<2>()
                        .0
                        .iter()
                        .map(|c| u16::from_le_bytes(*c))
                        .collect();
                    records.push(Raw {
                        key: frn,
                        parent,
                        name: String::from_utf16_lossy(&units),
                        attrs,
                        size: 0,
                        mtime: UNKNOWN_TIME,
                        stat: false,
                    });
                }
            }
            offset += len;
        }
        ctrl.progress.store(records.len() as u64, Ordering::Relaxed);
        if next == input.start_file_reference_number {
            break;
        }
        input.start_file_reference_number = next;
    }
    Ok(records)
}

#[cfg(not(windows))]
fn mft_records(_root: &str, _ctrl: &BuildControl) -> Result<Vec<Raw>> {
    Err(NexusError::Windows("only available on Windows".into()))
}

/// A made-up drive of `files` files (and a tenth as many folders) under `root`, for size and speed tests (plan H8):
/// names mix camera numbers, words, version numbers and cache-style hex names; files come in runs (one folder, one
/// type mostly, written minutes apart) and runs of one folder are scattered the way a drive table lists them; sizes
/// are random. The same `seed` gives the same drive.
#[cfg(test)]
pub(crate) fn synthetic(root: &str, files: usize, seed: u64) -> NameIndex {
    const WORDS: [&str; 40] = [
        "Photos",
        "report",
        "final",
        "Documents",
        "src",
        "module",
        "util",
        "Downloads",
        "setup",
        "invoice",
        "holiday",
        "backup",
        "notes",
        "project",
        "data",
        "cache",
        "config",
        "Music",
        "album",
        "track",
        "Videos",
        "lib",
        "test",
        "draft",
        "summary",
        "budget",
        "Windows",
        "System32",
        "assets",
        "textures",
        "readme",
        "build",
        "release",
        "debug",
        "temp",
        "user",
        "profile",
        "settings",
        "export",
        "scan",
    ];
    const EXTS: [&str; 24] = [
        "jpg", "png", "docx", "pdf", "txt", "rs", "cs", "dll", "exe", "mp4", "mp3", "json", "xml",
        "zip", "log", "ini", "py", "js", "html", "css", "xlsx", "mkv", "heic", "dat",
    ];
    let mut state = seed.wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1;
    let mut next = move || {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        state
    };
    let folders = (files / 10).max(1);
    let mut raw = Vec::with_capacity(files + folders);
    for i in 0..folders {
        let r = next();
        let parent = if i < 20 { 5 } else { 16 + r % i as u64 };
        let word = WORDS[(r >> 20) as usize % WORDS.len()];
        let name = match (r >> 40) % 4 {
            0 => format!("{}", 1995 + (r >> 8) % 30),
            1 => format!("{word}_{:x}", (r >> 12) & 0xFFFF),
            _ => word.to_string(),
        };
        raw.push(Raw {
            key: 16 + i as u64,
            parent,
            name,
            attrs: ATTR_DIRECTORY,
            size: 0,
            mtime: 1_300_000_000 + (r % 400_000_000) as i64,
            stat: true,
        });
    }
    // Files come in runs, as programs and cameras write them: a run fills one folder with files named alike, of one
    // type mostly, written within a day of each other; runs of a folder are not next to each other in the table.
    let mut i = 0usize;
    while i < files {
        let r = next();
        let folder = 16 + r % folders as u64;
        let run = (1 + (r >> 8) % 40) as usize;
        let scheme = (r >> 16) % 20;
        let run_ext = EXTS[(r >> 24) as usize % EXTS.len()];
        let mut time = 1_300_000_000 + ((r >> 30) % 400_000_000) as i64;
        let first = (r >> 40) % 9_000;
        for n in 0..run.min(files - i) {
            let r = next();
            let ext = if r % 10 < 7 {
                run_ext
            } else {
                EXTS[(r >> 4) as usize % EXTS.len()]
            };
            let w1 = WORDS[(r >> 10) as usize % WORDS.len()];
            let w2 = WORDS[(r >> 30) as usize % WORDS.len()];
            let name = match scheme {
                0..=4 => format!("IMG_{:04}.{ext}", first + n as u64),
                5..=11 => format!("{w1}-{w2}.{ext}"),
                12 | 13 => format!("{:016x}{:04x}", next(), (r >> 8) & 0xFFFF),
                14..=16 => format!(
                    "{w1} {}.{}.{}.{ext}",
                    (r >> 20) % 10,
                    (r >> 24) % 20,
                    (r >> 28) % 100
                ),
                _ => format!("{w1} ({}).{ext}", (r >> 36) % 30),
            };
            raw.push(Raw {
                key: 16 + (folders + i) as u64,
                parent: folder,
                name,
                attrs: 0,
                size: (1u64 << ((r >> 44) % 28)) + ((r >> 12) & 0xFFFF),
                mtime: {
                    // seconds to minutes apart within a run
                    time += ((r >> 50) % 300) as i64;
                    time
                },
                stat: true,
            });
            i += 1;
        }
    }
    let mut index = NameIndex::default();
    index.add_tree(root, raw, 5);
    index.roots.push(RootInfo {
        path: root.into(),
        method: "mft".into(),
        entries: (index.len() - 1) as u64,
        error: None,
        journal: None,
        journal_error: None,
    });
    index.built = 1_700_000_000;
    index.build_id = new_build_id();
    index
}

/// Plan E6: a pretend drive `Q:\` holding `names` file names, `per_folder` to a folder, for the performance
/// budgets (no file exists; nothing is read from a disk).
#[cfg(all(test, feature = "perf-budgets"))]
impl NameIndex {
    pub(crate) fn synthetic(names: &[String], per_folder: usize) -> NameIndex {
        let mut index = NameIndex::default();
        let mut raw = Vec::with_capacity(names.len() + names.len() / per_folder.max(1) + 1);
        let mut key = 16u64;
        let mut folder = 5u64;
        for (i, name) in names.iter().enumerate() {
            if i % per_folder.max(1) == 0 {
                key += 1;
                folder = key;
                raw.push(Raw {
                    key,
                    parent: 5,
                    name: format!("set{:05}", i / per_folder.max(1)),
                    attrs: ATTR_DIRECTORY,
                    size: 0,
                    mtime: 0,
                    stat: true,
                });
            }
            key += 1;
            raw.push(Raw {
                key,
                parent: folder,
                name: name.clone(),
                attrs: 0,
                size: (i as u64 % 5000) * 37,
                mtime: 1_700_000_000 + i as i64,
                stat: true,
            });
        }
        index.add_tree(r"Q:\", raw, 5);
        index
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sandbox() -> tempfile::TempDir {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        fs::create_dir_all(p.join(r"Projects\winhance\src")).unwrap();
        fs::create_dir_all(p.join(r"Photos\2024 Trip")).unwrap();
        fs::write(p.join(r"Projects\winhance\README.md"), "readme").unwrap();
        fs::write(p.join(r"Projects\winhance\src\main.rs"), "fn main() {}").unwrap();
        fs::write(p.join(r"Projects\notes readme.txt"), "x").unwrap();
        fs::write(p.join(r"Photos\2024 Trip\IMG_0001.jpg"), vec![0u8; 2048]).unwrap();
        fs::write(p.join(r"Photos\2024 Trip\IMG_0002.JPG"), vec![0u8; 10]).unwrap();
        fs::write(p.join(r"Photos\Tax Return 2024.pdf"), "pdf").unwrap();
        dir
    }

    /// A drive-table index of a pretend drive `Q:\` (nothing on it exists, so sizes stay unknown).
    fn drive(records: &[(u64, u64, &str, bool)]) -> NameIndex {
        let mut index = NameIndex::default();
        let raw = records
            .iter()
            .map(|&(key, parent, name, dir)| Raw {
                key,
                parent,
                name: name.into(),
                attrs: if dir { ATTR_DIRECTORY } else { 0 },
                size: if dir { 0 } else { 7 },
                mtime: 0,
                stat: true,
            })
            .collect();
        index.add_tree(r"Q:\", raw, 5);
        index.roots.push(RootInfo {
            path: r"Q:\".into(),
            method: "mft".into(),
            entries: records.len() as u64,
            error: None,
            journal_error: None,
            journal: Some(Journal {
                id: 9,
                next_usn: 100,
            }),
        });
        index
    }

    fn change(frn: u64, parent: u64, reason: u32, name: &str, dir: bool) -> UsnChange {
        UsnChange {
            frn,
            seq: 0,
            parent,
            reason,
            attrs: if dir { ATTR_DIRECTORY } else { 0 },
            name: name.into(),
            time: 1_700_000_000,
        }
    }

    fn paths(index: &NameIndex) -> Vec<String> {
        let mut all: Vec<String> = (0..index.len() as u32)
            .filter(|&i| !index.deleted(i) && index.flags[i as usize] & FLAG_ROOT == 0)
            .map(|i| index.full_path(i))
            .collect();
        all.sort();
        all
    }

    #[test]
    fn live_changes_create_rename_move_delete_and_survive_save_and_load() {
        use usn::*;
        let mut index = drive(&[
            (100, 5, "Users", true),
            (101, 100, "alice", true),
            (102, 101, "notes.txt", false),
            (103, 5, "old.log", false),
        ]);
        let mut maps = index.key_maps();
        let applied = index.apply_changes(
            0,
            &mut maps[0],
            &[
                change(200, 5, REASON_FILE_CREATE, "Projects", true),
                change(201, 200, REASON_FILE_CREATE, "plan.md", false),
                change(102, 101, REASON_RENAME_OLD_NAME, "notes.txt", false),
                change(102, 101, REASON_RENAME_NEW_NAME, "todo.txt", false),
                // alice moves into a folder created after her: her subtree is appended again
                change(101, 100, REASON_RENAME_OLD_NAME, "alice", true),
                change(101, 200, REASON_RENAME_NEW_NAME, "alice", true),
                change(103, 5, REASON_FILE_DELETE | REASON_CLOSE, "old.log", false),
                // repeats written when the last handle closes change nothing
                change(
                    201,
                    200,
                    REASON_FILE_CREATE | REASON_DATA | REASON_CLOSE,
                    "plan.md",
                    false,
                ),
                change(
                    102,
                    101,
                    REASON_RENAME_NEW_NAME | REASON_CLOSE,
                    "todo.txt",
                    false,
                ),
                // outside what the index covers (a folder it skipped): ignored
                change(300, 999, REASON_FILE_CREATE, "ghost.txt", false),
            ],
        );
        assert_eq!(applied, 5, "two creates, a rename, a move and a delete");
        assert_eq!(
            paths(&index),
            vec![
                r"Q:\Projects",
                r"Q:\Projects\alice",
                r"Q:\Projects\alice\todo.txt",
                r"Q:\Projects\plan.md",
                r"Q:\Users",
            ]
        );
        assert_eq!(index.file_count(), 2);
        assert_eq!(index.folder_count(), 3);
        for (i, &p) in index.parent.iter().enumerate() {
            assert!(
                p == NONE || (p as usize) < i,
                "parents stay before children"
            );
        }
        let found = index.search(&Query::parse("todo"), 10);
        assert_eq!(found.total, 1);
        assert_eq!(found.results[0].path, r"Q:\Projects\alice\todo.txt");
        assert!(index
            .search(&Query::parse("old.log"), 10)
            .results
            .is_empty());
        assert!(index.search(&Query::parse("notes"), 10).results.is_empty());
        assert!(index.garbage() > 0.0);

        // Hard-link records are checked against the disk (Windows only: elsewhere the lookup fails and changes
        // nothing, which the real-file test covers on Windows).
        if cfg!(windows) {
            // Hard-link records say "added or removed" with one reason: the disk decides. Nothing of this pretend drive
            // exists, so a link reported as added is not indexed, and an indexed name reported as changed goes.
            index.apply_changes(
                0,
                &mut maps[0],
                &[change(
                    201,
                    100,
                    REASON_HARD_LINK_CHANGE,
                    "plan link.md",
                    false,
                )],
            );
            assert!(!paths(&index).contains(&r"Q:\Users\plan link.md".to_string()));
            index.apply_changes(
                0,
                &mut maps[0],
                &[change(201, 200, REASON_HARD_LINK_CHANGE, "plan.md", false)],
            );
            assert!(!paths(&index).contains(&r"Q:\Projects\plan.md".to_string()));
            index.apply_changes(
                0,
                &mut maps[0],
                &[change(201, 200, REASON_FILE_CREATE, "plan.md", false)],
            );
        }

        // Deleting a folder deletes what is below it.
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(
                101,
                200,
                REASON_FILE_DELETE | REASON_CLOSE,
                "alice",
                true,
            )],
        );
        assert_eq!(
            paths(&index),
            vec![r"Q:\Projects", r"Q:\Projects\plan.md", r"Q:\Users"]
        );

        // Saved compacted (format 2, with file numbers and the journal position) and loaded again.
        index.roots[0].journal = Some(Journal {
            id: 9,
            next_usn: 555,
        });
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("index.bin");
        index.save(&file).unwrap();
        let mut loaded = NameIndex::load(&file).unwrap();
        assert_eq!(paths(&loaded), paths(&index));
        assert_eq!(
            loaded.len(),
            loaded.live_len(),
            "deleted entries are not saved"
        );
        assert_eq!(
            loaded.roots[0].journal,
            Some(Journal {
                id: 9,
                next_usn: 555
            })
        );
        let mut maps = loaded.key_maps();
        loaded.apply_changes(
            0,
            &mut maps[0],
            &[change(
                201,
                200,
                REASON_FILE_DELETE | REASON_CLOSE,
                "plan.md",
                false,
            )],
        );
        assert_eq!(paths(&loaded), vec![r"Q:\Projects", r"Q:\Users"]);
        let compact = loaded.compacted();
        assert_eq!(paths(&compact), paths(&loaded));
        assert_eq!(compact.garbage(), 0.0);
    }

    #[test]
    fn live_renames_split_across_reads_and_impossible_moves_keep_the_tree_whole() {
        use usn::*;
        let mut index = drive(&[
            (100, 5, "Docs", true),
            (101, 100, "Sub", true),
            (102, 101, "a.txt", false),
            (103, 5, "x.txt", false),
            (103, 100, "x link.txt", false), // a second name (hard link) of the same file
        ]);
        let mut maps = index.key_maps();
        // The old name arrives at the end of one read, the new name at the start of the next.
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(
                103,
                100,
                REASON_RENAME_OLD_NAME,
                "x link.txt",
                false,
            )],
        );
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(
                103,
                100,
                REASON_RENAME_NEW_NAME,
                "renamed link.txt",
                false,
            )],
        );
        let all = paths(&index);
        assert!(
            all.contains(&r"Q:\x.txt".to_string()),
            "the other link keeps its name: {all:?}"
        );
        assert!(
            all.contains(&r"Q:\Docs\renamed link.txt".to_string()),
            "{all:?}"
        );

        // A folder "moved into its own subfolder" (out-of-order records) is not applied.
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(100, 101, REASON_RENAME_NEW_NAME, "Docs", true)],
        );
        for (i, &p) in index.parent.iter().enumerate() {
            if index.flags[i] & FLAG_DELETED == 0 && p != NONE {
                assert!(
                    index.flags[p as usize] & FLAG_DELETED == 0,
                    "live entries keep live parents"
                );
            }
        }
        assert!(paths(&index).contains(&r"Q:\Docs\Sub\a.txt".to_string()));

        // Renames alone (no deleted rows) still count as garbage, so the text gets compacted.
        for n in 0..50 {
            index.apply_changes(
                0,
                &mut maps[0],
                &[change(
                    102,
                    101,
                    REASON_RENAME_NEW_NAME,
                    &format!("name-{n}.txt"),
                    false,
                )],
            );
        }
        assert!(index.garbage() > 0.2, "{}", index.garbage());
        let compact = index.compacted();
        assert_eq!(paths(&compact), paths(&index));
        assert_eq!(compact.garbage(), 0.0);
        assert_eq!(compact.build_id, index.build_id);
    }

    #[test]
    fn size_groups_over_several_folders_report_missing_ones_and_scoped_completeness() {
        let dir = tempfile::tempdir().unwrap();
        for d in ["a", "b", "c"] {
            fs::create_dir(dir.path().join(d)).unwrap();
        }
        fs::write(dir.path().join("a").join("one.bin"), vec![1u8; 300]).unwrap();
        fs::write(dir.path().join("b").join("two.bin"), vec![2u8; 300]).unwrap();
        fs::write(dir.path().join("c").join("three.bin"), vec![3u8; 300]).unwrap();
        fs::write(dir.path().join("a").join("empty1"), b"").unwrap();
        fs::write(dir.path().join("b").join("empty2"), b"").unwrap();
        let index = build(dir.path());
        let a = dir.path().join("a").to_string_lossy().into_owned();
        let b = dir.path().join("b").to_string_lossy().into_owned();

        let two = index
            .size_groups(&[a.clone(), b.clone(), r"Z:\nope".into()], 1, 10, 10)
            .unwrap();
        assert_eq!(
            two.total_groups, 1,
            "the pair across a and b; c is not asked for"
        );
        assert_eq!(two.groups[0].count, 2);
        assert_eq!(two.missing, vec![r"Z:\nope".to_string()]);
        assert!(two.complete);
        let with_empty = index.size_groups(&[a, b], 0, 10, 10).unwrap();
        assert_eq!(
            with_empty.total_groups, 2,
            "a minimum of 0 includes empty files"
        );
    }

    #[test]
    fn a_checkpoint_never_overwrites_another_build() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("f.txt"), "x").unwrap();
        let file = dir.path().join("idx").join("index.bin");
        let mine = build(dir.path());
        mine.save(&file).unwrap();
        assert_eq!(saved_build_id(&file), Some(mine.build_id));
        assert!(
            mine.save_checked(&file, true).unwrap(),
            "my own build: saved"
        );

        let theirs = build(dir.path());
        assert_ne!(
            theirs.build_id, mine.build_id,
            "two builds, even in the same second"
        );
        theirs.save(&file).unwrap();
        assert!(
            !mine.save_checked(&file, true).unwrap(),
            "someone else's build: left alone"
        );
        assert_eq!(saved_build_id(&file), Some(theirs.build_id));
        assert_eq!(NameIndex::load(&file).unwrap().build_id, theirs.build_id);
    }

    #[test]
    fn a_checkpoint_replaces_the_build_its_own_failed_save_left() {
        // Plan S4: a fresh build could not be saved (a full disk), so the file still holds the build before it.
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("f.txt"), "x").unwrap();
        let file = dir.path().join("index.bin");
        let old = build(dir.path());
        old.save(&file).unwrap();
        let fresh = build(dir.path());
        assert!(
            fresh
                .save_replacing(&file, true, Some(old.build_id))
                .unwrap(),
            "the build its own save left: replaced once there is room"
        );
        assert_eq!(saved_build_id(&file), Some(fresh.build_id));

        let theirs = build(dir.path());
        theirs.save(&file).unwrap();
        assert!(
            !fresh
                .save_replacing(&file, true, Some(old.build_id))
                .unwrap(),
            "a build saved by someone else meanwhile: left alone"
        );
        assert_eq!(saved_build_id(&file), Some(theirs.build_id));
    }

    #[test]
    #[cfg(windows)]
    fn a_failed_save_leaves_no_half_written_file() {
        use std::os::windows::fs::OpenOptionsExt;
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("f.txt"), "x").unwrap();
        let file = dir.path().join("index.bin");
        let index = build(dir.path());
        index.save(&file).unwrap();
        // Held open without sharing: the finished file cannot be moved into place, as when the disk is full.
        let _held = fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&file)
            .unwrap();
        assert!(index.save(&file).is_err());
        let left: Vec<_> = fs::read_dir(dir.path())
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .filter(|n| n.ends_with(".tmp"))
            .collect();
        assert!(left.is_empty(), "left behind: {left:?}");
    }

    #[test]
    #[cfg(windows)] // file reference numbers are an NTFS feature
    fn hard_link_records_follow_the_file_on_disk_not_just_the_name() {
        use usn::*;
        let dir = tempfile::tempdir().unwrap();
        let root = format!("{}\\", dir.path().to_string_lossy().trim_end_matches('\\'));
        let c = dir.path().join("c.txt");
        let a = dir.path().join("a.txt");
        fs::write(&c, "c").unwrap();
        fs::write(&a, "a").unwrap();
        let frn = |p: &Path| file_reference(p.to_str().unwrap()).unwrap().unwrap();
        let (fc, fa) = (frn(&c), frn(&a));
        let raw = |key: u64, name: &str| Raw {
            key,
            parent: 5,
            name: name.into(),
            attrs: 0,
            size: 1,
            mtime: 0,
            stat: true,
        };
        let mut index = NameIndex::default();
        index.add_tree(
            &root,
            vec![raw(fc, "c.txt"), raw(fa, "a.txt"), raw(fc, "bad<name>.txt")],
            5,
        );
        index.roots.push(RootInfo {
            path: root.clone(),
            method: "mft".into(),
            entries: 3,
            error: None,
            journal: None,
            journal_error: None,
        });
        let mut maps = index.key_maps();
        let names = |index: &NameIndex| -> Vec<String> {
            let mut v: Vec<String> = (0..index.len() as u32)
                .filter(|&i| !index.deleted(i) && index.flags[i as usize] & FLAG_ROOT == 0)
                .map(|i| index.name(i).to_string())
                .collect();
            v.sort();
            v
        };

        // a.txt now names another file: the old file's link is gone.
        fs::rename(&a, dir.path().join("a-old.txt")).unwrap(); // the old file lives on elsewhere
        fs::write(&a, "another file").unwrap();
        assert_ne!(frn(&a), fa);
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(fa, 5, REASON_HARD_LINK_CHANGE, "a.txt", false)],
        );
        assert!(!names(&index).contains(&"a.txt".to_string()));

        // A real new link of c.txt is added.
        fs::hard_link(&c, dir.path().join("b.txt")).unwrap();
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(fc, 5, REASON_HARD_LINK_CHANGE, "b.txt", false)],
        );
        assert!(names(&index).contains(&"b.txt".to_string()));

        // A name the disk cannot be asked about stays as it was.
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(
                fc,
                5,
                REASON_HARD_LINK_CHANGE,
                "bad<name>.txt",
                false,
            )],
        );
        assert!(names(&index).contains(&"bad<name>.txt".to_string()));
    }

    #[test]
    fn close_records_become_one_activity_event_each() {
        use super::activity::Kind;
        use usn::*;
        let mut index = drive(&[
            (100, 5, "Docs", true),
            (101, 5, "Photos", true),
            (102, 100, "draft.txt", false),
            (103, 100, "old.txt", false),
            (104, 100, "notes.txt", false),
        ]);
        let mut maps = index.key_maps();
        let mut events = Vec::new();
        let close = REASON_CLOSE;
        let records = [
            // a new file: create, a write, then the close that sums them up
            change(200, 100, REASON_FILE_CREATE, "new.txt", false),
            change(200, 100, REASON_FILE_CREATE | 0x2, "new.txt", false),
            change(200, 100, REASON_FILE_CREATE | 0x2 | close, "new.txt", false),
            // renamed in place
            change(102, 100, REASON_RENAME_OLD_NAME, "draft.txt", false),
            change(102, 100, REASON_RENAME_NEW_NAME, "final.txt", false),
            change(102, 100, REASON_RENAME_NEW_NAME | close, "final.txt", false),
            // moved to another folder
            change(104, 100, REASON_RENAME_OLD_NAME, "notes.txt", false),
            change(104, 101, REASON_RENAME_NEW_NAME | close, "notes.txt", false),
            // written
            change(103, 100, 0x2 | close, "old.txt", false),
            // a temporary file: created and deleted before it was closed
            change(300, 100, REASON_FILE_CREATE, "~tmp1.tmp", false),
            change(
                300,
                100,
                REASON_FILE_CREATE | REASON_FILE_DELETE | close,
                "~tmp1.tmp",
                false,
            ),
            // deleted
            change(103, 100, REASON_FILE_DELETE | close, "old.txt", false),
            // attributes only: not activity
            change(101, 5, REASON_BASIC_INFO_CHANGE | close, "Photos", true),
        ];
        index.apply_changes_logged(0, &mut maps[0], &records, Some(&mut events));
        let got: Vec<(Kind, &str, Option<&str>)> = events
            .iter()
            .map(|e| (e.kind, e.path.as_str(), e.old_path.as_deref()))
            .collect();
        assert_eq!(
            got,
            [
                (Kind::Created, r"Q:\Docs\new.txt", None),
                (
                    Kind::Renamed,
                    r"Q:\Docs\final.txt",
                    Some(r"Q:\Docs\draft.txt")
                ),
                (
                    Kind::Moved,
                    r"Q:\Photos\notes.txt",
                    Some(r"Q:\Docs\notes.txt")
                ),
                (Kind::Modified, r"Q:\Docs\old.txt", None),
                (Kind::Deleted, r"Q:\Docs\old.txt", None),
            ]
        );
        assert!(events.iter().all(|e| e.time == 1_700_000_000 && !e.is_dir));

        // The same records without a log change the index the same way.
        let mut plain = drive(&[
            (100, 5, "Docs", true),
            (101, 5, "Photos", true),
            (102, 100, "draft.txt", false),
            (103, 100, "old.txt", false),
            (104, 100, "notes.txt", false),
        ]);
        let mut plain_maps = plain.key_maps();
        plain.apply_changes(0, &mut plain_maps[0], &records);
        assert_eq!(paths(&plain), paths(&index));
    }

    #[test]
    fn a_replayed_move_reports_the_old_folder_from_the_journal() {
        use super::activity::Kind;
        use usn::*;
        // The drive table was read after notes.txt had already moved to Photos; the journal then replays the move.
        let mut index = drive(&[
            (100, 5, "Docs", true),
            (101, 5, "Photos", true),
            (104, 101, "notes.txt", false),
        ]);
        let mut maps = index.key_maps();
        let mut events = Vec::new();
        index.apply_changes_logged(
            0,
            &mut maps[0],
            &[
                change(104, 100, REASON_RENAME_OLD_NAME, "notes.txt", false),
                change(
                    104,
                    101,
                    REASON_RENAME_NEW_NAME | REASON_CLOSE,
                    "notes.txt",
                    false,
                ),
            ],
            Some(&mut events),
        );
        assert_eq!(events.len(), 1);
        assert_eq!(events[0].kind, Kind::Moved);
        assert_eq!(events[0].path, r"Q:\Photos\notes.txt");
        assert_eq!(events[0].old_path.as_deref(), Some(r"Q:\Docs\notes.txt"));
    }

    #[test]
    fn a_rename_split_by_compaction_still_reports_its_old_path() {
        use super::activity::Kind;
        use usn::*;
        let mut index = drive(&[
            (100, 5, "Docs", true),
            (102, 100, "a.txt", false),
            (103, 5, "gone.txt", false),
        ]);
        let mut maps = index.key_maps();
        let mut events = Vec::new();
        index.apply_changes_logged(
            0,
            &mut maps[0],
            &[
                change(103, 5, REASON_FILE_DELETE | REASON_CLOSE, "gone.txt", false),
                change(102, 100, REASON_RENAME_OLD_NAME, "a.txt", false),
            ],
            Some(&mut events),
        );
        index.compact_live(&mut maps);
        index.apply_changes_logged(
            0,
            &mut maps[0],
            &[change(
                102,
                100,
                REASON_RENAME_NEW_NAME | REASON_CLOSE,
                "b.txt",
                false,
            )],
            Some(&mut events),
        );
        assert_eq!(events.len(), 2);
        assert_eq!(events[1].kind, Kind::Renamed);
        assert_eq!(events[1].path, r"Q:\Docs\b.txt");
        assert_eq!(events[1].old_path.as_deref(), Some(r"Q:\Docs\a.txt"));
    }

    #[test]
    fn a_rename_waiting_for_its_new_name_survives_compaction() {
        use usn::*;
        let mut index = drive(&[
            (100, 5, "Docs", true),
            (103, 5, "x.txt", false),
            (103, 100, "x link.txt", false),
            (104, 5, "gone.txt", false),
        ]);
        let mut maps = index.key_maps();
        index.apply_changes(
            0,
            &mut maps[0],
            &[
                change(104, 5, REASON_FILE_DELETE | REASON_CLOSE, "gone.txt", false),
                change(103, 100, REASON_RENAME_OLD_NAME, "x link.txt", false),
            ],
        );
        index.compact_live(&mut maps); // between the two records
        assert_eq!(index.garbage(), 0.0);
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(
                103,
                100,
                REASON_RENAME_NEW_NAME,
                "renamed link.txt",
                false,
            )],
        );
        let all = paths(&index);
        assert!(all.contains(&r"Q:\x.txt".to_string()), "{all:?}");
        assert!(
            all.contains(&r"Q:\Docs\renamed link.txt".to_string()),
            "{all:?}"
        );
        assert!(!all.contains(&r"Q:\Docs\x link.txt".to_string()), "{all:?}");
    }

    #[test]
    fn a_move_into_its_own_subtree_is_refused_at_any_depth() {
        use usn::*;
        // A folder chain 5,000 levels deep under "top".
        let mut records = vec![(100u64, 5u64, "top".to_string(), true)];
        for level in 1..=5000u64 {
            records.push((100 + level, 100 + level - 1, format!("d{level}"), true));
        }
        let refs: Vec<(u64, u64, &str, bool)> = records
            .iter()
            .map(|(k, p, n, d)| (*k, *p, n.as_str(), *d))
            .collect();
        let mut index = drive(&refs);
        let mut maps = index.key_maps();
        let before = index.live_len();
        index.apply_changes(
            0,
            &mut maps[0],
            &[change(100, 5100, REASON_RENAME_NEW_NAME, "top", true)],
        );
        assert_eq!(index.live_len(), before, "nothing was moved or deleted");
        let deepest = (0..index.len() as u32)
            .find(|&i| index.name(i) == "d5000")
            .unwrap();
        // Every level still reaches the root through live parents.
        let (mut up, mut levels) = (deepest, 0);
        while index.flags[up as usize] & FLAG_ROOT == 0 {
            assert!(!index.deleted(up));
            up = index.parent[up as usize];
            levels += 1;
        }
        assert_eq!(levels, 5001);
        assert_eq!(
            index.compacted().live_len(),
            before,
            "compaction keeps the whole chain"
        );
    }

    #[test]
    fn format_1_index_files_still_load_without_live_updates() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("v1.bin");
        let mut b: Vec<u8> = Vec::new();
        let s = |b: &mut Vec<u8>, t: &str| {
            b.extend((t.len() as u32).to_le_bytes());
            b.extend(t.as_bytes());
        };
        b.extend(MAGIC_V1);
        b.extend(1_700_000_000i64.to_le_bytes());
        b.extend(12u64.to_le_bytes());
        b.extend(1u32.to_le_bytes());
        s(&mut b, r"Q:\");
        s(&mut b, "mft");
        b.extend(1u64.to_le_bytes());
        s(&mut b, "");
        b.extend(2u32.to_le_bytes());
        for (parent, flags, name) in [(NONE, FLAG_DIR | FLAG_ROOT, r"Q:\"), (0, 0, "a.txt")] {
            b.extend(parent.to_le_bytes());
            b.push(flags);
            b.extend(5u64.to_le_bytes());
            b.extend(0i64.to_le_bytes());
            s(&mut b, name);
        }
        fs::write(&file, b).unwrap();
        let index = NameIndex::load(&file).unwrap();
        assert_eq!(paths(&index), vec![r"Q:\a.txt"]);
        assert_eq!(
            index.roots[0].journal, None,
            "no file numbers: rebuild for live updates"
        );
    }

    #[test]
    fn format_2_index_files_still_load_with_their_journal() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("v2.bin");
        let mut b: Vec<u8> = Vec::new();
        let s = |b: &mut Vec<u8>, t: &str| {
            b.extend((t.len() as u32).to_le_bytes());
            b.extend(t.as_bytes());
        };
        b.extend(MAGIC);
        b.extend(1_700_000_000i64.to_le_bytes());
        b.extend(12u64.to_le_bytes());
        b.extend(77u64.to_le_bytes()); // build id
        b.extend(1u32.to_le_bytes());
        s(&mut b, r"Q:\");
        s(&mut b, "mft");
        b.extend(2u64.to_le_bytes());
        s(&mut b, "");
        b.extend(9u64.to_le_bytes()); // journal id
        b.extend(100i64.to_le_bytes()); // next USN
        b.extend(2u32.to_le_bytes());
        for (parent, flags, name, key) in [
            (NONE, FLAG_DIR | FLAG_ROOT, r"Q:\", 5u64),
            (0, 0, "a.txt", 42),
        ] {
            b.extend(parent.to_le_bytes());
            b.push(flags);
            b.extend(5u64.to_le_bytes());
            b.extend(1_600_000_000i64.to_le_bytes());
            b.extend(key.to_le_bytes());
            s(&mut b, name);
        }
        fs::write(&file, b).unwrap();
        let index = NameIndex::load(&file).unwrap();
        assert_eq!(paths(&index), vec![r"Q:\a.txt"]);
        assert_eq!(index.build_id, 77);
        assert_eq!(
            index.roots[0].journal,
            Some(Journal {
                id: 9,
                next_usn: 100
            })
        );
        assert_eq!(index.keys, vec![5, 42]);

        // Saving writes the compact format, which keeps everything.
        index.save(&file).unwrap();
        assert_eq!(&fs::read(&file).unwrap()[..8], MAGIC_V3);
        assert_eq!(saved_build_id(&file), Some(77));
        let again = NameIndex::load(&file).unwrap();
        assert_eq!(paths(&again), vec![r"Q:\a.txt"]);
        assert_eq!(again.keys, vec![5, 42]);
        assert_eq!(again.mtime, vec![1_600_000_000, 1_600_000_000]);
        assert_eq!(
            again.roots[0].journal,
            Some(Journal {
                id: 9,
                next_usn: 100
            })
        );
    }

    #[test]
    fn compact_format_round_trips_every_column() {
        let mut index = NameIndex::default();
        let root = index.push(r"R:\", NONE, FLAG_DIR | FLAG_ROOT, 0, UNKNOWN_TIME, 5);
        let mut parent = root;
        // Deep and wide, with unknown times, large sizes and keys that jump around, and non-ASCII names.
        for i in 0..20_000u32 {
            let dir = i % 97 == 0;
            let name = format!(
                "{}-\u{00e9}\u{4e2d}-{i}{}",
                if i % 3 == 0 { "Ü" } else { "n" },
                if dir { "" } else { ".txt" }
            );
            let at = index.push(
                &name,
                parent,
                if dir { FLAG_DIR } else { 0 },
                if i % 5 == 0 {
                    u64::MAX / 3
                } else {
                    u64::from(i) * 4096
                },
                if i % 11 == 0 {
                    UNKNOWN_TIME
                } else {
                    1_700_000_000 - i64::from(i) * 37
                },
                (u64::from(i % 7) << 48) | u64::from(i * 13 % 9_999),
            );
            if dir {
                parent = at;
            }
        }
        index.flags[100] |= FLAG_DELETED; // dropped on save, with nothing under it (a file)
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("c.bin");
        index.save(&file).unwrap();
        let loaded = NameIndex::load(&file).unwrap();
        let expected = index.compacted();
        assert_eq!(loaded.len(), expected.len());
        assert_eq!(loaded.parent, expected.parent);
        assert_eq!(loaded.flags, expected.flags);
        assert_eq!(loaded.size, expected.size);
        assert_eq!(loaded.mtime, expected.mtime);
        assert_eq!(loaded.keys, expected.keys);
        for i in 0..loaded.len() as u32 {
            assert_eq!(loaded.name(i), expected.name(i));
        }
    }

    #[test]
    fn damaged_compact_files_are_refused_without_a_panic() {
        let mut index = NameIndex::default();
        let root = index.push(r"R:\", NONE, FLAG_DIR | FLAG_ROOT, 0, 0, 5);
        for i in 0..3_000u32 {
            index.push(
                &format!("file-{i}.dat"),
                root,
                0,
                u64::from(i),
                i64::from(i),
                u64::from(i),
            );
        }
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("d.bin");
        index.save(&file).unwrap();
        let good = fs::read(&file).unwrap();
        let bad = dir.path().join("bad.bin");
        // Every byte after the magic changed in turn (every 7th, to keep it quick), and the file cut at many places.
        for at in (8..good.len()).step_by(7) {
            let mut b = good.clone();
            b[at] ^= 0x5a;
            fs::write(&bad, &b).unwrap();
            assert!(
                NameIndex::load(&bad).is_err(),
                "a change at byte {at} was not caught"
            );
        }
        for cut in (8..good.len()).step_by(97) {
            fs::write(&bad, &good[..cut]).unwrap();
            assert!(NameIndex::load(&bad).is_err(), "a file cut at {cut} loaded");
        }
    }

    fn build(dir: &Path) -> NameIndex {
        NameIndex::build(
            &[dir.to_string_lossy().into_owned()],
            &BuildControl::default(),
        )
        .unwrap()
    }

    fn names(index: &NameIndex, q: &str) -> Vec<String> {
        index
            .search(&Query::parse(q), 100)
            .results
            .into_iter()
            .map(|h| h.name)
            .collect()
    }

    #[test]
    fn parse_rules() {
        let q = Query::parse(r#"tax "return 2024" !draft ext:pdf;.docx *.iso projects\ folder:"#);
        assert_eq!(q.terms.len(), 5);
        assert_eq!(q.terms[1].text, "return 2024");
        assert!(q.terms[2].negate);
        assert_eq!(q.extensions, vec!["pdf", "docx"]);
        assert_eq!(q.terms[3].kind, TermKind::Wildcard);
        assert_eq!(q.terms[4].kind, TermKind::Path);
        assert!(q.folders_only);
    }

    /// Plan D3: OR, NOT and folder:<path> in the file-name search.
    #[test]
    fn or_not_and_folder_path() {
        let q = Query::parse(r#"a OR b c "OR" NOT d x | y"#);
        assert_eq!(q.any_of.len(), 2);
        assert_eq!(
            q.any_of[0]
                .iter()
                .map(|t| t.text.as_str())
                .collect::<Vec<_>>(),
            ["a", "b"]
        );
        assert_eq!(
            q.any_of[1]
                .iter()
                .map(|t| t.text.as_str())
                .collect::<Vec<_>>(),
            ["x", "y"]
        );
        assert_eq!(
            q.terms.iter().map(|t| t.text.as_str()).collect::<Vec<_>>(),
            ["c", "or", "d"]
        );
        assert!(q.terms[2].negate);
        assert!(Query::parse("tax NOT ext:pdf").error.is_some());
        assert!(Query::parse("tax NOT regex:^a").patterns[0].negate);
        assert_eq!(
            Query::parse("OR tax OR").terms.len(),
            1,
            "a dangling OR is ignored"
        );

        let dir = sandbox();
        let index = build(dir.path());
        let mut both = names(&index, "readme OR main.rs");
        both.sort();
        assert_eq!(both, ["README.md", "main.rs", "notes readme.txt"]);
        assert_eq!(names(&index, "readme NOT notes"), ["README.md"]);
        assert_eq!(names(&index, "img_0001 | img_0002 ext:jpg").len(), 2);
        assert!(
            names(&index, "readme or").is_empty(),
            "lower-case or is a word"
        );
        let under = format!(r"readme folder:{}\Projects\winhance\", dir.path().display());
        assert_eq!(names(&index, &under), ["README.md"]);
        let quoted = format!(
            r#"readme "folder:{}\Projects\winhance""#,
            dir.path().display()
        );
        assert_eq!(names(&index, &quoted), ["README.md"]);

        // One item at a time (saved-search alerts, plan D13).
        let q = Query::parse(
            r"invoice OR receipt ext:pdf !draft folder:C:\Users\me\Downloads size:<1mb",
        );
        assert!(q.matches_item(r"C:\Users\Me\Downloads\Receipt 12.PDF", false, 500, Some(0)));
        assert!(!q.matches_item(r"C:\Users\Me\Downloads\Receipt draft.pdf", false, 500, None));
        assert!(!q.matches_item(r"C:\Users\Me\Desktop\Receipt.pdf", false, 500, None));
        assert!(!q.matches_item(r"C:\Users\Me\Downloads\Receipt.pdf", false, 5 << 20, None));
        assert!(!q.matches_item(r"C:\Users\Me\Downloads\Receipt.pdf", true, 0, None));
        let now = chrono::Local::now().timestamp();
        assert!(Query::parse("dm:today").matches_item(r"C:\a.txt", false, 1, Some(now)));
        assert!(!Query::parse("dm:today").matches_item(r"C:\a.txt", false, 1, None));
    }

    #[test]
    fn wildcards() {
        assert!(wildcard_match("*.jpg", "img_0001.jpg"));
        assert!(wildcard_match("img_????.jpg", "img_0001.jpg"));
        assert!(!wildcard_match("img_???.jpg", "img_0001.jpg"));
        assert!(wildcard_match("*", ""));
        assert!(!wildcard_match("*.png", "a.png.txt"));
        assert!(wildcard_match("*.jpg", "HOLIDAY.JPG"), "case-insensitive");
        assert!(wildcard_match("r?sum?.*", "Résumé.PDF"));
        assert!(contains_ci("Quarterly REPORT.xlsx", "report"));
        assert!(contains_ci("Résumé 2024", "résumé"));
        assert!(!contains_ci("abc", "abcd"));
    }

    #[test]
    fn walk_and_search() {
        let dir = sandbox();
        let index = build(dir.path());
        assert_eq!(index.roots[0].method, "scan");
        assert_eq!(index.file_count(), 6);
        assert_eq!(index.folder_count(), 5);

        assert_eq!(
            names(&index, "readme"),
            vec!["README.md", "notes readme.txt"]
        );
        assert_eq!(names(&index, "tax 2024"), vec!["Tax Return 2024.pdf"]);
        assert_eq!(names(&index, "img_????.jpg").len(), 2);
        assert_eq!(
            names(&index, "ext:jpg"),
            vec!["IMG_0001.jpg", "IMG_0002.JPG"]
        );
        assert_eq!(names(&index, "2024 folder:"), vec!["2024 Trip"]);
        assert_eq!(names(&index, "2024 file:"), vec!["Tax Return 2024.pdf"]);
        assert_eq!(names(&index, r"winhance\ .rs"), vec!["main.rs"]);
        assert_eq!(names(&index, "readme !notes"), vec!["README.md"]);
        assert!(names(&index, "nothing-like-this").is_empty());

        let hit = &index.search(&Query::parse("IMG_0001"), 10).results[0];
        assert_eq!(hit.size, 2048);
        assert!(hit.modified.is_some());
        assert!(hit.path.ends_with(r"Photos\2024 Trip\IMG_0001.jpg"));
        assert!(hit.folder.ends_with(r"Photos\2024 Trip"));
        assert!(!hit.missing);
    }

    #[test]
    fn ranking_exact_then_prefix() {
        let dir = tempfile::tempdir().unwrap();
        for n in ["my report.txt", "report", "report-final.txt", "areport.txt"] {
            fs::write(dir.path().join(n), "x").unwrap();
        }
        let index = build(dir.path());
        assert_eq!(
            names(&index, "report"),
            vec!["report", "report-final.txt", "my report.txt", "areport.txt"]
        );
        let largest = index.search_sorted(&Query::parse("file:"), 3, SortBy::Size);
        assert_eq!(largest.results.len(), 3);
        assert!(largest.results.windows(2).all(|w| w[0].size >= w[1].size));
        let everything = index.search_sorted(&Query::default(), 100, SortBy::Modified);
        assert_eq!(
            everything.total, 4,
            "an empty query sorted by date lists everything"
        );
        let limited = index.search(&Query::parse("report"), 2);
        assert_eq!(limited.total, 4);
        assert_eq!(limited.results.len(), 2);
    }

    #[test]
    fn save_load_round_trip_and_missing() {
        let dir = sandbox();
        let index = build(dir.path());
        let file = dir.path().join("index.bin");
        index.save(&file).unwrap();
        let loaded = NameIndex::load(&file).unwrap();
        assert_eq!(loaded.len(), index.len());
        assert_eq!(loaded.roots[0].path, index.roots[0].path);
        assert_eq!(names(&loaded, "tax"), vec!["Tax Return 2024.pdf"]);

        fs::remove_file(dir.path().join(r"Photos\Tax Return 2024.pdf")).unwrap();
        assert!(loaded.search(&Query::parse("tax"), 10).results[0].missing);

        fs::write(&file, b"garbage!").unwrap();
        assert!(NameIndex::load(&file).is_err());
    }

    #[test]
    fn a_damaged_index_file_is_caught_whatever_part_is_hit() {
        let dir = sandbox();
        let index = build(dir.path());
        let file = dir.path().join("index.bin");
        index.save(&file).unwrap();
        let good = fs::read(&file).unwrap();
        assert_eq!(
            &good[good.len() - 16..good.len() - 8],
            FOOTER,
            "saved files end with the checksum"
        );

        // A changed byte in a name (the file still reads, only the checksum knows).
        let mut flipped = good.clone();
        let at = flipped.windows(3).rposition(|w| w == b"Tax").unwrap();
        flipped[at] = b'M';
        fs::write(&file, &flipped).unwrap();
        let e = NameIndex::load(&file)
            .err()
            .expect("a changed byte is caught");
        assert!(is_damage(&e) && e.to_string().contains("checksum"), "{e}");

        // Cut short (a save that never finished writing), with junk after it, or not an index at all.
        for bad in [
            &good[..good.len() / 2],
            &[&good[..], b"extra"].concat()[..],
            b"garbage!",
        ] {
            fs::write(&file, bad).unwrap();
            let e = NameIndex::load(&file).err().expect("damage is caught");
            assert!(is_damage(&e), "{e}");
        }

        // A file without the checksum (saved before the self-check, or edited by hand) still loads.
        fs::write(&file, &good[..good.len() - 16]).unwrap();
        assert_eq!(NameIndex::load(&file).unwrap().len(), index.len());

        // Missing is not damaged.
        let gone = NameIndex::load(&dir.path().join("none.bin")).err().unwrap();
        assert!(!is_damage(&gone));
    }

    #[test]
    fn a_damaged_index_is_set_aside_with_its_folders_and_half_written_files_are_removed() {
        let dir = sandbox();
        let index = build(dir.path());
        let file = dir.path().join("search-index.bin");
        index.save(&file).unwrap();
        let mut bytes = fs::read(&file).unwrap();
        bytes.truncate(bytes.len() - 40);
        fs::write(&file, &bytes).unwrap();
        fs::write(dir.path().join("search-index.4242.tmp"), vec![0u8; 1000]).unwrap();
        fs::write(dir.path().join("search-index.keep.tmp"), b"not ours").unwrap();
        fs::write(dir.path().join("search-index.bin.damaged"), b"older").unwrap();

        let r = set_aside(&file).unwrap();

        assert_eq!(
            r.roots,
            vec![index.roots[0].path.clone()],
            "the folders to build again"
        );
        assert_eq!((r.temps_removed, r.temp_bytes_removed), (1, 1000));
        assert!(!file.exists());
        let moved = dir.path().join("search-index.bin.damaged");
        assert_eq!(r.moved_to.as_deref(), Some(moved.to_str().unwrap()));
        assert_eq!(
            fs::read(&moved).unwrap(),
            bytes,
            "the newest damaged file replaces the older one"
        );
        assert!(
            dir.path().join("search-index.keep.tmp").exists(),
            "only half-written index files go"
        );

        // Nothing to do: still fine.
        let again = clean_temps(&file).unwrap();
        assert_eq!(again.temps_removed, 0);
        assert!(set_aside(&dir.path().join("missing").join("x.bin"))
            .unwrap()
            .roots
            .is_empty());
        assert!(is_temp_name("search-index.12.tmp", "search-index"));
        assert!(!is_temp_name("search-index..tmp", "search-index"));
        assert!(!is_temp_name("search-index.bin", "search-index"));
    }

    #[test]
    fn nested_roots_merged_and_bad_root_rejected() {
        let dir = sandbox();
        let outer = dir.path().to_string_lossy().into_owned();
        let inner = dir.path().join("Photos").to_string_lossy().into_owned();
        let index =
            NameIndex::build(&[inner, outer.clone() + "\\"], &BuildControl::default()).unwrap();
        assert_eq!(index.roots.len(), 1);
        assert_eq!(index.roots[0].path, outer);
        assert!(NameIndex::build(&[outer + r"\no-such-folder"], &BuildControl::default()).is_err());
    }

    #[cfg(windows)]
    #[test]
    fn junctions_are_not_followed() {
        let dir = sandbox();
        let link = dir.path().join("loop");
        let status = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&link)
            .arg(dir.path())
            .output()
            .unwrap();
        assert!(status.status.success());
        let index = build(dir.path());
        assert_eq!(names(&index, "loop"), vec!["loop"]);
        assert_eq!(
            names(&index, "tax").len(),
            1,
            "the junction must not be walked"
        );
    }

    #[test]
    fn size_date_and_regex_filters() {
        let dir = sandbox();
        let index = build(dir.path());
        assert_eq!(names(&index, "size:>1kb file:"), vec!["IMG_0001.jpg"]);
        assert_eq!(names(&index, "img size:<1kb"), vec!["IMG_0002.JPG"]);
        assert_eq!(names(&index, "img size:10..2kb").len(), 2);
        assert!(names(&index, "size:>1gb").is_empty());
        assert_eq!(
            names(&index, "2024 folder: size:>2kb"),
            vec!["2024 Trip"],
            "folders are filtered by their total size (2058 bytes)"
        );
        assert_eq!(
            names(&index, r"regex:^img_\d{4}\.jpg$"),
            vec!["IMG_0001.jpg", "IMG_0002.JPG"]
        );
        assert_eq!(names(&index, r"img !regex:0002"), vec!["IMG_0001.jpg"]);
        assert_eq!(names(&index, "tax dm:today").len(), 1);
        assert_eq!(names(&index, "tax dm:1h").len(), 1);
        assert!(names(&index, "tax dm:>30d").is_empty());
        assert!(names(&index, "tax dm:2001").is_empty());
        assert_eq!(names(&index, "tax dm:2001..").len(), 1);
        assert!(Query::parse("regex:(").error.is_some());
        assert!(Query::parse("size:lots").error.is_some());
        assert!(Query::parse("dm:soon").error.is_some());
        assert!(!Query::parse("size:>1gb").is_empty());
    }

    #[test]
    fn size_and_date_parsing() {
        assert_eq!(parse_size_filter(">1kb"), Some((1025, u64::MAX)));
        assert_eq!(parse_size_filter("<=1.5mb"), Some((0, 1_572_864)));
        assert_eq!(parse_size_filter("1gb.."), Some((1 << 30, u64::MAX)));
        assert_eq!(parse_size_filter("empty"), Some((0, 0)));
        assert_eq!(parse_size_filter("<0"), Some((1, 0)));
        let now = chrono::Local::now();
        let (a, b) = parse_date_filter("2024", now).unwrap();
        assert_eq!(
            b - a,
            366 * 86_400,
            "2024 is a leap year (local time, no DST jump over a year)"
        );
        let (a, b) = parse_date_filter("2024-02", now).unwrap();
        assert!(b - a >= 28 * 86_400 && b - a <= 30 * 86_400);
        assert_eq!(parse_date_filter(">7d", now).unwrap().0, i64::MIN);
        assert_eq!(parse_date_filter("7d", now).unwrap().1, i64::MAX);
        assert!(parse_date_filter("2024-13", now).is_none());
    }

    #[test]
    fn size_groups_find_same_size_files_most_waste_first() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir(dir.path().join("sub")).unwrap();
        std::fs::write(dir.path().join("a.bin"), vec![1u8; 3000]).unwrap();
        std::fs::write(dir.path().join("sub").join("b.bin"), vec![2u8; 3000]).unwrap();
        std::fs::write(dir.path().join("c.bin"), vec![3u8; 10]).unwrap();
        std::fs::write(dir.path().join("d.bin"), vec![4u8; 10]).unwrap();
        std::fs::write(dir.path().join("e.bin"), vec![5u8; 10]).unwrap();
        std::fs::write(dir.path().join("lonely.bin"), vec![6u8; 7000]).unwrap();
        let index = build(dir.path());

        let all = index.size_groups(&[], 1, 10, 10).unwrap();
        assert_eq!(all.total_groups, 2);
        assert_eq!(all.total_files, 5);
        assert_eq!(all.groups[0].size, 3000, "3000 wasted beats 2 x 10");
        assert_eq!(all.groups[0].count, 2);
        assert_eq!(all.groups[1].count, 3);
        assert!(all.groups[0].paths.iter().any(|p| p.ends_with("b.bin")));

        assert_eq!(index.size_groups(&[], 100, 10, 10).unwrap().total_groups, 1);
        let capped = index.size_groups(&[], 1, 1, 2).unwrap();
        assert_eq!(capped.groups.len(), 1);
        let small = index.size_groups(&[], 1, 10, 2).unwrap();
        assert_eq!(
            small.groups[1].paths.len(),
            2,
            "paths are capped, count is not"
        );
        assert_eq!(small.groups[1].count, 3);

        let sub = dir.path().join("sub").to_string_lossy().into_owned();
        assert_eq!(
            index
                .size_groups(std::slice::from_ref(&sub), 1, 10, 10)
                .unwrap()
                .total_groups,
            0
        );
        assert!(index
            .size_groups(&[r"Z:\no\such".to_string()], 1, 10, 10)
            .is_err());
    }

    #[test]
    fn kinds_and_types_are_summed_per_root_and_per_folder() {
        let dir = sandbox();
        let index = build(dir.path());
        let all = index.kind_report(None, 100).unwrap();
        assert!(all.complete);
        assert_eq!(all.scopes.len(), 1, "one root");
        let root = &all.scopes[0];
        assert_eq!((root.size, root.files), (2080, 6));
        let kind = |name: &str| {
            let k = root.kinds.iter().find(|k| k.kind == name).unwrap();
            (k.size, k.files)
        };
        assert_eq!(kind("pictures"), (2058, 2));
        assert_eq!(kind("documents"), (10, 3));
        assert_eq!(kind("code"), (12, 1));
        assert_eq!(kind("video"), (0, 0));
        assert_eq!(
            root.kinds.iter().map(|k| k.size).sum::<u64>(),
            root.size,
            "every byte is in exactly one kind"
        );
        assert_eq!(root.type_count, 5);
        let jpg = &root.types[0];
        assert_eq!(
            (jpg.ext.as_str(), jpg.kind, jpg.size, jpg.files),
            ("jpg", "pictures", 2058, 2)
        );
        assert_eq!(jpg.largest, 2048);
        assert!(
            jpg.largest_path.ends_with("IMG_0001.jpg"),
            "{}",
            jpg.largest_path
        );
        assert!(jpg.newest > 0);

        // One folder, and only the largest types when fewer are asked for.
        let photos = dir.path().join("Photos").to_string_lossy().into_owned();
        let inside = index.kind_report(Some(&photos), 1).unwrap();
        assert_eq!(inside.scopes.len(), 1);
        assert_eq!((inside.scopes[0].size, inside.scopes[0].files), (2061, 3));
        assert_eq!(inside.scopes[0].types.len(), 1);
        assert_eq!(inside.scopes[0].type_count, 2);
        assert!(index.kind_report(Some(r"Z:\nowhere"), 10).is_err());

        // One scope per item inside a folder: each subfolder and each file, with its own kinds.
        let children = index.child_kind_report(Some(&photos), 1).unwrap();
        let mut seen: Vec<(String, &str, u64)> = children
            .scopes
            .iter()
            .map(|s| {
                let top = s.kinds.iter().max_by_key(|k| k.size).unwrap();
                (
                    s.path.rsplit('\\').next().unwrap().to_owned(),
                    top.kind,
                    s.size,
                )
            })
            .collect();
        seen.sort();
        assert_eq!(
            seen,
            vec![
                ("2024 Trip".to_owned(), "pictures", 2058),
                ("Tax Return 2024.pdf".to_owned(), "documents", 3)
            ]
        );
    }

    #[test]
    fn space_map_boxes_know_their_age_copies_and_what_is_safe_to_clean() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let big = vec![7u8; (COPY_MIN + 10) as usize];
        for folder in ["Projects", "Backup", "AppData\\Local\\Temp", "Old"] {
            fs::create_dir_all(root.join(folder)).unwrap();
        }
        fs::write(root.join("Projects").join("model.bin"), &big).unwrap();
        fs::write(root.join("Backup").join("MODEL.bin"), &big).unwrap(); // same name (any case) and size
        fs::write(root.join("Projects").join("notes.txt"), b"fresh").unwrap();
        fs::write(
            root.join("AppData\\Local\\Temp").join("setup.log"),
            vec![1u8; 300],
        )
        .unwrap();
        fs::write(root.join("Projects").join("crash.dmp"), vec![2u8; 40]).unwrap();
        let old = root.join("Old").join("letter.doc");
        fs::write(&old, vec![3u8; 500]).unwrap();
        let five_years = SystemTime::now() - std::time::Duration::from_secs(5 * 365 * 86_400);
        fs::File::options()
            .write(true)
            .open(&old)
            .unwrap()
            .set_modified(five_years)
            .unwrap();

        let index = build(root);
        let report = index
            .child_kind_report(Some(&root.to_string_lossy()), 1)
            .unwrap();
        let facts = |name: &str| {
            report
                .scopes
                .iter()
                .find(|s| s.path.ends_with(name))
                .unwrap_or_else(|| panic!("{name} missing"))
                .facts
                .unwrap()
        };
        let big = COPY_MIN + 10;
        let projects = facts("Projects");
        assert_eq!(projects.ages, [big + 5 + 40, 0, 0, 0]);
        assert_eq!(projects.copies, big);
        assert_eq!(projects.cleanable, 40, "a crash dump is safe to clean");
        assert_eq!(facts("Backup").copies, big);
        assert_eq!(facts("AppData").cleanable, 300, "everything inside Temp");
        assert_eq!(facts("Old").ages, [0, 0, 0, 500]);
        assert_eq!(facts("Old").copies + facts("Old").cleanable, 0);
        // The plain kind report does not pay for them.
        assert!(index.kind_report(None, 1).unwrap().scopes[0]
            .facts
            .is_none());
    }

    /// Timing on a real index: `WINHANCE_INDEX_FILE=... cargo test --release kind_report_timing -- --ignored --nocapture`.
    #[test]
    #[ignore = "needs WINHANCE_INDEX_FILE (a saved search index)"]
    fn kind_report_timing_on_a_saved_index() {
        let file = std::env::var("WINHANCE_INDEX_FILE").expect("WINHANCE_INDEX_FILE");
        let index = NameIndex::load(Path::new(&file)).unwrap();
        let report = index.kind_report(None, 30).unwrap();
        for s in &report.scopes {
            let top: Vec<String> = s
                .kinds
                .iter()
                .filter(|k| k.files > 0)
                .map(|k| format!("{} {} GB", k.kind, k.size >> 30))
                .collect();
            println!(
                "{}: {} files, {} types: {}",
                s.path,
                s.files,
                s.type_count,
                top.join(", ")
            );
        }
        println!(
            "{} entries in {} ms (complete: {})",
            index.len(),
            report.ms,
            report.complete
        );
        assert!(report.ms < 1000, "a kind report must take under a second");
        let boxes = index.child_kind_report(None, 1).unwrap();
        println!(
            "space map of the drives (with age, copies, safe to clean): {} ms",
            boxes.ms
        );
        assert!(boxes.ms < 2000, "a space map must take under two seconds");
    }

    #[test]
    fn folder_sizes_children_and_largest() {
        let dir = sandbox();
        let index = build(dir.path());
        let all = index.folder_sizes(None, false, 10).unwrap();
        // 6 + 12 + 1 + 2048 + 10 + 3 bytes
        assert_eq!(all.size, 2080);
        assert_eq!(all.files, 6);
        assert!(all.complete);
        assert_eq!(all.results.len(), 1, "one root");

        let root = dir.path().to_string_lossy().into_owned();
        let top = index.folder_sizes(Some(&root), false, 10).unwrap();
        assert_eq!(
            top.results
                .iter()
                .map(|r| r.name.as_str())
                .collect::<Vec<_>>(),
            vec!["Photos", "Projects"]
        );
        assert_eq!(top.results[0].size, 2061);
        assert_eq!(top.results[0].files, 3);

        let photos = dir.path().join("photos").to_string_lossy().into_owned();
        let inside = index.folder_sizes(Some(&photos), false, 10).unwrap();
        assert_eq!(
            inside.folder.as_deref().map(|f| f.ends_with("Photos")),
            Some(true)
        );
        assert_eq!(inside.results[0].name, "2024 Trip");
        assert_eq!(inside.results[1].name, "Tax Return 2024.pdf");
        assert!(!inside.results[1].is_dir);

        let largest = index.folder_sizes(Some(&root), true, 2).unwrap();
        assert_eq!(largest.results[0].name, "Photos");
        assert_eq!(largest.results[1].name, "2024 Trip");
        assert!(index.folder_sizes(Some(r"Q:\nowhere"), false, 10).is_err());

        let hit = &index.search(&Query::parse("2024 folder:"), 1).results[0];
        assert_eq!(hit.size, 2058, "folder hits carry the folder's total size");
    }

    #[test]
    fn cancel_stops_build() {
        let dir = sandbox();
        let ctrl = BuildControl::default();
        ctrl.cancel.store(true, Ordering::Relaxed);
        assert!(NameIndex::build(&[dir.path().to_string_lossy().into_owned()], &ctrl).is_err());
    }

    #[test]
    fn kind_filters_files_by_what_drive_atlas_calls_them() {
        let dir = sandbox();
        let index = build(dir.path());
        let names = |q: &str| -> Vec<String> {
            let mut v: Vec<String> = index
                .search(&Query::parse(q), 50)
                .results
                .into_iter()
                .map(|h| h.name)
                .collect();
            v.sort();
            v
        };
        assert_eq!(names("kind:photos"), vec!["IMG_0001.jpg", "IMG_0002.JPG"]);
        assert_eq!(
            names("kind:documents"),
            vec!["README.md", "Tax Return 2024.pdf", "notes readme.txt"]
        );
        assert_eq!(names("kind:code"), vec!["main.rs"]);
        assert_eq!(
            names("kind:pictures;code"),
            vec!["IMG_0001.jpg", "IMG_0002.JPG", "main.rs"]
        );
        assert_eq!(names("kind:documents tax"), vec!["Tax Return 2024.pdf"]);
        assert!(Query::parse("kind:spaceships").error.is_some());
        assert!(!Query::parse("kind:video").is_empty());
        // Largest of a kind: sort by size.
        let largest = index.search_sorted(&Query::parse("kind:pictures"), 1, SortBy::Size);
        assert_eq!(largest.results[0].name, "IMG_0001.jpg");
    }

    #[test]
    fn a_subtree_is_an_index_of_one_folder_with_its_stored_sizes_and_dates() {
        let dir = sandbox();
        let index = build(dir.path());
        let photos = dir.path().join("Photos").to_string_lossy().into_owned();
        let sub = index.subtree(&photos).unwrap();
        assert_eq!(sub.roots.len(), 1);
        assert_eq!(sub.roots[0].path, photos);
        assert_eq!(sub.file_count(), 3);
        assert_eq!(sub.folder_count(), 1);
        assert_ne!(sub.build_id, index.build_id);
        let found = sub.search(&Query::parse("img"), 10);
        assert_eq!(found.total, 2);
        assert!(found.results.iter().all(|h| h.path.starts_with(&photos)));
        let big = sub.search_sorted(&Query::parse("file:"), 1, SortBy::Size);
        assert_eq!(big.results[0].size, 2048);
        assert!(index.subtree(r"Z:\not\indexed").is_err());

        // Survives a save and load in the compact format.
        let file = dir.path().join("sub.bin");
        sub.save(&file).unwrap();
        let back = NameIndex::load(&file).unwrap();
        assert_eq!(back.file_count(), 3);
        assert_eq!(back.search(&Query::parse("tax"), 5).total, 1);
    }

    #[test]
    fn csv_lists_path_size_modified_and_kind_of_each_file() {
        let dir = sandbox();
        fs::write(dir.path().join(r"Photos\a, b.txt"), "comma").unwrap();
        let index = build(dir.path());
        let (cancel, progress) = (AtomicBool::new(false), AtomicU64::new(0));
        let mut out = Vec::new();
        let rows = index
            .write_csv(None, false, &mut out, &cancel, &progress)
            .unwrap();
        let text = String::from_utf8(out).unwrap();
        let lines: Vec<&str> = text.lines().collect();
        assert_eq!(lines[0], "path,size,modified,kind");
        assert_eq!(rows, 7);
        assert_eq!(lines.len(), 8);
        let jpg = lines.iter().find(|l| l.contains("IMG_0001.jpg")).unwrap();
        let cells: Vec<&str> = jpg.rsplitn(4, ',').collect();
        assert_eq!(cells[0], "pictures");
        assert!(cells[1].ends_with('Z') && cells[1].len() == 20, "{jpg}");
        assert_eq!(cells[2], "2048");
        assert!(cells[3].ends_with(r"Photos\2024 Trip\IMG_0001.jpg"));
        assert!(
            text.contains(r#"a, b.txt","#),
            "a name with a comma is quoted: {text}"
        );

        // One folder, with folders listed.
        let mut out = Vec::new();
        let photos = dir.path().join("Photos").to_string_lossy().into_owned();
        let rows = index
            .write_csv(Some(&photos), true, &mut out, &cancel, &progress)
            .unwrap();
        let text = String::from_utf8(out).unwrap();
        assert_eq!(rows, 5, "{text}");
        assert!(text.contains(",folder\n"));
        assert!(!text.contains("main.rs"));

        cancel.store(true, Ordering::Relaxed);
        assert!(index
            .write_csv(None, false, &mut Vec::new(), &cancel, &progress)
            .is_err());
    }

    #[test]
    fn utc_times_are_written_as_iso_dates() {
        let mut out = Vec::new();
        put_utc(&mut out, 0);
        put_utc(&mut out, 1_710_511_331); // 2024-03-15T14:02:11Z
        put_utc(&mut out, 951_782_400); // 2000-02-29T00:00:00Z
        assert_eq!(
            String::from_utf8(out).unwrap(),
            "1970-01-01T00:00:00Z2024-03-15T14:02:11Z2000-02-29T00:00:00Z"
        );
    }

    #[test]
    fn photos_are_counted_per_year_of_their_modified_time() {
        let index = synthetic(r"Q:\", 20_000, 7);
        let report = index
            .year_report(None, &[kinds::kind_named("photos").unwrap()])
            .unwrap();
        assert_eq!(report.kinds, vec!["pictures"]);
        assert!(report.files > 1000);
        assert_eq!(report.undated, 0);
        assert_eq!(
            report.years.iter().map(|y| y.files).sum::<u64>(),
            report.files
        );
        assert!(report.years.windows(2).all(|w| w[0].year > w[1].year));
        // Each year agrees with a search for that year's pictures.
        for y in &report.years {
            let q = Query::parse(&format!("kind:pictures dm:{}", y.year));
            assert_eq!(index.search(&q, 1).total, y.files, "{}", y.year);
            assert!(y.largest_path.starts_with(r"Q:\"));
        }
        let all = index.year_report(None, &[]).unwrap();
        assert_eq!(all.files, index.file_count());
        assert!(index.year_report(Some(r"Q:\nope"), &[]).is_err());
    }
}
