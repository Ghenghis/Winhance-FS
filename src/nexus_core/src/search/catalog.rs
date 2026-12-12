//! Offline drive catalogs (plan Z7, H5): the file names of a USB disk, SD card or external drive, kept after it is
//! unplugged so it stays searchable.
//!
//! Each drive has its own pair of files in a catalog folder, named after its volume serial number:
//! `<serial>.wfscat` is a name index of the drive (the format-3 index file, built like the main index: read from the
//! drive table on NTFS as Administrator, walked folder by folder otherwise, e.g. FAT32 and exFAT sticks) and
//! `<serial>.json` describes the drive (label, size, counts, when it was catalogued and last seen). The main index
//! is never touched.

use super::name_index::{BuildControl, Hit, NameIndex, Query, SortBy};
use crate::{NexusError, Result};
use once_cell::sync::Lazy;
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// Extension of a catalog's name index.
pub const INDEX_EXT: &str = "wfscat";
/// Extension of a catalog's description.
pub const META_EXT: &str = "json";

/// What is known about one catalogued drive.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct CatalogMeta {
    /// Volume serial number, e.g. `1A2B-3C4D`; names the catalog's files.
    pub serial: String,
    /// Volume label when it was last seen (may be empty).
    pub label: String,
    /// Where the drive was mounted when it was catalogued, e.g. `E:\`. Paths in the catalog start with it.
    pub root: String,
    #[serde(default)]
    pub file_system: String,
    #[serde(default)]
    pub total_bytes: u64,
    #[serde(default)]
    pub free_bytes: u64,
    pub files: u64,
    pub folders: u64,
    /// Unix seconds when the catalog was built.
    pub built: i64,
    #[serde(default)]
    pub build_ms: u64,
    /// Unix seconds when the drive was last seen connected.
    pub last_seen: i64,
    /// "mft" (drive table) or "scan" (folder walk).
    #[serde(default)]
    pub method: String,
    /// The build this description goes with (the index file holds the same id); 0 in catalogs from before it was
    /// recorded.
    #[serde(default)]
    pub build_id: u64,
}

/// A request to catalogue one drive (or, in tests, one folder).
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BuildRequest {
    /// The drive root (`E:\`) or folder to catalogue.
    pub root: String,
    /// The catalog folder.
    pub folder: String,
    /// Volume serial; read from the volume when absent.
    #[serde(default)]
    pub serial: Option<String>,
    /// Volume label; read from the volume when absent.
    #[serde(default)]
    pub label: Option<String>,
    #[serde(default)]
    pub total_bytes: Option<u64>,
    #[serde(default)]
    pub free_bytes: Option<u64>,
    #[serde(default)]
    pub file_system: Option<String>,
}

/// One search hit from a catalog.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogHit {
    #[serde(flatten)]
    pub hit: Hit,
    /// Order key: lower first; compares with the main search's keys for the same query and order.
    pub rank: u64,
    pub drive_serial: String,
    pub drive_label: String,
    /// Unix seconds when the drive was last seen connected.
    pub last_seen: i64,
    /// The root the catalog's paths start with (where the drive was when it was catalogued).
    pub catalog_root: String,
}

/// Results of a search over every catalog.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogOutcome {
    pub total: u64,
    pub ms: u64,
    pub catalogs: usize,
    pub results: Vec<CatalogHit>,
    /// Catalogs that could not be read (damaged files), by serial.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub unreadable: Vec<String>,
}

/// The file stem for a serial: letters, digits and `-` only, so a serial can never name a path outside the folder.
pub fn file_stem(serial: &str) -> Result<String> {
    let stem: String = serial
        .trim()
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '-')
        .collect::<String>()
        .to_ascii_uppercase();
    if stem.is_empty() || stem.len() > 64 {
        return Err(NexusError::Index(format!(
            "Not a volume serial number: {serial:?}"
        )));
    }
    Ok(stem)
}

/// The index and description files of a serial's catalog.
pub fn files_of(folder: &Path, serial: &str) -> Result<(PathBuf, PathBuf)> {
    let stem = file_stem(serial)?;
    Ok((
        folder.join(format!("{stem}.{INDEX_EXT}")),
        folder.join(format!("{stem}.{META_EXT}")),
    ))
}

/// Catalogues `req.root` into `req.folder`, replacing the drive's previous catalog only when the build completes and
/// the same drive is still there (a drive pulled out half way must not leave a catalog with half its files).
pub fn build(req: &BuildRequest, ctrl: &BuildControl) -> Result<CatalogMeta> {
    let start = Instant::now();
    let root = req.root.trim().to_string();
    if root.is_empty() || !Path::new(&root).is_dir() {
        return Err(NexusError::Index(format!("{root} is not connected")));
    }
    let before = volume_info(&root);
    let serial = match req.serial.as_deref().filter(|s| !s.trim().is_empty()) {
        Some(s) => {
            // The drive at the root now must be the one asked for: a drive swapped in at the same letter since
            // the caller last looked would otherwise be saved under the other drive's serial.
            if let Some(now) = before.as_ref().filter(|_| is_volume_root(&root)) {
                if file_stem(&now.serial)? != file_stem(s)? {
                    return Err(NexusError::Index(format!(
                        "{root} now holds another drive ({})",
                        now.serial
                    )));
                }
            }
            s.trim().to_string()
        }
        None => before
            .as_ref()
            .map(|v| v.serial.clone())
            .ok_or_else(|| NexusError::Index(format!("The serial number of {root} is unknown")))?,
    };
    let folder = PathBuf::from(&req.folder);
    let (index_file, meta_file) = files_of(&folder, &serial)?;

    let index = NameIndex::build(std::slice::from_ref(&root), ctrl)?;
    if ctrl.cancel.load(Ordering::Relaxed) {
        return Err(NexusError::Index("Cancelled".into()));
    }
    // Still the same drive? A drive pulled out during the walk leaves a short list without any error.
    let after = volume_info(&root);
    if !Path::new(&root).is_dir()
        || (before.is_some()
            && after.as_ref().map(|v| &v.serial) != before.as_ref().map(|v| &v.serial))
    {
        return Err(NexusError::Index(format!(
            "{root} was removed while it was catalogued"
        )));
    }

    let info = index.roots.first();
    let built_root = info.map(|r| r.path.clone()).unwrap_or(root.clone());
    let (total, free) = disk_space(&root);
    let meta = CatalogMeta {
        serial: file_stem(&serial)?,
        label: req
            .label
            .clone()
            .or_else(|| after.as_ref().map(|v| v.label.clone()))
            .unwrap_or_default(),
        root: built_root,
        file_system: req
            .file_system
            .clone()
            .or_else(|| after.as_ref().map(|v| v.file_system.clone()))
            .unwrap_or_default(),
        total_bytes: req.total_bytes.unwrap_or(total),
        free_bytes: req.free_bytes.unwrap_or(free),
        files: index.file_count(),
        folders: index.folder_count(),
        built: index.built,
        build_ms: start.elapsed().as_millis() as u64,
        last_seen: unix_now(),
        method: info.map(|r| r.method.clone()).unwrap_or_default(),
        build_id: index.build_id,
    };
    let _commit = COMMIT.lock();
    commit(&index, &index_file, &meta_file, &meta)?;
    forget_cached(&index_file);
    Ok(meta)
}

