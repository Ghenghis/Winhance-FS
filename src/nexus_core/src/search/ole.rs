//! Old Office files (Word 97-2003 `.doc`, Excel 97-2003 `.xls`, PowerPoint 97-2003 `.ppt`) and Outlook messages
//! (`.msg`): all are OLE compound files, a small file system inside one file ([MS-CFB]). This module reads that
//! container and the text streams inside it, best effort: the words of the document, not its layout.
//!
//! Only the streams that hold text are read (attachments and pictures are skipped by seeking past them), so a large
//! file costs little. A damaged file gives the text that could be read, or an error; it never panics.

use std::io::{Read, Seek, SeekFrom};

use super::extract::{cp1252_text, html_to_text, rtf_to_text};

const SIGNATURE: [u8; 8] = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
/// Sector numbers from here up are markers (end of chain, free, FAT, DIFAT), not sectors.
const MAX_REGULAR: u32 = 0xFFFF_FFFA;
const NO_ENTRY: u32 = 0xFFFF_FFFF;
/// Most bytes read from one stream.
const MAX_STREAM: u64 = 64 << 20;
/// Most directory entries read (a real file has a few hundred at most).
const MAX_ENTRIES: usize = 200_000;
/// Most text kept from one file.
const MAX_TEXT: usize = 32 << 20;

/// Whether a file starts like an OLE compound file.
pub fn is_ole(head: &[u8]) -> bool {
    head.starts_with(&SIGNATURE)
}

fn u16le(b: &[u8], at: usize) -> u16 {
    b.get(at..at + 2)
        .map_or(0, |s| u16::from_le_bytes([s[0], s[1]]))
}

fn u32le(b: &[u8], at: usize) -> u32 {
    b.get(at..at + 4)
        .map_or(0, |s| u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

fn damaged() -> String {
    "not a valid Office file".to_string()
}

/// UTF-16LE text, cut at the first NUL.
pub(crate) fn utf16le(b: &[u8]) -> String {
    let units: Vec<u16> = b
        .as_chunks::<2>()
        .0
        .iter()
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .take_while(|&u| u != 0)
        .collect();
    String::from_utf16_lossy(&units)
}

struct Entry {
    name: String,
    /// 1 storage, 2 stream, 5 root.
    kind: u8,
    left: u32,
    right: u32,
    child: u32,
    start: u32,
    size: u64,
}

/// An OLE compound file opened for reading.
pub struct Cfb<R> {
    r: R,
    shift: u32,
    cutoff: u64,
    fat: Vec<u32>,
    mini_fat: Vec<u32>,
    entries: Vec<Entry>,
    /// The sectors holding the mini stream (where streams under the cutoff size live).
    mini_chain: Vec<u32>,
}

impl<R: Read + Seek> Cfb<R> {
    pub fn open(mut r: R) -> Result<Self, String> {
        let len = r.seek(SeekFrom::End(0)).map_err(|e| e.to_string())?;
        r.seek(SeekFrom::Start(0)).map_err(|e| e.to_string())?;
        let mut h = [0u8; 512];
        r.read_exact(&mut h).map_err(|_| damaged())?;
        if !is_ole(&h) {
            return Err(damaged());
        }
        let shift = u16le(&h, 0x1E) as u32;
        if shift != 9 && shift != 12 {
            return Err(damaged());
        }
        let ssize = 1usize << shift;
        // Sectors the file can hold: chains longer than this loop.
        let sectors = (len / ssize as u64).saturating_sub(1) as usize + 1;
        let mut cfb = Cfb {
            r,
            shift,
            cutoff: u32le(&h, 0x38) as u64,
            fat: Vec::new(),
            mini_fat: Vec::new(),
            entries: Vec::new(),
            mini_chain: Vec::new(),
        };

        // The FAT: its first 109 sectors are listed in the header, the rest in a chain of DIFAT sectors.
        let mut fat_sectors: Vec<u32> = (0..109)
            .map(|i| u32le(&h, 0x4C + i * 4))
            .filter(|&s| s < MAX_REGULAR)
            .collect();
        let mut difat = u32le(&h, 0x44);
        let mut seen = 0usize;
        let per = ssize / 4 - 1;
        while difat < MAX_REGULAR && seen < sectors && fat_sectors.len() < sectors {
            let buf = cfb.sector(difat)?;
            fat_sectors.extend(
                (0..per)
                    .map(|i| u32le(&buf, i * 4))
                    .filter(|&s| s < MAX_REGULAR),
            );
            difat = u32le(&buf, per * 4);
            seen += 1;
        }
        fat_sectors.truncate(sectors);
        let mut fat = Vec::with_capacity(fat_sectors.len() * (ssize / 4));
        for s in fat_sectors {
            let buf = cfb.sector(s)?;
            fat.extend((0..ssize / 4).map(|i| u32le(&buf, i * 4)));
        }
        cfb.fat = fat;

        // The directory.
        let dir = chain(&cfb.fat, u32le(&h, 0x30), sectors);
        'dir: for s in dir {
            let buf = cfb.sector(s)?;
            for e in buf.as_chunks::<128>().0 {
                if cfb.entries.len() >= MAX_ENTRIES {
                    break 'dir;
                }
                let name_len = (u16le(e, 0x40) as usize).min(64);
                let size = if shift == 9 {
                    u32le(e, 0x78) as u64
                } else {
                    u32le(e, 0x78) as u64 | (u32le(e, 0x7C) as u64) << 32
                };
                cfb.entries.push(Entry {
                    name: utf16le(&e[..name_len.saturating_sub(2)]),
                    kind: e[0x42],
                    left: u32le(e, 0x44),
                    right: u32le(e, 0x48),
                    child: u32le(e, 0x4C),
                    start: u32le(e, 0x74),
                    size,
                });
            }
        }
        if cfb.entries.first().is_none_or(|root| root.kind != 5) {
            return Err(damaged());
        }

        // The mini FAT and the mini stream (the root entry's chain).
        let mini_fat_chain = chain(&cfb.fat, u32le(&h, 0x3C), sectors);
        let mut mini_fat = Vec::new();
        for s in mini_fat_chain {
            let buf = cfb.sector(s)?;
            mini_fat.extend((0..ssize / 4).map(|i| u32le(&buf, i * 4)));
        }
        cfb.mini_fat = mini_fat;
        cfb.mini_chain = chain(&cfb.fat, cfb.entries[0].start, sectors);
        Ok(cfb)
    }

    fn sector(&mut self, s: u32) -> Result<Vec<u8>, String> {
        let ssize = 1usize << self.shift;
        let mut buf = vec![0u8; ssize];
        self.r
            .seek(SeekFrom::Start((s as u64 + 1) << self.shift))
            .map_err(|_| damaged())?;
        self.r.read_exact(&mut buf).map_err(|_| damaged())?;
        Ok(buf)
    }

    /// The entries directly inside a storage (the root is 0), in directory order.
    pub fn children(&self, parent: usize) -> Vec<usize> {
        let mut out = Vec::new();
        let Some(p) = self.entries.get(parent) else {
            return out;
        };
        let mut seen = vec![false; self.entries.len()];
        let mut stack = vec![p.child];
        while let Some(i) = stack.pop() {
            if i == NO_ENTRY {
                continue;
            }
            let i = i as usize;
            if i >= self.entries.len() || std::mem::replace(&mut seen[i], true) {
                continue;
            }
            let e = &self.entries[i];
            out.push(i);
            stack.push(e.left);
            stack.push(e.right);
        }
        out.sort_unstable();
        out
    }

    pub fn name(&self, i: usize) -> &str {
        self.entries.get(i).map_or("", |e| e.name.as_str())
    }

    pub fn is_storage(&self, i: usize) -> bool {
        self.entries.get(i).is_some_and(|e| e.kind == 1)
    }

    /// The entry named `name` (letter case ignored) directly inside `parent`.
    pub fn child(&self, parent: usize, name: &str) -> Option<usize> {
        self.children(parent)
            .into_iter()
            .find(|&i| self.entries[i].name.eq_ignore_ascii_case(name))
    }

    /// A stream directly inside the root.
    pub fn top(&mut self, name: &str) -> Option<Vec<u8>> {
        let i = self.child(0, name)?;
        self.read(i, MAX_STREAM).ok()
    }

    /// Up to `max` bytes of a stream. A chain that ends early gives the bytes read before it.
    pub fn read(&mut self, i: usize, max: u64) -> Result<Vec<u8>, String> {
        let (start, size, kind) = match self.entries.get(i) {
            Some(e) => (e.start, e.size, e.kind),
            None => return Err(damaged()),
        };
        if kind != 2 {
            return Err(damaged());
        }
        let size = size.min(max).min(MAX_STREAM) as usize;
        let mut out = Vec::with_capacity(size.min(1 << 20));
        if (size as u64) < self.cutoff {
            let ssize = 1u64 << self.shift;
            let mini = chain(&self.mini_fat, start, size.div_ceil(64));
            for m in mini {
                let at = m as u64 * 64;
                let Some(&s) = self.mini_chain.get((at >> self.shift) as usize) else {
                    break;
                };
                let mut buf = [0u8; 64];
                let pos = ((s as u64 + 1) << self.shift) + (at & (ssize - 1));
                if self.r.seek(SeekFrom::Start(pos)).is_err()
                    || self.r.read_exact(&mut buf).is_err()
                {
                    break;
                }
                out.extend_from_slice(&buf);
            }
        } else {
            let ssize = 1usize << self.shift;
            let sectors = chain(&self.fat, start, size.div_ceil(ssize));
            // Runs of consecutive sectors are read at once.
            let mut k = 0;
            while k < sectors.len() {
                let mut run = 1;
                while k + run < sectors.len() && sectors[k + run] == sectors[k] + run as u32 {
                    run += 1;
                }
                let mut buf = vec![0u8; run * ssize];
                let pos = (sectors[k] as u64 + 1) << self.shift;
                if self.r.seek(SeekFrom::Start(pos)).is_err() {
                    break;
                }
                let got = read_up_to(&mut self.r, &mut buf);
                out.extend_from_slice(&buf[..got]);
                if got < buf.len() {
                    break;
                }
                k += run;
            }
        }
        out.truncate(size);
        Ok(out)
    }
}

fn read_up_to(r: &mut impl Read, buf: &mut [u8]) -> usize {
    let mut got = 0;
    while got < buf.len() {
        match r.read(&mut buf[got..]) {
            Ok(0) | Err(_) => break,
            Ok(n) => got += n,
        }
    }
    got
}

/// A chain of sectors from `start`, at most `max` long (a longer chain loops).
fn chain(table: &[u32], start: u32, max: usize) -> Vec<u32> {
    let mut out = Vec::new();
    let mut s = start;
    while s < MAX_REGULAR && (s as usize) < table.len() && out.len() < max {
        out.push(s);
        s = table[s as usize];
    }
    out
}

/// Which old Office program made a file, by its extension.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Program {
    Word,
    Excel,
    PowerPoint,
}

