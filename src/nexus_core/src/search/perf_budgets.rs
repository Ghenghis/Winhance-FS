//! Plan E6: performance budgets, checked in CI on every PR.
//!
//! - name search: under 50 ms on 1,000,000 names;
//! - search inside files: under 300 ms on 100,000 documents, for words and for "exact phrases". A phrase is checked
//!   with the word positions in the index (format 5); before them, every file that had all its words was read again
//!   (1.2 to 2.3 s here).
//!
//! Each search is the median of 7 warm runs. The data is made here (a deterministic generator): the name index is a
//! pretend drive held in memory, the documents are small text files written to a temporary folder and indexed with
//! the same build the app uses (phrase searches read them back, as in the app).
//!
//! CI machines are slower than a desktop and shared, so the limit checked is the budget times
//! `NEXUS_PERF_FACTOR` (default 1; the CI step sets 2: a 4-core shared runner is about half as fast as the 6-core
//! desktop the budgets were measured on). There the name searches take 5-15 ms and the inside-files word searches
//! 10-60 ms (tests/perf/results), so a search that became about ten times slower fails the build, while the noise
//! of a shared runner does not.
//!
//! Compiled only with the `perf-budgets` feature, so `cargo test` stays quick. Run the name budget first: writing
//! and deleting 100,000 files keeps the indexer and antivirus of the machine busy for a while after.
//! `cargo test --release --manifest-path src/Cargo.toml -p nexus_core --features perf-budgets --lib perf_budget_1`
//! `cargo test --release --manifest-path src/Cargo.toml -p nexus_core --features perf-budgets --lib perf_budget_2`

use super::content::{BuildControl, BuildOptions, ContentIndex, ContentQuery};
use super::name_index::{NameIndex, Query, SortBy};
use rayon::prelude::*;
use std::time::Instant;

const NAME_BUDGET_MS: f64 = 50.0;
const CONTENT_BUDGET_MS: f64 = 300.0;
const NAMES: usize = 1_000_000;
const DOCUMENTS: usize = 100_000;
const RUNS: usize = 7;

const WORDS: &[&str] = &[
    "invoice", "receipt", "contract", "budget", "meeting", "holiday", "report", "summary",
    "pelican", "quartz", "harbour", "lantern", "meadow", "orchard", "granite", "velvet", "cobalt",
    "saffron", "tundra", "zephyr", "maple", "cedar", "willow", "ember", "falcon", "glacier",
    "horizon", "island", "jasmine", "kestrel", "lagoon", "marble", "nectar", "opal", "prairie",
    "quiver", "raven", "sierra", "timber", "umber", "violet", "walnut", "yarrow", "zenith",
    "anchor", "beacon", "canyon", "delta", "estuary", "fjord", "grove", "hollow", "inlet",
    "juniper", "knoll", "ledge", "mesa",
];
const EXTENSIONS: &[&str] = &[
    "jpg", "png", "pdf", "txt", "dll", "exe", "mp3", "mp4", "zip", "json", "xml", "log", "cs",
    "py", "js",
];

/// A small deterministic generator (xorshift64*), so every run searches the same data.
struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        self.0.wrapping_mul(0x2545_F491_4F6C_DD1D)
    }

    fn word(&mut self) -> &'static str {
        WORDS[(self.next() % WORDS.len() as u64) as usize]
    }
}

fn factor() -> f64 {
    std::env::var("NEXUS_PERF_FACTOR")
        .ok()
        .and_then(|v| v.parse::<f64>().ok())
        .filter(|f| *f >= 1.0)
        .unwrap_or(1.0)
}

/// Median of [`RUNS`] runs (after one warm-up run) in milliseconds, and what the last run returned.
fn median_ms<T>(mut run: impl FnMut() -> T) -> (f64, T) {
    let mut last = run();
    let mut times = Vec::with_capacity(RUNS);
    for _ in 0..RUNS {
        let t = Instant::now();
        last = run();
        times.push(t.elapsed().as_secs_f64() * 1000.0);
    }
    times.sort_by(|a, b| a.partial_cmp(b).unwrap());
    (times[RUNS / 2], last)
}

#[test]
fn perf_budget_1_name_search_under_50_ms_on_1m_names() {
    let mut rng = Rng(0x2026_1206);
    let names: Vec<String> = (0..NAMES)
        .map(|i| {
            format!(
                "{}_{}_{:07}.{}",
                rng.word(),
                rng.word(),
                i,
                EXTENSIONS[i % EXTENSIONS.len()]
            )
        })
        .collect();
    let started = Instant::now();
    let index = NameIndex::synthetic(&names, 1000);
    drop(names);
    assert!(
        index.len() > NAMES,
        "the index holds {} entries",
        index.len()
    );
    println!(
        "name index: {} entries made in {:.1} s",
        index.len(),
        started.elapsed().as_secs_f64()
    );

    let limit = NAME_BUDGET_MS * factor();
    let mut over = Vec::new();
    for text in [
        "pelican",
        "quartz_harbour",
        "ext:pdf lantern",
        "*.mp4",
        "doc_04",
        "zzzz-no-match",
        "0123456",
    ] {
        let query = Query::parse(text);
        let (ms, (outcome, _)) =
            median_ms(|| index.search_ranked(&query, 200, SortBy::Relevance, true));
        println!(
            "name search {text:?}: {ms:.1} ms, {} found (limit {limit:.0} ms)",
            outcome.total
        );
        if ms > limit {
            over.push(format!("{text:?} took {ms:.1} ms"));
        }
    }
    assert!(
        over.is_empty(),
        "name search over its budget of {NAME_BUDGET_MS} ms x {}: {}",
        factor(),
        over.join(", ")
    );
}

