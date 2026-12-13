//! Plan D6: files found by their signature, for deleted files whose folder or file-table entry is gone.
//!
//! The free space of a drive (FAT32 and exFAT from their cluster maps, NTFS from `$Bitmap`) is read in order, and
//! every free cluster is checked for the start of a JPEG, PNG, PDF, ZIP (DOCX, XLSX, PPTX) or MP4/MOV file. A start
//! that is found is followed to the file's end by the format's own rules (JPEG markers, PNG chunks, the PDF end
//! mark, the ZIP central directory, MP4 boxes), so only complete files are listed, with their size. A disk image
//! with no file system known here is searched whole, sector by sector.
//!
//! A file found this way is taken to be in one piece (its clusters follow one another): files written to a card
//! by a camera or phone nearly always are. A file that was split up is not found (its parts do not join up into a
//! valid file), or is listed as partly recoverable when other files' clusters lie inside it.
//!
//! Read-only, cancellable, and it reports the bytes read so far. Recovery copies the bytes to a folder on another
//! drive, after checking the file is still there and still the same size.

use super::fat::{Source, Volume};
use super::name_index::BuildControl;
use super::undelete::{destination, save_recovered, Bitmap, Cancellable, RecoverResult, Verdict};
use crate::{NexusError, Result};
use serde::Serialize;
use std::io::Write;
use std::sync::atomic::Ordering;

/// Read at a time while searching.
const CHUNK: u64 = 4 << 20;
/// Kept while following a candidate file to its end.
const WINDOW: u64 = 1 << 20;

/// A file type found by its signature.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Jpeg,
    Png,
    Pdf,
    Zip,
    Mp4,
}

impl Kind {
    pub fn name(self) -> &'static str {
        match self {
            Kind::Jpeg => "jpeg",
            Kind::Png => "png",
            Kind::Pdf => "pdf",
            Kind::Zip => "zip",
            Kind::Mp4 => "mp4",
        }
    }

    /// The largest file of the kind that is followed (a file that does not end before is not listed).
    fn max_size(self) -> u64 {
        match self {
            Kind::Jpeg => 256 << 20,
            Kind::Png => 512 << 20,
            Kind::Pdf => 1 << 30,
            Kind::Zip => 4 << 30,
            Kind::Mp4 => 64 << 30,
        }
    }
}

/// The kind of file that starts with `head` (at least 16 bytes), if any.
pub fn detect(head: &[u8]) -> Option<Kind> {
    if head.len() < 16 {
        return None;
    }
    if head.starts_with(&[0xFF, 0xD8, 0xFF]) {
        Some(Kind::Jpeg)
    } else if head.starts_with(b"\x89PNG\r\n\x1a\n") {
        Some(Kind::Png)
    } else if head.starts_with(b"%PDF-") {
        Some(Kind::Pdf)
    } else if head.starts_with(b"PK\x03\x04") {
        Some(Kind::Zip)
    } else if &head[4..8] == b"ftyp"
        && (8..=1024).contains(&u32::from_be_bytes([head[0], head[1], head[2], head[3]]))
    {
        Some(Kind::Mp4)
    } else {
        None
    }
}

/// A window over the source for following a candidate file: positions are from the file's start.
struct Peek<'a> {
    src: &'a mut Source,
    start: u64,
    /// Bytes that may belong to the file (its kind's largest size, or what is left of the volume).
    limit: u64,
    buf: Vec<u8>,
    at: u64,
    ctrl: &'a BuildControl,
}

