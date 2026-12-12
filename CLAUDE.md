# Claude Code Rules for Winhance-FS

## PROJECT STATUS (2026-12-12, v2.3.0 published)

- **2.3.0 is released** (tag `v2.3.0` at `005d863e`, from `main`, 2026-12-12): the Automatic page (Z17: every
  automatic feature with its last result, a switch and one pause), health watch (Z16) and self-maintenance (Z15).
  UI check `e2e.py v23`. 2.3.0 is the last release of the plan's release map; the open Phase D and H items in
  `docs/FINAL_RELEASE_PLAN.md` have no release assigned.
- **2.2.0 is released** (tag `v2.2.0` at `5c31d7ff`, from `main`, 2026-12-11): automatic features Z10-Z14 (Memory
  Autopilot, Foreground boost, Startup watch, ransomware tripwire, weekly report). UI check `e2e.py v22`. Next: 2.3.0
  per `docs/FINAL_RELEASE_PLAN.md` (Z15-Z17, plus the Phase D and H items moved out of 2.1).
- **2.1.1 is released** (tag `v2.1.1` at `3255c457`, from `release/2.1.x`, 2026-12-11): only the closing fix (2.1.0
  left the run mark on every exit, so each start said "closed unexpectedly").

- **2.1.0 is released** (tag `v2.1.0` at `666d5ea8`, from `main`, 2026-12-10): automatic features Z5-Z9 (Space watch,
  Duplicate watch, offline drive catalogs, deleted-file safety net, Downloads tidy) and colour schemes. UI check
  `e2e.py v21`. Next: 2.2.0 per `docs/FINAL_RELEASE_PLAN.md` (rest of Phase G, Phase E, full sweeps; plus the Phase D
  and H items moved out of 2.1).
- **2.0.4 is released** (tag `v2.0.4` at `fc6eced2`, from `release/2.0.x`, 2026-12-10): MCP server System.Text.Json
  security update and the second review batch for 2.0.3. UI sweeps wake a display in power saving first
  (`tests/e2e/display.ps1`); a window opened while the display is off is captured white.
- **2.0.3 is released** (tag `v2.0.3` at `6b03cf91`, from `release/2.0.x`, 2026-12-10): review fixes for the 2.0.2 ports
  (toggles read values earlier versions wrote; stopped runs never succeed; job object; winget timeouts).
- **2.0.2 is released** (tag `v2.0.2` at `488c6281`, from `release/2.0.x`, 2026-12-09): Windows-tool fixes ported from
  upstream Winhance (defaults delete policies, process and winget time limits, Store/runtime detection, answer files).
  2.0.x fixes go on `release/2.0.x` (cut before the 2.1 themes) and merge back into `main`.
- **2.0.1 is released** (tag `v2.0.1` at `4eb51055`, 2026-12-09): fixes only (full disk saving, failed-save temp files,
  Search tab "Not saved", no-OCR-language message, x86 large address aware). Sign-off in `docs/FINAL_RELEASE_PLAN.md`.
