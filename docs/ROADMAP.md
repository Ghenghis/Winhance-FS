# Winhance-FS roadmap (from 2026-11-29)

Based on the end-to-end review in `docs/REVIEW-2026-11-29-v1.6.0.md`. Each release ships when its tests pass
locally and in CI (`ci.yml`, `audit.yml`) and the release workflow's MCP smoke test passes on the built exe.
A signed tag is never moved: changed bytes get a new version.

This replaces the earlier phase plan from the alpha (see `git show 9e49315f:docs/ROADMAP.md`), which no longer
matched what ships.

## Where users hit gaps today

| Area | Gap | Release |
|------|-----|---------|
| File Browser | No tabs, no Quick Access / favorites, no breadcrumbs, no Forward button, columns not sortable, no quick filter, no hidden-files toggle | 1.7 |
| File Browser | No preview pane (backend `PreviewService` already renders image, text, code and hex) | 1.7 |
| File Browser | Delete, rename and new folder run on the UI thread; errors show only in the status bar | 1.7 |
| File Browser | Long copies have no progress, cancel or conflict dialog | 1.8 |
| Search | Index is rebuilt by hand; changes after the build are not seen (USN journal not used) | 1.8 |
| Search | No content search (names only) | 2.0 (optional) |
| Space | Folder sizes exist in the engine and MCP (1.6) but the app has no folder-size view or treemap from the index | 1.7 |
| Space | Duplicates are found per folder; no whole-drive duplicate search from the index; the hasher reads whole files into memory | 1.8 |
| Forensics | Deleted files still in the MFT are not listed (raw reader discards not-in-use records) | 1.8 (list), 1.9 (recover to another drive) |
| Tools | Folder compare and one-way sync have services but no UI; mirror deletes permanently; bidirectional sync is not real | 1.9 |
| Tools | Watch folders: rename loop, permanent delete, runs scripts from imported JSON | 1.9 (fix before any UI) |
| Accessibility | Icon buttons lack names; hard-coded colours ignore the theme | 1.7 |
| Distribution | Exe is not Authenticode-signed (needs a certificate); updates from 1.5.0 use the old unverified updater | when a certificate is available |
| Code health | Dead code: legacy `ffi/mod.rs` exports, `indexer/`, `watcher/`, Python `nexus_mcp`, Playwright suite, stub ViewModels, `src/Winhance.Infrastructure/Tests` | 1.7 |

## 1.6.0: safety, pipeline, search filters (this release)

- Part A: data-loss and security fixes (".." row, zip-slip, verified updates, durable undo, PowerShell quoting,
  relocation checks, cross-drive folder moves, junction loops, MCP index narrowing, vulnerable packages).
- Part B: CI runs the C# tests and a NuGet + RustSec audit; versions are derived instead of pinned.
- Search: `size:`, `dm:`, `regex:` filters; folder totals; MCP `folder_sizes`; cancel race fixed.

## 1.7.0: a browser people can live in

1. Tabs (Ctrl+T / Ctrl+W / Ctrl+Tab) using `TabService` (fix reopen order and session-load history first).
2. Quick Access sidebar: favorites (`FavoritesService`, one store) and recent / frequent locations.
3. Breadcrumb address bar with typed-path fallback; Back / Forward / Up.
4. Sortable columns, quick filter box, hidden-files toggle (fix the secondary-sort bug in `SortingService`).
5. Preview pane (images, text, code, hex) from `PreviewService`.
6. Folder-size view in the Space tab from the index (`GetFolderSizesAsync`), with drill-down.
7. File operations off the UI thread with a busy indicator and visible error messages.
8. Accessibility names on icon buttons; theme brushes instead of hard-coded colours.
9. Remove the dead code listed above.

## 1.8.0: live index, deleted files, big copies

1. USN journal live updates for whole NTFS drives: FRN column, tombstones, `RwLock`, index format v2 storing the
   last USN per volume; resume on start; the app reloads when the MCP server saves a newer index.
2. Deleted files still in the MFT: list them (app Forensics tab + read-only MCP tool), with names, original
   folder, size and deletion likelihood.
3. Whole-drive duplicates from the index: group by size, hash only candidates, streaming hasher.
4. Copy / move queue with progress, cancel, pause and a conflict dialog (`OperationQueueService` fixes).

## 1.9.0: compare, sync, automate

1. Folder compare UI (`CompareService`; bounded memory for text diffs).
2. One-way sync / mirror with a preview of every change; deletions go to the Recycle Bin.
3. Watch folders after the safety fixes (no rename loop, Recycle Bin, never run scripts from imported files).
4. Recover deleted files from the MFT to a different drive (never to the same volume).

## 2.0.0: optional content search

- Tantivy full-text index behind the `fulltext` feature, opt-in per folder, with an MCP tool.
- Signed binaries if a code-signing certificate is available.

## How each release is validated

1. `cargo fmt --check`, `cargo clippy -D warnings`, `cargo test` (src).
2. `dotnet build -c Release` with 0 warnings; `dotnet test tests/Winhance.Tests`.
3. `python tests/e2e/mcp_smoke.py` against the built MCP exe (CI runs it on the release build).
4. `ruff`, `black --check`, `pytest -m "not slow"` for the Python tools.
5. Desktop UI sweep (`tests/e2e/e2e.py`) on a machine nobody is using, before the tag.
6. After the release workflow: download the published assets, check them against their `.sha256` files and run
   the MCP exe's `--version`.
