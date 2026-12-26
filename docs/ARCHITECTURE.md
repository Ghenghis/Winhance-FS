# Architecture

How Winhance-FS 2.0 is put together: the projects, the Rust engine and its JSON interface, the MCP server, and
every index and log file the File Manager features write.

For what each feature does, see [FEATURES.md](FEATURES.md). For the engine's modules, file formats and limits,
see [RUST_BACKEND.md](RUST_BACKEND.md).

## Projects

| Project | Language | Output | What it is |
|---------|----------|--------|------------|
| `src/Winhance.Core` | C# | library | Interfaces and models. No WPF, no services. |
| `src/Winhance.Infrastructure` | C# | library | Service implementations. File Manager services are in `Features/FileManager/Services`, the Memory Cleaner in `Features/AdvancedTools/Services`. |
| `src/Winhance.WPF` | C# (WPF, .NET 9) | `Winhance.exe` | The app: views, view models and start-up. Its manifest asks for Administrator rights (`requireAdministrator`). |
| `src/Winhance.Mcp` | C# | `Winhance-FS-MCP.exe` | The MCP server for AI assistants. Read-only. |
| `src/nexus_core` | Rust | `nexus_core.dll` | The engine: name index, raw MFT reader, change journal reader, activity log, deleted files, content index, text extraction, OCR. |
| `tests/Winhance.Tests` | C# | tests | Unit and DI tests. They load `nexus_core.dll`, so build the engine first. |
| `src/nexus_cli`, `src/nexus_ai`, `src/nexus_mcp` | Python | not packaged | Earlier, experimental tools. The app and the release files do not use them. |

`Winhance.sln` holds the four C# projects and the tests. The Rust workspace is `src/Cargo.toml` with one member,
`nexus_core`.

## Layers

```
Winhance.WPF  (views, view models)          Winhance.Mcp  (MCP tools over stdio)
        |                                           |
        v                                           v
Winhance.Infrastructure  (services)         the same service source files, compiled in
        |
        v
Winhance.Core  (interfaces, models)

Services that need the engine call nexus_core.dll (P/Invoke, JSON text in and out).
```

- **Core** defines the contracts, for example `INexusIndexerService`, `IContentSearchService`,
  `IDeletedFileService` and `IMemoryCleanerService`.
- **Infrastructure** implements them. Three services talk to the engine:
  - `NexusIndexerService`: name search, folder sizes, size groups for duplicates, live updates, activity.
  - `ContentSearchService`: search inside files.
  - `DeletedFileService`: deleted files and recovery.
- **WPF** registers the services in `Features/Common/Extensions/DI/CompositionRoot.cs` and binds views to view
  models.
- **Mcp** does not reference the other projects. Its project file compiles the service source files it needs
  (`NexusIndexerService.cs`, `ContentSearchService.cs`, `DeletedFileService.cs`, `ForensicsService*.cs`,
  `DuplicateFinderService.cs`, `MemoryCleanerService.cs` and their interfaces) straight into the exe. The server
  and the app therefore run the same service code, without WPF.

Not every feature uses the engine. Batch Rename, the Smart Organizer, the Environment Doctor, the Duplicate
Finder's hashing, the Forensics checks other than Deleted Files, and the Memory Cleaner are C# only.

## The engine DLL

`nexus_core` builds as a `cdylib` (`nexus_core.dll`) and an `rlib` (for its own tests).

```powershell
cargo build --release --manifest-path src/Cargo.toml
```

`src/NexusCore.targets` copies the DLL next to the app and the MCP server:

- A normal build takes `src/target/release/nexus_core.dll`.
- A build for a runtime (`win-x64`, `win-x86`, `win-arm64`) takes
  `src/target/<rust target>/release/nexus_core.dll`.
- If the DLL is not there, the build still succeeds and prints a note. The app then reports the engine as
  missing. Release builds pass `RequireNexusCore=true`, which turns a missing DLL into a build error.