/// Saving a catalog and recording "last seen" take turns, so a touch can neither write into a build's files while
/// they are saved nor put an older description back over the one the build just wrote.
static COMMIT: Lazy<Mutex<()>> = Lazy::new(|| Mutex::new(()));

/// Saves a catalog's index and description as one pair: when either cannot be written, the previous index is put
/// back, so a search never pairs new paths with an old description.
fn commit(
    index: &NameIndex,
    index_file: &Path,
    meta_file: &Path,
    meta: &CatalogMeta,
) -> Result<()> {
    let previous = previous_of(index_file);
    // A previous index left by a save whose index could not be put back is the catalog's last good copy: put it back
    // first rather than delete it.
    if previous.is_file() && !index_file.exists() {
        fs::rename(&previous, index_file)?;
    }
    let _ = fs::remove_file(&previous);
    let had_previous = match fs::rename(index_file, &previous) {
        Ok(()) => true,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
        Err(e) => return Err(e.into()),
    };
    match index
        .save(index_file)
        .and_then(|()| write_meta(meta_file, meta))
    {
        Ok(()) => {
            let _ = fs::remove_file(&previous);
            Ok(())
        }
        Err(e) => {
            let restored = if had_previous {
                fs::rename(&previous, index_file)
            } else {
                match fs::remove_file(index_file) {
                    Err(r) if r.kind() != std::io::ErrorKind::NotFound => Err(r),
                    _ => Ok(()),
                }
            };
            match restored {
                Ok(()) => Err(e),
                // Said, not swallowed: the previous index stays as `.prev` and the next save puts it back first.
                Err(r) => Err(NexusError::Index(format!(
                    "{e}; the previous catalog could not be put back ({r}); it is kept as {}",
                    previous.display()
                ))),
            }
        }
    }
}

/// Where the previous index waits while a new one is saved.
fn previous_of(index_file: &Path) -> PathBuf {
    index_file.with_extension(format!("{INDEX_EXT}.prev"))
}

/// Every catalog in `folder`, most recently seen first. Descriptions without their index file are skipped.
pub fn list(folder: &Path) -> Vec<CatalogMeta> {
    let Ok(entries) = fs::read_dir(folder) else {
        return Vec::new();
    };
    let mut out: Vec<CatalogMeta> = entries
        .flatten()
        .map(|e| e.path())
        .filter(|p| {
            p.extension()
                .is_some_and(|x| x.eq_ignore_ascii_case(META_EXT))
                && p.with_extension(INDEX_EXT).is_file()
        })
        .filter_map(|p| read_meta(&p).ok())
        .collect();
    out.sort_by(|a, b| b.last_seen.cmp(&a.last_seen).then(a.serial.cmp(&b.serial)));
    out
}

/// Records that the drive was seen connected at `when` (and under `label`, when given).
pub fn touch(folder: &Path, serial: &str, when: i64, label: Option<&str>) -> Result<CatalogMeta> {
    let (_, meta_file) = files_of(folder, serial)?;
    let _commit = COMMIT.lock();
    let mut meta = read_meta(&meta_file)?;
    meta.last_seen = meta.last_seen.max(when);
    if let Some(label) = label {
        meta.label = label.to_string();
    }
    write_meta(&meta_file, &meta)?;
    Ok(meta)
}

/// Removes a drive's catalog (its two files in the catalog folder; nothing on the drive). Returns whether anything
/// was there.
pub fn forget(folder: &Path, serial: &str) -> Result<bool> {
    let (index_file, meta_file) = files_of(folder, serial)?;
    let _commit = COMMIT.lock();
    forget_cached(&index_file);
    let mut removed = false;
    for f in [&meta_file, &index_file] {
        match fs::remove_file(f) {
            Ok(()) => removed = true,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
        }
    }
    // The empty lock file the index save leaves next to it.
    let _ = fs::remove_file(index_file.with_extension("lock"));
    let _ = fs::remove_file(previous_of(&index_file));
    Ok(removed)
}

