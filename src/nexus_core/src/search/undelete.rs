//! Deleted files that the Master File Table still describes.
//!
//! When NTFS deletes a file it clears the record's in-use flag and frees its clusters, but the record keeps the
//! name, parent folder, size, times and cluster list until the record is reused. `scan` lists those records with an
//! honest verdict: whether any of the file's clusters now belong to something else (from the volume `$Bitmap`).
//! `recover` re-reads the record, checks it still describes the same file, and copies its clusters to a folder on a
//! different volume (never the same one: writing there could overwrite the very clusters being recovered).
//!
//! Read-only on the source volume. Needs Administrator rights.

use super::activity::is_noise;
use super::mft_raw::{decode_runs_sparse, filetime_to_unix, u16_at, u32_at, u64_at, MASK};
use super::name_index::BuildControl;
use super::usn::UsnChange;
use crate::{NexusError, Result};
use serde::Serialize;
use std::collections::HashMap;
use std::io::Write;

/// The root folder's record (NTFS record 5); the FAT32 and exFAT scans give their root folder the same number.
pub(crate) const ROOT_RECORD: u64 = 5;
const MAX_DEPTH: usize = 512;

/// What a deleted record holds of the file's data.
#[derive(Debug, Clone, PartialEq)]
pub enum Content {
    /// Small file stored inside the record itself.
    Resident(Vec<u8>),
    /// Cluster list (`None` = sparse run), the file's real size in bytes, and its valid data length: bytes at or
    /// after `valid` were never written and read as zeros (the clusters there can hold older data).
    Runs {
        runs: Vec<(Option<u64>, u64)>,
        size: u64,
        valid: u64,
    },
    /// Data that cannot be recovered from this record, with the reason.
    Unsupported(&'static str),
}

/// A record that is not in use.
#[derive(Debug, Clone, PartialEq)]
pub struct DeletedRecord {
    /// Sequence number now in the record header (NTFS increments it when the record is freed).
    pub seq: u16,
    pub is_dir: bool,
    pub name: String,
    pub parent: u64,
    pub parent_seq: u16,
    pub attrs: u32,
    pub modified: i64,
    pub content: Content,
}

impl DeletedRecord {
    pub fn size(&self) -> u64 {
        match &self.content {
            Content::Resident(d) => d.len() as u64,
            Content::Runs { size, .. } => *size,
            Content::Unsupported(_) => 0,
        }
    }
}

/// Parses a record (fixups applied) that is NOT in use. None for in-use records, extension records and records
/// without a usable name.
pub fn parse_deleted(rec: &[u8]) -> Option<DeletedRecord> {
    let flags = u16_at(rec, 0x16)?;
    if flags & 0x01 != 0 || u64_at(rec, 0x20)? & MASK != 0 {
        return None;
    }
    let seq = u16_at(rec, 0x10)?;
    let mut names: Vec<(u8, u64, String)> = Vec::new();
    let mut info = (0u32, i64::MIN);
    let mut has_list = false;
    let mut content: Option<Content> = None;
    let mut off = u16_at(rec, 0x14)? as usize;
    let used = (u32_at(rec, 0x18)? as usize).min(rec.len());
    while off + 16 <= used {
        let kind = u32_at(rec, off)?;
        if kind == 0xFFFF_FFFF {
            break;
        }
        let len = u32_at(rec, off + 4)? as usize;
        if len < 16 || off + len > used {
            break;
        }
        let attr = &rec[off..off + len];
        let non_resident = attr[8] != 0;
        let unnamed = attr[9] == 0;
        if kind == 0x20 {
            has_list = true;
        }
        if !non_resident {
            let content_len = u32_at(attr, 0x10)? as usize;
            let content_off = u16_at(attr, 0x14)? as usize;
            if let Some(c) = attr.get(content_off..content_off + content_len) {
                match kind {
                    0x10 if c.len() >= 0x24 => {
                        info = (u32_at(c, 0x20)?, filetime_to_unix(u64_at(c, 0x08)?));
                    }
                    0x30 if c.len() >= 0x42 => {
                        let n = c[0x40] as usize;
                        if let Some(raw) = c.get(0x42..0x42 + n * 2) {
                            let units: Vec<u16> = raw
                                .as_chunks::<2>()
                                .0
                                .iter()
                                .map(|p| u16::from_le_bytes(*p))
                                .collect();
                            names.push((c[0x41], u64_at(c, 0)?, String::from_utf16_lossy(&units)));
                        }
                    }
                    0x80 if unnamed => content = Some(Content::Resident(c.to_vec())),
                    _ => {}
                }
            }
        } else if kind == 0x80 && unnamed && u64_at(attr, 0x10)? == 0 {
            let attr_flags = u16_at(attr, 0x0C)?;
            content = Some(if attr_flags & 0x00FF != 0 {
                Content::Unsupported("the file was compressed by NTFS")
            } else if attr_flags & 0x4000 != 0 {
                Content::Unsupported("the file was encrypted (EFS)")
            } else {
                let runs_off = u16_at(attr, 0x20)? as usize;
                let size = u64_at(attr, 0x30)?;
                Content::Runs {
                    runs: decode_runs_sparse(attr.get(runs_off..)?),
                    size,
                    valid: u64_at(attr, 0x38)?.min(size),
                }
            });
        }
        off += len;
    }
    // Prefer the Win32 / POSIX name; the DOS 8.3 name (namespace 2) only when nothing else is there.
    let (_, parent_ref, name) = names
        .iter()
        .find(|n| n.0 != 2)
        .or_else(|| names.first())
        .cloned()?;
    let is_dir = flags & 0x02 != 0;
    let content = match content {
        Some(c) => c,
        None if is_dir => Content::Unsupported("folder"),
        None if has_list => Content::Unsupported("the file's data was described in another record"),
        None => Content::Unsupported("the record has no data left"),
    };
    Some(DeletedRecord {
        seq,
        is_dir,
        name,
        parent: parent_ref & MASK,
        parent_seq: (parent_ref >> 48) as u16,
        attrs: info.0,
        modified: info.1,
        content,
    })
}

/// The volume's cluster allocation bitmap (`$Bitmap`).
pub struct Bitmap(pub Vec<u8>);

impl Bitmap {
    /// Whether the cluster is allocated now. Clusters past the end count as allocated (the safe answer).
    pub fn used(&self, lcn: u64) -> bool {
        self.0
            .get((lcn / 8) as usize)
            .is_none_or(|b| b & (1 << (lcn % 8)) != 0)
    }
}

/// How much of a deleted file can still be read back.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Verdict {
    /// None of its clusters were reused (or the data is inside the record).
    Recoverable,
    /// Some clusters now belong to other files: the copy will have damaged parts.
    Partial,
    /// Every cluster was reused.
    Overwritten,
    /// Cannot be recovered from the record (compressed, encrypted, split across records...).
    Unsupported,
    /// The clusters are free but read back as blank (all 0x00 or 0xFF): an SSD erased them after Windows reported
    /// them free (TRIM). Nothing is left to recover.
    Erased,
}

/// True for a cluster that reads back blank: every byte 0x00, or every byte 0xFF (what SSDs return for trimmed
/// blocks).
pub fn blank(buf: &[u8]) -> bool {
    match buf.first() {
        Some(&b) if b == 0 || b == 0xFF => buf.iter().all(|&x| x == b),
        _ => false,
    }
}

/// Up to three allocated clusters to sample (first, middle, last) within the file's size.
pub fn sample_clusters(runs: &[(Option<u64>, u64)], size: u64, bytes_per_cluster: u64) -> Vec<u64> {
    let needed = size.div_ceil(bytes_per_cluster);
    let mut lcns = Vec::new();
    let mut covered = 0u64;
    for &(lcn, count) in runs {
        let take = count.min(needed - covered);
        if let Some(l) = lcn {
            lcns.push((l, take));
        }
        covered += take;
        if covered == needed {
            break;
        }
    }
    let total: u64 = lcns.iter().map(|r| r.1).sum();
    let nth = |mut i: u64| {
        for &(l, n) in &lcns {
            if i < n {
                return l + i;
            }
            i -= n;
        }
        unreachable!()
    };
    let mut out: Vec<u64> = match total {
        0 => Vec::new(),
        _ => vec![nth(0), nth(total / 2), nth(total - 1)],
    };
    out.dedup();
    out
}

/// Verdict, clusters reused, clusters needed.
/// Verdict, clusters reused, clusters holding data. The run list must cover the whole size, but only the clusters
/// that hold written data (before the valid data length) count: the rest is zeros and needs no cluster.
pub fn assess(content: &Content, bytes_per_cluster: u64, bitmap: &Bitmap) -> (Verdict, u64, u64) {
    assess_until(content, bytes_per_cluster, bitmap, &|| false)
}

/// [`assess`], giving up early (with whatever was counted) once `stop` says so; `stop` is asked every million
/// clusters, so a cancel is honoured inside the walk of a very large file.
pub fn assess_until(
    content: &Content,
    bytes_per_cluster: u64,
    bitmap: &Bitmap,
    stop: &dyn Fn() -> bool,
) -> (Verdict, u64, u64) {
    match content {
        Content::Resident(_) => (Verdict::Recoverable, 0, 0),
        Content::Unsupported(_) => (Verdict::Unsupported, 0, 0),
        Content::Runs { runs, size, valid } => {
            let needed = size.div_ceil(bytes_per_cluster);
            // Saturating: a damaged record can hold run lengths whose sum does not fit.
            let covered: u64 = runs
                .iter()
                .fold(0u64, |a, r| a.saturating_add(r.1))
                .min(needed);
            let (mut data, mut reused) = (0u64, 0u64);
            for c in data_clusters(runs, *size, *valid, bytes_per_cluster) {
                data += 1;
                reused += bitmap.used(c) as u64;
                if data.is_multiple_of(1 << 20) && stop() {
                    break;
                }
            }
            if covered < needed {
                (Verdict::Unsupported, reused, data)
            } else if reused == 0 {
                (Verdict::Recoverable, 0, data)
            } else if reused == data {
                (Verdict::Overwritten, reused, data)
            } else {
                (Verdict::Partial, reused, data)
            }
        }
    }
}

/// The clusters (LCNs) that hold a file's written data: allocated (not sparse) and before the valid data length.
/// These are the clusters recovery reads.
pub fn data_clusters(
    runs: &[(Option<u64>, u64)],
    size: u64,
    valid: u64,
    bytes_per_cluster: u64,
) -> impl Iterator<Item = u64> + '_ {
    let wanted = valid.min(size).div_ceil(bytes_per_cluster);
    let mut logical = 0u64;
    runs.iter().flat_map(move |&(lcn, count)| {
        let first = logical;
        logical = logical.saturating_add(count);
        let take = count.min(wanted.saturating_sub(first));
        lcn.into_iter().flat_map(move |l| l..l.saturating_add(take))
    })
}

/// The clusters recovery reads, each with how many of its bytes hold written data: allocated, before the valid data
/// length, and free (a taken cluster is written as zeros, never read).
pub fn readable_data<'a>(
    runs: &'a [(Option<u64>, u64)],
    size: u64,
    valid: u64,
    bytes_per_cluster: u64,
    bitmap: &'a Bitmap,
) -> impl Iterator<Item = (u64, usize)> + 'a {
    let written = valid.min(size);
    let mut logical = 0u64;
    runs.iter().flat_map(move |&(lcn, count)| {
        let first = logical;
        logical = logical.saturating_add(count);
        // Clusters of this run that start before the end of the written data.
        let in_data = written
            .div_ceil(bytes_per_cluster)
            .saturating_sub(first)
            .min(count);
        lcn.into_iter().flat_map(move |l| {
            (0..in_data).filter_map(move |i| {
                let c = l.saturating_add(i);
                let start = first.saturating_add(i).saturating_mul(bytes_per_cluster);
                (!bitmap.used(c)).then(|| (c, (written - start).min(bytes_per_cluster) as usize))
            })
        })
    })
}

