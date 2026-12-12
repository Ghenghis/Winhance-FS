//! Text from files for the content index: plain text and code, HTML, RTF, Office (Word, Excel, PowerPoint, old
//! and new, OpenDocument, EPUB), PDF, mail (`.eml`, Outlook `.msg`), the file names inside `.zip` archives, the
//! details of photos (EXIF) and the tags of music and videos, and images or scanned PDFs through Windows' on-device
//! OCR.
//!
//! Every extractor reads the file only. Nothing here writes, and cloud placeholders are skipped by the caller so a
//! search index never downloads online-only files.

use std::io::Read;
use std::path::Path;

/// Kinds of file the content index reads.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Kind {
    Text,
    Html,
    Rtf,
    Office,
    Pdf,
    Image,
    /// `.eml` and Outlook `.msg`.
    Mail,
    /// The names of the files inside a `.zip`.
    Archive,
    /// Tags of music and videos.
    Media,
}

impl Kind {
    pub fn as_str(self) -> &'static str {
        match self {
            Kind::Text => "text",
            Kind::Html => "html",
            Kind::Rtf => "rtf",
            Kind::Office => "office",
            Kind::Pdf => "pdf",
            Kind::Image => "image",
            Kind::Mail => "mail",
            Kind::Archive => "archive",
            Kind::Media => "media",
        }
    }

    pub fn from_u8(v: u8) -> Kind {
        match v {
            1 => Kind::Html,
            2 => Kind::Rtf,
            3 => Kind::Office,
            4 => Kind::Pdf,
            5 => Kind::Image,
            6 => Kind::Mail,
            7 => Kind::Archive,
            8 => Kind::Media,
            _ => Kind::Text,
        }
    }

    pub fn to_u8(self) -> u8 {
        match self {
            Kind::Text => 0,
            Kind::Html => 1,
            Kind::Rtf => 2,
            Kind::Office => 3,
            Kind::Pdf => 4,
            Kind::Image => 5,
            Kind::Mail => 6,
            Kind::Archive => 7,
            Kind::Media => 8,
        }
    }

    /// Largest file of this kind that is read.
    pub fn max_size(self) -> u64 {
        match self {
            Kind::Text | Kind::Html | Kind::Rtf => 32 << 20,
            Kind::Office => 200 << 20,
            Kind::Pdf => 200 << 20,
            Kind::Image => 60 << 20,
            // An Outlook .msg is read by seeking to its text (its attachments are skipped); of an .eml, the first
            // `EML_READ` bytes (the body comes before the attachments).
            Kind::Mail => 4 << 30,
            // Only the list of names (archives) or the headers (music, videos) are read.
            Kind::Archive | Kind::Media => 1 << 42,
        }
    }

    /// Whether the text must be kept in the index for previews: reading it again is slow (OCR) or may write to
    /// the console (the PDF reader), which the MCP server uses for its protocol.
    pub fn stores_text(self) -> bool {
        matches!(self, Kind::Pdf | Kind::Image)
    }
}

const TEXT_EXTENSIONS: &[&str] = &[
    "txt",
    "md",
    "markdown",
    "rst",
    "log",
    "csv",
    "tsv",
    "json",
    "jsonc",
    "xml",
    "yml",
    "yaml",
    "toml",
    "ini",
    "cfg",
    "conf",
    "config",
    "properties",
    "sql",
    "tex",
    "srt",
    "vtt",
    "nfo",
    "org",
    "adoc",
    "rs",
    "cs",
    "fs",
    "vb",
    "java",
    "kt",
    "kts",
    "scala",
    "go",
    "py",
    "pyw",
    "rb",
    "php",
    "pl",
    "lua",
    "r",
    "jl",
    "swift",
    "m",
    "mm",
    "c",
    "h",
    "cc",
    "cpp",
    "cxx",
    "hpp",
    "hh",
    "js",
    "mjs",
    "cjs",
    "ts",
    "jsx",
    "tsx",
    "vue",
    "svelte",
    "css",
    "scss",
    "less",
    "ps1",
    "psm1",
    "psd1",
    "bat",
    "cmd",
    "sh",
    "bash",
    "zsh",
    "fish",
    "xaml",
    "csproj",
    "fsproj",
    "vbproj",
    "vcxproj",
    "props",
    "targets",
    "sln",
    "gradle",
    "cmake",
    "make",
    "mk",
    "dockerfile",
    "tf",
    "hcl",
    "proto",
    "graphql",
    "gql",
    "ipynb",
    "bib",
    "asm",
    "s",
    "dart",
    "ex",
    "exs",
    "erl",
    "hs",
    "clj",
    "lisp",
    "el",
    "vim",
    "reg",
    "inf",
    "manifest",
    "resx",
    "plist",
    "svg",
];
const HTML_EXTENSIONS: &[&str] = &["html", "htm", "xhtml", "mht", "mhtml"];
const OFFICE_EXTENSIONS: &[&str] = &[
    "docx", "docm", "dotx", "xlsx", "xlsm", "pptx", "pptm", "odt", "ods", "odp", "epub", "doc",
    "dot", "xls", "xlt", "ppt", "pps", "pot",
];
const MAIL_EXTENSIONS: &[&str] = &["eml", "msg"];
const IMAGE_EXTENSIONS: &[&str] = &[
    "png", "jpg", "jpeg", "bmp", "gif", "tif", "tiff", "jfif", "webp", "heic",
];

/// The kind of a file by its extension, or None when its contents are not indexed. A name ending in dots or
/// spaces ("notes.txt.", made by Linux, WSL or an archive) has the kind of the extension before them (plan B12).
pub fn kind_of(path: &Path) -> Option<Kind> {
    let name = path.file_name()?.to_str()?;
    let trimmed = name.trim_end_matches(['.', ' ']);
    let ext = Path::new(trimmed)
        .extension()?
        .to_str()?
        .to_ascii_lowercase();
    let e = ext.as_str();
    if TEXT_EXTENSIONS.contains(&e) {
        Some(Kind::Text)
    } else if HTML_EXTENSIONS.contains(&e) {
        Some(Kind::Html)
    } else if e == "rtf" {
        Some(Kind::Rtf)
    } else if OFFICE_EXTENSIONS.contains(&e) {
        Some(Kind::Office)
    } else if e == "pdf" {
        Some(Kind::Pdf)
    } else if IMAGE_EXTENSIONS.contains(&e) {
        Some(Kind::Image)
    } else if MAIL_EXTENSIONS.contains(&e) {
        Some(Kind::Mail)
    } else if e == "zip" {
        Some(Kind::Archive)
    } else if crate::search::media::MEDIA_EXTENSIONS.contains(&e) {
        Some(Kind::Media)
    } else {
        None
    }
}