pub fn program_of(ext: &str) -> Option<Program> {
    match ext {
        "doc" | "dot" => Some(Program::Word),
        "xls" | "xlt" | "xla" => Some(Program::Excel),
        "ppt" | "pps" | "pot" => Some(Program::PowerPoint),
        _ => None,
    }
}

/// Text of an old Office file. The program is guessed from the streams when the extension is wrong.
pub fn office_text<R: Read + Seek>(r: R, hint: Option<Program>) -> Result<String, String> {
    let mut cfb = Cfb::open(r)?;
    let has = |cfb: &Cfb<R>, n: &str| cfb.child(0, n).is_some();
    let program = match hint {
        Some(p) => p,
        None if has(&cfb, "WordDocument") => Program::Word,
        None if has(&cfb, "Workbook") || has(&cfb, "Book") => Program::Excel,
        None if has(&cfb, "PowerPoint Document") => Program::PowerPoint,
        None => return Err(damaged()),
    };
    if has(&cfb, "EncryptionInfo") || has(&cfb, "EncryptedPackage") {
        return Err("encrypted".into());
    }
    let mut text = match program {
        Program::Word => word_text(&mut cfb)?,
        Program::Excel => excel_text(&mut cfb)?,
        Program::PowerPoint => powerpoint_text(&mut cfb)?,
    };
    cap(&mut text);
    Ok(text)
}

fn cap(text: &mut String) {
    if text.len() > MAX_TEXT {
        let mut end = MAX_TEXT;
        while !text.is_char_boundary(end) {
            end -= 1;
        }
        text.truncate(end);
    }
}

// ----- Word 97-2003 -----