/// Up to three readable clusters to probe (first, middle, last) and how many there are in all. Nothing is stored
/// per cluster: a deleted disk image can have hundreds of millions.
pub fn probe_samples(
    runs: &[(Option<u64>, u64)],
    size: u64,
    valid: u64,
    bytes_per_cluster: u64,
    bitmap: &Bitmap,
    stop: &dyn Fn() -> bool,
) -> (Vec<(u64, usize)>, u64) {
    // `stop` is asked every million clusters examined (reused ones too); a stopped walk gives no samples.
    let mut count = 0u64;
    if !walk_data(runs, size, valid, bytes_per_cluster, stop, |c, _| {
        count += !bitmap.used(c) as u64;
        true
    }) {
        return (Vec::new(), 0);
    }
    if count == 0 {
        return (Vec::new(), 0);
    }
    let mut wanted = vec![0, count / 2, count - 1];
    wanted.dedup();
    let mut out = Vec::with_capacity(3);
    let mut i = 0u64;
    if !walk_data(runs, size, valid, bytes_per_cluster, stop, |c, bytes| {
        if bitmap.used(c) {
            return true;
        }
        if wanted.contains(&i) {
            out.push((c, bytes));
        }
        i += 1;
        out.len() < wanted.len()
    }) {
        return (Vec::new(), 0);
    }
    (out, count)
}

/// Visits every cluster that holds written data, in file order, with the bytes of it that are written, until
/// `visit` returns false. `stop` is asked every million clusters; returns false when it stopped the walk.
fn walk_data(
    runs: &[(Option<u64>, u64)],
    size: u64,
    valid: u64,
    bytes_per_cluster: u64,
    stop: &dyn Fn() -> bool,
    mut visit: impl FnMut(u64, usize) -> bool,
) -> bool {
    let written = valid.min(size);
    let mut logical = 0u64;
    let mut seen = 0u64;
    for &(lcn, count) in runs {
        let first = logical;
        logical = logical.saturating_add(count);
        let Some(l) = lcn else { continue };
        let in_data = written
            .div_ceil(bytes_per_cluster)
            .saturating_sub(first)
            .min(count);
        for i in 0..in_data {
            seen += 1;
            if seen.is_multiple_of(1 << 20) && stop() {
                return false;
            }
            let start = first.saturating_add(i).saturating_mul(bytes_per_cluster);
            let bytes = (written - start).min(bytes_per_cluster) as usize;
            if !visit(l.saturating_add(i), bytes) {
                return true;
            }
        }
    }
    true
}

/// A writer that stops with an error once the control is cancelled (checked before every write, so zero-filled
/// stretches stop too).
pub(crate) struct Cancellable<'a> {
    pub(crate) inner: &'a mut dyn Write,
    pub(crate) ctrl: &'a BuildControl,
}

impl Write for Cancellable<'_> {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        if self.ctrl.cancel.load(std::sync::atomic::Ordering::Relaxed) {
            return Err(std::io::Error::other("Cancelled"));
        }
        self.inner.write(buf)
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.inner.flush()
    }
}

/// A folder as seen during the scan.
#[derive(Debug, Clone)]
pub struct Folder {
    pub seq: u16,
    pub parent: u64,
    /// Sequence number the folder expects its parent to have (only known for deleted folders).
    pub parent_seq: Option<u16>,
    pub name: String,
    pub deleted: bool,
}

/// A folder as [`resolve_path`] reads it.
#[derive(Debug, Clone, Copy)]
pub struct FolderView<'a> {
    pub seq: u16,
    pub parent: u64,
    pub parent_seq: Option<u16>,
    pub name: &'a str,
    pub deleted: bool,
}

/// The folders of a drive by record number: a map (FAT drives, tests) or the packed [`FolderTable`] of an NTFS scan.
pub trait FolderLookup {
    fn folder(&self, record: u64) -> Option<FolderView<'_>>;
}

impl FolderLookup for HashMap<u64, Folder> {
    fn folder(&self, record: u64) -> Option<FolderView<'_>> {
        self.get(&record).map(|f| FolderView {
            seq: f.seq,
            parent: f.parent,
            parent_seq: f.parent_seq,
            name: &f.name,
            deleted: f.deleted,
        })
    }
}

/// The folders of an NTFS scan, packed: 32 bytes a folder plus its name in one shared buffer, against about 100 in a
/// map of [`Folder`]s with a string each (a system drive has close to a million folders, and the scan runs in the
/// app's own process). Records are added in increasing order, as the file table is read; one out of order makes
/// [`FolderTable::finish`] sort the table.
#[derive(Default)]
pub struct FolderTable {
    records: Vec<u64>,
    items: Vec<PackedFolder>,
    names: String,
    sorted: bool,
}

#[derive(Clone, Copy)]
struct PackedFolder {
    parent: u64,
    name_at: u32,
    name_len: u16,
    seq: u16,
    parent_seq: u16,
    /// Bit 0: `parent_seq` is known; bit 1: the folder is deleted.
    flags: u8,
}

impl FolderTable {
    /// Room for `folders` folders with names of about 16 bytes.
    pub fn with_capacity(folders: usize) -> FolderTable {
        FolderTable {
            records: Vec::with_capacity(folders),
            items: Vec::with_capacity(folders),
            names: String::with_capacity(folders.saturating_mul(16)),
            sorted: true,
        }
    }

    pub fn insert(&mut self, record: u64, f: Folder) {
        // A name too long for the packed length (NTFS allows 255 UTF-16 units: at most 765 bytes) or a buffer past
        // 4 GB cannot happen on a real drive; such a folder is left out and its files show the path from there on.
        let (Ok(name_at), Ok(name_len)) =
            (u32::try_from(self.names.len()), u16::try_from(f.name.len()))
        else {
            return;
        };
        if self.records.last().is_some_and(|&last| last >= record) {
            self.sorted = false;
        }
        self.names.push_str(&f.name);
        self.records.push(record);
        self.items.push(PackedFolder {
            parent: f.parent,
            name_at,
            name_len,
            seq: f.seq,
            parent_seq: f.parent_seq.unwrap_or(0),
            flags: u8::from(f.parent_seq.is_some()) | (u8::from(f.deleted) << 1),
        });
    }

    /// Sorts the table when a record came out of order (the last one added for a record wins, as in a map).
    pub fn finish(&mut self) {
        if self.sorted {
            return;
        }
        let mut order: Vec<usize> = (0..self.records.len()).collect();
        order.sort_by_key(|&i| self.records[i]); // stable: a record added twice keeps its last entry last
        let mut records = Vec::with_capacity(order.len());
        let mut items = Vec::with_capacity(order.len());
        for (k, &i) in order.iter().enumerate() {
            if order
                .get(k + 1)
                .is_some_and(|&next| self.records[next] == self.records[i])
            {
                continue;
            }
            records.push(self.records[i]);
            items.push(self.items[i]);
        }
        self.records = records;
        self.items = items;
        self.sorted = true;
    }

    pub fn len(&self) -> usize {
        self.records.len()
    }

    pub fn is_empty(&self) -> bool {
        self.records.is_empty()
    }
}

impl FolderLookup for FolderTable {
    fn folder(&self, record: u64) -> Option<FolderView<'_>> {
        debug_assert!(self.sorted, "FolderTable::finish before lookups");
        let i = self.records.binary_search(&record).ok()?;
        let p = self.items[i];
        let at = p.name_at as usize;
        Some(FolderView {
            seq: p.seq,
            parent: p.parent,
            parent_seq: (p.flags & 1 != 0).then_some(p.parent_seq),
            name: self.names.get(at..at + p.name_len as usize)?,
            deleted: p.flags & 2 != 0,
        })
    }
}

/// Rebuilds the path a deleted item had. Returns (path, folder known, some folder above it was deleted too).
pub fn resolve_path(
    root: &str,
    parent: u64,
    parent_seq: u16,
    name: &str,
    folders: &dyn FolderLookup,
) -> (String, bool, bool) {
    let mut parts: Vec<&str> = vec![name];
    let mut cur = parent;
    let mut want = Some(parent_seq);
    let mut any_deleted = false;
    let mut known = false;
    for _ in 0..MAX_DEPTH {
        if cur == ROOT_RECORD {
            known = true;
            break;
        }
        let Some(f) = folders.folder(cur) else { break };
        // A live folder must carry exactly the sequence number the child recorded; a freed folder's number was
        // incremented once when it was deleted.
        let matches = match want {
            None => true,
            Some(w) if f.deleted => f.seq == w || f.seq == w.wrapping_add(1),
            Some(w) => f.seq == w,
        };
        if !matches {
            break;
        }
        any_deleted |= f.deleted;
        parts.push(f.name);
        cur = f.parent;
        want = f.parent_seq;
    }
    let root = format!("{}\\", root.trim_end_matches('\\'));
    let mut path = root;
    if !known {
        path.push_str("<unknown folder>\\");
    }
    for (i, p) in parts.iter().rev().enumerate() {
        if i > 0 {
            path.push('\\');
        }
        path.push_str(p);
    }
    (path, known, any_deleted)
}

/// Writes a file's data from its runs. `read(offset, buf)` reads the volume. Sparse runs, bytes at or after the
/// valid data length, and clusters for which `taken(lcn)` says another file owns them now are written as zeros
/// (never another file's data). Returns the bytes written (the file's size), the clusters read, how many of them
/// read back blank, and how many were skipped because they are taken.
pub fn copy_runs(
    read: &mut dyn FnMut(u64, &mut [u8]) -> Result<()>,
    runs: &[(Option<u64>, u64)],
    size: u64,
    valid: u64,
    bytes_per_cluster: u64,
    taken: &dyn Fn(u64) -> bool,
    out: &mut dyn Write,
) -> Result<CopyStats> {
    let bpc = bytes_per_cluster as usize;
    let mut buf = vec![0u8; bpc];
    let mut stats = CopyStats::default();
    let mut pos = 0u64; // offset in the file
    for &(lcn, count) in runs {
        for i in 0..count {
            if pos >= size {
                break;
            }
            let take = (size - pos).min(bytes_per_cluster) as usize;
            buf.fill(0);
            if let Some(l) = lcn {
                if pos < valid {
                    if taken(l + i) {
                        stats.skipped += 1;
                    } else {
                        read((l + i) * bytes_per_cluster, &mut buf)?;
                        // Bytes of this cluster at or after the valid data length are zeros.
                        let valid_here = ((valid - pos).min(bytes_per_cluster)) as usize;
                        buf[valid_here..].fill(0);
                        stats.clusters += 1;
                        stats.blank += blank(&buf[..take.min(valid_here.max(1))]) as u64;
                    }
                }
            }
            out.write_all(&buf[..take])?;
            pos += take as u64;
        }
        if pos >= size {
            break;
        }
    }
    let left = size - pos.min(size);
    if left > 0 {
        return Err(NexusError::Index(
            "the file's cluster list ends before its size".into(),
        ));
    }
    stats.bytes = size;
    Ok(stats)
}

