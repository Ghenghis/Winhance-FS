# Performance

This page will be rewritten with measured numbers (milestones A4 and B9 in
[FINAL_RELEASE_PLAN.md](FINAL_RELEASE_PLAN.md)): build time, memory, index size and search time for 1,000,000
names and 100,000 documents, each with the machine and date it was measured on.

Until then it holds no benchmark tables. The earlier version of this page listed targets and figures for a
design that was not built (Bloom filters, SIMD search, Tantivy, comparisons with other tools). None of them were
measured on this code, so they were removed. The old page is in the git history.

## What has been observed so far

These come from the README and the changelog. The machine and date are not recorded, so treat them as a rough
guide, not a benchmark.

- Reading a whole NTFS drive from its file table: about 6 seconds for 6 million files on a fast SSD, as
  Administrator.
- Name search: results while you type, typically tens of milliseconds across millions of files.
- Without Administrator rights, or on drives that are not NTFS, a drive is walked folder by folder. That can
  take minutes for a whole drive.
- The search index file on the owner's PC is 320 MB (from the release plan's list of known limits).

## What the speed depends on

These are facts about the code, not measurements. See [RUST_BACKEND.md](RUST_BACKEND.md).

- The name index keeps every name in memory. A query is a parallel scan over all names, so its time grows with
  the number of indexed items.
- The file table is read in 16 MB chunks and parsed in parallel.
- Folder walks read folders in parallel and never follow links.
- A content index update reads only new and changed files. The first build reads everything.
- OCR is the slowest step of a content index build. At most 30 scanned pages are read per PDF.
- Live updates read the change journal every 2 seconds and save the index at most once a minute.