/// Text of a Word document: the pieces of text listed in its piece table ([MS-DOC] 2.8.35), with field codes
/// dropped and their results kept.
fn word_text<R: Read + Seek>(cfb: &mut Cfb<R>) -> Result<String, String> {
    let wd = cfb.top("WordDocument").ok_or_else(damaged)?;
    if wd.len() < 0x22 {
        return Err(damaged());
    }
    let ident = u16le(&wd, 0);
    let flags = u16le(&wd, 0x0A);
    if flags & 0x0100 != 0 {
        return Err("encrypted".into());
    }
    let mut raw = String::new();
    if ident == 0xA5EC {
        // FibBase (32 bytes), then three arrays, each after its count: 16-bit values, 32-bit values, and 64-bit
        // (offset, length) pairs, whose 34th is the piece table's place in the table stream.
        let csw = u16le(&wd, 0x20) as usize;
        let lw_at = 0x22 + csw * 2;
        let cslw = u16le(&wd, lw_at) as usize;
        let fc_at = lw_at + 2 + cslw * 4;
        let pairs = u16le(&wd, fc_at) as usize;
        if pairs > 33 {
            let at = fc_at + 2 + 33 * 8;
            let (fc_clx, lcb_clx) = (u32le(&wd, at) as usize, u32le(&wd, at + 4) as usize);
            let table = if flags & 0x0200 != 0 {
                "1Table"
            } else {
                "0Table"
            };
            if let Some(table) = cfb.top(table) {
                if let Some(clx) = fc_clx
                    .checked_add(lcb_clx)
                    .and_then(|end| table.get(fc_clx..end))
                {
                    pieces(clx, &wd, &mut raw);
                }
            }
        }
    }
    if raw.is_empty() {
        // Word 6 and 95, or no piece table: the text is one run of 8-bit characters from fcMin to fcMac.
        let (min, mac) = (u32le(&wd, 0x18) as usize, u32le(&wd, 0x1C) as usize);
        if let Some(b) = wd.get(min..mac.min(wd.len())) {
            raw = cp1252_text(b);
        }
    }
    Ok(word_clean(&raw))
}

/// Appends the text of each piece of a Clx (the piece table) to `out`.
fn pieces(clx: &[u8], wd: &[u8], out: &mut String) {
    let mut i = 0;
    // Prc entries (formatting) come first; the Pcdt (0x02) holds the pieces.
    while i < clx.len() {
        match clx[i] {
            1 => i += 3 + u16le(clx, i + 1) as usize,
            2 => {
                let lcb = u32le(clx, i + 1) as usize;
                let Some(plc) = clx.get(i + 5..(i + 5).saturating_add(lcb).min(clx.len())) else {
                    return;
                };
                if plc.len() < 4 {
                    return;
                }
                let n = (plc.len() - 4) / 12;
                for k in 0..n {
                    let (cp0, cp1) = (u32le(plc, k * 4), u32le(plc, k * 4 + 4));
                    let chars = cp1.saturating_sub(cp0) as usize;
                    let fc = u32le(plc, (n + 1) * 4 + k * 8 + 2);
                    if fc & 0x4000_0000 != 0 {
                        let at = ((fc & 0x3FFF_FFFF) / 2) as usize;
                        if let Some(b) = wd.get(at..at.saturating_add(chars).min(wd.len())) {
                            out.push_str(&cp1252_text(b));
                        }
                    } else {
                        let at = fc as usize;
                        let end = at.saturating_add(chars.saturating_mul(2)).min(wd.len());
                        if let Some(b) = wd.get(at..end) {
                            let units: Vec<u16> = b
                                .as_chunks::<2>()
                                .0
                                .iter()
                                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                                .collect();
                            out.push_str(&String::from_utf16_lossy(&units));
                        }
                    }
                    if out.len() > MAX_TEXT {
                        return;
                    }
                }
                return;
            }
            _ => return,
        }
    }
}

/// Word's special characters: paragraph and cell marks become breaks, field codes ({ HYPERLINK "..." }) are
/// dropped while their results stay, and object anchors go.
fn word_clean(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    // For each open field: whether its code (before the separator) is being read.
    let mut fields: Vec<bool> = Vec::new();
    for c in raw.chars() {
        match c {
            '\u{13}' => fields.push(true),
            '\u{14}' => {
                if let Some(code) = fields.last_mut() {
                    *code = false;
                }
            }
            '\u{15}' => {
                fields.pop();
            }
            _ if fields.iter().any(|&code| code) => {}
            '\r' | '\u{0B}' | '\u{0C}' | '\u{0E}' => out.push('\n'),
            '\u{07}' | '\t' => out.push(' '),
            '\u{1E}' => out.push('-'),
            '\u{A0}' => out.push(' '),
            c if (c as u32) < 0x20 && c != '\n' => {}
            c => out.push(c),
        }
    }
    out
}

// ----- Excel 97-2003 -----

/// Text of a workbook: sheet names, the shared strings (every typed text cell of BIFF8) and the text results of
/// formulas. Numbers are not indexed, as for .xlsx.
fn excel_text<R: Read + Seek>(cfb: &mut Cfb<R>) -> Result<String, String> {
    let wb = cfb
        .top("Workbook")
        .or_else(|| cfb.top("Book"))
        .ok_or_else(damaged)?;
    let mut records: Vec<(u16, &[u8])> = Vec::new();
    let mut pos = 0;
    while pos + 4 <= wb.len() {
        let id = u16le(&wb, pos);
        let len = u16le(&wb, pos + 2) as usize;
        let end = (pos + 4 + len).min(wb.len());
        records.push((id, &wb[pos + 4..end]));
        pos = end;
    }
    // BIFF8 (Excel 97 and later) unless the first BOF says BIFF5 (Excel 5 and 95).
    let biff8 = records
        .iter()
        .find(|(id, _)| *id == 0x0809)
        .is_none_or(|(_, d)| u16le(d, 0) >= 0x0600);
    let mut out = String::new();
    let mut i = 0;
    while i < records.len() {
        let (id, data) = records[i];
        match id {
            0x002F => return Err("encrypted".into()),
            // BOUNDSHEET: a sheet's name.
            0x0085 if data.len() > 7 => {
                let cch = data[6] as usize;
                if biff8 {
                    let mut s = Segments::new(vec![&data[7..]]);
                    let flags = s.byte().unwrap_or(0);
                    s.chars(cch, flags & 1 != 0, &mut out);
                } else {
                    out.push_str(&cp1252_text(&data[7..(7 + cch).min(data.len())]));
                }
                out.push('\n');
            }
            // SST: the shared strings, continued in the CONTINUE records after it.
            0x00FC => {
                let mut segs = vec![data];
                while i + 1 < records.len() && records[i + 1].0 == 0x003C {
                    i += 1;
                    segs.push(records[i].1);
                }
                shared_strings(segs, &mut out);
            }
            // LABEL, RSTRING (a cell's text in BIFF5) and STRING (a formula's text result).
            0x0204 | 0x00D6 | 0x0207 => {
                let at = if id == 0x0207 { 0 } else { 6 };
                if let Some(rest) = data.get(at..) {
                    let cch = u16le(rest, 0) as usize;
                    if biff8 {
                        let mut s = Segments::new(vec![rest.get(2..).unwrap_or(&[])]);
                        let flags = s.byte().unwrap_or(0);
                        s.chars(cch, flags & 1 != 0, &mut out);
                    } else if let Some(b) = rest.get(2..(2 + cch).min(rest.len())) {
                        out.push_str(&cp1252_text(b));
                    }
                    out.push('\n');
                }
            }
            _ => {}
        }
        if out.len() > MAX_TEXT {
            break;
        }
        i += 1;
    }
    Ok(out)
}

