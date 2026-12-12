//! Details stored inside pictures, music and videos, as searchable text: a photo's camera, date taken, title and
//! description (EXIF in JPEG, TIFF, PNG and WebP), and the tags of music and videos (ID3 in MP3, the `ilst` atoms
//! of MP4, M4A and MOV, Vorbis comments in FLAC, Ogg and Opus).
//!
//! Only the headers are read: a video of several gigabytes costs a few small reads. Every value becomes one
//! "Label: value" line. Nothing here fails loudly: a damaged or unknown file gives no details.

use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

use super::extract::{cp1252_text, open_local};

/// Most bytes read from one tag, frame or atom.
const MAX_PART: u64 = 1 << 20;
/// Most bytes of a picture's start read for its details (EXIF is in the first 64 KB of a JPEG).
const IMAGE_HEAD: u64 = 1 << 20;

/// Extensions of music and video files whose tags are read.
pub const MEDIA_EXTENSIONS: &[&str] = &[
    "mp3", "m4a", "m4b", "m4p", "m4v", "mp4", "mov", "3gp", "flac", "ogg", "oga", "opus",
];

/// "Label: value" lines.
#[derive(Default)]
struct Details {
    out: String,
    seen: Vec<(String, String)>,
}

impl Details {
    fn add(&mut self, label: &str, value: &str) {
        let v: String = value
            .chars()
            .map(|c| if c.is_control() { ' ' } else { c })
            .collect();
        let v = v.trim();
        if v.is_empty() || self.out.len() > (4 << 20) {
            return;
        }
        // The same value under the same label once (ID3 v1 and v2, XP and EXIF titles).
        if self
            .seen
            .iter()
            .any(|(l, s)| l == label && s.eq_ignore_ascii_case(v))
        {
            return;
        }
        self.seen.push((label.to_owned(), v.to_owned()));
        self.out.push_str(label);
        self.out.push_str(": ");
        self.out.push_str(v);
        self.out.push('\n');
    }

    /// An EXIF or tag date ("2021:06:14 10:22:01", "2021-06-14T10:22:01Z", "2021") as "2021-06-14 10:22 (June 2021)".
    fn date(&mut self, label: &str, value: &str) {
        let v = value.trim();
        let digits: Vec<u32> = v
            .split(|c: char| !c.is_ascii_digit())
            .filter(|p| !p.is_empty())
            .filter_map(|p| p.parse().ok())
            .collect();
        match digits.as_slice() {
            [y, m, d, rest @ ..] if (1..=12).contains(m) && (1..=31).contains(d) && *y > 1800 => {
                let time = match rest {
                    [h, min, ..] => format!(" {h:02}:{min:02}"),
                    _ => String::new(),
                };
                self.add(
                    label,
                    &format!(
                        "{y:04}-{m:02}-{d:02}{time} ({} {y})",
                        MONTHS[*m as usize - 1]
                    ),
                );
            }
            _ => self.add(label, v),
        }
    }
}

const MONTHS: [&str; 12] = [
    "January",
    "February",
    "March",
    "April",
    "May",
    "June",
    "July",
    "August",
    "September",
    "October",
    "November",
    "December",
];

// ----- pictures -----

/// The details of a picture: EXIF (camera, lens, date taken, title, description, author, keywords), a JPEG
/// comment, and PNG text chunks. Empty when it has none.
pub fn image_details(path: &Path) -> String {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    let max = if ext == "tif" || ext == "tiff" {
        // A TIFF's tags may follow its image data.
        super::extract::Kind::Image.max_size()
    } else {
        IMAGE_HEAD
    };
    match super::extract::read_local(path, max) {
        Ok(bytes) => image_details_of(&bytes),
        Err(_) => String::new(),
    }
}

pub fn image_details_of(b: &[u8]) -> String {
    let mut d = Details::default();
    if b.starts_with(&[0xFF, 0xD8]) {
        jpeg(b, &mut d);
    } else if b.starts_with(b"II*\0") || b.starts_with(b"MM\0*") {
        exif(b, &mut d);
    } else if b.starts_with(b"\x89PNG\r\n\x1a\n") {
        png(b, &mut d);
    } else if b.len() >= 12 && &b[..4] == b"RIFF" && &b[8..12] == b"WEBP" {
        webp(b, &mut d);
    }
    d.out
}

fn jpeg(b: &[u8], d: &mut Details) {
    let mut pos = 2;
    while pos + 4 <= b.len() {
        if b[pos] != 0xFF {
            return;
        }
        let marker = b[pos + 1];
        if marker == 0xFF {
            pos += 1;
            continue;
        }
        // Markers without a length; the image data starts after SOS.
        if (0xD0..=0xD9).contains(&marker) || marker == 0x01 {
            pos += 2;
            continue;
        }
        if marker == 0xDA {
            return;
        }
        let len = u16::from_be_bytes([b[pos + 2], b[pos + 3]]) as usize;
        let end = (pos + 2 + len).min(b.len());
        let data = &b[(pos + 4).min(end)..end];
        match marker {
            0xE1 if data.starts_with(b"Exif\0\0") => exif(&data[6..], d),
            0xFE => d.add("Comment", &decode_8bit(data)),
            _ => {}
        }
        pos = end;
    }
}

fn png(b: &[u8], d: &mut Details) {
    let mut pos = 8;
    while pos + 12 <= b.len() {
        let len = u32::from_be_bytes([b[pos], b[pos + 1], b[pos + 2], b[pos + 3]]) as usize;
        let kind = &b[pos + 4..pos + 8];
        let end = (pos + 8).saturating_add(len).min(b.len());
        let data = &b[pos + 8..end];
        match kind {
            b"eXIf" => exif(data, d),
            b"tEXt" => {
                if let Some(z) = data.iter().position(|&c| c == 0) {
                    png_text(d, &cp1252_text(&data[..z]), &cp1252_text(&data[z + 1..]));
                }
            }
            b"iTXt" => {
                // keyword \0 compressed method language \0 translated keyword \0 text (UTF-8)
                if let Some(z) = data.iter().position(|&c| c == 0) {
                    let key = cp1252_text(&data[..z]);
                    let rest = data.get(z + 3..).unwrap_or(&[]);
                    if data.get(z + 1) == Some(&0) {
                        let mut parts = rest.splitn(3, |&c| c == 0);
                        let (_, _, text) = (parts.next(), parts.next(), parts.next());
                        if let Some(t) = text {
                            png_text(d, &key, &String::from_utf8_lossy(t));
                        }
                    }
                }
            }
            b"IEND" => return,
            _ => {}
        }
        pos = end + 4;
    }
}

