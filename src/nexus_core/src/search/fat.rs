//! Plan D5: deleted files on FAT32 and exFAT drives (USB sticks, memory cards) and on disk images of them.
//!
//! FAT32 marks a deleted folder entry by writing 0xE5 over the first byte of its short name and frees the file's
//! clusters in the FAT (the chain is zeroed). exFAT clears the in-use bit of every entry of the file's entry set
//! (File, Stream Extension, File Name) and of its clusters in the allocation bitmap. Both leave the name, size, time
//! and first cluster in the folder, so the file is listed with a chance of recovery: its clusters are taken to follow
//! one another from the first one (what a card written by a camera nearly always holds; an exFAT file marked
//! "no FAT chain" is contiguous by definition) and the chance is good when all of them are still free.
//!
//! Read-only: the drive is opened for reading (needs Administrator rights) and recovered files go to a folder on
//! another drive, never this one. A disk image file (a copy of a card made with a disk imaging tool, with or without
//! its partition table) is read the same way; nothing is ever written to it.

use super::name_index::BuildControl;
use super::undelete::{
    blank, build_report_until, destination, probe_samples, recover_content, save_recovered, Bitmap,
    Blank, Content, DeletedRecord, Deletions, Folder, RecoverResult, ScanOptions, ScanReport,
    ROOT_RECORD,
};
use crate::{NexusError, Result};
use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::sync::atomic::Ordering;

/// Largest folder read (exFAT allows 256 MB folders; real ones are far smaller).
const MAX_DIR_BYTES: u64 = 64 << 20;
/// Clusters read from a deleted folder whose chain is gone (its entries end at the first unused entry).
const DELETED_DIR_CLUSTERS: u64 = 16;
const MAX_DEPTH: usize = 64;

/// Where the bytes come from: a drive opened for reading, or a disk image file.
pub struct Source {
    file: File,
    /// Where the volume starts in the file (a partition of a whole-disk image).
    base: u64,
    /// Reads are rounded out to this: raw drive reads must start and end on a sector.
    align: u64,
    /// Bytes of the volume (from `base`).
    pub len: u64,
    /// `E:\` for a drive, the image path for an image.
    pub root: String,
    /// The drive (`E:\`) when this is one; None for an image.
    pub drive: Option<String>,
}

/// `E:\` for `E:`, `e:\` or `E:/`; None for anything else.
pub fn drive_root(root: &str) -> Option<String> {
    let r = root.trim();
    let b = r.as_bytes();
    let ok = (b.len() == 2 || (b.len() == 3 && (b[2] == b'\\' || b[2] == b'/')))
        && b[0].is_ascii_alphabetic()
        && b[1] == b':';
    ok.then(|| format!("{}:\\", (b[0] as char).to_ascii_uppercase()))
}

impl Source {
    /// Opens a drive (`E:\`) for reading, or a disk image file.
    pub fn open(root: &str) -> Result<Source> {
        if let Some(drive) = drive_root(root) {
            return Self::open_drive(&drive);
        }
        let r = root.trim();
        let path = std::path::Path::new(r);
        if !path.is_file() {
            return Err(NexusError::InvalidPath(format!(
                "{root}: give a drive such as E:\\ or a disk image file"
            )));
        }
        let file = File::open(path)?;
        let len = file.metadata()?.len();
        Ok(Source {
            file,
            base: 0,
            align: 1,
            len,
            root: r.to_string(),
            drive: None,
        })
    }

    #[cfg(windows)]
    fn open_drive(drive: &str) -> Result<Source> {
        let file = super::mft_raw::open_volume(drive)?;
        Ok(Source {
            file,
            base: 0,
            // 4096 until the boot sector gives the sector size: it suits 512-byte and 4K sectors alike.
            align: 4096,
            len: u64::MAX,
            root: drive.to_string(),
            drive: Some(drive.to_string()),
        })
    }

    #[cfg(not(windows))]
    fn open_drive(_drive: &str) -> Result<Source> {
        Err(NexusError::Windows("only available on Windows".into()))
    }

    /// Limits the source to a volume of `bytes` with sectors of `sector` bytes (another file system's boot sector).
    pub(crate) fn fit_volume(&mut self, bytes: u64, sector: u64) {
        self.len = self.len.min(bytes);
        if self.drive.is_some() && sector.is_power_of_two() && (512..=4096).contains(&sector) {
            self.align = sector;
        }
    }

    /// The open drive or image file.
    pub(crate) fn file(&self) -> &File {
        &self.file
    }

    /// Reads `buf.len()` bytes at `off` (from the start of the volume).
    pub fn read(&mut self, off: u64, buf: &mut [u8]) -> Result<()> {
        let n = buf.len() as u64;
        if off.checked_add(n).is_none_or(|end| end > self.len) {
            return Err(NexusError::Index(
                "unexpected end of the drive or image".into(),
            ));
        }
        let a = self.align;
        let start = off / a * a;
        let end = (off + n).div_ceil(a) * a;
        if start == off && end == off + n {
            return self.raw(self.base + off, buf);
        }
        let mut tmp = vec![0u8; (end - start) as usize];
        self.raw(self.base + start, &mut tmp)?;
        let skip = (off - start) as usize;
        buf.copy_from_slice(&tmp[skip..skip + buf.len()]);
        Ok(())
    }

    fn raw(&mut self, off: u64, buf: &mut [u8]) -> Result<()> {
        self.file.seek(SeekFrom::Start(off))?;
        self.file.read_exact(buf).map_err(|e| {
            if e.kind() == std::io::ErrorKind::UnexpectedEof {
                NexusError::Index("unexpected end of the drive or image".into())
            } else {
                e.into()
            }
        })
    }

    /// The first sector(s) of the volume.
    pub fn boot(&mut self) -> Result<Vec<u8>> {
        let mut b = vec![0u8; 4096.min(self.len) as usize];
        if b.len() < 512 {
            return Err(NexusError::Index("too small to hold a file system".into()));
        }
        self.read(0, &mut b)?;
        Ok(b)
    }

    /// Finds a FAT32 or exFAT file system: at the start, or (in a whole-disk image) in a partition of its MBR. The
    /// source is then limited to it. None for another file system (or none).
    pub fn locate(&mut self) -> Result<Option<Geo>> {
        let boot = self.boot()?;
        if let Some(geo) = parse_boot(&boot) {
            self.fit(&geo);
            return Ok(Some(geo));
        }
        if self.drive.is_some() || boot[510] != 0x55 || boot[511] != 0xAA {
            return Ok(None);
        }
        // A whole-disk image: the partition table (MBR) is in the first sector.
        let whole = self.len;
        for i in 0..4 {
            let e = &boot[446 + i * 16..462 + i * 16];
            let start = u32::from_le_bytes([e[8], e[9], e[10], e[11]]) as u64 * 512;
            let count = u32::from_le_bytes([e[12], e[13], e[14], e[15]]) as u64 * 512;
            if e[4] == 0 || start == 0 || count == 0 || start >= whole {
                continue;
            }
            self.base = start;
            self.len = count.min(whole - start);
            if let Some(geo) = self.boot().ok().as_deref().and_then(parse_boot) {
                self.fit(&geo);
                return Ok(Some(geo));
            }
            self.base = 0;
            self.len = whole;
        }
        Ok(None)
    }

    fn fit(&mut self, geo: &Geo) {
        self.len = self.len.min(geo.volume_bytes);
        if self.drive.is_some() {
            self.align = geo.bytes_per_sector;
        }
    }
}

/// Which file system.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FsKind {
    Fat32,
    ExFat,
}

/// Where things are on a FAT32 or exFAT volume (byte offsets from its start).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Geo {
    pub kind: FsKind,
    pub bytes_per_sector: u64,
    pub bytes_per_cluster: u64,
    pub fat_offset: u64,
    pub heap_offset: u64,
    /// Clusters 2 ..= cluster_count + 1 hold data.
    pub cluster_count: u64,
    pub root_cluster: u32,
    pub volume_bytes: u64,
}

impl Geo {
    /// Byte offset of a data cluster.
    pub fn cluster_offset(&self, cluster: u64) -> u64 {
        self.heap_offset + (cluster - 2) * self.bytes_per_cluster
    }

    fn valid(&self, cluster: u64) -> bool {
        cluster >= 2 && cluster <= self.cluster_count + 1
    }
}

fn le16(b: &[u8], o: usize) -> u64 {
    u16::from_le_bytes([b[o], b[o + 1]]) as u64
}