impl<'a> Peek<'a> {
    fn new(src: &'a mut Source, start: u64, kind: Kind, ctrl: &'a BuildControl) -> Peek<'a> {
        let limit = kind.max_size().min(src.len.saturating_sub(start));
        Peek {
            src,
            start,
            limit,
            buf: Vec::new(),
            at: 0,
            ctrl,
        }
    }

    /// Loads the window that starts at `pos`. False past the limit, on a read error, or once cancelled.
    fn load(&mut self, pos: u64) -> bool {
        if pos >= self.limit || self.ctrl.cancel.load(Ordering::Relaxed) {
            return false;
        }
        let n = WINDOW.min(self.limit - pos) as usize;
        self.buf.resize(n, 0);
        if self.src.read(self.start + pos, &mut self.buf).is_err() {
            self.buf.clear();
            return false;
        }
        self.at = pos;
        true
    }

    fn has(&self, pos: u64, n: u64) -> bool {
        pos >= self.at && pos + n <= self.at + self.buf.len() as u64
    }

    fn get<const N: usize>(&mut self, pos: u64) -> Option<[u8; N]> {
        if !self.has(pos, N as u64) && !self.load(pos) {
            return None;
        }
        let i = (pos - self.at) as usize;
        self.buf.get(i..i + N)?.try_into().ok()
    }

    fn byte(&mut self, pos: u64) -> Option<u8> {
        self.get::<1>(pos).map(|b| b[0])
    }

    fn be16(&mut self, pos: u64) -> Option<u64> {
        self.get::<2>(pos).map(|b| u16::from_be_bytes(b) as u64)
    }

    fn be32(&mut self, pos: u64) -> Option<u64> {
        self.get::<4>(pos).map(|b| u32::from_be_bytes(b) as u64)
    }

    fn be64(&mut self, pos: u64) -> Option<u64> {
        self.get::<8>(pos).map(u64::from_be_bytes)
    }

    fn le16(&mut self, pos: u64) -> Option<u64> {
        self.get::<2>(pos).map(|b| u16::from_le_bytes(b) as u64)
    }

    fn le32(&mut self, pos: u64) -> Option<u64> {
        self.get::<4>(pos).map(|b| u32::from_le_bytes(b) as u64)
    }

    /// The first position at or after `from` where `needle` starts.
    fn find(&mut self, from: u64, needle: &[u8]) -> Option<u64> {
        let n = needle.len() as u64;
        let mut pos = from;
        loop {
            if !self.has(pos, n) && !self.load(pos) {
                return None;
            }
            let hay = &self.buf[(pos - self.at) as usize..];
            if let Some(i) = memmem(hay, needle) {
                return Some(pos + i as u64);
            }
            let end = self.at + self.buf.len() as u64;
            if end >= self.limit {
                return None;
            }
            // The next window overlaps this one by the needle, so a match across the edge is found.
            pos = end + 1 - n;
        }
    }
}

fn memmem(hay: &[u8], needle: &[u8]) -> Option<usize> {
    let first = *needle.first()?;
    let mut i = 0;
    while i + needle.len() <= hay.len() {
        let j = hay[i..=hay.len() - needle.len()]
            .iter()
            .position(|&b| b == first)?;
        if hay[i + j..].starts_with(needle) {
            return Some(i + j);
        }
        i += j + 1;
    }
    None
}

/// The size of the file of `kind` that starts at `start`, and its extension; None when it is not a complete file of
/// that kind (cut short, damaged, larger than the kind's limit).
pub fn measure(
    src: &mut Source,
    start: u64,
    kind: Kind,
    ctrl: &BuildControl,
) -> Option<(u64, &'static str)> {
    let mut p = Peek::new(src, start, kind, ctrl);
    let found = match kind {
        Kind::Jpeg => jpeg(&mut p).map(|n| (n, "jpg")),
        Kind::Png => png(&mut p).map(|n| (n, "png")),
        Kind::Pdf => pdf(&mut p).map(|n| (n, "pdf")),
        Kind::Zip => zip(&mut p),
        Kind::Mp4 => mp4(&mut p),
    };
    found.filter(|&(n, _)| n > 0 && n <= p.limit)
}

/// JPEG: marker segments by their lengths; after each start of scan, the coded data up to the next marker (0xFF
/// followed by anything but 0x00, a restart marker or a fill byte); the end-of-image marker ends the file.
fn jpeg(p: &mut Peek) -> Option<u64> {
    let mut pos = 2;
    let mut scanned = false;
    loop {
        if p.byte(pos)? != 0xFF {
            return None;
        }
        while p.byte(pos)? == 0xFF {
            pos += 1;
        }
        let m = p.byte(pos)?;
        pos += 1;
        match m {
            0xD9 => return scanned.then_some(pos),
            0x00 | 0xD8 => return None,
            0x01 | 0xD0..=0xD7 => continue,
            _ => {}
        }
        let len = p.be16(pos)?;
        if len < 2 {
            return None;
        }
        pos += len;
        if m == 0xDA {
            scanned = true;
            loop {
                pos = p.find(pos, &[0xFF])?;
                match p.byte(pos + 1)? {
                    0x00 | 0xD0..=0xD7 => pos += 2,
                    0xFF => pos += 1,
                    _ => break,
                }
            }
        }
    }
}