fn png_text(d: &mut Details, key: &str, value: &str) {
    let label = match key.to_ascii_lowercase().as_str() {
        "title" => "Title",
        "author" => "Author",
        "description" => "Description",
        "comment" => "Comment",
        "copyright" => "Copyright",
        "source" => "Camera",
        "creation time" => {
            d.date("Date taken", value);
            return;
        }
        _ => return,
    };
    d.add(label, value);
}

fn webp(b: &[u8], d: &mut Details) {
    let mut pos = 12;
    while pos + 8 <= b.len() {
        let len = u32::from_le_bytes([b[pos + 4], b[pos + 5], b[pos + 6], b[pos + 7]]) as usize;
        let end = (pos + 8).saturating_add(len).min(b.len());
        if &b[pos..pos + 4] == b"EXIF" {
            let data = &b[pos + 8..end];
            exif(data.strip_prefix(b"Exif\0\0").unwrap_or(data), d);
        }
        pos = end + (len & 1);
    }
}

/// The EXIF tags of a TIFF structure (the TIFF file itself, or the block inside a JPEG, PNG or WebP).
fn exif(t: &[u8], d: &mut Details) {
    if t.len() < 8 {
        return;
    }
    let le = match &t[..2] {
        b"II" => true,
        b"MM" => false,
        _ => return,
    };
    let u16_at = |at: usize| -> Option<u16> {
        let s = t.get(at..at + 2)?;
        Some(if le {
            u16::from_le_bytes([s[0], s[1]])
        } else {
            u16::from_be_bytes([s[0], s[1]])
        })
    };
    let u32_at = |at: usize| -> Option<u32> {
        let s = t.get(at..at + 4)?;
        Some(if le {
            u32::from_le_bytes([s[0], s[1], s[2], s[3]])
        } else {
            u32::from_be_bytes([s[0], s[1], s[2], s[3]])
        })
    };
    // (tag, type, count, the value's bytes)
    let ifd = |at: usize| -> Vec<(u16, u16, &[u8])> {
        let mut out = Vec::new();
        let Some(n) = u16_at(at) else {
            return out;
        };
        for k in 0..(n as usize).min(512) {
            let e = at + 2 + k * 12;
            let (Some(tag), Some(kind), Some(count)) = (u16_at(e), u16_at(e + 2), u32_at(e + 4))
            else {
                break;
            };
            let unit = match kind {
                1 | 2 | 6 | 7 => 1,
                3 | 8 => 2,
                4 | 9 | 11 => 4,
                5 | 10 | 12 => 8,
                _ => continue,
            };
            let size = (count as usize).saturating_mul(unit);
            let value = if size <= 4 {
                t.get(e + 8..e + 8 + size)
            } else {
                u32_at(e + 8)
                    .and_then(|off| t.get(off as usize..(off as usize).saturating_add(size)))
            };
            if let Some(v) = value {
                out.push((tag, kind, v));
            }
        }
        out
    };
    let ascii = |v: &[u8]| -> String {
        let end = v.iter().position(|&c| c == 0).unwrap_or(v.len());
        decode_8bit(&v[..end])
    };
    let Some(first) = u32_at(4) else {
        return;
    };
    let mut make = String::new();
    let mut model = String::new();
    let mut sub = Vec::new();
    for (tag, _, v) in ifd(first as usize) {
        match tag {
            0x010E => d.add("Description", &ascii(v)),
            0x010F => make = ascii(v),
            0x0110 => model = ascii(v),
            0x0131 => d.add("Software", &ascii(v)),
            0x0132 => d.date("Date", &ascii(v)),
            0x013B => d.add("Author", &ascii(v)),
            0x8298 => d.add("Copyright", &ascii(v)),
            // Windows' own fields (Properties > Details): UTF-16LE.
            0x9C9B => d.add("Title", &super::ole::utf16le(v)),
            0x9C9C => d.add("Comment", &super::ole::utf16le(v)),
            0x9C9D => d.add("Author", &super::ole::utf16le(v)),
            0x9C9E => d.add("Tags", &super::ole::utf16le(v)),
            0x9C9F => d.add("Subject", &super::ole::utf16le(v)),
            0x8769 if v.len() == 4 => {
                if let Some(off) = u32_at_slice(v, le) {
                    sub.push(off as usize);
                }
            }
            _ => {}
        }
    }
    // The camera: "Canon EOS 80D", not "Canon Canon EOS 80D".
    let camera = if model.to_lowercase().starts_with(&make.to_lowercase()) {
        model.clone()
    } else {
        format!("{} {}", make.trim(), model.trim())
    };
    d.add("Camera", &camera);
    for at in sub.into_iter().filter(|&at| at != first as usize) {
        for (tag, _, v) in ifd(at) {
            match tag {
                0x9003 => d.date("Date taken", &ascii(v)),
                0x9286 => {
                    // An 8-byte character code, then the comment.
                    if v.len() > 8 {
                        let text = if v.starts_with(b"UNICODE\0") {
                            // Byte order follows the file.
                            let units: Vec<u16> = v[8..]
                                .as_chunks::<2>()
                                .0
                                .iter()
                                .map(|c| {
                                    if le {
                                        u16::from_le_bytes([c[0], c[1]])
                                    } else {
                                        u16::from_be_bytes([c[0], c[1]])
                                    }
                                })
                                .take_while(|&u| u != 0)
                                .collect();
                            String::from_utf16_lossy(&units)
                        } else {
                            ascii(&v[8..])
                        };
                        d.add("Comment", &text);
                    }
                }
                0xA430 => d.add("Owner", &ascii(v)),
                0xA433 => d.add("Lens", &ascii(v)),
                0xA434 => d.add("Lens", &ascii(v)),
                _ => {}
            }
        }
    }
}

