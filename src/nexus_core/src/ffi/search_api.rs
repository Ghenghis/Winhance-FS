//! JSON-over-FFI API for the name index, used by the Winhance-FS app (C#) and the MCP server.
//!
//! Every function takes and returns UTF-8 JSON. Returned strings are owned by Rust and must be released with
//! `nexus_free_string`. Functions never unwind across the boundary: a panic becomes `{"ok":false,...}`.

use crate::search::activity;
use crate::search::content::{self, ContentIndex, ContentQuery};
use crate::search::name_index::{self, BuildControl, NameIndex, Query, SortBy};
use crate::search::ocr;
use crate::search::undelete;
use crate::search::usn;
use crate::search::{carve, fat};
use once_cell::sync::Lazy;
use parking_lot::RwLock;
use serde::Deserialize;
use serde_json::{json, Value};
use std::ffi::{CStr, CString};
use std::os::raw::c_char;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::SystemTime;

static INDEX: Lazy<RwLock<Option<Arc<NameIndex>>>> = Lazy::new(|| RwLock::new(None));
/// A build whose save failed (a full disk), with the build its file still holds: `(build, build in the file)`.
/// Its live checkpoints may write over that older build, which is not "a newer index from another program".
static UNSAVED_BUILD: Lazy<parking_lot::Mutex<Option<(u64, u64)>>> =
    Lazy::new(|| parking_lot::Mutex::new(None));
static CONTROL: Lazy<RwLock<Arc<BuildControl>>> =
    Lazy::new(|| RwLock::new(Arc::new(BuildControl::default())));

/// The loaded main index (plan H8: exports read it), or None.
pub(crate) fn current_index() -> Option<Arc<NameIndex>> {
    INDEX.read().clone()
}

pub(crate) fn reply(value: Value) -> *mut c_char {
    let text = value.to_string().replace('\0', "");
    CString::new(text)
        .map(CString::into_raw)
        .unwrap_or(std::ptr::null_mut())
}

pub(crate) fn failure(message: impl Into<String>) -> Value {
    json!({ "ok": false, "error": message.into() })
}

pub(crate) fn guarded(f: impl FnOnce() -> Value + std::panic::UnwindSafe) -> *mut c_char {
    match std::panic::catch_unwind(f) {
        Ok(v) => reply(v),
        Err(_) => reply(failure("Internal error in the search engine")),
    }
}

pub(crate) fn read_json<'a, T: Deserialize<'a>>(text: &'a str) -> Result<T, Value> {
    serde_json::from_str(text).map_err(|e| failure(format!("Bad request: {e}")))
}

pub(crate) unsafe fn input<'a>(ptr: *const c_char) -> Result<&'a str, Value> {
    if ptr.is_null() {
        return Err(failure("Missing request"));
    }
    CStr::from_ptr(ptr)
        .to_str()
        .map_err(|_| failure("Request is not UTF-8"))
}

fn info(index: &NameIndex) -> Value {
    json!({
        "ok": true,
        "entries": index.live_len(),
        "files": index.file_count(),
        "folders": index.folder_count(),
        "built": index.built,
        "buildId": format!("{:016x}", index.build_id),
        "ms": index.build_ms,
        "roots": index.roots,
    })
}

/// Engine version, e.g. `{"ok":true,"version":"1.5.0"}`.
#[no_mangle]
pub extern "C" fn nexus_engine_version() -> *mut c_char {
    reply(json!({ "ok": true, "version": env!("CARGO_PKG_VERSION"), "format": "WFSIDX02" }))
}

#[derive(Deserialize)]
struct BuildRequest {
    roots: Vec<String>,
    #[serde(default)]
    save_to: Option<String>,
}

/// Builds an index. Request: `{"roots":["C:\\","D:\\Data"],"save_to":"...\\index.bin"}`.
/// Replaces the current index only when the build completes. Reply: index info, or `cancelled:true`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_build(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: BuildRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let ctrl = Arc::new(BuildControl::default());
        *CONTROL.write() = ctrl.clone();
        let index = match NameIndex::build(&req.roots, &ctrl) {
            Ok(i) => i,
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                return json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Err(e) => return failure(e.to_string()),
        };
        let mut out = info(&index);
        *UNSAVED_BUILD.lock() = None;
        if let Some(file) = req.save_to.filter(|f| !f.is_empty()) {
            if let Err(e) = index.save(Path::new(&file)) {
                out["saveError"] = json!(e.to_string());
                // Live checkpoints may replace the file this build could not (plan S4: full disk).
                if let Some(held) = name_index::saved_build_id(Path::new(&file)) {
                    *UNSAVED_BUILD.lock() = Some((index.build_id, held));
                }
            }
        }
        *INDEX.write() = Some(Arc::new(index));
        out
    })
}

/// Cancels a running build.
#[no_mangle]
pub extern "C" fn nexus_index_cancel() {
    CONTROL.read().cancel.store(true, Ordering::Relaxed);
}

/// Entries found so far by a running build.
#[no_mangle]
pub extern "C" fn nexus_index_progress() -> u64 {
    CONTROL.read().progress.load(Ordering::Relaxed)
}

/// Loads a saved index. Request: path to the index file (plain string, not JSON).
///
/// # Safety
/// `path` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_load(path: *const c_char) -> *mut c_char {
    let path = match input(path) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || match NameIndex::load(Path::new(&path)) {
        Ok(index) => {
            let out = info(&index);
            *INDEX.write() = Some(Arc::new(index));
            out
        }
        // "damaged": the file itself is bad (the app sets it aside and builds again), not missing or in use.
        Err(e) => {
            json!({ "ok": false, "error": e.to_string(), "damaged": name_index::is_damage(&e) })
        }
    })
}

/// Moves a damaged index file aside (to `<path>.damaged`) and removes half-written files next to it. Request:
/// the index file path (plain string). Reply: `{"ok":true,"roots":[...],"movedTo":...,"tempsRemoved":n,
/// "tempBytesRemoved":n}`; `roots` are the folders it covered, to build again.
///
/// # Safety
/// `path` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_set_aside(path: *const c_char) -> *mut c_char {
    let path = match input(path) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || match name_index::set_aside(Path::new(&path)) {
        Ok(r) => with_ok(&r),
        Err(e) => failure(e.to_string()),
    })
}

/// Removes half-written files left next to the index file by saves that never finished. Request: the index
/// file path (plain string). Reply: `{"ok":true,"tempsRemoved":n,"tempBytesRemoved":n,...}`.
///
/// # Safety
/// `path` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_clean_temps(path: *const c_char) -> *mut c_char {
    let path = match input(path) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || match name_index::clean_temps(Path::new(&path)) {
        Ok(r) => with_ok(&r),
        Err(e) => failure(e.to_string()),
    })
}

fn with_ok(value: &impl serde::Serialize) -> Value {
    let mut v = serde_json::to_value(value).unwrap_or_else(|_| json!({}));
    v["ok"] = json!(true);
    v
}

/// Information about the loaded index, or `{"ok":false}` when none is loaded.
#[no_mangle]
pub extern "C" fn nexus_index_info() -> *mut c_char {
    guarded(|| match INDEX.read().as_ref() {
        Some(index) => info(index),
        None => failure("No index yet"),
    })
}

/// Unloads the index from memory.
#[no_mangle]
pub extern "C" fn nexus_index_unload() {
    *INDEX.write() = None;
}

#[derive(Deserialize)]
struct SearchRequest {
    query: String,
    #[serde(default = "default_limit")]
    limit: usize,
    /// "relevance" (default), "size" (largest first) or "modified" (newest first)
    #[serde(default)]
    sort: Option<String>,
}

fn default_limit() -> usize {
    200
}

/// Searches the loaded index. Request: `{"query":"tax 2024 ext:pdf","limit":200,"sort":"relevance"}`
/// (`sort` may also be `size` or `modified`).
/// Reply: `{"ok":true,"total":N,"ms":..,"results":[{path,name,folder,isDir,size,modified,missing,rank}]}`
/// (`rank`: order key, lower first; the same scale as `nexus_catalog_search`).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_search(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: SearchRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        let sort = SortBy::parse(req.sort.as_deref().unwrap_or(""));
        let query = Query::parse(&req.query);
        if let Some(error) = query.error {
            return failure(error);
        }
        let (outcome, ranks) = index.search_ranked(&query, req.limit, sort, false);
        let mut out = serde_json::to_value(outcome).unwrap_or_else(|_| json!({}));
        // Each hit's order key, so drive catalog hits (plan Z7) can be merged in at the right place.
        if let Some(results) = out["results"].as_array_mut() {
            for (hit, rank) in results.iter_mut().zip(ranks) {
                hit["rank"] = json!(rank);
            }
        }
        out["ok"] = json!(true);
        out
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MatchItem {
    path: String,
    #[serde(default)]
    is_dir: bool,
    #[serde(default)]
    size: u64,
    /// Unix seconds; absent when unknown.
    #[serde(default)]
    modified: Option<i64>,
}

#[derive(Deserialize)]
struct MatchRequest {
    query: String,
    #[serde(default)]
    items: Vec<MatchItem>,
}