The DLL must match the process architecture. A DLL that is missing, too old (a function is not found) or built
for another architecture is caught when the service starts, and the Search tab shows a message instead of
crashing. See [TROUBLESHOOTING.md](TROUBLESHOOTING.md).

### JSON interface

The exports the app and the MCP server call are in `src/nexus_core/src/ffi/search_api.rs`. The rules:

- Requests and replies are UTF-8 JSON text. A reply is an object with `"ok": true` or
  `"ok": false, "error": "..."`.
- A returned string belongs to Rust. The caller frees it with `nexus_free_string`.
- A panic inside the engine never crosses into C#. It becomes
  `{"ok":false,"error":"Internal error in the search engine"}`.
- A cancelled operation replies `"cancelled": true`.
- `nexus_index_load` is the one exception to the JSON rule: its argument is a plain file path.

| Function | What it does |
|----------|--------------|
| `nexus_engine_version` | Engine version. |
| `nexus_index_build` | Builds the name index for drives and folders and optionally saves it. Replaces the loaded index only when the build finishes. |
| `nexus_index_cancel`, `nexus_index_progress` | Cancel a build; entries found so far. |
| `nexus_index_load`, `nexus_index_info`, `nexus_index_unload` | Load a saved index, describe the loaded one, drop it from memory. |
| `nexus_index_search` | Name search with the query syntax in the README. |
| `nexus_index_folders` | Sizes of the items in a folder, from the index (space map, `folder_sizes`). |
| `nexus_index_size_groups` | Files that share a size, for whole-drive duplicates. |
| `nexus_index_live_start`, `nexus_index_live_stop`, `nexus_index_live_status` | Keep the loaded index current from the NTFS change journal. |
| `nexus_activity` | Query the activity log ("what changed"). |
| `nexus_undelete_begin`, `nexus_undelete_scan`, `nexus_undelete_recover`, `nexus_undelete_cancel`, `nexus_undelete_progress` | List deleted files in a drive's file table and copy one to another drive. |
| `nexus_content_begin`, `nexus_content_build`, `nexus_content_progress`, `nexus_content_cancel` | Build or update the content index. One build at a time. |
| `nexus_content_search_begin`, `nexus_content_search`, `nexus_content_search_cancel` | Search inside files. Never reads PDFs or runs OCR; that text is already in the index. |
| `nexus_content_status` | What the content index holds and, when asked, which OCR languages Windows has. |

State inside the DLL, per process:

- One name index in memory. Searches read it. Live updates change a copy while a search still holds the old
  one, so a search never sees half a batch of changes.
- One activity log, tied to the index file in use.
- The last content index that was loaded, kept while its file's size and time are unchanged.

`src/nexus_core/src/ffi/mod.rs`, `src/nexus_core/src/indexer/` and `src/nexus_core/src/watcher/` are older code
that is still compiled. No C# code calls those exports.

### Tantivy is not used

Search inside files uses the engine's own index (`search/content.rs`), written in Rust with BM25 ranking. Tantivy
was not used because its C code breaks the 32-bit and ARM64 builds. `Cargo.toml` still has an optional `fulltext`
feature that compiles `search/tantivy_engine.rs`. It is off by default, and neither the app nor the MCP server
uses it.

## The MCP server

`Winhance-FS-MCP.exe` is a console program that speaks the Model Context Protocol over stdin and stdout. It logs
to stderr only. Started by hand (no redirected input), it prints how to connect it and exits.

- It registers the same services as the app: `NexusIndexerService`, `ContentSearchService`,
  `DeletedFileService`, `ForensicsService`, `DuplicateFinderService`, `MemoryCleanerService`.
- Its tools are described in [MCP.md](MCP.md). [MCP_TOOLS.md](MCP_TOOLS.md) is the full reference, generated from
  the program itself; the build fails when the documentation and the program disagree.
