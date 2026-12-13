//! JSON-over-FFI API for offline drive catalogs (plan Z7, H5); see [`crate::search::catalog`].
//!
//! Same conventions as `search_api`: UTF-8 JSON in and out, replies released with `nexus_free_string`, panics become
//! `{"ok":false,...}`. A catalog build has its own cancel control and never touches the main index.

use super::search_api::{current_index, failure, guarded, input, read_json, reply};
use crate::search::catalog::{self, BuildRequest, ExportRequest};
use crate::search::name_index::{BuildControl, Query, SortBy};
use once_cell::sync::Lazy;
use parking_lot::RwLock;
use serde::Deserialize;
use serde_json::{json, Value};
use std::io::{BufWriter, Write};
use std::os::raw::c_char;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;

static CONTROL: Lazy<RwLock<Arc<BuildControl>>> =
    Lazy::new(|| RwLock::new(Arc::new(BuildControl::default())));
static BUILDING: AtomicBool = AtomicBool::new(false);

fn with_ok(value: &impl serde::Serialize) -> Value {
    let mut v = serde_json::to_value(value).unwrap_or_else(|_| json!({}));
    v["ok"] = json!(true);
    v
}

/// Starts a catalog build: installs a fresh cancel control. Call it before registering a cancel callback and pass
/// `"begun":true` to the build, so a cancel that arrives before the engine starts is kept.
#[no_mangle]
pub extern "C" fn nexus_catalog_begin() {
    *CONTROL.write() = Arc::new(BuildControl::default());
}

/// Cancels the running catalog build (its drive was unplugged, or the app is closing).
#[no_mangle]
pub extern "C" fn nexus_catalog_cancel() {
    CONTROL.read().cancel.store(true, Ordering::Relaxed);
}

/// Entries found so far by the running catalog build.
#[no_mangle]
pub extern "C" fn nexus_catalog_progress() -> u64 {
    CONTROL.read().progress.load(Ordering::Relaxed)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CatalogBuild {
    #[serde(default)]
    begun: bool,
    #[serde(flatten)]
    request: BuildRequest,
}

/// Catalogues one drive into its own file in the catalog folder. Request:
/// `{"root":"E:\\","folder":"...\\catalogs","serial":"1A2B-3C4D","label":"Backup-2","totalBytes":N,"begun":true}`
/// (`serial`, `label`, `totalBytes`, `freeBytes`, `fileSystem` are read from the volume when absent).
/// Reply: the catalog's description (`serial,label,root,fileSystem,totalBytes,freeBytes,files,folders,built,
/// buildMs,lastSeen,method`) with `ok:true`, or `cancelled:true`. One build at a time; the previous catalog of the
/// drive stays until a build completes.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_build(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: CatalogBuild = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        if BUILDING.swap(true, Ordering::SeqCst) {
            return failure("Another drive is being catalogued");
        }
        let ctrl = if req.begun {
            CONTROL.read().clone()
        } else {
            let c = Arc::new(BuildControl::default());
            *CONTROL.write() = c.clone();
            c
        };
        let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            catalog::build(&req.request, &ctrl)
        }));
        BUILDING.store(false, Ordering::SeqCst);
        match result {
            Ok(Ok(meta)) => with_ok(&meta),
            Ok(Err(e)) if ctrl.cancel.load(Ordering::Relaxed) => {
                json!({ "ok": false, "cancelled": true, "error": e.to_string() })
            }
            Ok(Err(e)) => failure(e.to_string()),
            Err(_) => failure("Internal error while cataloguing the drive"),
        }
    })
}

#[derive(Deserialize)]
struct FolderRequest {
    folder: String,
}