/// PNG: chunks (length, type, data, CRC) from IHDR to IEND.
fn png(p: &mut Peek) -> Option<u64> {
    let mut pos = 8;
    let mut first = true;
    loop {
        let len = p.be32(pos)?;
        let ty = p.get::<4>(pos + 4)?;
        if len > 0x7FFF_FFFF || !ty.iter().all(u8::is_ascii_alphabetic) || (first && &ty != b"IHDR")
        {
            return None;
        }
        first = false;
        pos += 12 + len;
        if &ty == b"IEND" {
            return Some(pos);
        }
    }
}

/// PDF: up to the end mark `%%EOF` (and its line end). A file saved with changes appended has more than one; the
/// search goes on when what follows an end mark is more PDF (an object, a cross-reference table, a trailer).
fn pdf(p: &mut Peek) -> Option<u64> {
    let mut pos = 5;
    loop {
        let at = p.find(pos, b"%%EOF")?;
        let mut end = at + 5;
        for _ in 0..2 {
            match p.byte(end) {
                Some(b'\r' | b'\n') => end += 1,
                _ => break,
            }
        }
        let mut next = end;
        while next < end + 256 && matches!(p.byte(next), Some(b' ' | b'\t' | b'\r' | b'\n')) {
            next += 1;
        }
        let more = match p.byte(next) {
            Some(b'0'..=b'9') => true,
            Some(b'x' | b't') => {
                let w = p.get::<4>(next);
                w == Some(*b"xref") || w == Some(*b"trai")
            }
            _ => false,
        };
        if !more {
            return Some(end);
        }
        pos = end;
    }
}

/// ZIP: local file entries by their sizes (or up to their data descriptor), the central directory, and the end of
/// central directory record, which must point back at the central directory. Office files (DOCX, XLSX, PPTX) are
/// told apart by the folders in the central directory.
fn zip(p: &mut Peek) -> Option<(u64, &'static str)> {
    let mut pos = 0u64;
    let mut central: Option<u64> = None;
    let mut ext = "zip";
    loop {
        match p.le32(pos)? {
            0x0403_4B50 => {
                if central.is_some() {
                    return None;
                }
                let flags = p.le16(pos + 6)?;
                let size = p.le32(pos + 18)?;
                let data = pos + 30 + p.le16(pos + 26)? + p.le16(pos + 28)?;
                if flags & 0x08 != 0 {
                    // Sizes follow the data: the next record starts after it.
                    let mut q = data;
                    pos = loop {
                        q = p.find(q, b"PK")?;
                        match p.get::<2>(q + 2)? {
                            [7, 8] => break q + 16,
                            [3, 4] | [1, 2] => break q,
                            _ => q += 1,
                        }
                    };
                } else if size == 0xFFFF_FFFF {
                    return None; // ZIP64 sizes are not followed
                } else {
                    pos = data + size;
                }
            }
            0x0201_4B50 => {
                central.get_or_insert(pos);
                let n = p.le16(pos + 28)?;
                if ext == "zip" {
                    let name = p.get::<5>(pos + 46).unwrap_or_default();
                    ext = match &name {
                        [b'w', b'o', b'r', b'd', b'/'] => "docx",
                        [b'x', b'l', b'/', ..] => "xlsx",
                        [b'p', b'p', b't', b'/', ..] => "pptx",
                        _ => "zip",
                    };
                }
                pos += 46 + n + p.le16(pos + 30)? + p.le16(pos + 32)?;
            }
            0x0605_4B50 => {
                let cd_size = p.le32(pos + 12)?;
                let cd_at = p.le32(pos + 16)?;
                let starts = central.unwrap_or(pos);
                if cd_at != starts || cd_at + cd_size != pos {
                    return None;
                }
                return Some((pos + 22 + p.le16(pos + 20)?, ext));
            }
            _ => return None,
        }
    }
}