#[test]
fn perf_budget_2_content_search_under_300_ms_on_100k_documents() {
    let dir = tempfile::tempdir().unwrap();
    let docs = dir.path().join("docs");
    // 100 folders of 1,000 small text files (40 to 160 words each, about 50 MB in all).
    let started = Instant::now();
    (0..DOCUMENTS / 1000).into_par_iter().for_each(|box_| {
        let folder = docs.join(format!("box{box_:03}"));
        std::fs::create_dir_all(&folder).unwrap();
        let mut rng = Rng(0x5EED_0000 + box_ as u64 + 1);
        for n in 0..1000 {
            let i = box_ * 1000 + n;
            let count = 40 + (rng.next() % 121) as usize;
            let mut text = String::with_capacity(count * 8 + 16);
            for _ in 0..count {
                text.push_str(rng.word());
                text.push(' ');
            }
            text.push_str(&format!("doc{i:06}"));
            std::fs::write(folder.join(format!("doc_{i:06}.txt")), text).unwrap();
        }
    });
    println!(
        "documents: {DOCUMENTS} written in {:.1} s",
        started.elapsed().as_secs_f64()
    );

    let started = Instant::now();
    let (index, report) = ContentIndex::build(
        None,
        &BuildOptions {
            folders: vec![docs.to_string_lossy().into_owned()],
            ocr: false,
            ocr_language: None,
        },
        &BuildControl::default(),
    )
    .unwrap();
    assert_eq!(index.doc_count(), DOCUMENTS, "{report:?}");
    println!(
        "content index: {} documents built in {:.1} s",
        index.doc_count(),
        started.elapsed().as_secs_f64()
    );
    print_sizes(&index, dir.path());

    let mut over = Vec::new();
    for text in [
        "pelican",
        "invoice receipt",
        "\"granite velvet\"",
        "doc012345",
        "lant",
        "zzzz-no-match",
    ] {
        let query = ContentQuery {
            query: text.to_string(),
            limit: 50,
            ..Default::default()
        };
        let limit = CONTENT_BUDGET_MS * factor();
        let (ms, answer) = median_ms(|| index.search(&query));
        println!(
            "inside-files search {text}: {ms:.1} ms, {} found (limit {limit:.0} ms)",
            answer.total
        );
        if ms > limit {
            over.push(format!("{text} took {ms:.1} ms"));
        }
    }
    assert!(
        over.is_empty(),
        "search inside files over its budget of {CONTENT_BUDGET_MS} ms x {}: {}",
        factor(),
        over.join(", ")
    );
}

/// The saved index with word positions and without (format 4, as saved before them), and the word lists in memory.
fn print_sizes(index: &ContentIndex, dir: &std::path::Path) {
    let (now, before) = (
        dir.join("content-index.bin"),
        dir.join("content-index-v4.bin"),
    );
    index.save(&now).unwrap();
    index
        .save_as(&before, super::content::VERSION_PACKED)
        .unwrap();
    let (now, before) = (
        std::fs::metadata(&now).unwrap().len(),
        std::fs::metadata(&before).unwrap().len(),
    );
    println!(
        "content index file: {now} bytes with word positions, {before} without (x{:.2}); word lists in memory: {} bytes",
        now as f64 / before as f64,
        index.postings_bytes()
    );
}

/// Index size and phrase speed on real files: `NEXUS_PERF_CORPUS` lists folders separated by `;`. Not a budget.
#[test]
#[ignore]
fn perf_index_size_of_a_real_corpus() {
    let Ok(folders) = std::env::var("NEXUS_PERF_CORPUS") else {
        return;
    };
    let started = Instant::now();
    let (index, report) = ContentIndex::build(
        None,
        &BuildOptions {
            folders: folders.split(';').map(str::to_owned).collect(),
            ocr: false,
            ocr_language: None,
        },
        &BuildControl::default(),
    )
    .unwrap();
    println!(
        "corpus: {} documents, {} words, built in {:.1} s",
        index.doc_count(),
        report.words,
        started.elapsed().as_secs_f64()
    );
    let dir = tempfile::tempdir().unwrap();
    print_sizes(&index, dir.path());
    for text in std::env::var("NEXUS_PERF_QUERIES")
        .unwrap_or_else(|_| "\"the result\";\"error handling\";\"for example\";result".into())
        .split(';')
    {
        let query = ContentQuery {
            query: text.to_string(),
            limit: 50,
            ..Default::default()
        };
        let (ms, answer) = median_ms(|| index.search(&query));
        println!("search {text}: {ms:.1} ms, {} found", answer.total);
    }
}