/// Searches every catalog in `folder` except the drives in `skip` (serials), with the main search's query syntax.
/// Never touches the drives themselves: sizes and dates are the catalogued ones.
pub fn search(
    folder: &Path,
    query: &Query,
    limit: usize,
    sort: SortBy,
    skip: &[String],
) -> CatalogOutcome {
    let start = Instant::now();
    let skip: Vec<String> = skip.iter().filter_map(|s| file_stem(s).ok()).collect();
    let metas: Vec<CatalogMeta> = list(folder)
        .into_iter()
        .filter(|m| !skip.contains(&m.serial))
        .collect();
    let limit = limit.clamp(1, 10_000);
    let mut total = 0u64;
    let mut results: Vec<CatalogHit> = Vec::new();
    let mut unreadable = Vec::new();
    for listed in &metas {
        let Ok((index_file, meta_file)) = files_of(folder, &listed.serial) else {
            continue;
        };
        let index = match cached(&index_file) {
            Ok(i) => i,
            Err(_) => {
                unreadable.push(listed.serial.clone());
                continue;
            }
        };
        // The description and the index must be of the same build: a rebuild (in this process or another) that
        // finished between reading them would pair new paths with the old root. Read the description again then;
        // still not a pair, the catalog is left out of this search.
        let fresh;
        let meta = if listed.build_id == 0 || listed.build_id == index.build_id {
            listed
        } else {
            match read_meta(&meta_file) {
                Ok(m) if m.build_id == index.build_id => {
                    fresh = m;
                    &fresh
                }
                _ => {
                    unreadable.push(listed.serial.clone());
                    continue;
                }
            }
        };
        let (outcome, keys) = index.search_ranked(query, limit, sort, true);
        total += outcome.total;
        results.extend(
            outcome
                .results
                .into_iter()
                .zip(keys)
                .map(|(hit, rank)| CatalogHit {
                    hit,
                    rank,
                    drive_serial: meta.serial.clone(),
                    drive_label: meta.label.clone(),
                    last_seen: meta.last_seen,
                    catalog_root: meta.root.clone(),
                }),
        );
    }
    // Stable: equal keys keep catalog order (most recently seen drive first).
    results.sort_by_key(|h| h.rank);
    results.truncate(limit);
    CatalogOutcome {
        total,
        ms: start.elapsed().as_millis() as u64,
        catalogs: metas.len(),
        results,
        unreadable,
    }
}

// ----- exported catalogs (plan H8) -----

/// Extension of an exported catalog: one file holding a drive's or folder's description and name index.
pub const EXPORT_EXT: &str = "wfscatalog";
const EXPORT_MAGIC: &[u8; 8] = b"WFSCATX1";
/// Largest description an exported catalog may carry.
const EXPORT_META_MAX: u32 = 1 << 20;

/// A request to export one folder or drive of a name index as a catalog file.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportRequest {
    /// The indexed folder or drive to export, e.g. `D:\` or `C:\Users\Me\Pictures`.
    pub path: String,
    /// The file to write (`.wfscatalog`).
    pub file: String,
    /// Name shown for it; the volume label, or the folder's name, when absent.
    #[serde(default)]
    pub label: Option<String>,
    /// Identity of the catalog; made from the volume serial (and the folder, for a folder) when absent.
    #[serde(default)]
    pub serial: Option<String>,
}

/// What an export wrote.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportOutcome {
    pub catalog: CatalogMeta,
    pub file: String,
    pub bytes: u64,
    /// Files and folders in it.
    pub entries: u64,
    pub ms: u64,
}

/// A short stable hash of a text (FNV-1a), to tell folder exports of one drive apart.
fn short_hash(text: &str) -> u32 {
    text.bytes().fold(0x811C_9DC5u32, |h, b| {
        (h ^ u32::from(b)).wrapping_mul(0x0100_0193)
    })
}

/// Exports `req.path` of `index` (an indexed drive or folder) as one compressed catalog file that the app's
/// "Catalogued drives" can import and the MCP server can search read-only, on this PC or another. The file is
/// written next to its final name and moved into place only when complete.
pub fn export(index: &NameIndex, req: &ExportRequest) -> Result<ExportOutcome> {
    let start = Instant::now();
    if req.file.trim().is_empty() {
        return Err(NexusError::Index("No file to export to".into()));
    }
    let sub = index.subtree(&req.path)?;
    let root = sub.roots[0].path.clone();
    let volume = volume_info(&root);
    let whole_volume = is_volume_root(&root);
    let serial = match req.serial.as_deref().filter(|s| !s.trim().is_empty()) {
        Some(s) => file_stem(s)?,
        None => {
            let base = volume
                .as_ref()
                .map_or("EXPORT".to_string(), |v| v.serial.clone());
            if whole_volume {
                file_stem(&base)?
            } else {
                file_stem(&format!("{base}-{:08X}", short_hash(&root.to_lowercase())))?
            }
        }
    };
    let label = req
        .label
        .clone()
        .filter(|l| !l.trim().is_empty())
        .or_else(|| {
            volume
                .as_ref()
                .filter(|v| whole_volume && !v.label.is_empty())
                .map(|v| v.label.clone())
        })
        .unwrap_or_else(|| {
            let trimmed = root.trim_end_matches('\\');
            trimmed
                .rsplit('\\')
                .next()
                .filter(|n| !n.is_empty())
                .unwrap_or(trimmed)
                .to_string()
        });
    let (total, free) = if whole_volume {
        disk_space(&root)
    } else {
        (0, 0)
    };
    let meta = CatalogMeta {
        serial,
        label,
        root: root.clone(),
        file_system: volume.map(|v| v.file_system).unwrap_or_default(),
        total_bytes: total,
        free_bytes: free,
        files: sub.file_count(),
        folders: sub.folder_count(),
        built: sub.built,
        build_ms: sub.build_ms,
        last_seen: if Path::new(&root).is_dir() {
            unix_now()
        } else {
            sub.built
        },
        method: sub.roots[0].method.clone(),
        build_id: sub.build_id,
    };
    let file = PathBuf::from(req.file.trim());
    if let Some(dir) = file.parent().filter(|d| !d.as_os_str().is_empty()) {
        fs::create_dir_all(dir)?;
    }
    let tmp = file.with_extension(format!("{EXPORT_EXT}.{}.tmp", std::process::id()));
    let written = (|| -> Result<()> {
        let text = serde_json::to_vec(&meta).map_err(|e| NexusError::Index(e.to_string()))?;
        let mut w = std::io::BufWriter::with_capacity(1 << 20, fs::File::create(&tmp)?);
        w.write_all(EXPORT_MAGIC)?;
        w.write_all(&(text.len() as u32).to_le_bytes())?;
        w.write_all(&text)?;
        // The index's own columns are LZ4 (fast to open); deflate on top takes another fifth off a file that is
        // copied to another PC.
        let z = flate2::write::DeflateEncoder::new(w, flate2::Compression::default());
        let mut w = sub.write_to(z)?.finish()?;
        w.flush()?;
        w.get_ref().sync_all()?;
        Ok(())
    })();
    if let Err(e) = written.and_then(|()| fs::rename(&tmp, &file).map_err(Into::into)) {
        let _ = fs::remove_file(&tmp);
        return Err(e);
    }
    Ok(ExportOutcome {
        bytes: fs::metadata(&file).map(|m| m.len()).unwrap_or(0),
        entries: sub.live_len().saturating_sub(1) as u64,
        file: file.to_string_lossy().into_owned(),
        catalog: meta,
        ms: start.elapsed().as_millis() as u64,
    })
}

