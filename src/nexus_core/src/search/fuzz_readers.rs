//! Damaged-input test of the file readers (plan B3). Each reader gets valid samples changed at random (bytes
//! flipped, cut, repeated, spliced from another sample) for a time budget. A reader must answer (text or an
//! error) without panicking, within 30 seconds and using at most 1 GB of memory (counted per thread by the test
//! build's allocator). The saved search index (format 3) gets the same treatment, most cases with a checksum
//! made to match so that its columns are really read.
//!
//! Run: `cargo test -p nexus_core --release --lib fuzz_readers -- --ignored --nocapture`.
//! `WINHANCE_FUZZ_SECONDS` is the budget per reader (default 5); the nightly CI job gives each 600.
//! `WINHANCE_FUZZ_SEED` repeats a run. A failing input is kept in the temp folder and its path is printed.

use super::extract::{self, Kind, Options};
use super::mail::tests as mail_tests;
use super::media::tests as media_tests;
use super::name_index::{BuildControl, NameIndex};
use super::ole::tests as ole_tests;
use std::io::Write;
use std::path::Path;
use std::time::{Duration, Instant};

/// Most memory one damaged input may take.
const MEMORY_LIMIT: usize = 1 << 30;

/// Counts the memory each thread holds, so a reader's peak can be measured while other tests run.
mod meter {
    use std::alloc::{GlobalAlloc, Layout, System};
    use std::cell::Cell;

    thread_local! {
        static LIVE: Cell<isize> = const { Cell::new(0) };
        static PEAK: Cell<isize> = const { Cell::new(0) };
    }

    fn add(n: isize) {
        let _ = LIVE.try_with(|live| {
            let now = live.get() + n;
            live.set(now);
            let _ = PEAK.try_with(|peak| {
                if now > peak.get() {
                    peak.set(now);
                }
            });
        });
    }

    struct Counting;

    unsafe impl GlobalAlloc for Counting {
        unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
            let p = unsafe { System.alloc(layout) };
            if !p.is_null() {
                add(layout.size() as isize);
            }
            p
        }

        unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
            let p = unsafe { System.alloc_zeroed(layout) };
            if !p.is_null() {
                add(layout.size() as isize);
            }
            p
        }

        unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
            unsafe { System.dealloc(ptr, layout) };
            add(-(layout.size() as isize));
        }

        unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
            let p = unsafe { System.realloc(ptr, layout, new_size) };
            if !p.is_null() {
                add(new_size as isize - layout.size() as isize);
            }
            p
        }
    }

    #[global_allocator]
    static COUNTING: Counting = Counting;

    /// Runs `f` and returns the most memory this thread held above what it held before.
    pub fn measure<T>(f: impl FnOnce() -> T) -> (T, usize) {
        let start = LIVE.with(Cell::get);
        PEAK.with(|p| p.set(start));
        let out = f();
        let peak = PEAK.with(Cell::get);
        (out, (peak - start).max(0) as usize)
    }
}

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
        // Plan D2: old Office, mail, archives, photo details and music tags.
        ("doc", Kind::Office, ole_tests::word_doc(&[("Harbour ledger\r", true), ("caf\u{e9} \u{13}LINK x\u{14}shown\u{15}\r", false)])),
        ("xls", Kind::Office, ole_tests::excel_xls("Sheet1", &["Zephyr", "caf\u{e9}"], "splitacross")),
        ("ppt", Kind::Office, ole_tests::powerpoint_ppt("Pelican", "notes")),
        ("msg", Kind::Mail, ole_tests::outlook_msg("Engine plans", "Review the gears")),
        ("eml", Kind::Mail, mail_tests::SAMPLE.as_bytes().to_vec()),
        ("zip", Kind::Archive, zip_of(&[("photos/2021/beach.jpg", "x"), ("notes.txt", "y")])),
        ("jpg", Kind::Image, media_tests::jpeg_with_exif()),
        ("tif", Kind::Image, media_tests::exif_block()),
        ("mp3", Kind::Media, media_tests::mp3_with_id3()),
        ("m4a", Kind::Media, media_tests::m4a_with_tags()),
        ("flac", Kind::Media, media_tests::flac_with_comments()),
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

/// Seconds per reader and the seed, from `WINHANCE_FUZZ_SECONDS` and `WINHANCE_FUZZ_SEED`.
fn settings() -> (u64, u64) {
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
    (seconds, seed)
}

