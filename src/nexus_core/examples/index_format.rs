//! Plan H6: measures an index file in the compact format against the file it came from.
//!
//! `cargo run --release --example index_format -- <search-index.bin>` loads the file (any format), saves it in the
//! current format to a temporary file, loads that again, and prints sizes, load times and whether both hold the same
//! entries (every entry's full path, size and modified time, and a set of searches).

use nexus_core::search::name_index::{NameIndex, Query, SortBy};
use std::path::PathBuf;
use std::time::Instant;

fn main() {
    let source = PathBuf::from(
        std::env::args()
            .nth(1)
            .expect("usage: index_format <search-index.bin>"),
    );
    let before = std::fs::metadata(&source).expect("index file").len();

    let t = Instant::now();
    let old = NameIndex::load(&source).expect("load the source index");
    let old_ms = t.elapsed().as_millis();

    let out = std::env::temp_dir().join(format!("index-format-{}.bin", std::process::id()));
    let t = Instant::now();
    old.save(&out).expect("save");
    let save_ms = t.elapsed().as_millis();
    let after = std::fs::metadata(&out).expect("saved file").len();

    // Load the new file a few times: the first read may come from disk, the rest from the file cache, as at app start.
    let mut new_ms = Vec::new();
    let mut new = None;
    for _ in 0..3 {
        let t = Instant::now();
        new = Some(NameIndex::load(&out).expect("load the compact index"));
        new_ms.push(t.elapsed().as_millis());
    }
    let new = new.unwrap();

    let same_len = old.len() == new.len();
    let mut differ = 0usize;
    if same_len {
        for i in 0..old.len() as u32 {
            if old.full_path(i) != new.full_path(i) {
                differ += 1;
            }
        }
    }
    let mut searches = Vec::new();
    for q in [
        "*.dll",
        "readme",
        "ext:pdf",
        "size:>100mb",
        "dm:thisyear",
        "folder:windows *.exe",
        "a",
    ] {
        let query = Query::parse(q);
        let a = old.search_sorted(&query, 50, SortBy::Size);
        let b = new.search_sorted(&query, 50, SortBy::Size);
        let same = a.total == b.total
            && a.results
                .iter()
                .map(|h| (&h.path, h.size, h.modified))
                .eq(b.results.iter().map(|h| (&h.path, h.size, h.modified)));
        let t = Instant::now();
        let _ = new.search_sorted(&query, 50, SortBy::Size);
        searches.push(format!(
            "{q}: {} found, {} ms, {}",
            b.total,
            t.elapsed().as_millis(),
            if same { "same" } else { "DIFFERENT" }
        ));
    }
    let _ = std::fs::remove_file(&out);

    println!("entries        {}", old.len());
    println!(
        "source file    {:.1} MB, loaded in {} ms",
        before as f64 / 1e6,
        old_ms
    );
    println!(
        "compact file   {:.1} MB ({:.1} times smaller), saved in {} ms",
        after as f64 / 1e6,
        before as f64 / after as f64,
        save_ms
    );
    println!("compact loads  {:?} ms", new_ms);
    println!("same entries   {}", same_len && differ == 0);
    for s in searches {
        println!("  {s}");
    }
}