fn le32(b: &[u8], o: usize) -> u64 {
    u32::from_le_bytes([b[o], b[o + 1], b[o + 2], b[o + 3]]) as u64
}

fn le64(b: &[u8], o: usize) -> u64 {
    u64::from_le_bytes(b[o..o + 8].try_into().unwrap_or([0; 8]))
}

/// Reads a FAT32 or exFAT boot sector. None for anything else (NTFS, FAT12/16, garbage).
pub fn parse_boot(b: &[u8]) -> Option<Geo> {
    if b.len() < 512 || b[510] != 0x55 || b[511] != 0xAA {
        return None;
    }
    if &b[3..11] == b"EXFAT   " {
        let (bps_shift, spc_shift) = (b[108] as u32, b[109] as u32);
        if !(9..=12).contains(&bps_shift) || bps_shift + spc_shift > 25 || b[110] == 0 {
            return None;
        }
        let bps = 1u64 << bps_shift;
        let geo = Geo {
            kind: FsKind::ExFat,
            bytes_per_sector: bps,
            bytes_per_cluster: bps << spc_shift,
            fat_offset: le32(b, 80) * bps,
            heap_offset: le32(b, 88) * bps,
            cluster_count: le32(b, 92),
            root_cluster: le32(b, 96) as u32,
            volume_bytes: le64(b, 72).saturating_mul(bps),
        };
        let fat_bytes = le32(b, 84) * bps;
        let ok = geo.fat_offset > 0
            && geo.heap_offset > geo.fat_offset
            && geo.cluster_count > 0
            && fat_bytes >= (geo.cluster_count + 2) * 4
            && geo.valid(geo.root_cluster as u64);
        return ok.then_some(geo);
    }
    if &b[3..11] == b"NTFS    " {
        return None;
    }
    let bps = le16(b, 11);
    let spc = b[13] as u64;
    let reserved = le16(b, 14);
    let fats = b[16] as u64;
    let (root_entries, total16, fat16) = (le16(b, 17), le16(b, 19), le16(b, 22));
    let (total32, fat32, root) = (le32(b, 32), le32(b, 36), le32(b, 44));
    // FAT32 has no fixed root folder and a 32-bit FAT size; FAT12/16 are not read.
    if ![512, 1024, 2048, 4096].contains(&bps)
        || spc == 0
        || !spc.is_power_of_two()
        || reserved == 0
        || fats == 0
        || root_entries != 0
        || fat16 != 0
        || fat32 == 0
    {
        return None;
    }
    let total = if total16 != 0 { total16 } else { total32 };
    let meta = reserved + fats * fat32;
    let clusters = total.checked_sub(meta)? / spc;
    // Never more clusters than the FAT has entries for.
    let cluster_count = clusters.min((fat32 * bps / 4).saturating_sub(2));
    let geo = Geo {
        kind: FsKind::Fat32,
        bytes_per_sector: bps,
        bytes_per_cluster: bps * spc,
        fat_offset: reserved * bps,
        heap_offset: meta * bps,
        cluster_count,
        root_cluster: root as u32,
        volume_bytes: total * bps,
    };
    (cluster_count > 0 && geo.valid(root)).then_some(geo)
}

/// A short, stable fingerprint of a folder entry: recovery checks the entry it finds is still this one.
fn fingerprint(bytes: &[u8]) -> u16 {
    let mut h: u32 = 0x811C_9DC5;
    for &b in bytes {
        h = (h ^ b as u32).wrapping_mul(0x0100_0193);
    }
    (h ^ (h >> 16)) as u16
}

/// Local date and time (as FAT keeps it) to unix seconds.
fn local_to_unix(y: i32, mo: u32, d: u32, h: u32, mi: u32, s: u32) -> Option<i64> {
    use chrono::TimeZone;
    let naive = chrono::NaiveDate::from_ymd_opt(y, mo, d)?.and_hms_opt(h, mi, s)?;
    Some(
        chrono::Local
            .from_local_datetime(&naive)
            .earliest()
            .map(|t| t.timestamp())
            .unwrap_or_else(|| naive.and_utc().timestamp()),
    )
}

/// A FAT date and time (local time, two-second steps) as unix seconds; 0 when unset or invalid.
pub fn fat_time(date: u16, time: u16) -> i64 {
    if date == 0 {
        return 0;
    }
    local_to_unix(
        1980 + (date >> 9) as i32,
        ((date >> 5) & 15) as u32,
        (date & 31) as u32,
        (time >> 11) as u32,
        ((time >> 5) & 63) as u32,
        ((time & 31) * 2) as u32,
    )
    .unwrap_or(0)
}

/// An exFAT timestamp as unix seconds: UTC when its offset byte is valid, else local time like FAT.
pub fn exfat_time(stamp: u32, utc_offset: u8) -> i64 {
    let (date, time) = ((stamp >> 16) as u16, stamp as u16);
    if utc_offset & 0x80 == 0 {
        return fat_time(date, time);
    }
    let Some(naive) = chrono::NaiveDate::from_ymd_opt(
        1980 + (date >> 9) as i32,
        ((date >> 5) & 15) as u32,
        (date & 31) as u32,
    )
    .and_then(|d| {
        d.and_hms_opt(
            (time >> 11) as u32,
            ((time >> 5) & 63) as u32,
            ((time & 31) * 2) as u32,
        )
    }) else {
        return 0;
    };
    // Seven-bit signed count of 15-minute steps east of UTC.
    let quarters = ((utc_offset << 1) as i8 >> 1) as i64;
    naive.and_utc().timestamp() - quarters * 15 * 60
}

/// One entry of a folder.
#[derive(Debug, Clone)]
struct Entry {
    /// Byte offset (in the volume) of the FAT32 short-name entry or the exFAT File entry.
    offset: u64,
    fingerprint: u16,
    name: String,
    is_dir: bool,
    deleted: bool,
    attrs: u32,
    modified: i64,
    first: u64,
    size: u64,
    valid: u64,
    /// exFAT "no FAT chain": the clusters follow one another.
    contiguous: bool,
}

/// The 11-byte FAT short-name checksum that long-name pieces carry.
fn short_checksum(name: &[u8]) -> u8 {
    name.iter()
        .fold(0u8, |s, &b| s.rotate_right(1).wrapping_add(b))
}

fn oem_char(b: u8) -> char {
    if (0x20..0x7F).contains(&b) && !b"\"*/:<>?\\|".contains(&b) {
        b as char
    } else {
        '_'
    }
}

/// The 8.3 name of a short entry; a deleted one has lost its first character (shown as `_`).
fn short_name(e: &[u8], deleted: bool) -> String {
    let lower_base = e[12] & 0x08 != 0;
    let lower_ext = e[12] & 0x10 != 0;
    let mut base: String = e[..8]
        .iter()
        .enumerate()
        .map(|(i, &b)| match (i, b) {
            (0, _) if deleted => '_',
            (0, 0x05) => '_',
            _ => oem_char(b),
        })
        .collect::<String>()
        .trim_end()
        .to_string();
    let mut ext: String = e[8..11]
        .iter()
        .map(|&b| oem_char(b))
        .collect::<String>()
        .trim_end()
        .to_string();
    if lower_base {
        base = base.to_lowercase();
    }
    if lower_ext {
        ext = ext.to_lowercase();
    }
    if ext.is_empty() {
        base
    } else {
        format!("{base}.{ext}")
    }
}

/// The long name from the pieces before a short entry (in disk order: last piece first). Only pieces whose checksum
/// fits the short name count; a deleted short name lost its first byte, so any first byte is tried.
fn long_name(pieces: &[&[u8]], short: &[u8], deleted: bool) -> Option<String> {
    let mut name11 = [0u8; 11];
    name11.copy_from_slice(&short[..11]);
    let fits = |ck: u8| {
        if !deleted {
            return short_checksum(&name11) == ck;
        }
        let mut n = name11;
        (0..=255u8).any(|b| {
            n[0] = b;
            short_checksum(&n) == ck
        })
    };
    let mut units: Vec<u16> = Vec::new();
    for p in pieces.iter().rev() {
        if !fits(p[13]) {
            break;
        }
        for o in (1..11)
            .step_by(2)
            .chain((14..26).step_by(2))
            .chain((28..32).step_by(2))
        {
            units.push(u16::from_le_bytes([p[o], p[o + 1]]));
        }
    }
    let end = units.iter().position(|&u| u == 0).unwrap_or(units.len());
    let units: Vec<u16> = units[..end]
        .iter()
        .copied()
        .filter(|&u| u != 0xFFFF)
        .collect();
    let name = String::from_utf16_lossy(&units);
    (!name.trim().is_empty()).then_some(name)
}