/// Lists the catalogued drives. Request: `{"folder":"...\\catalogs"}`.
/// Reply: `{"ok":true,"catalogs":[{serial,label,root,...,lastSeen}]}`, most recently seen first.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_list(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: FolderRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        json!({ "ok": true, "catalogs": catalog::list(Path::new(&req.folder)) })
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CatalogSearch {
    folder: String,
    query: String,
    #[serde(default = "default_limit")]
    limit: usize,
    #[serde(default)]
    sort: Option<String>,
    /// Serials of drives whose catalog is not wanted (e.g. a drive that is in the main index).
    #[serde(default)]
    skip_serials: Vec<String>,
}

fn default_limit() -> usize {
    200
}

/// Searches every catalog, with the main search's query syntax. Request:
/// `{"folder":"...","query":"beach ext:jpg","limit":200,"sort":"relevance","skipSerials":["1A2B-3C4D"]}`.
/// Reply: `{"ok":true,"total":N,"ms":..,"catalogs":N,"results":[{path,name,folder,isDir,size,modified,missing,
/// rank,driveSerial,driveLabel,lastSeen,catalogRoot}]}`. The drives are never read: sizes and dates are the
/// catalogued ones.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_search(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: CatalogSearch = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let sort = SortBy::parse(req.sort.as_deref().unwrap_or(""));
        let query = Query::parse(&req.query);
        if let Some(error) = query.error {
            return failure(error);
        }
        let outcome = catalog::search(
            Path::new(&req.folder),
            &query,
            req.limit,
            sort,
            &req.skip_serials,
        );
        with_ok(&outcome)
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TouchRequest {
    folder: String,
    serial: String,
    /// Unix seconds; now when absent.
    #[serde(default)]
    last_seen: Option<i64>,
    #[serde(default)]
    label: Option<String>,
}

/// Records that a catalogued drive was seen connected. Request:
/// `{"folder":"...","serial":"1A2B-3C4D","lastSeen":1733900000,"label":"Backup-2"}`. Reply: the description.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_touch(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: TouchRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let when = req.last_seen.unwrap_or_else(|| {
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_secs() as i64)
                .unwrap_or(0)
        });
        match catalog::touch(
            Path::new(&req.folder),
            &req.serial,
            when,
            req.label.as_deref(),
        ) {
            Ok(meta) => with_ok(&meta),
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
struct ForgetRequest {
    folder: String,
    serial: String,
}

/// Removes a drive's catalog files (nothing on the drive itself). Request: `{"folder":"...","serial":"1A2B-3C4D"}`.
/// Reply: `{"ok":true,"removed":true}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_forget(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ForgetRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        match catalog::forget(Path::new(&req.folder), &req.serial) {
            Ok(removed) => json!({ "ok": true, "removed": removed }),
            Err(e) => failure(e.to_string()),
        }
    })
}

// ------------------------------------------------------------------ exports (plan H8)

static EXPORT_CANCEL: AtomicBool = AtomicBool::new(false);
static EXPORT_PROGRESS: AtomicU64 = AtomicU64::new(0);
static EXPORTING: AtomicBool = AtomicBool::new(false);

/// Starts an export: clears a cancel left from the last one. Call it before registering a cancel callback and pass
/// `"begun":true` to the export, so a cancel that arrives before the engine starts is kept.
#[no_mangle]
pub extern "C" fn nexus_export_begin() {
    EXPORT_CANCEL.store(false, Ordering::SeqCst);
    EXPORT_PROGRESS.store(0, Ordering::Relaxed);
}

/// Cancels the running CSV export (its half-written file is removed).
#[no_mangle]
pub extern "C" fn nexus_export_cancel() {
    EXPORT_CANCEL.store(true, Ordering::SeqCst);
}

/// Entries the running CSV export has gone through.
#[no_mangle]
pub extern "C" fn nexus_export_progress() -> u64 {
    EXPORT_PROGRESS.load(Ordering::Relaxed)
}

/// One export at a time; released when dropped.
struct ExportTurn;

impl ExportTurn {
    fn take() -> Option<ExportTurn> {
        (!EXPORTING.swap(true, Ordering::SeqCst)).then_some(ExportTurn)
    }
}

impl Drop for ExportTurn {
    fn drop(&mut self) {
        EXPORTING.store(false, Ordering::SeqCst);
    }
}