/// Copies a deleted file's data to `out` and checks the copy (shared by NTFS, FAT32 and exFAT). `read(offset, buf)`
/// reads cluster `offset / bytes_per_cluster` of the run list; `reload` reads the cluster map again once the copy is
/// done. Clusters other files own are written as zeros, never copied. Refuses a file whose space all belongs to
/// other files, and a copy during which another file took some of the clusters it read (the caller removes it).
pub(crate) fn recover_content(
    content: &Content,
    bpc: u64,
    bitmap: &Bitmap,
    read: &mut dyn FnMut(u64, &mut [u8]) -> Result<()>,
    reload: &mut dyn FnMut() -> Result<Bitmap>,
    ctrl: &BuildControl,
    out: &mut dyn Write,
) -> Result<RecoverResult> {
    use std::sync::atomic::Ordering;
    let cancelled = || NexusError::Index("Cancelled".into());
    // The walk of a very large file stops at a cancel; nothing has been written yet.
    let stop = || ctrl.cancel.load(Ordering::Relaxed);
    let (mut verdict, reused, _) = assess_until(content, bpc, bitmap, &stop);
    if stop() {
        return Err(cancelled());
    }
    let mut blank_clusters = 0;
    let bytes = match content {
        Content::Resident(data) => {
            // Checked here too: an empty file writes nothing, so the writer would never look.
            if stop() {
                return Err(cancelled());
            }
            Cancellable { inner: out, ctrl }.write_all(data)?;
            data.len() as u64
        }
        Content::Unsupported(why) => {
            return Err(NexusError::Index(format!(
                "cannot recover this file: {why}"
            )))
        }
        Content::Runs { runs, size, valid } => {
            match verdict {
                Verdict::Unsupported => {
                    return Err(NexusError::Index(
                        "cannot recover this file: its cluster list is incomplete".into(),
                    ))
                }
                Verdict::Overwritten => {
                    return Err(NexusError::Index(
                        "cannot recover this file: every part of it now belongs to other files"
                            .into(),
                    ))
                }
                _ => {}
            }
            let stats = copy_runs(
                &mut |off, buf| {
                    if stop() {
                        return Err(cancelled());
                    }
                    read(off, buf)
                },
                runs,
                *size,
                *valid,
                bpc,
                &|c| bitmap.used(c),
                &mut Cancellable { inner: out, ctrl },
            )?;
            // The cluster map can change while the copy runs. A cluster the copy read that is taken now may have
            // been read after another file wrote to it: the copy is discarded (the caller removes the file). A
            // cluster taken and freed again between the two reads of the map cannot be seen unless the drive was
            // locked (`drive_locked`); the result says which, per recovery.
            let after = reload()?;
            let mut changed = 0u64;
            for (i, c) in data_clusters(runs, *size, *valid, bpc).enumerate() {
                changed += (!bitmap.used(c) && after.used(c)) as u64;
                // A copy that was not checked to the end is not kept (the caller removes the file).
                if (i + 1).is_multiple_of(1 << 20) && stop() {
                    return Err(cancelled());
                }
            }
            if changed > 0 {
                return Err(NexusError::Index(format!(
                    "the drive was in use: {changed} part(s) of the file were taken by another file during the copy, so the copy is not kept; try again when the drive is idle"
                )));
            }
            // Erased describes free space read back blank; parts known to belong to other files keep Partial.
            if stats.clusters > 0 && stats.blank == stats.clusters && stats.skipped == 0 {
                // All of it reads back blank: erased by the drive (TRIM), or a file that really was all zeros. The
                // copy is kept; the verdict says to check it.
                verdict = Verdict::Erased;
            } else if stats.blank > 0 && verdict == Verdict::Recoverable {
                verdict = Verdict::Partial;
            }
            blank_clusters = stats.blank;
            stats.bytes
        }
    };
    Ok(RecoverResult {
        path: String::new(),
        bytes,
        verdict,
        reused_clusters: reused,
        blank_clusters,
        drive_locked: false,
    })
}

/// The folder a recovered file goes to, as an absolute path. With `source_drive` (a drive such as `E:\`), refuses a
/// folder on that drive: saving there could overwrite the very clusters being recovered. A disk image is only read,
/// so a copy from it can go anywhere.
pub(crate) fn destination(
    dest_dir: &str,
    source_drive: Option<&str>,
) -> Result<std::path::PathBuf> {
    // One absolute path for both the drive check and the file: a relative folder would be checked against one
    // drive and written on another (the current directory's).
    let dest = std::path::absolute(dest_dir)
        .map_err(|e| NexusError::InvalidPath(format!("{dest_dir}: {e}")))?;
    if !dest.is_dir() {
        return Err(NexusError::InvalidPath(format!(
            "{dest_dir}: folder not found"
        )));
    }
    if let Some(drive) = source_drive {
        if same_volume(drive, &dest.to_string_lossy())? {
            return Err(NexusError::InvalidPath(
                "choose a folder on another drive: saving to the same drive could overwrite the file being recovered"
                    .into(),
            ));
        }
    }
    Ok(dest)
}

/// Creates a new file for `name` in `dest` (never overwrites: a name that exists gets " (recovered)" /
/// " (recovered 2)"...) and lets `write` fill it. A copy that fails or is cancelled is removed; when Windows refuses
/// (another program has it open), the error says where it is, so a file that should not be used is not left behind
/// silently.
pub(crate) fn save_recovered(
    dest: &std::path::Path,
    name: &str,
    write: &mut dyn FnMut(&mut dyn Write) -> Result<RecoverResult>,
) -> Result<RecoverResult> {
    let name = safe_name(name);
    let (stem, ext) = match name.rfind('.') {
        Some(i) if i > 0 => (&name[..i], &name[i..]),
        _ => (name.as_str(), ""),
    };
    let mut n = 0;
    let (path, file) = loop {
        let candidate = match n {
            0 => dest.join(&name),
            1 => dest.join(format!("{stem} (recovered){ext}")),
            _ => dest.join(format!("{stem} (recovered {n}){ext}")),
        };
        match std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&candidate)
        {
            Ok(f) => break (candidate, f),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists && n < 1000 => n += 1,
            Err(e) => return Err(e.into()),
        }
    };
    let mut out = std::io::BufWriter::new(file);
    let result = write(&mut out).and_then(|r| out.flush().map(|_| r).map_err(Into::into));
    drop(out);
    match result {
        Ok(r) => Ok(RecoverResult {
            path: path.to_string_lossy().into_owned(),
            ..r
        }),
        Err(e) => match std::fs::remove_file(&path) {
            Ok(()) => Err(e),
            Err(rm) => Err(NexusError::Index(format!(
                "{e}. The incomplete copy could not be removed ({rm}): delete {} yourself",
                path.display()
            ))),
        },
    }
}

/// What `copy_runs` read.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct CopyStats {
    pub bytes: u64,
    /// Allocated (not sparse) clusters read.
    pub clusters: u64,
    /// Of those, clusters that read back blank (all 0x00 or 0xFF).
    pub blank: u64,
    /// Clusters not read because another file owns them now (written as zeros).
    pub skipped: u64,
}

/// How much of a file's sampled space read back blank.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Blank {
    None,
    Some,
    /// Every sampled cluster; `complete` when the samples were all of the file's clusters (conclusive).
    All {
        complete: bool,
    },
}

const TRIM_ALL_MAYBE: &str =
    "all of it reads back blank: the drive probably erased it (TRIM), unless the file really was blank";
const TRIM_MAYBE: &str =
    "the parts checked read back blank: the drive may have erased the file (TRIM); recovering it shows what is left";
const TRIM_SOME: &str = "parts of the file read back blank: the drive may have erased them (TRIM)";

/// Replaces characters Windows does not allow in file names.
pub fn safe_name(name: &str) -> String {
    let s: String = name
        .chars()
        .map(|c| {
            if c.is_control() || "<>:\"/\\|?*".contains(c) {
                '_'
            } else {
                c
            }
        })
        .collect();
    let s = s.trim_end_matches(['.', ' ']).to_string();
    if s.is_empty() {
        "recovered".into()
    } else {
        s
    }
}

/// One deleted file found by `scan`.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DeletedFile {
    pub record: u64,
    /// The record's sequence number when it was listed: recovery checks the record still holds this file.
    pub seq: u16,
    pub name: String,
    pub path: String,
    pub folder_known: bool,
    pub folder_deleted: bool,
    pub size: u64,
    pub modified: i64,
    /// When the file was deleted (unix seconds), from the drive's change journal; only asked for with
    /// [`ScanOptions::since`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub deleted: Option<i64>,
    pub verdict: Verdict,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    pub reused_clusters: u64,
    pub total_clusters: u64,
}

#[derive(Debug, Clone, Default)]
pub struct ScanOptions {
    /// Case-insensitive part of the name or path; empty for all.
    pub query: String,
    pub limit: usize,
    pub include_overwritten: bool,
    /// Only files deleted at or after this time (unix seconds): their deletion times are read from the drive's
    /// change journal. A file the journal does not date is kept when it was modified at or after this time (it
    /// cannot have been deleted before), or when the journal does not reach back that far (time unknown).
    pub since: Option<i64>,
    /// Leave out the churn of Windows and programs (system folders, app data, temporary files), as the activity
    /// log does.
    pub my_files_only: bool,
}

/// When files were deleted, from the drive's change journal, by drive-table record.
#[derive(Debug, Clone, Default)]
pub struct Deletions {
    by_record: HashMap<u64, Vec<(u16, i64, String)>>,
    /// When the oldest record the journal still holds was written (unix seconds): deletions before it are not
    /// known. None when the journal is empty or could not be read.
    pub oldest: Option<i64>,
}

impl Deletions {
    /// From the journal's deletion records (see `usn::Reader::deletions`).
    pub fn from_changes(changes: &[UsnChange], oldest: Option<i64>) -> Deletions {
        let mut d = Deletions {
            oldest,
            ..Default::default()
        };
        for c in changes {
            d.by_record
                .entry(c.frn)
                .or_default()
                .push((c.seq, c.time, c.name.to_lowercase()));
        }
        d
    }

    /// When the file now in free record `record` (header sequence number `header_seq`, name `name`) was deleted.
    /// NTFS increments a record's sequence number when it frees it, so the journal names the file with one less;
    /// the same number is accepted too. The name must match, so a later file in the same record is not dated
    /// with an earlier one's deletion.
    pub fn time_of(&self, record: u64, header_seq: u16, name: &str) -> Option<i64> {
        let name = name.to_lowercase();
        self.by_record
            .get(&record)?
            .iter()
            .filter(|(seq, _, n)| {
                (*seq == header_seq.wrapping_sub(1) || *seq == header_seq) && *n == name
            })
            .map(|(_, time, _)| *time)
            .max()
    }

    /// The journal reaches back to `since`: a deletion at or after it is in the journal.
    pub fn covers(&self, since: i64) -> bool {
        self.oldest.is_some_and(|o| o <= since)
    }
}

/// Whether a deleted file can have been deleted at or after `since`: its deletion time from the journal, or, when the
/// journal does not have it, deleted before `since` only if the journal reaches back that far and the file was not
/// modified later (a file cannot be deleted before its last change). Always true without `since`.
fn deleted_since(
    since: Option<i64>,
    deletions: Option<&Deletions>,
    record: u64,
    r: &DeletedRecord,
) -> bool {
    let Some(since) = since else {
        return true;
    };
    match deletions.and_then(|d| d.time_of(record, r.seq, &r.name)) {
        Some(time) => time >= since,
        None => r.modified >= since || !deletions.is_some_and(|d| d.covers(since)),
    }
}

#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ScanReport {
    pub root: String,
    pub files: Vec<DeletedFile>,
    /// Deleted files matching the query (before the limit).
    pub total: usize,
    pub truncated: bool,
    pub records_scanned: u64,
    pub bytes_per_cluster: u64,
    /// With [`ScanOptions::since`]: how far back the change journal reaches (unix seconds); None when it could
    /// not be read.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub journal_from: Option<i64>,
    /// With [`ScanOptions::since`]: why the change journal could not be read.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub journal_error: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RecoverResult {
    pub path: String,
    pub bytes: u64,
    pub verdict: Verdict,
    /// Clusters that belong to other files now (their contents in the copy are someone else's data).
    pub reused_clusters: u64,
    /// Clusters that read back blank, probably erased by the drive (TRIM).
    pub blank_clusters: u64,
    /// Plan B4: the drive was locked for the copy, so nothing else could write to it: the copy holds only what was
    /// on the drive. When false (the Windows drive, or a drive a program had files open on), freed space taken and
    /// freed again by another program during the copy cannot be ruled out; the result says so.
    pub drive_locked: bool,
}

/// Turns parsed records into the report: verdicts, paths, filter, newest first.
pub fn build_report(
    root: &str,
    deleted: impl IntoIterator<Item = (u64, DeletedRecord)>,
    folders: &dyn FolderLookup,
    bitmap: &Bitmap,
    bytes_per_cluster: u64,
    opts: &ScanOptions,
    blank_probe: &mut dyn FnMut(&Content) -> Blank,
) -> ScanReport {
    build_report_until(
        root,
        deleted,
        folders,
        bitmap,
        bytes_per_cluster,
        opts,
        None,
        blank_probe,
        &|| false,
    )
}

