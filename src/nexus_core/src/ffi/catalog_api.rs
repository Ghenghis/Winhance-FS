//! JSON-over-FFI API for offline drive catalogs (plan Z7, H5); see [`crate::search::catalog`].
//!
//! Same conventions as `search_api`: UTF-8 JSON in and out, replies released with `nexus_free_string`, panics become
//! `{"ok":false,...}`. A catalog build has its own cancel control and never touches the main index.

use super::search_api::{failure, guarded, input, read_json, reply};
use crate::search::catalog::{self, BuildRequest};
use crate::search::name_index::{BuildControl, Query, SortBy};
use once_cell::sync::Lazy;
use parking_lot::RwLock;
use serde::Deserialize;
use serde_json::{json, Value};
use std::os::raw::c_char;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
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