/// Bytes of a record and its CONTINUE records, read as one run except where a string's characters cross into the
/// next record: there the next record starts with a new flags byte saying whether the characters are 8 or 16 bits.
struct Segments<'a> {
    segs: Vec<&'a [u8]>,
    i: usize,
    pos: usize,
}

impl<'a> Segments<'a> {
    fn new(segs: Vec<&'a [u8]>) -> Self {
        Segments { segs, i: 0, pos: 0 }
    }

    fn byte(&mut self) -> Option<u8> {
        while self.i < self.segs.len() && self.pos >= self.segs[self.i].len() {
            self.i += 1;
            self.pos = 0;
        }
        let b = *self.segs.get(self.i)?.get(self.pos)?;
        self.pos += 1;
        Some(b)
    }

    fn u16(&mut self) -> Option<u16> {
        Some(u16::from_le_bytes([self.byte()?, self.byte()?]))
    }

    fn u32(&mut self) -> Option<u32> {
        Some(u32::from_le_bytes([
            self.byte()?,
            self.byte()?,
            self.byte()?,
            self.byte()?,
        ]))
    }

    fn skip(&mut self, mut n: usize) {
        while n > 0 && self.i < self.segs.len() {
            let left = self.segs[self.i].len() - self.pos.min(self.segs[self.i].len());
            if left == 0 {
                self.i += 1;
                self.pos = 0;
                continue;
            }
            let k = left.min(n);
            self.pos += k;
            n -= k;
        }
    }

    /// `cch` characters, 16-bit when `high`. Returns false when the data ended first.
    fn chars(&mut self, cch: usize, mut high: bool, out: &mut String) -> bool {
        let mut left = cch;
        let mut units: Vec<u16> = Vec::with_capacity(cch.min(4096));
        while left > 0 {
            let Some(seg) = self.segs.get(self.i) else {
                break;
            };
            if self.pos >= seg.len() {
                // Characters continue in the next record, after its own flags byte.
                self.i += 1;
                self.pos = 0;
                match self.segs.get(self.i).and_then(|s| s.first()) {
                    Some(&f) => {
                        high = f & 1 != 0;
                        self.pos = 1;
                    }
                    None => break,
                }
                continue;
            }
            if high {
                if self.pos + 1 >= seg.len() {
                    self.pos = seg.len();
                    continue;
                }
                units.push(u16::from_le_bytes([seg[self.pos], seg[self.pos + 1]]));
                self.pos += 2;
            } else {
                units.push(seg[self.pos] as u16);
                self.pos += 1;
            }
            left -= 1;
        }
        out.push_str(&String::from_utf16_lossy(&units));
        left == 0
    }
}

/// The SST record's strings ([MS-XLS] 2.5.293 XLUnicodeRichExtendedString), one per line.
fn shared_strings(segs: Vec<&[u8]>, out: &mut String) {
    let mut s = Segments::new(segs);
    let _total = s.u32();
    let Some(unique) = s.u32() else {
        return;
    };
    for _ in 0..unique.min(4_000_000) {
        let Some(cch) = s.u16() else {
            return;
        };
        let Some(flags) = s.byte() else {
            return;
        };
        let runs = if flags & 0x08 != 0 {
            s.u16().unwrap_or(0) as usize
        } else {
            0
        };
        let ext = if flags & 0x04 != 0 {
            s.u32().unwrap_or(0) as usize
        } else {
            0
        };
        if !s.chars(cch as usize, flags & 1 != 0, out) {
            return;
        }
        out.push('\n');
        s.skip(runs * 4);
        s.skip(ext);
        if out.len() > MAX_TEXT {
            return;
        }
    }
}

// ----- PowerPoint 97-2003 -----

/// Text of a presentation: every text atom of the slides and notes ([MS-PPT] TextCharsAtom, TextBytesAtom); the
/// masters' sample text ("Click to edit Master title style") is left out.
fn powerpoint_text<R: Read + Seek>(cfb: &mut Cfb<R>) -> Result<String, String> {
    if cfb.child(0, "EncryptedSummary").is_some() {
        return Err("encrypted".into());
    }
    let doc = cfb.top("PowerPoint Document").ok_or_else(damaged)?;
    let mut out = String::new();
    ppt_records(&doc, 0, doc.len(), 0, &mut out);
    Ok(out)
}

fn ppt_records(b: &[u8], start: usize, end: usize, depth: usize, out: &mut String) {
    const MAIN_MASTER: u16 = 0x03F8;
    const TEXT_CHARS: u16 = 0x0FA0;
    const TEXT_BYTES: u16 = 0x0FA8;
    let mut pos = start;
    while pos + 8 <= end && out.len() <= MAX_TEXT {
        let ver_inst = u16le(b, pos);
        let kind = u16le(b, pos + 2);
        let len = u32le(b, pos + 4) as usize;
        let body = pos + 8;
        let body_end = body.saturating_add(len).min(end);
        if ver_inst & 0x000F == 0x000F {
            if kind != MAIN_MASTER && depth < 32 {
                ppt_records(b, body, body_end, depth + 1, out);
            }
        } else if kind == TEXT_CHARS {
            push_line(out, &utf16le_all(&b[body..body_end]));
        } else if kind == TEXT_BYTES {
            push_line(out, &cp1252_text(&b[body..body_end]));
        }
        pos = body_end;
    }
}

/// UTF-16LE text, NULs and all (text atoms are not NUL-terminated).
fn utf16le_all(b: &[u8]) -> String {
    let units: Vec<u16> = b
        .as_chunks::<2>()
        .0
        .iter()
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    String::from_utf16_lossy(&units)
}

fn push_line(out: &mut String, text: &str) {
    for c in text.chars() {
        match c {
            '\r' | '\u{0B}' => out.push('\n'),
            c if (c as u32) < 0x20 && c != '\n' && c != '\t' => out.push(' '),
            c => out.push(c),
        }
    }
    out.push('\n');
}

// ----- Outlook .msg -----