/// [`build_report`], stopping once `stop` says so: inside cluster walks and before sorting. The report is then
/// incomplete and the caller reports the cancellation.
#[allow(clippy::too_many_arguments)]
pub fn build_report_until(
    root: &str,
    deleted: impl IntoIterator<Item = (u64, DeletedRecord)>,
    folders: &dyn FolderLookup,
    bitmap: &Bitmap,
    bytes_per_cluster: u64,
    opts: &ScanOptions,
    deletions: Option<&Deletions>,
    blank_probe: &mut dyn FnMut(&Content) -> Blank,
    stop: &dyn Fn() -> bool,
) -> ScanReport {
    let query = opts.query.trim().to_lowercase();
    let limit = if opts.limit == 0 { 1000 } else { opts.limit };
    // Newest deletion first (dated files before undated ones), then newest change.
    let order = |a: &DeletedFile, b: &DeletedFile| {
        b.deleted
            .cmp(&a.deleted)
            .then(b.modified.cmp(&a.modified))
            .then(a.path.cmp(&b.path))
    };
    let candidates = deleted
        .into_iter()
        .filter(|(_, r)| !r.is_dir)
        .filter_map(|(record, r)| {
            // The cheap name check first: checking clusters costs a bitmap lookup each.
            let (path, folder_known, folder_deleted) =
                resolve_path(root, r.parent, r.parent_seq, &r.name, folders);
            if !query.is_empty() && !path.to_lowercase().contains(&query) {
                return None;
            }
            let deleted = deletions.and_then(|d| d.time_of(record, r.seq, &r.name));
            if !deleted_since(opts.since, deletions, record, &r) {
                return None;
            }
            if opts.my_files_only && is_noise(&path, r.attrs & 0x06 != 0) {
                return None;
            }
            let (verdict, reused, total) =
                assess_until(&r.content, bytes_per_cluster, bitmap, stop);
            if verdict == Verdict::Overwritten && !opts.include_overwritten {
                return None;
            }
            let reason = match (&r.content, verdict) {
                (Content::Unsupported(why), _) => Some(why.to_string()),
                (Content::Runs { .. }, Verdict::Unsupported) => {
                    Some("the file's cluster list is incomplete".into())
                }
                _ => None,
            };
            let file = DeletedFile {
                record,
                seq: r.seq,
                size: r.size(),
                name: r.name,
                path,
                folder_known,
                folder_deleted,
                modified: r.modified,
                deleted,
                verdict,
                reason,
                reused_clusters: reused,
                total_clusters: total,
            };
            Some((file, r.content))
        });
    // Every match is counted, but only the newest `limit` are kept as they come: a drive with tens of thousands of
    // recent deletions would otherwise hold all their paths until the sort. The sort is stable and later candidates
    // are appended after the kept ones, so ties keep the order they had in the drive table, as with one sort at the end.
    let mut total = 0usize;
    let mut files: Vec<(DeletedFile, Content)> = Vec::new();
    let trim_at = limit.saturating_mul(2).saturating_add(1024);
    for item in candidates {
        total += 1;
        files.push(item);
        if files.len() >= trim_at {
            files.sort_by(|(a, _), (b, _)| order(a, b));
            files.truncate(limit);
        }
    }
    if stop() {
        files.clear(); // cancelled: no sorting, no probing
        total = 0;
    }
    files.sort_by(|(a, _), (b, _)| order(a, b));
    let truncated = total > limit;
    files.truncate(limit);
    // Only the files shown are sampled: reading clusters costs a disk read each.
    let files = files
        .into_iter()
        .map(|(mut f, content)| {
            if matches!(f.verdict, Verdict::Recoverable | Verdict::Partial) {
                match blank_probe(&content) {
                    // Every cluster reads back blank. That says what the bytes are, not why: a TRIMmed file and a file
                    // of zeros look the same, so recovery stays available with the warning.
                    Blank::All { complete: true } => {
                        f.reason = Some(TRIM_ALL_MAYBE.into());
                    }
                    // Only some clusters were checked: the rest may still hold data, so it stays recoverable.
                    Blank::All { complete: false } => {
                        f.reason = Some(TRIM_MAYBE.into());
                    }
                    Blank::Some => {
                        f.verdict = Verdict::Partial;
                        f.reason = Some(TRIM_SOME.into());
                    }
                    Blank::None => {}
                }
            }
            f
        })
        .collect();
    ScanReport {
        root: format!("{}\\", root.trim_end_matches('\\')),
        files,
        total,
        truncated,
        records_scanned: 0,
        bytes_per_cluster,
        journal_from: None,
        journal_error: None,
    }
}

#[cfg(windows)]
mod volume {
    use super::super::mft_raw::{apply_fixups, parse_record, read_at, Mft, FIRST_USER_RECORD};
    use super::super::name_index::BuildControl;
    use super::*;
    use rayon::prelude::*;
    use std::sync::atomic::Ordering;

    fn check_root(root: &str) -> Result<String> {
        let r = root.trim();
        let b = r.as_bytes();
        if b.len() < 2 || !b[0].is_ascii_alphabetic() || b[1] != b':' || r.len() > 3 {
            return Err(NexusError::InvalidPath(format!(
                "{root}: give a drive such as C:\\"
            )));
        }
        Ok(format!("{}\\", r[..2].to_ascii_uppercase()))
    }

    fn load_bitmap(mft: &Mft) -> Result<Bitmap> {
        let rec = mft
            .read_record(6)?
            .ok_or_else(|| NexusError::Windows("the drive's $Bitmap record is damaged".into()))?;
        let p = parse_record(&rec, true).ok_or_else(|| {
            NexusError::Windows("the drive's $Bitmap record is not in use".into())
        })?;
        let size = p.size.unwrap_or(0) as usize;
        let bpc = mft.geo.bytes_per_cluster as usize;
        // Read straight into a buffer of the bitmap's size: whole clusters in place, a last part-cluster through one
        // cluster of its own. (Appending each run's clusters to a growing buffer held up to four times the bitmap at
        // once: 240 MB for a 2 TB drive, whose bitmap is 60 MB.)
        let mut out = vec![0u8; size];
        let mut tail = vec![0u8; bpc];
        let mut pos = 0usize;
        for (lcn, count) in p.runs {
            if pos >= size {
                break;
            }
            let run = count as usize * bpc;
            let whole = run.min((size - pos) / bpc * bpc);
            if whole > 0 {
                read_at(
                    &mft.file,
                    &mut out[pos..pos + whole],
                    lcn * mft.geo.bytes_per_cluster,
                )?;
                pos += whole;
            }
            if whole < run && pos < size {
                let cluster = lcn + (whole / bpc) as u64;
                read_at(&mft.file, &mut tail, cluster * mft.geo.bytes_per_cluster)?;
                let n = (size - pos).min(bpc);
                out[pos..pos + n].copy_from_slice(&tail[..n]);
                pos += n;
            }
        }
        if pos < size {
            return Err(NexusError::Windows(
                "the drive's $Bitmap could not be read".into(),
            ));
        }
        Ok(Bitmap(out))
    }

    enum Item {
        LiveDir(u64, Folder),
        Deleted(u64, DeletedRecord),
    }

