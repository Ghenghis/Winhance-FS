# Winhance-FS MCP Server

`Winhance-FS-MCP.exe` is a [Model Context Protocol](https://modelcontextprotocol.io) server. It lets AI assistants
(Claude Desktop, Claude Code, VS Code, Windsurf, Cursor and others) search your drives instantly and inspect
files with the same tools as the Winhance-FS app.

- **One file, nothing to install.** A self-contained exe with the Rust search engine inside. No Python, no
  .NET install needed.
- **Read-only.** It never changes, moves or deletes your files. It writes only the search index
  (`build_search_index`), change proposals (the `propose_` tools), and its own notes: plans, jobs and what it found.
  A proposal changes nothing until you approve it in the Winhance-FS app (see below).
- **Local.** It talks to your assistant over stdio on your PC and makes no network connections.

## Download

From [GitHub Releases](https://github.com/Ghenghis/Winhance-FS/releases): `Winhance-FS-MCP-x64-vX.Y.Z.zip`
(or `-ARM64-` for ARM PCs). Unzip it anywhere, for example `C:\Tools\Winhance-FS-MCP\`. Check the download
against its `.sha256`:

```powershell
(Get-FileHash .\Winhance-FS-MCP-x64-vX.Y.Z.zip -Algorithm SHA256).Hash
```

Double-clicking the exe (or running it with `--help`) prints a ready-to-paste configuration with its own path.

## Connect your assistant

**The easy way:** in Winhance-FS, **File Manager → Projects → Assistants**. It finds the assistants on this PC, says which are connected
and what is wrong, and **Connect** or **Repair** changes only the Winhance-FS entry in that assistant's settings, after you approve it on
the Repairs page. Undo puts it back.

**By hand:** replace the path with where you unzipped it. In JSON, backslashes are doubled.

**Claude Desktop**: Settings → Developer → Edit Config (`%APPDATA%\Claude\claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "winhance-fs": { "command": "C:\\Tools\\Winhance-FS-MCP\\Winhance-FS-MCP.exe" }
  }
}
```

**Claude Code**:

```powershell
claude mcp add winhance-fs -- "C:\Tools\Winhance-FS-MCP\Winhance-FS-MCP.exe"
```

**VS Code** (`.vscode/mcp.json` or the user `mcp.json`):

```json
{
  "servers": {
    "winhance-fs": { "type": "stdio", "command": "C:\\Tools\\Winhance-FS-MCP\\Winhance-FS-MCP.exe" }
  }
}
```

**Windsurf** (`%USERPROFILE%\.codeium\windsurf\mcp_config.json`) and **Cursor** (`%USERPROFILE%\.cursor\mcp.json`)
use the same `mcpServers` block as Claude Desktop.

Restart the assistant after editing its configuration.

## Tools

Every argument of every tool: [MCP_TOOLS.md](MCP_TOOLS.md), generated from the program.

| Tool | What it does | Try asking |
|------|--------------|------------|
| `search_files` | Finds files and folders by name on every indexed drive in milliseconds. Words must all appear; `"quoted text"`, `*.iso` / `IMG_????.jpg` wildcards, path terms with `\`, `!exclude` / `NOT exclude`, `a OR b`, `ext:pdf;docx`, `file:` / `folder:`, `folder:C:\Projects`, `size:>1gb`, `dm:7d` / `dm:2024-03`, `regex:`, `kind:pictures` (or `video`, `music`, `documents`, `archives`, `code`, `apps`, `disk-images`, `data`, `fonts`, `system`, `other`; also `photos`, `movies`). Sort by relevance, size or date. With `catalogFile`, searches an exported catalog file instead (read-only; see below). | "Find my 2024 tax return PDF" |
| `search_file_contents` | Finds files by the words inside them (documents, PDFs, text and code, and pictures or scans read with on-device OCR) in the folders indexed in the app (Search → Inside files). All words must match; `"exact phrases"`; the `search_files` syntax (`a OR b`, `NOT`, `ext:`, `folder:`, `size:`, `dm:`); kinds `text`, `html`, `rtf`, `office`, `pdf`, `image`, `mail`, `archive`, `media`; a folder filter. Returns paths with the text around the match. Never builds the index. | "Which PDF mentions the Acme warranty?" |
| `memory_status` | How memory is used, the programs using the most, hung or suspended programs, stuck services and what the Memory Cleaner suggests (changes nothing). | "Why is my PC slow? What is eating my RAM?" |
| `recent_changes` | Files created, changed, renamed, moved or deleted recently on drives the app keeps live, newest first (Windows and program churn hidden). | "Where did the PDF I just downloaded go?" |
| `folder_sizes` | What takes the space in a folder or drive (subfolders and files with totals, largest first), or the largest folders anywhere below it. From the index, no disk scan. | "What is using the space on C:?" |
| `largest_files` | Largest files on all indexed drives or under one folder, optionally by type. | "What are the 20 biggest videos in my Downloads?" |
| `file_kinds` | What kinds of file take the space on each indexed drive or in one folder (documents, pictures, video, music, archives, code, apps, disk images, data, fonts, system, other) with size, count and share, and the file types that take the most space with their largest file. From the index, no disk scan. | "What kinds of file use my D: drive?" |
| `largest_of_kind` | The largest files of one kind (as Drive Atlas counts kinds, from the extension) on all indexed drives or under one folder, largest first. | "What are my largest videos?" |
| `photos_by_year` | Pictures (or another kind) per year, newest first, with size and the largest one; with a year, that year's pictures with their paths and the folders that hold most of them. The year is the file's modified time (cameras and phones keep it when photos are copied); the photo's EXIF date is not read. | "Where are my photos from 2019?" |
| `search_index_status` | Which drives and folders are indexed, how many items, when. | "Is my D: drive in the search index?" |
| `build_search_index` | Builds or rebuilds the index for drives (`C:\`) or folders. Refuses to drop drives or folders the current index covers unless `replace=true`. | "Index C: and D:\Projects" |
| `find_duplicates` | Files with identical content (SHA-256) in one or more folders, with wasted space. A set lists its first copies; `moreFiles` says how many more there are. | "Find duplicate photos in Pictures and D:\Backup" |
| `hidden_streams` | NTFS alternate data streams: download markers (with the source site), hidden data, programs hidden inside files. | "Did anything in Downloads come from the internet with a hidden payload?" |
| `check_file_contents` | Programs disguised as documents, files that look encrypted (ransomware sign), wrong extensions. | "Check Documents for encrypted or disguised files" |
| `previous_versions` | Earlier copies of a file or folder in Windows snapshots (System Restore, backups). | "Are there older versions of report.docx?" |
| `recycle_bin` | Deleted items on every drive with original location, date and size. | "What did I delete yesterday?" |
| `deleted_files` | Files deleted for good (Shift+Delete, emptied bin) still in an NTFS drive's file table, with their old path and whether they can be recovered (`recoverable`, `partial`, `erased` by an SSD, `overwritten`, `unsupported`). Needs Administrator rights. | "Can I still get back the report I Shift+Deleted from E: this morning?" |
| `propose_moves` | Proposes moving files or folders into a folder. **Changes nothing**: writes a proposal you approve or reject in the app. | "Put these 2019 photos into D:\Photos\2019" |
| `propose_renames` | Proposes new names (same folder). **Changes nothing** until you approve. | "Rename the scans to 'Invoice <date>.pdf'" |
| `propose_recycle` | Proposes sending files or folders to the Recycle Bin (never a permanent delete). **Changes nothing** until you approve. | "Delete the installers I already installed" |
| `proposal_status` | What happened to a proposal: `pending`, `done` (with each item's outcome: `done`, `skipped`, `failed`, `notTicked`), `rejected`, `expired` or `undone`. Without an id, the latest proposals. | "Did I approve the clean-up?" |

### For projects, drives and coding agents

New in 2.4, for the projects you pin in the app (File Manager → Projects). A project belongs to its drive and not to a letter, so
these tools give the folder as it is now, or say which drive is missing. They answer in one form (`status`, `warnings`, `data`), need a
`requestId` the assistant chooses, and long ones answer with a `jobId` to ask `job_status` about.

| Tool | What it does | Try asking |
|------|--------------|------------|
| `volume_list` | The drives this PC knows, by identity and not by letter: connected or not, current letter, health, projects on them, and any two that could be mistaken for each other. Serials show their last four digits only. | "Is my games SSD plugged in, and which letter does it have?" |
| `project_brief` | Where a pinned project is now, or which drive to plug in; branch, last checks, what changed since the last call and the next safe step, in under 2 KB. | "Where is my Atlas project?" |
| `work_board` | Who works on what in all your pinned projects: agents, tasks, file locks, requests without an answer, and what is stuck (from HermesProof). Says whether one file may be edited now, and by whom. | "Is another agent working on the dock scene?" |
| `evidence_lookup` | Whether the last result of a test or check still holds, or what changed since. Saves running it again for nothing. | "Do I have to run the physics tests again?" |
| `access_diagnose` | Why a file cannot be read, saved, renamed or moved: who has it open, which permission is missing, a locked or missing drive, no room, and the least drastic next step. | "Why can I not save scene.tscn?" |
| `usb_diagnose` | How a USB drive is connected: the speed it runs at, what it and the port could do, the hubs between, and what to try. Never resets or ejects anything. | "Why is my external SSD so slow?" |
| `project_inventory` | Projects in a folder or on a drive (Git, Unity, Godot, Unreal), which copy to work in, and work that exists in one copy only. Runs no Git command and nothing of the project. | "Can I delete this old copy of my game?" |
| `path_audit` | What a moved project left behind: settings, shortcuts, links and backups that still name the old folder or letter, and missing Unity and Godot assets. | "What still points to the old D: drive?" |
| `storage_plan` | What takes the space in a folder or drive, what is protected and why, and what could go. With `copyTo` it also prepares a copy to another drive that is checked file by file. | "What on E: can go without losing anything?" |
| `toolchain_check` | Which Node, Python, .NET, Rust, Java and Git a project really gets, whether that is the version it asks for, and what would stop an export. | "Why does my build use the wrong Node?" |
| `gate_summary` | A game's own test results, replays, performance and your feedback. Tells what is missing or out of date, and never counts silence as approval. | "Can we go on to the art now?" |
| `agent_handoff` | A preview of a packet for another PC: state of the project, results and what is open, without paths, names or keys. You export it in the app. | "Get this project ready for my laptop" |
| `job_status` | How far a long search or plan is, and its result. Two assistants that ask for the same get one run. | "How far is the plan?" |
| `job_unsubscribe` | Leaves a job. It goes on while somebody else waits for it. | "Never mind the drive scan" |
| `propose_repair` | Puts a plan that one of these tools made on the Repairs page. **Changes nothing**: you see every step, approve or reject it, and can undo it. | "Fix those paths" |

`WINHANCE_FS_AGENT_OFF` in the server's environment turns these off: `all`, or names separated by commas
(`"env": { "WINHANCE_FS_AGENT_OFF": "storage_plan,propose_repair" }`).

### Ready-made workflows

Assistants that support MCP prompts offer these in their prompt menu (in Claude Code: `/mcp__winhance-fs__start_work`). Each leads through
the tools in the right order:

- `start_work`: before the first change in a project
- `before_running_checks`: whether a build or test has to run at all
- `file_will_not_save`: find out why, the gentle way
- `move_project_to_another_drive`: nothing left behind, copy checked, settings fixed
- `free_space_safely`: only what can go without loss
- `check_a_game_build`: judge a game from its own results and your feedback
- `hand_over_to_another_pc`: a packet without secrets

To delete duplicates, remove hidden streams, restore or recover files, use the Winhance-FS app (Duplicates and
Forensics tabs). It previews, asks first and uses the Recycle Bin.

## Proposing changes (you approve in the app)

The server stays read-only for your files: no tool moves, renames or deletes anything. An assistant that wants
to tidy up can only **propose** it:

1. `propose_moves`, `propose_renames` or `propose_recycle` checks the request first. Each item must exist; drives,
   Windows, installed programs (Program Files, ProgramData), program settings (AppData, except the temporary folder),
   items marked as system and your main folders themselves (your user folder, Desktop, Documents, Downloads,
   Pictures, Music, Videos) are refused; a folder never goes into itself; a name already taken, or given twice, is
   refused as a name conflict; deletes only go to a drive's Recycle Bin (not USB sticks, memory cards or network
   drives). Refused items come back with the reason. The valid ones are written as one proposal, a JSON file in
   `%LOCALAPPDATA%\Winhance\proposals` (`WINHANCE_FS_PROPOSALS` sets another folder, as tests do).
2. The Winhance-FS app watches that folder quietly (no window) and shows a notice, **"An assistant proposes N
   changes"**. **Open** shows the plan as a list (from → to, or → Recycle Bin), every item ticked; untick what you
   do not want, then **Approve** or **Reject**. The command palette (Ctrl+K) → **Assistant proposals** opens the
   newest one too. The app must be running to show the notice; it shows waiting proposals when it starts.
3. **Approve** runs only the ticked items, each checked again first (an item that is gone, or whose new name was
   taken since, is skipped; nothing is overwritten). Moves and deletes go through the File Browser's own
   operations, and everything done is one step in its undo history: **Undo** in the proposal window, or Ctrl+Z in
   the File Browser, puts it back (moved items return, deleted items come back from the Recycle Bin).
4. The result is written back into the proposal; `proposal_status` reports it to the assistant.

A proposal expires after 24 hours: it can no longer be approved and nothing of it runs. Rejected and expired
proposals change nothing. Decided proposals are removed from the queue after 30 days.

## The search index

The server shares its index with the app: `%LOCALAPPDATA%\Winhance-FS\search-index.bin`. When the app saves a
newer index, the server picks it up on the next search.

The fastest way to build it is in the app: **File Manager → Search → Build Index**. The app runs as
Administrator, so whole NTFS drives are read straight from the file table: on a fast SSD a drive with 6 million
files takes about 6 seconds. The server can build it too (`build_search_index`). Without Administrator rights it scans folder
by folder, which can take minutes for a whole drive, so give it folders, or run the assistant as Administrator.

To use a separate index, set `WINHANCE_FS_INDEX` to a file path in the server's environment, for example
`"env": { "WINHANCE_FS_INDEX": "D:\\Indexes\\work.bin" }` in the client configuration.

## Exported catalogs

Drive Atlas in the app can save a drive or folder as one compressed catalog file (**Export catalog…**,
`.wfscatalog`): every file name with its folder, size and date, about 13 bytes per file (a drive with 6 million
files makes a file under 100 MB). Take it to another PC: in the app, **Search → Import catalog…** adds it to
the catalogued drives, so its files are found marked "not connected". The server opens it read-only without
importing anything: `search_files` with `catalogFile` set to the file's full path, for example
`{"query": "beach", "catalogFile": "D:\\Exports\\old-laptop.wfscatalog"}`.

Drive Atlas also exports a compact CSV (**Export CSV…**): `path,size,modified,kind`, one line per file, written as
it goes and gzip-compressed when the name ends in `.gz` (about 19 bytes per file).

## Troubleshooting

- **"No search index yet"**: build one in the app (File Manager → Search) or ask the assistant to call
  `build_search_index`.
- **The server doesn't appear**: run the exe with `--version` in a terminal to check it starts. The client's
  MCP log shows the server's stderr.
- **A drive shows "folder scan" instead of "NTFS file table"**: the index was built without Administrator rights,
  or the drive isn't NTFS (FAT32, exFAT, network or cloud drives are always scanned).
- **Files with several names (hard links)**, mostly Windows system files, are listed under every name.

## Building from source

```powershell
cargo build --release --manifest-path src/Cargo.toml
dotnet publish src/Winhance.Mcp -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
python tests/e2e/mcp_smoke.py path\to\Winhance-FS-MCP.exe
```

The earlier Python server in `src/nexus_mcp` is experimental and not packaged. It needs the full `nexus-fs`
Python environment (PyTorch and other ML packages).
