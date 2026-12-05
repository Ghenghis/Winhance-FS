//! Damaged-input test of the file readers (plan B3). Each reader gets valid samples changed at random (bytes
//! flipped, cut, repeated, spliced from another sample) for a time budget. A reader must answer (text or an
//! error) without panicking and within 30 seconds.
//!
//! Run: `cargo test -p nexus_core --release --lib fuzz_readers -- --ignored --nocapture`.
//! `WINHANCE_FUZZ_SECONDS` is the budget per reader (default 5); the nightly CI job gives each 600.
//! `WINHANCE_FUZZ_SEED` repeats a run. A failing input is kept in the temp folder and its path is printed.

use super::extract::{self, Kind, Options};
use std::io::Write;
use std::path::Path;
use std::time::{Duration, Instant};

struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        self.0
    }

    fn below(&mut self, n: usize) -> usize {
        if n == 0 {
            0
        } else {
            (self.next() % n as u64) as usize
        }
    }
}

fn zip_of(parts: &[(&str, &str)]) -> Vec<u8> {
    let mut z = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
    let o = zip::write::SimpleFileOptions::default();
    for (name, body) in parts {
        z.start_file(*name, o).unwrap();
        z.write_all(body.as_bytes()).unwrap();
    }
    z.finish().unwrap().into_inner()
}

fn pdf_of(text: &str) -> Vec<u8> {
    let content = format!("BT /F1 18 Tf 72 720 Td ({text}) Tj ET");
    let objects = [
        "<< /Type /Catalog /Pages 2 0 R >>".to_string(),
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>".to_string(),
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>".to_string(),
        format!("<< /Length {} >>\nstream\n{content}\nendstream", content.len()),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>".to_string(),
    ];
    let mut out = b"%PDF-1.4\n".to_vec();
    let mut offsets = Vec::new();
    for (i, o) in objects.iter().enumerate() {
        offsets.push(out.len());
        out.extend(format!("{} 0 obj\n{o}\nendobj\n", i + 1).as_bytes());
    }
    let xref = out.len();
    out.extend(format!("xref\n0 {}\n0000000000 65535 f \n", objects.len() + 1).as_bytes());
    for o in offsets {
        out.extend(format!("{o:010} 00000 n \n").as_bytes());
    }
    out.extend(
        format!(
            "trailer\n<< /Size {} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n",
            objects.len() + 1
        )
        .as_bytes(),
    );
    out
}

/// Valid samples of every format a reader takes: (file extension, kind, bytes).
fn samples() -> Vec<(&'static str, Kind, Vec<u8>)> {
    let utf16: Vec<u8> = [0xFF, 0xFE]
        .into_iter()
        .chain(
            "Żółć and a ledger\r\n"
                .encode_utf16()
                .flat_map(u16::to_le_bytes),
        )
        .collect();
    vec![
        ("txt", Kind::Text, "plain text, caf\u{e9}, \u{65e5}\u{672c}\n".repeat(20).into_bytes()),
        ("txt", Kind::Text, utf16),
        ("txt", Kind::Text, b"\xEF\xBB\xBFwith a mark \x93quoted\x94 \xe9\n".to_vec()),
        (
            "html",
            Kind::Html,
            b"<!doctype html><html><head><style>p{}</style><script>var a='<p>';</script></head><body><p>Tom &amp; Jerry &#233; &#x1F600; &nbsp;<br><!-- note --><table><tr><td>a<td>b</table></body></html>".to_vec(),
        ),
        (
            "rtf",
            Kind::Rtf,
            br"{\rtf1\ansi\ansicpg1252{\fonttbl{\f0 Arial;}}{\*\generator x;}\pard Caf\'e9 \uc1\u233 e \par {\b bold} \bin4 abcd\tab end}".to_vec(),
        ),
        (
            "docx",
            Kind::Office,
            zip_of(&[
                ("[Content_Types].xml", "<Types/>"),
                ("word/document.xml", "<w:document><w:body><w:p><w:r><w:t>the harbour ledger</w:t></w:r><w:tab/><w:br/></w:p></w:body></w:document>"),
            ]),
        ),
        (
            "xlsx",
            Kind::Office,
            zip_of(&[
                ("xl/sharedStrings.xml", "<sst><si><t>alpha</t></si><si><r><t>be</t></r><r><t>ta</t></r></si></sst>"),
                ("xl/worksheets/sheet1.xml", "<worksheet><sheetData><row><c t=\"s\"><v>0</v></c><c t=\"s\"><v>1</v></c><c><v>42</v></c><c t=\"inlineStr\"><is><t>in</t></is></c></row></sheetData></worksheet>"),
            ]),
        ),
        (
            "pptx",
            Kind::Office,
            zip_of(&[
                ("ppt/slides/slide1.xml", "<p:sld><a:p><a:r><a:t>first slide</a:t></a:r></a:p></p:sld>"),
                ("ppt/slides/slide10.xml", "<p:sld><a:p><a:r><a:t>tenth</a:t></a:r></a:p></p:sld>"),
            ]),
        ),
        (
            "odt",
            Kind::Office,
            zip_of(&[("content.xml", "<office:document-content><text:p>open <text:s/>document</text:p></office:document-content>")]),
        ),
        (
            "epub",
            Kind::Office,
            zip_of(&[
                ("mimetype", "application/epub+zip"),
                ("OEBPS/ch1.xhtml", "<html><body><p>chapter one &amp; more</p></body></html>"),
            ]),
        ),
        ("pdf", Kind::Pdf, pdf_of("The quarterly harbour ledger")),
    ]
}