    /// Lists deleted files on the NTFS volume `root` (e.g. `C:\`).
    pub fn scan(root: &str, opts: &ScanOptions, ctrl: &BuildControl) -> Result<ScanReport> {
        let root = check_root(root)?;
        let mft = Mft::open(&root)?;
        let bitmap = load_bitmap(&mft)?;
        let rs = mft.geo.record_size;
        // Sized for about one folder in eight records (876,000 in 7.1 million on a system drive), so the table is not
        // copied to a larger one while the scan holds everything else.
        let mut folders = FolderTable::with_capacity((mft.total_records() / 8) as usize);
        let mut deleted: Vec<(u64, DeletedRecord)> = Vec::new();
        let mut scanned = 0u64;
        let stop = || ctrl.cancel.load(Ordering::Relaxed);
        // Deletion times come from the change journal; without it, undated files are kept as "time unknown". Read
        // before the file table, so a file deleted before `since` is dropped as it is read instead of being held with
        // every other deleted record until the report (the background check's peak memory on a large drive).
        let journal = opts.since.map(|_| {
            super::super::usn::Reader::open(&root)
                .and_then(|r| r.deletions(&stop))
                .map(|j| Deletions::from_changes(&j.deleted, j.oldest))
        });
        let (deletions, journal_error) = match journal {
            Some(Ok(d)) => (Some(d), None),
            Some(Err(e)) => (Some(Deletions::default()), Some(e.to_string())),
            None => (None, None),
        };
        mft.for_each_chunk(ctrl, |start, buf| {
            let items: Vec<Item> = buf
                .par_chunks_mut(rs)
                .enumerate()
                .filter_map(|(i, rec)| {
                    let id = start + i as u64;
                    if id < FIRST_USER_RECORD && id != ROOT_RECORD {
                        return None;
                    }
                    if !apply_fixups(rec) {
                        return None;
                    }
                    let flags = u16_at(rec, 0x16)?;
                    if flags & 0x01 == 0 {
                        return parse_deleted(rec).map(|d| Item::Deleted(id, d));
                    }
                    if flags & 0x02 == 0 || u64_at(rec, 0x20)? & MASK != 0 {
                        return None;
                    }
                    let p = parse_record(rec, false)?;
                    let (parent, name) = p.names.into_iter().next()?;
                    Some(Item::LiveDir(
                        id,
                        Folder {
                            seq: u16_at(rec, 0x10)?,
                            parent,
                            parent_seq: None,
                            name,
                            deleted: false,
                        },
                    ))
                })
                .collect();
            scanned += (buf.len() / rs) as u64;
            for item in items {
                match item {
                    Item::LiveDir(id, f) => {
                        folders.insert(id, f);
                    }
                    Item::Deleted(id, d) if d.is_dir => {
                        folders.insert(
                            id,
                            Folder {
                                seq: d.seq,
                                parent: d.parent,
                                parent_seq: Some(d.parent_seq),
                                name: d.name,
                                deleted: true,
                            },
                        );
                    }
                    Item::Deleted(id, d) => {
                        // The report applies the same test; dropping here only saves the memory.
                        if deleted_since(opts.since, deletions.as_ref(), id, &d) {
                            deleted.push((id, d));
                        }
                    }
                }
            }
            ctrl.progress.store(scanned, Ordering::Relaxed);
        })?;
        folders.finish();
        let bpc = mft.geo.bytes_per_cluster;
        let mut cluster = vec![0u8; bpc as usize];
        let mut probe = |content: &Content| match content {
            Content::Runs { runs, size, valid } if !ctrl.cancel.load(Ordering::Relaxed) => {
                // Only what recovery reads: free clusters holding written data, and only their written bytes.
                let stop = || ctrl.cancel.load(Ordering::Relaxed);
                let (samples, readable) = probe_samples(runs, *size, *valid, bpc, &bitmap, &stop);
                let blanks = samples
                    .iter()
                    .filter(|&&(l, bytes)| {
                        !ctrl.cancel.load(Ordering::Relaxed)
                            && read_at(&mft.file, &mut cluster, l * bpc).is_ok()
                            && blank(&cluster[..bytes])
                    })
                    .count();
                match blanks {
                    _ if samples.is_empty() => Blank::None,
                    0 => Blank::None,
                    n if n == samples.len() => Blank::All {
                        complete: samples.len() as u64 == readable,
                    },
                    _ => Blank::Some,
                }
            }
            _ => Blank::None,
        };
        // A cancel stops the report too: no more candidates are checked.
        let candidates = deleted
            .into_iter()
            .take_while(|_| !ctrl.cancel.load(Ordering::Relaxed));
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(NexusError::Index("Cancelled".into()));
        }
        let mut report = build_report_until(
            &root,
            candidates,
            &folders,
            &bitmap,
            bpc,
            opts,
            deletions.as_ref(),
            &mut probe,
            &stop,
        );
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(NexusError::Index("Cancelled".into()));
        }
        report.records_scanned = scanned;
        report.journal_from = deletions.and_then(|d| d.oldest);
        report.journal_error = journal_error;
        Ok(report)
    }

    /// Re-reads `record` and checks it is still the deleted file called `expected_name` (and, when given, with
    /// the sequence number it had when it was listed: a later file of the same name deleted from the same record
    /// has another one).
    fn reread(
        mft: &Mft,
        record: u64,
        expected_name: &str,
        expected_seq: Option<u16>,
    ) -> Result<DeletedRecord> {
        let gone = || {
            NexusError::Index(
                "that deleted file is no longer in the drive table: its record was reused by a new file".into(),
            )
        };
        let rec = mft.read_record(record)?.ok_or_else(|| {
            NexusError::Index(
                "that record of the drive table could not be read (it may be damaged); scan again"
                    .into(),
            )
        })?;
        let d = parse_deleted(&rec).ok_or_else(gone)?;
        if d.name != expected_name || d.is_dir || expected_seq.is_some_and(|s| s != d.seq) {
            return Err(gone());
        }
        Ok(d)
    }

    /// Writes the deleted file's data to `out`. Refuses when every cluster reads back blank (erased by TRIM); a
    /// copy with some blank clusters is returned as `Partial`.
    pub fn recover_into(
        root: &str,
        record: u64,
        expected_name: &str,
        expected_seq: Option<u16>,
        ctrl: &BuildControl,
        out: &mut dyn Write,
    ) -> Result<RecoverResult> {
        let root = check_root(root)?;
        let mft = Mft::open(&root)?;
        // Plan B4: a drive no program is using is locked for the copy (Windows refuses the lock while any file on it
        // is open, and it is never tried on the Windows drive). Locked, nothing else can write to it, so free space
        // cannot be reused while it is read. The lock ends when the volume handle closes, also on an error or a
        // crash. A Volume Shadow Copy does not help here: it preserves only clusters in use, never free ones.
        let lock = VolumeLock::try_lock(&mft.file, &root);
        let bitmap = load_bitmap(&mft)?;
        let d = reread(&mft, record, expected_name, expected_seq)?;
        let bpc = mft.geo.bytes_per_cluster;
        let mut result = recover_content(
            &d.content,
            bpc,
            &bitmap,
            &mut |off, buf| read_at(&mft.file, buf, off),
            &mut || load_bitmap(&mft),
            ctrl,
            out,
        )?;
        result.drive_locked = lock.is_some();
        Ok(result)
    }

    /// A volume locked against every other writer (FSCTL_LOCK_VOLUME), unlocked when dropped.
    pub(crate) struct VolumeLock(windows::Win32::Foundation::HANDLE);

    impl VolumeLock {
        pub(crate) fn try_lock(volume: &std::fs::File, root: &str) -> Option<VolumeLock> {
            use std::os::windows::io::AsRawHandle;
            use windows::Win32::System::Ioctl::FSCTL_LOCK_VOLUME;
            use windows::Win32::System::IO::DeviceIoControl;
            let system = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".into());
            if root.len() >= 2 && root[..2].eq_ignore_ascii_case(&system) {
                return None;
            }
            let handle = windows::Win32::Foundation::HANDLE(volume.as_raw_handle());
            let mut returned = 0u32;
            unsafe {
                DeviceIoControl(
                    handle,
                    FSCTL_LOCK_VOLUME,
                    None,
                    0,
                    None,
                    0,
                    Some(&mut returned),
                    None,
                )
            }
            .ok()
            .map(|_| VolumeLock(handle))
        }
    }

    impl Drop for VolumeLock {
        fn drop(&mut self) {
            use windows::Win32::System::Ioctl::FSCTL_UNLOCK_VOLUME;
            use windows::Win32::System::IO::DeviceIoControl;
            let mut returned = 0u32;
            let _ = unsafe {
                DeviceIoControl(
                    self.0,
                    FSCTL_UNLOCK_VOLUME,
                    None,
                    0,
                    None,
                    0,
                    Some(&mut returned),
                    None,
                )
            };
        }
    }

    fn volume_name(path: &str) -> Result<String> {
        use windows::core::PCWSTR;
        use windows::Win32::Storage::FileSystem::{
            GetVolumeNameForVolumeMountPointW, GetVolumePathNameW,
        };
        let wide: Vec<u16> = path.encode_utf16().chain(Some(0)).collect();
        let mut mount = [0u16; 1024];
        unsafe { GetVolumePathNameW(PCWSTR(wide.as_ptr()), &mut mount) }
            .map_err(|e| NexusError::InvalidPath(format!("{path}: {e}")))?;
        let mut name = [0u16; 128];
        unsafe { GetVolumeNameForVolumeMountPointW(PCWSTR(mount.as_ptr()), &mut name) }
            .map_err(|e| NexusError::InvalidPath(format!("{path}: {e}")))?;
        let end = name.iter().position(|&c| c == 0).unwrap_or(name.len());
        Ok(String::from_utf16_lossy(&name[..end]).to_ascii_lowercase())
    }

    /// True when both paths are on the same volume (mount points and drive aliases included).
    pub fn same_volume(a: &str, b: &str) -> Result<bool> {
        Ok(volume_name(a)? == volume_name(b)?)
    }

    /// Recovers a deleted file into `dest_dir`, which must be on another volume. Never overwrites: a name that
    /// exists gets " (recovered)" / " (recovered 2)"...
    pub fn recover(
        root: &str,
        record: u64,
        expected_name: &str,
        expected_seq: Option<u16>,
        dest_dir: &str,
        ctrl: &BuildControl,
    ) -> Result<RecoverResult> {
        let root = check_root(root)?;
        let dest = destination(dest_dir, Some(&root))?;
        save_recovered(&dest, expected_name, &mut |out| {
            recover_into(&root, record, expected_name, expected_seq, ctrl, out)
        })
    }

    /// Plan D6: the cluster map of an NTFS drive (which clusters files use now) and its cluster size, for the search
    /// of free space by file signature.
    pub(crate) fn ntfs_free_space(root: &str) -> Result<(Bitmap, u64)> {
        let root = check_root(root)?;
        let mft = Mft::open(&root)?;
        Ok((load_bitmap(&mft)?, mft.geo.bytes_per_cluster))
    }
}

#[cfg(windows)]
pub(crate) use volume::{ntfs_free_space, VolumeLock};
#[cfg(windows)]
pub use volume::{recover, recover_into, same_volume, scan};

#[cfg(not(windows))]
pub fn scan(
    _root: &str,
    _opts: &ScanOptions,
    _ctrl: &super::name_index::BuildControl,
) -> Result<ScanReport> {
    Err(NexusError::Windows("only available on Windows".into()))
}

#[cfg(not(windows))]
pub fn same_volume(_a: &str, _b: &str) -> Result<bool> {
    Err(NexusError::Windows("only available on Windows".into()))
}

#[cfg(not(windows))]
pub fn recover(
    _root: &str,
    _record: u64,
    _name: &str,
    _seq: Option<u16>,
    _dest: &str,
    _ctrl: &BuildControl,
) -> Result<RecoverResult> {
    Err(NexusError::Windows("only available on Windows".into()))
}

#[cfg(test)]
mod tests {
    use super::super::mft_raw::{apply_fixups, FILETIME_UNIX_DIFF};
    use super::*;

    enum Data<'a> {
        Resident(&'a [u8]),
        NonResident {
            runs: &'a [u8],
            size: u64,
            flags: u16,
        },
        Missing,
    }

    fn put_resident(r: &mut [u8], off: &mut usize, kind: u32, content: &[u8]) {
        let len = (0x18 + content.len() + 7) & !7;
        r[*off..*off + 4].copy_from_slice(&kind.to_le_bytes());
        r[*off + 4..*off + 8].copy_from_slice(&(len as u32).to_le_bytes());
        r[*off + 0x10..*off + 0x14].copy_from_slice(&(content.len() as u32).to_le_bytes());
        r[*off + 0x14..*off + 0x16].copy_from_slice(&0x18u16.to_le_bytes());
        r[*off + 0x18..*off + 0x18 + content.len()].copy_from_slice(content);
        *off += len;
    }

    /// A 1024-byte record with fixups applied. `names` are (name, namespace).
    fn record(
        in_use: bool,
        seq: u16,
        parent: u64,
        parent_seq: u16,
        names: &[(&str, u8)],
        data: Data,
    ) -> Vec<u8> {
        let mut r = vec![0u8; 1024];
        r[0..4].copy_from_slice(b"FILE");
        r[4..6].copy_from_slice(&0x30u16.to_le_bytes());
        r[6..8].copy_from_slice(&3u16.to_le_bytes());
        r[0x10..0x12].copy_from_slice(&seq.to_le_bytes());
        r[0x14..0x16].copy_from_slice(&0x38u16.to_le_bytes());
        r[0x16..0x18].copy_from_slice(&(in_use as u16).to_le_bytes());
        let mut off = 0x38;
        let mut si = vec![0u8; 0x48];
        let ft: u64 = (1_700_000_000 + FILETIME_UNIX_DIFF as u64) * 10_000_000;
        si[8..16].copy_from_slice(&ft.to_le_bytes());
        si[0x20..0x24].copy_from_slice(&0x20u32.to_le_bytes());
        put_resident(&mut r, &mut off, 0x10, &si);
        for &(n, ns) in names {
            let units: Vec<u16> = n.encode_utf16().collect();
            let mut f = vec![0u8; 0x42 + units.len() * 2];
            f[0..8].copy_from_slice(&(parent | ((parent_seq as u64) << 48)).to_le_bytes());
            f[0x40] = units.len() as u8;
            f[0x41] = ns;
            for (i, u) in units.iter().enumerate() {
                f[0x42 + i * 2..0x44 + i * 2].copy_from_slice(&u.to_le_bytes());
            }
            put_resident(&mut r, &mut off, 0x30, &f);
        }
        match data {
            Data::Resident(c) => put_resident(&mut r, &mut off, 0x80, c),
            Data::NonResident { runs, size, flags } => {
                let len = (0x40 + runs.len() + 7) & !7;
                r[off..off + 4].copy_from_slice(&0x80u32.to_le_bytes());
                r[off + 4..off + 8].copy_from_slice(&(len as u32).to_le_bytes());
                r[off + 8] = 1;
                r[off + 0x0C..off + 0x0E].copy_from_slice(&flags.to_le_bytes());
                r[off + 0x20..off + 0x22].copy_from_slice(&0x40u16.to_le_bytes());
                r[off + 0x30..off + 0x38].copy_from_slice(&size.to_le_bytes());
                r[off + 0x38..off + 0x40].copy_from_slice(&size.to_le_bytes()); // valid data length
                r[off + 0x40..off + 0x40 + runs.len()].copy_from_slice(runs);
                off += len;
            }
            Data::Missing => {}
        }
        r[off..off + 4].copy_from_slice(&0xFFFF_FFFFu32.to_le_bytes());
        r[0x18..0x1C].copy_from_slice(&((off + 8) as u32).to_le_bytes());
        r[0x30..0x32].copy_from_slice(&[0xCD, 0xAB]);
        for i in 1..3 {
            let end = i * 512;
            r[0x30 + i * 2] = r[end - 2];
            r[0x31 + i * 2] = r[end - 1];
            r[end - 2] = 0xCD;
            r[end - 1] = 0xAB;
        }
        assert!(apply_fixups(&mut r));
        r
    }

    fn deleted(names: &[(&str, u8)], data: Data) -> Option<DeletedRecord> {
        parse_deleted(&record(false, 9, 5, 5, names, data))
    }

