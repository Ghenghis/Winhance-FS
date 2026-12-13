//! JSON-over-FFI API of search by meaning (plan D11), beside the content index API in `search_api`.
//!
//! The app passes the folder of the model it downloaded when the user asked (`modelDir`); the engine never
//! downloads anything. Vectors are kept beside the content index (`content-index.vec`).

use super::search_api::{content_index, failure, guarded, input, read_json, reply};
use crate::search::semantic::{self, MeaningQuery, MiniLm, UpdateControl, VectorIndex};
use once_cell::sync::Lazy;
use parking_lot::{Mutex, RwLock};
use serde::Deserialize;
use serde_json::json;
use std::os::raw::c_char;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::SystemTime;

/// The loaded model and the folder it came from; loaded at the first update or search, dropped by
/// `nexus_semantic_unload` (the app calls it before removing the model).
type ModelCache = Option<(PathBuf, Arc<MiniLm>)>;
static MODEL: Lazy<Mutex<ModelCache>> = Lazy::new(|| Mutex::new(None));

type VectorCache = Option<(PathBuf, (Option<SystemTime>, u64), Arc<VectorIndex>)>;
static VECTORS: Lazy<Mutex<VectorCache>> = Lazy::new(|| Mutex::new(None));

static CONTROL: Lazy<RwLock<Arc<UpdateControl>>> =
    Lazy::new(|| RwLock::new(Arc::new(UpdateControl::default())));
static UPDATING: AtomicBool = AtomicBool::new(false);

fn model(dir: &Path) -> Result<Arc<MiniLm>, String> {
    let mut cache = MODEL.lock();
    if let Some((d, m)) = cache.as_ref() {
        if d == dir {
            return Ok(m.clone());
        }
    }
    let m = Arc::new(MiniLm::load(dir)?);
    *cache = Some((dir.to_path_buf(), m.clone()));
    Ok(m)
}

fn file_key(file: &Path) -> Option<(Option<SystemTime>, u64)> {
    std::fs::metadata(file)
        .ok()
        .map(|m| (m.modified().ok(), m.len()))
}

/// The vectors in `file`, kept while the file is unchanged; None when there is no file yet.
fn vectors(file: &Path) -> Result<Option<Arc<VectorIndex>>, String> {
    let Some(key) = file_key(file) else {
        return Ok(None);
    };
    let mut cache = VECTORS.lock();
    if let Some((p, k, v)) = cache.as_ref() {
        if p == file && *k == key {
            return Ok(Some(v.clone()));
        }
    }
    let v = Arc::new(VectorIndex::load(file)?);
    *cache = Some((file.to_path_buf(), key, v.clone()));
    Ok(Some(v))
}