/// Extracted text, or why there is none.
#[derive(Debug, Default)]
pub struct Extracted {
    pub text: String,
    /// "read with OCR", "encrypted", "no text", ...
    pub note: Option<String>,
}

pub struct Options {
    pub ocr: bool,
    /// Pages of a scanned PDF read with OCR.
    pub max_ocr_pages: u32,
    /// The OCR language ("de-DE"), as resolved by [`crate::search::ocr::resolve`]; None for Windows' default.
    pub ocr_language: Option<String>,
}

impl Default for Options {
    fn default() -> Self {
        Options {
            ocr: true,
            max_ocr_pages: 30,
            ocr_language: None,
        }
    }
}

impl Options {
    /// "read with OCR (de-DE)": how a file read with OCR is noted, with the language when known.
    pub fn ocr_note(&self, what: &str) -> String {
        match &self.ocr_language {
            Some(l) => format!("{what} ({l})"),
            None => what.to_string(),
        }
    }
}

/// The OCR language a note says a file was read in: "read with OCR (de-DE)" gives "de-DE".
pub fn ocr_language_of(note: &str) -> Option<&str> {
    let at = note.find("with OCR (")? + "with OCR (".len();
    let len = note[at..].find(')')?;
    Some(&note[at..at + len])
}

/// Text of one file. Never panics (the PDF reader is guarded).
pub fn extract(path: &Path, kind: Kind, opts: &Options) -> Result<Extracted, String> {
    match kind {
        Kind::Text => Ok(Extracted {
            text: read_text(path)?,
            note: None,
        }),
        Kind::Html => Ok(Extracted {
            text: html_to_text(&read_text(path)?),
            note: None,
        }),
        Kind::Rtf => Ok(Extracted {
            text: rtf_to_text(&read_text(path)?),
            note: None,
        }),
        Kind::Office => Ok(Extracted {
            text: any_office_text(path)?,
            note: None,
        }),
        Kind::Pdf => pdf_text(path, opts),
        Kind::Image => image_text(path, opts),
        Kind::Mail => Ok(Extracted {
            text: mail_text(path)?,
            note: None,
        }),
        Kind::Archive => Ok(Extracted {
            text: zip_listing(path)?,
            note: None,
        }),
        Kind::Media => Ok(Extracted {
            text: crate::search::media::media_details(path)?,
            note: None,
        }),
    }
}

/// A picture: its details (camera, date taken, title, ...) and, with OCR on, the text in it.
fn image_text(path: &Path, opts: &Options) -> Result<Extracted, String> {
    let details = crate::search::media::image_details(path);
    if !opts.ocr {
        if details.is_empty() {
            return Err("OCR is off".into());
        }
        // Read again once OCR is turned on (the note says so).
        return Ok(Extracted {
            text: details,
            note: Some("OCR is off: only the photo details were read".into()),
        });
    }
    match crate::search::ocr::image_text(path, opts.ocr_language.as_deref()) {
        Ok(text) => Ok(Extracted {
            text: if details.is_empty() {
                text
            } else {
                format!("{details}\n{text}")
            },
            note: Some(opts.ocr_note("read with OCR")),
        }),
        // The details are kept; the picture is read again at the next build (Partial).
        Err(e) if !details.is_empty() => Ok(Extracted {
            text: details,
            note: Some(format!("OCR failed: {e}")),
        }),
        Err(e) => Err(e),
    }
}

/// The first bytes of a file.
fn head(path: &Path, n: usize) -> Result<Vec<u8>, String> {
    let mut buf = Vec::with_capacity(n);
    open_local(path)?
        .take(n as u64)
        .read_to_end(&mut buf)
        .map_err(|e| e.to_string())?;
    Ok(buf)
}

fn extension(path: &Path) -> String {
    path.file_name()
        .and_then(|n| n.to_str())
        .map(|n| n.trim_end_matches(['.', ' ']))
        .and_then(|n| {
            Path::new(n)
                .extension()?
                .to_str()
                .map(str::to_ascii_lowercase)
        })
        .unwrap_or_default()
}

/// Text of an Office file, old (`.doc`, `.xls`, `.ppt`: OLE compound files) or new (zip archives of XML). A file
/// with an old extension that is something else (an RTF or web page saved as `.doc`, a text file named `.pot` or
/// `.dot`) is read as what it is.
pub fn any_office_text(path: &Path) -> Result<String, String> {
    let program = crate::search::ole::program_of(&extension(path));
    let Some(program) = program else {
        return office_text(path);
    };
    let start = head(path, 8)?;
    if crate::search::ole::is_ole(&start) {
        let file = std::io::BufReader::new(open_local(path)?);
        return crate::search::ole::office_text(file, Some(program));
    }
    if start.starts_with(b"PK") {
        return office_text(path);
    }
    let text = read_text(path).map_err(|_| "not a valid Office file".to_string())?;
    let t = text.trim_start();
    if t.starts_with("{\\rtf") {
        Ok(rtf_to_text(&text))
    } else if t.starts_with('<') {
        Ok(html_to_text(&text))
    } else {
        Ok(text)
    }
}

/// Most bytes of an `.eml` read.
const EML_READ: u64 = 64 << 20;

/// Text of a mail: `.eml` (MIME) or Outlook `.msg`. A `.msg` that is not an Outlook message (Tcl and installer
/// message catalogs use the extension too) is read as text.
pub fn mail_text(path: &Path) -> Result<String, String> {
    let start = head(path, 8)?;
    if crate::search::ole::is_ole(&start) {
        let file = std::io::BufReader::new(open_local(path)?);
        return crate::search::ole::msg_text(file);
    }
    let bytes = read_local(path, EML_READ)?;
    if extension(path) == "msg" {
        return decode_text(&bytes).ok_or_else(|| "not a valid Outlook message".to_string());
    }
    Ok(crate::search::mail::eml_text(&bytes))
}