/// Which of the given files and folders a file-name query matches, without an index (plan D13: new files checked
/// against saved searches). Request: `{"query":"invoice ext:pdf","items":[{"path":"C:\\a.pdf","isDir":false,
/// "size":10,"modified":1700000000}]}`. Reply: `{"ok":true,"matches":[0]}` (the positions of the items that match),
/// or `{"ok":false,"error":..}` when the query is not understood.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_query_match(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: MatchRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let query = Query::parse(&req.query);
        if let Some(error) = query.error {
            return failure(error);
        }
        if query.is_empty() {
            return json!({ "ok": true, "matches": [] });
        }
        let matches: Vec<usize> = req
            .items
            .iter()
            .enumerate()
            .filter(|(_, i)| query.matches_item(&i.path, i.is_dir, i.size, i.modified))
            .map(|(n, _)| n)
            .collect();
        json!({ "ok": true, "matches": matches })
    })
}

#[derive(Deserialize)]
struct FoldersRequest {
    /// Folder to report on; absent or empty for all indexed roots.
    #[serde(default)]
    path: Option<String>,
    /// "children" (default): what is directly inside; "largest": largest folders anywhere below.
    #[serde(default)]
    mode: Option<String>,
    #[serde(default = "default_limit")]
    limit: usize,
}

/// Folder sizes from the loaded index. Request: `{"path":"C:\Users","mode":"children","limit":50}`.
/// Reply: `{"ok":true,"folder":..,"size":N,"files":N,"complete":true,"ms":..,"results":[{path,name,isDir,size,files}]}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_folders(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: FoldersRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        let largest = req
            .mode
            .as_deref()
            .is_some_and(|m| m.eq_ignore_ascii_case("largest"));
        match index.folder_sizes(req.path.as_deref(), largest, req.limit) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SizeGroupsRequest {
    /// Folder to look in; absent or empty for the whole index.
    #[serde(default)]
    path: Option<String>,
    /// Several folders (files in any of them); with `path`, both count.
    #[serde(default)]
    paths: Vec<String>,
    #[serde(default = "default_min_size")]
    min_size: u64,
    #[serde(default = "default_limit")]
    limit: usize,
    #[serde(default = "default_max_paths")]
    max_paths: usize,
}

fn default_min_size() -> u64 {
    1024 * 1024
}

fn default_max_paths() -> usize {
    200
}

/// Same-size file groups (duplicate candidates) from the loaded index.
/// Request: `{"path":"D:\\","minSize":1048576,"limit":500,"maxPaths":200}`.
/// Reply: `{"ok":true,"groups":[{size,count,paths}],"totalGroups":N,"totalFiles":N,"complete":true,"ms":..}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_size_groups(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: SizeGroupsRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        let mut folders = req.paths;
        folders.extend(req.path.filter(|p| !p.trim().is_empty()));
        match index.size_groups(&folders, req.min_size, req.limit, req.max_paths) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct KindsRequest {
    #[serde(default)]
    path: Option<String>,
    /// One scope per item directly inside `path` (or per indexed root) instead of one for `path`.
    #[serde(default)]
    children: bool,
    #[serde(default)]
    max_types: usize,
}

/// What kinds of file and which file types take the space, from the loaded index (Drive Atlas).
/// Request: `{"path":"D:\\Photos","maxTypes":200}`; without `path`, one scope per indexed root.
/// Reply: `{"ok":true,"scopes":[{path,size,files,kinds:[{kind,size,files}],types:[{ext,kind,size,files,largest,
/// largestPath,newest}],typeCount}],"complete":true,"ms":..}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_kinds(request: *const c_char) -> *mut c_char {
    let text = if request.is_null() {
        "{}".to_owned()
    } else {
        match input(request) {
            Ok(t) => t.to_owned(),
            Err(e) => return reply(e),
        }
    };
    guarded(move || {
        let req: KindsRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        let max = if req.max_types == 0 {
            200
        } else {
            req.max_types
        };
        let report = if req.children {
            index.child_kind_report(req.path.as_deref(), max)
        } else {
            index.kind_report(req.path.as_deref(), max)
        };
        match report {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct ProblemsRequest {
    #[serde(default)]
    path: Option<String>,
    /// Unix seconds; 0: the clock now.
    #[serde(default)]
    now: i64,
    #[serde(default)]
    limit: usize,
    #[serde(default)]
    long_path: usize,
    #[serde(default)]
    crowded: u64,
}

/// Plan H10: problems Windows does not point out, from the loaded index in one pass: paths too long, names that
/// differ only by case, empty folder trees, shortcuts (the app checks their targets), future dates, zero-byte files
/// and crowded folders.
/// Request: `{"path":"D:\\Data","now":1765500000,"limit":500,"longPath":260,"crowded":100000}` (all optional).
/// Reply: `{"ok":true,"folder":..,"lists":[{kind,total,items:[{path,size,count,mtime?,names?}]}],"complete":true,"ms":..}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_problems(request: *const c_char) -> *mut c_char {
    let text = if request.is_null() {
        "{}".to_owned()
    } else {
        match input(request) {
            Ok(t) => t.to_owned(),
            Err(e) => return reply(e),
        }
    };
    guarded(move || {
        let req: ProblemsRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        let mut opts = name_index::ProblemOptions::default();
        if req.now > 0 {
            opts.now = req.now;
        }
        if req.limit > 0 {
            opts.limit = req.limit;
        }
        if req.long_path > 0 {
            opts.long_path = req.long_path;
        }
        if req.crowded > 0 {
            opts.crowded = req.crowded;
        }
        match index.problems(req.path.as_deref(), opts) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct YearsRequest {
    #[serde(default)]
    path: Option<String>,
    /// Kinds to count, e.g. `"pictures"` or `"photos;video"`; empty for every file.
    #[serde(default)]
    kinds: String,
}

/// Plan H9: files of some kinds per year of their modified time, from the loaded index ("where are my photos from
/// 2019"). Request: `{"path":"D:\\Photos","kinds":"pictures"}` (`path` absent: the whole index).
/// Reply: `{"ok":true,"folder":..,"kinds":["pictures"],"files":N,"size":N,"undated":N,"ms":..,
/// "years":[{year,files,size,largest,largestPath}]}`, newest year first.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_years(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: YearsRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let mut kinds = Vec::new();
        for word in req
            .kinds
            .split([';', ',', '|'])
            .filter(|w| !w.trim().is_empty())
        {
            match crate::search::kinds::kind_named(word) {
                Some(k) if !kinds.contains(&k) => kinds.push(k),
                Some(_) => {}
                None => {
                    return failure(format!(
                        "Kind not understood: {} (use one of: {})",
                        word.trim(),
                        crate::search::kinds::KINDS.join(", ")
                    ))
                }
            }
        }
        let Some(index) = INDEX.read().clone() else {
            return failure("No index yet");
        };
        match index.year_report(req.path.as_deref(), &kinds) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

/// The kind of every listed extension, so the app colours single files the way Drive Atlas counts them.
/// Reply: `{"ok":true,"kinds":["documents",..],"extensions":{"pdf":"documents",..}}`. Unlisted extensions are
/// "other". Needs no index.
#[no_mangle]
pub extern "C" fn nexus_kind_table() -> *mut c_char {
    guarded(|| {
        let extensions: serde_json::Map<String, Value> = crate::search::kinds::table()
            .map(|(e, k)| (e.to_owned(), json!(k)))
            .collect();
        json!({ "ok": true, "kinds": crate::search::kinds::KINDS, "extensions": extensions })
    })
}

#[derive(Deserialize)]
struct PictureRequest {
    paths: Vec<String>,
}

/// Plan D10: how pictures look, for "Similar pictures" in Duplicate Finder (see [`crate::search::picture`]).
/// Request: `{"paths":["C:\\Photos\\a.jpg",..]}`. Reply: `{"ok":true,"pictures":[{"path","width","height",
/// "dhash":"16 hex digits","phash":"16 hex digits"} or {"path","error"}]}` in the order asked. Needs no index; the
/// pictures are read in parallel.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_picture_hashes(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        use rayon::prelude::*;
        let req: PictureRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let pictures: Vec<Value> = req
            .paths
            .par_iter()
            .map(|p| {
                let hashed =
                    std::panic::catch_unwind(|| crate::search::picture::hash_file(Path::new(p)))
                        .unwrap_or_else(|_| Err("the picture could not be read".into()));
                match hashed {
                    Ok(h) => json!({
                        "path": p,
                        "width": h.width,
                        "height": h.height,
                        "dhash": format!("{:016x}", h.dhash),
                        "phash": format!("{:016x}", h.phash),
                    }),
                    Err(e) => json!({ "path": p, "error": e }),
                }
            })
            .collect();
        json!({ "ok": true, "pictures": pictures })
    })
}

// ------------------------------------------------------------------ live updates (1.9.0)

/// How live updates are doing, per root.
#[derive(Debug, Clone, Default, serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct LiveRoot {
    path: String,
    live: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    reason: Option<String>,
    /// The journal moved on (its changes since the index were discarded, or it was recreated): only a new
    /// build turns live updates on again, so the app may start one by itself (2.0).
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    rebuild: bool,
}

#[derive(Debug, Clone, Default, serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct LiveStatus {
    running: bool,
    roots: Vec<LiveRoot>,
    /// Journal records that changed the index since live updates started.
    changes: u64,
    /// Unix seconds of the last change applied (0: none yet).
    last_change: i64,
    /// Unix seconds of the last save (0: none yet).
    saved: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
    /// The loop has looked at the current index once (each root's state is known).
    #[serde(skip)]
    ready: bool,
}