fn u32_at_slice(v: &[u8], le: bool) -> Option<u32> {
    let s: [u8; 4] = v.get(..4)?.try_into().ok()?;
    Some(if le {
        u32::from_le_bytes(s)
    } else {
        u32::from_be_bytes(s)
    })
}

/// UTF-8, or else Windows-1252.
fn decode_8bit(b: &[u8]) -> String {
    match std::str::from_utf8(b) {
        Ok(s) => s.to_owned(),
        Err(_) => cp1252_text(b),
    }
}

// ----- music and video -----

/// The tags of a music or video file, by its contents (not its extension). Empty when it has none.
pub fn media_details(path: &Path) -> Result<String, String> {
    let mut f = std::io::BufReader::new(open_local(path)?);
    Ok(media_details_of(&mut f))
}

pub fn media_details_of<R: Read + Seek>(r: &mut R) -> String {
    let mut d = Details::default();
    let mut head = [0u8; 12];
    let got = read_full(r, &mut head);
    let head = &head[..got];
    if head.starts_with(b"ID3") {
        let end = id3v2(r, &mut d);
        // FLAC with an ID3 tag in front.
        if r.seek(SeekFrom::Start(end)).is_ok() {
            let mut magic = [0u8; 4];
            if read_full(r, &mut magic) == 4 && &magic == b"fLaC" {
                flac(r, &mut d);
            }
        }
    } else if head.starts_with(b"fLaC") {
        let _ = r.seek(SeekFrom::Start(4));
        flac(r, &mut d);
    } else if head.starts_with(b"OggS") {
        ogg(r, &mut d);
    } else if head.len() >= 8
        && matches!(
            &head[4..8],
            b"ftyp" | b"moov" | b"mdat" | b"wide" | b"free" | b"skip"
        )
    {
        mp4(r, &mut d);
    }
    if d.out.is_empty() {
        id3v1(r, &mut d);
    }
    d.out
}

fn read_full<R: Read>(r: &mut R, buf: &mut [u8]) -> usize {
    let mut got = 0;
    while got < buf.len() {
        match r.read(&mut buf[got..]) {
            Ok(0) | Err(_) => break,
            Ok(n) => got += n,
        }
    }
    got
}

fn read_exact_vec<R: Read>(r: &mut R, n: u64) -> Option<Vec<u8>> {
    if n > MAX_PART {
        return None;
    }
    let mut buf = vec![0u8; n as usize];
    (read_full(r, &mut buf) == buf.len()).then_some(buf)
}

/// Text of an ID3v2 text frame: an encoding byte, then the text (several values split by NULs in v2.4).
fn id3_text(b: &[u8]) -> String {
    let Some((&enc, rest)) = b.split_first() else {
        return String::new();
    };
    let s = match enc {
        1 | 2 => {
            let (be, body) = match rest {
                [0xFE, 0xFF, body @ ..] => (true, body),
                [0xFF, 0xFE, body @ ..] => (false, body),
                body => (enc == 2, body),
            };
            let units: Vec<u16> = body
                .as_chunks::<2>()
                .0
                .iter()
                .map(|c| {
                    if be {
                        u16::from_be_bytes([c[0], c[1]])
                    } else {
                        u16::from_le_bytes([c[0], c[1]])
                    }
                })
                .map(|u| if u == 0xFEFF { 0 } else { u })
                .collect();
            String::from_utf16_lossy(&units)
        }
        3 => String::from_utf8_lossy(rest).into_owned(),
        _ => cp1252_text(rest),
    };
    s.split('\0')
        .map(str::trim)
        .filter(|p| !p.is_empty())
        .collect::<Vec<_>>()
        .join(", ")
}

/// Text of a COMM or USLT frame: encoding, language (3 bytes), a description ending in NUL, the text.
fn id3_comment(b: &[u8]) -> String {
    if b.len() < 4 {
        return String::new();
    }
    let enc = b[0];
    let body = &b[4..];
    let wide = enc == 1 || enc == 2;
    // Skip the description: up to its NUL (two zero bytes on a 2-byte boundary for UTF-16).
    let after = if wide {
        body.as_chunks::<2>()
            .0
            .iter()
            .position(|c| *c == [0, 0])
            .map(|k| k * 2 + 2)
    } else {
        body.iter().position(|&c| c == 0).map(|k| k + 1)
    };
    let mut frame = vec![enc];
    frame.extend_from_slice(&body[after.unwrap_or(0).min(body.len())..]);
    id3_text(&frame)
}

fn id3_label(id: &str) -> Option<&'static str> {
    Some(match id {
        "TIT2" | "TT2" => "Title",
        "TIT3" | "TT3" => "Subtitle",
        "TPE1" | "TP1" => "Artist",
        "TPE2" | "TP2" => "Album artist",
        "TPE3" | "TP3" => "Conductor",
        "TALB" | "TAL" => "Album",
        "TCON" | "TCO" => "Genre",
        "TCOM" | "TCM" => "Composer",
        "TEXT" | "TXT" => "Lyricist",
        "TIT1" | "TT1" => "Grouping",
        "TPUB" | "TPB" => "Publisher",
        "TYER" | "TYE" | "TDRC" | "TDOR" | "TORY" => "Year",
        "COMM" | "COM" => "Comment",
        "USLT" | "ULT" => "Lyrics",
        _ => return None,
    })
}