fn model_ready(dir: &Path) -> bool {
    dir.join(semantic::MODEL_FILE).is_file() && dir.join(semantic::VOCAB_FILE).is_file()
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UpdateRequest {
    #[serde(default)]
    begun: bool,
    index_file: String,
    model_dir: String,
    /// Threads to embed on (default: a quarter of the CPU's, at least one), so the PC stays responsive.
    #[serde(default)]
    threads: usize,
}

/// Brings the vectors up to date with the content index: new and changed files are embedded, unchanged ones kept,
/// removed ones dropped. Stopped with `nexus_semantic_cancel`, it saves what it did and replies `"cancelled":true`.
/// Request: `{"indexFile":"...\\content-index.bin","modelDir":"...\\models\\all-MiniLM-L6-v2","threads":2,
/// "begun":true}`. Reply: `{"ok":true,"files":n,"embedded":n,"reused":n,"removed":n,"left":n,"cancelled":false,
/// "seconds":1.5}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_semantic_update(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    if UPDATING.swap(true, Ordering::SeqCst) {
        return reply(failure("Search by meaning is already being updated"));
    }
    let result = guarded(move || {
        let req: UpdateRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let ctrl = if req.begun {
            CONTROL.read().clone()
        } else {
            let fresh = Arc::new(UpdateControl::default());
            *CONTROL.write() = fresh.clone();
            fresh
        };
        if ctrl.cancel.load(Ordering::Relaxed) {
            return json!({"ok": false, "cancelled": true, "error": "cancelled"});
        }
        let dir = PathBuf::from(&req.model_dir);
        if !model_ready(&dir) {
            return json!({"ok": false, "noModel": true, "error": "The search-by-meaning model is not on this PC"});
        }
        let index_file = PathBuf::from(&req.index_file);
        let content = match content_index(&index_file) {
            Ok(Some(c)) => c,
            Ok(None) => {
                return json!({"ok": false, "noIndex": true, "error": "There is no content index yet"})
            }
            Err(e) => return failure(e),
        };
        let m = match model(&dir) {
            Ok(m) => m,
            Err(e) => {
                return failure(format!(
                    "The search-by-meaning model could not be loaded: {e}"
                ))
            }
        };
        let file = semantic::vector_file(&index_file);
        // Damaged or from another version: made again from the start.
        let previous = vectors(&file).ok().flatten();
        let threads = if req.threads > 0 {
            req.threads
        } else {
            (num_cpus::get() / 4).max(1)
        };
        let (index, report) = semantic::update(
            &content,
            previous.as_deref(),
            m.as_ref(),
            &ctrl,
            threads,
            |so_far| {
                let _ = so_far.save(&file);
            },
        );
        if let Err(e) = index.save(&file) {
            return failure(e);
        }
        if let Some(key) = file_key(&file) {
            *VECTORS.lock() = Some((file, key, Arc::new(index)));
        }
        let mut v = serde_json::to_value(&report).unwrap_or_else(|_| json!({}));
        v["ok"] = json!(!report.cancelled);
        if report.cancelled {
            v["error"] = json!("cancelled");
        }
        v
    });
    UPDATING.store(false, Ordering::SeqCst);
    result
}

/// Progress of a running update: `{"ok":true,"updating":bool,"total":n,"done":n}`.
#[no_mangle]
pub extern "C" fn nexus_semantic_progress() -> *mut c_char {
    let c = CONTROL.read().clone();
    reply(json!({
        "ok": true,
        "updating": UPDATING.load(Ordering::Relaxed),
        "total": c.total.load(Ordering::Relaxed),
        "done": c.done.load(Ordering::Relaxed),
    }))
}

/// Stops a running update; what it did is saved.
#[no_mangle]
pub extern "C" fn nexus_semantic_cancel() {
    CONTROL.read().cancel.store(true, Ordering::Relaxed);
}

/// Installs a fresh stop control unless an update is running (as `nexus_content_begin`).
#[no_mangle]
pub extern "C" fn nexus_semantic_begin() {
    if !UPDATING.load(Ordering::SeqCst) {
        *CONTROL.write() = Arc::new(UpdateControl::default());
    }
}

