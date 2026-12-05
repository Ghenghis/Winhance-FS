# Fast search

This page used to describe a search design from January 2026 (Bloom filters, SIMD matching, Tantivy). That design
was not built. The search that ships is described here:

- **Using it:** [README: Search](../README.md#search--available) and
  [Search inside files](../README.md#search-inside-files--available).
- **How it works:** [RUST_BACKEND.md](RUST_BACKEND.md). Name search keeps every name in memory and scans them in
  parallel. Whole NTFS drives are read from the Master File Table. Search inside files uses the engine's own word
  index. Tantivy is not used.
- **Speed:** [PERFORMANCE.md](PERFORMANCE.md).
- **Problems:** [TROUBLESHOOTING.md](TROUBLESHOOTING.md).

The old page is in the git history.