/// The entries of a FAT32 folder. `at(i)` is the volume offset of byte `i` of `data`.
fn fat32_entries(data: &[u8], at: &dyn Fn(usize) -> u64) -> Vec<Entry> {
    let mut out = Vec::new();
    let mut pieces: Vec<&[u8]> = Vec::new();
    for (i, e) in data.as_chunks::<32>().0.iter().enumerate() {
        let e: &[u8] = e;
        if e[0] == 0x00 {
            break; // the end of the folder: nothing was ever written past it
        }
        let deleted = e[0] == 0xE5;
        if e[11] & 0x3F == 0x0F {
            // A long-name piece: a run of them is all deleted or all in use.
            if pieces.first().is_some_and(|p| (p[0] == 0xE5) != deleted) {
                pieces.clear();
            }
            pieces.push(e);
            if pieces.len() > 20 {
                pieces.remove(0);
            }
            continue;
        }
        let run = std::mem::take(&mut pieces);
        if e[11] & 0x08 != 0 || e[0] == b'.' {
            continue; // the volume label, and the "." and ".." entries
        }
        let run: Vec<&[u8]> = run
            .into_iter()
            .filter(|p| (p[0] == 0xE5) == deleted)
            .collect();
        let name = long_name(&run, e, deleted).unwrap_or_else(|| short_name(e, deleted));
        let first = (le16(e, 20) << 16) | le16(e, 26);
        let size = le32(e, 28);
        out.push(Entry {
            offset: at(i * 32),
            fingerprint: fingerprint(e),
            name,
            is_dir: e[11] & 0x10 != 0,
            deleted,
            attrs: e[11] as u32,
            modified: fat_time(le16(e, 24) as u16, le16(e, 22) as u16),
            first,
            size,
            valid: size,
            contiguous: false,
        });
    }
    out
}

/// The exFAT entry-set checksum, computed as if every entry were in use (deleting clears that bit).
fn set_checksum(set: &[u8]) -> u16 {
    set.iter().enumerate().fold(0u16, |c, (i, &b)| {
        if i == 2 || i == 3 {
            return c;
        }
        let b = if i % 32 == 0 { b | 0x80 } else { b };
        c.rotate_right(1).wrapping_add(b as u16)
    })
}

/// The files and folders of an exFAT folder. `at(i)` is the volume offset of byte `i` of `data`.
fn exfat_entries(data: &[u8], at: &dyn Fn(usize) -> u64) -> Vec<Entry> {
    let mut out = Vec::new();
    let n = data.len() / 32;
    let mut i = 0;
    while i < n {
        let t = data[i * 32];
        if t == 0x00 {
            break;
        }
        if t & 0x7F != 0x05 {
            i += 1;
            continue;
        }
        let deleted = t & 0x80 == 0;
        let count = data[i * 32 + 1] as usize;
        if !(2..=18).contains(&count) || i + count >= n {
            i += 1;
            continue;
        }
        let set = &data[i * 32..(i + 1 + count) * 32];
        let ty = |k: usize| set[k * 32] | 0x80;
        if ty(1) != 0xC0
            || (2..=count).any(|k| ty(k) != 0xC1)
            || set_checksum(set) != le16(set, 2) as u16
        {
            i += 1;
            continue;
        }
        let stream = &set[32..64];
        let name_len = stream[3] as usize;
        let units: Vec<u16> = (2..=count)
            .flat_map(|k| (0..15).map(move |c| k * 32 + 2 + c * 2))
            .map(|o| u16::from_le_bytes([set[o], set[o + 1]]))
            .take(name_len)
            .collect();
        let name = String::from_utf16_lossy(&units);
        if !name.is_empty() {
            out.push(Entry {
                offset: at(i * 32),
                fingerprint: fingerprint(&set[..64]),
                name,
                is_dir: le16(set, 4) & 0x10 != 0,
                deleted,
                attrs: le16(set, 4) as u32,
                modified: exfat_time(le32(set, 12) as u32, set[23]),
                first: le32(stream, 20),
                size: le64(stream, 24),
                valid: le64(stream, 8),
                contiguous: stream[1] & 0x02 != 0,
            });
        }
        i += 1 + count;
    }
    out
}

/// Consecutive clusters as runs of (first cluster, count).
fn runs_of(clusters: &[u64]) -> Vec<(Option<u64>, u64)> {
    let mut runs: Vec<(Option<u64>, u64)> = Vec::new();
    for &c in clusters {
        match runs.last_mut() {
            Some((Some(s), n)) if *s + *n == c => *n += 1,
            _ => runs.push((Some(c), 1)),
        }
    }
    runs
}

/// What a folder walk found.
pub(crate) struct Walk {
    pub folders: HashMap<u64, Folder>,
    pub deleted: Vec<(u64, DeletedRecord)>,
    /// Folder entries read.
    pub entries: u64,
}

/// An open FAT32 or exFAT volume with its FAT and its map of clusters in use.
pub struct Volume {
    pub src: Source,
    pub geo: Geo,
    fat: Vec<u32>,
    pub bitmap: Bitmap,
}

impl Volume {
    /// Opens a FAT32 or exFAT drive or disk image. Ok(None) when it holds another file system.
    pub fn open(root: &str) -> Result<Option<Volume>> {
        let mut src = Source::open(root)?;
        let Some(geo) = src.locate()? else {
            return Ok(None);
        };
        let (fat, bitmap) = load_maps(&mut src, &geo)?;
        Ok(Some(Volume {
            src,
            geo,
            fat,
            bitmap,
        }))
    }

