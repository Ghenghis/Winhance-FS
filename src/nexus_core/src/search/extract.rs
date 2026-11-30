//! Text from files for the content index: plain text and code, HTML, RTF, Office (Word, Excel, PowerPoint,
//! OpenDocument, EPUB), PDF, and images or scanned PDFs through Windows' on-device OCR.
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
        }
    }

    pub fn from_u8(v: u8) -> Kind {
        match v {
            1 => Kind::Html,
            2 => Kind::Rtf,
            3 => Kind::Office,
            4 => Kind::Pdf,
            5 => Kind::Image,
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
        }
    }

    /// Largest file of this kind that is read.
    pub fn max_size(self) -> u64 {
        match self {
            Kind::Text | Kind::Html | Kind::Rtf => 32 << 20,
            Kind::Office => 200 << 20,
            Kind::Pdf => 200 << 20,
            Kind::Image => 60 << 20,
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
    "eml",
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
    "docx", "docm", "dotx", "xlsx", "xlsm", "pptx", "pptm", "odt", "ods", "odp", "epub",
];
const IMAGE_EXTENSIONS: &[&str] = &[
    "png", "jpg", "jpeg", "bmp", "gif", "tif", "tiff", "jfif", "webp", "heic",
];

/// The kind of a file by its extension, or None when its contents are not indexed.
pub fn kind_of(path: &Path) -> Option<Kind> {
    let ext = path.extension()?.to_str()?.to_ascii_lowercase();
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
}

impl Default for Options {
    fn default() -> Self {
        Options {
            ocr: true,
            max_ocr_pages: 30,
        }
    }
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
            text: office_text(path)?,
            note: None,
        }),
        Kind::Pdf => pdf_text(path, opts),
        Kind::Image => {
            if !opts.ocr {
                return Err("OCR is off".into());
            }
            let text = crate::search::ocr::image_text(path)?;
            Ok(Extracted {
                note: Some("read with OCR".into()),
                text,
            })
        }
    }
}

/// Reads a text file: UTF-8 or UTF-16 with a byte-order mark, UTF-8, or else Windows-1252. Files with NUL bytes
/// in their first 8 KB (binary files with a text extension) are refused.
pub fn read_text(path: &Path) -> Result<String, String> {
    let mut bytes = Vec::new();
    std::fs::File::open(path)
        .and_then(|f| f.take(Kind::Text.max_size()).read_to_end(&mut bytes))
        .map_err(|e| e.to_string())?;
    decode_text(&bytes).ok_or_else(|| "not a text file".into())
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
        let end = rest[..rest.len().min(12)].find(';');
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
pub fn rtf_to_text(rtf: &str) -> String {
    let b = rtf.as_bytes();
    let mut out = String::new();
    // Depth at which a skipped destination started ({\fonttbl ...}, {\*\...}, {\pict ...}).
    let mut skip: Option<usize> = None;
    let mut depth = 0usize;
    let mut i = 0;
    let mut uc_skip = 0usize;
    while i < b.len() {
        match b[i] {
            b'{' => {
                depth += 1;
                i += 1;
            }
            b'}' => {
                if skip == Some(depth) {
                    skip = None;
                }
                depth = depth.saturating_sub(1);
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
                                // Skip the fallback characters that follow.
                                let mut left = if uc_skip == 0 { 1 } else { uc_skip };
                                while left > 0
                                    && i < b.len()
                                    && b[i] != b'\\'
                                    && b[i] != b'{'
                                    && b[i] != b'}'
                                {
                                    i += 1;
                                    left -= 1;
                                }
                            }
                        }
                        _ => {}
                    }
                } else if c == b'\'' && i + 3 < b.len() + 1 && i + 4 <= b.len() {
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
                    i += 2;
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
    let file = std::fs::File::open(path).map_err(|e| e.to_string())?;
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
            // Only text typed into cells (inline strings); numbers and shared strings are elsewhere.
            if !xml.contains("inlineStr") {
                continue;
            }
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

/// Text of a PDF. A PDF with (almost) no text is a scan: its pages are read with OCR when it is on.
pub fn pdf_text(path: &Path, opts: &Options) -> Result<Extracted, String> {
    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
    let text = std::panic::catch_unwind(|| pdf_extract::extract_text_from_mem(&bytes))
        .map_err(|_| "the PDF could not be read".to_string())
        .and_then(|r| r.map_err(|e| pdf_error(&e.to_string())));
    let text = match text {
        Ok(t) => t,
        Err(e) if e == "encrypted" => return Err(e),
        // Fall through to OCR for PDFs the text reader does not understand.
        Err(e) if !opts.ocr => return Err(e),
        Err(_) => String::new(),
    };
    let letters = text.chars().filter(|c| c.is_alphanumeric()).count();
    if letters >= 40 || !opts.ocr {
        return Ok(Extracted { text, note: None });
    }
    match crate::search::ocr::pdf_text(path, opts.max_ocr_pages) {
        Ok(ocr) => Ok(Extracted {
            text: ocr,
            note: Some("scanned; read with OCR".into()),
        }),
        Err(e) if letters > 0 => Ok(Extracted {
            text,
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
    fn kinds_by_extension() {
        assert_eq!(kind_of(Path::new(r"C:\a\notes.TXT")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new("a.rs")), Some(Kind::Text));
        assert_eq!(kind_of(Path::new("a.docx")), Some(Kind::Office));
        assert_eq!(kind_of(Path::new("a.pdf")), Some(Kind::Pdf));
        assert_eq!(kind_of(Path::new("a.JPG")), Some(Kind::Image));
        assert_eq!(kind_of(Path::new("a.htm")), Some(Kind::Html));
        assert_eq!(kind_of(Path::new("a.exe")), None);
        assert_eq!(kind_of(Path::new("Makefile")), None);
        for k in [
            Kind::Text,
            Kind::Html,
            Kind::Rtf,
            Kind::Office,
            Kind::Pdf,
            Kind::Image,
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
}