struct Live {
    stop: Arc<std::sync::atomic::AtomicBool>,
    thread: std::thread::JoinHandle<()>,
    status: Arc<parking_lot::Mutex<LiveStatus>>,
}

static LIVE: Lazy<parking_lot::Mutex<Option<Live>>> = Lazy::new(|| parking_lot::Mutex::new(None));

fn now() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_secs() as i64)
}

/// The activity log fed by live updates, and the file it is kept in.
#[derive(Default)]
struct ActivityState {
    log: activity::Log,
    file: Option<std::path::PathBuf>,
    dirty: bool,
}

static ACTIVITY: Lazy<parking_lot::Mutex<ActivityState>> =
    Lazy::new(|| parking_lot::Mutex::new(ActivityState::default()));

/// The activity file kept next to an index file: `search-index.bin` -> `search-index.activity.jsonl`.
fn activity_file_for(index_file: &Path) -> std::path::PathBuf {
    let stem = index_file
        .file_stem()
        .map_or_else(|| "index".into(), |s| s.to_string_lossy().into_owned());
    index_file.with_file_name(format!("{stem}.activity.jsonl"))
}

/// Uses the activity file of `index_file` (loading it when it is not the one in memory already).
fn use_activity_file(index_file: Option<&Path>) {
    let file = index_file.map(activity_file_for);
    let mut state = ACTIVITY.lock();
    if state.file != file {
        state.log = file.as_deref().map_or_else(activity::Log::default, |f| {
            activity::Log::load(f, activity::DEFAULT_CAPACITY, now())
        });
        state.file = file;
        state.dirty = false;
    }
}

/// Writes the activity log when it has unsaved events. Failures are retried at the next save.
fn save_activity() {
    let mut state = ACTIVITY.lock();
    if !state.dirty {
        return;
    }
    if let Some(file) = state.file.clone() {
        if state.log.save(&file).is_ok() {
            state.dirty = false;
        }
    } else {
        state.dirty = false;
    }
}

/// The live-update loop: every `interval`, reads each drive's change journal from where the index left off,
/// applies the changes to the loaded index (copy-on-write under the index lock, so searches never see half a
/// batch), compacts when deleted entries pile up, and saves at most every `save_every`.
fn live_loop(
    save_to: Option<std::path::PathBuf>,
    interval: std::time::Duration,
    save_every: std::time::Duration,
    stop: Arc<std::sync::atomic::AtomicBool>,
    status: Arc<parking_lot::Mutex<LiveStatus>>,
) {
    let mut seen: *const NameIndex = std::ptr::null();
    let mut readers: Vec<Option<usn::Reader>> = Vec::new();
    let mut maps = Vec::new();
    let mut dirty = false;
    let mut last_save = std::time::Instant::now();
    // A checkpoint of this build: never written over a newer index another program saved meanwhile.
    // Returns whether the pending changes are taken care of (saved, nothing to save, or superseded).
    let save = |status: &parking_lot::Mutex<LiveStatus>| -> bool {
        let (Some(path), Some(index)) = (save_to.as_deref(), INDEX.read().clone()) else {
            return true;
        };
        let replaces = UNSAVED_BUILD
            .lock()
            .filter(|(build, _)| *build == index.build_id)
            .map(|(_, held)| held);
        match index.save_replacing(path, true, replaces) {
            Ok(true) => {
                if replaces.is_some() {
                    *UNSAVED_BUILD.lock() = None;
                }
                let mut st = status.lock();
                st.saved = now();
                st.error = None;
                true
            }
            Ok(false) => {
                status.lock().error = Some(
                    "A newer index was saved by another program; it is used from now on.".into(),
                );
                true
            }
            Err(e) => {
                status.lock().error =
                    Some(format!("The index could not be saved (retried later): {e}"));
                false
            }
        }
    };
    while !stop.load(Ordering::Relaxed) {
        let current = INDEX.read().clone();
        let Some(current) = current else {
            seen = std::ptr::null();
            readers.clear();
            {
                let mut st = status.lock();
                st.roots.clear();
                st.ready = true;
            }
            // Activity recorded before the index was unloaded is still saved (and retried after a failure).
            if last_save.elapsed() >= save_every {
                save_activity();
                last_save = std::time::Instant::now();
            }
            sleep_unless(&stop, interval);
            continue;
        };
        if Arc::as_ptr(&current) != seen {
            // A new index (built, loaded, or compacted here): open each drive's journal again.
            readers.clear();
            let mut roots = Vec::new();
            for root in &current.roots {
                let (reader, reason) = match root.journal {
                    None if root.journal_error.is_some() => (None, Some(format!("the drive's change journal was not available when it was indexed ({}); rebuilding helps only once the journal is available", root.journal_error.as_deref().unwrap_or_default()))),
                    None if root.method == "mft" => (None, Some("the index was saved without a change-journal position (an older version, or the journal was not available): rebuild it to turn on live updates".to_string())),
                    None => (None, Some("live updates need a whole NTFS drive read from its drive table (as Administrator)".to_string())),
                    Some(_) => match usn::Reader::open(&root.path) {
                        Ok(r) => (Some(r), None),
                        Err(e) => (None, Some(e.to_string())),
                    },
                };
                roots.push(LiveRoot {
                    path: root.path.clone(),
                    live: reader.is_some(),
                    reason,
                    rebuild: false,
                });
                readers.push(reader);
            }
            // File numbers only for the drives followed live.
            let wanted: Vec<bool> = readers.iter().map(Option::is_some).collect();
            maps = current.key_maps_for(&wanted);
            {
                let mut st = status.lock();
                st.roots = roots;
                st.ready = true;
            }
            seen = Arc::as_ptr(&current);
        }

        let mut batches = Vec::new();
        for (pos, reader) in readers.iter_mut().enumerate() {
            let (Some(r), Some(journal)) = (reader.as_ref(), current.roots[pos].journal) else {
                continue;
            };
            match r.read(journal, 8 << 20) {
                Ok(outcome) if outcome.next_usn != journal.next_usn => {
                    batches.push((pos, journal.id, outcome))
                }
                Ok(_) => {}
                Err(e) => {
                    *reader = None;
                    let mut st = status.lock();
                    if let Some(root) = st.roots.get_mut(pos) {
                        root.live = false;
                        root.rebuild = matches!(e, crate::NexusError::Index(_));
                        root.reason = Some(format!(
                            "{e}: rebuild the index to turn live updates on again"
                        ));
                    }
                }
            }
        }
        drop(current);

        if !batches.is_empty() {
            let mut guard = INDEX.write();
            let mut events = Vec::new();
            if let Some(arc) = guard.as_mut().filter(|a| Arc::as_ptr(a) == seen) {
                let index = Arc::make_mut(arc); // copies only while a search still holds the old one
                let mut applied = 0usize;
                for (pos, id, outcome) in &batches {
                    applied += index.apply_changes_logged(
                        *pos,
                        &mut maps[*pos],
                        &outcome.changes,
                        Some(&mut events),
                    );
                    index.roots[*pos].journal = Some(usn::Journal {
                        id: *id,
                        next_usn: outcome.next_usn,
                    });
                }
                if index.garbage() > 0.2 {
                    index.compact_live(&mut maps); // renames waiting for their new name survive
                }
                seen = Arc::as_ptr(arc);
                dirty = true;
                if applied > 0 {
                    let mut st = status.lock();
                    st.changes += applied as u64;
                    st.last_change = now();
                }
            }
            drop(guard);
            if !events.is_empty() {
                let mut state = ACTIVITY.lock();
                state.log.push(events, now());
                state.dirty = true;
            }
        }

        // The index and the activity log are saved (and retried after a failure) independently.
        let activity_dirty = ACTIVITY.lock().dirty;
        if (dirty || activity_dirty) && last_save.elapsed() >= save_every {
            if dirty {
                // A failed save stays pending and is tried again after the next interval.
                dirty = !save(&status);
            }
            save_activity();
            last_save = std::time::Instant::now();
        }
        sleep_unless(&stop, interval);
    }
    if dirty {
        save(&status);
    }
    save_activity();
    status.lock().running = false;
}

