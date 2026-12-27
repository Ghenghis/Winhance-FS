<!-- The moving pictures are drawn by docs/assets/readme/build.py (kit.py, scenes_*.py). Change the scenes there, not the SVG files. -->

<h1 align="center">
<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/hero-dark.svg"><img src="docs/assets/readme/hero-light.svg" width="100%" alt="Winhance-FS. A city of data grows out of three drives. A search box finds one file, the drives swap letters, and the project is still found."></picture>
</h1>

<p align="center">
  <a href="https://github.com/Ghenghis/Winhance-FS/releases/latest"><img src="https://img.shields.io/github/v/release/Ghenghis/Winhance-FS?style=for-the-badge&logo=github&label=Download&color=38bdf8&labelColor=0e1017" alt="Download the latest release"></a>
  <a href="https://github.com/Ghenghis/Winhance-FS/releases/tag/win11-v2.4.0"><img src="https://img.shields.io/badge/Windows%2011-edition-818cf8?style=for-the-badge&labelColor=0e1017" alt="Special release for Windows 11"></a>
  <a href="https://github.com/Ghenghis/Winhance-FS/releases"><img src="https://img.shields.io/github/downloads/Ghenghis/Winhance-FS/total?style=for-the-badge&color=2dd4bf&labelColor=0e1017" alt="Downloads"></a>
  <a href="https://github.com/Ghenghis/Winhance-FS/stargazers"><img src="https://img.shields.io/github/stars/Ghenghis/Winhance-FS?style=for-the-badge&color=f472b6&labelColor=0e1017" alt="Stars"></a>
</p>

<p align="center">
  <a href="#find"><b>Find</b></a> &nbsp;·&nbsp;
  <a href="#tidy-up"><b>Tidy up</b></a> &nbsp;·&nbsp;
  <a href="#get-space-back"><b>Get space back</b></a> &nbsp;·&nbsp;
  <a href="#projects"><b>Projects</b></a> &nbsp;·&nbsp;
  <a href="#ai-assistants"><b>AI assistants</b></a> &nbsp;·&nbsp;
  <a href="#look-after-the-pc"><b>Look after the PC</b></a> &nbsp;·&nbsp;
  <a href="#forensics"><b>Forensics</b></a> &nbsp;·&nbsp;
  <a href="#windows-your-way"><b>Windows, your way</b></a> &nbsp;·&nbsp;
  <a href="#install"><b>Install</b></a>
</p>

