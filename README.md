# Winhance-FS - Storage Intelligence & File Forensics

```
██╗    ██╗██╗███╗   ██╗██╗  ██╗ █████╗ ███╗   ██╗ ██████╗███████╗      ███████╗███████╗
██║    ██║██║████╗  ██║██║  ██║██╔══██╗████╗  ██║██╔════╝██╔════╝      ██╔════╝██╔════╝
██║ █╗ ██║██║██╔██╗ ██║███████║███████║██╔██╗ ██║██║     █████╗  █████╗█████╗  ███████╗
██║███╗██║██║██║╚██╗██║██╔══██║██╔══██║██║╚██╗██║██║     ██╔══╝  ╚════╝██╔══╝  ╚════██║
╚███╔███╔╝██║██║ ╚████║██║  ██║██║  ██║██║ ╚████║╚██████╗███████╗      ██║     ███████║
 ╚══╝╚══╝ ╚═╝╚═╝  ╚═══╝╚═╝  ╚═╝╚═╝  ╚═╝╚═╝  ╚═══╝ ╚═════╝╚══════╝      ╚═╝     ╚══════╝
                    STORAGE INTELLIGENCE & FILE FORENSICS FOR WINDOWS
```

<p align="center">
  <a href="https://github.com/Ghenghis/Winhance-FS/releases"><img src="https://img.shields.io/github/v/release/Ghenghis/Winhance-FS?style=for-the-badge&logo=github" alt="Release"></a>
  <a href="https://github.com/Ghenghis/Winhance-FS/blob/main/LICENSE.txt"><img src="https://img.shields.io/github/license/Ghenghis/Winhance-FS?style=for-the-badge" alt="License"></a>
  <a href="https://github.com/Ghenghis/Winhance-FS/stargazers"><img src="https://img.shields.io/github/stars/Ghenghis/Winhance-FS?style=for-the-badge" alt="Stars"></a>
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=for-the-badge&logo=dotnet" alt=".NET 9">
  <img src="https://img.shields.io/badge/Rust-Backend-DEA584?style=for-the-badge&logo=rust" alt="Rust">
</p>

---