    #[test]
    fn deleted_records_keep_name_parent_and_data() {
        let live = record(true, 3, 40, 2, &[("a.txt", 1)], Data::Resident(b"hi"));
        assert!(
            parse_deleted(&live).is_none(),
            "in-use records are not deleted files"
        );

        let rec = record(
            false,
            4,
            40,
            2,
            &[("REPORT~1.DOC", 2), ("Report 2024.docx", 1)],
            Data::Resident(b"hello"),
        );
        let d = parse_deleted(&rec).unwrap();
        assert_eq!(
            d.name, "Report 2024.docx",
            "the long name wins over the 8.3 name"
        );
        assert_eq!((d.parent, d.parent_seq, d.seq), (40, 2, 4));
        assert_eq!(d.content, Content::Resident(b"hello".to_vec()));
        assert_eq!(d.modified, 1_700_000_000);
        assert_eq!(d.size(), 5);

        assert_eq!(
            deleted(&[("OLD~1.TXT", 2)], Data::Resident(b""))
                .unwrap()
                .name,
            "OLD~1.TXT"
        );

        // 0x31: 1-byte length, 3-byte offset: 4 clusters at 0x1000; then a sparse run of 2 clusters.
        let runs = [0x31, 0x04, 0x00, 0x10, 0x00, 0x01, 0x02, 0x00];
        let big = deleted(
            &[("big.bin", 1)],
            Data::NonResident {
                runs: &runs,
                size: 20_000,
                flags: 0,
            },
        )
        .unwrap();
        assert_eq!(
            big.content,
            Content::Runs {
                runs: vec![(Some(0x1000), 4), (None, 2)],
                size: 20_000,
                valid: 20_000
            }
        );
        let packed = deleted(
            &[("c.bin", 1)],
            Data::NonResident {
                runs: &runs,
                size: 1,
                flags: 1,
            },
        )
        .unwrap();
        assert!(matches!(packed.content, Content::Unsupported(w) if w.contains("compressed")));
        let efs = deleted(
            &[("e.bin", 1)],
            Data::NonResident {
                runs: &runs,
                size: 1,
                flags: 0x4000,
            },
        )
        .unwrap();
        assert!(matches!(efs.content, Content::Unsupported(w) if w.contains("encrypted")));
        assert!(matches!(
            deleted(&[("n.bin", 1)], Data::Missing).unwrap().content,
            Content::Unsupported(_)
        ));
        assert!(
            deleted(&[], Data::Missing).is_none(),
            "no name, nothing to list"
        );
    }

    #[test]
    fn verdict_counts_clusters_now_used_by_other_files() {
        let bitmap = Bitmap(vec![0b0000_0110, 0x00]); // clusters 1 and 2 in use
        let runs = |r: Vec<(Option<u64>, u64)>, size| Content::Runs {
            runs: r,
            size,
            valid: size,
        };
        assert_eq!(
            assess(&runs(vec![(Some(8), 4)], 4 * 4096), 4096, &bitmap),
            (Verdict::Recoverable, 0, 4)
        );
        assert_eq!(
            assess(&runs(vec![(Some(0), 4)], 4 * 4096), 4096, &bitmap),
            (Verdict::Partial, 2, 4)
        );
        assert_eq!(
            assess(&runs(vec![(Some(1), 2)], 8000), 4096, &bitmap),
            (Verdict::Overwritten, 2, 2)
        );
        // Only the clusters the size needs count: cluster 1 lies past the end of a one-cluster file.
        assert_eq!(
            assess(&runs(vec![(Some(0), 3)], 100), 4096, &bitmap),
            (Verdict::Recoverable, 0, 1)
        );
        // Sparse clusters are fine; a list shorter than the size is not.
        assert_eq!(
            assess(
                &runs(vec![(None, 2), (Some(9), 1)], 3 * 4096),
                4096,
                &bitmap
            ),
            (Verdict::Recoverable, 0, 1)
        );
        assert_eq!(
            assess(&runs(vec![(Some(9), 1)], 3 * 4096), 4096, &bitmap).0,
            Verdict::Unsupported
        );
        // Past the end of the bitmap counts as used.
        assert_eq!(
            assess(&runs(vec![(Some(1000), 1)], 1), 4096, &bitmap).0,
            Verdict::Overwritten
        );
        assert_eq!(
            assess(&Content::Resident(vec![1]), 4096, &bitmap).0,
            Verdict::Recoverable
        );
    }

    fn folder(seq: u16, parent: u64, parent_seq: Option<u16>, name: &str, deleted: bool) -> Folder {
        Folder {
            seq,
            parent,
            parent_seq,
            name: name.into(),
            deleted,
        }
    }