/// Exports one drive or folder of the loaded main index as a catalog file (`.wfscatalog`): one compressed file that
/// "Catalogued drives" imports and the MCP server searches read-only, on this PC or another. Request:
/// `{"path":"D:\\","file":"...\\D.wfscatalog","label":"Backup disk"}` (`label`, `serial` optional).
/// Reply: `{"ok":true,"catalog":{serial,label,root,...},"file":..,"bytes":N,"entries":N,"ms":..}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_export_catalog(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ExportRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = current_index() else {
            return failure("No index yet");
        };
        let Some(_turn) = ExportTurn::take() else {
            return failure("Another export is running");
        };
        match catalog::export(&index, &req) {
            Ok(done) => with_ok(&done),
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CsvExport {
    /// Folder or drive; absent or empty for the whole index.
    #[serde(default)]
    path: Option<String>,
    file: String,
    /// Write it gzip-compressed (`.csv.gz`).
    #[serde(default)]
    gzip: bool,
    /// List folders too, not only files.
    #[serde(default)]
    folders: bool,
    #[serde(default)]
    begun: bool,
}

/// Writes `path,size,modified,kind` for every file of the loaded index (or of one folder or drive) to a CSV file,
/// streamed, gzip-compressed when asked. Request: `{"path":"D:\\","file":"...\\D.csv.gz","gzip":true,"begun":true}`.
/// Reply: `{"ok":true,"file":..,"rows":N,"bytes":N,"ms":..}`, or `cancelled:true` (no file is left).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_index_export_csv(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: CsvExport = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let Some(index) = current_index() else {
            return failure("No index yet");
        };
        let Some(_turn) = ExportTurn::take() else {
            return failure("Another export is running");
        };
        if !req.begun {
            nexus_export_begin();
        }
        let start = std::time::Instant::now();
        let file = PathBuf::from(req.file.trim());
        if req.file.trim().is_empty() {
            return failure("No file to export to");
        }
        let tmp = file.with_extension(format!("csv.{}.tmp", std::process::id()));
        let written = (|| -> crate::Result<u64> {
            if let Some(dir) = file.parent().filter(|d| !d.as_os_str().is_empty()) {
                std::fs::create_dir_all(dir)?;
            }
            let out = BufWriter::with_capacity(1 << 20, std::fs::File::create(&tmp)?);
            let path = req.path.as_deref();
            let (rows, mut out) = if req.gzip {
                let mut z = flate2::write::GzEncoder::new(out, flate2::Compression::fast());
                let rows =
                    index.write_csv(path, req.folders, &mut z, &EXPORT_CANCEL, &EXPORT_PROGRESS)?;
                (rows, z.finish()?)
            } else {
                let mut out = out;
                let rows = index.write_csv(
                    path,
                    req.folders,
                    &mut out,
                    &EXPORT_CANCEL,
                    &EXPORT_PROGRESS,
                )?;
                (rows, out)
            };
            out.flush()?;
            out.get_ref().sync_all()?;
            drop(out);
            std::fs::rename(&tmp, &file)?;
            Ok(rows)
        })();
        match written {
            Ok(rows) => json!({
                "ok": true,
                "file": file.to_string_lossy(),
                "rows": rows,
                "bytes": std::fs::metadata(&file).map(|m| m.len()).unwrap_or(0),
                "ms": start.elapsed().as_millis() as u64,
            }),
            Err(e) => {
                let _ = std::fs::remove_file(&tmp);
                if EXPORT_CANCEL.load(Ordering::SeqCst) {
                    json!({ "ok": false, "cancelled": true, "error": e.to_string() })
                } else {
                    failure(e.to_string())
                }
            }
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImportRequest {
    /// The exported catalog file.
    file: String,
    /// The catalog folder to import it into.
    folder: String,
}

/// Imports an exported catalog file into the catalog folder (it then searches with the catalogued drives; a catalog
/// of the same drive is replaced). The file is only read. Request: `{"file":"...\\D.wfscatalog","folder":"..."}`.
/// Reply: the catalog's description with `ok:true`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_import(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: ImportRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        match catalog::import(Path::new(req.file.trim()), Path::new(&req.folder)) {
            Ok(meta) => with_ok(&meta),
            Err(e) => failure(e.to_string()),
        }
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileSearch {
    file: String,
    #[serde(default)]
    query: String,
    #[serde(default = "default_limit")]
    limit: usize,
    #[serde(default)]
    sort: Option<String>,
}