    /// The file system's name, as Windows shows it.
    pub fn fs_name(&self) -> &'static str {
        match self.geo.kind {
            FsKind::Fat32 => "FAT32",
            FsKind::ExFat => "exFAT",
        }
    }

    /// Lists the deleted files.
    pub fn scan(&mut self, opts: &ScanOptions, ctrl: &BuildControl) -> Result<ScanReport> {
        let walk = self.walk(ctrl)?;
        let stop = || ctrl.cancel.load(Ordering::Relaxed);
        if stop() {
            return Err(NexusError::Index("Cancelled".into()));
        }
        let bpc = self.geo.bytes_per_cluster;
        // FAT32 and exFAT keep no change journal: a file is "deleted since" a time only when it was changed after
        // it (it cannot have been deleted before its last change).
        let deletions = opts
            .since
            .map(|_| Deletions::from_changes(&[], Some(i64::MIN)));
        let Volume {
            src, geo, bitmap, ..
        } = self;
        let (geo, bitmap): (&Geo, &Bitmap) = (geo, bitmap);
        let root = src.root.clone();
        let mut cluster = vec![0u8; bpc as usize];
        let mut probe = |content: &Content| match content {
            Content::Runs { runs, size, valid } if !stop() => {
                let (samples, readable) = probe_samples(runs, *size, *valid, bpc, bitmap, &stop);
                let blanks = samples
                    .iter()
                    .filter(|&&(c, bytes)| {
                        !stop()
                            && src.read(geo.cluster_offset(c), &mut cluster).is_ok()
                            && blank(&cluster[..bytes])
                    })
                    .count();
                match blanks {
                    0 => Blank::None,
                    n if n == samples.len() => Blank::All {
                        complete: samples.len() as u64 == readable,
                    },
                    _ => Blank::Some,
                }
            }
            _ => Blank::None,
        };
        let candidates = walk.deleted.into_iter().take_while(|_| !stop());
        let mut report = build_report_until(
            &root,
            candidates,
            &walk.folders,
            bitmap,
            bpc,
            opts,
            deletions.as_ref(),
            &mut probe,
            &stop,
        );
        if stop() {
            return Err(NexusError::Index("Cancelled".into()));
        }
        report.records_scanned = walk.entries;
        Ok(report)
    }

    /// Writes the deleted file whose entry is at `record` (and, when given, has the fingerprint `expected_seq`) to
    /// `out`. The folders are read again, so an entry reused since the scan is refused.
    pub fn recover_into(
        &mut self,
        record: u64,
        expected_name: &str,
        expected_seq: Option<u16>,
        ctrl: &BuildControl,
        out: &mut dyn Write,
    ) -> Result<RecoverResult> {
        // Plan B4, as for NTFS: a drive nothing else uses is locked for the copy, so its free space cannot be reused
        // while it is read. Released when this returns (also on an error).
        #[cfg(windows)]
        let lock = match &self.src.drive {
            Some(d) => super::undelete::VolumeLock::try_lock(&self.src.file, d),
            None => None,
        };
        #[cfg(not(windows))]
        let lock: Option<()> = None;
        // The maps are read again now that the drive may be locked.
        let (fat, bitmap) = load_maps(&mut self.src, &self.geo)?;
        self.fat = fat;
        self.bitmap = bitmap;
        let walk = self.walk(ctrl)?;
        if ctrl.cancel.load(Ordering::Relaxed) {
            return Err(NexusError::Index("Cancelled".into()));
        }
        let d = walk
            .deleted
            .into_iter()
            .find(|(r, d)| {
                *r == record && d.name == expected_name && expected_seq.is_none_or(|s| s == d.seq)
            })
            .map(|(_, d)| d)
            .ok_or_else(|| {
                NexusError::Index(
                    "that deleted file is no longer in its folder: its entry was reused by a new file; scan again"
                        .into(),
                )
            })?;
        let geo = self.geo.clone();
        let src = std::cell::RefCell::new(&mut self.src);
        let mut result = recover_content(
            &d.content,
            geo.bytes_per_cluster,
            &self.bitmap,
            &mut |off, buf| {
                let cluster = off / geo.bytes_per_cluster;
                let within = off % geo.bytes_per_cluster;
                src.borrow_mut()
                    .read(geo.cluster_offset(cluster) + within, buf)
            },
            &mut || load_maps(&mut src.borrow_mut(), &geo).map(|m| m.1),
            ctrl,
            out,
        )?;
        result.drive_locked = lock.is_some();
        Ok(result)
    }

    /// The clusters of a chain in the FAT, from `first`; true when it ended with an end-of-chain mark.
    fn chain(&self, first: u64, limit: u64) -> (Vec<u64>, bool) {
        let end = match self.geo.kind {
            FsKind::Fat32 => 0x0FFF_FFF8,
            FsKind::ExFat => 0xFFFF_FFFF,
        };
        let mut out = Vec::new();
        let mut c = first;
        while self.geo.valid(c) && (out.len() as u64) < limit {
            out.push(c);
            let next = self.fat.get(c as usize).copied().unwrap_or(0) as u64;
            if next >= end {
                return (out, true);
            }
            c = next;
        }
        (out, false)
    }

    /// The FAT chain of a deleted file or folder when it is still there: it ends where it should (after `needed`
    /// clusters, when the size is known) and every cluster of it is free. exFAT often keeps it; FAT32 zeroes it.
    fn intact_chain(&self, first: u64, needed: Option<u64>, limit: u64) -> Option<Vec<u64>> {
        let (chain, ended) = self.chain(first, limit + 1);
        let fits = needed.is_none_or(|n| chain.len() as u64 == n);
        (ended && fits && chain.iter().all(|&c| !self.bitmap.used(c))).then_some(chain)
    }

    /// The clusters a deleted file most likely had: its chain when that is intact, otherwise the clusters following
    /// the first one.
    fn deleted_runs(&self, e: &Entry, needed: u64) -> Vec<(Option<u64>, u64)> {
        if !e.contiguous && needed > 1 {
            if let Some(chain) = self.intact_chain(e.first, Some(needed), needed) {
                return runs_of(&chain);
            }
        }
        vec![(Some(e.first), needed)]
    }

    fn content(&self, e: &Entry) -> Content {
        if e.size == 0 {
            return Content::Resident(Vec::new());
        }
        let bpc = self.geo.bytes_per_cluster;
        let needed = e.size.div_ceil(bpc);
        if !self.geo.valid(e.first) {
            return Content::Unsupported("the folder entry no longer says where the file starts");
        }
        if !self.geo.valid(e.first + needed - 1) {
            return Content::Unsupported("the file would run past the end of the drive");
        }
        Content::Runs {
            runs: self.deleted_runs(e, needed),
            size: e.size,
            valid: e.valid.min(e.size),
        }
    }

    /// Reads the clusters of `runs` (up to `MAX_DIR_BYTES`), with the volume offset of each cluster read.
    fn read_runs(&mut self, runs: &[(Option<u64>, u64)]) -> Result<(Vec<u8>, Vec<u64>)> {
        let bpc = self.geo.bytes_per_cluster;
        let mut data = Vec::new();
        let mut starts = Vec::new();
        for &(c, n) in runs {
            let Some(c) = c else { continue };
            let n = n.min((MAX_DIR_BYTES.saturating_sub(data.len() as u64)) / bpc);
            if n == 0 {
                break;
            }
            let at = data.len();
            data.resize(at + (n * bpc) as usize, 0);
            self.src.read(self.geo.cluster_offset(c), &mut data[at..])?;
            starts.extend((0..n).map(|i| self.geo.cluster_offset(c + i)));
        }
        Ok((data, starts))
    }

    /// Reads every folder (deleted ones too, while their first cluster is free) and collects the deleted files.
    pub(crate) fn walk(&mut self, ctrl: &BuildControl) -> Result<Walk> {
        let bpc = self.geo.bytes_per_cluster;
        let mut walk = Walk {
            folders: HashMap::new(),
            deleted: Vec::new(),
            entries: 0,
        };
        let root = self.geo.root_cluster as u64;
        let (root_chain, _) = self.chain(root, MAX_DIR_BYTES / bpc);
        let mut seen: HashSet<u64> = HashSet::from([root]);
        // (folder id, its clusters, deleted, depth)
        let mut stack = vec![(ROOT_RECORD, runs_of(&root_chain), false, 0usize)];
        let mut next_id = 16u64;
        while let Some((id, runs, dir_deleted, depth)) = stack.pop() {
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            let Ok((data, starts)) = self.read_runs(&runs) else {
                continue; // an unreadable folder is skipped, not the whole scan
            };
            let at = |i: usize| starts[i / bpc as usize] + (i as u64 % bpc);
            let entries = match self.geo.kind {
                FsKind::Fat32 => fat32_entries(&data, &at),
                FsKind::ExFat => exfat_entries(&data, &at),
            };
            walk.entries += entries.len() as u64;
            for e in entries {
                // Everything in a deleted folder is gone too, whatever its own entry says.
                let deleted = e.deleted || dir_deleted;
                if e.is_dir {
                    if depth >= MAX_DEPTH || !self.geo.valid(e.first) || seen.contains(&e.first) {
                        continue;
                    }
                    let runs = if !deleted {
                        if e.contiguous {
                            vec![(Some(e.first), e.size.div_ceil(bpc).max(1))]
                        } else {
                            runs_of(&self.chain(e.first, MAX_DIR_BYTES / bpc).0)
                        }
                    } else {
                        // A deleted folder is read only while its first cluster is free (otherwise it holds another
                        // file's data now), and only its clusters that are still free.
                        if self.bitmap.used(e.first) {
                            continue;
                        }
                        let wanted = if e.size > 0 {
                            e.size.div_ceil(bpc)
                        } else {
                            DELETED_DIR_CLUSTERS
                        };
                        let mut n = 0;
                        while n < wanted
                            && self.geo.valid(e.first + n)
                            && !self.bitmap.used(e.first + n)
                        {
                            n += 1;
                        }
                        let known = (e.size > 0).then_some(wanted);
                        let runs = match self.intact_chain(e.first, known, wanted) {
                            Some(chain) if !e.contiguous => runs_of(&chain),
                            _ => vec![(Some(e.first), n)],
                        };
                        // A FAT32 folder starts with its "." entry; anything else is not this folder any more.
                        if self.geo.kind == FsKind::Fat32 {
                            let mut head = vec![0u8; 32];
                            let ok = self
                                .src
                                .read(self.geo.cluster_offset(e.first), &mut head)
                                .is_ok();
                            if !ok || &head[..11] != b".          " {
                                continue;
                            }
                        }
                        runs
                    };
                    seen.insert(e.first);
                    let folder_id = next_id;
                    next_id += 1;
                    walk.folders.insert(
                        folder_id,
                        Folder {
                            seq: 0,
                            parent: id,
                            parent_seq: deleted.then_some(0),
                            name: e.name.clone(),
                            deleted,
                        },
                    );
                    stack.push((folder_id, runs, deleted, depth + 1));
                    continue;
                }
                if !deleted {
                    continue;
                }
                let content = self.content(&e);
                walk.deleted.push((
                    e.offset,
                    DeletedRecord {
                        seq: e.fingerprint,
                        is_dir: false,
                        name: e.name,
                        parent: id,
                        parent_seq: 0,
                        attrs: e.attrs,
                        modified: e.modified,
                        content,
                    },
                ));
            }
            ctrl.progress.store(walk.entries, Ordering::Relaxed);
        }
        Ok(walk)
    }
}