/// MP4 and QuickTime: the top-level boxes from `ftyp` on, while they are boxes of the format; needs the movie
/// (`moov`) and its data (`mdat`).
fn mp4(p: &mut Peek) -> Option<(u64, &'static str)> {
    const TOP: [&[u8; 4]; 18] = [
        b"ftyp", b"moov", b"mdat", b"free", b"skip", b"wide", b"uuid", b"meta", b"pdin", b"moof",
        b"mfra", b"styp", b"sidx", b"ssix", b"emsg", b"prft", b"udta", b"pnot",
    ];
    let brand = p.get::<4>(8)?;
    let ext = match &brand {
        b"qt  " => "mov",
        b"M4A " | b"M4B " => "m4a",
        [b'3', b'g', ..] => "3gp",
        _ => "mp4",
    };
    let (mut pos, mut moov, mut mdat) = (0u64, false, false);
    while let (Some(size), Some(ty)) = (p.be32(pos), p.get::<4>(pos + 4)) {
        if !TOP.contains(&&ty) || (pos == 0 && &ty != b"ftyp") {
            break;
        }
        let size = match size {
            1 => p.be64(pos + 8)?,
            0 => return None, // "to the end of the file": no end to find
            n => n,
        };
        if size < 8 {
            break;
        }
        moov |= &ty == b"moov";
        mdat |= &ty == b"mdat";
        pos = pos.checked_add(size)?;
        if pos > p.limit {
            return None; // cut short
        }
    }
    (moov && mdat).then_some((pos, ext))
}

/// Where files can start and which places are in use.
struct Area {
    src: Source,
    /// Offset of unit 0, the unit (a cluster, or a 512-byte sector of an image without a known file system) and the
    /// number of units.
    base: u64,
    unit: u64,
    units: u64,
    /// The cluster map and the cluster number of unit 0; None when nothing is known to be in use.
    map: Option<(Bitmap, u64)>,
    /// How the map is read again (after a recovery).
    fs: Fs,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Fs {
    Fat,
    Ntfs,
    Raw,
}

impl Area {
    fn open(root: &str) -> Result<Area> {
        if let Some(vol) = Volume::open(root)? {
            let (base, unit, units) = (
                vol.geo.heap_offset,
                vol.geo.bytes_per_cluster,
                vol.geo.cluster_count,
            );
            return Ok(Area {
                src: vol.src,
                base,
                unit,
                units,
                map: Some((vol.bitmap, 2)),
                fs: Fs::Fat,
            });
        }
        let src = Source::open(root)?;
        if src.drive.is_some() {
            return Self::ntfs(src);
        }
        // An image of another file system, or of none: every sector.
        let units = src.len / 512;
        Ok(Area {
            src,
            base: 0,
            unit: 512,
            units,
            map: None,
            fs: Fs::Raw,
        })
    }

    #[cfg(windows)]
    fn ntfs(mut src: Source) -> Result<Area> {
        let boot = src.boot()?;
        if &boot[3..11] != b"NTFS    " {
            return Err(NexusError::InvalidPath(format!(
                "{}: only NTFS, FAT32 and exFAT drives can be searched",
                src.root
            )));
        }
        let sector = u16::from_le_bytes([boot[0x0B], boot[0x0C]]) as u64;
        let bytes = u64::from_le_bytes(boot[0x28..0x30].try_into().unwrap_or([0; 8])) * sector;
        let (map, bpc) = super::undelete::ntfs_free_space(&src.root)?;
        src.fit_volume(bytes, sector);
        let units = (map.0.len() as u64 * 8).min(src.len / bpc);
        Ok(Area {
            src,
            base: 0,
            unit: bpc,
            units,
            map: Some((map, 0)),
            fs: Fs::Ntfs,
        })
    }

    #[cfg(not(windows))]
    fn ntfs(_src: Source) -> Result<Area> {
        Err(NexusError::Windows("only available on Windows".into()))
    }

    fn used(&self, unit: u64) -> bool {
        self.map
            .as_ref()
            .is_some_and(|(m, first)| m.used(unit + first))
    }

    /// The cluster map as it is now.
    fn reload(&mut self) -> Result<Option<Bitmap>> {
        match self.fs {
            Fs::Raw => Ok(None),
            Fs::Fat => {
                let geo = self
                    .src
                    .locate()?
                    .ok_or_else(|| NexusError::Index("the drive's file system changed".into()))?;
                Ok(Some(super::fat::load_maps(&mut self.src, &geo)?.1))
            }
            #[cfg(windows)]
            Fs::Ntfs => Ok(Some(super::undelete::ntfs_free_space(&self.src.root)?.0)),
            #[cfg(not(windows))]
            Fs::Ntfs => Ok(None),
        }
    }

    fn free_bytes(&self) -> u64 {
        (0..self.units).filter(|&u| !self.used(u)).count() as u64 * self.unit
    }