/// Text of an Outlook message ([MS-OXMSG]): subject, sender, recipients, the body (plain text, else HTML, else the
/// compressed RTF body) and the names of the attachments.
pub fn msg_text<R: Read + Seek>(r: R) -> Result<String, String> {
    let mut cfb = Cfb::open(r).map_err(|_| "not a valid Outlook message".to_string())?;
    if cfb.child(0, "__properties_version1.0").is_none()
        && !cfb
            .children(0)
            .iter()
            .any(|&i| cfb.name(i).starts_with("__substg1.0_"))
    {
        return Err("not a valid Outlook message".into());
    }
    let mut out = String::new();
    let line = |out: &mut String, label: &str, value: Option<String>| {
        if let Some(v) = value.filter(|v| !v.trim().is_empty()) {
            out.push_str(label);
            out.push_str(": ");
            out.push_str(v.trim());
            out.push('\n');
        }
    };
    let subject = msg_string(&mut cfb, 0, 0x0037);
    line(&mut out, "Subject", subject);
    let sender_name = msg_string(&mut cfb, 0, 0x0C1A).or_else(|| msg_string(&mut cfb, 0, 0x0042));
    let sender_mail = msg_string(&mut cfb, 0, 0x5D01)
        .or_else(|| msg_string(&mut cfb, 0, 0x0C1F))
        .or_else(|| msg_string(&mut cfb, 0, 0x0065))
        .filter(|m| m.contains('@'));
    let from = match (sender_name, sender_mail) {
        (Some(n), Some(m)) if !n.eq_ignore_ascii_case(&m) => Some(format!("{n} <{m}>")),
        (Some(n), _) => Some(n),
        (None, m) => m,
    };
    line(&mut out, "From", from);
    let to = msg_string(&mut cfb, 0, 0x0E04);
    line(&mut out, "To", to);
    let cc = msg_string(&mut cfb, 0, 0x0E03);
    line(&mut out, "Cc", cc);

    // Recipients' addresses (the To and Cc lines above hold display names only).
    let mut addresses = Vec::new();
    let mut attachments = Vec::new();
    for i in cfb.children(0) {
        let name = cfb.name(i).to_ascii_lowercase();
        if !cfb.is_storage(i) {
            continue;
        }
        if name.starts_with("__recip_version1.0_") {
            let mail = msg_string(&mut cfb, i, 0x39FE).or_else(|| msg_string(&mut cfb, i, 0x3003));
            if let Some(m) = mail.filter(|m| m.contains('@')) {
                addresses.push(m);
            }
        } else if name.starts_with("__attach_version1.0_") {
            let file = msg_string(&mut cfb, i, 0x3707)
                .or_else(|| msg_string(&mut cfb, i, 0x3704))
                .or_else(|| msg_string(&mut cfb, i, 0x3001));
            if let Some(f) = file {
                attachments.push(f);
            }
        }
    }
    if !addresses.is_empty() {
        line(&mut out, "Recipients", Some(addresses.join(", ")));
    }
    out.push('\n');

    let body = msg_string(&mut cfb, 0, 0x1000)
        .filter(|b| !b.trim().is_empty())
        .or_else(|| {
            let html = msg_binary(&mut cfb, 0, 0x1013)
                .map(|b| crate::search::extract::decode_text(&b).unwrap_or_default())
                .or_else(|| msg_string(&mut cfb, 0, 0x1013))?;
            Some(html_to_text(&html))
        })
        .or_else(|| {
            let rtf = decompress_rtf(&msg_binary(&mut cfb, 0, 0x1009)?)?;
            Some(rtf_to_text(&cp1252_text(&rtf)))
        });
    if let Some(b) = body {
        out.push_str(&b);
        out.push('\n');
    }
    if !attachments.is_empty() {
        out.push_str("Attachments: ");
        out.push_str(&attachments.join(", "));
        out.push('\n');
    }
    cap(&mut out);
    Ok(out)
}

/// A string property of a message, recipient or attachment: `__substg1.0_TTTT001F` (UTF-16) or `...001E` (8-bit).
fn msg_string<R: Read + Seek>(cfb: &mut Cfb<R>, parent: usize, tag: u16) -> Option<String> {
    if let Some(i) = cfb.child(parent, &format!("__substg1.0_{tag:04X}001F")) {
        return cfb.read(i, MAX_STREAM).ok().map(|b| utf16le(&b));
    }
    let i = cfb.child(parent, &format!("__substg1.0_{tag:04X}001E"))?;
    let b = cfb.read(i, MAX_STREAM).ok()?;
    let b = match b.iter().position(|&c| c == 0) {
        Some(end) => &b[..end],
        None => &b[..],
    };
    Some(match std::str::from_utf8(b) {
        Ok(s) => s.to_owned(),
        Err(_) => cp1252_text(b),
    })
}

fn msg_binary<R: Read + Seek>(cfb: &mut Cfb<R>, parent: usize, tag: u16) -> Option<Vec<u8>> {
    let i = cfb.child(parent, &format!("__substg1.0_{tag:04X}0102"))?;
    cfb.read(i, MAX_STREAM).ok()
}