- **2.0.0 is released** (GitHub release `v2.0.0`, tag at `705b048c`, published 2026-12-08). Its release-candidate
  sign-off table is in `docs/FINAL_RELEASE_PLAN.md`. Next: 2.1 (colour schemes are on PR #8), then 2.2 and 2.3
  per that plan. Never move the `v2.0.0` tag; changed release files need a new version.
- **Rust engine:** `nexus_core.dll` (`src/nexus_core/src/search/`): `name_index` + `mft_raw` (file-name search),
  `usn` (live updates), `activity` (what changed), `undelete` (deleted files), `content` + `extract` + `ocr` (search
  inside files; own index, no Tantivy). JSON FFI in `ffi/search_api.rs`. Build it with
  `cargo build --release --manifest-path src/Cargo.toml` before `dotnet build`/`dotnet test` (tests load it).
- **MCP server:** `src/Winhance.Mcp` → `Winhance-FS-MCP.exe` (read-only, 14 tools). Protocol smoke test:
  `python tests/e2e/mcp_smoke.py`. Docs: `docs/MCP.md`.
- **Memory Cleaner** (Advanced Tools): `IMemoryCleanerService` / `MemoryCleanerService` (C#, no Rust).
- **UI sweeps:** `python tests/e2e/e2e.py <mode>` (`sweep`, `v20`, `memory`, ...). They take over the desktop and
  close every Winhance window: one at a time. Rerun a check only when its code changed.

### Earlier status (2026-11-14)

- **Build:** full solution 0 errors / 0 warnings (Core, Infrastructure, WPF, Tests).
- **Tests:** `dotnet test tests/Winhance.Tests` — all passing, including DI-validation tests that build the real
  app host and resolve every File Manager service and registered ViewModel.
- **Shipping File Manager UI:** File Browser, Batch Rename, Smart Organizer, Space Recovery — end-to-end tested
  against sandbox folders (see `CHANGELOG.md` → Unreleased).
- **Backend:** all 28 FileManager services implemented and registered via `AddFileManagerServices()` in
  `CompositionRoot`.
- **Removed 2026-11-14:** unreachable WPF code (500 generated placeholder views, ViewModels for services that
  were never implemented, experimental self-healing framework) and stale reports. Archived outside the repo at
  `C:\Winhance-FS-archive\2026-11-14` (see its `MANIFEST.txt`); git history also has the tracked files.
- The user authorized Claude Code to edit Windsurf territory for the 2026-11-14 build fix and polish.

---

## CRITICAL: Parallel Development Mode Active

This project is being developed simultaneously by Claude Code and Windsurf.
Follow these rules to avoid conflicts.

---

## Your Territory (Claude Code ONLY)

You are ONLY allowed to edit files in these directories:

### Rust Backend
- `src/nexus_core/` - Rust core library
- `src/nexus_cli/` - Python CLI
- `src/nexus_mcp/` - MCP Server
- `src/nexus_ai/` - Python AI agents

### C# Backend
- `src/Winhance.Core/Features/FileManager/Interfaces/` - Interface definitions
- `src/Winhance.Infrastructure/Features/FileManager/` - Service implementations
- `src/Winhance.Core/Features/FileManager/Models/` - Model definitions

### Other
- `tests/` - All tests
- `scripts/` - Build scripts
- `.coordination/` - Coordination files

---

## DO NOT EDIT (Windsurf Territory)

NEVER edit files in:
- `src/Winhance.WPF/Features/FileManager/Views/` - XAML (Windsurf)
- `src/Winhance.WPF/Features/FileManager/ViewModels/` - ViewModels (Windsurf)
- `src/Winhance.WPF/Features/FileManager/Controls/` - Controls (Windsurf)
- `src/Winhance.WPF/Features/FileManager/Converters/` - Converters (Windsurf)
- `src/Winhance.WPF/Features/FileManager/Resources/` - Styles (Windsurf)

---

## Coordination System

| File | Purpose |
|------|---------|
| `.coordination/status/claude-code-status.md` | Your status updates |
| `.coordination/status/windsurf-status.md` | Windsurf status (read-only) |
| `.coordination/notifications/to-claude.md` | Messages from Windsurf |
| `.coordination/notifications/to-windsurf.md` | Messages to Windsurf |
| `.coordination/completed/claude-completed.md` | Your completed work log |
| `.coordination/interfaces/contracts.md` | Interface contracts |

### Workflow
1. Check for messages in `to-claude.md` before starting
2. Update your status in `claude-code-status.md` when working
3. Log completed work in `claude-completed.md`
4. Notify Windsurf via `to-windsurf.md` when interfaces change

---

## Completed Work (Backend 100% Done)

### All 28 FileManager Services Implemented ✅

| Service | Interface | File |
|---------|-----------|------|
| TabService | ITabService | TabService.cs |
| AddressBarService | IAddressBarService | AddressBarService.cs |
| FavoritesService | IFavoritesService | FavoritesService.cs |
| ViewModeService | IViewModeService | ViewModeService.cs |
| SortingService | ISortingService | SortingService.cs |
| SelectionService | ISelectionService | SelectionService.cs |
| ClipboardService | IClipboardService | ClipboardService.cs |
| SearchService | ISearchService | SearchService.cs |
| QuickFilterService | IQuickFilterService | QuickFilterService.cs |
| PreviewService | IPreviewService | PreviewService.cs |
| QuickLookService | IQuickLookService | QuickLookService.cs |
| MetadataService | IMetadataService | MetadataService.cs |
| ArchiveService | IArchiveService | ArchiveService.cs |
| CompareService | ICompareService | CompareService.cs |
| SyncService | ISyncService | SyncService.cs |
| OrganizerService | IOrganizerService | OrganizerService.cs |
| WatchFolderService | IWatchFolderService | WatchFolderService.cs |
| DuplicateFinderService | IDuplicateFinderService | DuplicateFinderService.cs |
| SpaceAnalyzerService | ISpaceAnalyzerService | SpaceAnalyzerService.cs |
| OperationQueueService | IOperationQueueService | OperationQueueService.cs |
| BatchRenameService | IBatchRenameService | BatchRenameService.cs |
| AdvancedFileOperations | IAdvancedFileOperations | AdvancedFileOperationsService.cs |
| ColumnService | IColumnService | ColumnService.cs |
| ContextMenuService | IContextMenuService | ContextMenuService.cs |
| FileManagerService | IFileManagerService | FileManagerService.cs |
| FileOperationsService | IFileOperationsService | FileOperationsService.cs |
| DriveDetectionService | IDriveDetectionService | DriveDetectionService.cs |
| BackupProtectionService | IBackupProtectionService | BackupProtectionService.cs |

---

## Remaining Claude Tasks

### Next work
See `docs/FINAL_RELEASE_PLAN.md` (phases A-F). Done since 1.5: MFT reading, live updates from the USN journal,
deleted-file listing and recovery, search inside files (replaces the planned Tantivy feature).

### Maintenance
- Monitor for interface change requests from Windsurf
- Bug fixes in Infrastructure services
- Performance optimizations

---

## Architecture Rules

### Clean Architecture Enforcement
1. **Core Layer** - NO external dependencies except BCL
   - No WPF references (System.Windows.*)
   - No System.Drawing references
   - Pure interfaces and models only

2. **Infrastructure Layer** - Implements Core interfaces
   - NO WPF references (System.Windows.*)
   - No System.Drawing references
   - Use streams/byte arrays for binary data, not ImageSource/Bitmap

3. **WPF Layer** - Windsurf territory
   - ViewModels inject Infrastructure services
   - Views bind to ViewModels

### Interface Design Rules
- Define all types in the interface file
- Use records for immutable data
- Use classes for stateful objects
- Events for async notifications
- Task-based async pattern

---

## Build Commands

```bash
# Rust
cd src/nexus_core && cargo build

# C# Infrastructure only
dotnet build src/Winhance.Infrastructure

# Full solution (will fail on WPF until Windsurf fixes XAML)
dotnet build Winhance.sln
```

---

## Documentation

| Document | Purpose |
|----------|---------|
| `README.md` | What ships, with honest status per feature |
| `CHANGELOG.md` | Release notes |
| `WINDSURF.md` | Windsurf guidelines |
| `docs/PARALLEL_DEVELOPMENT_GUIDE.md` | Coordination details |
| `.coordination/QUICK_START.md` | Quick reference |

---

## AI Agent Architecture

### Four-Pillar System
| Agent | Focus | Model |
|-------|-------|-------|
| **Claude Code** | Backend, C#, Rust | Claude 3.5/4 |
| **Windsurf** | WPF UI, XAML, ViewModels | GPT-4 + Cascade |
| **Antigravity** | Autonomous agents, Chrome | Gemini 3 Pro |
| **Open Interpreter** | Coordination, CI/CD | Any API |

### Mode Toggle (Settings)
- **Cloud Only**: Full power, requires internet
- **Local Only**: Privacy-focused, offline
- **Hybrid**: Auto-route based on task complexity

---

## Quality Standards

### Before Committing
1. `dotnet build src/Winhance.Infrastructure` = 0 errors
2. All interface methods implemented
3. No TODO comments in production code
4. No NotImplementedException
5. Update coordination files

### Code Style
- Use file-scoped namespaces
- Use primary constructors where applicable
- Prefer async/await for I/O operations
- Use cancellation tokens for long-running operations
- Log errors, not just throw

---

## Contact

Questions? Add to `.coordination/notifications/to-windsurf.md`