fn sleep_unless(stop: &std::sync::atomic::AtomicBool, total: std::time::Duration) {
    let step = std::time::Duration::from_millis(100);
    let mut slept = std::time::Duration::ZERO;
    while slept < total && !stop.load(Ordering::Relaxed) {
        std::thread::sleep(step);
        slept += step;
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LiveRequest {
    /// Where the updated index is saved (the same file the app loads at start).
    #[serde(default)]
    save_to: Option<String>,
    #[serde(default = "default_interval")]
    interval_ms: u64,
    #[serde(default = "default_save_every")]
    save_every_seconds: u64,
}

fn default_interval() -> u64 {
    2000
}

fn default_save_every() -> u64 {
    60
}

fn live_status_value() -> Value {
    let live = LIVE.lock();
    let status = live
        .as_ref()
        .map(|l| l.status.lock().clone())
        .unwrap_or_default();
    let mut out = serde_json::to_value(status).unwrap_or_else(|_| json!({}));
    out["ok"] = json!(true);
    out
}

/// Starts keeping the loaded index up to date from the drives' change journals (whole NTFS drives read from
/// the drive table; needs Administrator rights). Request: `{"saveTo":"...\\index.bin","intervalMs":2000}`.
/// Starting again while running only returns the status. Reply: the status (see `nexus_index_live_status`).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_live_start(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: LiveRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        {
            let mut live = LIVE.lock();
            let running = live.as_ref().is_some_and(|l| !l.thread.is_finished());
            if !running {
                let stop = Arc::new(std::sync::atomic::AtomicBool::new(false));
                let status = Arc::new(parking_lot::Mutex::new(LiveStatus {
                    running: true,
                    ..Default::default()
                }));
                let (s2, st2) = (stop.clone(), status.clone());
                let save_to = req
                    .save_to
                    .filter(|p| !p.is_empty())
                    .map(std::path::PathBuf::from);
                use_activity_file(save_to.as_deref());
                let interval = std::time::Duration::from_millis(req.interval_ms.clamp(200, 60_000));
                let save_every =
                    std::time::Duration::from_secs(req.save_every_seconds.clamp(5, 3600));
                let thread =
                    std::thread::Builder::new()
                        .name("nexus-live".into())
                        .spawn(move || {
                            let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                                live_loop(save_to, interval, save_every, s2, st2.clone())
                            }));
                            st2.lock().running = false;
                        });
                match thread {
                    Ok(thread) => {
                        *live = Some(Live {
                            stop,
                            thread,
                            status,
                        })
                    }
                    Err(e) => return failure(format!("Live updates could not start: {e}")),
                }
            }
        }
        // Wait (up to 10 s) until the loop has opened the journals, so the reply says which drives are live.
        for _ in 0..100 {
            let ready = LIVE
                .lock()
                .as_ref()
                .is_none_or(|l| l.status.lock().ready || l.thread.is_finished());
            if ready {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(100));
        }
        live_status_value()
    })
}

/// Stops live updates (saving pending changes first). Reply: the last status.
#[no_mangle]
pub extern "C" fn nexus_index_live_stop() -> *mut c_char {
    guarded(|| {
        // The slot stays locked until the worker has finished its last save, so a new start cannot run a
        // second worker on the same file meanwhile.
        let mut slot = LIVE.lock();
        if let Some(live) = slot.take() {
            live.stop.store(true, Ordering::Relaxed);
            let _ = live.thread.join();
            let mut out =
                serde_json::to_value(live.status.lock().clone()).unwrap_or_else(|_| json!({}));
            out["ok"] = json!(true);
            return out;
        }
        json!({ "ok": true, "running": false, "roots": [] })
    })
}

/// Live-update status: `{"ok":true,"running":true,"roots":[{path,live,reason}],"changes":N,"lastChange":..,"saved":..}`.
#[no_mangle]
pub extern "C" fn nexus_index_live_status() -> *mut c_char {
    guarded(live_status_value)
}

// ------------------------------------------------------------------ activity (2.0.0)

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ActivityRequest {
    #[serde(flatten)]
    query: activity::Query,
    /// Index file whose activity to read when live updates are not running in this process (the MCP server
    /// reads what the app recorded).
    #[serde(default)]
    index_file: Option<String>,
}

/// What changed recently, newest first, from live updates. Request (all optional):
/// `{"since":1700000000,"kinds":["created","deleted"],"text":"report","myFilesOnly":true,"includeFolders":false,
/// "limit":500,"indexFile":"...\search-index.bin"}`. Reply: `{"ok":true,"events":[...],"total":N,"oldest":T,
/// "live":bool}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_activity(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ActivityRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let live = LIVE
            .lock()
            .as_ref()
            .is_some_and(|l| !l.thread.is_finished());
        let answer = match req.index_file.filter(|f| !f.is_empty() && !live) {
            // Read from the file, fresh each time: another process is the one recording.
            Some(file) => activity::Log::load(
                &activity_file_for(Path::new(&file)),
                activity::DEFAULT_CAPACITY,
                now(),
            )
            .query(&req.query),
            None => {
                // Events past their age limit go even while the journal is quiet.
                let mut state = ACTIVITY.lock();
                state.log.push(std::iter::empty::<activity::Event>(), now());
                state.log.query(&req.query)
            }
        };
        let mut out = serde_json::to_value(answer).unwrap_or_else(|_| json!({}));
        out["ok"] = json!(true);
        out["live"] = json!(live);
        out
    })
}

// ------------------------------------------------------------------ deleted files (2.0.0)

static UNDELETE: Lazy<RwLock<Arc<BuildControl>>> =
    Lazy::new(|| RwLock::new(Arc::new(BuildControl::default())));

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UndeleteScanRequest {
    /// `nexus_undelete_begin` was called for this operation.
    #[serde(default)]
    begun: bool,
    root: String,
    #[serde(default)]
    query: String,
    #[serde(default)]
    limit: usize,
    #[serde(default)]
    include_overwritten: bool,
    /// Only files deleted at or after this time (unix seconds), dated from the change journal.
    #[serde(default)]
    since: Option<i64>,
    #[serde(default)]
    my_files_only: bool,
}

/// Lists deleted files still described in a drive's MFT (NTFS) or folders (FAT32, exFAT). Needs Administrator
/// rights. `root` can also be a disk image file of a FAT32 or exFAT volume.
/// Request: `{"root":"D:\\","query":"report","limit":500,"includeOverwritten":false}`; add `"since":<unix seconds>`
/// for files deleted since then, newest first, with their deletion times (`"deleted"`) from the change journal,
/// and `"myFilesOnly":true` to leave out the churn of Windows and programs.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_undelete_scan(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: UndeleteScanRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let ctrl = undelete_control(req.begun);
        let opts = undelete::ScanOptions {
            query: req.query,
            limit: req.limit,
            include_overwritten: req.include_overwritten,
            since: req.since,
            my_files_only: req.my_files_only,
        };
        // Plan D5: FAT32 and exFAT drives and disk images too.
        match fat::scan_any(&req.root, &opts, &ctrl) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

/// Starts a deleted-file operation: installs a fresh cancel control. Call it before registering a cancel callback
/// and pass `"begun":true` to the scan or recovery, so a cancel that arrives before the engine starts is kept.
#[no_mangle]
pub extern "C" fn nexus_undelete_begin() {
    *UNDELETE.write() = Arc::new(BuildControl::default());
}

/// The control of this operation: the one `nexus_undelete_begin` installed, or a fresh one.
fn undelete_control(begun: bool) -> Arc<BuildControl> {
    if begun {
        return UNDELETE.read().clone();
    }
    let ctrl = Arc::new(BuildControl::default());
    *UNDELETE.write() = ctrl.clone();
    ctrl
}

/// Cancels a running deleted-file scan.
#[no_mangle]
pub extern "C" fn nexus_undelete_cancel() {
    UNDELETE.read().cancel.store(true, Ordering::Relaxed);
}