fn mutate(rng: &mut Rng, base: &[u8], other: &[u8]) -> Vec<u8> {
    let mut v = base.to_vec();
    for _ in 0..=rng.below(4) {
        if v.is_empty() {
            v.extend_from_slice(&other[..other.len().min(16)]);
        }
        let at = rng.below(v.len());
        match rng.below(8) {
            0 => v[at] ^= 1 << rng.below(8),
            1 => v[at] = rng.next() as u8,
            2 => v.truncate(at),
            3 => {
                let n = rng.below(64) + 1;
                let b = rng.next() as u8;
                v.splice(at..at, std::iter::repeat_n(b, n));
            }
            4 => {
                // repeat a piece many times (deep nesting, long runs)
                let end = (at + rng.below(24) + 1).min(v.len());
                let piece = v[at..end].to_vec();
                let times = rng.below(400) + 2;
                v.splice(at..at, piece.repeat(times));
            }
            5 => {
                let from = rng.below(other.len().max(1)).min(other.len());
                let to = (from + rng.below(200)).min(other.len());
                v.splice(at..at, other[from..to].iter().copied());
            }
            6 => {
                let end = (at + rng.below(32) + 1).min(v.len());
                v.drain(at..end);
            }
            _ => {
                // a number in the file becomes a huge or negative one
                let big: &[&[u8]] = &[b"4294967295", b"-1", b"99999999999999999999", b"0"];
                let n = big[rng.below(big.len())];
                v.splice(at..at, n.iter().copied());
            }
        }
    }
    v
}

fn run(kind_name: &str, pick: impl Fn(&(&'static str, Kind, Vec<u8>)) -> bool) {
    let seconds: u64 = std::env::var("WINHANCE_FUZZ_SECONDS")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(5);
    let seed: u64 = std::env::var("WINHANCE_FUZZ_SEED")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or_else(|| {
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos() as u64)
                .unwrap_or(1)
        })
        | 1;
    let all = samples();
    let mine: Vec<_> = all.iter().filter(|s| pick(s)).collect();
    assert!(!mine.is_empty());
    let dir = tempfile::tempdir().unwrap();
    let opts = Options {
        ocr: false,
        max_ocr_pages: 0,
    };
    let mut rng = Rng(seed);
    let started = Instant::now();
    let mut runs = 0u64;
    let mut slowest = Duration::ZERO;
    while started.elapsed() < Duration::from_secs(seconds) {
        let (ext, kind, base) = mine[rng.below(mine.len())];
        let other = &all[rng.below(all.len())].2;
        let bytes = mutate(&mut rng, base, other);
        let path = dir.path().join(format!("case.{ext}"));
        std::fs::write(&path, &bytes).unwrap();
        let began = Instant::now();
        let outcome = std::panic::catch_unwind(|| extract::extract(&path, *kind, &opts).is_ok());
        let took = began.elapsed();
        slowest = slowest.max(took);
        runs += 1;
        if outcome.is_err() || took > Duration::from_secs(30) {
            let kept = keep(&path, ext);
            panic!(
                "{kind_name}: {} on a damaged .{ext} (seed {seed}, run {runs}, {took:?}); input kept at {}",
                if outcome.is_err() { "panic" } else { "too slow" },
                kept.display()
            );
        }
    }
    println!("{kind_name}: {runs} damaged inputs, slowest {slowest:?}, seed {seed}");
}

fn keep(path: &Path, ext: &str) -> std::path::PathBuf {
    let kept = std::env::temp_dir().join(format!("winhance-fuzz-failure.{ext}"));
    let _ = std::fs::copy(path, &kept);
    kept
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_text() {
    run("text", |s| s.1 == Kind::Text);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_html() {
    run("html", |s| s.1 == Kind::Html);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_rtf() {
    run("rtf", |s| s.1 == Kind::Rtf);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_office() {
    run("office", |s| s.1 == Kind::Office);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_pdf() {
    run("pdf", |s| s.1 == Kind::Pdf);
}