/// Reads an ID3v2 tag at the start of the file; returns where the tag ends.
fn id3v2<R: Read + Seek>(r: &mut R, d: &mut Details) -> u64 {
    let mut h = [0u8; 10];
    if r.seek(SeekFrom::Start(0)).is_err() || read_full(r, &mut h) < 10 {
        return 0;
    }
    let ver = h[3];
    let flags = h[5];
    let size = syncsafe(&h[6..10]) as u64;
    let end = 10 + size + if flags & 0x10 != 0 { 10 } else { 0 };
    if !(2..=4).contains(&ver) {
        return end;
    }
    // The whole tag "unsynchronised" (v2.2, v2.3): read it at once and undo that.
    if flags & 0x80 != 0 && ver < 4 {
        let Some(body) = read_exact_vec(r, size) else {
            return end;
        };
        let body = resync(&body);
        let mut c = std::io::Cursor::new(body);
        id3_frames(&mut c, ver, flags, size, d);
        return end;
    }
    id3_frames(r, ver, flags, size, d);
    end
}

fn id3_frames<R: Read + Seek>(r: &mut R, ver: u8, flags: u8, size: u64, d: &mut Details) {
    let base = r.stream_position().unwrap_or(10);
    let stop = base + size;
    let mut pos = base;
    if flags & 0x40 != 0 && ver >= 3 {
        // An extended header: v2.3 gives its size without these 4 bytes, v2.4 with them (syncsafe).
        let mut s = [0u8; 4];
        if read_full(r, &mut s) < 4 {
            return;
        }
        pos += if ver == 3 {
            4 + u32::from_be_bytes(s) as u64
        } else {
            syncsafe(&s) as u64
        };
    }
    let header = if ver == 2 { 6 } else { 10 };
    while pos + header <= stop {
        if r.seek(SeekFrom::Start(pos)).is_err() {
            return;
        }
        let mut fh = [0u8; 10];
        if read_full(r, &mut fh[..header as usize]) < header as usize || fh[0] == 0 {
            return;
        }
        let (id, len, fflags) = if ver == 2 {
            (
                String::from_utf8_lossy(&fh[..3]).into_owned(),
                u32::from_be_bytes([0, fh[3], fh[4], fh[5]]) as u64,
                0u16,
            )
        } else {
            let len = if ver == 4 {
                syncsafe(&fh[4..8]) as u64
            } else {
                u32::from_be_bytes([fh[4], fh[5], fh[6], fh[7]]) as u64
            };
            (
                String::from_utf8_lossy(&fh[..4]).into_owned(),
                len,
                u16::from_be_bytes([fh[8], fh[9]]),
            )
        };
        let next = pos + header + len;
        if let Some(label) = id3_label(&id).filter(|_| len <= MAX_PART) {
            // Compressed or encrypted frames are skipped.
            let packed = if ver == 4 {
                fflags & 0x000C
            } else {
                fflags & 0x00C0
            };
            if packed == 0 {
                if let Some(mut b) = read_exact_vec(r, len) {
                    if ver == 4 && fflags & 0x0002 != 0 {
                        b = resync(&b);
                    }
                    if ver == 4 && fflags & 0x0001 != 0 && b.len() >= 4 {
                        b.drain(..4); // the data length indicator
                    }
                    let text = if label == "Comment" || label == "Lyrics" {
                        id3_comment(&b)
                    } else {
                        id3_text(&b)
                    };
                    if label == "Year" {
                        d.date(label, &text);
                    } else if label == "Genre" {
                        d.add(label, &genre(&text));
                    } else {
                        d.add(label, &text);
                    }
                }
            }
        } else if id == "TXXX" && len <= MAX_PART {
            // A user-defined text: description NUL value.
            if let Some(b) = read_exact_vec(r, len) {
                let all = id3_text(&b);
                if let Some((_, value)) = all.split_once(", ") {
                    d.add("Tag", value);
                }
            }
        }
        pos = next;
    }
}

/// "(17)" or "17" (an ID3v1 genre number) as its name; other text unchanged.
fn genre(text: &str) -> String {
    const NAMES: [&str; 80] = [
        "Blues",
        "Classic Rock",
        "Country",
        "Dance",
        "Disco",
        "Funk",
        "Grunge",
        "Hip-Hop",
        "Jazz",
        "Metal",
        "New Age",
        "Oldies",
        "Other",
        "Pop",
        "R&B",
        "Rap",
        "Reggae",
        "Rock",
        "Techno",
        "Industrial",
        "Alternative",
        "Ska",
        "Death Metal",
        "Pranks",
        "Soundtrack",
        "Euro-Techno",
        "Ambient",
        "Trip-Hop",
        "Vocal",
        "Jazz+Funk",
        "Fusion",
        "Trance",
        "Classical",
        "Instrumental",
        "Acid",
        "House",
        "Game",
        "Sound Clip",
        "Gospel",
        "Noise",
        "Alternative Rock",
        "Bass",
        "Soul",
        "Punk",
        "Space",
        "Meditative",
        "Instrumental Pop",
        "Instrumental Rock",
        "Ethnic",
        "Gothic",
        "Darkwave",
        "Techno-Industrial",
        "Electronic",
        "Pop-Folk",
        "Eurodance",
        "Dream",
        "Southern Rock",
        "Comedy",
        "Cult",
        "Gangsta",
        "Top 40",
        "Christian Rap",
        "Pop/Funk",
        "Jungle",
        "Native American",
        "Cabaret",
        "New Wave",
        "Psychedelic",
        "Rave",
        "Showtunes",
        "Trailer",
        "Lo-Fi",
        "Tribal",
        "Acid Punk",
        "Acid Jazz",
        "Polka",
        "Retro",
        "Musical",
        "Rock & Roll",
        "Hard Rock",
    ];
    let t = text.trim();
    let num = t.trim_start_matches('(').split(')').next().unwrap_or("");
    match num.parse::<usize>() {
        Ok(n) if n < NAMES.len() && (t.starts_with('(') || t == num) => {
            let rest = t.split_once(')').map_or("", |(_, r)| r.trim());
            if rest.is_empty() {
                NAMES[n].to_string()
            } else {
                format!("{} {rest}", NAMES[n])
            }
        }
        _ => t.to_string(),
    }
}