/// Most names listed from one archive.
const MAX_ZIP_NAMES: usize = 50_000;

/// The names of the files and folders inside a `.zip` (from its directory: nothing is unpacked).
pub fn zip_listing(path: &Path) -> Result<String, String> {
    let file = open_local(path)?;
    let zip = zip::ZipArchive::new(std::io::BufReader::new(file))
        .map_err(|_| "not a valid zip file".to_string())?;
    let mut out = String::new();
    for name in zip.file_names().take(MAX_ZIP_NAMES).filter_map(Result::ok) {
        out.push_str(&name);
        out.push('\n');
    }
    Ok(out)
}

/// Reads a text file: UTF-8 or UTF-16 with a byte-order mark, UTF-8, or else Windows-1252. Files with NUL bytes
/// in their first 8 KB (binary files with a text extension) are refused.
pub fn read_text(path: &Path) -> Result<String, String> {
    let bytes = read_local(path, Kind::Text.max_size())?;
    decode_text(&bytes).ok_or_else(|| "not a text file".into())
}

/// Opens a file for reading without recalling it from the cloud: an online-only OneDrive (or other cloud) file
/// fails to open instead of being downloaded.
pub fn open_local(path: &Path) -> Result<std::fs::File, String> {
    let mut options = std::fs::OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_FLAG_OPEN_NO_RECALL: u32 = 0x0010_0000;
        options.custom_flags(FILE_FLAG_OPEN_NO_RECALL);
    }
    options.open(exact(path)).map_err(|e| e.to_string())
}

/// The path to open: Windows strips a trailing dot or space from every part of a normal path, so such a file is
/// opened by its `\\?\` form, which is taken as-is (plan B12). Other paths are returned unchanged.
pub fn exact(path: &Path) -> std::borrow::Cow<'_, Path> {
    #[cfg(windows)]
    {
        use std::path::Component;
        let text = path.to_string_lossy();
        let odd = path.components().any(|c| match c {
            Component::Normal(part) => {
                let part = part.to_string_lossy();
                part.ends_with('.') || part.ends_with(' ')
            }
            _ => false,
        });
        if odd && path.is_absolute() && !text.starts_with(r"\\?\") && !text.starts_with(r"\\.\") {
            let exact = match text.strip_prefix(r"\\") {
                Some(rest) => format!(r"\\?\UNC\{rest}"),
                None => format!(r"\\?\{text}"),
            };
            return std::borrow::Cow::Owned(std::path::PathBuf::from(exact));
        }
    }
    std::borrow::Cow::Borrowed(path)
}

/// Up to `max` bytes of a file, without recalling it from the cloud.
pub fn read_local(path: &Path, max: u64) -> Result<Vec<u8>, String> {
    let mut bytes = Vec::new();
    open_local(path)?
        .take(max)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    Ok(bytes)
}

pub fn decode_text(bytes: &[u8]) -> Option<String> {
    if let Some(rest) = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]) {
        return Some(String::from_utf8_lossy(rest).into_owned());
    }
    if bytes.len() >= 2 && (bytes[..2] == [0xFF, 0xFE] || bytes[..2] == [0xFE, 0xFF]) {
        let le = bytes[0] == 0xFF;
        let (pairs, _) = bytes[2..].as_chunks::<2>();
        let units: Vec<u16> = pairs
            .iter()
            .map(|c| {
                if le {
                    u16::from_le_bytes([c[0], c[1]])
                } else {
                    u16::from_be_bytes([c[0], c[1]])
                }
            })
            .collect();
        return Some(String::from_utf16_lossy(&units));
    }
    if bytes[..bytes.len().min(8192)].contains(&0) {
        return None;
    }
    match std::str::from_utf8(bytes) {
        Ok(s) => Some(s.to_owned()),
        // A file cut at the size limit may end inside a character.
        Err(e) if e.error_len().is_none() && e.valid_up_to() + 4 >= bytes.len() => {
            Some(String::from_utf8_lossy(&bytes[..e.valid_up_to()]).into_owned())
        }
        Err(_) => Some(bytes.iter().map(|&b| cp1252(b)).collect()),
    }
}

/// Windows-1252 text.
pub(crate) fn cp1252_text(b: &[u8]) -> String {
    b.iter().map(|&c| cp1252(c)).collect()
}

fn cp1252(b: u8) -> char {
    const HIGH: [char; 32] = [
        '€', '\u{81}', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\u{8D}', 'Ž',
        '\u{8F}', '\u{90}', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\u{9D}',
        'ž', 'Ÿ',
    ];
    if (0x80..0xA0).contains(&b) {
        HIGH[(b - 0x80) as usize]
    } else {
        b as char
    }
}

/// Decodes `&amp;`, `&lt;`, `&#233;`, `&#xE9;` and the common named entities of HTML.
pub fn decode_entities(s: &str) -> String {
    if !s.contains('&') {
        return s.to_owned();
    }
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(at) = rest.find('&') {
        out.push_str(&rest[..at]);
        rest = &rest[at..];
        // Look for the ';' in the next few bytes (not chars: a slice there could split a character).
        let end = rest.as_bytes()[..rest.len().min(12)]
            .iter()
            .position(|&b| b == b';');
        let decoded = end.and_then(|end| {
            let name = &rest[1..end];
            let ch = if let Some(num) = name.strip_prefix("#x").or_else(|| name.strip_prefix("#X"))
            {
                u32::from_str_radix(num, 16).ok().and_then(char::from_u32)
            } else if let Some(num) = name.strip_prefix('#') {
                num.parse::<u32>().ok().and_then(char::from_u32)
            } else {
                match name {
                    "amp" => Some('&'),
                    "lt" => Some('<'),
                    "gt" => Some('>'),
                    "quot" => Some('"'),
                    "apos" => Some('\''),
                    "nbsp" => Some(' '),
                    "copy" => Some('©'),
                    "reg" => Some('®'),
                    "euro" => Some('€'),
                    "ndash" => Some('–'),
                    "mdash" => Some('—'),
                    "hellip" => Some('…'),
                    "rsquo" | "lsquo" => Some('\''),
                    "rdquo" | "ldquo" => Some('"'),
                    _ => None,
                }
            };
            ch.map(|c| (c, end))
        });
        match decoded {
            Some((c, end)) => {
                out.push(c);
                rest = &rest[end + 1..];
            }
            None => {
                out.push('&');
                rest = &rest[1..];
            }
        }
    }
    out.push_str(rest);
    out
}