/// Drops the loaded model and vectors (before the app removes the model, so no file is held).
#[no_mangle]
pub extern "C" fn nexus_semantic_unload() {
    *MODEL.lock() = None;
    *VECTORS.lock() = None;
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SearchRequest {
    index_file: String,
    model_dir: String,
    #[serde(flatten)]
    query: MeaningQuery,
}

/// Files whose meaning is close to the query, best first.
/// Request: `{"indexFile":..,"modelDir":..,"query":"rental contract","kinds":[],"folder":null,"limit":50,
/// "minScore":0.3}`. Reply: `{"ok":true,"hits":[{"path","name","size","modified","kind","score","snippet"}],
/// "total":n,"files":n}` (`files`: files with vectors).
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_semantic_search(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: SearchRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let dir = PathBuf::from(&req.model_dir);
        if !model_ready(&dir) {
            return json!({"ok": false, "noModel": true, "error": "The search-by-meaning model is not on this PC"});
        }
        let index_file = PathBuf::from(&req.index_file);
        let content = match content_index(&index_file) {
            Ok(Some(c)) => c,
            Ok(None) => {
                return json!({"ok": false, "noIndex": true, "error": "There is no content index yet"})
            }
            Err(e) => return failure(e),
        };
        let vectors = match vectors(&semantic::vector_file(&index_file)) {
            Ok(Some(v)) => v,
            Ok(None) => {
                return json!({"ok": true, "hits": [], "total": 0, "files": 0, "noVectors": true})
            }
            Err(e) => return failure(e),
        };
        if vectors.model != semantic::MODEL_ID {
            return json!({"ok": true, "hits": [], "total": 0, "files": 0, "noVectors": true});
        }
        let query = req.query.query.trim();
        if query.is_empty() {
            return json!({"ok": true, "hits": [], "total": 0, "files": vectors.docs.len()});
        }
        let m = match model(&dir) {
            Ok(m) => m,
            Err(e) => {
                return failure(format!(
                    "The search-by-meaning model could not be loaded: {e}"
                ))
            }
        };
        let qv = m.embed_text(query);
        let (hits, total) = semantic::search(&vectors, &content, &qv, &req.query);
        json!({"ok": true, "hits": hits, "total": total, "files": vectors.docs.len()})
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StatusRequest {
    index_file: String,
    model_dir: String,
}

/// What search by meaning has: `{"ok":true,"modelReady":bool,"files":n (with vectors),"pieces":n,"bytes":n,
/// "built":unix,"indexFiles":n (in the content index),"updating":bool,"error":..}`.
///
/// # Safety
/// `request` must be a valid NUL-terminated UTF-8 string or null.
#[no_mangle]
pub unsafe extern "C" fn nexus_semantic_status(request: *const c_char) -> *mut c_char {
    let text = match input(request) {
        Ok(t) => t.to_owned(),
        Err(e) => return reply(e),
    };
    guarded(move || {
        let req: StatusRequest = match read_json(&text) {
            Ok(r) => r,
            Err(e) => return e,
        };
        let index_file = PathBuf::from(&req.index_file);
        let file = semantic::vector_file(&index_file);
        let index_files = content_index(&index_file)
            .ok()
            .flatten()
            .map_or(0, |c| c.docs.len());
        let mut v = json!({
            "ok": true,
            "modelReady": model_ready(Path::new(&req.model_dir)),
            "updating": UPDATING.load(Ordering::Relaxed),
            "indexFiles": index_files,
            "files": 0,
            "pieces": 0,
            "bytes": std::fs::metadata(&file).map_or(0, |m| m.len()),
            "built": 0,
        });
        match vectors(&file) {
            Ok(Some(vec)) if vec.model == semantic::MODEL_ID => {
                v["files"] = json!(vec.docs.len());
                v["pieces"] = json!(vec.pieces());
                v["built"] = json!(vec.built);
            }
            Ok(_) => {}
            Err(e) => v["error"] = json!(e),
        }
        v
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::{CStr, CString};

    fn call(
        f: unsafe extern "C" fn(*const c_char) -> *mut c_char,
        req: serde_json::Value,
    ) -> serde_json::Value {
        let c = CString::new(req.to_string()).unwrap();
        let out = unsafe { f(c.as_ptr()) };
        let v = serde_json::from_str(unsafe { CStr::from_ptr(out) }.to_str().unwrap()).unwrap();
        crate::ffi::nexus_free_string(out);
        v
    }

    #[test]
    fn without_a_model_nothing_is_embedded_or_found_and_the_reply_says_why() {
        let dir = tempfile::tempdir().unwrap();
        let index = dir.path().join("content-index.bin");
        let models = dir.path().join("models");
        let up = call(
            nexus_semantic_update,
            json!({"indexFile": index, "modelDir": models}),
        );
        assert_eq!(up["ok"], false);
        assert_eq!(up["noModel"], true, "{up}");
        let s = call(
            nexus_semantic_search,
            json!({"indexFile": index, "modelDir": models, "query": "rental contract"}),
        );
        assert_eq!(s["noModel"], true, "{s}");
        let st = call(
            nexus_semantic_status,
            json!({"indexFile": index, "modelDir": models}),
        );
        assert_eq!(
            (
                st["ok"].as_bool(),
                st["modelReady"].as_bool(),
                st["files"].as_u64()
            ),
            (Some(true), Some(false), Some(0))
        );
        assert!(!semantic::vector_file(&index).exists());
    }
}