    #[test]
    fn paths_follow_live_and_deleted_folders_and_stop_at_reused_ones() {
        let mut f = HashMap::new();
        f.insert(30, folder(2, 5, None, "Users", false));
        f.insert(40, folder(7, 30, None, "Me", false));
        f.insert(50, folder(4, 40, Some(7), "Old project", true)); // freed: header seq is 3 + 1
        assert_eq!(
            resolve_path("C:", 40, 7, "a.txt", &f),
            (r"C:\Users\Me\a.txt".into(), true, false)
        );
        assert_eq!(
            resolve_path(r"C:\", 50, 3, "b.txt", &f),
            (r"C:\Users\Me\Old project\b.txt".into(), true, true)
        );
        // The folder record was reused (its sequence moved on): the old path is unknown.
        assert_eq!(
            resolve_path("C:", 40, 6, "c.txt", &f),
            (r"C:\<unknown folder>\c.txt".into(), false, false)
        );
        assert!(!resolve_path("C:", 99, 1, "d.txt", &f).1);
        assert_eq!(
            resolve_path("C:", 5, 5, "e.txt", &f),
            (r"C:\e.txt".into(), true, false)
        );
        // A cycle never hangs.
        let mut cycle = HashMap::new();
        cycle.insert(60, folder(1, 61, None, "x", false));
        cycle.insert(61, folder(1, 60, None, "y", false));
        assert!(!resolve_path("C:", 60, 1, "z", &cycle).1);
    }

    #[test]
    fn the_packed_folder_table_resolves_paths_as_the_map_does() {
        let entries = [
            (30, folder(2, 5, None, "Users", false)),
            (40, folder(7, 30, None, "Me", false)),
            (50, folder(4, 40, Some(7), "Old project ü", true)),
            (60, folder(1, 61, None, "x", false)),
            (61, folder(1, 60, None, "y", false)),
        ];
        let map: HashMap<u64, Folder> = entries.iter().cloned().collect();
        let asks = [
            (40, 7, "a.txt"),
            (50, 3, "b.txt"),
            (40, 6, "c.txt"),
            (99, 1, "d.txt"),
            (5, 5, "e.txt"),
            (60, 1, "z"),
        ];
        let check = |table: &FolderTable| {
            for (parent, seq, name) in asks {
                assert_eq!(
                    resolve_path("C:", parent, seq, name, table),
                    resolve_path("C:", parent, seq, name, &map),
                    "{name}"
                );
            }
            assert!(table.folder(45).is_none());
        };

        // In record order, as the file table is read.
        let mut table = FolderTable::with_capacity(2);
        entries
            .iter()
            .for_each(|(r, f)| table.insert(*r, f.clone()));
        table.finish();
        assert_eq!(table.len(), 5);
        check(&table);

        // Out of order, and a record added twice: sorted by `finish`, the last entry for a record kept.
        let mut table = FolderTable::default();
        table.insert(40, folder(9, 1, None, "stale", false));
        entries
            .iter()
            .rev()
            .for_each(|(r, f)| table.insert(*r, f.clone()));
        table.finish();
        assert_eq!(table.len(), 5);
        check(&table);
    }

    #[test]
    fn a_report_kept_to_its_limit_as_it_goes_lists_what_one_sort_of_everything_does() {
        let rec = |n: u64| DeletedRecord {
            seq: 4,
            is_dir: false,
            // Many equal names and times, so the order of ties is tested too.
            name: format!("f{}.txt", n % 7),
            parent: 5,
            parent_seq: 1,
            attrs: 0,
            modified: (n % 13) as i64,
            content: Content::Runs {
                runs: vec![(Some(1), 1)],
                size: 10,
                valid: 10,
            },
        };
        let all: Vec<_> = (100..6100).map(|n| (n, rec(n))).collect();
        let folders: HashMap<u64, Folder> = HashMap::new();
        let bitmap = Bitmap(vec![0, 0]);
        for limit in [1, 10, 500, 5999, 6000, 7000] {
            let opts = ScanOptions {
                limit,
                include_overwritten: true,
                ..Default::default()
            };
            let report = build_report(
                "D:",
                all.clone(),
                &folders,
                &bitmap,
                4096,
                &opts,
                &mut |_| Blank::None,
            );
            // One stable sort of everything, as the report did before it kept only `limit` as it went.
            let mut expected: Vec<_> = all
                .iter()
                .map(|(n, r)| (*n, r.modified, format!(r"D:\{}", r.name)))
                .collect();
            expected.sort_by(|a, b| b.1.cmp(&a.1).then(a.2.cmp(&b.2)));
            expected.truncate(limit);
            let got: Vec<_> = report
                .files
                .iter()
                .map(|f| (f.record, f.modified, f.path.clone()))
                .collect();
            assert_eq!(got, expected, "limit {limit}");
            assert_eq!(report.total, 6000);
            assert_eq!(report.truncated, limit < 6000);
        }
    }

    #[test]
    fn the_since_test_used_while_reading_matches_the_report() {
        let rec = |modified: i64| DeletedRecord {
            seq: 4,
            is_dir: false,
            name: "a.txt".into(),
            parent: 5,
            parent_seq: 1,
            attrs: 0,
            modified,
            content: Content::Resident(Vec::new()),
        };
        let covered = Deletions::from_changes(
            &[change(20, 3, 800, "a.txt"), change(21, 3, 100, "a.txt")],
            Some(50),
        );
        let short = Deletions::from_changes(&[change(20, 3, 800, "a.txt")], Some(700));
        assert!(deleted_since(None, Some(&covered), 21, &rec(0)));
        assert!(deleted_since(Some(500), Some(&covered), 20, &rec(0))); // dated inside the window
        assert!(!deleted_since(Some(500), Some(&covered), 21, &rec(0))); // dated before it
        assert!(!deleted_since(Some(500), Some(&covered), 22, &rec(10))); // undated, journal covers the window
        assert!(deleted_since(Some(500), Some(&covered), 22, &rec(900))); // undated but modified inside it
        assert!(deleted_since(Some(500), Some(&short), 22, &rec(10))); // journal starts inside the window
        assert!(deleted_since(Some(500), None, 22, &rec(10))); // no journal: kept, time unknown
    }

    #[test]
    fn copy_reads_runs_in_order_with_sparse_zeros_and_cuts_at_the_size() {
        let bpc = 16u64;
        let disk: Vec<u8> = (0..16 * 64).map(|i| (i / 16) as u8).collect();
        let mut read = |off: u64, buf: &mut [u8]| {
            buf.copy_from_slice(&disk[off as usize..off as usize + buf.len()]);
            Ok(())
        };
        let mut out = Vec::new();
        let runs = [(Some(10), 2), (None, 1), (Some(3), 1)];
        let free = |_: u64| false;
        assert_eq!(
            copy_runs(&mut read, &runs, 60, 60, bpc, &free, &mut out).unwrap(),
            CopyStats {
                bytes: 60,
                clusters: 3,
                blank: 0,
                skipped: 0
            }
        );
        let mut want = vec![10u8; 16];
        want.extend([11u8; 16]);
        want.extend([0u8; 16]);
        want.extend([3u8; 12]);
        assert_eq!(out, want);
        assert!(
            copy_runs(
                &mut read,
                &[(Some(1), 1)],
                40,
                40,
                bpc,
                &free,
                &mut Vec::new()
            )
            .is_err(),
            "runs shorter than the size"
        );
    }

    #[test]
    fn copy_writes_zeros_for_clusters_other_files_own_and_past_the_valid_data() {
        let bpc = 16u64;
        let disk: Vec<u8> = (0..16 * 64).map(|i| (i / 16) as u8).collect();
        let mut reads = Vec::new();
        let mut read = |off: u64, buf: &mut [u8]| {
            reads.push(off / 16);
            buf.copy_from_slice(&disk[off as usize..off as usize + buf.len()]);
            Ok(())
        };
        let mut out = Vec::new();
        // Clusters 10, 11, 12, 13; 11 belongs to another file now; only the first 40 bytes were ever written.
        let stats = copy_runs(
            &mut read,
            &[(Some(10), 4)],
            64,
            40,
            bpc,
            &|c| c == 11,
            &mut out,
        )
        .unwrap();
        assert_eq!(
            reads,
            [10, 12],
            "the taken cluster and the never-written one are not read"
        );
        assert_eq!((stats.clusters, stats.skipped, stats.bytes), (2, 1, 64));
        let mut want = vec![10u8; 16];
        want.extend([0u8; 16]); // taken: zeros, never the other file's data
        want.extend([12u8; 8]); // valid up to byte 40
        want.extend([0u8; 8]);
        want.extend([0u8; 16]); // past the valid data
        assert_eq!(out, want);
    }

    #[test]
    fn report_filters_sorts_and_hides_overwritten_files_unless_asked() {
        let rec = |name: &str, modified: i64, lcn: u64| DeletedRecord {
            seq: 2,
            is_dir: false,
            name: name.into(),
            parent: 5,
            parent_seq: 5,
            attrs: 0,
            modified,
            content: Content::Runs {
                runs: vec![(Some(lcn), 1)],
                size: 10,
                valid: 10,
            },
        };
        let mut dir = rec("Folder", 9, 0);
        dir.is_dir = true;
        let all = vec![
            (20, rec("old.txt", 1, 8)),
            (21, rec("new.txt", 3, 9)),
            (22, rec("gone.txt", 2, 0)),
            (23, dir),
        ];
        let bitmap = Bitmap(vec![0b1, 0]); // cluster 0 is in use again
        let none = HashMap::new();
        let opts = ScanOptions {
            limit: 10,
            ..Default::default()
        };
        let r = build_report("D:", all.clone(), &none, &bitmap, 4096, &opts, &mut |_| {
            Blank::None
        });
        let names: Vec<&str> = r.files.iter().map(|f| f.name.as_str()).collect();
        assert_eq!(
            names,
            ["new.txt", "old.txt"],
            "newest first, overwritten and folders hidden"
        );
        assert_eq!((r.total, r.truncated, r.root.as_str()), (2, false, r"D:\"));
        assert_eq!(r.files[0].path, r"D:\new.txt");

        let with_gone = ScanOptions {
            include_overwritten: true,
            limit: 1,
            ..Default::default()
        };
        let r = build_report(
            "D:",
            all.clone(),
            &none,
            &bitmap,
            4096,
            &with_gone,
            &mut |_| Blank::None,
        );
        assert_eq!((r.total, r.truncated, r.files.len()), (3, true, 1));

        let q = ScanOptions {
            query: "OLD".into(),
            limit: 10,
            ..Default::default()
        };
        let r = build_report("D:", all.clone(), &none, &bitmap, 4096, &q, &mut |_| {
            Blank::None
        });
        assert_eq!(r.files.len(), 1);
        assert_eq!(r.files[0].record, 20);
    }

    fn change(record: u64, seq: u16, time: i64, name: &str) -> UsnChange {
        UsnChange {
            frn: record,
            seq,
            parent: 5,
            reason: super::super::usn::REASON_FILE_DELETE,
            attrs: 0x20,
            name: name.into(),
            time,
        }
    }

    #[test]
    fn deletion_times_match_record_sequence_number_and_name() {
        let d = Deletions::from_changes(
            &[
                change(40, 3, 1_000, "Report.docx"),
                change(40, 3, 1_500, "report.docx"), // the same file again: the later time wins
                change(41, 7, 2_000, "old.txt"),     // an earlier file in record 41
                change(42, 2, 3_000, "a.txt"),
            ],
            Some(500),
        );
        // NTFS increments the sequence number when it frees the record: header 4 is the file the journal calls 3.
        assert_eq!(d.time_of(40, 4, "report.DOCX"), Some(1_500), "any case");
        assert_eq!(
            d.time_of(40, 3, "report.docx"),
            Some(1_500),
            "the same number too"
        );
        assert_eq!(
            d.time_of(41, 9, "old.txt"),
            None,
            "another file used the record since"
        );
        assert_eq!(d.time_of(42, 3, "b.txt"), None, "another name");
        assert_eq!(d.time_of(99, 1, "a.txt"), None);
        assert!(d.covers(500) && d.covers(900) && !d.covers(499));
        assert!(
            !Deletions::default().covers(0),
            "no journal reaches back nowhere"
        );
    }

    #[test]
    fn recent_report_keeps_files_deleted_since_newest_first_and_hides_churn() {
        let rec = |name: &str, parent: u64, modified: i64| DeletedRecord {
            seq: 4,
            is_dir: false,
            name: name.into(),
            parent,
            parent_seq: 1,
            attrs: 0,
            modified,
            content: Content::Runs {
                runs: vec![(Some(1), 1)],
                size: 10,
                valid: 10,
            },
        };
        let mut folders = HashMap::new();
        folders.insert(60, folder(1, ROOT_RECORD, None, "Users", false));
        folders.insert(61, folder(1, 60, Some(1), "AppData", false));
        let all = vec![
            (20, rec("yesterday.txt", 5, 10)),
            (21, rec("last-week.txt", 5, 10)), // deleted before the window
            (22, rec("an-hour-ago.txt", 5, 10)),
            (23, rec("undated-old.txt", 5, 10)), // not in the journal, modified long ago
            (24, rec("undated-new.txt", 5, 900)), // not in the journal, but modified inside the window
            (25, rec("cache.bin", 61, 10)),       // dated, but app data
        ];
        let changes = [
            change(20, 3, 800, "yesterday.txt"),
            change(21, 3, 100, "last-week.txt"),
            change(22, 3, 950, "an-hour-ago.txt"),
            change(25, 3, 990, "cache.bin"),
        ];
        let bitmap = Bitmap(vec![0, 0]);
        let opts = ScanOptions {
            limit: 10,
            since: Some(500),
            my_files_only: true,
            ..Default::default()
        };
        let names = |d: &Deletions, o: &ScanOptions| {
            build_report_until(
                "D:",
                all.clone(),
                &folders,
                &bitmap,
                4096,
                o,
                Some(d),
                &mut |_| Blank::None,
                &|| false,
            )
            .files
            .into_iter()
            .map(|f| (f.name, f.deleted))
            .collect::<Vec<_>>()
        };

        // The journal reaches back past the window: an undated file was deleted before it, unless it was
        // modified inside it.
        let covered = Deletions::from_changes(&changes, Some(50));
        assert_eq!(
            names(&covered, &opts),
            [
                ("an-hour-ago.txt".to_string(), Some(950)),
                ("yesterday.txt".to_string(), Some(800)),
                ("undated-new.txt".to_string(), None),
            ]
        );

        // The journal starts inside the window: undated files may be recent, so they stay (time unknown), after
        // the dated ones.
        let short = Deletions::from_changes(&changes, Some(700));
        let got = names(&short, &opts);
        assert_eq!(got.len(), 4);
        assert_eq!(got[0].0, "an-hour-ago.txt");
        assert_eq!(got[1].0, "yesterday.txt");
        assert_eq!(
            got[2],
            ("undated-new.txt".to_string(), None),
            "newest change first"
        );
        assert_eq!(got[3], ("undated-old.txt".to_string(), None));

        // Without the churn filter the app-data file is listed too.
        let everything = ScanOptions {
            my_files_only: false,
            ..opts.clone()
        };
        assert_eq!(
            names(&covered, &everything)[0],
            ("cache.bin".to_string(), Some(990))
        );
    }

    #[test]
    fn blank_clusters_and_samples() {
        assert!(blank(&[0u8; 4096]));
        assert!(blank(&[0xFFu8; 4096]));
        assert!(!blank(&[0x41u8; 16]), "a cluster of one other byte is data");
        let mut mixed = vec![0xFFu8; 4096];
        mixed[4000] = 1;
        assert!(!blank(&mixed));
        assert!(!blank(&[]));

        // 10 clusters needed: 4 at 100, 2 sparse, 6 at 500 (the last 2 past the size).
        let runs = [(Some(100), 4), (None, 2), (Some(500), 6)];
        assert_eq!(sample_clusters(&runs, 10 * 4096, 4096), vec![100, 500, 503]);
        assert_eq!(sample_clusters(&[(Some(7), 1)], 10, 4096), vec![7]);
        assert!(sample_clusters(&[(None, 3)], 3 * 4096, 4096).is_empty());
    }

    #[test]
    fn listed_files_whose_space_reads_blank_get_a_trim_warning_and_stay_recoverable() {
        let rec = |name: &str, lcn: u64| DeletedRecord {
            seq: 2,
            is_dir: false,
            name: name.into(),
            parent: 5,
            parent_seq: 5,
            attrs: 0,
            modified: lcn as i64,
            content: Content::Runs {
                runs: vec![(Some(lcn), 1)],
                size: 10,
                valid: 10,
            },
        };
        let all = vec![
            (1, rec("kept.txt", 10)),
            (2, rec("trimmed.txt", 11)),
            (3, rec("half.txt", 12)),
            (4, rec("big.txt", 13)),
        ];
        let opts = ScanOptions {
            limit: 10,
            ..Default::default()
        };
        let mut probed = Vec::new();
        let r = build_report(
            "D:",
            all,
            &HashMap::new(),
            &Bitmap(vec![0, 0]),
            4096,
            &opts,
            &mut |c| {
                probed.push(c.clone());
                match c {
                    Content::Runs { runs, .. } if runs[0].0 == Some(11) => {
                        Blank::All { complete: true }
                    }
                    Content::Runs { runs, .. } if runs[0].0 == Some(13) => {
                        Blank::All { complete: false }
                    }
                    Content::Runs { runs, .. } if runs[0].0 == Some(12) => Blank::Some,
                    _ => Blank::None,
                }
            },
        );
        let by_name = |n: &str| r.files.iter().find(|f| f.name == n).unwrap();
        assert_eq!(
            by_name("trimmed.txt").verdict,
            Verdict::Recoverable,
            "blank bytes alone do not prove an erase"
        );
        assert!(by_name("trimmed.txt")
            .reason
            .as_deref()
            .unwrap()
            .contains("TRIM"));
        assert_eq!(by_name("half.txt").verdict, Verdict::Partial);
        assert!(by_name("half.txt")
            .reason
            .as_deref()
            .unwrap()
            .contains("TRIM"));
        assert_eq!(by_name("kept.txt").verdict, Verdict::Recoverable);
        // Blank samples that are not all of the file's clusters are only a warning: it can still be recovered.
        assert_eq!(by_name("big.txt").verdict, Verdict::Recoverable);
        assert!(by_name("big.txt")
            .reason
            .as_deref()
            .unwrap()
            .contains("may have erased"));
        assert_eq!(probed.len(), 4);
        assert_eq!(
            by_name("kept.txt").seq,
            2,
            "the record's sequence number is listed for recovery"
        );

        // The copy counts blank clusters (the verdict then says to check the copy).
        let mut read = |_: u64, buf: &mut [u8]| {
            buf.fill(0xFF);
            Ok(())
        };
        let stats = copy_runs(
            &mut read,
            &[(Some(1), 2)],
            5000,
            5000,
            4096,
            &|_| false,
            &mut Vec::new(),
        )
        .unwrap();
        assert_eq!((stats.clusters, stats.blank), (2, 2));
    }

    #[test]
    fn recovered_names_are_valid_windows_names() {
        assert_eq!(safe_name("a<b>:c?.txt"), "a_b__c_.txt");
        assert_eq!(safe_name("trailing. "), "trailing");
        assert_eq!(safe_name("..."), "recovered");
    }

    #[cfg(windows)]
    #[test]
    fn the_same_drive_is_recognized_however_it_is_written() {
        let temp = std::env::temp_dir();
        let t = temp.to_string_lossy();
        let drive = format!("{}\\", &t[..2]);
        assert!(same_volume(&drive, &t).unwrap());
        assert!(same_volume(&drive.to_lowercase(), &t).unwrap());
    }

    #[cfg(windows)]
    #[test]
    fn recovery_refuses_the_same_drive_and_writes_nothing() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path().to_string_lossy().into_owned();
        let err = recover(&p[..2], 1_000_000, "x.txt", None, &p, &Default::default())
            .unwrap_err()
            .to_string();
        assert!(err.contains("another drive"), "{err}");
        assert_eq!(std::fs::read_dir(dir.path()).unwrap().count(), 0);
        assert!(recover("not a drive", 1, "x", None, &p, &Default::default()).is_err());
    }

    /// Plan B4: on a drive nothing else is using, recovery locks the drive for the copy and says so; on the Windows
    /// drive it never tries. Needs Administrator rights and an idle NTFS test drive (a small virtual disk):
    /// `WFS_IDLE_TEST_DRIVE=V: cargo test --release -- --ignored recovery_locks_an_idle_drive`.
    #[cfg(windows)]
    #[test]
    #[ignore]
    fn recovery_locks_an_idle_drive() {
        use std::io::Write as _;
        let drive = std::env::var("WFS_IDLE_TEST_DRIVE").expect("WFS_IDLE_TEST_DRIVE=V:");
        let name = format!("wfs-lock-{}.bin", std::process::id());
        let path = format!(r"{drive}\{name}");
        let data: Vec<u8> = (0..300_000u32)
            .map(|i| (i.wrapping_mul(2_654_435_761) >> 11) as u8)
            .collect();
        {
            let mut f = std::fs::File::create(&path).unwrap();
            f.write_all(&data).unwrap();
            f.sync_all().unwrap();
        }
        let record = super::super::usn::file_reference(&path).unwrap().unwrap() & MASK;
        std::fs::remove_file(&path).unwrap();
        let opts = ScanOptions {
            query: name.clone(),
            limit: 10,
            include_overwritten: true,
            ..Default::default()
        };
        let report = scan(&drive, &opts, &Default::default()).unwrap();
        let f = report
            .files
            .iter()
            .find(|f| f.record == record)
            .expect("the deleted file is listed");
        let mut back = Vec::new();
        let r = recover_into(
            &drive,
            f.record,
            &name,
            Some(f.seq),
            &Default::default(),
            &mut back,
        )
        .unwrap();
        assert!(r.drive_locked, "an idle drive is locked for the copy");
        assert_eq!(r.verdict, Verdict::Recoverable);
        assert!(back == data, "the copy matches the deleted file");
        // The lock ended with the copy: the drive can be written again.
        std::fs::write(format!(r"{drive}\after-{name}"), b"ok").unwrap();
        std::fs::remove_file(format!(r"{drive}\after-{name}")).unwrap();

        // The Windows drive is never locked.
        let system = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".into());
        let volume = super::super::mft_raw::open_volume(&format!(r"{system}\")).unwrap();
        assert!(volume::VolumeLock::try_lock(&volume, &format!(r"{system}\")).is_none());
    }

    /// Z8: files just deleted are listed with their deletion time from the change journal. Needs Administrator
    /// rights: `cargo test --release -- --ignored deletion_times_come_from_the_journal`.
    #[cfg(windows)]
    #[test]
    #[ignore]
    fn deletion_times_come_from_the_journal() {
        let dir = tempfile::tempdir().unwrap();
        let prefix = format!("wfs-recent-{}-", std::process::id());
        let now = || {
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_secs() as i64
        };
        let before = now();
        // All made first, then all deleted: NTFS gives a new file the lowest free record, so deleting each one at
        // once would let the next file take its record.
        let mut records = Vec::new();
        let mut paths = Vec::new();
        for n in 0..16 {
            let path = dir.path().join(format!("{prefix}{n}.txt"));
            std::fs::write(&path, format!("recent {n}").repeat(200)).unwrap();
            records.push(
                super::super::usn::file_reference(path.to_str().unwrap())
                    .unwrap()
                    .unwrap()
                    & MASK,
            );
            paths.push(path);
        }
        for path in &paths {
            std::fs::remove_file(path).unwrap();
        }
        let after = now();
        let root = dir.path().to_string_lossy()[..2].to_string();
        let opts = ScanOptions {
            query: prefix.clone(),
            limit: 100,
            include_overwritten: true,
            since: Some(before - 3600),
            my_files_only: false,
        };
        let report = scan(&root, &opts, &Default::default()).unwrap();
        assert!(report.journal_error.is_none(), "{:?}", report.journal_error);
        assert!(report.journal_from.is_some_and(|t| t <= before));
        let ours: Vec<_> = report
            .files
            .iter()
            .filter(|f| records.contains(&f.record))
            .collect();
        assert!(!ours.is_empty(), "some records are not reused yet");
        for f in ours {
            let t = f.deleted.unwrap_or_else(|| panic!("{} is dated", f.name));
            assert!(t >= before - 2 && t <= after + 2, "{}: {t}", f.name);
        }
    }

    /// Deletes real files on the system drive and reads them back from the drive table. Other programs reuse
    /// freed records quickly and SSDs erase freed space (TRIM), so 64 files are deleted: each one still listed
    /// must read back exactly or be refused, never returned as garbage.
    /// Needs Administrator rights: `cargo test --release -- --ignored deleted_files_on_disk`.
    #[cfg(windows)]
    #[test]
    #[ignore]
    fn deleted_files_on_disk_are_listed_and_read_back() {
        use std::io::Write as _;
        let dir = tempfile::tempdir().unwrap();
        let prefix = format!("wfs-undelete-{}-", std::process::id());
        let mut made = HashMap::new();
        for n in 0..64u32 {
            let name = format!("{prefix}{n}.bin");
            let path = dir.path().join(&name);
            let data: Vec<u8> = (0..70_000u32)
                .map(|i| (i.wrapping_add(n * 7919).wrapping_mul(2_654_435_761) >> 13) as u8)
                .collect();
            let mut f = std::fs::File::create(&path).unwrap();
            f.write_all(&data).unwrap();
            f.sync_all().unwrap();
            drop(f);
            let record = super::super::usn::file_reference(path.to_str().unwrap())
                .unwrap()
                .unwrap()
                & MASK;
            made.insert(record, (name, data, path));
        }
        for (_, _, path) in made.values() {
            std::fs::remove_file(path).unwrap();
        }
        let root = dir.path().to_string_lossy()[..2].to_string();
        let opts = ScanOptions {
            query: prefix.clone(),
            limit: 1000,
            include_overwritten: true,
            ..Default::default()
        };
        let report = scan(&root, &opts, &Default::default()).unwrap();
        assert!(report.records_scanned > 1000);
        let (mut read_back, mut erased) = (0, 0);
        for f in &report.files {
            let Some((name, data, _)) = made.get(&f.record) else {
                continue;
            };
            assert_eq!(&f.name, name);
            assert_eq!(f.size, data.len() as u64);
            assert!(f.folder_known, "{}", f.path);
            assert!(f.path.ends_with(name.as_str()), "{}", f.path);
            let mut back = Vec::new();
            match recover_into(
                &root,
                f.record,
                name,
                Some(f.seq),
                &Default::default(),
                &mut back,
            ) {
                Ok(r) if r.verdict == Verdict::Recoverable => {
                    assert_eq!(r.bytes, data.len() as u64);
                    assert!(
                        back == *data,
                        "{name}: a copy reported whole matches exactly"
                    );
                    read_back += 1;
                }
                // Clusters reused or blanked between the delete and the copy: reported, never silent.
                Ok(r) => {
                    assert!(r.reused_clusters + r.blank_clusters > 0, "{name}: {r:?}");
                    erased += 1;
                }
                Err(e) => {
                    let e = e.to_string();
                    assert!(
                        e.contains("reused")
                            || e.contains("TRIM")
                            || e.contains("belongs to other files")
                            || e.contains("could not be read (it may be damaged)")
                            || e.contains("the drive was in use"),
                        "{name}: {e}"
                    );
                    erased += e.contains("TRIM") as usize;
                }
            }
        }
        eprintln!(
            "listed {}, read back {read_back}, erased by TRIM {erased}",
            report.files.len()
        );
        assert!(!report.files.is_empty(), "the deleted files are listed");
        // On a busy drive every record or cluster can be reused before recovery: those are allowed refusals, not
        // failures. Copies reported whole are checked byte for byte above.
        if read_back + erased == 0 {
            eprintln!("note: this run had no readable copies, so recovery of whole files was not exercised");
        }
        let any = *made.keys().next().unwrap();
        assert!(recover_into(
            &root,
            any,
            "another name.bin",
            None,
            &Default::default(),
            &mut Vec::new()
        )
        .is_err());
    }

    #[test]
    fn the_probe_walks_stop_at_a_cancel_even_in_reused_space_and_in_the_second_walk() {
        use std::cell::Cell;
        let bpc = 4096u64;
        // Three million clusters, all taken by other files (past the end of the bitmap counts as taken).
        let reused = [(Some(100u64), 3_000_000u64)];
        let size = 3_000_000 * bpc;
        let none = Bitmap(Vec::new());
        assert_eq!(
            probe_samples(&reused, size, size, bpc, &none, &|| true),
            (Vec::new(), 0)
        );
        let asked = Cell::new(0u32);
        let count = || {
            asked.set(asked.get() + 1);
            false
        };
        assert_eq!(probe_samples(&reused, size, size, bpc, &none, &count).1, 0);
        assert!(asked.get() >= 2, "stop is asked inside a long reused run");

        // All free: a cancel that arrives during the second walk gives no samples either.
        let free = Bitmap(vec![0u8; 3_000_200 / 8 + 1]);
        let (samples, readable) = probe_samples(&reused, size, size, bpc, &free, &|| false);
        assert_eq!((samples.len(), readable), (3, 3_000_000));
        assert_eq!(samples[0], (100, 4096));
        assert_eq!(samples[2], (100 + 2_999_999, 4096));
        asked.set(0);
        let second = || {
            asked.set(asked.get() + 1);
            asked.get() > 2 // the first walk asks twice
        };
        assert_eq!(
            probe_samples(&reused, size, size, bpc, &free, &second),
            (Vec::new(), 0)
        );
    }

    #[test]
    fn the_blank_probe_reads_only_free_clusters_with_written_bytes() {
        let bitmap = Bitmap(vec![0b0000_0100, 0x00]); // cluster 2 taken by another file

        // Clusters 1, 2, 3 (one taken), then a sparse run; 10,000 bytes, 9,000 written: the last cluster read has
        // 9000 - 2 * 4096 = 808 written bytes.
        let runs = [(Some(1), 3), (None, 1)];
        let r: Vec<_> = readable_data(&runs, 10_000, 9_000, 4096, &bitmap).collect();
        assert_eq!(r, [(1, 4096), (3, 808)]);
        let (samples, count) = probe_samples(&runs, 10_000, 9_000, 4096, &bitmap, &|| false);
        assert_eq!(
            (samples, count),
            (r, 2),
            "two clusters: both sampled, so the probe is complete"
        );

        // A long file: first, middle and last of its readable clusters, none stored in between.
        let free = Bitmap(vec![0; 64]);
        let (samples, count) = probe_samples(
            &[(Some(100), 201)],
            201 * 4096,
            201 * 4096,
            4096,
            &free,
            &|| false,
        );
        assert_eq!(count, 201);
        assert_eq!(
            samples.iter().map(|s| s.0).collect::<Vec<_>>(),
            [100, 200, 300]
        );
        assert_eq!(
            probe_samples(&[(Some(1), 2)], 8192, 0, 4096, &bitmap, &|| false),
            (Vec::new(), 0),
            "nothing written: nothing to read"
        );
    }

    #[test]
    fn only_clusters_with_written_data_count_as_reused() {
        let bitmap = Bitmap(vec![0b0000_0011, 0x00]); // clusters 0 and 1 in use by other files now
        let never_written = Content::Runs {
            runs: vec![(Some(0), 2)],
            size: 8000,
            valid: 0,
        };
        assert_eq!(
            assess(&never_written, 4096, &bitmap),
            (Verdict::Recoverable, 0, 0),
            "all zeros, no cluster needed"
        );
        let half = Content::Runs {
            runs: vec![(Some(4), 1), (Some(1), 1)],
            size: 8000,
            valid: 4096,
        };
        assert_eq!(
            assess(&half, 4096, &bitmap),
            (Verdict::Recoverable, 0, 1),
            "the taken cluster holds no data"
        );
        let taken = Content::Runs {
            runs: vec![(Some(1), 1), (Some(4), 1)],
            size: 8000,
            valid: 8000,
        };
        assert_eq!(assess(&taken, 4096, &bitmap), (Verdict::Partial, 1, 2));
        assert_eq!(
            data_clusters(
                &[(Some(10), 2), (None, 1), (Some(20), 3)],
                6 * 4096,
                4 * 4096,
                4096
            )
            .collect::<Vec<_>>(),
            [10, 11, 20],
            "sparse runs have no clusters; clusters past the valid data are not read"
        );
    }
}