/// Text of HTML: tags become spaces; scripts, styles and comments are dropped.
pub fn html_to_text(html: &str) -> String {
    let mut out = String::with_capacity(html.len() / 2);
    let lower = html.to_ascii_lowercase();
    let mut i = 0;
    let mut text_start = 0;
    let b = html.as_bytes();
    while i < b.len() {
        if b[i] != b'<' {
            i += 1;
            continue;
        }
        out.push_str(&decode_entities(&html[text_start..i]));
        let skip_to = if lower[i..].starts_with("<!--") {
            lower[i..].find("-->").map(|e| i + e + 3)
        } else if lower[i..].starts_with("<script") {
            lower[i..]
                .find("</script")
                .and_then(|e| lower[i + e..].find('>').map(|g| i + e + g + 1))
        } else if lower[i..].starts_with("<style") {
            lower[i..]
                .find("</style")
                .and_then(|e| lower[i + e..].find('>').map(|g| i + e + g + 1))
        } else {
            lower[i..].find('>').map(|e| i + e + 1)
        };
        i = skip_to.unwrap_or(b.len());
        text_start = i;
        out.push(' ');
    }
    if text_start < b.len() {
        out.push_str(&decode_entities(&html[text_start..]));
    }
    out
}

/// Text of an RTF document: control words, groups of fonts, colors, pictures and other destinations are dropped;
/// `\'e9` and `\u233?` become characters.
/// Whether the two bytes at `at` are hex digits (the `hh` of an RTF `\'hh` escape).
fn hex2(b: &[u8], at: usize) -> bool {
    at + 1 < b.len() && b[at].is_ascii_hexdigit() && b[at + 1].is_ascii_hexdigit()
}

pub fn rtf_to_text(rtf: &str) -> String {
    let b = rtf.as_bytes();
    let mut out = String::new();
    // Depth at which a skipped destination started ({\fonttbl ...}, {\*\...}, {\pict ...}).
    let mut skip: Option<usize> = None;
    let mut depth = 0usize;
    let mut i = 0;
    // Fallback characters after each \u character: 1 unless the file says otherwise (\uc0 means none).
    let mut uc_skip = 1usize;
    // \ucN applies to its group: the outer group's count comes back when the group closes.
    let mut uc_saved: Vec<usize> = Vec::new();
    while i < b.len() {
        match b[i] {
            b'{' => {
                depth += 1;
                uc_saved.push(uc_skip);
                i += 1;
            }
            b'}' => {
                if skip == Some(depth) {
                    skip = None;
                }
                depth = depth.saturating_sub(1);
                if let Some(n) = uc_saved.pop() {
                    uc_skip = n;
                }
                i += 1;
            }
            b'\\' if i + 1 < b.len() => {
                let c = b[i + 1];
                if c.is_ascii_alphabetic() {
                    let start = i + 1;
                    let mut j = start;
                    while j < b.len() && b[j].is_ascii_alphabetic() {
                        j += 1;
                    }
                    let word = &rtf[start..j];
                    let num_start = j;
                    if j < b.len() && (b[j] == b'-' || b[j].is_ascii_digit()) {
                        j += 1;
                        while j < b.len() && b[j].is_ascii_digit() {
                            j += 1;
                        }
                    }
                    let num: Option<i32> = rtf[num_start..j].parse().ok();
                    if j < b.len() && b[j] == b' ' {
                        j += 1;
                    }
                    i = j;
                    if skip.is_some() {
                        continue;
                    }
                    match word {
                        "fonttbl" | "colortbl" | "stylesheet" | "info" | "pict" | "header"
                        | "footer" | "object" | "themedata" | "datastore" | "listtable"
                        | "listoverridetable" | "rsidtbl" | "generator" | "xmlnstbl"
                        | "latentstyles" => skip = Some(depth),
                        "par" | "line" | "row" | "page" | "sect" => out.push('\n'),
                        "tab" | "cell" => out.push(' '),
                        "uc" => uc_skip = num.unwrap_or(1).max(0) as usize,
                        "u" => {
                            if let Some(n) = num {
                                let code = if n < 0 { (n + 65536) as u32 } else { n as u32 };
                                if let Some(ch) = char::from_u32(code) {
                                    out.push(ch);
                                }
                                // Skip the fallback characters that follow; an escaped \'hh counts as one.
                                let mut left = uc_skip;
                                while left > 0 && i < b.len() && b[i] != b'{' && b[i] != b'}' {
                                    if b[i] == b'\\' {
                                        if i + 3 < b.len() && b[i + 1] == b'\'' && hex2(b, i + 2) {
                                            i += 4;
                                        } else {
                                            break; // a control word ends the fallback text
                                        }
                                    } else {
                                        // A whole character, never part of one (the text can hold non-ASCII).
                                        i += rtf[i..].chars().next().map_or(1, char::len_utf8);
                                    }
                                    left -= 1;
                                }
                            }
                        }
                        _ => {}
                    }
                } else if c == b'\'' && i + 4 <= b.len() && hex2(b, i + 2) {
                    if skip.is_none() {
                        if let Ok(v) = u8::from_str_radix(&rtf[i + 2..i + 4], 16) {
                            out.push(cp1252(v));
                        }
                    }
                    i += 4;
                } else if c == b'*' {
                    skip.get_or_insert(depth);
                    i += 2;
                } else {
                    if skip.is_none() && (c == b'\\' || c == b'{' || c == b'}') {
                        out.push(c as char);
                    } else if skip.is_none() && (c == b'\n' || c == b'\r') {
                        out.push('\n');
                    }
                    // The backslash and the whole character after it (which can be non-ASCII).
                    i += 1 + rtf[i + 1..].chars().next().map_or(1, char::len_utf8);
                }
            }
            b'\r' | b'\n' => i += 1,
            _ => {
                let start = i;
                while i < b.len() && !matches!(b[i], b'{' | b'}' | b'\\' | b'\r' | b'\n') {
                    i += 1;
                }
                if skip.is_none() {
                    out.push_str(&rtf[start..i]);
                }
                if i == start {
                    i += 1;
                }
            }
        }
    }
    out
}