fn run(kind_name: &str, pick: impl Fn(&(&'static str, Kind, Vec<u8>)) -> bool) {
    let (seconds, seed) = settings();
    let all = samples();
    let mine: Vec<_> = all.iter().filter(|s| pick(s)).collect();
    assert!(!mine.is_empty());
    let dir = tempfile::tempdir().unwrap();
    let opts = Options {
        ocr: false,
        max_ocr_pages: 0,
        ocr_language: None,
    };
    let mut rng = Rng(seed);
    let started = Instant::now();
    let mut runs = 0u64;
    let mut slowest = Duration::ZERO;
    let mut most = 0usize;
    while started.elapsed() < Duration::from_secs(seconds) {
        let (ext, kind, base) = mine[rng.below(mine.len())];
        let other = &all[rng.below(all.len())].2;
        let bytes = mutate(&mut rng, base, other);
        let path = dir.path().join(format!("case.{ext}"));
        std::fs::write(&path, &bytes).unwrap();
        let began = Instant::now();
        let (outcome, used) = meter::measure(|| {
            std::panic::catch_unwind(|| extract::extract(&path, *kind, &opts).is_ok())
        });
        let took = began.elapsed();
        slowest = slowest.max(took);
        most = most.max(used);
        runs += 1;
        check(
            kind_name,
            &path,
            ext,
            outcome.is_err(),
            took,
            used,
            seed,
            runs,
        );
    }
    println!(
        "{kind_name}: {runs} damaged inputs, slowest {slowest:?}, most memory {} KB, seed {seed}",
        most / 1024
    );
}

/// Fails the test, keeping the input, when a case panicked, took over 30 seconds or used over 1 GB.
#[allow(clippy::too_many_arguments)]
fn check(
    kind_name: &str,
    path: &Path,
    ext: &str,
    panicked: bool,
    took: Duration,
    used: usize,
    seed: u64,
    runs: u64,
) {
    let problem = if panicked {
        "panic"
    } else if took > Duration::from_secs(30) {
        "too slow"
    } else if used > MEMORY_LIMIT {
        "over 1 GB of memory"
    } else {
        return;
    };
    let kept = keep(path, ext);
    panic!(
        "{kind_name}: {problem} on a damaged .{ext} (seed {seed}, run {runs}, {took:?}, {} MB); input kept at {}",
        used >> 20,
        kept.display()
    );
}

/// A saved search index (format 3) of a small folder tree, as bytes.
fn index_sample(dir: &Path) -> Vec<u8> {
    let tree = dir.join("tree");
    for d in 0..12 {
        let sub = tree.join(format!("folder {d} \u{17c}\u{f3}\u{142}\u{107}"));
        std::fs::create_dir_all(&sub).unwrap();
        for f in 0..20usize {
            let ext = ["txt", "jpg", "mp4", "docx", "zip"][f % 5];
            std::fs::write(
                sub.join(format!("file-{f} \u{65e5}.{ext}")),
                vec![b'x'; f * 37],
            )
            .unwrap();
        }
    }
    let index = NameIndex::build(
        &[tree.to_string_lossy().into_owned()],
        &BuildControl::default(),
    )
    .unwrap();
    let file = dir.join("index.bin");
    index.save(&file).unwrap();
    let bytes = std::fs::read(&file).unwrap();
    assert_eq!(&bytes[..8], b"WFSIDX03");
    bytes
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_index() {
    let (seconds, seed) = settings();
    let dir = tempfile::tempdir().unwrap();
    let good = index_sample(dir.path());
    let (body, footer) = good.split_at(good.len() - 16);
    assert_eq!(&footer[..8], b"WFSEND02");
    // One worker, so all of a load's memory is counted on the thread that measures it.
    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(1)
        .build()
        .unwrap();
    let path = dir.path().join("case.bin");
    let mut rng = Rng(seed);
    let started = Instant::now();
    let (mut runs, mut loaded, mut most) = (0u64, 0u64, 0usize);
    let mut slowest = Duration::ZERO;
    while started.elapsed() < Duration::from_secs(seconds) {
        let mut bytes = mutate(&mut rng, body, body);
        match rng.below(5) {
            0 => bytes.extend_from_slice(footer), // the old checksum: refused before the columns are unpacked
            1 => {} // no checksum (a file edited by hand): read, so the columns must hold up alone
            _ => {
                let sum = xxhash_rust::xxh3::xxh3_64(&bytes);
                bytes.extend_from_slice(b"WFSEND02");
                bytes.extend_from_slice(&sum.to_le_bytes());
            }
        }
        std::fs::write(&path, &bytes).unwrap();
        let began = Instant::now();
        let (outcome, used) = pool.install(|| {
            meter::measure(|| std::panic::catch_unwind(|| NameIndex::load(&path).is_ok()))
        });
        let took = began.elapsed();
        slowest = slowest.max(took);
        most = most.max(used);
        runs += 1;
        loaded += u64::from(outcome.as_ref().is_ok_and(|ok| *ok));
        check(
            "index",
            &path,
            "bin",
            outcome.is_err(),
            took,
            used,
            seed,
            runs,
        );
    }
    println!(
        "index: {runs} damaged inputs ({loaded} still loaded), slowest {slowest:?}, most memory {} KB, seed {seed}",
        most / 1024
    );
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

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_mail() {
    run("mail", |s| s.1 == Kind::Mail);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_archive() {
    run("archive", |s| s.1 == Kind::Archive);
}

#[test]
#[ignore = "time-boxed; run by the nightly job or by hand"]
fn fuzz_readers_media() {
    run("media", |s| s.1 == Kind::Media || s.1 == Kind::Image);
}