/// The RTF of a compressed-RTF body ([MS-OXRTFCP]): "LZFu" (compressed) or "MELA" (stored).
pub(crate) fn decompress_rtf(b: &[u8]) -> Option<Vec<u8>> {
    const PREBUF: &[u8] = b"{\\rtf1\\ansi\\mac\\deff0\\deftab720{\\fonttbl;}{\\f0\\fnil \\froman \\fswiss \\fmodern \\fscript \\fdecor MS Sans SerifSymbolArialTimes New RomanCourier{\\colortbl\\red0\\green0\\blue0\r\n\\par \\pard\\plain\\f0\\fs20\\b\\i\\u\\tab\\tx";
    if b.len() < 16 {
        return None;
    }
    let raw_size = (u32le(b, 4) as usize).min(MAX_TEXT);
    let data = &b[16..];
    match &b[8..12] {
        b"MELA" => return Some(data[..raw_size.min(data.len())].to_vec()),
        b"LZFu" => {}
        _ => return None,
    }
    let mut dict = [0u8; 4096];
    dict[..PREBUF.len()].copy_from_slice(PREBUF);
    let mut wp = PREBUF.len();
    let mut out = Vec::with_capacity(raw_size);
    let mut i = 0;
    'outer: while i < data.len() && out.len() < raw_size {
        let control = data[i];
        i += 1;
        for bit in 0..8 {
            if i >= data.len() || out.len() >= raw_size {
                break 'outer;
            }
            if control & (1 << bit) == 0 {
                let c = data[i];
                i += 1;
                out.push(c);
                dict[wp] = c;
                wp = (wp + 1) % 4096;
            } else {
                if i + 1 >= data.len() {
                    break 'outer;
                }
                let word = u16::from_be_bytes([data[i], data[i + 1]]);
                i += 2;
                let offset = (word >> 4) as usize;
                let len = (word & 0x0F) as usize + 2;
                if offset == wp {
                    break 'outer;
                }
                for k in 0..len {
                    let c = dict[(offset + k) % 4096];
                    out.push(c);
                    dict[wp] = c;
                    wp = (wp + 1) % 4096;
                }
            }
        }
    }
    Some(out)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::io::Cursor;

    /// A minimal compound-file writer for test samples: version 3 (512-byte sectors), streams of 4096 bytes or more
    /// in regular sectors and smaller ones in the mini stream, as Office writes them. `items` are paths
    /// ("__recip_version1.0_#00000000/__substg1.0_3001001F") with their bytes; storages are made as needed.
    pub fn compound(items: &[(&str, Vec<u8>)]) -> Vec<u8> {
        const SS: usize = 512;
        const ENDC: u32 = 0xFFFF_FFFE;
        const FREE: u32 = 0xFFFF_FFFF;
        // Directory: entry 0 is the root; each storage's children are chained through `right`.
        struct D {
            name: String,
            kind: u8,
            child: Vec<usize>,
            data: Vec<u8>,
            start: u32,
        }
        let mut dirs = vec![D {
            name: "Root Entry".into(),
            kind: 5,
            child: vec![],
            data: vec![],
            start: ENDC,
        }];
        for (path, data) in items {
            let mut parent = 0;
            let parts: Vec<&str> = path.split('/').collect();
            for (k, part) in parts.iter().enumerate() {
                let last = k + 1 == parts.len();
                let found = dirs[parent]
                    .child
                    .iter()
                    .copied()
                    .find(|&c| dirs[c].name == *part);
                parent = match found {
                    Some(c) => c,
                    None => {
                        dirs.push(D {
                            name: part.to_string(),
                            kind: if last { 2 } else { 1 },
                            child: vec![],
                            data: if last { data.clone() } else { vec![] },
                            start: ENDC,
                        });
                        let n = dirs.len() - 1;
                        dirs[parent].child.push(n);
                        n
                    }
                };
            }
        }
        // Siblings in the order of [MS-CFB] (shorter names first, then by upper-case name), so that a chain to the
        // right is a valid search tree, as Windows' own reader requires.
        for k in 0..dirs.len() {
            let mut child = std::mem::take(&mut dirs[k].child);
            child.sort_by_key(|&c| {
                let n: Vec<u16> = dirs[c].name.to_uppercase().encode_utf16().collect();
                (n.len(), n)
            });
            dirs[k].child = child;
        }
        // Sectors: regular streams first, then the mini stream, mini FAT, directory, FAT.
        let mut sectors: Vec<[u8; SS]> = Vec::new();
        let mut fat: Vec<u32> = Vec::new();
        let put = |bytes: &[u8], sectors: &mut Vec<[u8; SS]>, fat: &mut Vec<u32>| -> u32 {
            if bytes.is_empty() {
                return ENDC;
            }
            let first = sectors.len() as u32;
            for (k, c) in bytes.chunks(SS).enumerate() {
                let mut s = [0u8; SS];
                s[..c.len()].copy_from_slice(c);
                sectors.push(s);
                let last = (k + 1) * SS >= bytes.len();
                fat.push(if last { ENDC } else { sectors.len() as u32 });
            }
            first
        };
        let mut mini = Vec::new();
        let mut mini_fat: Vec<u32> = Vec::new();
        for d in dirs.iter_mut().skip(1) {
            if d.kind != 2 {
                continue;
            }
            if d.data.len() >= 4096 {
                d.start = put(&d.data, &mut sectors, &mut fat);
            } else if !d.data.is_empty() {
                let first = (mini.len() / 64) as u32;
                let n = d.data.len().div_ceil(64);
                mini.extend_from_slice(&d.data);
                mini.resize(mini.len().div_ceil(64) * 64, 0);
                for k in 0..n {
                    mini_fat.push(if k + 1 == n {
                        ENDC
                    } else {
                        first + k as u32 + 1
                    });
                }
                d.start = first;
            }
        }
        dirs[0].start = put(&mini, &mut sectors, &mut fat);
        let mini_len = mini.len();
        let mf_bytes: Vec<u8> = mini_fat.iter().flat_map(|v| v.to_le_bytes()).collect();
        let mf_start = put(&mf_bytes, &mut sectors, &mut fat);
        let mut dir_bytes = Vec::new();
        for (i, d) in dirs.iter().enumerate() {
            let mut e = [0u8; 128];
            let name: Vec<u16> = d.name.encode_utf16().collect();
            for (k, u) in name.iter().enumerate() {
                e[k * 2..k * 2 + 2].copy_from_slice(&u.to_le_bytes());
            }
            e[0x40..0x42].copy_from_slice(&(((name.len() + 1) * 2) as u16).to_le_bytes());
            e[0x42] = d.kind;
            e[0x43] = 1; // black
                         // Siblings as a chain to the right: valid (if unbalanced) red-black trees are not required by readers.
            let right = dirs
                .iter()
                .position(|p| p.child.contains(&i))
                .and_then(|p| {
                    let sib = &dirs[p].child;
                    let at = sib.iter().position(|&c| c == i)?;
                    sib.get(at + 1).copied()
                })
                .map_or(FREE, |r| r as u32);
            e[0x44..0x48].copy_from_slice(&FREE.to_le_bytes());
            e[0x48..0x4C].copy_from_slice(&right.to_le_bytes());
            let child = d.child.first().map_or(FREE, |&c| c as u32);
            e[0x4C..0x50].copy_from_slice(&child.to_le_bytes());
            e[0x74..0x78].copy_from_slice(&d.start.to_le_bytes());
            let size = if i == 0 { mini_len } else { d.data.len() } as u32;
            e[0x78..0x7C].copy_from_slice(&size.to_le_bytes());
            dir_bytes.extend_from_slice(&e);
        }
        while dir_bytes.len() % SS != 0 {
            let mut e = [0u8; 128];
            e[0x44..0x50].fill(0xFF);
            dir_bytes.extend_from_slice(&e);
        }
        let dir_start = put(&dir_bytes, &mut sectors, &mut fat);
        // FAT sectors mark themselves 0xFFFFFFFD.
        let n_fat = (fat.len() + 1).div_ceil(SS / 4 - 1).max(1);
        let fat_first = sectors.len() as u32;
        for _ in 0..n_fat {
            fat.push(0xFFFF_FFFD);
            sectors.push([0u8; SS]);
        }
        fat.resize(n_fat * SS / 4, FREE);
        for (k, chunk) in fat.chunks(SS / 4).enumerate() {
            for (j, v) in chunk.iter().enumerate() {
                sectors[fat_first as usize + k][j * 4..j * 4 + 4].copy_from_slice(&v.to_le_bytes());
            }
        }
        let mut h = [0u8; SS];
        h[..8].copy_from_slice(&SIGNATURE);
        h[0x18..0x1A].copy_from_slice(&0x3Eu16.to_le_bytes());
        h[0x1A..0x1C].copy_from_slice(&3u16.to_le_bytes());
        h[0x1C..0x1E].copy_from_slice(&0xFFFEu16.to_le_bytes());
        h[0x1E..0x20].copy_from_slice(&9u16.to_le_bytes());
        h[0x20..0x22].copy_from_slice(&6u16.to_le_bytes());
        h[0x2C..0x30].copy_from_slice(&(n_fat as u32).to_le_bytes());
        h[0x30..0x34].copy_from_slice(&dir_start.to_le_bytes());
        h[0x38..0x3C].copy_from_slice(&4096u32.to_le_bytes());
        h[0x3C..0x40].copy_from_slice(&mf_start.to_le_bytes());
        let n_mf = mf_bytes.len().div_ceil(SS) as u32;
        h[0x40..0x44].copy_from_slice(&n_mf.to_le_bytes());
        h[0x44..0x48].copy_from_slice(&ENDC.to_le_bytes());
        for k in 0..109 {
            let v = if k < n_fat {
                fat_first + k as u32
            } else {
                FREE
            };
            h[0x4C + k * 4..0x50 + k * 4].copy_from_slice(&v.to_le_bytes());
        }
        let mut out = h.to_vec();
        for s in sectors {
            out.extend_from_slice(&s);
        }
        out
    }

    fn utf16(s: &str) -> Vec<u8> {
        s.encode_utf16().flat_map(u16::to_le_bytes).collect()
    }

    /// A Word 97 document whose text is `pieces`: (text, stored as 8-bit) in a piece table.
    pub fn word_doc(pieces: &[(&str, bool)]) -> Vec<u8> {
        // FIB: base (32 bytes), csw = 14 shorts, cslw = 22 longs, cbRgFcLcb = 0x5D pairs (Word 97).
        let mut wd = vec![0u8; 0x22 + 28 + 2 + 88 + 2 + 0x5D * 8];
        wd[0..2].copy_from_slice(&0xA5ECu16.to_le_bytes());
        wd[2..4].copy_from_slice(&0x00C1u16.to_le_bytes());
        wd[0x0A..0x0C].copy_from_slice(&0x0200u16.to_le_bytes()); // the table stream is 1Table
        wd[0x20..0x22].copy_from_slice(&14u16.to_le_bytes());
        let lw_at = 0x22 + 28;
        wd[lw_at..lw_at + 2].copy_from_slice(&22u16.to_le_bytes());
        let fc_at = lw_at + 2 + 88;
        wd[fc_at..fc_at + 2].copy_from_slice(&0x5Du16.to_le_bytes());
        // The text, then the piece table pointing into it.
        let mut cps = vec![0u32];
        let mut fcs = Vec::new();
        for (text, compressed) in pieces {
            let at = wd.len() as u32;
            if *compressed {
                fcs.push((at * 2) | 0x4000_0000);
                wd.extend(text.chars().map(|c| c as u8));
            } else {
                fcs.push(at);
                wd.extend(utf16(text));
            }
            cps.push(cps.last().unwrap() + text.chars().count() as u32);
        }
        let mut plc = Vec::new();
        for cp in &cps {
            plc.extend(cp.to_le_bytes());
        }
        for fc in &fcs {
            plc.extend([0, 0]);
            plc.extend(fc.to_le_bytes());
            plc.extend([0, 0]);
        }
        let mut table = vec![0u8; 64]; // other structures would be here
        let clx_at = table.len() as u32;
        table.extend([1, 2, 0, 0xAA, 0xBB]); // a Prc with 2 bytes of formatting
        table.push(2);
        table.extend((plc.len() as u32).to_le_bytes());
        table.extend(&plc);
        let clx_len = table.len() as u32 - clx_at;
        let at = fc_at + 2 + 33 * 8;
        wd[at..at + 4].copy_from_slice(&clx_at.to_le_bytes());
        wd[at + 4..at + 8].copy_from_slice(&clx_len.to_le_bytes());
        wd.resize(wd.len().max(4096), 0);
        compound(&[("WordDocument", wd), ("1Table", table)])
    }

    fn record(id: u16, data: &[u8]) -> Vec<u8> {
        let mut r = id.to_le_bytes().to_vec();
        r.extend((data.len() as u16).to_le_bytes());
        r.extend(data);
        r
    }

    /// An Excel 97 workbook with sheet names and shared strings, the last string split over a CONTINUE record
    /// (its second half stored as 16-bit characters).
    pub fn excel_xls(sheet: &str, strings: &[&str], split: &str) -> Vec<u8> {
        let mut wb = record(0x0809, &[0x00, 0x06, 0x05, 0x00, 0, 0, 0, 0]);
        let mut bs = vec![0u8; 6];
        bs.push(sheet.len() as u8);
        bs.push(0);
        bs.extend(sheet.bytes());
        wb.extend(record(0x0085, &bs));
        let n = strings.len() as u32 + 1;
        let mut sst = n.to_le_bytes().to_vec();
        sst.extend(n.to_le_bytes());
        for s in strings {
            sst.extend((s.chars().count() as u16).to_le_bytes());
            sst.push(1); // 16-bit characters
            sst.extend(utf16(s));
        }
        // A rich string (2 runs) split in the middle of its characters.
        let (a, b) = split.split_at(split.len() / 2);
        sst.extend((split.chars().count() as u16).to_le_bytes());
        sst.push(0x08);
        sst.extend(2u16.to_le_bytes());
        sst.extend(a.bytes());
        wb.extend(record(0x00FC, &sst));
        let mut cont = vec![1u8]; // the rest is 16-bit
        cont.extend(utf16(b));
        cont.extend([0u8; 8]); // the two formatting runs
        wb.extend(record(0x003C, &cont));
        // A formula's text result.
        let mut st = 7u16.to_le_bytes().to_vec();
        st.push(0);
        st.extend(b"Formula");
        wb.extend(record(0x0207, &st));
        wb.extend(record(0x000A, &[]));
        wb.resize(wb.len().max(4096), 0);
        compound(&[("Workbook", wb)])
    }

    fn ppt_atom(kind: u16, data: &[u8]) -> Vec<u8> {
        let mut r = 0u16.to_le_bytes().to_vec();
        r.extend(kind.to_le_bytes());
        r.extend((data.len() as u32).to_le_bytes());
        r.extend(data);
        r
    }

    fn ppt_container(kind: u16, children: &[Vec<u8>]) -> Vec<u8> {
        let body: Vec<u8> = children.concat();
        let mut r = 0x000Fu16.to_le_bytes().to_vec();
        r.extend(kind.to_le_bytes());
        r.extend((body.len() as u32).to_le_bytes());
        r.extend(body);
        r
    }

    /// A PowerPoint 97 presentation: a master with sample text, then a slide with a 16-bit and an 8-bit text atom.
    pub fn powerpoint_ppt(title: &str, body: &str) -> Vec<u8> {
        let master = ppt_container(
            0x03F8,
            &[ppt_atom(0x0FA8, b"Click to edit Master title style")],
        );
        let slide = ppt_container(
            0x03EE,
            &[ppt_container(
                0xF002,
                &[
                    ppt_atom(0x0FA0, &utf16(title)),
                    ppt_atom(0x0FA8, &body.chars().map(|c| c as u8).collect::<Vec<u8>>()),
                ],
            )],
        );
        let mut doc = ppt_container(0x03E8, &[]);
        doc.extend(master);
        doc.extend(slide);
        doc.resize(doc.len().max(4096), 0);
        compound(&[
            ("PowerPoint Document", doc),
            ("Current User", vec![0u8; 20]),
        ])
    }

    fn prop(tag: u16, s: &str) -> (String, Vec<u8>) {
        let mut b = utf16(s);
        b.extend([0, 0]);
        (format!("__substg1.0_{tag:04X}001F"), b)
    }

    /// An Outlook message with a subject, sender, a recipient, a plain body and an attachment.
    pub fn outlook_msg(subject: &str, body: &str) -> Vec<u8> {
        let mut items: Vec<(String, Vec<u8>)> = vec![
            ("__properties_version1.0".into(), vec![0u8; 32]),
            prop(0x0037, subject),
            prop(0x0C1A, "Ada Lovelace"),
            prop(0x5D01, "ada@example.org"),
            prop(0x0E04, "Charles Babbage"),
            prop(0x1000, body),
        ];
        let (n, b) = prop(0x39FE, "charles@example.org");
        items.push((format!("__recip_version1.0_#00000000/{n}"), b));
        let (n, b) = prop(0x3707, "engine-plans.pdf");
        items.push((format!("__attach_version1.0_#00000000/{n}"), b));
        items.push((
            "__attach_version1.0_#00000000/__substg1.0_37010102".into(),
            vec![0x25u8; 5000], // the attachment's bytes: never read
        ));
        let refs: Vec<(&str, Vec<u8>)> =
            items.iter().map(|(n, b)| (n.as_str(), b.clone())).collect();
        compound(&refs)
    }

    fn words(s: &str) -> Vec<String> {
        s.split_whitespace().map(str::to_owned).collect()
    }

    #[test]
    fn compound_file_streams_large_and_small() {
        let big: Vec<u8> = (0..10_000u32).map(|i| (i % 251) as u8).collect();
        let file = compound(&[
            ("Big", big.clone()),
            ("Small", b"tiny stream".to_vec()),
            ("Store/Inner", b"inside a storage".to_vec()),
        ]);
        let mut cfb = Cfb::open(Cursor::new(file)).unwrap();
        assert_eq!(cfb.top("Big").unwrap(), big);
        assert_eq!(cfb.top("small").unwrap(), b"tiny stream");
        let store = cfb.child(0, "Store").unwrap();
        assert!(cfb.is_storage(store));
        let inner = cfb.child(store, "Inner").unwrap();
        assert_eq!(cfb.read(inner, 1 << 20).unwrap(), b"inside a storage");
        assert!(cfb.top("Missing").is_none());
    }

    #[test]
    fn word_97_document() {
        let file = word_doc(&[
            ("Quarterly harbour ledger\r", true),
            ("Caf\u{e9} na\u{ef}ve \u{65e5}\u{672c} ", false),
            (
                "\u{13} HYPERLINK \"http://secret.example\" \u{14}the link\u{15} end\r",
                false,
            ),
        ]);
        let text = office_text(Cursor::new(file), Some(Program::Word)).unwrap();
        assert_eq!(
            words(&text),
            [
                "Quarterly",
                "harbour",
                "ledger",
                "Café",
                "naïve",
                "日本",
                "the",
                "link",
                "end"
            ]
        );
        assert!(!text.contains("secret"), "field codes are dropped: {text}");
    }

    #[test]
    fn excel_97_workbook() {
        let file = excel_xls("Budget 2026", &["Zephyr turbine", "Ünïcode"], "splitacross");
        let text = office_text(Cursor::new(file), None).unwrap();
        assert_eq!(
            words(&text),
            [
                "Budget",
                "2026",
                "Zephyr",
                "turbine",
                "Ünïcode",
                "splitacross",
                "Formula"
            ]
        );
    }

    #[test]
    fn powerpoint_97_presentation() {
        let file = powerpoint_ppt("Pelican roadmap\rSecond line", "Caf\u{e9} notes");
        let text = office_text(Cursor::new(file), Some(Program::PowerPoint)).unwrap();
        assert_eq!(
            words(&text),
            ["Pelican", "roadmap", "Second", "line", "Café", "notes"]
        );
        assert!(!text.contains("Master"));
    }

    #[test]
    fn outlook_message() {
        let text = msg_text(Cursor::new(outlook_msg(
            "Engine plans",
            "Please review the gears.\r\n",
        )))
        .unwrap();
        assert!(text.contains("Subject: Engine plans"), "{text}");
        assert!(
            text.contains("From: Ada Lovelace <ada@example.org>"),
            "{text}"
        );
        assert!(text.contains("To: Charles Babbage"), "{text}");
        assert!(text.contains("charles@example.org"), "{text}");
        assert!(text.contains("Please review the gears."), "{text}");
        assert!(text.contains("Attachments: engine-plans.pdf"), "{text}");
        assert!(!text.contains('%'), "attachment bytes are not read");
    }

    #[test]
    fn compressed_rtf_body() {
        // Literals "{" then a reference to "\rtf1" in the preset dictionary (offset 1, length 5), then " Hi}", then
        // the end marker (a reference to the write position).
        let mut data = vec![0b0000_0010u8, b'{'];
        data.extend(((1u16 << 4) | 3).to_be_bytes());
        data.extend(b" Hi}");
        let wp = 207 + 1 + 5 + 4;
        data.push(0b0000_0001);
        data.extend(((wp as u16) << 4).to_be_bytes());
        let mut b = (data.len() as u32 + 12).to_le_bytes().to_vec();
        b.extend(10u32.to_le_bytes());
        b.extend(b"LZFu");
        b.extend([0u8; 4]);
        b.extend(&data);
        assert_eq!(decompress_rtf(&b).unwrap(), b"{\\rtf1 Hi}");
    }

    #[test]
    fn damaged_compound_files_give_errors() {
        let file = word_doc(&[("Some words here\r", true)]);
        for cut in [0, 100, 512, 1024, file.len() / 2, file.len() - 1] {
            let _ = office_text(Cursor::new(file[..cut].to_vec()), Some(Program::Word));
        }
        assert!(office_text(Cursor::new(b"not ole at all".to_vec()), None).is_err());
    }
}