**Winhance-FS** is a Windows app that finds anything on your drives, shows where the space went, looks after your projects and your PC, and lets AI
assistants help without letting them touch anything. Whatever it changes, you see first, approve, and can undo. It is a fork of
[Winhance](https://github.com/memstechtips/Winhance) and keeps all of it.

Each picture below plays one feature from start to finish: the steps on the left light up as they happen. Under each picture is how it works, in depth.

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/install-dark.svg"><img src="docs/assets/readme/install-light.svg" width="100%" alt="Ready in a minute Three cards: download the setup, run it, build the index. Each lights up in turn."></picture>

---

## Find

**Search that answers while you type**

### Search

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/search-dark.svg"><img src="docs/assets/readme/search-light.svg" width="100%" alt="Every file, while you type. Rows stream from a drive into the search engine, a query is typed, results appear, and a new file joins them by itself."></picture>

<details open>
<summary><b>How it works</b></summary>

- **The engine reads the drive's own table.** An NTFS drive keeps one list of all its files, the Master File Table. The Rust engine reads that list directly instead of opening folder after folder: about 6 million files in about 6 seconds on a fast SSD, with every size, date and hard link. Other drives and single folders are scanned the usual way.
- **It stays up to date by itself.** Windows notes every change in the drive's change journal. The index follows it, so new, renamed and deleted files show up within seconds, and what happened while the app was closed is picked up at the next start.
- **A real query language:** `tax 2024`, `"annual report"`, `*.iso`, `ext:pdf;docx`, `size:>1gb`, `dm:thisweek`, `!draft`, `OR`, `regex:^IMG_\d+`. The best name matches come first.
- **Saved searches** can tell you when a new matching file appears.

</details>

### Search inside files

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/inside-dark.svg"><img src="docs/assets/readme/inside-light.svg" width="100%" alt="Remember a word? That is enough. A light scans a photo of a receipt, the words lift off into an index, and a search shows the sentence they are in."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Reads over 100 kinds of files:** Word, Excel, PowerPoint, OpenDocument, EPUB, PDF, mail (`.msg`, `.eml`), old Office files, code, notes, names inside zip archives, photo details and music tags.
- **Text in pictures:** photos, screenshots and scanned PDFs are read with Windows' own text recognition, on this PC. Nothing is uploaded.
- **Shows why it matched:** each result has the sentence with your words marked; a double-click opens the file.
- **Skips what has not changed:** later updates read only new and changed files. Cloud-only files are never downloaded for it.

</details>

### Search by meaning

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/meaning-dark.svg"><img src="docs/assets/readme/meaning-light.svg" width="100%" alt="It knows what you mean. A galaxy of words; a question lands in it, rings spread out, and lines connect it to texts with the same meaning."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Optional, and off until you choose it.** It uses a small language model (all-MiniLM-L6-v2, 87 MB, Apache-2.0). It is downloaded only after you click Get Model and agree, and checked against a fixed SHA-256 before use.
- **Why it finds more:** each text becomes a point in a space of meanings. Your question becomes a point too, and its neighbours are the answer, even when they share no word with it.
- **It runs on your PC**, without a cloud and without an account.

</details>

### Quick search and command palette

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/quick-dark.svg"><img src="docs/assets/readme/quick-light.svg" width="100%" alt="Two keys. Anything opens. Three keys are pressed and a search box opens above a game. Then Ctrl and K open the command palette."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Ctrl + Alt + Space** opens the search box over any program. **Enter** opens the file, **Ctrl + Enter** shows it in Explorer. If another program owns that shortcut, the app picks another and says which.
- **Ctrl + K** finds every action, tab, Quick Access folder or typed path. It understands word beginnings ("new f"), initials ("nf") and other words for the same thing ("trash" for Delete).
- **In Explorer's right-click menu** too: Open in Winhance-FS, Search inside, What changed here.

</details>

### Activity

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/activity-dark.svg"><img src="docs/assets/readme/activity-light.svg" width="100%" alt="What changed? Look at the film. A river of events runs from the drive; noise is filtered out and four events land on a timeline of the day."></picture>

<details open>
<summary><b>How it works</b></summary>

- **One line per real change:** new, changed, renamed, moved or deleted, with the time, folder, size and the old name or place.
- **Only my files** hides the churn of Windows and programs, so your download is not buried.
- **No gaps:** changes made while the app was closed are replayed from the journal with their real times. 30 days are kept.

</details>

### Drives in the drawer

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/offline-dark.svg"><img src="docs/assets/readme/offline-light.svg" width="100%" alt="Unplugged. Still searchable. A drive leaves the shelf and turns into a hologram; a search finds a file on it and says which drive to fetch."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Catalogued when plugged in:** USB disks, SD cards and external drives, silently and at low priority. Pull the drive out and the catalog stops cleanly.
- **Search shows** "on drive Holiday 2019 (not connected), last seen ..." so you know which one to fetch.
- **AI assistants see it too**, through the same search tool.

</details>

---

## Tidy up

**Many files, one move, always an undo**

### File Browser

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/browser-dark.svg"><img src="docs/assets/readme/browser-light.svg" width="100%" alt="Two folders. One key between them. Three files fly from the left pane to the right, a transfer bar fills, and Undo brings them back."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Everything by keyboard:** F5 copy, F6 move, F2 rename, Ctrl+T tab, Ctrl+Shift+N new folder, Ctrl+F filter. Cut and paste work with Explorer in both directions.
- **No silent overwrite:** when a name exists you choose Replace (the old file goes to the Recycle Bin), Keep both, or Skip.
- **A move to another drive** copies first, verifies, and only then removes the source.
- **Tabs come back** at the next start, and a terminal or VS Code opens right where you are.

</details>

### Batch Rename

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/rename-dark.svg"><img src="docs/assets/readme/rename-light.svg" width="100%" alt="A thousand names, tidy in one go. Three rules slide in one after another and four camera file names change step by step into one pattern."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Eight rules that stack:** find and replace, add, remove, counter, case, extension, date and regular expressions. They run in order, and you can reorder them.
- **The preview is live,** and clashing or invalid names are marked before anything is renamed.
- **Undo Last Batch** restores every original name.

</details>

### Smart Organizer and folder rules

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/organizer-dark.svg"><img src="docs/assets/readme/organizer-light.svg" width="100%" alt="Chaos in. Order out. A whirl of files of all kinds sorts itself into five folders."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Five ways to sort:** by type, date, project, size or AI category, into subfolders here or in another folder.
- **Folder rules** watch a folder and move, copy or recycle by type, name, age or size. Each starts with a dry run and can be undone.
- **Downloads tidy** sorts new downloads by itself, but only after a one-day trial run that moves nothing and that you accept.
- **Two folders in step:** compare them, preview the sync, run it, undo it.

</details>

---

## Get space back

**Know what can go, and why**

### Space map and Drive Atlas

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/atlas-dark.svg"><img src="docs/assets/readme/atlas-light.svg" width="100%" alt="See what fills your drive. A drive bar splits into kinds of files, blocks of a storage city rise, one is opened, and old files are sent to the Recycle Bin."></picture>

<details open>
<summary><b>How it works</b></summary>

- **No scan:** the map is drawn from the search index, so five million files appear in about a tenth of a second.
- **Four ways to colour it:** kind of file, age, copies, or safe to clean. Tick **Rings** for a sunburst.
- **Drive Atlas** puts all drives side by side with growth since last week, a timeline of where space went, and finders for long paths, empty trees and broken shortcuts.
- The picture above is drawn in 3D to show the idea; the app shows the same map flat, with the kind, share and size on every part.

</details>

### Duplicate Finder

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/duplicates-dark.svg"><img src="docs/assets/readme/duplicates-light.svg" width="100%" alt="Same file, twice? Proven, byte by byte. Files fall through three sieves. Only true copies reach the bottom, where one of each set is kept."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Three stages:** same size, then a quick hash of start and end, then SHA-256 of the whole file. Links are never followed, and one file with two names is never called a copy.
- **Keep rules:** newest, oldest, shortest path or first folder. One file of each set always stays.
- **Checked again at the last moment:** right before a delete the copy is compared once more. Then it goes to the Recycle Bin.
- **Similar pictures** (resized or saved again) are found as well.

</details>

### Space Recovery

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/recovery-dark.svg"><img src="docs/assets/readme/recovery-light.svg" width="100%" alt="Move 100 GB of AI models. Break nothing. Model blocks travel over a bridge of light from a full drive to an empty one, and a glowing link stays behind."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Moves AI model folders** of LM Studio, Ollama and Hugging Face to another drive: checks free space, copies, verifies, then removes the original and leaves a link at the old path. **Move Back** returns it.
- **Suggests what to clean:** old installers, temporary files, rebuildable caches, crash dumps, huge files untouched for a year. Nothing goes until you tick it.
- **Undo** brings it all back from the Recycle Bin.

</details>

### Storage plan

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/storageplan-dark.svg"><img src="docs/assets/readme/storageplan-light.svg" width="100%" alt="Four numbers that never overlap. Particles from a drive flow into four glowing tanks: verified, likely, protected and unknown."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Verified** was compared in full. **Likely** depends on something the reason names, such as building the project again. **Protected** exists nowhere else. **Unknown** is kept and listed.
- **Honest sizes:** sparse files, hard links and cloud files count for the room they really take.
- **More than clean-up:** it also answers what a backup must hold, and what would be lost if the drive were erased.

</details>

### Space watch

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/spacewatch-dark.svg"><img src="docs/assets/readme/spacewatch-light.svg" width="100%" alt="&quot;Full in 12 days.&quot; Before it happens. A curve of free space draws itself, a dotted line continues it to the day the drive is full, and the growing folder is named."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Measured every 30 minutes** while the app runs, and kept for 30 days per drive.
- **One quiet notice** when a drive will be full within a week, or a folder grew by 5 GB in a day, at most once a day each.
- **A weekly report** adds up drive space, clean-ups, leaks, copies and recoveries.

</details>

---

## Projects

**For people with many projects on many drives**

### Drive library

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/drives-dark.svg"><img src="docs/assets/readme/drives-light.svg" width="100%" alt="The letter changes. Your project is found. Two drives trade their letters. A saved path breaks, while a line of light keeps the project tied to its drive."></picture>

<details open>
<summary><b>How it works</b></summary>

- **A drive is known by its identity,** never by letter, label or the serial number of its case. Projects are pinned to the drive.
- **Two that cannot be told apart** (one is a clone) are reported as such. It never guesses.
- **For USB drives** it shows the speed they really run at, what they could do, and what to try.

</details>

### Project copies

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/copies-dark.svg"><img src="docs/assets/readme/copies-light.svg" width="100%" alt="Three copies. One holds work you would lose. Three branches of commits run side by side; two orange commits exist only in the middle one, which is then protected."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Finds and groups** copies of Git, Unity, Godot and Unreal projects.
- **Looks for what exists only once:** changed and new files, stashes, commits never pushed, work in submodules and worktrees.
- **Verified means verified:** only when every commit and file was found elsewhere. Git itself is never started, so nothing in a project can run by being looked at.

</details>

### Path fixes

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/paths-dark.svg"><img src="docs/assets/readme/paths-light.svg" width="100%" alt="It moved. Everything still finds it. Wires from five programs lead to an old, empty spot; one by one they snap over to the new folder and light up."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Finds** settings, recent lists, shortcuts, links and scheduled tasks that still name the old folder or letter.
- **Changes only exact mentions,** and shows each one now and after.
- **In Unity and Godot projects** it also names missing assets and where they went.

</details>

### Access problems

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/access-dark.svg"><img src="docs/assets/readme/access-light.svg" width="100%" alt="Why can't I save this? A file floats behind five glass layers; a light passes through each and stops at the one that holds the file."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Names the cause:** a program that has the file open (and which), missing permission, a full or read-only drive, BitLocker, a broken link, a file that is only in the cloud.
- **Then the least drastic step.** A file in use is never answered with changed permissions, no program is ended by force, and it never sees a BitLocker key.

</details>

### Verified copies

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/verified-dark.svg"><img src="docs/assets/readme/verified-light.svg" width="100%" alt="Unplugged halfway? It goes on. Files travel along a cable; the plug is pulled, everything waits, the plug returns and the copy finishes with a check."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Reads every file back** after copying, and compares.
- **Notes every finished file** in a journal, so a pulled cable, a crash or a power cut costs you nothing. It goes on only with the same two drives.
- **The originals stay.**

</details>

### Drive care

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/drivecare-dark.svg"><img src="docs/assets/readme/drivecare-light.svg" width="100%" alt="Your drives, before they fail. A heartbeat line runs over a drive, a speed gauge swings up, and an eject waits for a program to close."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Health:** what Windows logged against each disk. A drive with errors is not tested any further.
- **USB sockets with names,** so you know which one is fast.
- **Eject** says who still uses the drive. Preferred letters and backup guards stop a backup from writing to the wrong drive.
- Ejecting, changing letters and drive folders were tested with made-up drives only; try them on a spare USB stick first.

</details>

### Repairs

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/repairs-dark.svg"><img src="docs/assets/readme/repairs-light.svg" width="100%" alt="See it. Approve it. Take it back. Three steps are approved with one click and light up one after another; then Undo rolls them back in reverse."></picture>

<details open>
<summary><b>How it works</b></summary>

- **The one place where changes are approved.** Each plan shows what is there now, what will be there after, what it needs, and whether it can be undone.
- **Checked again before each step.** If something is no longer as planned, it stops.
- **After a crash** the page shows what was done and offers to go on or to undo.
- **Most kinds are off** until you turn them on.

</details>

### Evidence, tools and builds

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/evidence-dark.svg"><img src="docs/assets/readme/evidence-light.svg" width="100%" alt="Changed one file? Run one test. A web of files and tests: one file pulses, the change spreads along its lines, and just one of four tests turns amber."></picture>

<details open>
<summary><b>How it works</b></summary>

- **A result goes out of date** when a file it depends on changes, and only then.
- **Tools:** which Node, Python, .NET, Rust, Java and Git a terminal would really start, and whether the project wants that version.
- **Before a long build:** a missing editor, a missing template or too little room is found first.
- **A handoff file** carries the state to another PC, without paths, names or keys.

</details>

---

## AI assistants

**They can look and suggest. Only you can approve.**

### MCP server

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/ask-dark.svg"><img src="docs/assets/readme/ask-light.svg" width="100%" alt="Your assistant finally knows your PC. A chat question travels as light into a glowing tool core, tools light up around it, and a proposal lands in the app for approval."></picture>

<details open>
<summary><b>How it works</b></summary>

- **36 tools and 7 ready-made workflows** in one exe: search by name and content, projects, drives, copies, duplicates, memory, deleted files and more.
- **It makes no network connection** and never changes, moves or deletes a file. It writes a proposal, and the app shows it to you.
- **There is no tool to approve.** Not hidden, not switched off: it does not exist.
- Results can include file names, paths and download addresses. Setup and all tools: [docs/MCP.md](docs/MCP.md)

</details>

### Connect your assistants

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/assistants-dark.svg"><img src="docs/assets/readme/assistants-light.svg" width="100%" alt="Connect them all. One press each. Eight assistants around a glowing hub; one line is broken and red, a click repairs it and light flows through all of them."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Claude Desktop, Claude Code, Codex, Cursor, Windsurf, VS Code and LM Studio** are connected with one press. For Kilo Code you get the text to paste.
- **Only its own entry** in the settings file is changed, with a copy and undo.
- **Broken connections are explained:** a moved server, an older version, another drive letter.

</details>

### Agents

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/agents-dark.svg"><img src="docs/assets/readme/agents-light.svg" width="100%" alt="All your coding agents. One radar. A radar sweeps over agents; one blinks red and silent, and a message for it unfolds."></picture>

<details open>
<summary><b>How it works</b></summary>

- **For projects coordinated with HermesProof 0.9:** every agent, its tasks and its file locks, over all your pinned projects.
- **It finds trouble between agents:** one silent while it holds files, a lock that ran out, a task waiting for something finished long ago.
- **It only reads.** Tasks and locks stay with HermesProof. [More](docs/HERMESPROOF.md)

</details>

---

## Look after the PC

**Memory, commands and quiet helpers**

### Environment Doctor

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/environment-dark.svg"><img src="docs/assets/readme/environment-light.svg" width="100%" alt="&quot;Command not found.&quot; Found, and fixed. The word python travels along the PATH folders, hits a dead end, and after the repair reaches Python 3.13."></picture>

<details open>
<summary><b>How it works</b></summary>

- **45 kinds of problems:** dead and double PATH entries, quotes, wrong registry types, shadowed commands, wrong `JAVA_HOME`, broken core variables, passwords kept as plain variables.
- **Which copy runs?** For `python`, `node`, `java`, `git` and more, with every hidden copy and its version.
- **Repairs are safe by design:** a full backup first, a preview of each fix, every value read back, and an automatic rollback on any mismatch. Secrets are always hidden.

</details>

### Memory Cleaner

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/memory-dark.svg"><img src="docs/assets/readme/memory-light.svg" width="100%" alt="Memory you can see, and give back. A ring of memory segments glides as cache is emptied; below, three programs get a green, an amber and a red answer."></picture>

<details open>
<summary><b>How it works</b></summary>

- **The map RAMMap shows,** live: in use, modified, standby by priority, free, compressed, kernel pools.
- **Quick Clean** is safe at any time. **Deep Clean** goes further. Both say how much came back.
- **Safe to end?** A knowledge base of 327 common programs and every Windows 11 service answers in colour, with what stops working. What it does not know is called unknown, never safe.
- **Windows' own core** can never be ended here.

</details>

### History, leaks and Autopilot

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/leaks-dark.svg"><img src="docs/assets/readme/leaks-light.svg" width="100%" alt="A leak is a straight line. It spots it. Two curves run across a chart: one rises and falls, one climbs without end and is marked as a leak, and Autopilot trims it."></picture>

<details open>
<summary><b>How it works</b></summary>

- **A leak is found by measuring:** steady growth for 25 minutes or more, almost without drops. Gaps in the recording are never read as growth.
- **Autopilot rules** trim, slow down or restart programs you name. Each first watches for a day and acts only after you saw its report. Every action is logged; undo restores priority and Efficiency mode.
- **Startup watch** shows what each start-up program cost on recent boots.

</details>

### The Automatic page

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/automatic-dark.svg"><img src="docs/assets/readme/automatic-light.svg" width="100%" alt="It works while you play. And steps aside. Helpers circle around a core like planets; when a game starts they stop and dim, and afterwards they go on."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Every automatic feature on one page:** what it does, what its last run found, a switch, and one pause for all.
- **Health watch** reads each drive's own health report every 6 hours and names what to back up first.
- **When a game is in front,** Winhance's own background work waits and goes on 15 seconds after it leaves.

</details>

---

## Forensics

**See what is hidden, get back what is gone**

### Hidden streams, disguises, tripwire

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/streams-dark.svg"><img src="docs/assets/readme/streams-light.svg" width="100%" alt="It looks beneath the file. An iceberg: above the water a harmless picture, below it a hidden program that a light beam reveals."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Hidden streams:** NTFS lets a file carry extra data that Explorer never shows. The tab lists it, shows the first bytes, and says what it is.
- **Content check:** the header and the randomness of a file reveal a program dressed up as a picture, or a document that was encrypted.
- **Ransomware tripwire:** 20 or more of your files scrambled within a minute raise one notice with the files and the program. Ending it is your click.

</details>

### Deleted files

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/undelete-dark.svg"><img src="docs/assets/readme/undelete-light.svg" width="100%" alt="Deleted for good? Not always. A spinning disk is scanned by a light beam; deleted pieces light up and assemble into a photo on another drive."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Reads the drive's table** for files deleted for good, on NTFS, FAT32 and exFAT, and finds files by type when even the entry is gone.
- **Says the chances:** recoverable, partly recoverable or overwritten. An SSD erases quickly, and it tells you instead of handing back blank files.
- **Always recovers to another drive,** and locks the source while it copies when no program uses it.

</details>

### Previous versions and Recycle Bin

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/versions-dark.svg"><img src="docs/assets/readme/versions-light.svg" width="100%" alt="Go back to Tuesday. Cards of a document fly past like a time tunnel until the right version glows and lands in front."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Earlier copies** from Windows snapshots, one row per version that really differs.
- **Restore a Copy** saves it beside the original. **Replace Current** asks first and keeps the present file.
- **Recycle Bin of all drives** in one list, with search. Restoring never overwrites a file.

</details>

---

## Windows, your way

**Everything stock Winhance does, kept**

### Software & Apps

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/apps-dark.svg"><img src="docs/assets/readme/apps-light.svg" width="100%" alt="Throw out what Windows brought along. App tiles shake and dissolve into particles, then new programs drop into the empty places one by one."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Removes** built-in apps, capabilities and optional features for every account, and keeps them from coming back with a script at sign-in.
- **Installs** 168 programs through WinGet, many at once.
- **Says beforehand** which items can be installed again and which cannot.

</details>

### Optimize and Customize

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/customize-dark.svg"><img src="docs/assets/readme/customize-light.svg" width="100%" alt="Windows, the way you want it. Switches flip one after another and a small Windows desktop changes with each: adverts go, the taskbar tidies, light turns dark."></picture>

<details open>
<summary><b>How it works</b></summary>

- **228 settings to optimize** in six sections, **72 to customize** in four. Each says what it changes, for whom, and what is suggested.
- **Applied the moment you switch.** A restore point is made at the first start.
- **Filtered** for your Windows version and hardware.

</details>

### WIM Util and answer files

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/isobuild-dark.svg"><img src="docs/assets/readme/isobuild-light.svg" width="100%" alt="Your own Windows installer. Layers for Windows, settings, app choices and drivers float down onto each other and turn into a shining disc."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Four steps** from a Windows ISO to your own: unpack, answer file, drivers, build.
- **The answer file** is made from your Winhance choices. The drivers are exported from this PC.
- **Convert** the image between WIM (faster to install) and ESD (smaller).

</details>

### Colours and themes

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/themes-dark.svg"><img src="docs/assets/readme/themes-light.svg" width="100%" alt="Eight colour schemes. Light or dark. A Winhance-FS window changes through eight colour schemes and from dark to light."></picture>

<details open>
<summary><b>How it works</b></summary>

- **Eight schemes, light and dark,** and three levels of colour coding, up to a colour for each area.
- **Measured, not guessed:** tests check text contrast of 4.5 to 1 or better in every scheme and theme.

</details>

---

## How it all fits together

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/engine-dark.svg"><img src="docs/assets/readme/engine-light.svg" width="100%" alt="How it works inside Drives feed the Rust engine, the engine feeds the app and the MCP server, proposals wait for your approval, and only then a change runs back to the drives, with a journal."></picture>

| | |
|---|---|
| **Fast** | NTFS drives are read from their own file table. [Measurements](docs/PERFORMANCE.md) |
| **Safe** | Deletes go to the Recycle Bin; where a drive has none, it says so and asks. [The full list](docs/DESTRUCTIVE_ACTIONS.md) |
| **Private** | No account, no telemetry. What is stored and where: [Privacy](docs/PRIVACY.md) |
| **Tested** | Unit tests, acceptance tests per feature, a protocol test of the MCP server and sweeps through the running app |
| **Traceable** | Pinned build steps, a parts list (SBOM), checksums and an attestation of where each release was built |

More: [Architecture](docs/ARCHITECTURE.md) · [Rust engine](docs/RUST_BACKEND.md) · [Development](docs/DEVELOPMENT.md) ·
[Compared with stock Winhance](docs/FEATURES.md#whats-different-from-stock-winhance) · [What's new](CHANGELOG.md)

---

## Install

1. **Download** `Winhance-FS-Setup-vX.Y.Z.exe` from the [latest release](https://github.com/Ghenghis/Winhance-FS/releases/latest). Only want the Windows 11 files? Take the
   [Windows 11 edition](https://github.com/Ghenghis/Winhance-FS/releases/tag/win11-v2.4.0): the same files, without the packages for other systems.
2. **Run it.** Windows 10 or 11, 64-bit. Winhance asks for administrator rights, as the original does.
3. **Open File Manager → Search** and press **Build Index**.

**For AI assistants:** download `Winhance-FS-MCP-x64-vX.Y.Z.zip` too, unzip it anywhere, then File Manager → **Projects** → **Assistants** → **Connect**. Or by hand:

```json
{ "mcpServers": { "winhance-fs": { "command": "C:\\Tools\\Winhance-FS-MCP\\Winhance-FS-MCP.exe" } } }
```

<details>
<summary><b>Portable versions, checksums, the SmartScreen message, building it yourself</b></summary>

<br>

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

The framework-dependent zip needs the [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0); the others include it.

</details>

---

## The real app

Moving tours of the app itself, recorded with made-up projects and files. There is also an [interactive tour](docs/tour.html) that works offline in a browser.

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/tour-projects-dark.webp"><img src="docs/assets/readme/tour-projects-light.webp" width="100%" alt="A tour of the Projects tab."></picture>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/tour-files-dark.webp"><img src="docs/assets/readme/tour-files-light.webp" width="100%" alt="A tour of the file tools."></picture>

<details>
<summary><b>Projects: the eleven pages of 2.4</b> (11 pictures)</summary>

| | |
|:---:|:---:|
| **Assistants: connect or repair with one press**<br>![Assistants: connect or repair with one press](docs/images/projects-assistants.png) | **Agents: who works on what, and what is stuck**<br>![Agents: who works on what, and what is stuck](docs/images/projects-agents.png) |
| **Repairs: every step before it happens, with undo**<br>![Repairs: every step before it happens, with undo](docs/images/projects-repairs.png) | **Drive library: drives by what they are**<br>![Drive library: drives by what they are](docs/images/projects-drives.png) |
| **Projects: copies, and work that exists only once**<br>![Projects: copies, and work that exists only once](docs/images/projects-copies.png) | **Path fixes: what still names the old folder**<br>![Path fixes: what still names the old folder](docs/images/projects-paths.png) |
| **Access problems: why a file will not save**<br>![Access problems: why a file will not save](docs/images/projects-access.png) | **Storage plan: what can go, what is protected**<br>![Storage plan: what can go, what is protected](docs/images/projects-storage.png) |
| **Drive care: health, speed, eject, backup guards**<br>![Drive care: health, speed, eject, backup guards](docs/images/projects-drive-care.png) | **Tools and builds: versions, gates, exports**<br>![Tools and builds: versions, gates, exports](docs/images/projects-tools.png) |
| **Evidence: which results still hold**<br>![Evidence: which results still hold](docs/images/projects-evidence.png) |  |

</details>

<details>
<summary><b>Files: browse, search, rename, organize</b> (14 pictures)</summary>

| | |
|:---:|:---:|
| **File Browser: dual pane, copy and move between panes**<br>![File Browser: dual pane, copy and move between panes](docs/images/file-browser.png) | **Right-click menu**<br>![Right-click menu](docs/images/file-browser-context-menu.png) |
| **Search: results while you type**<br>![Search: results while you type](docs/images/search.png) | **Search: query syntax, deleted files marked**<br>![Search: query syntax, deleted files marked](docs/images/search-syntax.png) |
| **Search inside files, with OCR of pictures and scans**<br>![Search inside files, with OCR of pictures and scans](docs/images/inside-files.png) | **Activity: what changed**<br>![Activity: what changed](docs/images/activity.png) |
| **Command palette (Ctrl+K)**<br>![Command palette (Ctrl+K)](docs/images/command-palette.png) | **Drive bars and file icons by kind**<br>![Drive bars and file icons by kind](docs/images/drive-bars.png) |
| **Batch Rename: live preview**<br>![Batch Rename: live preview](docs/images/batch-rename.png) | **Batch Rename: regex rule**<br>![Batch Rename: regex rule](docs/images/batch-rename-regex.png) |
| **Smart Organizer: preview before moving**<br>![Smart Organizer: preview before moving](docs/images/smart-organizer.png) | **Smart Organizer: strategies**<br>![Smart Organizer: strategies](docs/images/smart-organizer-strategies.png) |
| **Invalid names are rejected**<br>![Invalid names are rejected](docs/images/file-browser-rename-validation.png) | **Delete asks first and uses the Recycle Bin**<br>![Delete asks first and uses the Recycle Bin](docs/images/file-browser-delete-confirm.png) |

</details>

<details>
<summary><b>Space, duplicates and memory</b> (8 pictures)</summary>

| | |
|:---:|:---:|
| **Drive Atlas: every drive coloured by kind of file**<br>![Drive Atlas: every drive coloured by kind of file](docs/images/drive-atlas.png) | **Space map coloured by kind**<br>![Space map coloured by kind](docs/images/space-map.png) |
| **Space Recovery: clean temp files, relocate AI models**<br>![Space Recovery: clean temp files, relocate AI models](docs/images/space-recovery.png) | **Duplicates: identical files in sets**<br>![Duplicates: identical files in sets](docs/images/duplicates.png) |
| **Duplicates: a keep rule marks the extra copies**<br>![Duplicates: a keep rule marks the extra copies](docs/images/duplicates-marked.png) | **Help in place, every tab and shortcut**<br>![Help in place, every tab and shortcut](docs/images/help-panel.png) |
| **Memory Cleaner**<br>![Memory Cleaner](docs/images/memory-overview.png) | **Memory history and leaks**<br>![Memory history and leaks](docs/images/memory-history.png) |

</details>

<details>
<summary><b>Environment Doctor and Forensics</b> (11 pictures)</summary>

| | |
|:---:|:---:|
| **Problems: severity, scope, proposed fix**<br>![Problems: severity, scope, proposed fix](docs/images/env-problems.png) | **Repair preview: backed up, verified, rolled back on a mismatch**<br>![Repair preview: backed up, verified, rolled back on a mismatch](docs/images/env-repair-preview.png) |
| **PATH: every entry with its status**<br>![PATH: every entry with its status](docs/images/env-path.png) | **Command conflicts: which copy runs**<br>![Command conflicts: which copy runs](docs/images/env-commands.png) |
| **All variables, secrets always hidden**<br>![All variables, secrets always hidden](docs/images/env-variables.png) | **Backups: restore any point**<br>![Backups: restore any point](docs/images/env-backups.png) |
| **Hidden streams: download markers, hidden data, hidden programs**<br>![Hidden streams: download markers, hidden data, hidden programs](docs/images/forensics-streams.png) | **Content check: encrypted and disguised files**<br>![Content check: encrypted and disguised files](docs/images/forensics-content.png) |
| **Previous versions from Windows snapshots**<br>![Previous versions from Windows snapshots](docs/images/forensics-versions.png) | **Recycle Bin: search and restore**<br>![Recycle Bin: search and restore](docs/images/forensics-recycle-bin.png) |
| **Deleted files: what can still come back**<br>![Deleted files: what can still come back](docs/images/forensics-deleted-files.png) |  |

</details>

<details>
<summary><b>The Winhance pages, kept</b> (4 pictures)</summary>

| | |
|:---:|:---:|
| **Software & Apps**<br>![Software & Apps](docs/images/stock-software-apps.png) | **Optimize**<br>![Optimize](docs/images/stock-optimize.png) |
| **Customize**<br>![Customize](docs/images/stock-customize.png) | **Settings**<br>![Settings](docs/images/stock-settings.png) |

</details>

---

<details>
<summary><b>All documentation</b></summary>

| Document | What it covers |
|----------|----------------|
| [Interactive tour](docs/tour.html) | Try the main ideas with made-up data; open in a browser, works offline |
| [Every feature in detail](docs/FEATURES.md) | Options, shortcuts, query syntax and limits of each feature |
| [Illustrated guide (HTML)](docs/index.html) | Every feature with screenshots, colour legends, diagrams and step-by-step guides; open in a browser, works offline |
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

</details>

## Feedback and Community

If you have feedback, suggestions, or need help with Winhance-FS, please join the discussion:

[![Join the Discussion](https://img.shields.io/badge/Join-the%20Discussion-2D9F2D?style=for-the-badge&logo=github&logoColor=white)](https://github.com/Ghenghis/Winhance-FS/discussions)
[![Join Discord Community](https://img.shields.io/badge/Join-Discord%20Community-5865F2?style=for-the-badge&logo=discord&logoColor=white)](https://www.discord.gg/zWGANV8QAX)

## Credits and support

Winhance-FS is built on [Winhance](https://github.com/memstechtips/Winhance) by **memstechtips**. If stock
Winhance is useful to you, please support its developer:

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/memstechtips)
[![PayPal](https://img.shields.io/badge/PayPal-00457C?style=for-the-badge&logo=paypal&logoColor=white)](https://paypal.me/memstech)

## License

Winhance-FS is a fork of Winhance by Marco du Plessis and keeps its licence, Creative Commons Attribution-NonCommercial-ShareAlike 4.0 (CC BY-NC-SA 4.0); see [LICENSE](LICENSE.txt). Third-party components keep their own licences, listed in `THIRD-PARTY-NOTICES.md`.

<p align="center">
  <sub>Built as an extension to <a href="https://github.com/memstechtips/Winhance">Winhance</a></sub>
</p>