    /// Units of the file `size` bytes long at unit `first`, and how many of them are in use.
    fn span(&self, first: u64, size: u64) -> (u64, u64) {
        let span = size.div_ceil(self.unit);
        let used = (first..first + span).filter(|&u| self.used(u)).count() as u64;
        (span, used)
    }

    fn search(&mut self, ctrl: &BuildControl, found: &mut Vec<Found>) -> Result<u64> {
        let per_chunk = (CHUNK / self.unit).max(1);
        let mut buf = Vec::new();
        let (mut u, mut scanned) = (0u64, 0u64);
        let mut since_rest = 0u64;
        while u < self.units {
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            if self.used(u) {
                u += 1;
                continue;
            }
            // A run of free units, read in one go.
            let mut n = 1;
            while n < per_chunk && u + n < self.units && !self.used(u + n) {
                n += 1;
            }
            let at = self.base + u * self.unit;
            let bytes = (n * self.unit).min(self.src.len.saturating_sub(at));
            if bytes < 16 {
                break;
            }
            buf.resize(bytes as usize, 0);
            if self.src.read(at, &mut buf).is_err() {
                u += n; // an unreadable stretch (a bad sector) is passed over
                scanned += n * self.unit;
                continue;
            }
            let mut next = u + n;
            for k in 0..n {
                let o = (k * self.unit) as usize;
                let Some(kind) = buf.get(o..o + 16).and_then(detect) else {
                    continue;
                };
                let start = at + k * self.unit;
                if let Some((size, ext)) = measure(&mut self.src, start, kind, ctrl) {
                    let (span, used) = self.span(u + k, size);
                    found.push(Found {
                        offset: start,
                        size,
                        kind,
                        ext,
                        units: span,
                        used,
                    });
                    // Carry on after the file (a picture inside a document is part of it).
                    next = u + k + span.max(1);
                    break;
                }
            }
            scanned += (next.min(u + n) - u) * self.unit;
            u = next;
            ctrl.progress.store(scanned, Ordering::Relaxed);
            // Gives the disk and the processor to other programs now and then.
            since_rest += bytes;
            if since_rest >= 64 << 20 {
                since_rest = 0;
                std::thread::sleep(std::time::Duration::from_millis(2));
            } else {
                std::thread::yield_now();
            }
        }
        Ok(scanned)
    }
}

/// A file found while searching.
struct Found {
    offset: u64,
    size: u64,
    kind: Kind,
    ext: &'static str,
    units: u64,
    used: u64,
}

/// One file found by its signature, in the shape of a deleted file of the scan (`record` is its byte offset).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FoundFile {
    pub record: u64,
    pub name: String,
    pub path: String,
    pub folder_known: bool,
    pub folder_deleted: bool,
    pub size: u64,
    pub kind: &'static str,
    pub verdict: Verdict,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    pub reused_clusters: u64,
    pub total_clusters: u64,
    pub found_by_signature: bool,
}

#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CarveReport {
    pub root: String,
    pub files: Vec<FoundFile>,
    pub total: usize,
    pub truncated: bool,
    /// Bytes of free space read.
    pub records_scanned: u64,
    pub bytes_per_cluster: u64,
    /// Bytes searched in all (the free space, or the whole image).
    pub free_bytes: u64,
    /// "free space" or "whole image".
    pub area: &'static str,
}

/// The name a found file is listed and saved under: its kind and where it was found.
pub fn found_name(offset: u64, ext: &str) -> String {
    format!("found_{offset:010X}.{ext}")
}

/// Searches the free space of a drive (NTFS, FAT32, exFAT) or disk image for files by their signature.
/// `ctrl.progress` counts the bytes read.
pub fn scan(root: &str, limit: usize, ctrl: &BuildControl) -> Result<CarveReport> {
    let mut area = Area::open(root)?;
    let free_bytes = area.free_bytes();
    let mut found = Vec::new();
    let scanned = area.search(ctrl, &mut found)?;
    let shown = format!("{}\\", area.src.root.trim_end_matches('\\'));
    let total = found.len();
    let limit = if limit == 0 { 1000 } else { limit };
    let files = found
        .into_iter()
        .take(limit)
        .map(|f| {
            let name = found_name(f.offset, f.ext);
            let verdict = if f.used == 0 { Verdict::Recoverable } else { Verdict::Partial };
            FoundFile {
                record: f.offset,
                path: format!("{shown}(found by signature)\\{name}"),
                name,
                folder_known: false,
                folder_deleted: false,
                size: f.size,
                kind: f.kind.name(),
                verdict,
                reason: (f.used > 0).then(|| {
                    format!(
                        "{} of its {} clusters belong to other files now: the file may have been split up; the copy can be damaged",
                        f.used, f.units
                    )
                }),
                reused_clusters: f.used,
                total_clusters: f.units,
                found_by_signature: true,
            }
        })
        .collect();
    Ok(CarveReport {
        root: shown,
        files,
        total,
        truncated: total > limit,
        records_scanned: scanned,
        bytes_per_cluster: area.unit,
        free_bytes,
        area: if area.map.is_some() {
            "free space"
        } else {
            "whole image"
        },
    })
}

