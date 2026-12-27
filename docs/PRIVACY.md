# Privacy

What Winhance-FS 2.0 reads on your PC, what it stores, where, how to delete it, and what uses the network.

Short version:

- The File Manager features, the Memory Cleaner, the Rust engine and the MCP server contain no code that sends
  your file names, file contents or indexes anywhere. How this was checked is in
  [What uses the network](#what-uses-the-network).
- The app as a whole does use the network for three things: checking this project's GitHub releases for updates,
  checking that the internet is reachable, and downloading software you choose to install.
- The indexes are stored unencrypted in your Windows user profile. Anyone who can read your profile can read
  them.
- If you connect the MCP server to an AI assistant, what its tools return goes to that assistant. See
  [The MCP server](#the-mcp-server).

## What is read

| Feature | What it reads | When |
|---------|---------------|------|
| Search (name index) | On whole NTFS drives: the drive's file table (every file's and folder's name, size, modified time, attributes). On folders and other drives: the same details, folder by folder. Not file contents. | When you click Build Index. |
| Live updates and Activity | The NTFS change journal of indexed drives: which files were created, changed, renamed, moved or deleted, and when. Not file contents. | While the app is open, and once at start for changes made while it was closed. |
| Search inside files | The contents of supported files in the folders you add, and only those folders. Online-only cloud files are skipped, not downloaded. | When you click Build Index in Inside files. A result's preview may read that file again. |
| OCR | Pictures and scanned PDF pages in those folders, with the OCR engine that is part of Windows, on this PC. | During a content index build with OCR ticked. |
| Duplicates | The contents of files that share a size, to hash them. | When you click Find Duplicates. |
| Forensics | Hidden streams, file headers, Windows snapshots and the Recycle Bin of what you point it at. | When you run a check. |
| Deleted Files | The drive's file table, its allocation map and, for recovery, the freed space of the file you recover. | When you scan or recover. |
| Memory Cleaner | The list of processes and services and their memory use. | When you use its page, and during automatic cleaning if you turn it on. |
| Environment Doctor | Environment variables of the user and the system, and the folders on PATH. | When you scan. |

## What is stored and where

Nothing below is encrypted. All of it stays in these folders until you delete it.

### Indexes and the activity log

| File | Holds | Why it is sensitive | How to delete |
|------|-------|---------------------|---------------|
| `%LOCALAPPDATA%\Winhance-FS\search-index.bin` | Name, folder, size and modified time of every file and folder on the drives and folders you indexed. | It lists everything on those drives by name, including files in other users' folders when a whole drive was indexed. | Close the app and any assistant running the MCP server, then delete the file. Search has no index until you build one. |
| `%LOCALAPPDATA%\Winhance-FS\search-index.lock` | Nothing. An empty lock file used while saving. | Not sensitive. | Delete it with the index. |
| `%LOCALAPPDATA%\Winhance-FS\search-index.activity.jsonl` | Up to 50,000 file events from the last 30 days: time, kind, full path, old path for renames and moves, size. | It is a history of what you created, changed, renamed and deleted. | Close the app, then delete the file. The Activity tab starts empty. |
| `%LOCALAPPDATA%\Winhance-FS\content-index.bin` | For each file in your chosen folders: path, size, time and every word in it with a count. For PDFs and OCR'd pictures, also the text itself (compressed, up to 8 MB per file). | Words and text from your documents can be read out of this file. | Close the app, then delete the file. Inside files has no index and no folder list until you add folders and build again. |
| `%LOCALAPPDATA%\Winhance-FS\memory-history\` | Memory Cleaner history: memory, CPU, handles, threads and GPU memory of programs every 30 seconds, kept 7 days in daily files (about 11 MB a week). | It shows which programs ran and when. | Turn recording off in Memory Cleaner → History and Leaks, then delete the folder. |

Close the app before deleting. While it is open, live updates save the search index and the activity log again
about once a minute.

Removing a folder from the Inside files list and building again drops that folder's files from the content
index.

If you set `WINHANCE_FS_INDEX` or `WINHANCE_CONTENT_INDEX`, the files are at the paths you chose instead.

### State and settings

| File or folder | Holds | How to delete |
|----------------|-------|---------------|
| `%LOCALAPPDATA%\Winhance-FS\command-palette.json` | Which command palette actions you used recently. | Delete the file. |
| `%LOCALAPPDATA%\Winhance-FS\memory-cleaner.json` | Memory Cleaner settings. | Delete the file. Settings go back to defaults. |
| `%LOCALAPPDATA%\Winhance\browser-session.json` | The folders open in File Browser tabs. | Delete the file. Tabs are not restored. |
| `%LOCALAPPDATA%\Winhance\saved-searches.json` | Searches you pinned. | Delete the file, or remove a pinned search with a right-click. |
| `%LOCALAPPDATA%\Winhance\welcome-shown` | Only the date the File Manager welcome was shown. | Delete it to see the welcome again. |
| `%LOCALAPPDATA%\Winhance\FileManager\rename-transactions\` | Batch Rename undo records: old and new names. | Delete the folder. Earlier batches can no longer be undone. |
| `%LOCALAPPDATA%\Winhance\FileManager\organize-transactions\` | Smart Organizer undo records: where files were moved from and to. | Delete the folder. Earlier moves can no longer be undone. |
| `%LOCALAPPDATA%\Winhance\EnvironmentBackups\` | Environment Doctor backups of your environment variables. A backup has to hold the values to restore them, so treat this folder like the variables themselves. | Delete the folder. Earlier repairs can no longer be rolled back from the app. |
| `%LOCALAPPDATA%\Winhance-FS\agent\` | What the Projects tab keeps: plans and what became of them, results of checks, jobs, your notes. Plans and runs are removed after 180 days. | Close the app and any assistant running the MCP server, then delete the folder; earlier repairs can no longer be undone |
| `%LOCALAPPDATA%\Winhance-FS\drives\` | The drives this PC has seen and the projects you pinned | Forget drives and unpin projects in the app, or delete the folder |
| `%ProgramData%\Winhance-FS\repair.key` | A random key that marks repair records as written by this Winhance-FS; only administrators can read it | Delete the file; earlier repairs can no longer be continued or undone |

Other parts of the app keep small preference files under `%LOCALAPPDATA%\Winhance` and `%APPDATA%\Winhance`.

### Logs

| File or folder | Holds | How to delete |
|----------------|-------|---------------|
| `%ProgramData%\Winhance\Logs\` | The app log (one `Winhance_Log_<date>_<time>.log` per run) and `WinhanceStartupLog.txt`. Log lines can include paths, for example the drives that were indexed or a file that failed. | Close the app and delete the files. |
| `%LOCALAPPDATA%\Winhance\CrashLogs\` | A text file for each crash report. | Delete the files. |
| `%LOCALAPPDATA%\Winhance\Reports\` | Zip files saved with **Save report** from an error notice: the app's logs and the error, no file contents. | Delete the files. |

The MCP server writes no log file. Its messages go to the assistant's own MCP log.

### What is not stored

- Deleted Files keeps no record of a scan. A recovered file is written only to the folder you choose.
- Search inside files does not copy your files. For text, Office and HTML files it keeps words and counts, not
  the text.

To remove everything, delete `%LOCALAPPDATA%\Winhance-FS`, `%LOCALAPPDATA%\Winhance`, `%APPDATA%\Winhance`,
`%ProgramData%\Winhance` and `%ProgramData%\Winhance-FS`. Deleting the portable app folder does not remove them.

## What uses the network

This is what a search of the source code found on 2026-12-04. The search looked for HTTP clients, sockets and
network libraries.

**No network code:**

- **The Rust engine** (`src/nexus_core/src`): no use of `std::net`, sockets or any HTTP library. Its dependency
  lock file has no HTTP or TLS client crate. OCR uses `Windows.Media.Ocr`, which runs on the PC.
- **The MCP server** (`src/Winhance.Mcp`): no HTTP client and no sockets. It talks to the assistant over stdin
  and stdout.
- **The File Manager features that ship** (Search, Inside files, Activity, File Browser, Batch Rename, Smart
  Organizer, Space Recovery, Duplicates, Forensics, Deleted Files, Environment Doctor) and the **Memory
  Cleaner**: no network code in their services or view models.

**Network code that exists:**

| Where | What it does | When |
|-------|--------------|------|
| `VersionService` | Asks `api.github.com` for this project's releases. A newer release can then be downloaded from GitHub, and its SHA-256 is checked. | At start-up, and when you choose to check for updates or open the version history. |
| `InternetConnectivityService` | Requests `www.microsoft.com`, `www.google.com` and `www.cloudflare.com` to see whether the internet is reachable. | On the Software & Apps pages. |
| Software & Apps (`DirectDownloadService`, `StoreDownloadService`, WinGet) | Downloads the programs you choose to install. | When you install something. |
| `WimUtilService` | Downloads Microsoft's deployment tools (ADK). | When you use that Advanced Tools feature. |
| `AutounattendScriptBuilder` | Writes scripts that download when they are run later during a Windows setup. | Not by the app itself. |
| `AIProviderManager.cs` (File Manager services folder) | Holds code to contact a local LM Studio or Ollama server and the MiniMax and DeepSeek APIs. | Never in 2.0, as far as the search found: nothing registers or calls this class. |

Like any web request, the update check and the connectivity check show your IP address to the sites they
contact. No request was found that includes file names, file contents or index data.

No telemetry or usage-reporting code was found.

To check this yourself, block `Winhance.exe` in Windows Firewall or watch it with a network monitor. The File
Manager features and the Memory Cleaner do not need a connection.

## The MCP server

`Winhance-FS-MCP.exe` makes no network connections. But it gives your AI assistant tools, and the assistant
receives what they return:

- file and folder names and full paths;
- text around a match from inside your documents (`search_file_contents`);
- recent file activity (`recent_changes`);
- hashes, original paths of deleted items, and the download source URLs Windows records on downloaded files;
- running programs and services (`memory_status`).

Most assistants send what their tools return to their provider's servers as part of the conversation. If that
matters for some folders, do not index them, or do not connect the MCP server.

The server never changes, moves or deletes your files. The only file it writes is the search index, when the
assistant calls `build_search_index`.