fn syncsafe(b: &[u8]) -> u32 {
    b.iter()
        .take(4)
        .fold(0u32, |a, &c| (a << 7) | (c & 0x7F) as u32)
}

/// Undoes ID3 unsynchronisation: 0xFF 0x00 becomes 0xFF.
fn resync(b: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        out.push(b[i]);
        if b[i] == 0xFF && b.get(i + 1) == Some(&0) {
            i += 1;
        }
        i += 1;
    }
    out
}

/// The 128-byte ID3v1 tag at the end of an MP3.
fn id3v1<R: Read + Seek>(r: &mut R, d: &mut Details) {
    let mut t = [0u8; 128];
    if r.seek(SeekFrom::End(-128)).is_err() || read_full(r, &mut t) < 128 || &t[..3] != b"TAG" {
        return;
    }
    let field = |b: &[u8]| {
        let end = b.iter().position(|&c| c == 0).unwrap_or(b.len());
        decode_8bit(&b[..end])
    };
    d.add("Title", &field(&t[3..33]));
    d.add("Artist", &field(&t[33..63]));
    d.add("Album", &field(&t[63..93]));
    d.add("Year", &field(&t[93..97]));
    d.add("Comment", &field(&t[97..125]));
}

/// FLAC metadata blocks, read from just after "fLaC".
fn flac<R: Read + Seek>(r: &mut R, d: &mut Details) {
    for _ in 0..256 {
        let mut h = [0u8; 4];
        if read_full(r, &mut h) < 4 {
            return;
        }
        let last = h[0] & 0x80 != 0;
        let kind = h[0] & 0x7F;
        let len = u32::from_be_bytes([0, h[1], h[2], h[3]]) as u64;
        if kind == 4 {
            if let Some(b) = read_exact_vec(r, len) {
                vorbis_comments(&b, d);
            }
            return;
        }
        if r.seek(SeekFrom::Current(len as i64)).is_err() || last {
            return;
        }
    }
}

/// A Vorbis comment block: vendor string, then "KEY=value" lines (all lengths little-endian).
fn vorbis_comments(b: &[u8], d: &mut Details) {
    let u32_at = |at: usize| -> Option<usize> {
        Some(u32::from_le_bytes(b.get(at..at + 4)?.try_into().ok()?) as usize)
    };
    let Some(vendor) = u32_at(0) else {
        return;
    };
    let mut pos = 4usize.saturating_add(vendor);
    let Some(n) = u32_at(pos) else {
        return;
    };
    pos += 4;
    for _ in 0..n.min(10_000) {
        let Some(len) = u32_at(pos) else {
            return;
        };
        let Some(c) = b.get(pos + 4..(pos + 4).saturating_add(len)) else {
            return;
        };
        pos += 4 + len;
        let c = String::from_utf8_lossy(c);
        let Some((key, value)) = c.split_once('=') else {
            continue;
        };
        let label = match key.to_ascii_uppercase().as_str() {
            "TITLE" => "Title",
            "ARTIST" | "PERFORMER" => "Artist",
            "ALBUMARTIST" | "ALBUM ARTIST" => "Album artist",
            "ALBUM" => "Album",
            "GENRE" => "Genre",
            "COMPOSER" => "Composer",
            "LYRICIST" => "Lyricist",
            "CONDUCTOR" => "Conductor",
            "COMMENT" | "DESCRIPTION" => "Comment",
            "LYRICS" | "UNSYNCEDLYRICS" => "Lyrics",
            "ORGANIZATION" | "LABEL" => "Publisher",
            "DATE" | "YEAR" => {
                d.date("Year", value);
                continue;
            }
            _ => continue,
        };
        d.add(label, value);
    }
}

/// Ogg (Vorbis, Opus, FLAC in Ogg): the comment packet, from the pages' data of the first pages.
fn ogg<R: Read + Seek>(r: &mut R, d: &mut Details) {
    let _ = r.seek(SeekFrom::Start(0));
    let mut data = Vec::new();
    for _ in 0..64 {
        let mut h = [0u8; 27];
        if read_full(r, &mut h) < 27 || &h[..4] != b"OggS" {
            break;
        }
        let mut table = vec![0u8; h[26] as usize];
        if read_full(r, &mut table) < table.len() {
            break;
        }
        let len: u64 = table.iter().map(|&s| s as u64).sum();
        let Some(body) = read_exact_vec(r, len) else {
            break;
        };
        data.extend_from_slice(&body);
        if data.len() as u64 > MAX_PART {
            break;
        }
    }
    for (magic, skip) in [(&b"\x03vorbis"[..], 7), (&b"OpusTags"[..], 8)] {
        if let Some(at) = find(&data, magic) {
            vorbis_comments(&data[at + skip..], d);
            return;
        }
    }
    // FLAC in Ogg: a metadata block of type 4 after "\x7FFLAC".
    if let Some(at) = find(&data, b"\x7FFLAC") {
        let mut c = std::io::Cursor::new(data[at + 13..].to_vec());
        flac(&mut c, d);
    }
}

fn find(hay: &[u8], needle: &[u8]) -> Option<usize> {
    hay.windows(needle.len()).position(|w| w == needle)
}

/// Atoms between `start` and `end`: (type, where its data starts, where it ends).
fn atoms<R: Read + Seek>(r: &mut R, start: u64, end: u64) -> Vec<([u8; 4], u64, u64)> {
    let mut out = Vec::new();
    let mut pos = start;
    while pos + 8 <= end && out.len() < 4096 {
        if r.seek(SeekFrom::Start(pos)).is_err() {
            break;
        }
        let mut h = [0u8; 8];
        if read_full(r, &mut h) < 8 {
            break;
        }
        let mut size = u32::from_be_bytes([h[0], h[1], h[2], h[3]]) as u64;
        let kind = [h[4], h[5], h[6], h[7]];
        let mut data = pos + 8;
        if size == 1 {
            let mut big = [0u8; 8];
            if read_full(r, &mut big) < 8 {
                break;
            }
            size = u64::from_be_bytes(big);
            data += 8;
        } else if size == 0 {
            size = end - pos;
        }
        if size < data - pos {
            break;
        }
        let atom_end = pos.saturating_add(size).min(end);
        out.push((kind, data, atom_end));
        pos = pos.saturating_add(size);
    }
    out
}