impl Area {
    /// Writes the file found at `offset` (`size` bytes) to `out`, after checking it is still there.
    fn recover_into(
        &mut self,
        offset: u64,
        size: u64,
        ctrl: &BuildControl,
        out: &mut dyn Write,
    ) -> Result<RecoverResult> {
        let changed =
            || NexusError::Index("the file found there has changed or gone; search again".into());
        // Plan B4, as for deleted files: a FAT32 or exFAT drive nothing else uses is locked for the copy. An NTFS
        // drive is not: its cluster map is read again through a handle of its own, which a lock would refuse.
        #[cfg(windows)]
        let lock = match (&self.src.drive, self.fs) {
            (Some(d), Fs::Fat) => super::undelete::VolumeLock::try_lock(self.src.file(), d),
            _ => None,
        };
        #[cfg(not(windows))]
        let lock: Option<()> = None;
        if offset < self.base || !(offset - self.base).is_multiple_of(self.unit) {
            return Err(changed());
        }
        let first = (offset - self.base) / self.unit;
        if first >= self.units {
            return Err(changed());
        }
        let mut head = [0u8; 16];
        self.src.read(offset, &mut head).map_err(|_| changed())?;
        let kind = detect(&head).ok_or_else(changed)?;
        if measure(&mut self.src, offset, kind, ctrl).map(|m| m.0) != Some(size) {
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            return Err(changed());
        }
        let (span, used) = self.span(first, size);
        if span > 0 && used == span {
            return Err(NexusError::Index(
                "cannot recover this file: every part of it now belongs to other files".into(),
            ));
        }
        let mut buf = vec![0u8; WINDOW as usize];
        let mut writer = Cancellable { inner: out, ctrl };
        let mut done = 0u64;
        while done < size {
            if ctrl.cancel.load(Ordering::Relaxed) {
                return Err(NexusError::Index("Cancelled".into()));
            }
            let n = (size - done).min(WINDOW) as usize;
            self.src.read(offset + done, &mut buf[..n])?;
            writer.write_all(&buf[..n])?;
            done += n as u64;
        }
        // Space taken by another file during the copy may have been read after that file wrote to it.
        if let Some(after) = self.reload()? {
            let first_cluster = self.map.as_ref().map_or(0, |m| m.1);
            let taken = (first..first + span)
                .filter(|&u| !self.used(u) && after.used(u + first_cluster))
                .count();
            if taken > 0 {
                return Err(NexusError::Index(format!(
                    "the drive was in use: {taken} part(s) of the file were taken by another file during the copy, so the copy is not kept; try again when the drive is idle"
                )));
            }
        }
        Ok(RecoverResult {
            path: String::new(),
            bytes: size,
            verdict: if used == 0 {
                Verdict::Recoverable
            } else {
                Verdict::Partial
            },
            reused_clusters: used,
            blank_clusters: 0,
            drive_locked: lock.is_some(),
        })
    }
}

/// Recovers a file found by [`scan`] (at byte `offset`, `size` bytes) into `dest_dir` as `name`: for a drive, a folder
/// on another drive. Never overwrites.
pub fn recover(
    root: &str,
    offset: u64,
    size: u64,
    name: &str,
    dest_dir: &str,
    ctrl: &BuildControl,
) -> Result<RecoverResult> {
    let mut area = Area::open(root)?;
    let drive = area.src.drive.clone();
    let dest = destination(dest_dir, drive.as_deref())?;
    save_recovered(&dest, name, &mut |out| {
        area.recover_into(offset, size, ctrl, out)
    })
}

#[cfg(test)]
mod tests {
    use super::super::fat::testimg::{jpeg, noise, Fat32};
    use super::*;