/// Reads the FAT and the map of clusters in use (bit `c` set = cluster `c` is used; clusters 0 and 1 count as used).
/// FAT32 has no separate map: a cluster is used when its FAT entry is not zero. exFAT keeps an allocation bitmap
/// file, named by an entry of the root folder.
pub(crate) fn load_maps(src: &mut Source, geo: &Geo) -> Result<(Vec<u32>, Bitmap)> {
    let entries = geo.cluster_count + 2;
    let mut raw = vec![0u8; (entries * 4) as usize];
    src.read(geo.fat_offset, &mut raw)?;
    let mask = match geo.kind {
        FsKind::Fat32 => 0x0FFF_FFFF,
        FsKind::ExFat => 0xFFFF_FFFF,
    };
    let fat: Vec<u32> = raw
        .as_chunks::<4>()
        .0
        .iter()
        .map(|c| u32::from_le_bytes([c[0], c[1], c[2], c[3]]) & mask)
        .collect();
    drop(raw);
    let mut bits = vec![0u8; entries.div_ceil(8) as usize];
    bits[0] |= 0b11;
    match geo.kind {
        FsKind::Fat32 => {
            for (c, &v) in fat.iter().enumerate().skip(2) {
                if v != 0 {
                    bits[c / 8] |= 1 << (c % 8);
                }
            }
        }
        FsKind::ExFat => {
            let map = exfat_bitmap(src, geo, &fat)?;
            for i in 0..geo.cluster_count as usize {
                if map.get(i / 8).is_some_and(|b| b & (1 << (i % 8)) != 0) {
                    let c = i + 2;
                    bits[c / 8] |= 1 << (c % 8);
                }
            }
        }
    }
    Ok((fat, Bitmap(bits)))
}

/// The exFAT allocation bitmap (bit `i` = cluster `i + 2`).
fn exfat_bitmap(src: &mut Source, geo: &Geo, fat: &[u32]) -> Result<Vec<u8>> {
    let bpc = geo.bytes_per_cluster;
    let missing = || NexusError::Index("the drive's allocation bitmap could not be found".into());
    // The bitmap entry (0x81) is near the start of the root folder.
    let mut root = vec![0u8; bpc as usize];
    let mut c = geo.root_cluster as u64;
    for _ in 0..64 {
        src.read(geo.cluster_offset(c), &mut root)?;
        if let Some(e) = root.as_chunks::<32>().0.iter().find(|e| e[0] == 0x81) {
            let first = le32(e, 20);
            let len = le64(e, 24);
            if !geo.valid(first) || len < geo.cluster_count.div_ceil(8) {
                return Err(missing());
            }
            let mut map = vec![0u8; len as usize];
            let mut at = 0usize;
            let mut cluster = first;
            while at < map.len() {
                if !geo.valid(cluster) {
                    return Err(missing());
                }
                let take = (map.len() - at).min(bpc as usize);
                src.read(geo.cluster_offset(cluster), &mut map[at..at + take])?;
                at += take;
                // Follow the FAT; a chain that is not there means the clusters follow one another.
                let next = fat.get(cluster as usize).copied().unwrap_or(0) as u64;
                cluster = if geo.valid(next) { next } else { cluster + 1 };
            }
            return Ok(map);
        }
        let next = fat.get(c as usize).copied().unwrap_or(0) as u64;
        if !geo.valid(next) {
            break;
        }
        c = next;
    }
    Err(missing())
}

/// Lists the deleted files of a FAT32 or exFAT drive or disk image.
pub fn scan(root: &str, opts: &ScanOptions, ctrl: &BuildControl) -> Result<ScanReport> {
    open(root)?.scan(opts, ctrl)
}

fn open(root: &str) -> Result<Volume> {
    Volume::open(root)?.ok_or_else(|| {
        NexusError::InvalidPath(format!("{root}: not a FAT32 or exFAT drive or disk image"))
    })
}

/// Recovers a deleted file of a FAT32 or exFAT drive or disk image into `dest_dir`: for a drive, a folder on
/// another drive. Never overwrites: a name that exists gets " (recovered)".
pub fn recover(
    root: &str,
    record: u64,
    expected_name: &str,
    expected_seq: Option<u16>,
    dest_dir: &str,
    ctrl: &BuildControl,
) -> Result<RecoverResult> {
    recover_from(
        open(root)?,
        record,
        expected_name,
        expected_seq,
        dest_dir,
        ctrl,
    )
}

fn recover_from(
    mut vol: Volume,
    record: u64,
    expected_name: &str,
    expected_seq: Option<u16>,
    dest_dir: &str,
    ctrl: &BuildControl,
) -> Result<RecoverResult> {
    let dest = destination(dest_dir, vol.src.drive.as_deref())?;
    save_recovered(&dest, expected_name, &mut |out| {
        vol.recover_into(record, expected_name, expected_seq, ctrl, out)
    })
}

/// Deleted files of any drive or disk image that can be read: NTFS drives from their file table (undelete.rs),
/// FAT32 and exFAT drives and images from their folders.
pub fn scan_any(root: &str, opts: &ScanOptions, ctrl: &BuildControl) -> Result<ScanReport> {
    match open_any(root)? {
        Some(mut vol) => vol.scan(opts, ctrl),
        None => super::undelete::scan(root, opts, ctrl),
    }
}

/// Recovers a deleted file of any drive or disk image that [`scan_any`] reads.
pub fn recover_any(
    root: &str,
    record: u64,
    expected_name: &str,
    expected_seq: Option<u16>,
    dest_dir: &str,
    ctrl: &BuildControl,
) -> Result<RecoverResult> {
    match open_any(root)? {
        Some(vol) => recover_from(vol, record, expected_name, expected_seq, dest_dir, ctrl),
        None => super::undelete::recover(root, record, expected_name, expected_seq, dest_dir, ctrl),
    }
}

/// The FAT32 or exFAT volume of `root`; None for a drive the NTFS reader handles (an NTFS drive, or one that could
/// not be opened: that reader says why). An image that holds neither is an error.
fn open_any(root: &str) -> Result<Option<Volume>> {
    let image = drive_root(root).is_none();
    match Volume::open(root) {
        Ok(Some(vol)) => Ok(Some(vol)),
        Ok(None) if image => Err(NexusError::InvalidPath(format!(
            "{root}: not a FAT32 or exFAT disk image"
        ))),
        Err(e) if image => Err(e),
        _ => Ok(None),
    }
}

/// Disk images built byte by byte for the tests (FAT32 and exFAT), and sample files.
#[cfg(test)]
pub(crate) mod testimg {
    use super::short_checksum;

    pub const BPS: usize = 512;
    pub const CLUSTERS: u64 = 4096;

    fn put16(b: &mut [u8], o: usize, v: u16) {
        b[o..o + 2].copy_from_slice(&v.to_le_bytes());
    }

    fn put32(b: &mut [u8], o: usize, v: u32) {
        b[o..o + 4].copy_from_slice(&v.to_le_bytes());
    }

    fn put64(b: &mut [u8], o: usize, v: u64) {
        b[o..o + 8].copy_from_slice(&v.to_le_bytes());
    }

    /// Deterministic bytes that are not blank.
    pub fn noise(n: usize, seed: u32) -> Vec<u8> {
        let mut x = seed.wrapping_mul(2_654_435_761).wrapping_add(1);
        (0..n)
            .map(|_| {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                (x >> 8) as u8
            })
            .collect()
    }

