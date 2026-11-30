# Winhance-FS roadmap (from 2026-11-29)

Based on the end-to-end review in `docs/REVIEW-2026-11-29-v1.6.0.md`. Each release ships when its tests pass
locally and in CI (`ci.yml`, `audit.yml`) and the release workflow's MCP smoke test passes on the built exe.
A signed tag is never moved: changed bytes get a new version.

This replaces the earlier phase plan from the alpha (see `git show 9e49315f:docs/ROADMAP.md`), which no longer
matched what ships.

## Where users hit gaps today

| Area | Gap | Release |
|------|-----|---------|
| File Browser | ~~No Quick Access, no Forward button, columns not sortable, no quick filter, no hidden-files toggle, no preview~~ | done in 1.7 |
| File Browser | ~~No tabs, no breadcrumbs; long copies have no progress, cancel or conflict choice; no undo for copy / move / delete; delete runs on the UI thread~~ | done in 1.8 |
| Search | ~~Only inside the app~~: global quick-search hotkey | done in 1.8 |
| Search | ~~Index is rebuilt by hand; changes after the build are not seen~~: live updates for whole NTFS drives (folders are still rebuilt by hand) | done in 1.9 |
| Search | No content search (names only); text in images is not searchable | 2.0 (full-text + OCR) |
| Space | ~~No treemap / space map from the index~~ | done in 1.9 |
| Space | ~~Duplicates are found per folder; no whole-drive duplicate search from the index~~ (the hasher already streamed) | done in 1.9 |
| Space | ~~No cleanup suggestions (old installers, caches, large untouched files)~~ | done in 1.9 |
| Search | ~~No saved searches~~ | done in 1.9 |
| Search | Folders and non-NTFS drives are not live (no change journal there) | later: a folder watcher |
| Forensics | Deleted files still in the MFT are not listed (raw reader discards not-in-use records) | 2.0 (list and recover to another drive) |
| Tools | Folder compare and one-way sync have services but no UI; mirror deletes permanently; bidirectional sync is not real | 2.1 |
| Tools | Watch folders: rename loop, permanent delete, runs scripts from imported JSON | 2.1 (fix before any UI) |
| Accessibility | Icon buttons lack names; hard-coded colours ignore the theme | 1.7 |
| Distribution | Exe is not Authenticode-signed (needs a certificate); updates from 1.5.0 use the old unverified updater | when a certificate is available |
| Code health | Dead code: legacy `ffi/mod.rs` exports, `indexer/`, `watcher/`, Python `nexus_mcp`, Playwright suite, stub ViewModels, `src/Winhance.Infrastructure/Tests` | 1.7 |

## 1.6.0: safety, pipeline, search filters (this release)

- Part A: data-loss and security fixes (".." row, zip-slip, verified updates, durable undo, PowerShell quoting,
  relocation checks, cross-drive folder moves, junction loops, MCP index narrowing, vulnerable packages).
- Part B: CI runs the C# tests and a NuGet + RustSec audit; versions are derived instead of pinned.
- Search: `size:`, `dm:`, `regex:` filters; folder totals; MCP `folder_sizes`; cancel race fixed.

## 1.7.0: a browser people can live in (released)

Forward history, click-to-sort columns, pane filter, hidden-items toggle, folder sizes from the index, Quick Access
with pinned folders, preview pane, accessible names.

## 1.8.0: the daily-use set (released)

Ordered by how often people use them (decided 2026-11-29: daily-use features before the live index).

1. Tabs in each pane (Ctrl+T / Ctrl+W / Ctrl+Tab / Ctrl+Shift+T, middle-click), restored at start-up.
2. Clickable path bar: each folder opens on click, its arrow lists subfolders, Ctrl+L / Alt+D / F4 to type.
3. Quick search from any app with a global hotkey (Ctrl+Alt+Space, or the first free fallback).
4. Copy / move queue: progress, speed, time left, pause, cancel, and Replace / Keep both / Skip on name
   conflicts (a replaced file goes to the Recycle Bin). New engine `FileTransferService`; the old
   `OperationQueueService` is not used by the browser.
5. Undo for everything in the browser (Ctrl+Z): copy, move, paste, rename, new folder, delete (restored from the
   Recycle Bin). Undo never deletes permanently and keeps anything changed since.

## 1.9.0: live index and space (released)

Built in the order of how often people use them (decided 2026-11-30): the context menu extras and saved searches
first, then cleanup suggestions, whole-drive duplicates, the space map, and the live index last.

1. USN journal live updates for whole NTFS drives: FRN column, tombstones, `RwLock`, index format v2 storing the
   last USN per volume; resume on start; the app reloads when the MCP server saves a newer index.
2. Space map (treemap) of a drive or folder from the index, with Recycle Bin actions.
3. Whole-drive duplicates from the index: group by size, hash only candidates, streaming hasher.
4. Cleanup suggestions with a preview: old installers in Downloads, temp and cache folders, large files untouched
   for a year. Everything goes to the Recycle Bin.
5. Saved searches pinned in Quick Access.
6. Context menu: Copy path, Open terminal here, Open in VS Code.

## 2.0.0: find anything, get it back (decided 2026-11-30: daily-use features first)

1. Deleted files still in the MFT: list them (Forensics tab + read-only MCP tool) with an honest verdict
   (recoverable / partly overwritten / overwritten) and recover to a different drive (never to the same volume).
2. "What changed" activity feed from the live journal: files created, renamed or deleted today across all live
   drives, with one click to open or reveal them.
3. Command palette (Ctrl+K): every browser action reachable by typing. Done: also tabs, Forensics sections,
   Quick Access folders, typed paths and a search fallback.
4. Content search: opt-in per folder, plus on-device Windows OCR for screenshots, photos and scanned PDFs; an MCP
   tool for it. Done with an own pure-Rust index instead of Tantivy (Tantivy's C code breaks the x86 and ARM64
   builds); `search_file_contents` is the MCP tool.

## 2.1.0: an assistant that proposes, you approve

1. MCP tools that only propose changes (move / rename / delete to the Recycle Bin); the app shows the plan as a
   preview, applies it with one click, and every step goes through the existing undo history.
2. Watch-folder rules after the safety fixes (no rename loop, Recycle Bin, never run scripts from imported
   files); rules can be proposed by the assistant and approved in the same preview.
3. Folder compare UI (`CompareService`; bounded memory for text diffs) and one-way sync with a preview of every
   change; deletions go to the Recycle Bin.

## 2.2.0: understand and protect

1. Natural-language search on the PC: the query is turned into filters (type, date, folder) plus a meaning-based
   match over file text from a small local model (ONNX); nothing leaves the machine.
2. Ransomware tripwire: the live journal plus the content (entropy) check alert when files are mass-renamed or
   rewritten into encrypted-looking data, and link straight to Previous Versions.

## Any release

- Signed binaries when a code-signing certificate is available (stops SmartScreen warnings).

## How each release is validated

1. `cargo fmt --check`, `cargo clippy -D warnings`, `cargo test` (src).
2. `dotnet build -c Release` with 0 warnings; `dotnet test tests/Winhance.Tests`.
3. `python tests/e2e/mcp_smoke.py` against the built MCP exe (CI runs it on the release build).
4. `ruff`, `black --check`, `pytest -m "not slow"` for the Python tools.
5. Desktop UI sweep (`tests/e2e/e2e.py`) on a machine nobody is using, before the tag.
6. After the release workflow: download the published assets, check them against their `.sha256` files and run
   the MCP exe's `--version`.