    fn png(seed: u32) -> Vec<u8> {
        fn chunk(out: &mut Vec<u8>, ty: &[u8; 4], data: &[u8]) {
            out.extend((data.len() as u32).to_be_bytes());
            out.extend(ty);
            out.extend(data);
            let mut crc = flate2::Crc::new();
            crc.update(ty);
            crc.update(data);
            out.extend(crc.sum().to_be_bytes());
        }
        let mut p = b"\x89PNG\r\n\x1a\n".to_vec();
        chunk(&mut p, b"IHDR", &[0, 0, 0, 16, 0, 0, 0, 16, 8, 2, 0, 0, 0]);
        chunk(&mut p, b"IDAT", &noise(1500, seed));
        chunk(&mut p, b"tEXt", b"Comment\0IEND inside text is not the end");
        chunk(&mut p, b"IEND", &[]);
        p
    }

    fn pdf() -> Vec<u8> {
        // Saved twice: the first %%EOF is followed by the appended changes.
        let mut d = b"%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\nxref\n0 2\ntrailer\n<< /Root 1 0 R >>\nstartxref\n9\n%%EOF\n".to_vec();
        d.extend(b"2 0 obj\n<< /Length 900 >>\nstream\n");
        d.extend(noise(900, 21).into_iter().map(|b| b'a' + b % 26));
        d.extend(
            b"\nendstream\nendobj\nxref\n0 1\ntrailer\n<< /Prev 9 >>\nstartxref\n120\n%%EOF\r\n",
        );
        d
    }

    fn docx() -> Vec<u8> {
        let mut z = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        let o = zip::write::SimpleFileOptions::default();
        z.start_file("[Content_Types].xml", o).unwrap();
        z.write_all(b"<Types/>").unwrap();
        z.start_file("word/document.xml", o).unwrap();
        z.write_all(&noise(3000, 31)).unwrap();
        z.finish().unwrap().into_inner()
    }

    fn mp4() -> Vec<u8> {
        let mut m = Vec::new();
        m.extend(24u32.to_be_bytes());
        m.extend(b"ftypisom\0\0\x02\0isommp41");
        let moov = noise(600, 41);
        m.extend((8 + moov.len() as u32).to_be_bytes());
        m.extend(b"moov");
        m.extend(moov);
        let mdat = noise(2500, 42);
        m.extend((8 + mdat.len() as u32).to_be_bytes());
        m.extend(b"mdat");
        m.extend(mdat);
        m
    }

    fn samples() -> Vec<(&'static str, Vec<u8>)> {
        vec![
            ("jpeg", jpeg(4000, 13)),
            ("png", png(14)),
            ("pdf", pdf()),
            ("docx", docx()),
            ("mp4", mp4()),
        ]
    }

    fn ctrl() -> BuildControl {
        BuildControl::default()
    }

    #[test]
    fn signatures_and_ends_are_found() {
        assert_eq!(detect(&jpeg(10, 1)[..16]), Some(Kind::Jpeg));
        assert_eq!(detect(&mp4()[..16]), Some(Kind::Mp4));
        assert_eq!(detect(&[0u8; 16]), None);
        assert_eq!(detect(b"%PDF"), None);
        assert_eq!(memmem(b"abcabd", b"abd"), Some(3));
        assert_eq!(memmem(b"ab", b"abd"), None);
        assert_eq!(found_name(0x1000, "jpg"), "found_0000001000.jpg");
    }