fn mp4<R: Read + Seek>(r: &mut R, d: &mut Details) {
    let Ok(len) = r.seek(SeekFrom::End(0)) else {
        return;
    };
    let Some(&(_, moov, moov_end)) = atoms(r, 0, len).iter().find(|(k, ..)| k == b"moov") else {
        return;
    };
    let inside = atoms(r, moov, moov_end);
    for &(kind, start, end) in &inside {
        match &kind {
            b"udta" => {
                for (k, s, e) in atoms(r, start, end) {
                    if &k == b"meta" {
                        mp4_meta(r, s, e, d);
                    }
                }
            }
            // QuickTime (iPhone videos): moov/meta with "keys" and "ilst".
            b"meta" => mp4_meta(r, start, end, d),
            _ => {}
        }
    }
    // The recording time from the movie header, when the tags have no date.
    if !d.seen.iter().any(|(l, _)| l == "Year") {
        if let Some(&(_, s, e)) = inside.iter().find(|(k, ..)| k == b"mvhd") {
            if let Some(b) = (e - s <= 256)
                .then(|| r.seek(SeekFrom::Start(s)).ok())
                .flatten()
                .and_then(|_| read_exact_vec(r, e - s))
            {
                let secs = match b.first() {
                    Some(1) if b.len() >= 12 => {
                        u64::from_be_bytes(b[4..12].try_into().unwrap_or_default())
                    }
                    Some(0) if b.len() >= 8 => {
                        u32::from_be_bytes(b[4..8].try_into().unwrap_or_default()) as u64
                    }
                    _ => 0,
                };
                // Seconds since 1904; 0 or before 1971 means unset.
                const FROM_1904: u64 = 2_082_844_800;
                if secs > FROM_1904 + 365 * 86_400 {
                    if let Some(t) = chrono::DateTime::from_timestamp((secs - FROM_1904) as i64, 0)
                    {
                        d.date("Recorded", &t.format("%Y-%m-%d %H:%M").to_string());
                    }
                }
            }
        }
    }
}