/// Reads the description at the start of an exported catalog; an error when the file is not one.
fn read_export_head<R: std::io::Read>(r: &mut R) -> Result<CatalogMeta> {
    let mut magic = [0u8; 8];
    r.read_exact(&mut magic)
        .map_err(|_| NexusError::Index("Not a Winhance-FS catalog file".into()))?;
    if &magic != EXPORT_MAGIC {
        return Err(NexusError::Index("Not a Winhance-FS catalog file".into()));
    }
    let mut len = [0u8; 4];
    r.read_exact(&mut len)?;
    let len = u32::from_le_bytes(len);
    if len == 0 || len > EXPORT_META_MAX {
        return Err(NexusError::Index("The catalog file is damaged".into()));
    }
    let mut text = vec![0u8; len as usize];
    r.read_exact(&mut text)?;
    let meta: CatalogMeta = serde_json::from_slice(&text)
        .map_err(|e| NexusError::Index(format!("The catalog file is damaged ({e})")))?;
    file_stem(&meta.serial)?;
    Ok(meta)
}

/// The description of an exported catalog, without loading its index.
pub fn describe_export(file: &Path) -> Result<CatalogMeta> {
    let mut r = std::io::BufReader::new(fs::File::open(file)?);
    read_export_head(&mut r)
}

/// Loads an exported catalog: its description and its name index (checked against each other).
pub fn read_export(file: &Path) -> Result<(CatalogMeta, NameIndex)> {
    let mut r = std::io::BufReader::with_capacity(1 << 20, fs::File::open(file)?);
    let mut meta = read_export_head(&mut r)?;
    // No packed column block is over about 8 MB, whatever the file's size after deflate.
    let index = NameIndex::read_index(flate2::read::DeflateDecoder::new(r), 16 << 20).map_err(
        |e| match e {
            NexusError::Io(io) => NexusError::Index(format!("The catalog file is damaged ({io})")),
            NexusError::Index(m) if m.starts_with("Index file is damaged") => {
                NexusError::Index(m.replacen("Index file", "The catalog file", 1))
            }
            other => other,
        },
    )?;
    if index.roots.len() != 1 || (meta.build_id != 0 && meta.build_id != index.build_id) {
        return Err(NexusError::Index(
            "The catalog file is damaged (its description and its files do not match)".into(),
        ));
    }
    meta.build_id = index.build_id;
    meta.root = index.roots[0].path.clone();
    Ok((meta, index))
}

/// Imports an exported catalog into the catalog folder, where search finds it with the catalogued drives. A catalog
/// of the same drive (same serial) is replaced. The exported file is only read.
pub fn import(file: &Path, folder: &Path) -> Result<CatalogMeta> {
    let (meta, index) = read_export(file)?;
    let (index_file, meta_file) = files_of(folder, &meta.serial)?;
    let _commit = COMMIT.lock();
    commit(&index, &index_file, &meta_file, &meta)?;
    forget_cached(&index_file);
    Ok(meta)
}

type LoadedExport = (FileKey, Arc<(CatalogMeta, NameIndex)>);

/// Exported catalogs opened read-only, kept while their file is unchanged.
static OPENED: Lazy<Mutex<HashMap<PathBuf, LoadedExport>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

fn opened(file: &Path) -> Result<Arc<(CatalogMeta, NameIndex)>> {
    let m = fs::metadata(file)?;
    let key = (m.modified().ok(), m.len());
    let mut open = OPENED.lock();
    if let Some((k, loaded)) = open.get(file) {
        if *k == key {
            return Ok(loaded.clone());
        }
    }
    let loaded = Arc::new(read_export(file)?);
    // One at a time is enough for an assistant's questions; keeps memory bounded.
    open.clear();
    open.insert(file.to_path_buf(), (key, loaded.clone()));
    Ok(loaded)
}

/// Searches an exported catalog file read-only (nothing is imported or written), with the main search's query
/// syntax. Hits carry the catalog's drive like the catalogued drives' hits.
pub fn search_export(
    file: &Path,
    query: &Query,
    limit: usize,
    sort: SortBy,
) -> Result<CatalogOutcome> {
    let start = Instant::now();
    let loaded = opened(file)?;
    let (meta, index) = (&loaded.0, &loaded.1);
    let limit = limit.clamp(1, 10_000);
    let (outcome, keys) = index.search_ranked(query, limit, sort, true);
    Ok(CatalogOutcome {
        total: outcome.total,
        ms: start.elapsed().as_millis() as u64,
        catalogs: 1,
        results: outcome
            .results
            .into_iter()
            .zip(keys)
            .map(|(hit, rank)| CatalogHit {
                hit,
                rank,
                drive_serial: meta.serial.clone(),
                drive_label: meta.label.clone(),
                last_seen: meta.last_seen,
                catalog_root: meta.root.clone(),
            })
            .collect(),
        unreadable: Vec::new(),
    })
}

// ----- loaded catalogs -----

type FileKey = (Option<SystemTime>, u64);
type Loaded = HashMap<PathBuf, (FileKey, Arc<NameIndex>)>;

/// Loaded catalogs, kept while their file is unchanged (size and time), so typing a query does not reload them.
static LOADED: Lazy<Mutex<Loaded>> = Lazy::new(|| Mutex::new(HashMap::new()));

fn cached(file: &Path) -> Result<Arc<NameIndex>> {
    let meta = fs::metadata(file)?;
    let key = (meta.modified().ok(), meta.len());
    let mut loaded = LOADED.lock();
    if let Some((k, index)) = loaded.get(file) {
        if *k == key {
            return Ok(index.clone());
        }
    }
    let index = Arc::new(NameIndex::load(file)?);
    loaded.insert(file.to_path_buf(), (key, index.clone()));
    Ok(index)
}

fn forget_cached(file: &Path) {
    LOADED.lock().remove(file);
}