**Winhance-FS** is a fork of [Winhance](https://github.com/memstechtips/Winhance) by memstechtips. It keeps
everything stock Winhance does (software install/removal, Optimize, Customize, Advanced Tools) and adds a
**File Manager** section for answering *"Where did my disk space go?"* and getting it back: a dual-pane browser,
**instant search across whole drives** (a Rust engine that reads the NTFS file table directly), batch rename, a
folder organizer, space recovery and a duplicate finder, plus an **Environment Doctor** for PATH and environment
variables and **Forensics** tools (hidden streams, encrypted or disguised files, previous versions, Recycle Bin
recovery), all with previews, confirmations and undo. The **Projects** tab knows drives and projects by what they are
and not by their letter, and is the one place where changes proposed by you or an AI assistant are reviewed, run and
undone. A standalone **MCP server** brings all of it to AI assistants such as Claude; it can propose, never change.

> **Illustrated guide:** [`docs/index.html`](docs/index.html) is the full user guide for 2.0, with a screenshot of
> every feature, colour legends, diagrams and step-by-step instructions. Download or clone the repository and open
> it in a browser; it works offline (no web fonts, scripts from other sites or trackers). Start with
> [Getting started](docs/guide/getting-started.html) or [What's new in 2.0](docs/landing.html). When GitHub Pages
> serves the `docs` folder, the same pages are at `https://ghenghis.github.io/Winhance-FS/`.

---

## Screenshots

All screenshots come from the automated end-to-end test sweep (`tests/e2e/`) running the real app. File
operations use a throwaway sandbox folder; the Environment Doctor runs on a **demo environment snapshot**
(`tests/e2e/demo-environment.json`, a fictional `C:\Users\Demo` machine) so no real variables are shown. Pictures
of whole drives are cropped so no personal paths show. The [illustrated guide](docs/index.html) has every picture
with its explanation, in light and dark.

### New in 2.4: Projects

| Assistants: connect or repair with one press | Agents: who works on what, and what is stuck |
|:---:|:---:|
| ![Assistants](docs/images/projects-assistants.png) | ![Agents](docs/images/projects-agents.png) |
| **Repairs: every step before it happens, with undo** | **Drive library: drives by what they are, not by letter** |
| ![Repairs](docs/images/projects-repairs.png) | ![Drive library](docs/images/projects-drives.png) |
| **Projects: copies, and work that exists only once** | **Path fixes: what still names the old folder** |
| ![Projects](docs/images/projects-copies.png) | ![Path fixes](docs/images/projects-paths.png) |
| **Access problems: why a file will not save** | **Storage plan: what can go, what is protected** |
| ![Access problems](docs/images/projects-access.png) | ![Storage plan](docs/images/projects-storage.png) |
| **Drive care: health, speed, eject, backup guards** | **Tools and builds: versions, gates, exports** |
| ![Drive care](docs/images/projects-drive-care.png) | ![Tools and builds](docs/images/projects-tools.png) |
| **Evidence: which results still hold** |  |
| ![Evidence](docs/images/projects-evidence.png) |  |

The pictures come from the automated page check (`tests/Winhance.PageCheck`) with a made-up project and made-up drives.
Everything on this tab: [docs/guide/projects.html](docs/guide/projects.html).

### New in 2.0

| Drive Atlas: every drive coloured by kind of file | Search inside files, with OCR of pictures and scans |
|:---:|:---:|
| ![Drive Atlas](docs/images/drive-atlas.png) | ![Search inside files](docs/images/inside-files.png) |
| **Activity: what changed** | **Deleted Files: what can still come back** |
| ![Activity](docs/images/activity.png) | ![Deleted Files](docs/images/forensics-deleted-files.png) |
| **Command palette (Ctrl+K)** | **Space map coloured by kind** |
| ![Command palette](docs/images/command-palette.png) | ![Space map](docs/images/space-map.png) |
| **Memory Cleaner** | **Memory history and leaks** |
| ![Memory Cleaner](docs/images/memory-overview.png) | ![Memory history](docs/images/memory-history.png) |
| **Help in place, every tab and shortcut** | **Drive bars and file icons by kind** |
| ![Help panel](docs/images/help-panel.png) | ![Drive bars](docs/images/drive-bars.png) |

### Stock Winhance pages (kept, rebranded "Winhance-FS by Ghenghis")

| Software & Apps | Optimize |
|:---:|:---:|
| ![Software & Apps](docs/images/stock-software-apps.png) | ![Optimize](docs/images/stock-optimize.png) |
| **Customize** | **Settings** |
| ![Customize](docs/images/stock-customize.png) | ![Settings](docs/images/stock-settings.png) |

### New: File Manager

| File Browser — dual pane, copy/move between panes | Right-click menu |
|:---:|:---:|
| ![File Browser](docs/images/file-browser.png) | ![Context menu](docs/images/file-browser-context-menu.png) |
| **Search — instant results while you type** | **Search — query syntax, deleted files marked** |
| ![Search](docs/images/search.png) | ![Search syntax](docs/images/search-syntax.png) |
| **Rename validation (invalid names rejected)** | **Delete asks first and uses the Recycle Bin** |
| ![Rename validation](docs/images/file-browser-rename-validation.png) | ![Delete confirmation](docs/images/file-browser-delete-confirm.png) |
| **Batch Rename — live preview** | **Batch Rename — regex rule** |
| ![Batch Rename preview](docs/images/batch-rename.png) | ![Batch Rename regex](docs/images/batch-rename-regex.png) |
| **Smart Organizer — preview before moving** | **Smart Organizer — strategies** |
| ![Smart Organizer preview](docs/images/smart-organizer.png) | ![Smart Organizer strategies](docs/images/smart-organizer-strategies.png) |
| **Space Recovery — treemap, clean temp files, relocate AI models** | **Duplicates — identical files grouped in sets** |
| ![Space Recovery](docs/images/space-recovery.png) | ![Duplicates](docs/images/duplicates.png) |
| **Duplicates — keep rule marks the extra copies** | |
| ![Duplicates marked](docs/images/duplicates-marked.png) | |

### New: Environment Doctor (environment variables and PATH)

| Problems — severity, scope, proposed fix | Repair preview — backed up, verified, auto-rollback |
|:---:|:---:|
| ![Environment Doctor problems](docs/images/env-problems.png) | ![Repair preview](docs/images/env-repair-preview.png) |
| **PATH — every entry with status** | **Command conflicts — which copy runs** |
| ![PATH entries](docs/images/env-path.png) | ![Command conflicts](docs/images/env-commands.png) |
| **All variables — secrets always hidden** | **Backups — restore any point** |
| ![All variables](docs/images/env-variables.png) | ![Backups](docs/images/env-backups.png) |

### New: Forensics (sandbox test files)

| Hidden streams — download markers, hidden data, hidden programs | Content check — encrypted (ransomware) and disguised files |
|:---:|:---:|
| ![Hidden streams](docs/images/forensics-streams.png) | ![Content check](docs/images/forensics-content.png) |
| **Previous versions — Windows snapshots per drive** | **Recycle Bin — search and restore** |
| ![Previous versions](docs/images/forensics-versions.png) | ![Recycle Bin](docs/images/forensics-recycle-bin.png) |

---

## What's different from stock Winhance

| Area | Stock Winhance | Winhance-FS |
|------|----------------|-------------|
| **File Manager section** | — | New: File Browser, Search, Batch Rename, Smart Organizer, Space Recovery, Environment Doctor, Duplicates, Forensics |
| File search | — | Rust engine: whole NTFS drives read from the Master File Table (6 million files in about 6 s on a fast SSD), other drives and folders scanned; results while you type (tens of milliseconds); words, wildcards, path terms, exclusions, `ext:` and `file:`/`folder:` filters; sort by name match, size or date; index saved and reloaded |
| AI assistants | — | `Winhance-FS-MCP.exe`: a read-only MCP server (search by name and inside files, recent changes, largest files, duplicates, hidden streams, content check, previous versions, Recycle Bin, deleted files, memory status) for Claude Desktop, Claude Code, VS Code, Windsurf, Cursor |
| Dual-pane browser | — | F5/F6 copy/move between panes, Explorer-compatible cut/copy/paste, F2 rename with validation, Recycle Bin delete, right-click menu |
| Batch rename | — | 8 rule types, live preview, conflict detection, undo of the last batch |
| Folder organizer | — | By type / date / project / size / AI category, preview before moving, undo |
| Space recovery | — | Finds temp files, AI model folders (LM Studio, Ollama, Hugging Face) and package caches; cleans old temp files; **relocates model folders to another drive** and leaves a link so the apps keep working |
| Duplicate finder | — | Size → quick hash → SHA-256; keep rules (newest, oldest, shortest path, first folder); never follows junctions or counts hard links; every copy re-verified before it goes to the Recycle Bin |
| Forensics | — | Hidden NTFS streams (Mark of the Web, hidden data, programs hidden in streams) with preview and removal; content check for encrypted (ransomware) and disguised files by header and entropy; previous versions from Windows snapshots; Recycle Bin search and restore; deleted files from the drive table, recovered to another drive |
| Environment variables / PATH | — | Environment Doctor: detects 45 kinds of problems, command conflicts and runtime homes; previewed repairs with backup, verification and automatic rollback |
| Updates | Checks memstechtips/Winhance | Checks this repository's releases; version history and rollback |
| Other tooling | — | Python CLI and AI agents (`src/nexus_cli`, `src/nexus_ai`) and an earlier Python MCP server (`src/nexus_mcp`): separate, experimental components |
| Software & Apps, Optimize, Customize, Advanced Tools | ✔ | Unchanged from upstream apart from small fixes |

---

## Requirements

- Windows 10 or 11, x64
- [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) for the framework-dependent
  portable zip (the self-contained builds include it)
- Administrator rights (Winhance asks on start, as stock Winhance does)

---

## Installation

Download from [GitHub Releases](https://github.com/Ghenghis/Winhance-FS/releases):

| File | What it is |
|------|------------|
| `Winhance-FS-Setup-vX.Y.Z.exe` | Installer with Start Menu entry and uninstaller |
| `Winhance-x64-Portable-vX.Y.Z.zip` | Self-contained portable — unzip and run `Winhance.exe` |
| `Winhance-x64-FrameworkDependent-Portable-vX.Y.Z.zip` | Smaller portable; needs the .NET 9 Desktop Runtime |
| `Winhance-FS-MCP-x64-vX.Y.Z.zip` | MCP server for AI assistants, one exe ([setup](docs/MCP.md)) |

Each file has a `.sha256` next to it. Check a download with:

```powershell
(Get-FileHash .\Winhance-x64-Portable-vX.Y.Z.zip -Algorithm SHA256).Hash
```

**The files are not code-signed.** Windows SmartScreen may say "Windows protected your PC" the first time you run
one: choose **More info**, then **Run anyway**, after the SHA-256 above matches the `.sha256` file from the release
page. More in [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md).

To build it yourself: `dotnet build Winhance.sln`, or `scripts/release.ps1 -Version X.Y.Z` for a portable zip
in `artifacts/release/`.

> **Note:** This project is in active development. See [CHANGELOG.md](CHANGELOG.md) for what changed in each
> release.

---

## Credits and support

Winhance-FS is built on [Winhance](https://github.com/memstechtips/Winhance) by **memstechtips**. If stock
Winhance is useful to you, please support its developer:

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/memstechtips)
[![PayPal](https://img.shields.io/badge/PayPal-00457C?style=for-the-badge&logo=paypal&logoColor=white)](https://paypal.me/memstech)

---

## Features Overview

| Status | Meaning |
|--------|---------|
| ✅ **Available** | In the app, end-to-end tested |
| ⚠️ **Backend only** | Implemented in the backend or CLI; no UI in the app yet |
| 🚧 **Planned** | Not implemented yet |

| Area | Status |
|------|--------|
| [File Browser](#file-browser--available) | ✅ Available |
| [Search](#search--available) (Rust engine, NTFS file table) | ✅ Available |
| [Search inside files](#search-inside-files--available) (documents, PDFs, OCR of pictures and scans) | ✅ Available |
| [Activity](#activity--available): what changed on your drives | ✅ Available |
| [Batch Rename](#batch-rename--available) | ✅ Available |
| [Smart Organizer](#smart-organizer--available) | ✅ Available |
| [Space Recovery](#space-recovery--available) | ✅ Available |
| [Environment Doctor](#environment-doctor--available) (environment variables and PATH) | ✅ Available |
| [Undo / transaction log](#undo-and-safety) | ✅ Available (rename and organize) |
| [Duplicate Finder](#duplicate-finder--available) | ✅ Available |
| [Forensics](#forensics--available): hidden streams, content/entropy check, previous versions, Recycle Bin restore, deleted files from the drive table | ✅ Available |
| [AI model relocation](#space-recovery--available) | ✅ Available (Space Recovery → Relocate Selected) |
| [Projects](docs/guide/projects.html): drives by identity, copies and unique work, path fixes, access problems, verified copies, storage plans, repairs with undo, agents, assistants | ✅ Available |
| [MCP server for AI assistants](#mcp-server-for-ai-assistants--available) | ✅ Available (`Winhance-FS-MCP.exe`) |
| [Memory Cleaner](#memory-cleaner--available): free RAM, end hung programs, stop stuck services | ✅ Available (Advanced Tools) |

---

## File Browser ✅ Available

A dual-pane browser in the **File Manager** section of Winhance.

| Action | How |
|--------|-----|
| Open file / enter folder | Double-click or **Enter** |
| Go up / back | **Backspace**, or the ↑ and ← buttons |
| Copy / move selection to the other pane | **F5** / **F6** |
| Cut, copy, paste | **Ctrl+X**, **Ctrl+C**, **Ctrl+V** (works with Windows Explorer in both directions) |
| Rename | **F2** (invalid names are rejected before anything changes) |
| Delete | **Del** — asks first and sends items to the Recycle Bin |
| New folder | **Ctrl+Shift+N** |
| Refresh | **Ctrl+R** |
| Properties | **Alt+Enter** |
| Undo the last copy, move, paste, rename, new folder or delete | **Ctrl+Z** or the **Undo** button (its tooltip says what it undoes) |
| Tabs | **Ctrl+T** new, **Ctrl+W** close (or middle-click), **Ctrl+Tab** / **Ctrl+Shift+Tab** switch, **Ctrl+Shift+T** reopen; restored at start-up |
| Path bar | Click a folder to open it, its **›** to pick a subfolder; **Ctrl+L** / **Alt+D** / **F4** to type a path |
| Back / Forward / Up | **Alt+Left** / **Alt+Right** / **Alt+Up** |
| Filter the pane, hidden items, preview | **Ctrl+F**, **Ctrl+H**, **Alt+P** |
| Copy the selected paths (or the folder's) | **Ctrl+Shift+C**; "Copy as quoted path" in the menu |
| Open a terminal or VS Code here | Right-click → **Open terminal here** (Windows Terminal or PowerShell) / **Open in VS Code** |
| Everything above | Right-click menu, or **Ctrl+K** and a few letters of its name |

**Command palette (Ctrl+K)**, on any File Manager tab: type part of an action's name and press **Enter**. It finds
the start of words ("new f"), initials ("nf" for New Folder), other words for it ("trash" for Delete) and letters in
order. It reaches every File Browser action (with its shortcut shown, so you learn it), every tab and Forensics
section ("deleted files"), your Quick Access folders, a typed path (`C:\Projects`, `%USERPROFILE%`; a file opens its
folder with the file selected), and otherwise offers to search all files for the text. Actions you use come first;
**Esc** closes it. **Ctrl+Shift+P** works too.

Multi-select with **Ctrl**/**Shift**. Copies and moves run in the **Transfers** panel with progress, pause and
cancel. When a name already exists you choose **Replace** (the old file goes to the Recycle Bin), **Keep both**
(`name (1).ext`) or **Skip**; nothing is ever overwritten in place. Pasting a folder into itself is refused, and
moving a folder to another drive copies first and removes the source only after the copy is verified.

**Quick search from any app:** press **Ctrl+Alt+Space** (if another program owns it, Win+Alt+Space or
Ctrl+Alt+Shift+F; the File Browser shows which) and type part of a name. Enter opens, Ctrl+Enter shows it in
Explorer. It uses the saved search index (Search tab, Build Index). **Ctrl+S** (or the pin button) saves the search
in the File Browser's **Quick Access**, where one click runs it again.

---

## Search ✅ Available

The **Search** tab finds any file or folder by name on whole drives, with results while you type.

| Step | What happens |
|------|--------------|
| **Build Index** | Tick drives and/or add folders. NTFS drives are read straight from the drive's Master File Table, the way "Everything" does it: about 6 seconds for 6 million files on a fast SSD, with every file's size and date and every name of a hard-linked file. Other drives (FAT32, exFAT, network, cloud) and added folders are scanned folder by folder, never following junctions or links. Read-only. The index is saved to `%LOCALAPPDATA%\Winhance-FS\search-index.bin` and loaded the next time you open the tab. |
| **Type** | Results update as you type, typically in tens of milliseconds across millions of files. The best name matches come first: exact name, then names that start with the text, then names where it starts a word. |
| **Open** | Enter or double-click opens the item; **Open Location** shows it in Explorer; **Copy Path**. Items deleted or moved since the index was built are greyed and marked. |

| Query | Finds |
|-------|-------|
| `tax 2024` | names containing both words (any order, any case) |
| `"annual report"` | the exact phrase |
| `*.iso`, `IMG_????.jpg` | wildcard match on the whole name |
| `projects\ readme` | `readme` in any path containing `projects\` |
| `report !draft` | excludes names containing `draft` |
| `ext:pdf;docx` | only those types |
| `file:` / `folder:` | only files / only folders |
| `size:>1gb`, `size:<10kb`, `size:10mb..2gb`, `size:empty` | by size (folders by the total size of everything inside) |
| `dm:today`, `dm:yesterday`, `dm:thisweek`, `dm:7d`, `dm:>30d` | modified today, ..., in the last 7 days, more than 30 days ago |
| `dm:2024`, `dm:2024-03`, `dm:>2024-01-15`, `dm:2024-01..2024-06` | modified in, after or between dates |
| `regex:^IMG_\d+\.jpe?g$`, `!regex:copy` | the name matches (or does not match) a regular expression |

Sort by **Largest first** or **Newest first** with an empty box to list the biggest or latest files on every
indexed drive (`folder:` with **Largest first** lists the biggest folders). Folder results show the total size of
everything inside.

**Live updates:** whole NTFS drives indexed from their drive table (run Winhance-FS as Administrator) stay up to
date by themselves from the NTFS change journal: new, renamed, moved and deleted files show up within seconds,
and changes made while the app was closed are picked up at the next start. The Search tab says which drives are
live, and why others are not. Live updates need the drive's NTFS change journal (Windows keeps one on system drives;
if it was not available when the drive was indexed, rebuilding helps only once it is). Folders and other drives are
updated by building the index again.

---

## Search inside files ✅ Available

**Search → Inside files** finds files by the words in them, in folders you choose (**Add My Folders** adds
Documents, Desktop, Downloads and Pictures). It reads:

- text, notes and code (over 100 kinds), HTML, RTF, Markdown, CSV, JSON, XML and logs;
- Word, Excel, PowerPoint, OpenDocument and EPUB files;
- PDFs, and **scanned PDFs, photos and screenshots with Windows' own OCR**, on this PC (nothing is uploaded). OCR uses
  the languages of your Windows profile that have OCR installed; the panel lists them.

All words must appear (in the file or its name); `"quotes"` find an exact phrase; a word of 3+ letters also finds
longer words that start with it. Filter by kind (documents, PDF, pictures, text and code, web pages). Each result
shows the text around the match; double-click opens the file, and **Show in Folder** / **Open in File Browser** go to
it. **Build Index** shows progress and can be cancelled; later builds read only new and changed files, so updating is
quick. Read-only: files are only read; online-only OneDrive (and other cloud) files are skipped, never downloaded;
links, app data, `.git`, `node_modules` and build output folders are not entered. The index is saved to
`%LOCALAPPDATA%\Winhance-FS\content-index.bin`. Ctrl+K → "Search Inside Files" opens the panel.

---

## Activity ✅ Available

The **Activity** tab answers "what changed?": files created, changed, renamed, moved or deleted on the drives that
live updates keep (see Search), newest first, with the time, folder, size and, for renames and moves, the old name or
folder. Show the last hour, today, the last 7 or 30 days; only new, changed, renamed/moved or deleted files; filter by
name or folder. Double-click (or Enter) opens a file; **Show in Folder** selects it in Explorer; **Open in File
Browser** opens its folder in the app. The list refreshes by itself while the tab is open.

- **Only my files** (on by default) hides Windows, program, app-data and temporary files, so a download, a saved
  document or a renamed photo is not buried under the churn of the system.
- A file written many times while it is open is one event; writes a moment after it was created are part of it.
- Changes made while the app was closed are replayed from the change journal at the next start, with their real
  times. Activity is kept for 30 days, next to the search index (`search-index.activity.jsonl`).
- When live updates are off, the tab says why instead of showing an empty list.

---

## Batch Rename ✅ Available

Rename many files at once with a live preview that updates as you type.

| Rule | Options |
|------|---------|
| Find & Replace | Plain text or regular expression, match case |
| Add Text | Prefix, suffix or at a character index |
| Remove Text | Remove every match of a regular expression |
| Counter | Start, step, digits, separator, prefix or suffix |
| Change Case | lower, UPPER, Title, Sentence, tOGGLE |
| Change Extension | New extension for every file |
| Date | File modified, file created or current date, any .NET date format |
| Regex | Pattern → replacement |

Rules apply in order and can be reordered. Conflicts are flagged in the preview before anything is renamed,
and **Undo Last Batch** restores the original names.

---

## Smart Organizer ✅ Available

Sorts a folder's files into category subfolders.

- **Strategies:** by file type, date, project, size or AI category
- **Preview first:** Analyze shows every category, file count and destination before anything moves
- **Destination:** subfolders in the same folder, or **Move to** another folder
- **Undo:** restores every file and removes the folders it created

---

## Space Recovery ✅ Available

Finds space you can get back on a drive:

| Location | Action |
|----------|--------|
| Windows temporary files | **Clean** — files older than 24 hours, skipping files in use, after confirmation |
| LM Studio, Ollama and Hugging Face model folders | **Relocate Selected** — moves one folder to a drive you pick (checks free space, copies and verifies before removing the original) and leaves a link at the old path; **Move Back** returns it |
| NuGet, Cargo, npm and pip package caches | **Review** — reported only, never deleted by the app |

Results show size and file count for each location, plus a treemap.

**Cleanup suggestions** list installers in Downloads untouched for 30 days, temporary items nothing wrote to for
a week, caches programs rebuild, crash dumps, and files of 1 GB or more not modified for a year (from the search
index). Nothing is removed until you tick items and choose **Send to Recycle Bin**; only old temporary items and
crash dumps are ticked for you, and Undo in the File Browser brings everything back.

**Space map** shows a drive or folder as a treemap from the search index (no disk scan): double-click to go into
a folder, and send what you don't need to the Recycle Bin. **Colour by** kind of file, age, copies (same name and
size elsewhere, 1 MB or more) or safe to clean (temporary files and caches); tick **Rings** to see it as a
sunburst, with what each item holds in the outer ring.

**Drive Atlas** shows every indexed drive as one coloured bar: documents, pictures, video, music, archives, code,
apps, disk images, data, fonts, system files and the rest, each with its size, share and file count. Click a
colour to see that kind's file types with their size, count, largest and newest file; **List files in Search**
shows the files themselves, **Copy as CSV** gives the table. It reads the search index, so it appears at once
(about a tenth of a second for five million files) and never scans the disk. Windows' own Storage page rescans
for minutes and shows a handful of fixed categories.

---

## Environment Doctor ✅ Available

The **Environment** tab in File Manager diagnoses and repairs Windows environment variables and PATH, for
the current user and the whole system. Scanning is read-only; nothing changes until you review the
fixes and choose **Fix Selected**.

| Area | What it finds |
|------|---------------|
| **PATH** (User and System) | Folders that no longer exist, duplicates (including `%VAR%` vs expanded forms and User copies of System entries), quotes, stray spaces, empty `;;` entries, relative paths, files listed as folders, undefined `%VARIABLES%`, folders with no programs, user-writable folders in the System PATH, missing essential Windows folders (`system32`, `Wbem`, PowerShell, OpenSSH), length over legacy limits |
| **Registry type** | Values with `%VARIABLES%` stored as `REG_SZ`, so Windows never expands them (a classic cause of "command not found") |
| **Command conflicts** | Which copy of `python`, `node`, `java`, `git`, `dotnet`, `go`, `cargo` and 20 more actually runs, every shadowed copy with its version, the Microsoft Store `python` alias hiding a real install, Windows commands (`find`, `sort`, `curl`, `tar`, `ssh`) shadowed by Git/MSYS/conda tools. **Make this run** moves the folder you choose ahead. |
| **Runtime homes** | `JAVA_HOME`, `JDK_HOME`, `GOROOT`, `ANDROID_HOME`/`ANDROID_SDK_ROOT`, `CUDA_PATH`, `DOTNET_ROOT`, `MAVEN_HOME`, `GRADLE_HOME`, `NVM_*` and more: missing folder, pointing at `in`, invalid layout, a different install than the one on PATH, with a suggested replacement found on disk |
| **Developer pitfalls** | Global `PYTHONHOME`/`PYTHONPATH`, `NODE_ENV`, `_JAVA_OPTIONS`/`JAVA_TOOL_OPTIONS`, `PY_PYTHON` naming a Python that is not installed, conda folders on the global PATH, conflicting SDK pairs (`CUDA_PATH` vs `CUDA_HOME` …), User values overriding System ones, manual `PATH_BACKUP` copies, Linux-style `/paths` |
| **Core variables** | `ComSpec`, `windir`, `OS`, `PATHEXT` (missing `.EXE` etc.), `PSModulePath`, `TEMP`/`TMP` missing or not writable |
| **Security** | `SSLKEYLOGFILE` (TLS keys written to disk), passwords, tokens and API keys stored as plain variables (values are always hidden in the app and in reports) |

**Repairs are safe by construction:** only unambiguous fixes are pre-selected; every fix is previewed; a full
backup (JSON + double-clickable `.reg`) is saved first; the plan refuses anything that would empty the System
PATH, drop `system32`, delete core variables or exceed Windows limits; if another program changed a value since
the scan, nothing is written; every value is read back after writing and **all changes roll back
automatically** on any mismatch; running programs are notified (`WM_SETTINGCHANGE`). Any backup can be restored
from the **Backups** section, and a restore is itself backed up. **Export Report** saves a shareable text report
with secrets hidden.

---

## Duplicate Finder ✅ Available

The **Duplicates** tab finds files with identical content in one or more folders.

| Step | What happens |
|------|--------------|
| **Find Duplicates** | Files are grouped by size, then a quick hash (start and end of the file), then confirmed with SHA-256. Junctions and symbolic links are never followed, overlapping folders list a file once, and hard links (one file with two names) are not reported — so a file is never shown as its own duplicate. Filters: minimum size, file types, hidden files. With **Use the search index**, sizes come from the index, so whole drives are searched without listing them first (no folder listed: every indexed drive). |
| **Mark the Others** | A keep rule picks one copy per set — newest, oldest, shortest path, or the copy in the first folder you listed — and marks the rest. Tick or untick copies by hand. |
| **Delete Marked** | Asks first. Right before each delete the file is re-checked: it must still exist, not be a hard link to the kept copy, and match the kept copy byte for byte (SHA-256). A set always keeps at least one copy. Files go to the Recycle Bin. |

---

## Forensics ✅ Available

The **Forensics** tab inspects a file or folder. All checks are read-only; removing or restoring always asks.

| Section | What it does |
|---------|--------------|
| **Hidden Streams** | Lists NTFS alternate data streams, which Explorer never shows: *download markers* (Zone.Identifier, with the site a file came from), metadata written by Windows and sync apps, *unrecognized hidden data*, and *Windows programs hidden inside a stream* (a malware trick). Shows the first bytes of any stream. **Remove Selected** deletes streams without touching the file; removing a download marker is the same as **Unblock** in file Properties. |
| **Content Check** | Reads each file's header and measures its entropy (randomness, 0–8 bits per byte). Flags **programs disguised as documents** (`holiday.jpg` that is really an `.exe`), **likely encrypted** files — a `.docx`, `.pdf` or `.txt` with no valid header and random content, or a known ransomware extension — and **wrong extensions** (a `.png` that is really a JPEG). |
| **Previous Versions** | Lists earlier copies of a file or folder kept in Windows snapshots (Volume Shadow Copies, made by System Restore and backups), one row per distinct version, compared with the current file. **Restore a Copy** saves it next to the original; **Replace Current** asks first. Shows which drives have snapshots and opens **System Protection** to turn them on. |
| **Recycle Bin** | Lists deleted items for every drive with original location, date and size; filter by name; **Restore** puts items back where they were (recreating the folder), **Restore To** puts them elsewhere. Never overwrites an existing file. |
| **Deleted Files** | Files deleted for good (Shift+Delete, an emptied Recycle Bin) whose entries are still in an NTFS drive's file table (MFT), newest first, with the folder they were in, size, date and whether they can come back: **Recoverable**, **Partly recoverable** (some of the space now holds other files or reads back blank), **Erased by the drive**, **Overwritten** or **Cannot recover** (compressed or encrypted files). **Recover To...** copies the ticked files to a folder on another drive and never overwrites. Needs Administrator rights; read-only on the scanned drive. |

**About SSDs:** after a delete, Windows tells an SSD the space is free (TRIM) and most SSDs erase it within
seconds. Deleted Files says so instead of handing back a file of blank bytes. Recovery works best on hard
drives, USB sticks and memory cards, and right after the delete. Files with an earlier copy in Windows snapshots
can also be found in **Previous Versions**.

**Recover while the drive is idle.** When no program has files open on the drive (a USB stick, a memory card, a
second disk), Winhance locks it while it copies, so nothing else can write over the freed space, and the status line
says the drive was locked. Windows does not allow locking a drive in use, such as the system drive. There, recovery
checks the drive's allocation map before and after the copy and discards a copy whose space changed. Space taken and
freed again in between cannot be seen, so the status line says the copy was made while the drive was in use: check
such files. A Windows snapshot (Volume Shadow Copy) does not help here, because it keeps only space in use, never
free space.

---

## Memory Cleaner ✅ Available

**Advanced Tools → Memory Cleaner.** The memory map Sysinternals RAMMap shows, live: in use, modified, standby
cache by priority, free, compressed, committed, file cache and kernel pools.

**Clean memory.** **Quick Clean** (trim every program's working set, purge the low-priority standby cache: safe any
time) or **Deep Clean**, which also flushes the system file cache and the modified list, purges the whole standby
cache, combines identical pages and flushes the registry cache. Or tick operations and **Clean Selected**. The
result says how much memory became available and how much was emptied (Windows counts the standby cache as
available, so purging it shows up as "emptied"), with every step's time. **Clean automatically** runs a quick
clean when available memory falls below a threshold (5 to 40%, at most every 5 minutes, while the app is open).

**What to clean.** **Find What to Clean** lists, biggest first: programs whose window is not responding,
suspended background apps still holding memory, background programs with no window that used no CPU while
measured (trim them), many copies of one program (browser helpers, WebView2), services stuck starting or
stopping, and a large modified list or standby cache when little memory is empty. **Apply** one or **Apply All**.

**Processes.** Every process from one kernel snapshot: memory, memory in RAM, CPU, not responding (the windows
Alt+Tab shows, as Task Manager decides it), suspended, Efficiency mode, the services it hosts. Filter (most
memory, not responding, suspended, background, apps) and search by name, window title, PID or service. Select any
number and **Trim Memory**, **End Process**, **End Process Tree** or **Efficiency Mode**; or **End All Not
Responding**, **Trim All Background**, **Restart Explorer**.

**Is it safe to end?** Each process and service has a coloured answer: **Safe to end** (green: nothing is lost
and it starts again when needed), **Ask first** (amber: open work or a feature is lost until it starts again),
**Windows needs it** (red) or **Unknown** (grey: not in the knowledge base, never called safe). The row's tooltip
says what it is, who makes it, what stops working and how to undo it. The knowledge base ships with the app: 327
common programs and every Windows 11 service (`docs/KNOWLEDGE_BASE.md` lists its sources and how to update it).

**Services.** Every service with its state, start type, process and memory. **Stop**, **Restart**, and **Force
Stop**, which ends the process of a service that does not stop in time, only when that process runs this service
alone and was seen as its process while the service ran (a process ID reported while a service starts or stops is
not reliable). A service stuck starting that never ran is left to Windows, which gives up on it by itself.

**History and Leaks.** While Winhance is open, it records in the background, hidden and silent (no window, console
or question), every 30 seconds: memory, CPU, handles, threads and GPU memory of the programs that hold memory or are
growing, plus the system's memory and kernel pools. It is kept for 7 days in small daily files (about 11 MB a week,
in `%LOCALAPPDATA%\Winhance-FS\memory-history`); on battery, samples wait in memory and are written once the PC is
plugged in. The **History and Leaks** section charts any program over the last hour, 6 hours, 24 hours or 7 days,
and lists **leaks found by measurement**: a program whose memory or handle count grows steadily (along a straight
line, almost without drops) for 25 minutes or more, or kernel pools that keep growing (usually a driver leak). A
program in normal use, such as a browser, rises and falls and is not called a leak. The Overview mentions a leak
when one is found. One switch turns recording off. A sample costs a few milliseconds (one kernel snapshot; no
process is opened). Growth is judged only on continuous recording: a gap (the app was closed) starts a new run, so
levels that differ between sessions are never read as a leak.

The page moves with what it measures: the memory bar's coloured parts glide to their new sizes at each refresh and
grow in when the map is redrawn, long operations fill a gradient progress bar, sections slide into place, and the
process and history lists show memory as bars. All motion stops when Windows' animation effects are off.

Ending or stopping always asks first and lists what it will end. Processes Windows cannot run without (csrss,
wininit, lsass, services, smss, winlogon, the window manager and a few more) are never ended: ending one stops
Windows with a blue screen, and they are refused before anything is asked. Purging needs Administrator rights,
which Winhance has.

---

## MCP server for AI assistants ✅ Available

`Winhance-FS-MCP.exe` (one self-contained file from the release zip) is a
[Model Context Protocol](https://modelcontextprotocol.io) server with 36 tools for Claude Desktop, Claude Code, Codex, VS Code,
Windsurf, Cursor and other assistants:

- **Find and inspect:** search by name and inside files, recent changes, what takes the space, duplicates, hidden streams, disguised files,
  previous versions, deleted files, memory.
- **Work with projects:** where a project is now whatever letter its drive has, who works on it, why a file will not save, which copy holds
  work that exists only once, what a move left behind, whether a test has to run again.
- **Ready-made workflows** (MCP prompts): start work, move a project to another drive, free space safely, hand over to another PC...

It never changes, moves or deletes your files. An assistant can only **propose**; you see every step in the app, approve or reject it, and
can undo it. It makes no network connection. Results can include file names, paths, hashes, original paths of deleted items and the
download source URLs that Windows records on downloaded files.

Connect an assistant with one press in **File Manager → Projects → Assistants**, or by hand:

```json
{ "mcpServers": { "winhance-fs": { "command": "C:\\Tools\\Winhance-FS-MCP\\Winhance-FS-MCP.exe" } } }
```

Setup for each client, the tools and troubleshooting: [docs/MCP.md](docs/MCP.md).

---

## Undo and safety

- Batch rename and organize operations are recorded and can be undone from the app.
- Deletes go to the Recycle Bin; nothing is permanently deleted without a confirmation that says so. Network
  and removable drives have no Recycle Bin: the File Browser asks for a permanent delete there by name, and
  Cleanup, Space Map and Duplicate Finder keep the files instead. Every such action is listed in
  [docs/DESTRUCTIVE_ACTIONS.md](docs/DESTRUCTIVE_ACTIONS.md). The Forensics tab can restore Recycle Bin items and earlier versions from Windows snapshots.
- The clipboard follows the Windows convention (copy vs. move), so files cut or copied in Explorer
  behave the same when pasted into Winhance, and vice versa.

---

## Architecture

```
┌─────────────────────────────────────────────────────────────────────────────────┐
│                           WINHANCE-FS ARCHITECTURE                              │
├─────────────────────────────────────────────────────────────────────────────────┤
│                                                                                 │
│  ┌─────────────────────────────────────────────────────────────────────────┐    │
│  │  PRESENTATION LAYER (C# WPF)                                            │    │
│  │  ├── File Manager Views                                                  │    │
│  │  ├── Batch Rename UI                                                     │    │
│  │  ├── Smart Organizer, Space Recovery, Duplicates                         │    │
│  │  ├── Environment Doctor, Forensics                                       │    │
│  │  └── Settings & Configuration                                            │    │
│  └─────────────────────────────────────────────────────────────────────────┘    │
│                                    │                                            │
│                                    ▼                                            │
│  ┌─────────────────────────────────────────────────────────────────────────┐    │
│  │  SERVICE LAYER (C# Infrastructure)                                       │    │
│  │  ├── FileManagerService                                                  │    │
│  │  ├── BatchRenameService                                                  │    │
│  │  ├── OrganizerService                                                    │    │
│  │  ├── DuplicateFinderService, ForensicsService                            │    │
│  │  ├── EnvironmentDoctorService (+ registry / snapshot stores)             │    │
│  │  └── NexusIndexerService (Rust engine, JSON over FFI)                    │    │
│  └─────────────────────────────────────────────────────────────────────────┘    │
│                                    │                                            │
│                                    ▼                                            │
│  ┌─────────────────────────────────────────────────────────────────────────┐    │
│  │  DOMAIN LAYER (C# Core)                                                  │    │
│  │  ├── Interfaces (IFileManagerService, etc.)                              │    │
│  │  ├── Models (FileEntry, DuplicateGroup, etc.)                            │    │
│  │  └── Events (FileOperationEvent, etc.)                                   │    │
│  └─────────────────────────────────────────────────────────────────────────┘    │
│                                    │                                            │
│                                    ▼                                            │
│  ┌─────────────────────────────────────────────────────────────────────────┐    │
│  │  NATIVE LAYER (Rust nexus_core)                                          │    │
│  │  ├── Name index + query engine (search/name_index.rs)                    │    │
│  │  ├── Raw MFT reader (search/mft_raw.rs), folder walker                   │    │
│  │  ├── Live updates (search/usn.rs), content index (search/content.rs)     │    │
│  │  └── JSON FFI for the app and MCP server (ffi/search_api.rs)             │    │
│  └─────────────────────────────────────────────────────────────────────────┘    │
│                                    │                                            │
│                                    ▼                                            │
│  ┌─────────────────────────────────────────────────────────────────────────┐    │
│  │  AI TOOLS                                                                │    │
│  │  ├── Winhance.Mcp (MCP server exe, C#, read-only)                        │    │
│  │  ├── nexus_mcp (earlier Python MCP server, experimental)                 │    │
│  │  ├── nexus_ai (ML Tools)                                                 │    │
│  │  └── nexus_cli (Command Line)                                            │    │
│  └─────────────────────────────────────────────────────────────────────────┘    │
│                                                                                 │
└─────────────────────────────────────────────────────────────────────────────────┘
```

---

## Project Structure

```
Winhance-FS-Repo/
├── src/
│   ├── Winhance.Core/           # C# Domain layer (interfaces, models)
│   ├── Winhance.Infrastructure/ # C# Service layer
│   ├── Winhance.WPF/            # C# WPF Presentation layer
│   ├── Winhance.Mcp/            # MCP server for AI assistants (Winhance-FS-MCP.exe)
│   ├── nexus_core/              # Rust search engine (nexus_core.dll)
│   │   ├── src/indexer/         # MFT enumeration, USN Journal
│   │   ├── src/search/          # Name index, raw MFT reader, content index, OCR, undelete
│   │   └── src/ffi/             # C# interop
│   ├── nexus_ai/                # Python AI tools
│   ├── nexus_cli/               # Python CLI
│   └── nexus_mcp/               # Earlier Python MCP server (experimental)
├── docs/                        # Documentation
├── scripts/                     # Utility scripts
└── .github/workflows/           # CI/CD pipelines
```

---

## Documentation

| Document | What it covers |
|----------|----------------|
| [Illustrated guide (HTML)](docs/index.html) | Every 2.0 feature with screenshots, colour legends, diagrams and step-by-step guides; open in a browser, works offline |
| [Troubleshooting](docs/TROUBLESHOOTING.md) | Error messages and their fixes: SmartScreen warning, missing engine, damaged index, OCR languages, Administrator rights |
| [Actions that delete or end something](docs/DESTRUCTIVE_ACTIONS.md) | What each one asks, where the data goes, how to undo it |
| [Privacy](docs/PRIVACY.md) | What is read, what is stored and where, how to delete it, what uses the network |
| [MCP server for AI assistants](docs/MCP.md) | Setup for each client, the tools, troubleshooting |
| [File Manager](docs/FILE_MANAGER.md) | The nine File Manager tabs at a glance |
| [Batch Rename](docs/BATCH_RENAME.md) | Rename rules |
| [Smart Organizer](docs/FILE_ORGANIZER.md) | Organizing strategies and undo |
| [Architecture](docs/ARCHITECTURE.md) | Projects and layers, the engine DLL and its JSON interface, the MCP server, every index and log file |
| [Rust engine](docs/RUST_BACKEND.md) | Each engine module: file format, limits, failure modes |
| [Development](docs/DEVELOPMENT.md) | Building and testing from source |
| [Contributing](CONTRIBUTING.md) | How to contribute |
| [Release plan](docs/FINAL_RELEASE_PLAN.md) | The plan for 2.0.0, 2.1.0 and the final 2.2.0 |
| [Changelog](CHANGELOG.md) | What changed in each release |
| [All documentation](docs/README.md) | Index of every page in `docs/` |

---

## Feedback and Community

If you have feedback, suggestions, or need help with Winhance-FS, please join the discussion:

[![Join the Discussion](https://img.shields.io/badge/Join-the%20Discussion-2D9F2D?style=for-the-badge&logo=github&logoColor=white)](https://github.com/Ghenghis/Winhance-FS/discussions)
[![Join Discord Community](https://img.shields.io/badge/Join-Discord%20Community-5865F2?style=for-the-badge&logo=discord&logoColor=white)](https://www.discord.gg/zWGANV8QAX)

---

## License

Winhance-FS is a fork of Winhance by Marco du Plessis and keeps its licence, Creative Commons Attribution-NonCommercial-ShareAlike 4.0 (CC BY-NC-SA 4.0); see [LICENSE](LICENSE.txt). Third-party components keep their own licences, listed in `THIRD-PARTY-NOTICES.md`.

---

<p align="center">
  <i>Built with ❤️ as an extension to <a href="https://github.com/memstechtips/Winhance">Winhance</a></i>
</p>