- No tool changes, moves or deletes the user's files. `build_search_index` writes the search index file. Every
  other tool only reads.
- It shares the app's index files (next section). It reads the content index and the activity log. It never
  builds the content index.
- It is published as one self-contained file with the engine DLL inside.

## Files on disk

These are the files the 2.0 File Manager features and the Memory Cleaner write. Paths are for the Windows user
who runs the app.

### Indexes

| File | Written by | Holds |
|------|------------|-------|
| `%LOCALAPPDATA%\Winhance-FS\search-index.bin` | The app (Build Index, live updates) and the MCP tool `build_search_index` | The name index: every indexed file's and folder's name, parent, flags, size, modified time and file number, plus each drive's change-journal position. Format `WFSIDX02`. |
| `%LOCALAPPDATA%\Winhance-FS\search-index.lock` | Whoever saves the index | An empty lock file, held open while the index is saved. |
| `%LOCALAPPDATA%\Winhance-FS\search-index.<pid>.tmp` | Whoever saves the index | The save in progress. Renamed over `search-index.bin` when complete. |
| `%LOCALAPPDATA%\Winhance-FS\search-index.activity.jsonl` | The app, during live updates | The activity log: one JSON line per event (time, kind, path, old path, size). At most 50,000 events and 30 days. |
| `%LOCALAPPDATA%\Winhance-FS\content-index.bin` | The app (Search, Inside files, Build Index) | The content index: the folder list, each file's path, size, time and words with counts, and the compressed text of PDFs and OCR'd pictures. Format `WFSCONT1`, version 3. |

Two environment variables move the indexes. `WINHANCE_FS_INDEX` sets the search index path. The activity log
follows it, because it is named after the index file. `WINHANCE_CONTENT_INDEX` sets the content index path. Both
apply to the app and to the MCP server.

### Sharing the search index between the app and the MCP server

- A save takes the lock file, writes a temporary file named with the process ID, then renames it into place. Two
  programs never write into each other's half-finished file.
- Every build has an ID. A live-update save is a checkpoint of one build. If the file now holds another build,
  the checkpoint is skipped, so a newer index is never overwritten by an older one.
- The app watches the index file and reloads when another program saves a newer one. The MCP server picks up a
  newer index on the next search.

### State and settings

| File or folder | Holds |
|----------------|-------|
| `%LOCALAPPDATA%\Winhance-FS\command-palette.json` | Recently used command palette actions. |
| `%LOCALAPPDATA%\Winhance-FS\memory-cleaner.json` | Memory Cleaner settings. |
| `%LOCALAPPDATA%\Winhance\browser-session.json` | Open File Browser tabs. |
| `%LOCALAPPDATA%\Winhance\saved-searches.json` | Saved searches. |
| `%LOCALAPPDATA%\Winhance\proposals\<id>.json` | Assistant proposals (plan D8): written by the MCP tools `propose_moves`, `propose_renames`, `propose_recycle`; the app writes the user's decision and the result back (`WINHANCE_FS_PROPOSALS` sets another folder). Decided ones are removed after 30 days. |
| `%LOCALAPPDATA%\Winhance\FileManager\rename-transactions\` | Batch Rename undo records. |
| `%LOCALAPPDATA%\Winhance\FileManager\organize-transactions\` | Smart Organizer undo records. |
| `%LOCALAPPDATA%\Winhance\EnvironmentBackups\` | Environment Doctor backups. |

### Logs

| File or folder | Holds |
|----------------|-------|
| `%ProgramData%\Winhance\Logs\Winhance_Log_<date>_<time>.log` | The app log, one file per run. |
| `%ProgramData%\Winhance\Logs\WinhanceStartupLog.txt` | Start-up messages. |
| `%LOCALAPPDATA%\Winhance\CrashLogs\` | One text file per unhandled error. |

The MCP server writes no log file.

[PRIVACY.md](PRIVACY.md) says what these files can reveal and how to delete each one.