/// Text inside the XML of an Office document: character data, with a space or line break where a paragraph, cell,
/// tab or line break ends. Runs of one word split over several tags (Word does this) stay one word.
pub fn office_xml_text(xml: &str, out: &mut String) {
    let b = xml.as_bytes();
    let mut i = 0;
    let mut text_start = 0;
    while i < b.len() {
        if b[i] != b'<' {
            i += 1;
            continue;
        }
        if text_start < i {
            out.push_str(&decode_entities(&xml[text_start..i]));
        }
        let end = match xml[i..].find('>') {
            Some(e) => i + e,
            None => break,
        };
        let tag = &xml[i + 1..end];
        let closing = tag.starts_with('/');
        let self_closing = tag.ends_with('/');
        let name = tag
            .trim_start_matches('/')
            .split(|c: char| c.is_whitespace() || c == '/')
            .next()
            .unwrap_or("");
        let local = name.rsplit(':').next().unwrap_or(name);
        if closing || self_closing {
            match local {
                "p" | "h" | "br" | "cr" | "si" | "row" | "tr" | "li" | "title" | "div" => {
                    out.push('\n')
                }
                "tab" | "tc" | "c" | "td" | "s" | "cell" | "table-cell" | "line-break" => {
                    out.push(' ')
                }
                _ => {}
            }
        }
        i = end + 1;
        text_start = i;
    }
}

/// Text of a Word, Excel, PowerPoint, OpenDocument or EPUB file (zip archives of XML).
pub fn office_text(path: &Path) -> Result<String, String> {
    let file = open_local(path)?;
    let mut zip = zip::ZipArchive::new(std::io::BufReader::new(file))
        .map_err(|_| "not a valid Office file".to_string())?;
    let mut names: Vec<String> = zip
        .file_names()
        .filter_map(|n| n.ok().map(|n| n.into_owned()))
        .collect();
    names.sort_by_key(|n| natural_key(n));
    let wanted = |n: &str| {
        let l = n.to_ascii_lowercase();
        l == "word/document.xml"
            || (l.starts_with("word/")
                && (l.contains("header")
                    || l.contains("footer")
                    || l.contains("footnotes")
                    || l.contains("endnotes"))
                && l.ends_with(".xml"))
            || l == "xl/sharedstrings.xml"
            || (l.starts_with("xl/worksheets/sheet") && l.ends_with(".xml"))
            || (l.starts_with("ppt/slides/slide") && l.ends_with(".xml"))
            || (l.starts_with("ppt/notesslides/") && l.ends_with(".xml"))
            || l == "content.xml"
            || ((l.ends_with(".xhtml") || l.ends_with(".html") || l.ends_with(".htm"))
                && !l.starts_with("meta-inf"))
    };
    let mut out = String::new();
    let mut budget: u64 = 64 << 20;
    for name in names.iter().filter(|n| wanted(n)) {
        let mut entry = match zip.by_name(name) {
            Ok(e) => e,
            Err(_) => continue,
        };
        let mut xml = String::new();
        if (&mut entry).take(budget).read_to_string(&mut xml).is_err() {
            continue;
        }
        budget = budget.saturating_sub(xml.len() as u64);
        let l = name.to_ascii_lowercase();
        if l.starts_with("xl/worksheets/") {
            // Text kept in the cells themselves: typed inline strings and the text results of formulas. Numbers
            // are not indexed, and shared strings are read from sharedStrings.xml.
            worksheet_text(&xml, &mut out);
            out.push('\n');
            continue;
        }
        if l.ends_with(".xhtml") || l.ends_with(".html") || l.ends_with(".htm") {
            out.push_str(&html_to_text(&xml));
        } else {
            office_xml_text(&xml, &mut out);
        }
        out.push('\n');
        if budget == 0 {
            break;
        }
    }
    Ok(out)
}