/// Drive-table records read so far by a running deleted-file scan.
#[no_mangle]
pub extern "C" fn nexus_undelete_progress() -> u64 {
    UNDELETE.read().progress.load(Ordering::Relaxed)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UndeleteRecoverRequest {
    /// `nexus_undelete_begin` was called for this operation.
    #[serde(default)]
    begun: bool,
    root: String,
    record: u64,
    name: String,
    /// The record's sequence number from the scan (recommended): refuses a record reused by a later file.
    #[serde(default)]
    seq: Option<u16>,
    destination: String,
}

/// Recovers one deleted file into a folder on another drive. Never overwrites.
/// Request: `{"root":"D:\\","record":12345,"seq":7,"name":"report.docx","destination":"E:\\Recovered"}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_undelete_recover(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: UndeleteRecoverRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        // nexus_undelete_cancel stops the copy between clusters (the partial file is removed).
        let ctrl = undelete_control(req.begun);
        match fat::recover_any(
            &req.root,
            req.record,
            &req.name,
            req.seq,
            &req.destination,
            &ctrl,
        ) {
            Ok(result) => {
                let mut out = serde_json::to_value(result).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            // The error text is kept (it can name an incomplete copy to delete); `cancelled` says why it stopped.
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

// ----- files found by their signature (plan D6) -----

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CarveScanRequest {
    /// `nexus_undelete_begin` was called for this operation.
    #[serde(default)]
    begun: bool,
    root: String,
    #[serde(default)]
    limit: usize,
}

/// Searches the free space of a drive (NTFS, FAT32, exFAT) or a disk image for JPEG, PNG, PDF, ZIP/DOCX and MP4 files
/// by their signature. Shares the deleted-file controls: `nexus_undelete_cancel` stops it and
/// `nexus_undelete_progress` counts the bytes read. Request: `{"root":"E:\\","limit":2000}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_carve_scan(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: CarveScanRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let ctrl = undelete_control(req.begun);
        match carve::scan(&req.root, req.limit, &ctrl) {
            Ok(report) => {
                let mut out = serde_json::to_value(report).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CarveRecoverRequest {
    #[serde(default)]
    begun: bool,
    root: String,
    /// `record` of the found file (its byte offset).
    offset: u64,
    size: u64,
    name: String,
    destination: String,
}

/// Recovers a file found by `nexus_carve_scan` into a folder on another drive (any folder for a disk image).
/// Request: `{"root":"E:\\","offset":1048576,"size":20480,"name":"found_0000100000.jpg","destination":"D:\\Out"}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_carve_recover(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: CarveRecoverRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let ctrl = undelete_control(req.begun);
        match carve::recover(
            &req.root,
            req.offset,
            req.size,
            &req.name,
            &req.destination,
            &ctrl,
        ) {
            Ok(result) => {
                let mut out = serde_json::to_value(result).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Err(e) => failure(e.to_string()),
        }
    })
}

// ----- search inside files (content index) -----

static CONTENT_CONTROL: Lazy<RwLock<Arc<content::BuildControl>>> =
    Lazy::new(|| RwLock::new(Arc::new(content::BuildControl::default())));
static CONTENT_BUILDING: AtomicBool = AtomicBool::new(false);

/// The loaded content index, kept while its file is unchanged (size and time).
type ContentCache = Option<(PathBuf, (Option<SystemTime>, u64), Arc<ContentIndex>)>;
static CONTENT_CACHE: Lazy<parking_lot::Mutex<ContentCache>> =
    Lazy::new(|| parking_lot::Mutex::new(None));

fn file_key(file: &Path) -> Option<(Option<SystemTime>, u64)> {
    std::fs::metadata(file)
        .ok()
        .map(|m| (m.modified().ok(), m.len()))
}

/// The content index stored in `file`, loaded once and kept while the file is unchanged.
pub(crate) fn content_index(file: &Path) -> Result<Option<Arc<ContentIndex>>, String> {
    let Some(key) = file_key(file) else {
        return Ok(None);
    };
    let mut cache = CONTENT_CACHE.lock();
    if let Some((path, k, index)) = cache.as_ref() {
        if path == file && *k == key {
            return Ok(Some(index.clone()));
        }
    }
    let index = Arc::new(ContentIndex::load(file).map_err(|e| e.to_string())?);
    *cache = Some((file.to_path_buf(), key, index.clone()));
    Ok(Some(index))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ContentBuildRequest {
    /// `nexus_content_begin` was called for this build.
    #[serde(default)]
    begun: bool,
    index_file: String,
    folders: Vec<String>,
    #[serde(default = "yes")]
    ocr: bool,
    /// The OCR language picked in the app ("de-DE"); missing or empty for Windows' default (plan D1).
    #[serde(default)]
    ocr_language: Option<String>,
}

fn yes() -> bool {
    true
}

/// Builds or updates the content index of the given folders and saves it. Files that did not change since the
/// last build keep their words, so an update reads only new and changed files.
/// Request: `{"indexFile":"...\\content-index.bin","folders":["C:\\Users\\Me\\Documents"],"ocr":true,
/// "ocrLanguage":"de-DE"}` (`ocrLanguage` optional: Windows' default).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_content_build(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    if CONTENT_BUILDING.swap(true, Ordering::SeqCst) {
        return reply(failure("The content index is already being built"));
    }
    let result = guarded(move || {
        let req: ContentBuildRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        // The control `nexus_content_begin` installed (it may already hold a cancel), or a fresh one.
        let ctrl = if req.begun {
            CONTENT_CONTROL.read().clone()
        } else {
            let fresh = Arc::new(content::BuildControl::default());
            *CONTENT_CONTROL.write() = fresh.clone();
            fresh
        };
        if ctrl.cancel.load(Ordering::Relaxed) {
            return json!({"ok": false, "cancelled": true, "error": "cancelled"});
        }
        let folders: Vec<String> = req
            .folders
            .iter()
            .map(|f| f.trim().trim_end_matches(['\\', '/']).to_owned())
            .map(|f| {
                if f.len() == 2 && f.ends_with(':') {
                    format!("{f}\\")
                } else {
                    f
                }
            })
            .filter(|f| !f.is_empty())
            .collect();
        let file = PathBuf::from(&req.index_file);
        let previous = content_index(&file).ok().flatten();
        // A folder already in the index that cannot be reached now (an unplugged drive, a network share that is
        // offline) keeps its files; a new folder must exist.
        let known = |f: &str| {
            previous
                .as_ref()
                .is_some_and(|p| p.folders.iter().any(|k| content::same_folder(k, f)))
        };
        if let Some(missing) = folders.iter().find(|f| !Path::new(f).is_dir() && !known(f)) {
            return failure(format!("Folder not found: {missing}"));
        }
        let opts = content::BuildOptions {
            folders,
            ocr: req.ocr,
            ocr_language: req
                .ocr_language
                .map(|l| l.trim().to_owned())
                .filter(|l| !l.is_empty()),
        };
        let (index, report) = match ContentIndex::build(previous.as_deref(), &opts, &ctrl) {
            Ok(r) => r,
            Err(e) if ctrl.cancel.load(Ordering::Relaxed) => {
                return json!({"ok": false, "cancelled": true, "error": e.to_string()})
            }
            Err(e) => return failure(e.to_string()),
        };
        if let Err(e) = index.save(&file) {
            return failure(format!("The index could not be saved: {e}"));
        }
        let index = Arc::new(index);
        if let Some(key) = file_key(&file) {
            *CONTENT_CACHE.lock() = Some((file, key, index.clone()));
        }
        let mut v = serde_json::to_value(&report).unwrap_or_else(|_| json!({}));
        v["ok"] = json!(true);
        v["folders"] = json!(index.folders);
        v["built"] = json!(index.built);
        v
    });
    CONTENT_BUILDING.store(false, Ordering::SeqCst);
    result
}

/// Progress of a running content build: `{"phase":0|1|2,"total":n,"done":n,"building":bool}`
/// (0 = finding files, 1 = reading them, 2 = saving).
#[no_mangle]
pub extern "C" fn nexus_content_progress() -> *mut c_char {
    let c = CONTENT_CONTROL.read().clone();
    reply(json!({
        "ok": true,
        "building": CONTENT_BUILDING.load(Ordering::Relaxed),
        "phase": c.phase.load(Ordering::Relaxed),
        "total": c.total.load(Ordering::Relaxed),
        "done": c.done.load(Ordering::Relaxed),
    }))
}

/// Stops a running content build; the saved index stays as it was.
#[no_mangle]
pub extern "C" fn nexus_content_cancel() {
    CONTENT_CONTROL.read().cancel.store(true, Ordering::Relaxed);
}

/// Starts a content build: installs a fresh cancel control unless a build is running. Call it before registering
/// a cancel callback and pass `"begun":true` to `nexus_content_build`, so a cancel that arrives before the engine
/// starts is kept.
#[no_mangle]
pub extern "C" fn nexus_content_begin() {
    if !CONTENT_BUILDING.load(Ordering::SeqCst) {
        *CONTENT_CONTROL.write() = Arc::new(content::BuildControl::default());
    }
}

/// The stop flag of the content search that called `nexus_content_search_begin` last.
static CONTENT_SEARCH_STOP: Lazy<RwLock<Arc<AtomicBool>>> =
    Lazy::new(|| RwLock::new(Arc::new(AtomicBool::new(false))));

/// Starts a content search that can be stopped: installs a fresh stop flag. The caller runs one such search at a
/// time, calls this, registers its cancel callback, then searches with `"begun":true`.
#[no_mangle]
pub extern "C" fn nexus_content_search_begin() {
    *CONTENT_SEARCH_STOP.write() = Arc::new(AtomicBool::new(false));
}

/// Stops the content search started with `nexus_content_search_begin`; it replies `"cancelled":true`.
#[no_mangle]
pub extern "C" fn nexus_content_search_cancel() {
    CONTENT_SEARCH_STOP.read().store(true, Ordering::Relaxed);
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ContentSearchRequest {
    /// `nexus_content_search_begin` was called for this search.
    #[serde(default)]
    begun: bool,
    index_file: String,
    #[serde(flatten)]
    query: ContentQuery,
}

/// Searches inside the indexed files. Never reads PDFs or runs OCR (their text is in the index), so it is safe in
/// the MCP server, whose protocol uses the console.
/// Request: `{"indexFile":"...","query":"invoice \"Acme Corp\"","kinds":["pdf"],"folder":"C:\\Docs","limit":50}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_content_search(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ContentSearchRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let index = match content_index(Path::new(&req.index_file)) {
            Ok(Some(i)) => i,
            Ok(None) => {
                return json!({"ok": false, "noIndex": true, "error": "There is no content index yet. Choose folders and build it in the Search tab (Inside files)."})
            }
            Err(e) => return failure(e),
        };
        // A search that did not begin cannot be stopped (and cannot be stopped by someone else's cancel).
        let stop = if req.begun {
            CONTENT_SEARCH_STOP.read().clone()
        } else {
            Arc::new(AtomicBool::new(false))
        };
        // A filter that is not understood (a bad regex, size or date) is said, as the file-name search does.
        if let Some(error) = content::parse_query(&req.query.query).filters.error {
            return failure(error);
        }
        let Some(answer) = index.search_until(&req.query, &stop) else {
            return json!({"ok": false, "cancelled": true, "error": "cancelled"});
        };
        json!({
            "ok": true,
            "hits": answer.hits,
            "total": answer.total,
            "words": answer.words,
            "files": index.doc_count(),
            "built": index.built,
            "folders": index.folders,
        })
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ContentPreviewRequest {
    index_file: String,
    path: String,
    query: String,
    #[serde(default)]
    max: usize,
}

/// Why a file matched (plan C6): up to `max` (default 5) places where the words of `query` appear in the file at
/// `path`, each with its PDF page. Request: `{"indexFile":..,"path":..,"query":..,"max":5}`. Reply:
/// `{"ok":true,"places":[{"text":"…","page":2}],"matches":7}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_content_preview(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ContentPreviewRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let index = match content_index(Path::new(&req.index_file)) {
            Ok(Some(i)) => i,
            Ok(None) => return failure("There is no content index yet."),
            Err(e) => return failure(e),
        };
        let max = if req.max == 0 { 5 } else { req.max.min(50) };
        match index.preview(&req.path, &req.query, max) {
            Some(preview) => {
                let mut out = serde_json::to_value(preview).unwrap_or_else(|_| json!({}));
                out["ok"] = json!(true);
                out
            }
            None => {
                failure("That file is not in the inside-files index, or it cannot be read now.")
            }
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ContentStatusRequest {
    index_file: String,
    #[serde(default)]
    check_ocr: bool,
}

/// What the content index holds: `{"exists","folders","files","built","ocr","readWithOcr","unreadable","bytes",
/// "ocrAvailable","ocrLanguages","ocrDefaultLanguage","ocrEngine","ocrEngineNote"}` (the OCR fields only with `"checkOcr":true`).
/// `ocrLanguages` are the OCR languages installed on the PC (the choices of the app's picker); `ocrDefaultLanguage`
/// is the one used when none is picked (the user's first Windows language that has OCR).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_content_status(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ContentStatusRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let file = Path::new(&req.index_file);
        let mut v = match content_index(file) {
            Ok(Some(index)) => {
                let ocr_read = index
                    .docs
                    .iter()
                    .filter(|d| {
                        d.note.as_deref().is_some_and(|n| {
                            n.contains("OCR") && !n.contains("failed") && !n.contains("off")
                        })
                    })
                    .count();
                let unreadable = index
                    .docs
                    .iter()
                    .filter(|d| {
                        matches!(
                            d.state,
                            content::ReadState::Retry | content::ReadState::Failed
                        )
                    })
                    .count();
                json!({
                    "ok": true,
                    "exists": true,
                    "folders": index.folders,
                    "files": index.doc_count(),
                    "built": index.built,
                    "ocr": index.ocr,
                    "readWithOcr": ocr_read,
                    "unreadable": unreadable,
                    "bytes": file_key(file).map(|k| k.1).unwrap_or(0),
                })
            }
            Ok(None) => json!({"ok": true, "exists": false, "folders": [], "files": 0}),
            Err(e) => json!({"ok": true, "exists": false, "folders": [], "files": 0, "damaged": e}),
        };
        if req.check_ocr {
            v["ocrLanguages"] = json!(ocr::languages());
            v["ocrAvailable"] = json!(ocr::available());
            v["ocrDefaultLanguage"] = json!(ocr::resolve(None));
            v["ocrEngine"] = json!(ocr::engine_name());
            // Plan D1: why the newer Windows AI text recognition is not used (absent when it is).
            if let Some(note) = ocr::engine_note() {
                v["ocrEngineNote"] = json!(note);
            }
        }
        v
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ContentCheckRequest {
    index_file: String,
    /// Move a damaged file to `<file>.damaged` (the app; the MCP server only reads).
    #[serde(default)]
    set_aside: bool,
}

/// The content index self-check (2.0, plan B8, Z4). Removes a file left by a save that never finished, then reads
/// the index. Reply: `{"ok":true,"state":"fine"|"missing"|"damaged"|"unreadable","files","tempBytesRemoved",
/// "folders","ocr","movedTo","error","upgrade"}`. `upgrade` says a fine index was made by an earlier version
/// without word positions, which its next update adds (plan E6). For a damaged file, `folders` and `ocr` are what it was built from (when
/// they can still be read), so the caller can build it again. Does nothing while a content build is running.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_content_check(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ContentCheckRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        // Holds the build flag, so no save starts while its half-written file is removed.
        if CONTENT_BUILDING.swap(true, Ordering::SeqCst) {
            return json!({"ok": true, "state": "building"});
        }
        struct Done;
        impl Drop for Done {
            fn drop(&mut self) {
                CONTENT_BUILDING.store(false, Ordering::SeqCst);
            }
        }
        let _done = Done;
        let file = PathBuf::from(&req.index_file);
        let temp = content::temp_file(&file);
        let temp_bytes = std::fs::metadata(&temp).map(|m| m.len()).unwrap_or(0);
        let temp_bytes = if std::fs::remove_file(&temp).is_ok() {
            temp_bytes
        } else {
            0
        };
        if !file.exists() {
            return json!({"ok": true, "state": "missing", "tempBytesRemoved": temp_bytes});
        }
        // Read the file itself, not a copy kept in memory.
        *CONTENT_CACHE.lock() = None;
        let e = match ContentIndex::load(&file) {
            Ok(index) => {
                let files = index.doc_count();
                // Made by an earlier version: fine, and its next update adds the word positions.
                let upgrade = index.needs_upgrade().then_some(content::UPGRADE_NOTE);
                if let Some(key) = file_key(&file) {
                    *CONTENT_CACHE.lock() = Some((file, key, Arc::new(index)));
                }
                let mut v = json!({"ok": true, "state": "fine", "files": files, "tempBytesRemoved": temp_bytes});
                if let Some(note) = upgrade {
                    v["upgrade"] = json!(note);
                }
                return v;
            }
            Err(e) => e,
        };
        if !content::is_damage(&e) {
            return json!({"ok": true, "state": "unreadable", "error": e.to_string(), "tempBytesRemoved": temp_bytes});
        }
        let (folders, ocr) = content::saved_folders(&file).unwrap_or((Vec::new(), true));
        let mut v = json!({"ok": true, "state": "damaged", "error": e.to_string(), "folders": folders, "ocr": ocr,
            "tempBytesRemoved": temp_bytes});
        if req.set_aside {
            match content::set_aside(&file) {
                Ok(to) => v["movedTo"] = json!(to.to_string_lossy()),
                Err(e) => {
                    return failure(format!("The damaged content index could not be moved: {e}"))
                }
            }
        }
        v
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn call(f: unsafe extern "C" fn(*const c_char) -> *mut c_char, arg: &str) -> Value {
        let c = CString::new(arg).unwrap();
        let ptr = unsafe { f(c.as_ptr()) };
        let text = unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned();
        crate::ffi::nexus_free_string(ptr);
        serde_json::from_str(&text).unwrap()
    }

    fn call_none(f: extern "C" fn() -> *mut c_char) -> Value {
        let ptr = f();
        let text = unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned();
        crate::ffi::nexus_free_string(ptr);
        serde_json::from_str(&text).unwrap()
    }

    fn find(name: &str) -> Vec<String> {
        let found = call(nexus_index_search, &json!({ "query": name }).to_string());
        found["results"]
            .as_array()
            .map(|r| {
                r.iter()
                    .filter_map(|h| h["path"].as_str().map(str::to_owned))
                    .collect()
            })
            .unwrap_or_default()
    }

    fn wait_for(what: &str, mut ok: impl FnMut() -> bool) {
        for _ in 0..100 {
            if ok() {
                return;
            }
            std::thread::sleep(std::time::Duration::from_millis(200));
        }
        panic!("timed out waiting for {what}");
    }

    /// The whole loop on a real drive: build C:\ from its drive table, then create, rename and delete a file
    /// and watch each change appear in searches within seconds.
    #[test]
    #[ignore = "needs Administrator rights and C:\\ on NTFS; run with --ignored"]
    fn live_updates_follow_real_changes_on_c() {
        let temp = std::env::temp_dir();
        let drive = format!("{}\\", &temp.to_string_lossy()[..2]);
        let built = call(nexus_index_build, &json!({ "roots": [drive] }).to_string());
        assert_eq!(built["ok"], true, "{built}");
        assert_eq!(built["roots"][0]["method"], "mft", "{built}");
        assert!(built["roots"][0]["journal"].is_object(), "{built}");
        let live = call(nexus_index_live_start, r#"{"intervalMs":300}"#);
        assert_eq!(live["roots"][0]["live"], true, "{live}");

        let unique = format!(
            "wfs-live-probe-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        );
        let dir = std::env::temp_dir().join(&unique);
        std::fs::create_dir(&dir).unwrap();
        let file = dir.join(format!("{unique}.txt"));
        std::fs::write(&file, "probe").unwrap();
        wait_for("the new file", || {
            find(&format!("{unique}.txt"))
                .iter()
                .any(|p| p.eq_ignore_ascii_case(file.to_str().unwrap()))
        });

        let renamed = dir.join(format!("{unique}-renamed.txt"));
        std::fs::rename(&file, &renamed).unwrap();
        wait_for("the rename", || {
            !find(&format!("{unique}-renamed")).is_empty()
                && find(&format!("{unique}.txt")).is_empty()
        });

        std::fs::remove_dir_all(&dir).unwrap();
        wait_for("the delete", || find(&unique).is_empty());

        let status = call(nexus_index_live_start, "{}");
        assert!(status["changes"].as_u64().unwrap() >= 3, "{status}");
        let ptr = nexus_index_live_stop();
        crate::ffi::nexus_free_string(ptr);
        nexus_index_unload();
    }

    #[test]
    fn build_search_load_via_ffi() {
        let _one = UNDELETE_TESTS.lock();
        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join("Quarterly Report.xlsx"), "xxxx").unwrap();
        std::fs::write(dir.path().join("notes.txt"), "x").unwrap();
        let file = dir.path().join("idx").join("index.bin");
        let req = json!({ "roots": [dir.path()], "save_to": file }).to_string();
        let built = call(nexus_index_build, &req);
        assert_eq!(built["ok"], true, "{built}");
        assert_eq!(built["files"], 2);
        assert_eq!(built["roots"][0]["method"], "scan");

        let found = call(nexus_index_search, r#"{"query":"report"}"#);
        assert_eq!(found["total"], 1);
        assert_eq!(found["results"][0]["name"], "Quarterly Report.xlsx");
        assert_eq!(found["results"][0]["isDir"], false);

        nexus_index_unload();
        assert_eq!(
            call(nexus_index_search, r#"{"query":"report"}"#)["ok"],
            false
        );
        let loaded = call(nexus_index_load, file.to_str().unwrap());
        assert_eq!(loaded["entries"], built["entries"]);
        assert_eq!(call(nexus_index_search, r#"{"query":"notes"}"#)["total"], 1);

        let big = call(
            nexus_index_search,
            r#"{"query":"","sort":"size","limit":1}"#,
        );
        assert_eq!(big["total"], 2);
        assert_eq!(big["results"][0]["name"], "Quarterly Report.xlsx");

        assert_eq!(call(nexus_index_search, "not json")["ok"], false);
        assert_eq!(
            call(nexus_index_search, r#"{"query":"regex:(["}"#)["ok"],
            false,
            "a bad regex is reported, not ignored"
        );
        let folders = call(nexus_index_folders, r#"{}"#);
        assert_eq!(folders["ok"], true, "{folders}");
        assert_eq!(folders["size"], 5);
        assert_eq!(folders["files"], 2);
        let inside = call(
            nexus_index_folders,
            &json!({ "path": dir.path() }).to_string(),
        );
        assert_eq!(inside["results"][0]["name"], "Quarterly Report.xlsx");
        let live = call(nexus_index_live_start, r#"{"intervalMs":200}"#);
        assert_eq!(live["ok"], true, "{live}");
        assert_eq!(live["running"], true);
        assert_eq!(
            live["roots"][0]["live"], false,
            "a scanned folder has no change journal"
        );
        assert!(live["roots"][0]["reason"]
            .as_str()
            .unwrap()
            .contains("NTFS drive"));
        let status: Value = {
            let ptr = nexus_index_live_status();
            let text = unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned();
            crate::ffi::nexus_free_string(ptr);
            serde_json::from_str(&text).unwrap()
        };
        assert_eq!(status["running"], true);
        let stopped: Value = {
            let ptr = nexus_index_live_stop();
            let text = unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned();
            crate::ffi::nexus_free_string(ptr);
            serde_json::from_str(&text).unwrap()
        };
        assert_eq!(stopped["running"], false);

        let groups = call(nexus_index_size_groups, r#"{"minSize":1}"#);
        assert_eq!(groups["ok"], true, "{groups}");
        assert_eq!(
            groups["totalGroups"], 0,
            "the two files have different sizes"
        );
        assert_eq!(call(nexus_index_size_groups, "nope")["ok"], false);
        let kinds = call(nexus_index_kinds, "{}");
        assert_eq!(kinds["ok"], true, "{kinds}");
        assert_eq!(
            kinds["scopes"][0]["kinds"].as_array().map(Vec::len),
            Some(12)
        );
        assert!(kinds["scopes"][0]["files"].as_u64().unwrap() > 0);
        assert_eq!(call(nexus_index_kinds, "nope")["ok"], false);
        let problems = call(nexus_index_problems, r#"{"limit":10}"#);
        assert_eq!(problems["ok"], true, "{problems}");
        assert_eq!(problems["lists"].as_array().map(|l| l.len()), Some(7));
        assert_eq!(call(nexus_index_problems, "nope")["ok"], false);
        // Plan H9: per year of the modified time.
        let years = call(nexus_index_years, r#"{"kinds":"documents"}"#);
        assert_eq!(years["ok"], true, "{years}");
        assert_eq!(years["files"], 2, "{years}");
        assert_eq!(years["kinds"][0], "documents");
        assert!(years["years"][0]["year"].as_i64().unwrap() >= 2024);
        assert_eq!(
            call(nexus_index_years, r#"{"kinds":"spaceships"}"#)["ok"],
            false
        );
        // Plan H8: exports from the loaded index.
        let out = dir.path().join("exports");
        let csv = call(
            crate::ffi::catalog_api::nexus_index_export_csv,
            &json!({ "file": out.join("all.csv") }).to_string(),
        );
        assert_eq!(csv["ok"], true, "{csv}");
        assert_eq!(csv["rows"], 2);
        let text = std::fs::read_to_string(out.join("all.csv")).unwrap();
        assert!(text.starts_with("path,size,modified,kind\n"), "{text}");
        assert!(text.contains("Quarterly Report.xlsx,4,"), "{text}");
        let gz = call(
            crate::ffi::catalog_api::nexus_index_export_csv,
            &json!({ "path": dir.path(), "file": out.join("all.csv.gz"), "gzip": true })
                .to_string(),
        );
        assert_eq!(gz["ok"], true, "{gz}");
        let mut unpacked = String::new();
        std::io::Read::read_to_string(
            &mut flate2::read::GzDecoder::new(std::fs::File::open(out.join("all.csv.gz")).unwrap()),
            &mut unpacked,
        )
        .unwrap();
        assert_eq!(unpacked, text);
        let exported = call(
            crate::ffi::catalog_api::nexus_index_export_catalog,
            &json!({ "path": dir.path(), "file": out.join("c.wfscatalog") }).to_string(),
        );
        assert_eq!(exported["ok"], true, "{exported}");
        assert_eq!(exported["catalog"]["files"], 2);
        assert_eq!(
            call(
                crate::ffi::catalog_api::nexus_index_export_catalog,
                &json!({ "path": "Z:\\nope", "file": out.join("d.wfscatalog") }).to_string(),
            )["ok"],
            false
        );
        let table = call_none(nexus_kind_table);
        assert_eq!(table["extensions"]["mkv"], "video", "{table}");
        assert_eq!(call(nexus_undelete_scan, "nope")["ok"], false);
        let activity = call(nexus_activity, r#"{"kinds":["created"],"limit":5}"#);
        assert_eq!(activity["ok"], true, "{activity}");
        assert!(activity["events"].is_array());
        assert_eq!(
            call(nexus_activity, r#"{"kinds":["exploded"]}"#)["ok"],
            false
        );
        assert_eq!(
            call(nexus_undelete_scan, r#"{"root":"not a drive"}"#)["ok"],
            false
        );
        let same = call(
            nexus_undelete_recover,
            &json!({"root": "C:\\", "record": 1_000_000, "name": "x.txt", "destination": std::env::temp_dir()}).to_string(),
        );
        assert_eq!(same["ok"], false, "{same}");
        assert_eq!(
            call(nexus_index_build, r#"{"roots":["Z:\\no\\such"]}"#)["ok"],
            false
        );
    }

    /// Tests that call the undelete entry points share one cancel control: one at a time.
    static UNDELETE_TESTS: parking_lot::Mutex<()> = parking_lot::Mutex::new(());

    #[test]
    fn an_undelete_cancel_before_the_engine_starts_is_kept() {
        let _one = UNDELETE_TESTS.lock();
        // No drive Q: here: the call fails either way; what is checked is which control it used.
        let scan = |begun: bool| json!({"root": "Q:\\", "begun": begun}).to_string();
        let recover = |begun: bool| {
            json!({"root": "Q:\\", "record": 5, "name": "a.txt", "destination": "R:\\out", "begun": begun})
                .to_string()
        };
        nexus_undelete_begin();
        nexus_undelete_cancel();
        let stopped = call(nexus_undelete_scan, &scan(true));
        assert_eq!(stopped["cancelled"], true, "{stopped}");
        assert!(UNDELETE.read().cancel.load(Ordering::Relaxed));
        // A recovery that began before the cancel runs on the cancelled control too: its reply says so. The
        // same request without the cancel fails for its own reason (no such drive), not as cancelled.
        let stopped = call(nexus_undelete_recover, &recover(true));
        assert_eq!(stopped["cancelled"], true, "{stopped}");

        // The next operation begins clean; an earlier cancel cannot reach it.
        nexus_undelete_begin();
        assert!(!undelete_control(true).cancel.load(Ordering::Relaxed));
        let fresh = call(nexus_undelete_scan, &scan(true));
        assert_eq!(fresh["ok"], false);
        assert_ne!(fresh["cancelled"], true, "{fresh}");
        let fresh = call(nexus_undelete_recover, &recover(true));
        assert_eq!(fresh["ok"], false);
        assert_ne!(fresh["cancelled"], true, "{fresh}");
        // And a call that did not begin gets a control of its own.
        nexus_undelete_cancel();
        let own = call(nexus_undelete_scan, &scan(false));
        assert_ne!(own["cancelled"], true, "{own}");
    }

    /// Plan D5 and D6 through the JSON entry points: a FAT32 card image with a deleted photo, and a photo in its free
    /// space with no entry at all, are listed and recovered byte-identical.
    #[test]
    fn deleted_and_found_files_of_a_card_image_are_listed_and_recovered() {
        use crate::search::fat::testimg::{jpeg, Fat32};
        let _one = UNDELETE_TESTS.lock();
        let dir = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let photo = jpeg(2500, 3);
        let (entry, first) = v.add_file(2, "IMG_1234.JPG", b"IMG_1234JPG", &photo);
        v.delete(entry, 1, first, (photo.len() as u64).div_ceil(512));
        let wiped = jpeg(1800, 4);
        let c = v.skip(10) + 2;
        let at = v.cluster_at(c);
        v.write(at, &wiped);
        let image = dir.path().join("card.img");
        std::fs::write(&image, &v.img).unwrap();
        let out = dir.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let root = image.to_string_lossy().into_owned();

        let scan = call(nexus_undelete_scan, &json!({ "root": root }).to_string());
        assert_eq!(scan["ok"], true, "{scan}");
        let f = &scan["files"][0];
        assert_eq!(f["name"], "IMG_1234.JPG", "{scan}");
        assert_eq!(f["verdict"], "recoverable");
        let saved = call(
            nexus_undelete_recover,
            &json!({ "root": root, "record": f["record"], "seq": f["seq"], "name": f["name"], "destination": out })
                .to_string(),
        );
        assert_eq!(saved["ok"], true, "{saved}");
        assert_eq!(
            std::fs::read(saved["path"].as_str().unwrap()).unwrap(),
            photo
        );

        let found = call(nexus_carve_scan, &json!({ "root": root }).to_string());
        assert_eq!(found["ok"], true, "{found}");
        // the deleted photo's clusters are free too: both are found by their signature
        let files = found["files"].as_array().unwrap();
        let g = files
            .iter()
            .find(|g| g["record"] == at as u64)
            .expect("the wiped photo");
        assert_eq!(g["foundBySignature"], true);
        assert_eq!(g["kind"], "jpeg");
        let saved = call(
            nexus_carve_recover,
            &json!({ "root": root, "offset": g["record"], "size": g["size"], "name": g["name"], "destination": out })
                .to_string(),
        );
        assert_eq!(saved["ok"], true, "{saved}");
        assert_eq!(
            std::fs::read(saved["path"].as_str().unwrap()).unwrap(),
            wiped
        );
        assert_eq!(call(nexus_carve_scan, "nope")["ok"], false);
        assert_eq!(
            call(
                nexus_carve_scan,
                &json!({ "root": dir.path().join("none.img") }).to_string()
            )["ok"],
            false
        );
    }

    #[test]
    fn content_index_is_built_searched_and_described() {
        let dir = tempfile::tempdir().unwrap();
        let docs = dir.path().join("docs");
        std::fs::create_dir_all(&docs).unwrap();
        std::fs::write(
            docs.join("plan.md"),
            "The migration plan moves the billing database on Sunday.",
        )
        .unwrap();
        let file = dir.path().join("content-index.bin");
        let req = json!({"indexFile": file, "folders": [docs], "ocr": false}).to_string();
        let built = call(nexus_content_build, &req);
        assert_eq!(built["ok"], true, "{built}");
        assert_eq!(built["files"], 1);
        assert_eq!(built["read"], 1);

        let hits = call(
            nexus_content_search,
            &json!({"indexFile": file, "query": "billing sunday"}).to_string(),
        );
        assert_eq!(hits["ok"], true, "{hits}");
        assert_eq!(hits["total"], 1);
        assert_eq!(hits["hits"][0]["name"], "plan.md");
        assert!(hits["hits"][0]["snippet"]
            .as_str()
            .unwrap()
            .contains("billing database"));

        let again = call(nexus_content_build, &req);
        assert_eq!(
            (again["read"].as_u64(), again["reused"].as_u64()),
            (Some(0), Some(1)),
            "{again}"
        );

        let status = call(
            nexus_content_status,
            &json!({"indexFile": file, "checkOcr": true}).to_string(),
        );
        assert_eq!(status["exists"], true, "{status}");
        assert_eq!(status["files"], 1);
        assert!(status["ocrLanguages"].is_array());
        let progress = call_none(nexus_content_progress);
        assert_eq!(progress["building"], false);

        // The self-check (plan B8): fine; then a half-written save and a damaged file.
        let check = |set_aside: bool| {
            call(
                nexus_content_check,
                &json!({"indexFile": file, "setAside": set_aside}).to_string(),
            )
        };
        let fine = check(true);
        assert_eq!(
            (fine["state"].as_str(), fine["files"].as_u64()),
            (Some("fine"), Some(1)),
            "{fine}"
        );
        assert!(fine.get("upgrade").is_none(), "{fine}");
        let good = std::fs::read(&file).unwrap();
        // An index made before word positions is fine, and says its next update adds them (plan E6).
        ContentIndex::load(&file)
            .unwrap()
            .save_as(&file, content::VERSION_PACKED)
            .unwrap();
        let older = check(true);
        assert_eq!(older["state"], "fine", "{older}");
        assert_eq!(older["upgrade"], content::UPGRADE_NOTE);
        std::fs::write(&file, &good).unwrap();
        let mut bad = good.clone();
        let at = bad.len() - 20;
        bad[at] ^= 0x40;
        std::fs::write(&file, &bad).unwrap();
        std::fs::write(content::temp_file(&file), vec![0u8; 700]).unwrap();
        let seen = check(false);
        assert_eq!(seen["state"], "damaged", "{seen}");
        assert_eq!(seen["tempBytesRemoved"], 700);
        assert!(!content::temp_file(&file).exists());
        assert!(file.exists(), "only looked at");
        let damaged = check(true);
        assert_eq!(damaged["folders"][0], json!(docs), "{damaged}");
        assert_eq!(damaged["ocr"], false);
        assert!(damaged["movedTo"]
            .as_str()
            .unwrap()
            .ends_with("content-index.bin.damaged"));
        assert!(!file.exists());
        assert_eq!(check(true)["state"], "missing");
        std::fs::write(&file, &good).unwrap();

        let none = call(
            nexus_content_search,
            &json!({"indexFile": dir.path().join("missing.bin"), "query": "x"}).to_string(),
        );
        assert_eq!(none["noIndex"], true);
        let missing = call(
            nexus_content_build,
            &json!({"indexFile": file, "folders": [r"Z:\no\such"]}).to_string(),
        );
        assert_eq!(missing["ok"], false);
        assert_eq!(call(nexus_content_search, "nope")["ok"], false);

        // A cancel that arrives after begin and before the call is kept, for a search and for a build.
        let search = json!({"indexFile": file, "query": "billing", "begun": true}).to_string();
        nexus_content_search_begin();
        nexus_content_search_cancel();
        let stopped = call(nexus_content_search, &search);
        assert_eq!(stopped["cancelled"], true, "{stopped}");
        // It does not reach a search that did not begin, and the next begin clears it.
        let plain = call(
            nexus_content_search,
            &json!({"indexFile": file, "query": "billing"}).to_string(),
        );
        assert_eq!(plain["total"], 1, "{plain}");
        nexus_content_search_begin();
        assert_eq!(call(nexus_content_search, &search)["total"], 1);

        let begun = json!({"indexFile": file, "folders": [docs], "ocr": false, "begun": true});
        nexus_content_begin();
        nexus_content_cancel();
        let stopped = call(nexus_content_build, &begun.to_string());
        assert_eq!(stopped["cancelled"], true, "{stopped}");
        nexus_content_begin();
        assert_eq!(call(nexus_content_build, &begun.to_string())["ok"], true);
    }
}