/// A "meta" atom: its "ilst" items, named by their four-letter type or, in QuickTime files, by the "keys" list.
fn mp4_meta<R: Read + Seek>(r: &mut R, start: u64, end: u64, d: &mut Details) {
    // iTunes "meta" is a full atom (4 bytes of version and flags before its children); QuickTime's is not.
    let mut kids = atoms(r, start, end);
    if !kids.iter().any(|(k, ..)| k == b"hdlr" || k == b"ilst") {
        kids = atoms(r, start + 4, end);
    }
    let mut keys: Vec<String> = Vec::new();
    if let Some(&(_, s, e)) = kids.iter().find(|(k, ..)| k == b"keys") {
        if r.seek(SeekFrom::Start(s)).is_ok() {
            if let Some(b) = read_exact_vec(r, e - s) {
                let n = b
                    .get(4..8)
                    .map_or(0, |x| u32::from_be_bytes([x[0], x[1], x[2], x[3]]));
                let mut pos = 8;
                for _ in 0..n.min(1024) {
                    let Some(x) = b.get(pos..pos + 8) else { break };
                    let size = u32::from_be_bytes([x[0], x[1], x[2], x[3]]) as usize;
                    if size < 8 {
                        break;
                    }
                    keys.push(
                        String::from_utf8_lossy(b.get(pos + 8..pos + size).unwrap_or(&[]))
                            .into_owned(),
                    );
                    pos += size;
                }
            }
        }
    }
    let Some(&(_, s, e)) = kids.iter().find(|(k, ..)| k == b"ilst") else {
        return;
    };
    for (kind, is, ie) in atoms(r, s, e) {
        let label = if !keys.is_empty() {
            let n = u32::from_be_bytes(kind) as usize;
            match keys.get(n.wrapping_sub(1)).map(String::as_str) {
                Some("com.apple.quicktime.make") => "Make",
                Some("com.apple.quicktime.model") => "Camera",
                Some("com.apple.quicktime.software") => "Software",
                Some("com.apple.quicktime.creationdate") => "Recorded",
                Some("com.apple.quicktime.title") => "Title",
                Some("com.apple.quicktime.description") => "Description",
                Some("com.apple.quicktime.author") => "Author",
                Some("com.apple.quicktime.comment") => "Comment",
                Some("com.apple.quicktime.keywords") => "Tags",
                Some("com.apple.quicktime.location.name") => "Place",
                _ => continue,
            }
        } else {
            match &kind {
                b"\xA9nam" => "Title",
                b"\xA9ART" => "Artist",
                b"aART" => "Album artist",
                b"\xA9alb" => "Album",
                b"\xA9gen" => "Genre",
                b"\xA9wrt" => "Composer",
                b"\xA9day" => "Year",
                b"\xA9cmt" => "Comment",
                b"desc" | b"ldes" => "Description",
                b"\xA9lyr" => "Lyrics",
                b"\xA9grp" => "Grouping",
                b"tvsh" => "Show",
                b"\xA9too" => "Software",
                _ => continue,
            }
        };
        // The value is in a "data" atom: type (4 bytes; 1 = UTF-8, 2 = UTF-16BE), locale (4 bytes), value.
        for (k, ds, de) in atoms(r, is, ie) {
            if &k != b"data" || de - ds < 8 || r.seek(SeekFrom::Start(ds)).is_err() {
                continue;
            }
            let Some(b) = read_exact_vec(r, de - ds) else {
                continue;
            };
            let value = match u32::from_be_bytes([0, b[1], b[2], b[3]]) {
                1 => String::from_utf8_lossy(&b[8..]).into_owned(),
                2 => {
                    let units: Vec<u16> = b[8..]
                        .as_chunks::<2>()
                        .0
                        .iter()
                        .map(|c| u16::from_be_bytes([c[0], c[1]]))
                        .collect();
                    String::from_utf16_lossy(&units)
                }
                _ => continue,
            };
            if label == "Year" || label == "Recorded" {
                d.date(label, &value);
            } else {
                d.add(label, &value);
            }
        }
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::io::Cursor;

    /// A little-endian TIFF block with camera, Windows title and keywords, and a date taken in an EXIF sub-IFD.
    pub fn exif_block() -> Vec<u8> {
        let mut t = b"II*\0".to_vec();
        t.extend(8u32.to_le_bytes());
        // IFD0: 5 entries; values after the IFD.
        let entries: Vec<(u16, u16, Vec<u8>)> = vec![
            (0x010F, 2, b"Canon\0".to_vec()),
            (0x0110, 2, b"Canon EOS 80D\0".to_vec()),
            (
                0x9C9B,
                1,
                "Harbour at dusk\0"
                    .encode_utf16()
                    .flat_map(u16::to_le_bytes)
                    .collect(),
            ),
            (
                0x9C9E,
                1,
                "pelican; boats\0"
                    .encode_utf16()
                    .flat_map(u16::to_le_bytes)
                    .collect(),
            ),
            (0x8769, 4, Vec::new()), // filled below
        ];
        let ifd_len = 2 + entries.len() * 12 + 4;
        let mut values: Vec<u8> = Vec::new();
        let values_at = 8 + ifd_len;
        let mut ifd = (entries.len() as u16).to_le_bytes().to_vec();
        for (tag, kind, v) in &entries {
            ifd.extend(tag.to_le_bytes());
            ifd.extend(kind.to_le_bytes());
            if *tag == 0x8769 {
                ifd.extend(1u32.to_le_bytes());
                ifd.extend(0u32.to_le_bytes());
                continue;
            }
            ifd.extend((v.len() as u32).to_le_bytes());
            if v.len() <= 4 {
                let mut x = v.clone();
                x.resize(4, 0);
                ifd.extend(x);
            } else {
                ifd.extend(((values_at + values.len()) as u32).to_le_bytes());
                values.extend(v);
            }
        }
        ifd.extend(0u32.to_le_bytes());
        let sub_at = values_at + values.len();
        // Point the EXIF pointer (the last entry) at the sub-IFD.
        let slot = 2 + 4 * 12 + 8;
        ifd[slot..slot + 4].copy_from_slice(&(sub_at as u32).to_le_bytes());
        let date = b"2021:06:14 10:22:01\0";
        let mut sub = 1u16.to_le_bytes().to_vec();
        sub.extend(0x9003u16.to_le_bytes());
        sub.extend(2u16.to_le_bytes());
        sub.extend((date.len() as u32).to_le_bytes());
        sub.extend(((sub_at + 2 + 12 + 4) as u32).to_le_bytes());
        sub.extend(0u32.to_le_bytes());
        sub.extend(date);
        t.extend(ifd);
        t.extend(values);
        t.extend(sub);
        t
    }

    pub fn jpeg_with_exif() -> Vec<u8> {
        let exif = exif_block();
        let mut j = vec![0xFF, 0xD8, 0xFF, 0xE1];
        j.extend(((exif.len() + 8) as u16).to_be_bytes());
        j.extend(b"Exif\0\0");
        j.extend(exif);
        j.extend([0xFF, 0xFE, 0x00, 0x0E]);
        j.extend(b"Lighthouse!!");
        j.extend([0xFF, 0xDA, 0x00, 0x02, 0x12, 0x34, 0xFF, 0xD9]);
        j
    }

    pub fn mp3_with_id3() -> Vec<u8> {
        let frame = |id: &[u8], body: Vec<u8>| {
            let mut f = id.to_vec();
            f.extend((body.len() as u32).to_be_bytes());
            f.extend([0, 0]);
            f.extend(body);
            f
        };
        let mut frames = Vec::new();
        frames.extend(frame(
            b"TIT2",
            [&[3u8][..], "Café Nocturne".as_bytes()].concat(),
        ));
        let mut utf16 = vec![1u8, 0xFF, 0xFE];
        utf16.extend("Ada Quartet".encode_utf16().flat_map(u16::to_le_bytes));
        frames.extend(frame(b"TPE1", utf16));
        frames.extend(frame(b"TALB", [&[0u8][..], b"Harbour Lights"].concat()));
        frames.extend(frame(b"TCON", b"\0(8)".to_vec()));
        frames.extend(frame(b"TYER", b"\x001999".to_vec()));
        frames.extend(frame(
            b"COMM",
            [&[0u8][..], b"eng", b"\0", b"Recorded live"].concat(),
        ));
        frames.extend(frame(b"APIC", vec![0u8; 3000])); // a cover picture, skipped
        frames.extend([0u8; 32]); // padding
        let mut f = b"ID3\x03\x00\x00".to_vec();
        let n = frames.len() as u32;
        f.extend([
            (n >> 21) as u8 & 0x7F,
            (n >> 14) as u8 & 0x7F,
            (n >> 7) as u8 & 0x7F,
            n as u8 & 0x7F,
        ]);
        f.extend(frames);
        f.extend([0xFF, 0xFB, 0x90, 0x00]);
        f.extend(vec![0u8; 400]);
        f
    }

    fn atom(kind: &[u8], body: &[u8]) -> Vec<u8> {
        let mut a = ((body.len() + 8) as u32).to_be_bytes().to_vec();
        a.extend(kind);
        a.extend(body);
        a
    }

    fn data_atom(text: &str) -> Vec<u8> {
        let mut b = 1u32.to_be_bytes().to_vec();
        b.extend(0u32.to_be_bytes());
        b.extend(text.as_bytes());
        atom(b"data", &b)
    }

    pub fn m4a_with_tags() -> Vec<u8> {
        let ilst = atom(
            b"ilst",
            &[
                atom(b"\xA9nam", &data_atom("Tidal Atlas")),
                atom(b"\xA9ART", &data_atom("Zephyr Ensemble")),
                atom(b"\xA9alb", &data_atom("Northern Charts")),
                atom(b"\xA9day", &data_atom("2019-03-02T00:00:00Z")),
            ]
            .concat(),
        );
        let hdlr = atom(b"hdlr", &[0u8; 25]);
        let meta = atom(b"meta", &[&[0u8; 4][..], &hdlr, &ilst].concat());
        let udta = atom(b"udta", &meta);
        let mvhd = atom(b"mvhd", &[0u8; 100]);
        let moov = atom(b"moov", &[mvhd, udta].concat());
        let mut f = atom(b"ftyp", b"M4A \0\0\0\0M4A mp42isom");
        f.extend(atom(b"mdat", &[0u8; 2000]));
        f.extend(moov); // at the end, as many encoders write it
        f
    }

    pub fn flac_with_comments() -> Vec<u8> {
        let comments = [
            "TITLE=Glacier Song",
            "ARTIST=Ödön Trio",
            "ALBUM=Fjord",
            "DATE=2003",
        ];
        let mut vc = 4u32.to_le_bytes().to_vec();
        vc.extend(b"test");
        vc.extend((comments.len() as u32).to_le_bytes());
        for c in comments {
            vc.extend((c.len() as u32).to_le_bytes());
            vc.extend(c.as_bytes());
        }
        let mut f = b"fLaC".to_vec();
        f.extend([0x00, 0, 0, 34]); // STREAMINFO
        f.extend([0u8; 34]);
        f.extend([0x06, 0, 0x01, 0x00]); // a PICTURE block of 256 bytes, skipped
        f.extend([0u8; 256]);
        let len = vc.len() as u32;
        f.extend([0x84, (len >> 16) as u8, (len >> 8) as u8, len as u8]);
        f.extend(vc);
        f.extend([0xFF, 0xF8, 0, 0]);
        f
    }

    #[test]
    fn photo_details_from_exif() {
        let t = image_details_of(&jpeg_with_exif());
        assert!(t.contains("Camera: Canon EOS 80D\n"), "{t}");
        assert!(t.contains("Title: Harbour at dusk"), "{t}");
        assert!(t.contains("Tags: pelican; boats"), "{t}");
        assert!(
            t.contains("Date taken: 2021-06-14 10:22 (June 2021)"),
            "{t}"
        );
        assert!(t.contains("Comment: Lighthouse!!"), "{t}");
        // The same block as a TIFF file and inside a PNG.
        assert!(image_details_of(&exif_block()).contains("Canon EOS 80D"));
        let mut png = b"\x89PNG\r\n\x1a\n".to_vec();
        let ex = exif_block();
        png.extend((ex.len() as u32).to_be_bytes());
        png.extend(b"eXIf");
        png.extend(&ex);
        png.extend([0u8; 4]);
        png.extend(12u32.to_be_bytes());
        png.extend(b"tEXtTitle\0Sunset");
        png.extend([0u8; 4]);
        let t = image_details_of(&png);
        assert!(
            t.contains("Canon EOS 80D") && t.contains("Title: Sunset"),
            "{t}"
        );
    }

    #[test]
    fn music_tags() {
        let t = media_details_of(&mut Cursor::new(mp3_with_id3()));
        assert!(t.contains("Title: Café Nocturne"), "{t}");
        assert!(t.contains("Artist: Ada Quartet"), "{t}");
        assert!(t.contains("Album: Harbour Lights"), "{t}");
        assert!(t.contains("Genre: Jazz"), "{t}");
        assert!(t.contains("Year: 1999"), "{t}");
        assert!(t.contains("Comment: Recorded live"), "{t}");

        let t = media_details_of(&mut Cursor::new(m4a_with_tags()));
        assert!(t.contains("Title: Tidal Atlas"), "{t}");
        assert!(t.contains("Artist: Zephyr Ensemble"), "{t}");
        assert!(t.contains("Album: Northern Charts"), "{t}");
        assert!(t.contains("Year: 2019-03-02 00:00 (March 2019)"), "{t}");

        let t = media_details_of(&mut Cursor::new(flac_with_comments()));
        assert!(t.contains("Title: Glacier Song"), "{t}");
        assert!(t.contains("Artist: Ödön Trio"), "{t}");
        assert!(t.contains("Album: Fjord"), "{t}");
    }

    #[test]
    fn id3v1_at_the_end() {
        let mut f = vec![0xFF, 0xFB, 0x90, 0x00];
        f.extend(vec![0u8; 500]);
        let mut tag = b"TAG".to_vec();
        for (s, n) in [
            ("Old Song", 30),
            ("Old Band", 30),
            ("Old Album", 30),
            ("1987", 4),
            ("", 30),
        ] {
            let mut x = s.as_bytes().to_vec();
            x.resize(n, 0);
            tag.extend(x);
        }
        tag.push(0);
        f.extend(tag);
        let t = media_details_of(&mut Cursor::new(f));
        assert!(
            t.contains("Title: Old Song") && t.contains("Album: Old Album"),
            "{t}"
        );
    }

    #[test]
    fn damaged_media_gives_no_details_and_never_panics() {
        for sample in [
            mp3_with_id3(),
            m4a_with_tags(),
            flac_with_comments(),
            jpeg_with_exif(),
        ] {
            for cut in [0, 3, 10, 40, sample.len() / 2, sample.len() - 1] {
                let part = &sample[..cut];
                let _ = media_details_of(&mut Cursor::new(part.to_vec()));
                let _ = image_details_of(part);
            }
        }
    }
}