/// Text of a worksheet's cells that hold it themselves: `t="inlineStr"` (typed text) and `t="str"` (the cached text
/// result of a formula).
fn worksheet_text(xml: &str, out: &mut String) {
    static CELL: once_cell::sync::Lazy<regex::Regex> = once_cell::sync::Lazy::new(|| {
        regex::Regex::new(r#"(?s)<c\b([^>]*?)(?:/>|>(.*?)</c>)"#).expect("valid regex")
    });
    static VALUE: once_cell::sync::Lazy<regex::Regex> =
        once_cell::sync::Lazy::new(|| regex::Regex::new(r"(?s)<v>(.*?)</v>").expect("valid regex"));
    static TYPE: once_cell::sync::Lazy<regex::Regex> = once_cell::sync::Lazy::new(|| {
        regex::Regex::new(r#"(?:^|\s)t\s*=\s*(?:"([^"]*)"|'([^']*)')"#).expect("valid regex")
    });
    for cell in CELL.captures_iter(xml) {
        let attrs = &cell[1];
        let Some(inner) = cell.get(2).map(|m| m.as_str()) else {
            continue;
        };
        // The cell type, as an XML attribute value in either quote style.
        let kind = TYPE
            .captures(attrs)
            .and_then(|t| t.get(1).or_else(|| t.get(2)))
            .map(|m| m.as_str().to_owned())
            .unwrap_or_default();
        if kind == "inlineStr" {
            office_xml_text(inner, out);
            out.push(' ');
        } else if kind == "str" {
            if let Some(v) = VALUE.captures(inner) {
                out.push_str(&decode_entities(&v[1]));
                out.push(' ');
            }
        }
    }
}

/// "slide10.xml" sorts after "slide9.xml".
fn natural_key(name: &str) -> (String, u64) {
    let digits: String = name
        .chars()
        .rev()
        .skip_while(|c| !c.is_ascii_digit())
        .take_while(|c| c.is_ascii_digit())
        .collect();
    let n = digits
        .chars()
        .rev()
        .collect::<String>()
        .parse()
        .unwrap_or(0);
    (
        name.trim_end_matches(|c: char| !c.is_ascii_digit())
            .trim_end_matches(|c: char| c.is_ascii_digit())
            .to_owned(),
        n,
    )
}

/// Text of a PDF. Pages with (almost) no text are scans: with OCR on, those pages are read with OCR and their text
/// is added to the text of the other pages.
pub fn pdf_text(path: &Path, opts: &Options) -> Result<Extracted, String> {
    let bytes = read_local(path, Kind::Pdf.max_size())?;
    let pages = std::panic::catch_unwind(|| pdf_extract::extract_text_from_mem_by_pages(&bytes))
        .map_err(|_| "the PDF could not be read".to_string())
        .and_then(|r| r.map_err(|e| pdf_error(&e.to_string())));
    let mut pages = match pages {
        Ok(p) => p,
        Err(e) if e == "encrypted" => return Err(e),
        // Fall through to OCR for PDFs the text reader does not understand.
        Err(e) if !opts.ocr => return Err(e),
        Err(_) => Vec::new(),
    };
    let letters = |t: &str| t.chars().filter(|c| c.is_alphanumeric()).count();
    if !opts.ocr {
        // Pages with almost no text may be scans: noted, so the PDF is read again once OCR is turned on.
        let note = pages
            .iter()
            .any(|t| letters(t) < 20)
            .then(|| "scanned pages were not read: OCR is off".to_string());
        return Ok(Extracted {
            text: pages.join(crate::search::content::PAGE_BREAK_STR),
            note,
        });
    }
    // Pages to read with OCR: those with almost no text, or all of them when the text reader got no pages.
    let scanned: Option<Vec<u32>> = if pages.is_empty() {
        None
    } else {
        Some(
            pages
                .iter()
                .enumerate()
                .filter(|(_, t)| letters(t) < 20)
                .map(|(i, _)| i as u32)
                .take(opts.max_ocr_pages as usize)
                .collect(),
        )
    };
    if scanned.as_ref().is_some_and(|s| s.is_empty()) {
        return Ok(Extracted {
            text: pages.join(crate::search::content::PAGE_BREAK_STR),
            note: None,
        });
    }
    let typed = pages.iter().map(|t| letters(t)).sum::<usize>();
    match crate::search::ocr::pdf_pages(
        path,
        scanned.as_deref(),
        opts.max_ocr_pages,
        opts.ocr_language.as_deref(),
    ) {
        Ok((read, problem)) => {
            let got = read.iter().any(|(_, t)| letters(t) > 0);
            for (page, text) in read {
                let i = page as usize;
                if i >= pages.len() {
                    pages.resize(i + 1, String::new());
                }
                pages[i].push('\n');
                pages[i].push_str(&text);
            }
            let note = match (got, problem) {
                (true, None) => Some(opts.ocr_note(if typed > 0 {
                    "scanned pages read with OCR"
                } else {
                    "scanned; read with OCR"
                })),
                (true, Some(e)) => Some(format!(
                    "{} up to a page that could not be read ({e})",
                    opts.ocr_note("scanned; read with OCR")
                )),
                (false, Some(e)) if typed == 0 => return Err(e),
                (false, Some(e)) => Some(format!("OCR failed: {e}")),
                (false, None) => None,
            };
            Ok(Extracted {
                text: pages.join(crate::search::content::PAGE_BREAK_STR),
                note,
            })
        }
        Err(e) if typed > 0 => Ok(Extracted {
            text: pages.join(crate::search::content::PAGE_BREAK_STR),
            note: Some(format!("OCR failed: {e}")),
        }),
        Err(e) => Err(e),
    }
}

fn pdf_error(message: &str) -> String {
    let l = message.to_ascii_lowercase();
    if l.contains("encrypt") || l.contains("password") || l.contains("decrypt") {
        "encrypted".into()
    } else {
        format!("the PDF could not be read ({message})")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_ending_in_dots_or_spaces_keep_their_kind_and_open() {
        assert_eq!(kind_of(Path::new(r"C:\x\notes.txt.")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new(r"C:\x\notes.txt ")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new(r"C:\x\trailing.")), None);
        #[cfg(windows)]
        {
            assert_eq!(
                exact(Path::new(r"C:\x\notes.txt.")).to_string_lossy(),
                r"\\?\C:\x\notes.txt."
            );
            assert_eq!(
                exact(Path::new(r"\\srv\share\a \b.txt")).to_string_lossy(),
                r"\\?\UNC\srv\share\a \b.txt"
            );
            assert_eq!(
                exact(Path::new(r"C:\x\plain.txt")).to_string_lossy(),
                r"C:\x\plain.txt"
            );
            let dir = std::env::temp_dir().join(format!("nexus-exact-{}", std::process::id()));
            std::fs::create_dir_all(&dir).unwrap();
            let odd = dir.join("odd.txt.");
            std::fs::write(exact(&odd), b"pelican").unwrap();
            assert_eq!(read_text(&odd).unwrap().trim(), "pelican");
            std::fs::remove_file(exact(&odd)).unwrap();
            std::fs::remove_dir(&dir).unwrap();
        }
    }

    #[test]
    fn kinds_by_extension() {
        assert_eq!(kind_of(Path::new(r"C:\a\notes.TXT")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new("a.rs")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new("a.docx")), Some(Kind::Office));
        assert_eq!(kind_of(Path::new("a.pdf")), Some(Kind::Pdf));
        assert_eq!(kind_of(Path::new("a.JPG")), Some(Kind::Image));
        assert_eq!(kind_of(Path::new("a.htm")), Some(Kind::Html));
        assert_eq!(kind_of(Path::new("a.exe")), None);
        assert_eq!(kind_of(Path::new("Makefile")), None);
        assert_eq!(kind_of(Path::new("a.eml")), Some(Kind::Mail));
        assert_eq!(kind_of(Path::new("a.MSG")), Some(Kind::Mail));
        assert_eq!(kind_of(Path::new("a.doc")), Some(Kind::Office));
        assert_eq!(kind_of(Path::new("a.xls")), Some(Kind::Office));
        assert_eq!(kind_of(Path::new("a.ppt")), Some(Kind::Office));
        assert_eq!(kind_of(Path::new("a.zip")), Some(Kind::Archive));
        assert_eq!(kind_of(Path::new("a.mp3")), Some(Kind::Media));
        assert_eq!(kind_of(Path::new("a.flac")), Some(Kind::Media));
        assert_eq!(kind_of(Path::new("a.m4a")), Some(Kind::Media));
        for k in [
            Kind::Text,
            Kind::Html,
            Kind::Rtf,
            Kind::Office,
            Kind::Pdf,
            Kind::Image,
            Kind::Mail,
            Kind::Archive,
            Kind::Media,
        ] {
            assert_eq!(Kind::from_u8(k.to_u8()), k);
        }
    }

    #[test]
    fn text_encodings() {
        assert_eq!(decode_text(b"\xEF\xBB\xBFcaf\xC3\xA9").unwrap(), "café");
        assert_eq!(decode_text(b"\xFF\xFEc\0a\0f\0\xE9\0").unwrap(), "café");
        assert_eq!(decode_text(b"\xFE\xFF\0c\0a\0f\0\xE9").unwrap(), "café");
        assert_eq!(decode_text("café".as_bytes()).unwrap(), "café");
        assert_eq!(decode_text(b"caf\xE9 \x80").unwrap(), "café €"); // Windows-1252
        assert!(decode_text(b"MZ\x90\0\x03\0").is_none()); // binary
        assert_eq!(decode_text(b"ab\xC3").unwrap(), "ab"); // cut inside a character
    }

    #[test]
    fn entities_next_to_multibyte_text_do_not_panic() {
        assert_eq!(decode_entities("&éééééé budget"), "&éééééé budget");
        assert_eq!(decode_entities("café&amp;crème"), "café&crème");
    }

    #[test]
    fn worksheet_cells_with_their_own_text() {
        let mut out = String::new();
        worksheet_text(
            r#"<sheetData><row><c r="A1" t="s"><v>3</v></c><c r="B1" t="str"><f>A1&amp;"x"</f><v>Formula &amp; result</v></c><c r="C1" t="inlineStr"><is><t>Typed here</t></is></c><c r="D1"><v>42</v></c><c r="E1" t="str"/></row></sheetData>"#,
            &mut out,
        );
        assert_eq!(
            out.split_whitespace().collect::<Vec<_>>(),
            ["Formula", "&", "result", "Typed", "here"]
        );
    }

    #[test]
    fn rtf_unicode_without_fallback_characters() {
        let t = rtf_to_text(r"{\rtf1\ansi\uc0\u233clair and \uc1\u233?t\'e9}");
        assert_eq!(
            t.split_whitespace().collect::<Vec<_>>(),
            ["éclair", "and", "été"]
        );
    }

    #[test]
    fn entities() {
        assert_eq!(
            decode_entities("a &amp; b &lt;c&gt; &#233;&#xE9; &nbsp;&unknown; & x"),
            "a & b <c> éé  &unknown; & x"
        );
    }

    #[test]
    fn html() {
        let t = html_to_text("<html><head><style>p{color:red}</style><script>var secret=1;</script></head><body><!-- hidden --><p>Hello&nbsp;<b>world</b></p></body></html>");
        let words: Vec<&str> = t.split_whitespace().collect();
        assert_eq!(words, ["Hello", "world"]);
    }

    #[test]
    fn rtf() {
        let rtf = r"{\rtf1\ansi{\fonttbl{\f0 Arial;}}{\colortbl;\red0\green0\blue0;}{\*\generator Riched20}\f0 Caf\'e9 \b bold\b0\par Second\tab line \u8364? euro\par}";
        let t = rtf_to_text(rtf);
        assert_eq!(
            t.split_whitespace().collect::<Vec<_>>(),
            ["Café", "bold", "Second", "line", "€", "euro"]
        );
        assert!(!t.contains("Arial") && !t.contains("Riched"));
    }

    #[test]
    fn office_xml() {
        let mut out = String::new();
        office_xml_text(
            r#"<w:body><w:p><w:r><w:t>Hel</w:t></w:r><w:r><w:t xml:space="preserve">lo there</w:t></w:r></w:p><w:p><w:r><w:t>Next&amp;more</w:t><w:tab/><w:t>tabbed</w:t></w:r></w:p></w:body>"#,
            &mut out,
        );
        assert_eq!(
            out.split_whitespace().collect::<Vec<_>>(),
            ["Hello", "there", "Next&more", "tabbed"]
        );
        assert!(out.contains("there\n"));
    }

    #[test]
    fn natural_order_of_slides() {
        let mut v = vec![
            "ppt/slides/slide10.xml",
            "ppt/slides/slide2.xml",
            "ppt/slides/slide1.xml",
        ];
        v.sort_by_key(|n| natural_key(n));
        assert_eq!(
            v,
            [
                "ppt/slides/slide1.xml",
                "ppt/slides/slide2.xml",
                "ppt/slides/slide10.xml"
            ]
        );
    }

    #[test]
    fn rtf_fallback_counts_follow_groups_and_escaped_fallbacks() {
        // \uc0 inside a group; the outer \uc1 applies again after it.
        let t = rtf_to_text(r"{\rtf1\uc1{\uc0 \u233x}\u233?clair}");
        assert_eq!(t.split_whitespace().collect::<Vec<_>>(), ["éxéclair"]);
        // An escaped fallback (\'e9) is skipped as one character, not shown twice.
        let t = rtf_to_text(r"{\rtf1\uc1\u233\'e9clair}");
        assert_eq!(t.split_whitespace().collect::<Vec<_>>(), ["éclair"]);
    }

    #[test]
    fn rtf_with_non_ascii_text_never_panics() {
        // A fallback that is a two-byte character (what a Windows-1252 0xE9 decodes to), a \' with non-hex bytes, a
        // backslash before a non-ASCII character, and a two-character fallback.
        for rtf in [
            r"{\rtf1\uc1\u233é and more}",
            r"{\rtf1 x\'éé y}",
            r"{\rtf1 a\é é}", // an unknown control symbol is dropped; the text after it stays
            r"{\rtf1\uc2\u233ée}",
        ] {
            let t = rtf_to_text(rtf);
            assert!(t.contains('é'), "{rtf}: {t}");
        }
    }

    #[test]
    fn worksheet_cell_types_in_single_quotes() {
        let mut out = String::new();
        worksheet_text(
            "<sheetData><row><c r='A1' t='inlineStr'><is><t>Zephyr</t></is></c><c r='B1' t='s'><v>4</v></c><c r=\"C1\" t='str'><v>Calc</v></c></row></sheetData>",
            &mut out,
        );
        assert_eq!(
            out.split_whitespace().collect::<Vec<_>>(),
            ["Zephyr", "Calc"]
        );
    }
    /// Plan D2: one sample file of every new format, read through `extract` from a file on disk as the index does.
    #[test]
    fn sample_files_of_every_new_format() {
        use crate::search::{mail, media, ole};
        let dir = tempfile::tempdir().unwrap();
        let no_ocr = Options {
            ocr: false,
            ..Options::default()
        };
        let read = |name: &str, bytes: &[u8]| -> String {
            let path = dir.path().join(name);
            std::fs::write(&path, bytes).unwrap();
            let kind = kind_of(&path).unwrap_or_else(|| panic!("{name} has a kind"));
            extract(&path, kind, &no_ocr)
                .unwrap_or_else(|e| panic!("{name}: {e}"))
                .text
        };
        let has = |text: &str, words: &[&str]| {
            for w in words {
                assert!(text.contains(w), "{w:?} in {text:?}");
            }
        };
        has(
            &read(
                "report.doc",
                &ole::tests::word_doc(&[("Harbour ledger caf\u{e9}\r", true)]),
            ),
            &["Harbour ledger café"],
        );
        has(
            &read(
                "budget.xls",
                &ole::tests::excel_xls("Costs", &["Zephyr turbine"], "splitacross"),
            ),
            &["Costs", "Zephyr turbine", "splitacross"],
        );
        has(
            &read(
                "deck.ppt",
                &ole::tests::powerpoint_ppt("Pelican roadmap", "notes"),
            ),
            &["Pelican roadmap", "notes"],
        );
        has(
            &read(
                "plans.msg",
                &ole::tests::outlook_msg("Engine plans", "Review the gears"),
            ),
            &[
                "Subject: Engine plans",
                "Review the gears",
                "engine-plans.pdf",
            ],
        );
        has(
            &read("meeting.eml", mail::tests::SAMPLE.as_bytes()),
            &[
                "Subject: Réunion du lundi",
                "le café et la marmite",
                "résumé.pdf",
            ],
        );
        let zip = {
            let mut z = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
            let o = zip::write::SimpleFileOptions::default();
            for name in ["photos/2021/beach.jpg", "contracts/tenancy.pdf"] {
                z.start_file(name, o).unwrap();
                std::io::Write::write_all(&mut z, b"contents never read").unwrap();
            }
            z.finish().unwrap().into_inner()
        };
        let listing = read("backup.zip", &zip);
        has(
            &listing,
            &["photos/2021/beach.jpg", "contracts/tenancy.pdf"],
        );
        assert!(!listing.contains("never read"));
        has(
            &read("IMG_0001.jpg", &media::tests::jpeg_with_exif()),
            &[
                "Camera: Canon EOS 80D",
                "Date taken: 2021-06-14",
                "Title: Harbour at dusk",
            ],
        );
        has(
            &read("song.mp3", &media::tests::mp3_with_id3()),
            &["Title: Café Nocturne", "Artist: Ada Quartet"],
        );
        has(
            &read("tune.m4a", &media::tests::m4a_with_tags()),
            &["Title: Tidal Atlas", "Album: Northern Charts"],
        );
        has(
            &read("track.flac", &media::tests::flac_with_comments()),
            &["Title: Glacier Song", "Artist: Ödön Trio"],
        );
        // A photo read with OCR off keeps its details and is read again once OCR is on.
        let path = dir.path().join("IMG_0001.jpg");
        let e = extract(&path, Kind::Image, &no_ocr).unwrap();
        assert!(e.note.as_deref().unwrap().contains("OCR is off"));
        // Old extensions holding something else are read as what they are.
        has(
            &read("catalog.msg", b"::msgcat::mcset de Hello Hallo\n"),
            &["mcset de Hello Hallo"],
        );
        has(
            &read("graph.dot", b"digraph { pelican -> harbour }"),
            &["pelican -> harbour"],
        );
        has(
            &read("letter.doc", br"{\rtf1\ansi Dear \b Ada\b0}"),
            &["Dear", "Ada"],
        );
        assert!(extract(&dir.path().join("x.zip"), Kind::Archive, &no_ocr).is_err());
    }

    /// The same old Office and Outlook samples written by Windows' own compound-file code (StgCreateDocfile and
    /// IStorage::CopyTo of the test writer's files): the reader follows Windows' layout (a balanced directory tree,
    /// its own sector order), not only the test writer's.
    #[test]
    fn compound_files_written_by_windows() {
        let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/d2");
        let read = |name: &str| {
            let path = dir.join(name);
            extract(&path, kind_of(&path).unwrap(), &Options::default())
                .unwrap_or_else(|e| panic!("{name}: {e}"))
                .text
        };
        let words = |t: String| t.split_whitespace().map(str::to_owned).collect::<Vec<_>>();
        assert_eq!(
            words(read("windows-written.doc")),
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
        assert_eq!(
            words(read("windows-written.xls")),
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
        assert_eq!(
            words(read("windows-written.ppt")),
            ["Pelican", "roadmap", "Second", "line", "Café", "notes"]
        );
        let msg = read("windows-written.msg");
        for w in [
            "Subject: Engine plans",
            "Ada Lovelace <ada@example.org>",
            "charles@example.org",
            "Please review the gears.",
            "Attachments: engine-plans.pdf",
        ] {
            assert!(msg.contains(w), "{w:?} in {msg:?}");
        }
    }
}