    /// The acceptance check of plan D6: files written into free clusters of a card image with no folder entry at all
    /// are found with their sizes and recovered byte-identical; a file in use is not listed.
    #[test]
    fn files_in_free_clusters_without_any_entry_are_found_and_recovered() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        // a live file that happens to be a JPEG: in use, so not listed
        v.add_file(2, "live.jpg", b"LIVE    JPG", &jpeg(800, 99));
        let mut placed = Vec::new();
        for (kind, data) in samples() {
            v.skip(3); // free space between them
            let n = (data.len() as u64).div_ceil(512);
            let c = v.skip(n);
            let at = v.cluster_at(c);
            v.write(at, &data);
            placed.push((kind, at as u64, data));
        }
        let path = tmp.path().join("wiped.img");
        std::fs::write(&path, &v.img).unwrap();
        let root = path.to_string_lossy().into_owned();
        let report = scan(&root, 0, &ctrl()).unwrap();
        assert_eq!(report.area, "free space");
        assert_eq!(report.files.len(), placed.len(), "{:#?}", report.files);
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        for (kind, at, data) in &placed {
            let f = report
                .files
                .iter()
                .find(|f| f.record == *at)
                .unwrap_or_else(|| panic!("{kind} not found"));
            assert_eq!(f.size, data.len() as u64, "{kind}");
            assert_eq!(f.verdict, Verdict::Recoverable, "{kind}");
            assert!(f.found_by_signature && !f.folder_known);
            let ext = match *kind {
                "jpeg" => "jpg",
                other => other,
            };
            assert!(f.name.ends_with(&format!(".{ext}")), "{}", f.name);
            assert!(f.path.contains("(found by signature)"), "{}", f.path);
            let r = recover(
                &root,
                f.record,
                f.size,
                &f.name,
                &out.to_string_lossy(),
                &ctrl(),
            )
            .unwrap();
            assert_eq!(&std::fs::read(&r.path).unwrap(), data, "{kind}");
        }
        assert!(report.records_scanned > 0 && report.records_scanned <= report.free_bytes);
        // the image is never written
        assert_eq!(std::fs::read(&path).unwrap(), v.img);
        // a size that no longer fits is refused
        let f = &report.files[0];
        let e = recover(
            &root,
            f.record,
            f.size + 1,
            &f.name,
            &out.to_string_lossy(),
            &ctrl(),
        )
        .unwrap_err();
        assert!(e.to_string().contains("search again"), "{e}");
    }

    #[test]
    fn an_image_without_a_file_system_is_searched_whole() {
        let tmp = tempfile::tempdir().unwrap();
        let mut img = noise(512 * 3, 77);
        let mut placed = Vec::new();
        for (kind, data) in samples() {
            let at = img.len();
            img.extend(&data);
            img.resize(img.len().div_ceil(512) * 512 + 1024, 0);
            placed.push((kind, at as u64, data));
        }
        // a JPEG cut short (no end marker before the image ends) is not listed
        let cut = jpeg(3000, 5);
        img.extend(&cut[..1000]);
        let path = tmp.path().join("raw.img");
        std::fs::write(&path, &img).unwrap();
        let root = path.to_string_lossy().into_owned();
        let report = scan(&root, 0, &ctrl()).unwrap();
        assert_eq!(report.area, "whole image");
        assert_eq!(report.files.len(), placed.len(), "{:#?}", report.files);
        let out = tmp.path().join("out");
        std::fs::create_dir(&out).unwrap();
        for (kind, at, data) in &placed {
            let f = report
                .files
                .iter()
                .find(|f| f.record == *at)
                .unwrap_or_else(|| panic!("{kind}"));
            let r = recover(
                &root,
                f.record,
                f.size,
                &f.name,
                &out.to_string_lossy(),
                &ctrl(),
            )
            .unwrap();
            assert_eq!(&std::fs::read(&r.path).unwrap(), data, "{kind}");
        }
        // only the first entries are listed when asked for fewer; the total says how many there are
        let few = scan(&root, 2, &ctrl()).unwrap();
        assert_eq!(
            (few.files.len(), few.total, few.truncated),
            (2, placed.len(), true)
        );
    }

    #[test]
    fn a_file_reaching_into_used_clusters_is_partly_recoverable_and_a_cancel_stops_the_search() {
        let tmp = tempfile::tempdir().unwrap();
        let mut v = Fat32::new();
        let data = jpeg(3000, 8);
        let n = (data.len() as u64).div_ceil(512);
        let c = v.skip(n);
        let at = v.cluster_at(c);
        v.write(at, &data);
        // another file now owns its third cluster (and holds the same bytes, so the JPEG still parses)
        v.set_fat(c + 2, 0x0FFF_FFFF);
        let path = tmp.path().join("card.img");
        std::fs::write(&path, &v.img).unwrap();
        let root = path.to_string_lossy().into_owned();
        let report = scan(&root, 0, &ctrl()).unwrap();
        let f = &report.files[0];
        assert_eq!(f.verdict, Verdict::Partial);
        assert_eq!((f.reused_clusters, f.total_clusters), (1, n));
        assert!(f.reason.as_deref().unwrap_or_default().contains("split up"));
        let c = ctrl();
        c.cancel.store(true, Ordering::Relaxed);
        assert!(scan(&root, 0, &c)
            .unwrap_err()
            .to_string()
            .contains("Cancelled"));
    }
}