// ----- description files -----

fn read_meta(file: &Path) -> Result<CatalogMeta> {
    let text = fs::read_to_string(file)?;
    serde_json::from_str(&text).map_err(|e| NexusError::Index(format!("{}: {e}", file.display())))
}

/// Written to a temporary file first, then moved into place. The temporary name (`X.json.<pid>.tmp`) differs from
/// the one the index save uses (`X.<pid>.tmp`).
fn write_meta(file: &Path, meta: &CatalogMeta) -> Result<()> {
    if let Some(dir) = file.parent() {
        fs::create_dir_all(dir)?;
    }
    let tmp = file.with_extension(format!("{META_EXT}.{}.tmp", std::process::id()));
    let text = serde_json::to_string_pretty(meta).map_err(|e| NexusError::Index(e.to_string()))?;
    let written = (|| -> Result<()> {
        let mut f = fs::File::create(&tmp)?;
        f.write_all(text.as_bytes())?;
        f.sync_all()?;
        Ok(())
    })();
    if let Err(e) = written.and_then(|()| fs::rename(&tmp, file).map_err(Into::into)) {
        let _ = fs::remove_file(&tmp);
        return Err(e);
    }
    Ok(())
}

fn unix_now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

// ----- the volume -----

/// Serial number (`1A2B-3C4D`, as `vol` shows it), label and file system of the volume holding `path`.
#[derive(Debug, Clone, PartialEq)]
pub struct VolumeInfo {
    pub serial: String,
    pub label: String,
    pub file_system: String,
}

/// The root of the volume holding `path` (e.g. `E:\`), with its trailing backslash and terminating NUL.
#[cfg(windows)]
fn volume_path(path: &str) -> Option<[u16; 1024]> {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::GetVolumePathNameW;
    let wide: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
    let mut volume = [0u16; 1024];
    unsafe { GetVolumePathNameW(PCWSTR(wide.as_ptr()), &mut volume) }.ok()?;
    Some(volume)
}

/// Whether `path` is the root of a volume (`E:\`), not a folder on one.
#[cfg(windows)]
fn is_volume_root(path: &str) -> bool {
    let norm = |p: &str| p.trim().trim_end_matches('\\').to_ascii_uppercase();
    volume_path(path).is_some_and(|v| norm(&wide_str(&v)) == norm(path))
}

#[cfg(not(windows))]
fn is_volume_root(_path: &str) -> bool {
    false
}

#[cfg(windows)]
pub fn volume_info(path: &str) -> Option<VolumeInfo> {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::GetVolumeInformationW;
    let volume = volume_path(path)?;
    let mut label = [0u16; 261];
    let mut fs_name = [0u16; 64];
    let mut serial = 0u32;
    unsafe {
        GetVolumeInformationW(
            PCWSTR(volume.as_ptr()),
            Some(&mut label),
            Some(&mut serial),
            None,
            None,
            Some(&mut fs_name),
        )
    }
    .ok()?;
    Some(VolumeInfo {
        serial: format!("{:04X}-{:04X}", serial >> 16, serial & 0xFFFF),
        label: wide_str(&label),
        file_system: wide_str(&fs_name),
    })
}

#[cfg(not(windows))]
pub fn volume_info(_path: &str) -> Option<VolumeInfo> {
    None
}

