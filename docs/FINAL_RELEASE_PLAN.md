# Winhance-FS final release plan (2.0.0 is held until this is done)

Written 2026-12-04. The owner chose to hold 2.0.0 (PR #5) until this polish plan is done: it ships as 2.0.0.
Each milestone has a "done when" that can be checked. Testing follows the project rule: run what a change can
affect, and be thorough only where a feature can lose data or end something (marked **risk**).

## Where things stand

| Area | State |
|------|-------|
| Code | 2.0.0 on `claude/v2.0.0-content-search`: 453 C# tests, 91 engine tests, 49 MCP checks, UI sweeps v20 24/24 and memory 23/23 |
| Review | Three rounds of automated review (about 170 findings) fixed; no open threads |
| README, CHANGELOG, RELEASE-NOTES, ROADMAP, docs/MCP.md | Current for 2.0 |
| CLAUDE.md | Stale: says v1.5.0 and "10 tools" (now 14), lists finished work as remaining |
| docs/ARCHITECTURE, RUST_BACKEND, PERFORMANCE | Stale: still describe Tantivy; nothing on the content index, Activity, undelete |
| docs/FEATURES, FILE_MANAGER, EPIC_FEATURES, FAST_STORAGE_SEARCH, MCP_INTEGRATION, DEVELOPMENT, docs/README, AGENTS | Stale: last touched January 2026, none mention a 2.0 feature |
| docs/index.html, landing.html | Stale: November 14, no 2.0 features |
| Screenshots | None for Activity, Inside files, Deleted Files, Memory Cleaner, command palette |
| Known limits | Undelete on a busy drive cannot be made fully safe; cancel can be lost in a short window at the start of a native call; content index updates only on Build; release files unsigned; UI sweeps run on one PC only; ARM64 linked only by release CI |

## Phase A: make everything say the truth (docs)

1. **CLAUDE.md status block** for 2.0: 14 MCP tools, engine modules, what is really left. Done when no finished item is listed as remaining.
2. **Rewrite ARCHITECTURE, RUST_BACKEND, PERFORMANCE**: name index, content index, Activity log, undelete, OCR; no Tantivy. Done when every module in `src/nexus_core/src/search` is described and measured numbers are real.
3. **Retire or refresh the January docs** (FEATURES, FILE_MANAGER, EPIC_FEATURES, FAST_STORAGE_SEARCH, MCP_INTEGRATION, DEVELOPMENT, docs/README, AGENTS): one current page each or a pointer to README. Done when no page describes a feature that does not exist.
4. **Screenshots** of every 2.0 feature (light and dark) in README; refresh `docs/images`. Done when each "Available" section has a current picture.
5. **Website pages** (`index.html`, `landing.html`) list 2.0 features with the same pictures.
6. **In-app help**: the Help button lists every tab and its main shortcuts; first-run tips for building the two indexes.

## Phase B: stability and safety

7. **Per-operation cancel in the engine** (undelete scan, recovery, content build, content search): each call gets its own cancel handle. Closes the lost-cancel window. **risk**
8. **One bad file never fails a build**: `catch_unwind` around each file's extraction; the file is recorded as failed. Fuzz the RTF, HTML, XLSX, DOCX and PDF readers with damaged inputs.
9. **Recovery from a stable source**: read deleted files through a Volume Shadow Copy when one can be made, so space reused during the copy cannot leak into it; warn before recovering from the system drive. Closes the one open review limit. **risk**
10. **Content index keeps itself current**: folders on live NTFS drives update from the change journal; others on a timer. Done when a saved document is findable without clicking Build.
11. **Scale test**: 100,000 mixed files and 1,000,000 names: build time, memory, index size, search time; set and document limits.
12. **Index files shared safely** between the app and the MCP server (locking, atomic replace, version check).
13. **Not-Administrator experience**: every feature that needs elevation says so and offers "Restart as Administrator".
14. **Unhandled-error handling**: one dialog, a saved log bundle, no silent exits.
15. **Memory Cleaner guard rails review**: critical-process list against Windows 11 24H2, protected services, anti-malware processes. **risk**

## Phase C: polish the interface

16. **Theme pass**: every new view in light and dark; contrast checked.
17. **Keyboard and screen reader pass** on all ten File Manager tabs and Memory Cleaner: tab order, names, focus after each action.
18. **Scaling and small windows**: 100 to 200 % and 1280x720; no clipped label or button.
19. **States**: every list has empty, loading, error and "needs Administrator" states; every long action shows progress and Cancel.
20. **Inside files results**: highlight the matched words, sort (relevance, date, name), group by folder, open at the page for PDFs.
21. **Activity**: group by day, export to CSV, "open containing folder" for deleted items' folders.
22. **Command palette**: recent files and folders, "Search inside files for ...", settings and Memory Cleaner actions.
23. **Wording pass**: button labels, status lines and errors in one voice; new strings in the localization files.
24. **Windows 11 look**: rounded controls, Mica where available, theme follows Windows.

## Phase D: fill feature gaps

25. **Newer Windows OCR** where present (handwriting, layout), falling back to the current engine.
26. **Memory Cleaner history**: a chart of memory over time, programs that keep growing, per-program rules (always Efficiency mode, trim in the background).
27. **Undelete beyond NTFS**: FAT32 and exFAT (USB sticks, SD cards) and file carving by signature (JPEG, PNG, PDF, DOCX, ZIP). **risk**
28. **Explorer right-click**: "Search inside with Winhance-FS" and "Open in Winhance-FS".
29. **Assistant tools that propose changes** (move, rename, delete to the Recycle Bin): the app shows the plan; the user approves; undo works. **risk**
30. **Watch-folder rules and folder compare / one-way sync** (services exist; give them a UI). **risk**
31. **Search by meaning** (optional, on-device model): "rental contract" finds "tenancy agreement".

## Phase G: Memory Autopilot (planned, not started; owner asked for plan only on 2026-12-05)

The Memory Cleaner becomes an autopilot: it watches the PC, knows what each process and service is, and acts on
rules the user can see and undo. Aim at real gains (leaks, background load, unused services), not at a bigger
"free RAM" number: the standby cache is reusable memory. Every milestone here is **risk**.

G1. **Catalog research**: which sources may be shipped and how good they are: Microsoft's per-service guidance,
    WinUtil and Sophia Script service presets (open source), the Black Viper lists, publisher and description from
    program files. Done when a design note lists each source, its license and coverage. No authoritative online
    database of memory leaks is known; the app measures them itself (G3).
G2. **Knowledge base** shipped with the app and updatable: per process and service, what it is, who makes it,
    whether it is safe to end or stop, what breaks, how to undo it.
G3. **Leak detection by measurement**: memory, handles and threads per process over time; flag steady growth;
    watch the kernel memory pools for driver leaks.
G4. **Rules that act automatically**: trim, restart, Efficiency mode or a memory cap per program, by condition.
    Every rule starts watch-only and shows what it would have done; critical processes stay off limits; every
    action is logged with undo where one exists.
G5. **Service optimizer**: services idle for weeks, explained from the knowledge base; "start only when needed"
    instead of disabled; restore point first; one click to put everything back.
G6. **Foreground and background balancing**: lower CPU, disk and memory priority for background programs while a
    game or heavy app is in front; restored afterwards; each decision explained.
G7. **GPU memory**: VRAM per program, programs holding VRAM while minimized, offer to close or restart them or to
    restart the graphics driver (Windows does not let one program purge another's VRAM).
G8. **Startup control with measured impact**: seconds and memory each startup item cost on the last boot, and
    whether it was used.
G9. **Validation report after every automatic action**: what was done, what it returned five minutes later,
    whether the program came back.

Order: G1, G2, G3, G4 (the autopilot, each needs the one before), then G5 and G6, then G7 to G9.

## Phase H: Drive Atlas, a colourful catalog of every drive (planned, not started; owner request 2026-12-05)

The Search index already knows every file on every indexed drive (name, folder, size, date). Phase H shows it in
colour, the way the Memory Cleaner shows memory, and makes the catalog smaller and faster.

H1. **Drive bar by kind**: one coloured bar per drive (documents, pictures, video, music, archives, code, apps,
    games, system, other, free), with size and count per kind; click a colour to list those files. Answered from
    the index, no disk scan.
H2. **Type breakdown**: every file type on a drive or folder with count, total size, largest and newest; about 30
    kinds, each with its own colour; one click to search, show in the space map or export.
H3. **Space map coloured by kind and by age** (the treemap exists): switch colouring between kind, age (untouched
    for years), duplicates and "safe to clean"; a sunburst view beside the treemap.
H4. **Offline drive catalog**: keep the catalog of USB drives, SD cards and external disks after they are unplugged;
    search says "on drive Backup-2 (not connected)". Finds anything on any drive the PC has ever indexed.
H5. **Timeline**: where space went, per week and per kind, from the Activity log and index snapshots ("Downloads
    grew 40 GB this month").
H6. **Compact catalog format**: the index is 320 MB on the owner's PC today. Shared folder names stored once,
    names front-coded in sorted blocks, a dictionary for extensions, sizes and dates as small deltas, columns
    compressed in blocks, and the file memory-mapped so it opens instantly. Target: 3 to 5 times smaller with the
    same search speed. (A trillion times is not possible: names carry real information; an HTML export wastes space
    by repeating markup and full paths on every line.)
H7. **Exports that stay small**: a compressed catalog file the app (or the MCP server) can open on another PC, and a
    compact CSV; never one HTML row per file.
H8. **Catalog questions for assistants**: MCP tools "what kinds of file use this drive", "largest of kind X",
    "where are my photos from 2019", answered from the catalog.
H9. **Problem finders Windows lacks**: paths too long for some programs, names that differ only by case, empty
    folder trees, broken shortcuts, files with future dates, zero-byte files, folders with over 100,000 files.

Order: H1 and H2 (pure index queries), H3, H6 (format), H4 (needs H6), then H5 and H7 to H9.

## Phase E: release engineering

32. **Code signing** for the app, the MCP server and the engine DLL (needs a certificate: owner decision).
33. **Install paths**: winget manifest, MSIX check, upgrade from 1.9 and 2.0 keeps settings and indexes, clean uninstall.
34. **CI**: link ARM64 on every PR; run a UI smoke sweep on a Windows runner; performance budgets that fail the build.
35. **Dependencies**: clear the 9 allowed audit warnings (lru, memmap2, rand, rustix and others); add `cargo deny`; NuGet audit clean.
36. **Release script**: version, changelog date, notes, tag and asset check in one command.

## Phase F: final overlapping sweeps

Each feature is covered by at least three sweeps of different kinds, so a gap one sweep misses another finds.

37. **S1 Functional**: every button and option of every tab once (extends `tests/e2e/e2e.py`).
38. **S2 Journeys**: twelve real tasks across features, for example: find a download by a word in it, open its folder, rename, undo; delete a file for good, find it in Deleted Files, recover it to a USB stick; free memory, end a hung program, check Activity for what it wrote.
39. **S3 Safety**: every action that deletes, overwrites, ends or stops: asks first, names its target, refuses protected targets, can be undone where promised. **risk**
40. **S4 Resilience**: cancel in the middle, unplug a drive, locked files, no Administrator rights, no OCR language, missing or old engine DLL, damaged index files, full disk.
41. **S5 Environments**: clean Windows 11 23H2 and 24H2 and Windows 10 22H2 virtual machines; standard and Administrator users; 100 to 200 % scaling; light and dark; a second display language; ARM64 if a machine is available.
42. **S6 Install and upgrade**, **S7 MCP with real clients** (all 14 tools from Claude Desktop and Claude Code), **S8 Soak** (eight hours with live indexes and auto-clean: memory, handles, log errors).
43. **Release candidate**: freeze, rerun S3 and S4 on the candidate build, sign-off table per sweep, then tag.

## Coverage matrix (which sweeps cover what)

| Feature | S1 | S2 | S3 | S4 | S5 | S7 | S8 |
|---------|----|----|----|----|----|----|----|
| File Browser, tabs, transfers, undo | x | x | x | x | x |  | x |
| Search (names), live index | x | x |  | x | x | x | x |
| Search inside files, OCR | x | x |  | x | x | x |  |
| Activity | x | x |  | x |  | x | x |
| Batch Rename, Smart Organizer | x | x | x |  | x |  |  |
| Space Recovery, Duplicates | x | x | x | x |  | x |  |
| Forensics, Deleted Files recovery | x | x | x | x | x | x |  |
| Memory Cleaner | x | x | x | x | x | x | x |
| Command palette | x | x |  |  | x |  |  |
| MCP server |  |  | x | x |  | x |  |