/// Searches an exported catalog file read-only (nothing is imported or written). Request:
/// `{"file":"...\\D.wfscatalog","query":"beach","limit":50,"sort":"size"}`; an empty query only reads the
/// description. Reply: as `nexus_catalog_search`, plus `"catalog":{serial,label,root,files,...}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string.
#[no_mangle]
pub unsafe extern "C" fn nexus_catalog_search_file(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: FileSearch = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let file = Path::new(req.file.trim());
        let sort = SortBy::parse(req.sort.as_deref().unwrap_or(""));
        let query = Query::parse(&req.query);
        if let Some(error) = query.error {
            return failure(error);
        }
        if query.is_empty() && sort == SortBy::Relevance {
            return match catalog::describe_export(file) {
                Ok(meta) => {
                    json!({ "ok": true, "catalog": meta, "total": 0, "ms": 0, "catalogs": 1, "results": [] })
                }
                Err(e) => failure(e.to_string()),
            };
        }
        match (
            catalog::search_export(file, &query, req.limit, sort),
            catalog::describe_export(file),
        ) {
            (Ok(outcome), Ok(meta)) => {
                let mut out = with_ok(&outcome);
                out["catalog"] = serde_json::to_value(meta).unwrap_or(Value::Null);
                out
            }
            (Err(e), _) | (_, Err(e)) => failure(e.to_string()),
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::{CStr, CString};

    /// The tests share the one cancel control: one at a time.
    static ONE_AT_A_TIME: parking_lot::Mutex<()> = parking_lot::Mutex::new(());

    fn call(f: unsafe extern "C" fn(*const c_char) -> *mut c_char, arg: &Value) -> Value {
        let c = CString::new(arg.to_string()).unwrap();
        let ptr = unsafe { f(c.as_ptr()) };
        let text = unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned();
        crate::ffi::nexus_free_string(ptr);
        serde_json::from_str(&text).unwrap()
    }

    #[test]
    fn build_list_search_touch_forget_via_ffi() {
        let drive = tempfile::tempdir().unwrap();
        std::fs::create_dir(drive.path().join("Music")).unwrap();
        std::fs::write(drive.path().join("Music").join("song.mp3"), vec![1u8; 42]).unwrap();
        let store = tempfile::tempdir().unwrap();
        let folder = store.path().to_string_lossy().into_owned();
        let _one = ONE_AT_A_TIME.lock();

        nexus_catalog_begin();
        let built = call(
            nexus_catalog_build,
            &json!({ "begun": true, "root": drive.path(), "folder": folder, "serial": "ABCD-1234", "label": "Stick" }),
        );
        assert_eq!(built["ok"], true, "{built}");
        assert_eq!(built["serial"], "ABCD-1234");
        assert_eq!(built["files"], 1);
        assert_eq!(built["method"], "scan");

        let listed = call(nexus_catalog_list, &json!({ "folder": folder }));
        assert_eq!(listed["catalogs"].as_array().unwrap().len(), 1);
        assert_eq!(listed["catalogs"][0]["label"], "Stick");

        let found = call(
            nexus_catalog_search,
            &json!({ "folder": folder, "query": "song" }),
        );
        assert_eq!(found["ok"], true, "{found}");
        assert_eq!(found["total"], 1);
        let hit = &found["results"][0];
        assert_eq!(hit["name"], "song.mp3");
        assert_eq!(hit["size"], 42);
        assert_eq!(hit["driveLabel"], "Stick");
        assert_eq!(hit["driveSerial"], "ABCD-1234");
        assert_eq!(hit["missing"], false);
        assert!(hit["rank"].is_u64());
        assert!(hit["lastSeen"].as_i64().unwrap() > 0);

        let bad = call(
            nexus_catalog_search,
            &json!({ "folder": folder, "query": "regex:(" }),
        );
        assert_eq!(bad["ok"], false);
        let skipped = call(
            nexus_catalog_search,
            &json!({ "folder": folder, "query": "song", "skipSerials": ["ABCD-1234"] }),
        );
        assert_eq!(skipped["total"], 0);

        let touched = call(
            nexus_catalog_touch,
            &json!({ "folder": folder, "serial": "ABCD-1234", "lastSeen": 4_000_000_000i64 }),
        );
        assert_eq!(touched["lastSeen"], 4_000_000_000i64);

        let forgot = call(
            nexus_catalog_forget,
            &json!({ "folder": folder, "serial": "ABCD-1234" }),
        );
        assert_eq!(forgot["removed"], true);
        let empty = call(nexus_catalog_list, &json!({ "folder": folder }));
        assert!(empty["catalogs"].as_array().unwrap().is_empty());
        assert!(drive.path().join("Music").join("song.mp3").is_file());
    }

    #[test]
    fn an_exported_catalog_is_searched_in_place_and_imported_via_ffi() {
        let drive = tempfile::tempdir().unwrap();
        std::fs::write(drive.path().join("holiday.jpg"), vec![1u8; 77]).unwrap();
        let index = crate::search::name_index::NameIndex::build(
            &[drive.path().to_string_lossy().into_owned()],
            &BuildControl::default(),
        )
        .unwrap();
        let out = tempfile::tempdir().unwrap();
        let file = out.path().join("trip.wfscatalog");
        catalog::export(
            &index,
            &ExportRequest {
                path: drive.path().to_string_lossy().into_owned(),
                file: file.to_string_lossy().into_owned(),
                label: Some("Trip".into()),
                serial: None,
            },
        )
        .unwrap();

        let head = call(nexus_catalog_search_file, &json!({ "file": file }));
        assert_eq!(head["ok"], true, "{head}");
        assert_eq!(head["catalog"]["label"], "Trip");
        assert_eq!(head["catalog"]["files"], 1);
        let found = call(
            nexus_catalog_search_file,
            &json!({ "file": file, "query": "kind:pictures", "sort": "size" }),
        );
        assert_eq!(found["total"], 1, "{found}");
        assert_eq!(found["results"][0]["size"], 77);
        assert_eq!(found["results"][0]["driveLabel"], "Trip");
        let missing = call(
            nexus_catalog_search_file,
            &json!({ "file": out.path().join("none.wfscatalog"), "query": "x" }),
        );
        assert_eq!(missing["ok"], false);

        let store = tempfile::tempdir().unwrap();
        let imported = call(
            nexus_catalog_import,
            &json!({ "file": file, "folder": store.path() }),
        );
        assert_eq!(imported["ok"], true, "{imported}");
        assert_eq!(imported["label"], "Trip");
        let listed = call(nexus_catalog_list, &json!({ "folder": store.path() }));
        assert_eq!(listed["catalogs"].as_array().unwrap().len(), 1);
    }

    #[test]
    fn a_cancel_before_the_build_starts_is_kept() {
        let drive = tempfile::tempdir().unwrap();
        let store = tempfile::tempdir().unwrap();
        let _one = ONE_AT_A_TIME.lock();
        nexus_catalog_begin();
        nexus_catalog_cancel();
        let out = call(
            nexus_catalog_build,
            &json!({ "begun": true, "root": drive.path(), "folder": store.path(), "serial": "0000-0001" }),
        );
        assert_eq!(out["ok"], false);
        assert_eq!(out["cancelled"], true, "{out}");
        assert!(catalog::list(store.path()).is_empty());
    }
}