#[cfg(windows)]
fn wide_str(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

/// Total and free bytes of the volume holding `path` (zeros when unknown).
#[cfg(windows)]
fn disk_space(path: &str) -> (u64, u64) {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;
    let wide: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
    let (mut free, mut total) = (0u64, 0u64);
    match unsafe {
        GetDiskFreeSpaceExW(
            PCWSTR(wide.as_ptr()),
            None,
            Some(&mut total),
            Some(&mut free),
        )
    } {
        Ok(()) => (total, free),
        Err(_) => (0, 0),
    }
}

#[cfg(not(windows))]
fn disk_space(_path: &str) -> (u64, u64) {
    (0, 0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tree() -> tempfile::TempDir {
        let dir = tempfile::tempdir().unwrap();
        let photos = dir.path().join("Photos").join("2019");
        fs::create_dir_all(&photos).unwrap();
        fs::write(photos.join("beach.jpg"), vec![0u8; 3000]).unwrap();
        fs::write(photos.join("beach-sunset.jpg"), vec![0u8; 500]).unwrap();
        fs::write(dir.path().join("taxes 2024.pdf"), b"pdf").unwrap();
        dir
    }

    fn request(root: &Path, folder: &Path, serial: &str, label: &str) -> BuildRequest {
        BuildRequest {
            root: root.to_string_lossy().into_owned(),
            folder: folder.to_string_lossy().into_owned(),
            serial: Some(serial.into()),
            label: Some(label.into()),
            total_bytes: Some(64_000_000_000),
            ..Default::default()
        }
    }

    #[test]
    fn a_folder_is_catalogued_and_found_after_it_is_gone() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        let meta = build(
            &request(drive.path(), store.path(), "1a2b-3c4d", "Backup-2"),
            &BuildControl::default(),
        )
        .unwrap();
        assert_eq!(meta.serial, "1A2B-3C4D");
        assert_eq!(meta.label, "Backup-2");
        assert_eq!(meta.files, 3);
        assert_eq!(meta.folders, 2);
        assert_eq!(meta.total_bytes, 64_000_000_000);
        assert!(meta.last_seen > 0);
        assert!(store.path().join("1A2B-3C4D.wfscat").is_file());
        assert!(store.path().join("1A2B-3C4D.json").is_file());
        assert_eq!(list(store.path()), vec![meta.clone()]);

        // The drive is unplugged: its files are gone, the catalog still finds them, with stored sizes.
        let root = drive.path().to_path_buf();
        drop(drive);
        assert!(!root.exists());
        let found = search(
            store.path(),
            &Query::parse("beach"),
            50,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(found.total, 2);
        assert_eq!(found.catalogs, 1);
        let first = &found.results[0];
        assert_eq!(first.hit.name, "beach.jpg"); // exact stem match ranks first
        assert_eq!(first.hit.size, 3000);
        assert!(
            !first.hit.missing,
            "a catalog hit is not 'deleted', its drive is away"
        );
        assert_eq!(first.drive_label, "Backup-2");
        assert_eq!(first.drive_serial, "1A2B-3C4D");
        assert_eq!(first.last_seen, meta.last_seen);
        assert!(first.hit.path.starts_with(&first.catalog_root));
        assert!(first.hit.path.ends_with(r"Photos\2019\beach.jpg"));

        // Same query syntax as the main search.
        let pdf = search(
            store.path(),
            &Query::parse("ext:pdf"),
            50,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(pdf.results.len(), 1);
        assert_eq!(pdf.results[0].hit.name, "taxes 2024.pdf");
        let big = search(
            store.path(),
            &Query::parse("size:>1kb"),
            50,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(big.results.iter().filter(|h| !h.hit.is_dir).count(), 1);
        let largest = search(store.path(), &Query::parse("file:"), 1, SortBy::Size, &[]);
        assert_eq!(largest.results[0].hit.name, "beach.jpg");
    }

    #[test]
    fn several_catalogs_merge_by_rank_and_skip_drives_asked_to() {
        let a = tree();
        let b = tempfile::tempdir().unwrap();
        fs::write(b.path().join("beach.jpg"), b"x").unwrap();
        fs::write(b.path().join("old beach photos.zip"), b"x").unwrap();
        let store = tempfile::tempdir().unwrap();
        let ctrl = BuildControl::default();
        build(
            &request(a.path(), store.path(), "AAAA-0001", "Stick"),
            &ctrl,
        )
        .unwrap();
        build(&request(b.path(), store.path(), "BBBB-0002", "Card"), &ctrl).unwrap();
        assert_eq!(list(store.path()).len(), 2);

        let found = search(
            store.path(),
            &Query::parse("beach"),
            50,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(found.total, 4);
        let ranks: Vec<u64> = found.results.iter().map(|h| h.rank).collect();
        let mut sorted = ranks.clone();
        sorted.sort();
        assert_eq!(ranks, sorted, "merged by rank");
        // Both exact matches come before the partial ones, whichever drive they are on.
        assert_eq!(found.results[0].hit.name, "beach.jpg");
        assert_eq!(found.results[1].hit.name, "beach.jpg");
        assert_eq!(found.results[3].hit.name, "old beach photos.zip");

        let limited = search(
            store.path(),
            &Query::parse("beach"),
            1,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(limited.results.len(), 1);
        assert_eq!(limited.total, 4);

        let skipped = search(
            store.path(),
            &Query::parse("beach"),
            50,
            SortBy::Relevance,
            &["bbbb-0002".into()],
        );
        assert_eq!(skipped.total, 2);
        assert!(skipped.results.iter().all(|h| h.drive_label == "Stick"));
    }

    #[test]
    fn a_rebuild_replaces_and_forget_removes_only_the_catalog() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        let ctrl = BuildControl::default();
        let req = request(drive.path(), store.path(), "CAFE-0001", "Old");
        build(&req, &ctrl).unwrap();
        assert_eq!(
            search(
                store.path(),
                &Query::parse("newfile"),
                10,
                SortBy::Relevance,
                &[]
            )
            .total,
            0
        );

        fs::write(drive.path().join("newfile.txt"), b"n").unwrap();
        let again = build(
            &request(drive.path(), store.path(), "CAFE-0001", "New"),
            &ctrl,
        )
        .unwrap();
        assert_eq!(again.files, 4);
        assert_eq!(list(store.path()).len(), 1);
        let found = search(
            store.path(),
            &Query::parse("newfile"),
            10,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(
            found.total, 1,
            "the loaded copy was replaced by the new build"
        );
        assert_eq!(found.results[0].drive_label, "New");

        let later = again.last_seen + 3600;
        let touched = touch(store.path(), "cafe-0001", later, Some("Renamed")).unwrap();
        assert_eq!(touched.last_seen, later);
        assert_eq!(list(store.path())[0].label, "Renamed");
        // last seen never goes back
        assert_eq!(
            touch(store.path(), "CAFE-0001", 5, None).unwrap().last_seen,
            later
        );

        assert!(forget(store.path(), "CAFE-0001").unwrap());
        assert!(list(store.path()).is_empty());
        assert_eq!(
            fs::read_dir(store.path()).unwrap().count(),
            0,
            "no file of the catalog is left"
        );
        assert_eq!(
            search(
                store.path(),
                &Query::parse("newfile"),
                10,
                SortBy::Relevance,
                &[]
            )
            .total,
            0
        );
        assert!(!forget(store.path(), "CAFE-0001").unwrap());
        // the drive's own files are untouched
        assert!(drive.path().join("newfile.txt").is_file());
    }

    #[test]
    fn a_cancelled_or_failed_build_keeps_the_previous_catalog() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        let req = request(drive.path(), store.path(), "D00D-0001", "Disk");
        build(&req, &BuildControl::default()).unwrap();

        let cancelled = BuildControl::default();
        cancelled.cancel.store(true, Ordering::Relaxed);
        fs::write(drive.path().join("extra.txt"), b"e").unwrap();
        assert!(build(&req, &cancelled).is_err());
        assert_eq!(list(store.path())[0].files, 3);

        let gone = request(
            &drive.path().join("not-there"),
            store.path(),
            "D00D-0001",
            "Disk",
        );
        assert!(build(&gone, &BuildControl::default()).is_err());
        assert_eq!(list(store.path())[0].files, 3);
    }

    #[cfg(windows)]
    #[test]
    fn a_description_that_cannot_be_written_keeps_the_previous_pair() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        let req = request(drive.path(), store.path(), "FEED-0001", "Disk");
        build(&req, &BuildControl::default()).unwrap();
        let meta_file = store.path().join("FEED-0001.json");
        let before = fs::read(store.path().join("FEED-0001.wfscat")).unwrap();

        // The description cannot be replaced (read-only): the new index must not stay without it.
        fs::write(drive.path().join("newfile.txt"), b"n").unwrap();
        let mut perms = fs::metadata(&meta_file).unwrap().permissions();
        perms.set_readonly(true);
        fs::set_permissions(&meta_file, perms.clone()).unwrap();
        let failed = build(&req, &BuildControl::default());
        // On Windows this only clears the read-only attribute the test set (not a world-writable Unix mode).
        #[allow(clippy::permissions_set_readonly_false)]
        perms.set_readonly(false);
        fs::set_permissions(&meta_file, perms).unwrap();

        assert!(failed.is_err());
        assert_eq!(
            fs::read(store.path().join("FEED-0001.wfscat")).unwrap(),
            before,
            "the previous index is back"
        );
        assert_eq!(list(store.path())[0].files, 3);
        let found = search(
            store.path(),
            &Query::parse("newfile"),
            10,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(found.total, 0);
        assert!(!store.path().join("FEED-0001.wfscat.prev").exists());
    }

    #[test]
    fn a_description_of_another_build_is_never_paired_with_the_index() {
        let first = tree();
        let store = tempfile::tempdir().unwrap();
        build(
            &request(first.path(), store.path(), "PAIR-0001", "Disk"),
            &BuildControl::default(),
        )
        .unwrap();
        let meta_file = store.path().join("PAIR-0001.json");
        let old_meta = fs::read(&meta_file).unwrap();

        // The same drive catalogued again from another place; a reader still holds the old description.
        let second = tempfile::tempdir().unwrap();
        fs::write(second.path().join("beach.jpg"), b"b").unwrap();
        build(
            &request(second.path(), store.path(), "PAIR-0001", "Disk"),
            &BuildControl::default(),
        )
        .unwrap();
        fs::write(&meta_file, old_meta).unwrap();

        let found = search(
            store.path(),
            &Query::parse("beach"),
            10,
            SortBy::Relevance,
            &[],
        );
        assert!(found.results.is_empty(), "new paths with the old root");
        assert_eq!(found.unreadable, vec!["PAIR-0001".to_string()]);
    }

    #[cfg(windows)]
    #[test]
    fn a_previous_index_left_by_a_failed_restore_is_put_back_not_deleted() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        let req = request(drive.path(), store.path(), "BACC-0001", "Disk");
        build(&req, &BuildControl::default()).unwrap();
        let index_file = store.path().join("BACC-0001.wfscat");
        let good = fs::read(&index_file).unwrap();
        // What a save whose index could not be put back leaves: only the previous index, under its waiting name.
        fs::rename(&index_file, store.path().join("BACC-0001.wfscat.prev")).unwrap();

        // The next save fails too (the description cannot be replaced).
        fs::write(drive.path().join("newfile.txt"), b"n").unwrap();
        let meta_file = store.path().join("BACC-0001.json");
        let mut perms = fs::metadata(&meta_file).unwrap().permissions();
        perms.set_readonly(true);
        fs::set_permissions(&meta_file, perms.clone()).unwrap();
        let failed = build(&req, &BuildControl::default());
        #[allow(clippy::permissions_set_readonly_false)]
        perms.set_readonly(false);
        fs::set_permissions(&meta_file, perms).unwrap();

        assert!(failed.is_err());
        assert_eq!(
            fs::read(&index_file).unwrap(),
            good,
            "the last good index is back"
        );
    }

    #[test]
    fn a_touch_does_not_write_to_the_index_saves_temporary_file() {
        let drive = tree();
        let store = tempfile::tempdir().unwrap();
        build(
            &request(drive.path(), store.path(), "BEEF-0001", "Disk"),
            &BuildControl::default(),
        )
        .unwrap();
        // The index save of the same catalog holds `BEEF-0001.<pid>.tmp` while it writes.
        let busy = store
            .path()
            .join(format!("BEEF-0001.{}.tmp", std::process::id()));
        fs::create_dir(&busy).unwrap();
        let touched = touch(store.path(), "BEEF-0001", unix_now() + 60, None).unwrap();
        assert_eq!(list(store.path())[0].last_seen, touched.last_seen);
        assert!(busy.is_dir(), "the index save's file is left alone");
    }

    #[cfg(windows)]
    #[test]
    fn a_drive_root_holding_another_drive_is_not_saved_under_the_serial_asked_for() {
        let windows = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".into()) + "\\";
        let real = volume_info(&windows).expect("volume information").serial;
        let other = if real == "0000-0001" {
            "0000-0002"
        } else {
            "0000-0001"
        };
        let store = tempfile::tempdir().unwrap();
        // Cancelled up front: nothing is walked even if the check let it through.
        let ctrl = BuildControl::default();
        ctrl.cancel.store(true, Ordering::Relaxed);
        let err = build(
            &request(Path::new(&windows), store.path(), other, "X"),
            &ctrl,
        )
        .unwrap_err()
        .to_string();
        assert!(err.contains("another drive"), "{err}");
        assert!(list(store.path()).is_empty());
    }

    #[test]
    fn serials_cannot_name_other_paths() {
        assert_eq!(file_stem(r"..\..\evil").unwrap(), "EVIL");
        assert!(file_stem("  ").is_err());
        assert!(file_stem(r"\/:.").is_err());
        let store = tempfile::tempdir().unwrap();
        assert!(forget(store.path(), "").is_err());
    }

    #[cfg(windows)]
    #[test]
    fn the_system_volume_has_a_serial() {
        let windows = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".into()) + "\\";
        let v = volume_info(&windows).expect("volume information");
        assert_eq!(v.serial.len(), 9);
        assert_eq!(&v.serial[4..5], "-");
        assert!(!v.file_system.is_empty());
    }

    fn indexed(root: &Path) -> NameIndex {
        NameIndex::build(
            &[root.to_string_lossy().into_owned()],
            &BuildControl::default(),
        )
        .unwrap()
    }

    #[test]
    fn an_exported_catalog_opens_read_only_and_imports_after_the_files_are_gone() {
        let drive = tree();
        let out = tempfile::tempdir().unwrap();
        let store = tempfile::tempdir().unwrap();
        let index = indexed(drive.path());
        let file = out.path().join("photos.wfscatalog");
        let done = export(
            &index,
            &ExportRequest {
                path: drive.path().to_string_lossy().into_owned(),
                file: file.to_string_lossy().into_owned(),
                label: Some("Old laptop".into()),
                serial: None,
            },
        )
        .unwrap();
        assert_eq!(done.catalog.files, 3);
        assert_eq!(done.catalog.folders, 2);
        assert_eq!(done.entries, 5);
        assert_eq!(done.catalog.label, "Old laptop");
        assert!(done.bytes > 0 && done.bytes == fs::metadata(&file).unwrap().len());
        // A folder export has its own identity, so it does not replace the drive's catalog.
        assert!(done.catalog.serial.len() > 9, "{}", done.catalog.serial);
        assert!(file_stem(&done.catalog.serial).is_ok());
        let root = drive.path().to_path_buf();
        drop(drive);
        assert!(!root.exists());

        // Read-only: searched in place, nothing written next to it.
        assert_eq!(describe_export(&file).unwrap(), done.catalog);
        let found = search_export(&file, &Query::parse("beach"), 10, SortBy::Relevance).unwrap();
        assert_eq!(found.total, 2);
        assert_eq!(found.results[0].hit.name, "beach.jpg");
        assert_eq!(found.results[0].hit.size, 3000);
        assert_eq!(found.results[0].drive_label, "Old laptop");
        assert!(found.results[0]
            .hit
            .path
            .ends_with(r"Photos\2019\beach.jpg"));
        assert_eq!(fs::read_dir(out.path()).unwrap().count(), 1);

        // Imported: found with the catalogued drives.
        let meta = import(&file, store.path()).unwrap();
        assert_eq!(meta.serial, done.catalog.serial);
        assert_eq!(list(store.path()), vec![meta.clone()]);
        let found = search(
            store.path(),
            &Query::parse("ext:pdf"),
            10,
            SortBy::Relevance,
            &[],
        );
        assert_eq!(found.total, 1);
        assert_eq!(found.results[0].hit.name, "taxes 2024.pdf");
        assert_eq!(found.results[0].drive_label, "Old laptop");
        assert!(file.is_file(), "the exported file is only read");
    }

    #[test]
    fn a_folder_of_the_index_exports_alone_and_damaged_files_are_refused() {
        let drive = tree();
        let out = tempfile::tempdir().unwrap();
        let index = indexed(drive.path());
        let photos = drive.path().join("Photos");
        let file = out.path().join("p.wfscatalog");
        let done = export(
            &index,
            &ExportRequest {
                path: photos.to_string_lossy().into_owned(),
                file: file.to_string_lossy().into_owned(),
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(done.catalog.files, 2);
        assert_eq!(done.catalog.label, "Photos");
        assert_eq!(done.catalog.root, photos.to_string_lossy());
        assert_eq!(
            search_export(&file, &Query::parse("taxes"), 10, SortBy::Relevance)
                .unwrap()
                .total,
            0
        );

        // Cut short, or not a catalog at all: a clear error, nothing imported.
        let bytes = fs::read(&file).unwrap();
        let cut = out.path().join("cut.wfscatalog");
        fs::write(&cut, &bytes[..bytes.len() - 40]).unwrap();
        let store = tempfile::tempdir().unwrap();
        let err = import(&cut, store.path()).unwrap_err().to_string();
        assert!(err.contains("damaged"), "{err}");
        let other = out.path().join("notes.wfscatalog");
        fs::write(&other, b"hello, not a catalog").unwrap();
        assert!(describe_export(&other)
            .unwrap_err()
            .to_string()
            .contains("Not a Winhance-FS catalog"));
        assert!(list(store.path()).is_empty());
        assert!(export(
            &index,
            &ExportRequest {
                path: r"Z:\not\indexed".into(),
                file: out
                    .path()
                    .join("x.wfscatalog")
                    .to_string_lossy()
                    .into_owned(),
                ..Default::default()
            }
        )
        .is_err());
        assert!(!out.path().join("x.wfscatalog").exists());
    }

    /// Plan H8: "a 6M-file catalog exports under 100 MB", 16.7 bytes per entry. Checked on a million made-up
    /// entries with names, folders, sizes and dates scattered like a real drive's (run with
    /// `cargo test --release -- --nocapture large` to see the numbers).
    #[test]
    fn a_large_catalog_exports_small_and_searches_after_import() {
        let entries = 1_000_000;
        let index = super::super::name_index::synthetic(r"Q:\", entries, 42);
        let out = tempfile::tempdir().unwrap();
        let file = out.path().join("big.wfscatalog");
        let done = export(
            &index,
            &ExportRequest {
                path: r"Q:\".into(),
                file: file.to_string_lossy().into_owned(),
                serial: Some("B16-0001".into()),
                label: Some("Big".into()),
            },
        )
        .unwrap();
        let per_entry = done.bytes as f64 / done.entries as f64;
        println!(
            "export: {} entries, {:.1} MB, {per_entry:.2} bytes per entry, {} ms",
            done.entries,
            done.bytes as f64 / 1e6,
            done.ms
        );
        assert_eq!(done.entries, (entries + entries / 10) as u64);
        assert!(per_entry < 15.0, "{per_entry:.2} bytes per entry");
        // The plan's 6 million files (and their folders) stay under 100 MB at this rate.
        assert!(per_entry * 6_600_000.0 < 100e6);

        // The compact CSV of the same drive, gzipped as the app offers it: streamed, a line per file.
        let mut gz = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        let rows = index
            .write_csv(
                None,
                false,
                &mut gz,
                &Default::default(),
                &Default::default(),
            )
            .unwrap();
        let csv = gz.finish().unwrap().len() as f64;
        println!(
            "csv.gz: {rows} files, {:.1} MB, {:.2} bytes per file",
            csv / 1e6,
            csv / rows as f64
        );
        assert_eq!(rows, entries as u64);
        assert!(csv / (rows as f64) < 30.0);

        let store = tempfile::tempdir().unwrap();
        let meta = import(&file, store.path()).unwrap();
        assert_eq!(meta.files, entries as u64);
        for q in [
            "img_004",
            "ext:heic",
            "report final",
            "size:>64mb",
            "kind:video dm:2015",
        ] {
            let query = Query::parse(q);
            let want = index.search(&query, 5).total;
            let got = search(store.path(), &query, 5, SortBy::Relevance, &[]);
            assert!(want > 0, "{q}");
            assert_eq!(got.total, want, "{q}");
        }
    }
}