    /// A JPEG: markers, a scan of coded data (0xFF bytes stuffed) and the end marker. An EXIF-like segment holds a
    /// small thumbnail with its own end marker, which must not end the file.
    pub fn jpeg(coded: usize, seed: u32) -> Vec<u8> {
        let mut j = vec![0xFF, 0xD8];
        let thumb = [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22, 0xFF, 0xD9];
        j.extend([0xFF, 0xE1]);
        j.extend(((2 + 6 + thumb.len()) as u16).to_be_bytes());
        j.extend(b"Exif\0\0");
        j.extend(thumb);
        j.extend([0xFF, 0xDB, 0x00, 0x43, 0x00]);
        j.extend(noise(64, seed + 1));
        j.extend([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x10, 0x00, 0x10, 0x03]);
        j.extend([1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        j.extend([
            0xFF, 0xDA, 0x00, 0x0C, 0x03, 1, 0, 2, 0x11, 3, 0x11, 0, 0x3F, 0,
        ]);
        for b in noise(coded, seed) {
            j.push(b);
            if b == 0xFF {
                j.push(0x00);
            }
        }
        j.extend([0xFF, 0xD0]); // a restart marker inside the coded data
        j.extend(noise(40, seed + 2).into_iter().map(|b| b & 0x7F));
        j.extend([0xFF, 0xD9]);
        j
    }

    /// The short-name and long-name entries of a file (in disk order), for a name like "Holiday photo.jpg".
    pub fn fat_entries(
        long: &str,
        short: &[u8; 11],
        attr: u8,
        first: u32,
        size: u32,
    ) -> Vec<[u8; 32]> {
        let mut out = Vec::new();
        let units: Vec<u16> = long.encode_utf16().collect();
        let n = units.len().div_ceil(13);
        let ck = short_checksum(short);
        for k in (1..=n).rev() {
            let mut e = [0u8; 32];
            e[0] = k as u8 | if k == n { 0x40 } else { 0 };
            e[11] = 0x0F;
            e[13] = ck;
            let slots: Vec<usize> = (1..11)
                .step_by(2)
                .chain((14..26).step_by(2))
                .chain((28..32).step_by(2))
                .collect();
            for (j, &o) in slots.iter().enumerate() {
                let i = (k - 1) * 13 + j;
                let u = match i.cmp(&units.len()) {
                    std::cmp::Ordering::Less => units[i],
                    std::cmp::Ordering::Equal => 0,
                    std::cmp::Ordering::Greater => 0xFFFF,
                };
                put16(&mut e, o, u);
            }
            out.push(e);
        }
        let mut s = [0u8; 32];
        s[..11].copy_from_slice(short);
        s[11] = attr;
        put16(&mut s, 20, (first >> 16) as u16);
        put16(&mut s, 26, first as u16);
        put32(&mut s, 28, size);
        // 2024-05-17 10:30:20 local time
        put16(&mut s, 24, ((2024 - 1980) << 9 | 5 << 5 | 17) as u16);
        put16(&mut s, 22, (10 << 11 | 30 << 5 | 10) as u16);
        out.push(s);
        out
    }

    /// A FAT32 volume: 512-byte sectors and clusters, root folder in cluster 2.
    pub struct Fat32 {
        pub img: Vec<u8>,
        pub fat_at: usize,
        pub fat_len: usize,
        pub heap: usize,
        next: u64,
    }

    impl Fat32 {
        pub fn new() -> Fat32 {
            let reserved = 32usize;
            let fat_sectors = ((CLUSTERS as usize + 2) * 4).div_ceil(BPS);
            let heap_sectors = reserved + 2 * fat_sectors;
            let total = heap_sectors + CLUSTERS as usize;
            let mut img = vec![0u8; total * BPS];
            let b = &mut img[..BPS];
            b[..3].copy_from_slice(&[0xEB, 0x58, 0x90]);
            b[3..11].copy_from_slice(b"MSWIN4.1");
            put16(b, 11, BPS as u16);
            b[13] = 1;
            put16(b, 14, reserved as u16);
            b[16] = 2;
            b[21] = 0xF8;
            put32(b, 32, total as u32);
            put32(b, 36, fat_sectors as u32);
            put32(b, 44, 2);
            put16(b, 48, 1);
            put16(b, 50, 6);
            b[66] = 0x29;
            b[71..82].copy_from_slice(b"NO NAME    ");
            b[82..90].copy_from_slice(b"FAT32   ");
            b[510] = 0x55;
            b[511] = 0xAA;
            let mut v = Fat32 {
                img,
                fat_at: reserved * BPS,
                fat_len: fat_sectors * BPS,
                heap: heap_sectors * BPS,
                next: 3,
            };
            v.set_fat(0, 0x0FFF_FFF8);
            v.set_fat(1, 0x0FFF_FFFF);
            v.set_fat(2, 0x0FFF_FFFF);
            v
        }

        pub fn set_fat(&mut self, c: u64, v: u32) {
            for copy in 0..2 {
                let o = self.fat_at + copy * self.fat_len + c as usize * 4;
                put32(&mut self.img, o, v);
            }
        }

        pub fn cluster_at(&self, c: u64) -> usize {
            self.heap + (c as usize - 2) * BPS
        }

        /// Takes `n` clusters in a row (marked used in the FAT, chained).
        pub fn alloc(&mut self, n: u64) -> u64 {
            let first = self.next;
            for i in 0..n {
                let c = first + i;
                self.set_fat(
                    c,
                    if i + 1 == n {
                        0x0FFF_FFFF
                    } else {
                        c as u32 + 1
                    },
                );
            }
            self.next += n;
            first
        }

        /// Free clusters skipped (left free, never written by a file).
        pub fn skip(&mut self, n: u64) -> u64 {
            let first = self.next;
            self.next += n;
            first
        }

        pub fn write(&mut self, at: usize, data: &[u8]) {
            self.img[at..at + data.len()].copy_from_slice(data);
        }

        /// Adds entries to a folder (in cluster `dir`) after those already there; returns the offset of the last one.
        pub fn add_entries(&mut self, dir: u64, entries: &[[u8; 32]]) -> usize {
            let base = self.cluster_at(dir);
            let mut at = base;
            while self.img[at] != 0 {
                at += 32;
            }
            assert!(at + entries.len() * 32 <= base + BPS, "folder full");
            for e in entries {
                self.write(at, e);
                at += 32;
            }
            at - 32
        }

        /// Writes a file in clusters of its own; returns (short-entry offset, first cluster).
        pub fn add_file(
            &mut self,
            dir: u64,
            long: &str,
            short: &[u8; 11],
            data: &[u8],
        ) -> (usize, u64) {
            let n = (data.len() as u64).div_ceil(BPS as u64).max(1);
            let first = self.alloc(n);
            let at = self.cluster_at(first);
            self.write(at, data);
            let e = fat_entries(long, short, 0x20, first as u32, data.len() as u32);
            (self.add_entries(dir, &e), first)
        }

        /// A folder of one cluster with its "." and ".." entries; returns its cluster.
        pub fn add_dir(&mut self, parent: u64, long: &str, short: &[u8; 11]) -> u64 {
            let c = self.alloc(1);
            let mut dot = [0u8; 32];
            dot[..11].copy_from_slice(b".          ");
            dot[11] = 0x10;
            put16(&mut dot, 26, c as u16);
            let mut dotdot = [0u8; 32];
            dotdot[..11].copy_from_slice(b"..         ");
            dotdot[11] = 0x10;
            let at = self.cluster_at(c);
            self.write(at, &dot);
            self.write(at + 32, &dotdot);
            let e = fat_entries(long, short, 0x10, c as u32, 0);
            self.add_entries(parent, &e);
            c
        }

        /// Deletes a file as Windows does: 0xE5 over its short entry and long-name pieces, its chain zeroed.
        pub fn delete(&mut self, entry: usize, pieces: usize, first: u64, clusters: u64) {
            for k in 0..=pieces {
                self.img[entry - k * 32] = 0xE5;
            }
            for c in first..first + clusters {
                self.set_fat(c, 0);
            }
        }
    }

    /// An exFAT volume: 512-byte sectors and clusters; the allocation bitmap in clusters 2-3, the root in 4.
    pub struct ExFat {
        pub img: Vec<u8>,
        pub fat_at: usize,
        pub heap: usize,
        next: u64,
    }

    pub const EXFAT_ROOT: u64 = 4;

    impl ExFat {
        pub fn new() -> ExFat {
            let fat_off = 24usize;
            let fat_sectors = ((CLUSTERS as usize + 2) * 4).div_ceil(BPS);
            let heap_sectors = fat_off + fat_sectors;
            let total = heap_sectors + CLUSTERS as usize;
            let mut img = vec![0u8; total * BPS];
            let b = &mut img[..BPS];
            b[..3].copy_from_slice(&[0xEB, 0x76, 0x90]);
            b[3..11].copy_from_slice(b"EXFAT   ");
            put64(b, 72, total as u64);
            put32(b, 80, fat_off as u32);
            put32(b, 84, fat_sectors as u32);
            put32(b, 88, heap_sectors as u32);
            put32(b, 92, CLUSTERS as u32);
            put32(b, 96, EXFAT_ROOT as u32);
            put16(b, 104, 0x0100);
            b[108] = 9;
            b[109] = 0;
            b[110] = 1;
            b[111] = 0x80;
            b[510] = 0x55;
            b[511] = 0xAA;
            let mut v = ExFat {
                img,
                fat_at: fat_off * BPS,
                heap: heap_sectors * BPS,
                next: 5,
            };
            v.set_fat(0, 0xFFFF_FFF8);
            v.set_fat(1, 0xFFFF_FFFF);
            v.set_fat(2, 3);
            v.set_fat(3, 0xFFFF_FFFF);
            v.set_fat(EXFAT_ROOT, 0xFFFF_FFFF);
            for c in 2..=EXFAT_ROOT {
                v.set_used(c, true);
            }
            let mut bm = [0u8; 32];
            bm[0] = 0x81;
            put32(&mut bm, 20, 2);
            put64(&mut bm, 24, CLUSTERS.div_ceil(8));
            let at = v.cluster_at(EXFAT_ROOT);
            v.img[at..at + 32].copy_from_slice(&bm);
            v
        }

        pub fn cluster_at(&self, c: u64) -> usize {
            self.heap + (c as usize - 2) * BPS
        }

        pub fn set_fat(&mut self, c: u64, v: u32) {
            put32(&mut self.img, self.fat_at + c as usize * 4, v);
        }

        pub fn set_used(&mut self, c: u64, used: bool) {
            let i = (c - 2) as usize;
            let at = self.cluster_at(2) + i / 8;
            if used {
                self.img[at] |= 1 << (i % 8);
            } else {
                self.img[at] &= !(1 << (i % 8));
            }
        }

        pub fn skip(&mut self, n: u64) -> u64 {
            let first = self.next;
            self.next += n;
            first
        }

        /// Writes a file. `clusters` None: in a row, marked "no FAT chain"; Some: those clusters, chained in the FAT.
        /// Returns (File entry offset, its clusters).
        pub fn add_file(
            &mut self,
            dir: u64,
            name: &str,
            data: &[u8],
            clusters: Option<Vec<u64>>,
        ) -> (usize, Vec<u64>) {
            let n = (data.len() as u64).div_ceil(BPS as u64).max(1);
            let chained = clusters.is_some();
            let list = clusters.unwrap_or_else(|| {
                let f = self.next;
                self.next += n;
                (f..f + n).collect()
            });
            for (i, (&c, part)) in list.iter().zip(data.chunks(BPS)).enumerate() {
                let at = self.cluster_at(c);
                self.img[at..at + part.len()].copy_from_slice(part);
                self.set_used(c, true);
                if chained {
                    let next = list.get(i + 1).map_or(0xFFFF_FFFF, |&x| x as u32);
                    self.set_fat(c, next);
                }
            }
            let units: Vec<u16> = name.encode_utf16().collect();
            let names = units.len().div_ceil(15);
            let mut set = vec![0u8; 32 * (2 + names)];
            set[0] = 0x85;
            set[1] = (1 + names) as u8;
            put16(&mut set, 4, 0x20);
            // 2024-05-17 10:30:20, UTC+2 (8 quarters, valid)
            let stamp = (((2024 - 1980) << 9 | 5 << 5 | 17) as u32) << 16
                | (10 << 11 | 30 << 5 | 10) as u32;
            put32(&mut set, 8, stamp);
            put32(&mut set, 12, stamp);
            set[22] = 0x80 | 8;
            set[23] = 0x80 | 8;
            set[32] = 0xC0;
            set[33] = if chained { 0x01 } else { 0x03 };
            set[35] = units.len() as u8;
            put64(&mut set, 40, data.len() as u64);
            put32(&mut set, 52, list[0] as u32);
            put64(&mut set, 56, data.len() as u64);
            for k in 0..names {
                let o = 64 + k * 32;
                set[o] = 0xC1;
                for (j, &u) in units.iter().skip(k * 15).take(15).enumerate() {
                    put16(&mut set, o + 2 + j * 2, u);
                }
            }
            let ck = super::set_checksum(&set);
            put16(&mut set, 2, ck);
            let base = self.cluster_at(dir);
            let mut at = base;
            while self.img[at] != 0 {
                at += 32;
            }
            assert!(at + set.len() <= base + BPS, "folder full");
            self.img[at..at + set.len()].copy_from_slice(&set);
            (at, list)
        }

        /// Deletes a file as Windows does: the in-use bit of each entry of its set and of its clusters cleared (the
        /// FAT chain is left as it was).
        pub fn delete(&mut self, entry: usize, clusters: &[u64]) {
            let count = self.img[entry + 1] as usize;
            for k in 0..=count {
                self.img[entry + k * 32] &= 0x7F;
            }
            for &c in clusters {
                self.set_used(c, false);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::testimg::*;
    use super::*;
    use crate::search::undelete::Verdict;

    fn ctrl() -> BuildControl {
        BuildControl::default()
    }

    fn image(dir: &std::path::Path, name: &str, bytes: &[u8]) -> String {
        let p = dir.join(name);
        std::fs::write(&p, bytes).unwrap();
        p.to_string_lossy().into_owned()
    }

    fn all() -> ScanOptions {
        ScanOptions {
            include_overwritten: true,
            ..Default::default()
        }
    }

    #[test]
    fn boot_sectors_are_told_apart() {
        let fat = Fat32::new();
        let g = parse_boot(&fat.img[..512]).unwrap();
        assert_eq!(g.kind, FsKind::Fat32);
        assert_eq!(g.bytes_per_cluster, 512);
        assert_eq!(g.cluster_count, CLUSTERS);
        assert_eq!(g.heap_offset as usize, fat.heap);
        let ex = ExFat::new();
        let g = parse_boot(&ex.img[..512]).unwrap();
        assert_eq!(g.kind, FsKind::ExFat);
        assert_eq!(g.root_cluster as u64, EXFAT_ROOT);
        let mut ntfs = fat.img[..512].to_vec();
        ntfs[3..11].copy_from_slice(b"NTFS    ");
        assert!(parse_boot(&ntfs).is_none());
        assert!(parse_boot(&[0u8; 512]).is_none());
        // FAT16 (a fixed root folder) is not read
        let mut fat16 = fat.img[..512].to_vec();
        fat16[17] = 0x00;
        fat16[18] = 0x02;
        assert!(parse_boot(&fat16).is_none());
    }

    #[test]
    fn a_deleted_photo_on_a_fat32_card_is_listed_and_recovered_byte_identical() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let dcim = v.add_dir(2, "DCIM", b"DCIM       ");
        let photo = jpeg(3000, 7);
        let (entry, first) = v.add_file(dcim, "Holiday photo.jpg", b"HOLIDA~1JPG", &photo);
        let kept = noise(700, 3);
        v.add_file(2, "notes.txt", b"NOTES   TXT", &kept);
        let clusters = (photo.len() as u64).div_ceil(512);
        v.delete(entry, 2, first, clusters);
        let root = image(tmp.path(), "card.img", &v.img);

        let report = scan(&root, &ScanOptions::default(), &ctrl()).unwrap();
        assert_eq!(report.files.len(), 1, "{:?}", report.files);
        let f = &report.files[0];
        assert_eq!(f.name, "Holiday photo.jpg");
        assert!(
            f.path.ends_with("card.img\\DCIM\\Holiday photo.jpg"),
            "{}",
            f.path
        );
        assert!(f.folder_known && !f.folder_deleted);
        assert_eq!(f.size, photo.len() as u64);
        assert_eq!(f.verdict, Verdict::Recoverable);
        assert_eq!(f.total_clusters, clusters);
        assert_eq!(
            f.modified,
            fat_time(
                ((2024 - 1980) << 9 | 5 << 5 | 17) as u16,
                (10 << 11 | 30 << 5 | 10) as u16
            )
        );
        assert!(f.modified > 1_700_000_000);

        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let r = recover(
            &root,
            f.record,
            &f.name,
            Some(f.seq),
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap();
        assert_eq!(r.verdict, Verdict::Recoverable);
        assert_eq!(r.bytes, photo.len() as u64);
        assert!(!r.drive_locked);
        assert_eq!(std::fs::read(&r.path).unwrap(), photo);
        // never overwrites: a second copy gets its own name
        let again = recover(
            &root,
            f.record,
            &f.name,
            Some(f.seq),
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap();
        assert!(
            again.path.ends_with("Holiday photo (recovered).jpg"),
            "{}",
            again.path
        );
        // the image itself is never written
        assert_eq!(std::fs::read(&root).unwrap(), v.img);
        // a fingerprint from another entry is refused
        let wrong = recover(
            &root,
            f.record,
            &f.name,
            Some(f.seq.wrapping_add(1)),
            &out.to_string_lossy(),
            &ctrl(),
        );
        assert!(wrong
            .unwrap_err()
            .to_string()
            .contains("no longer in its folder"));
    }

    #[test]
    fn reused_space_lowers_the_chance_and_a_name_without_long_name_keeps_its_short_form() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let a = jpeg(2000, 1);
        let (entry, first) = v.add_file(2, "IMG_0001.JPG", b"IMG_0001JPG", &a);
        let n = (a.len() as u64).div_ceil(512);
        v.delete(entry, 1, first, n);
        // another file now owns the second cluster
        v.set_fat(first + 1, 0x0FFF_FFFF);
        // a short-name-only entry (no long-name pieces)
        let b = noise(100, 9);
        let c = v.alloc(1);
        let at = v.cluster_at(c);
        v.write(at, &b);
        let e = fat_entries("x", b"OLDDATA BIN", 0x20, c as u32, 100);
        let short_at = v.add_entries(2, &e[1..]);
        v.delete(short_at, 0, c, 1);
        let root = image(tmp.path(), "card.img", &v.img);
        let report = scan(&root, &all(), &ctrl()).unwrap();
        let photo = report
            .files
            .iter()
            .find(|f| f.name == "IMG_0001.JPG")
            .unwrap();
        assert_eq!(photo.verdict, Verdict::Partial);
        assert_eq!((photo.reused_clusters, photo.total_clusters), (1, n));
        let old = report.files.iter().find(|f| f.size == 100).unwrap();
        assert_eq!(old.name, "_LDDATA.BIN");
        // a part recovered from a partly reused file holds zeros where another file is now
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let r = recover(
            &root,
            photo.record,
            &photo.name,
            Some(photo.seq),
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap();
        assert_eq!(r.verdict, Verdict::Partial);
        let got = std::fs::read(&r.path).unwrap();
        assert_eq!(&got[..512], &a[..512]);
        assert!(got[512..1024].iter().all(|&x| x == 0));
    }

    #[test]
    fn a_deleted_folder_on_fat32_is_read_while_its_cluster_is_free() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let trip = v.add_dir(2, "Trip 2024", b"TRIP20~1   ");
        let photo = jpeg(900, 4);
        let (entry, first) = v.add_file(trip, "beach.jpg", b"BEACH   JPG", &photo);
        let n = (photo.len() as u64).div_ceil(512);
        v.delete(entry, 1, first, n);
        // the folder itself deleted too
        let root_dir = v.cluster_at(2);
        let folder_entry = (root_dir..root_dir + 512)
            .step_by(32)
            .find(|&o| v.img[o + 11] == 0x10)
            .unwrap();
        v.delete(folder_entry, 1, trip, 1);
        let root = image(tmp.path(), "card.img", &v.img);
        let report = scan(&root, &ScanOptions::default(), &ctrl()).unwrap();
        let f = report
            .files
            .iter()
            .find(|f| f.name == "beach.jpg")
            .expect("found in the deleted folder");
        assert!(f.path.ends_with("\\Trip 2024\\beach.jpg"), "{}", f.path);
        assert!(f.folder_deleted);
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let r = recover(
            &root,
            f.record,
            &f.name,
            Some(f.seq),
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap();
        assert_eq!(std::fs::read(&r.path).unwrap(), photo);
    }

    #[test]
    fn a_deleted_photo_on_an_exfat_card_is_listed_and_recovered_byte_identical() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = ExFat::new();
        let photo = jpeg(5000, 11);
        let (entry, list) = v.add_file(EXFAT_ROOT, "Sunset over the harbour.jpg", &photo, None);
        // a fragmented file whose FAT chain survives the delete
        let frag = noise(1300, 5);
        let a = v.skip(2);
        let b = v.skip(3);
        let (entry2, list2) =
            v.add_file(EXFAT_ROOT, "clip.mp4", &frag, Some(vec![a, a + 1, b + 2]));
        let live = noise(800, 6);
        v.add_file(EXFAT_ROOT, "kept.txt", &live, None);
        v.delete(entry, &list);
        v.delete(entry2, &list2);
        let root = image(tmp.path(), "sd.img", &v.img);

        let report = scan(&root, &ScanOptions::default(), &ctrl()).unwrap();
        assert_eq!(report.files.len(), 2, "{:?}", report.files);
        let f = report
            .files
            .iter()
            .find(|f| f.name == "Sunset over the harbour.jpg")
            .unwrap();
        assert_eq!(f.size, photo.len() as u64);
        assert_eq!(f.verdict, Verdict::Recoverable);
        // 2024-05-17 10:30:20 at UTC+2
        assert_eq!(f.modified, 1_715_934_620);
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let dest = out.to_string_lossy().into_owned();
        let r = recover(&root, f.record, &f.name, Some(f.seq), &dest, &ctrl()).unwrap();
        assert_eq!(std::fs::read(&r.path).unwrap(), photo);
        let g = report.files.iter().find(|f| f.name == "clip.mp4").unwrap();
        assert_eq!(g.verdict, Verdict::Recoverable);
        let r = recover(&root, g.record, &g.name, Some(g.seq), &dest, &ctrl()).unwrap();
        assert_eq!(std::fs::read(&r.path).unwrap(), frag);
        assert_eq!(std::fs::read(&root).unwrap(), v.img);
    }

    #[test]
    fn a_whole_disk_image_with_a_partition_table_is_read() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let photo = jpeg(1500, 2);
        let (entry, first) = v.add_file(2, "IMG_0002.JPG", b"IMG_0002JPG", &photo);
        v.delete(entry, 1, first, (photo.len() as u64).div_ceil(512));
        let mut disk = vec![0u8; 2048 * 512];
        disk[446 + 4] = 0x0C;
        disk[446 + 8..446 + 12].copy_from_slice(&2048u32.to_le_bytes());
        disk[446 + 12..446 + 16].copy_from_slice(&((v.img.len() / 512) as u32).to_le_bytes());
        disk[510] = 0x55;
        disk[511] = 0xAA;
        disk.extend_from_slice(&v.img);
        let root = image(tmp.path(), "disk.img", &disk);
        let report = scan(&root, &ScanOptions::default(), &ctrl()).unwrap();
        assert_eq!(report.files.len(), 1);
        let f = &report.files[0];
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        let r = recover(
            &root,
            f.record,
            &f.name,
            Some(f.seq),
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap();
        assert_eq!(std::fs::read(&r.path).unwrap(), photo);
    }

    #[test]
    fn since_keeps_only_files_changed_after_it_and_a_cancel_stops_the_scan() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let (entry, first) = v.add_file(2, "a.jpg", b"A       JPG", &jpeg(600, 3));
        v.delete(entry, 1, first, 2);
        let root = image(tmp.path(), "card.img", &v.img);
        let later = ScanOptions {
            since: Some(1_800_000_000),
            ..Default::default()
        };
        assert!(scan(&root, &later, &ctrl()).unwrap().files.is_empty());
        let earlier = ScanOptions {
            since: Some(1_600_000_000),
            ..Default::default()
        };
        assert_eq!(scan(&root, &earlier, &ctrl()).unwrap().files.len(), 1);
        let c = ctrl();
        c.cancel.store(true, Ordering::Relaxed);
        assert!(scan(&root, &all(), &c).is_err());
    }

    #[test]
    fn an_image_that_is_not_fat_is_refused_and_a_drive_letter_is_recognised() {
        let tmp = tempfile::tempdir().unwrap();
        let root = image(tmp.path(), "zeros.img", &vec![0u8; 64 * 1024]);
        let e = scan_any(&root, &all(), &ctrl()).unwrap_err().to_string();
        assert!(e.contains("not a FAT32 or exFAT disk image"), "{e}");
        assert!(scan_any(
            &tmp.path().join("missing.img").to_string_lossy(),
            &all(),
            &ctrl()
        )
        .is_err());
        assert_eq!(drive_root("e:"), Some("E:\\".into()));
        assert_eq!(drive_root("E:/"), Some("E:\\".into()));
        assert_eq!(drive_root("E:\\x"), None);
        assert_eq!(drive_root("card.img"), None);
    }

    #[test]
    fn exfat_times_use_their_utc_offset() {
        let stamp =
            (((2024 - 1980) << 9 | 5 << 5 | 17) as u32) << 16 | (10 << 11 | 30 << 5 | 10) as u32;
        assert_eq!(exfat_time(stamp, 0x80), 1_715_941_820);
        assert_eq!(exfat_time(stamp, 0x80 | 8), 1_715_941_820 - 2 * 3600);
        // UTC-5 (-20 quarters as seven bits)
        assert_eq!(
            exfat_time(stamp, 0x80 | (128 - 20)),
            1_715_941_820 + 5 * 3600
        );
        assert_eq!(fat_time(0, 0), 0);
    }
}
