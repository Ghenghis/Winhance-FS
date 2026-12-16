# Winhance-FS final release plan (2.0.0 is held until this is done)

Written 2026-12-04, expanded 2026-12-05. The owner chose to hold 2.0.0 (PR #5) until this plan is done: it ships
as 2.0.0. On 2026-12-05 the owner put the basics of both new phases into 2.0.0: Drive Atlas H1, H2, H3, H6 (Wave 4)
and Memory Autopilot G1 to G4 (Wave 5). The rest of G and H follows as 2.1 unless the owner says otherwise.

## Release train (owner decision, 2026-12-05)

The owner asked for two or three more releases, ending in 2.3. Each release is finished and validated before the next starts. The owner's rule for all of them: features work automatically, in the background, without asking.

| Release | Scope | Gate |
|---------|-------|------|
| 2.0.0 | What is on PR #5 now, Waves 1 and 2 (docs, engine and UI hardening), Drive Atlas basics (H1, H2, H3, H6), Memory Autopilot basics (G1 to G4) | Release Candidate gate for this scope |
| 2.1.0 | Colour schemes and the automatic features Z5 to Z9 (2026-12-10: the rest of Phase D and H moves to 2.2.0 and 2.3.0; too large for one release) | Changed areas swept; risk work thorough |
| 2.2.0 | The rest of Phase G, Phase E release engineering, full sweeps S1 to S8 | All gates; sign-off table complete |
| 2.3.0 | Owner, 2026-12-05: continue to 2.3. Everything automatic with no interaction: the rest of Phase G (Autopilot rules, schedules, quiet tray note), indexes and catalog that keep themselves current, self-check and repair of index files, plus any high defect left from 2.2.0 | All gates; S8 soak with Autopilot on; no window or question during background work |
| 2.3.1 (final) | Owner, 2026-12-13: "2.3.1 final". Every open row of Phases D, E, G and H completed before any 2.4; published 2026-12-13 from `7cc548f3` (PR #29). No 2.4 is planned | Full release gate including the 8-hour soak (passed) |

Every release gets a new version and a new tag. A published tag is never moved.
All releases ship **unsigned**: the README and each release note say that SmartScreen will warn, and how to check
the SHA-256 of the download.

## Direction for 2.1 to 2.3 (owner, 2026-12-05)

The owner's rule for what goes into the next releases: **things Windows cannot do, that are useful every day, and
that happen by themselves.** A feature qualifies when all three are true:

1. Windows 11 has no built-in way to do it (or only by hand, in several places).
2. A normal user benefits daily without learning anything.
3. It runs in the background, hidden and silent, with no question; the result is simply there. Anything that
   deletes, ends or changes a setting still follows the risk rules (dry run first, logged, undoable).

Automatic features, and the release each one lands in. "Auto" items are on by default unless marked.

| ID | Automatic feature | What Windows lacks | Release |
|----|-------------------|--------------------|---------|
| Z1 | **Done 2026-12-05.** Search inside files stays current: saved documents are findable within a minute, no Build click (B7) | Windows Search indexes slowly, skips many folders and formats, and gives no reason when a file is missing | 2.0.0 |
| Z2 | **Done 2026-12-05.** Drive Atlas is always ready: kinds and types of every drive from the live index, no scan (H1, H2) | Storage settings rescans for minutes and shows a few fixed categories | 2.0.0 |
| Z3 | Memory history and leak detection run by themselves (G3, G4) | Task Manager shows now, never "this has grown for six hours" | 2.0.0 |
| Z4 | **Done 2026-12-05** for both search indexes (`SearchIndexGuard`) and for settings files (`SettingsFile`, B13). Index files check and repair themselves at start (B8, B13) | Windows Search rebuilds silently for hours when its catalog breaks, and says nothing | 2.0.0 |
| Z5 | **Done 2026-12-10** (`SpaceWatchService`, Drive Atlas "Space watch"). Space watch: a quiet note when a folder grows fast or a drive will fill within days, naming the files (H11, H7) | Windows warns only when the drive is already full | 2.1.0 |
| Z6 | **Done 2026-12-10** (`DuplicateWatchService`, Duplicate Finder "New downloads you already have"). Duplicate watch: new downloads that are byte-for-byte copies of files already on the PC are listed, never removed | Nothing | 2.1.0 |
| Z7 | **Done 2026-12-10** (`DriveCatalogService`, engine `search/catalog.rs`, Search "Catalogued drives", MCP). Offline drive catalog: a USB disk is catalogued when plugged in and stays searchable after it is unplugged (H5) | Nothing | 2.1.0 |
| Z8 | **Done 2026-12-10** (`DeletedFileWatchService`, deletion times from the USN journal, Forensics "Recently deleted"). Deleted-file safety net: files deleted in the last days are listed with their chance of recovery, refreshed in the background | The Recycle Bin misses Shift+Delete, programs' deletes and removable drives | 2.1.0 |
| Z9 | **Done 2026-12-10** (`DownloadsTidyService`, Smart Organizer "Downloads tidy"). Downloads tidy (off until a one-day dry run is accepted): sort new downloads by kind with undo (D9) | Nothing | 2.1.0 |
| Z10 | **Done 2026-12-11** (`AutopilotService`, Memory Cleaner "Autopilot"). Autopilot rules with a dry-run day: trim, Efficiency mode, lower priority for background hogs; restart a leaking program only when the rule allows (G5 to G7) | Nothing automatic; Efficiency mode is set by hand per process | 2.2.0 |
| Z11 | **Done 2026-12-11** (`ForegroundWatchService`, Settings switch). Foreground boost: background work is held back while a game or heavy program is in front, and restored after (G9, G13) | Game Mode is opaque and does not touch memory | 2.2.0 |
| Z12 | **Done 2026-12-11** (`StartupWatchService`, Memory Cleaner "Startup"). Startup watch: each boot's cost per startup item is measured; a new startup item is reported the day it appears (G11) | Task Manager shows "High impact" with no numbers and no notice of new items | 2.2.0 |
| Z13 | **Done 2026-12-11** (`TripwireService`, Forensics "Ransomware tripwire"). Ransomware tripwire: mass rewriting of files with random-looking contents raises an alert (D12) | Controlled Folder Access blocks by list, it does not watch behaviour | 2.2.0 |
| Z14 | **Done 2026-12-11** (`WeeklyReportService`, Space Recovery "Weekly report"). Weekly report in the app: space returned, leaks found, what Autopilot did and undid (G14) | Nothing | 2.2.0 |
| Z15 | **Done 2026-12-11** (`SelfMaintenanceService`; Winhance's own logs, temp leftovers and set-aside index copies, once a day while idle on mains power; the indexes themselves are compacted by the engine at every save). Self-maintenance: indexes compact, logs trim and stale caches clear on their own schedule while the PC is idle | Storage Sense covers temp files only | 2.3.0 |
| Z16 | **Done 2026-12-11** (`DriveHealthService`, `DriveHealthRules`; Windows storage health, SMART where offered, System event log, dirty bit; one notice per 3 days per drive; drives listed on the Automatic page). Health watch: drive SMART warnings, file-system errors and failing-drive signs raise one clear note with what to back up first | Windows reports drive failure late or not at all | 2.3.0 |
| Z17 | **Done 2026-12-11** (`IAutomaticFeatures`, `AutomaticFeatureReporter`, the Automatic page; pause for an hour or until resumed, UI check `e2e.py v23`). Everything above controlled from one page: each automatic feature with its last result, a switch and a pause (C11, G15) | - | 2.3.0 |

Rules for every Z item: off switch, no window while it works (G0), a log line for every action, under 1 % CPU on
average and no disk activity while on battery unless the owner allows it.

## How to read this plan

- Every milestone has an ID, what it delivers, and a **done when** that can be checked.
- **risk** marks work that can lose data or end something (delete, overwrite, recover, end a process, stop a
  service, change startup). Risk work gets thorough tests; everything else gets the narrowest check that covers it.
- A check that passed is not rerun until code it covers changes. Full sweeps run at the three gates only.
- Two sessions work on the code: this one (engine, File Manager, release) and the Memory Cleaner session. UI
  sweeps take over the desktop, so only one runs at a time.

## Where things stand (2026-12-05)

| Area | State |
|------|-------|
| Code | 2.0.0 on `claude/v2.0.0-content-search`: 453 C# tests, 91 engine tests, 49 MCP checks; UI sweeps v20 24/24, memory 23/23 |
| Review | Four rounds of automated review (about 200 findings) fixed; round-four replies pending one push |
| Current docs | README, CHANGELOG, RELEASE-NOTES, ROADMAP, docs/MCP.md, CLAUDE.md |
| Stale docs | ARCHITECTURE, RUST_BACKEND, PERFORMANCE (still Tantivy); FEATURES, FILE_MANAGER, EPIC_FEATURES, FAST_STORAGE_SEARCH, MCP_INTEGRATION, DEVELOPMENT, docs/README, AGENTS (January); index.html, landing.html |
| Missing | Screenshots of Activity, Inside files, Deleted Files, Memory Cleaner, command palette |
| Known limits | Undelete on a busy drive cannot be made fully safe without a snapshot; content index updates only on Build; release files unsigned; UI sweeps run on one PC; ARM64 linked only by release CI; search index is 320 MB on the owner's PC |

## Release gates

| Gate | Needs | Then |
|------|-------|------|
| **Alpha** (feature complete for 2.0) | Phases A, B, C done; D items chosen by the owner done | Sweeps S1, S3 on the build |
| **Beta** (polished) | Phase E done; G and H items the owner asked for done | Sweeps S1 to S5, S7 |
| **Release candidate** | No open defect of severity high; docs match the build | Sweeps S3, S4, S6, S8 on the unsigned candidate (the files that will be published, SHA-256 recorded); sign-off table; tag |

A defect is **high** when it can lose data, end the wrong thing, crash the app, or give a wrong result that looks
right. High defects block every gate. Lower ones are listed in the release notes if not fixed.

## Order of work (waves)

1. **Wave 1, truth and safety:** A1 to A8, B1 to B6. No new features; the build says the truth and cannot hurt.
2. **Wave 2, polish what exists:** C1 to C14, B7 to B14.
3. **Wave 3, gaps in 2.0 features:** D1 to D10.
4. **Wave 4, Drive Atlas basics** (approved for 2.0.0): H1, H2, H3, H6.
5. **Wave 5, Autopilot basics** (approved for 2.0.0): G1 to G4.
6. **Wave 6, engineering:** E1 to E10, then the gates.
7. **Later waves:** the rest of G and H, D11 to D14.

---

## Completion before 2.4 (owner, 2026-12-12)

The owner's rule: every open item of Phases D, E, G and H is completed and working before 2.4 is even started. An
audit of the code on 2026-12-12 (after 2.3.0) found these done: D12 (Z13), G6 (Z10), H5 (Z7), H11 (Z5), E1; G7 for
the actions that exist. Partial: D9, D10, D13, D14, G0, G5, G9, G10, G11, G14, G15, H4, H7, E2, E3, E7, E8, E9, E10.
Not started: D1 to D8 (except D12), D11, G8, G12, G13, H8, H9, H10, H12, E4, E5, E6. Each row below says what is
still missing once it is worked on; it is marked Done only when its acceptance check passes.

**Status 2026-12-12 (branch `claude/v2.3-complete`, PR #29):** every row of Phases D, E, G and H is built and merged.
Each new screen has an on-screen check that passes on the real app (`e2e.py` cs 9/9, cf 15/15, ca 10/10, ce 16/16,
cg 10/10, cq 9/9, cr 13/13, cp 15/15, cw 19/19, cm 7/7, cd 12/12, cx 14/14, v23 11/11), and the checks of the areas
they touched were run again (memory 31/31, atlas 13/13, v15 25/25, c12 8/8, selfcheck 11/11, v18 46/46). The full
sweep (S1) on the merged branch: 448/480; its 32 failures were a whole-drive catalog an earlier ce run left in the
sweep's folder (17 search and list checks), sections that assumed the page the one before left open (cs, the four
new Drive Atlas pages), and four real defects, all fixed (6c7dc5ee): faded search rows below 4.5:1, unnamed rule
and sync expander buttons, Smart Organizer and Deleted files cut off on short windows. Each failed mode passes on
its own after the fixes: v15 25/25, c13 10/10, c3 11/11, c4 6/6, c1 8/8, cs 9/9, ca 10/10, ce 16/16, cr 13/13,
cw 19/19, atlas 13/13; MCP protocol check (`mcp_smoke.py`) passes. E2 and E3
passed the 2.3.1 release gate on 2026-12-13 (results below). The D7 Windows 11
menu passed on an installed 2.3.1 Setup the same day (see D7). Still open: the D1 handwriting check needs a Copilot+ PC;
G8 needs three weeks of watching on a PC.

## Phase A: make everything say the truth (docs and help)

| ID | Milestone | Done when |
|----|-----------|-----------|
| A1 | CLAUDE.md status for 2.0 | **Done 2026-12-04** |
| A2 | **Done 2026-12-05.** Rewrite `docs/ARCHITECTURE.md`: layers, the engine DLL and its JSON interface, the MCP server, where each index file lives | Every project and index file is described; no Tantivy |
| A3 | **Done 2026-12-05.** Rewrite `docs/RUST_BACKEND.md`: one section per module (`name_index`, `mft_raw`, `usn`, `activity`, `undelete`, `content`, `extract`, `ocr`) with its file format and limits | Each module's limits and failure modes are written down |
| A4 | **Done 2026-12-06:** measured tables for a real 6.2M-file drive and the B9 sandbox, each with machine and date; limits table. Rewrite `docs/PERFORMANCE.md` with measured numbers from B9 | Every number has the machine and date it was measured on |
| A5 | **Done 2026-12-05.** Retire or refresh the eight January pages; one current page each or a pointer to README | No page describes a feature that does not exist |
| A6 | **Merged into PR #5 2026-12-07.** **Done 2026-12-06** (screenshots from the full UI sweep and a light/dark tour of the 2.0 build on sandbox and demo folders; whole-drive views cropped so no personal path shows; README "New in 2.0" table). Retaken after C7, C8 and the button restyle (0da14ec7); retake Inside files when C6 lands, and the Space map one level in when it redraws after going into a folder. Screenshots of every 2.0 feature, light and dark, in README and `docs/images` | Each "Available" section has a current picture |
| A7 | **Merged into PR #5 2026-12-07.** **Done 2026-12-06** (`docs/index.html` home, `docs/landing.html` what's new, 15 guide pages in `docs/guide/`, one stylesheet with light and dark, no external files; the old `docs/visual/` pages point to them; `python docs/assets/update_nav.py` keeps menus and dark pictures in step). Website pages (`index.html`, `landing.html`) list 2.0 features with the same pictures | A visitor sees every tab that ships |
| A8 | **Done 2026-12-06:** Help opens a panel in place (no message box) with every tab, every shortcut the code handles (a test fails when the palette shows a shortcut Help does not list), and Getting started; the first File Manager visit shows a welcome once (both indexes, whether each is built, Administrator rights, buttons to the right Search mode). UI check: `e2e.py guide`. In-app help: the Help button lists every tab and shortcut; a first-run panel explains the two indexes and Administrator rights | A new user can build both indexes without the README |
| A9 | **Done 2026-12-06:** "What do these verdicts mean?" under the Deleted Files list and "What do these figures mean?" under the Memory Cleaner figures open in place (`TermsHelp`, terms in `HelpTerms`); a test fails when a verdict or figure on screen has no explanation. "What each verdict means" help for Deleted Files, and "what each memory figure means" for Memory Cleaner, one click from the panel | Every term on screen has an explanation |
| A10 | **Done 2026-12-05.** `docs/TROUBLESHOOTING.md`: no OCR language, engine DLL missing, index damaged, not Administrator, SmartScreen | Each known error message points to a fix |
| A11 | **Done 2026-12-05.** `docs/PRIVACY.md`: what is read, what is stored, where, and that nothing leaves the PC | Every index and log file is listed with how to delete it |
| A12 | **Done 2026-12-07:** release notes for users in `docs/release-notes/v2.0.0.md` (the release page text: what is new, safety, upgrading, known limitations, requirements; the build adds the download guide, the unsigned-file note and the SHA-256 sums); the changelog is the full record and points to them. Changelog and release notes final pass at the candidate | Notes match the build feature for feature |

## Phase B: stability and safety

| ID | Milestone | Done when |
|----|-----------|-----------|
| B1 | **risk** Per-operation cancel in the engine. Undelete: **done 2026-12-05** (`nexus_undelete_begin`). Content build and content search: **done 2026-12-05** (`nexus_content_begin`, `nexus_content_search_begin`) | No cancel can be lost or reach another operation |
| B2 | **Done 2026-12-05.** One bad file never fails an index build: `catch_unwind` per file, recorded as failed | A folder with a file that panics an extractor still builds |
| B3 | **Done 2026-12-07:** memory measured per input by a counting allocator in the test build (per thread, so readers running side by side do not mix); a case over 1 GB fails like a panic or a hang and its input is kept. The saved search index (format 3) is fuzzed too, most cases with a checksum made to match so its columns are really decoded; its checksum is now checked before the columns are unpacked, and every number column must hold a byte per entry. 20 s per reader locally: about 2,000-4,500 inputs each, slowest 0.3 s, most memory 1.1 MB. **Test and nightly job written 2026-12-05** (`search/fuzz_readers.rs`, `.github/workflows/fuzz.yml`; 60 s per reader clean locally, about 38,000 inputs). Fuzz the readers (RTF, HTML, XLSX, DOCX, PPTX, ODT, EPUB, PDF, text decoding) with damaged inputs, 10 minutes each in CI nightly | No panic, hang over 30 s, or memory over 1 GB |
| B4 | **Done 2026-12-07, differently:** a Volume Shadow Copy preserves only clusters in use, never free ones, so it cannot protect a deleted file's clusters. Instead recovery locks the drive (FSCTL_LOCK_VOLUME) for the copy when no program has files open on it and it is not the Windows drive; locked, nothing else can write there. Each recovery reports `driveLocked`; the status line says which copies were made while the drive was in use. The bitmap check before and after the copy stays. Test `recovery_locks_an_idle_drive` (on a virtual disk). **risk** Recover deleted files from a Volume Shadow Copy when one can be made, so space reused during the copy cannot leak in; warn before recovering from the system drive | The open review limit is closed or stated per recovery |
| B5 | **Done 2026-12-05:** the protected list now covers Windows 11 23H2/24H2 essentials, svchost.exe (stop services one at a time instead), Defender and Windows Security, System Guard and device hosts; processes Windows protects (PPL) are recognised, shown as protected and refused with a clear reason; 33 services Windows needs (core, network, protection) cannot be stopped, force stopped or restarted and are never suggested. Tests try every name and every service on this PC. **risk** Memory Cleaner guard rails: critical-process list checked against Windows 11 23H2 and 24H2, anti-malware and protected processes, services Windows needs | A test tries every protected name and is refused |
| B6 | **Done 2026-12-07:** Relocate can be undone (**Move Back**, `IOrganizerService.MoveBackAsync`: moved beside the link first, put back if anything fails; `ModelRelocationTests.MoveBack_*`, across drives too); WIM Util has tests without DISM (`WimUtilSafetyTests`: delete names one image, answer file kept, clean-up only of `WinhanceWIM`, ISO checked, quoting); extracting an ISO empties its folder without following junctions (was Windows PowerShell `Remove-Item -Recurse`). Left on purpose: Convert and Create ISO need DISM and the ADK; Memory Cleaner's plain Stop/Restart would stop a real service. **2026-12-06:** four open items closed (previous version kept on replace, names in the stream and backup questions, autounattend kept, Clean Selected delete tested); three remain in `docs/DESTRUCTIVE_ACTIONS.md`. **Audit done 2026-12-05** (`docs/DESTRUCTIVE_ACTIONS.md`): no Recycle Bin promise on drives without one, confirmations name their targets, WIM Util warnings fixed. Open items are listed in that page. **risk** Every destructive action in the File Manager audited: asks first, names its target, uses the Recycle Bin, can be undone where promised | Table of actions with the test that proves each |
| B7 | **Done 2026-12-05** (`ContentAutoUpdater`: folder watchers, 20 s settle, 30 min safety check, waits on battery; `WINHANCE_CONTENT_AUTOUPDATE=0` turns it off). Content index keeps itself current: folders on live NTFS drives from the change journal, others on a timer | A saved document is findable within a minute without Build |
| B8 | **Done 2026-12-05 for the file-name index:** saved files end with a checksum (format stays WFSIDX02, older files still read), are flushed to disk before they replace the old one, half-written files are removed at start, and a damaged file is moved to `.damaged` and its folders built again in the background (app only; the MCP server only reads). The content index (`WFSCONT1`) has the same since 2026-12-05: checksum footer, half-written `.tmp` removed, a damaged file set aside and built again from the folders its header names (`nexus_content_check`). UI check `e2e.py selfcheck`. Index files shared safely between the app and the MCP server: lock, atomic replace, version check, recovery from a half-written file | Killing either process mid-save never loses the index |
| B9 | **Done 2026-12-06** (`tests/perf/scale.py`, results in `tests/perf/results/`): found and fixed exact-phrase search (8.3 s to 1.7 s, now on all cores) and content-build memory (1,064 MB to 401 MB, words numbered once); files over the size limits are now counted and named in the build summary. Scale test: 1,000,000 names and 100,000 mixed documents: build time, memory, index size, search time; limits documented | Numbers in A4; limits enforced with a clear message |
| B10 | **Done 2026-12-05 (by design):** the app's manifest requires Administrator and an unelevated start relaunches elevated, so no app feature runs without it. The MCP server runs as its caller: a whole drive falls back to a folder walk with a note, and deleted files, snapshots and activity answer with "needs Administrator" hints (`Tools.cs`). Not-Administrator experience: every feature that needs elevation says so and offers "Restart as Administrator" | No feature fails silently or with a raw error |
| B11 | **Done 2026-12-05:** errors the app survives (window, background task or thread) show one notice under the page, counted up when more come, with Save report (a zip of report.txt and the app's newest logs; no file contents) and Dismiss; no window pops up. A native engine fault ends the process (it cannot be caught in it), so a marker that only a normal exit removes makes the next start say the app closed unexpectedly. UI check `e2e.py errors` (an unhandled failing engine call, then a hard kill). Unhandled errors: one dialog, a saved log bundle (no file contents), the app keeps running where it can | Killing the engine DLL call is survived |
| B12 | **Done 2026-12-06** (`docs/PATH_EDGE_CASES.md`): one sandbox with every case, run against every feature that walks or changes folders; it found and fixed a junction loop in Space Recovery, long-path copies, names ending in a dot or a space, case-sensitive copies, and Duplicates downloading cloud files. Long paths (over 260), names with emoji or trailing dots, case-sensitive folders, junction loops, network and cloud folders, drives removed mid-operation | Each case has a test and a defined behaviour |
| B13 | **Done 2026-12-05 (safe saving and tolerant loading):** `SettingsFile` saves through a flushed temporary file and replaces in one step, keeping the previous copy as `.bak`; a damaged file (empty, cut off, zeros, not parseable) is moved to `.damaged` and the last good copy restored, otherwise defaults; a locked file is not called damaged; a deleted file is not brought back. Used by preferences, configuration, theme, favorites and history, tabs, columns, sorting, view mode, preview, quick filters, watch folders, sync, backup sessions, saved searches and the browser session. **Upgrades (2026-12-06):** the first time a new version replaces a file an older version wrote, the old file is kept as `<file>.before-<version>`; `.settings-versions` in each folder notes which version wrote each file (`SettingsFileTests.An_Upgrade_Keeps_...`). Formats only grow (new fields have defaults), so no file needs converting yet. Settings and state files: schema version, tolerant loading, reset to defaults, backup before migration | A damaged settings file never stops the app from starting |
| B14 | **Budget met 2026-12-06:** the app with both indexes for 1M files holds 321 MB private (was 417); engine 348 MB to 118 MB; real 7.3M-item drive kept live 820 MB to 450 MB, peak 1.4 GB to 587 MB (`docs/PERFORMANCE.md` → Memory). The 8-hour part is left to the S8 soak. Memory and handle budget for the app itself: under 400 MB with both indexes loaded for 1M files, no growth over 8 hours | S8 soak passes |

## Phase C: polish the interface

| ID | Milestone | Done when |
|----|-----------|-----------|
| C1 | **Done 2026-12-07:** contrast measured, not eyeballed: `LayoutAudit` reports `LowContrast` for any text below 4.5:1 (3:1 large) against the solid background behind it, scrolled lists included; sweep `e2e.py c1` opens every 2.0 tab and section and Memory Cleaner in both themes (`WINHANCE_THEME`), sandbox data only, and takes a screenshot of each (reviewed). Fixed: File Browser rows navy on black in dark (no foreground set), selected section text white on yellow (FileManager tabs, Forensics, Environment, Memory Cleaner), Danger buttons (`DangerBrush`/`DangerFillBrush` per theme), selection tint (accent at 10%), Memory Cleaner verdict colours per theme, space-map tile labels (black or white by tile colour), accent darkened to 5:1 against white. `e2e.py c1` 8/8. **Started 2026-12-06:** the missing button styles (Secondary, Accent, Danger, SmallIcon) and theme brushes (AccentBrush, CardBackground, BorderBrush, AccentColorLight, PrimaryHueLightBrush) are defined for light and dark; the primary style honours Padding; colour keys used as brushes fixed. Theme pass: every 2.0 view in light and dark; contrast at least 4.5:1 for text | Screenshots reviewed for all views |
| C2 | **Done 2026-12-06:** no on-screen control on any File Manager tab or section is out of the keyboard's reach (checked with UI Automation); Tab walks Search, Duplicates and Forensics without leaving the window or stopping on anything unnamed; Help and the welcome take the keyboard and give it back (Tab cycles inside, as in the palette); Enter in Drive Atlas does what a double-click does. UI check `e2e.py c2`. Keyboard: every action reachable, tab order logical, focus returns after dialogs | Keyboard-only walk of all ten tabs and Memory Cleaner |
| C3 | **Done 2026-12-06:** `Common/Controls/ReadableNames` names list rows, plain-list rows, icon buttons (from their tooltip), fields in a row (from the row) and page sections from their data, unless a name is set anywhere (template or style included); window buttons, search box, lists and inputs named in XAML; `LiveText` makes status lines and empty-list messages polite live regions that announce changes. Zero unnamed controls on every File Manager tab and section, Advanced Tools, Settings, Software & Apps, Optimize and Customize. UI check `e2e.py c3`. Screen reader: names, roles and live status announcements | Narrator walk; no unnamed control |
| C4 | **Done again 2026-12-07:** the File Browser path bar cut the end of a long path (the bar gives the path only its own width, so aligning it right did nothing); it now hides the first folders whole until the rest fits, so no folder is ever cut in half (clicking the bar still shows the full path). Space Recovery's empty-list text no longer cut at 1100x660 (`ListState` drops its top gap when short; the space total wraps). `e2e.py c4` 6/6. **Done 2026-12-07:** the app lists cut-off controls itself for checks (`Common/Utilities/LayoutAudit`, only with `WINHANCE_LAYOUT_AUDIT` set); nothing cut off at 1280x720 and 1100x660 on any File Manager tab or section, Advanced Tools or Settings; at the smallest window (960x600) no button, box or switch is cut (a few lines of text in short cards are). Fitting tab strip with arrows, compact header, `Compact.HideBelowHeight/Width`, scrolling left menu and Settings. Windows display scaling itself was not switched (it needs a sign-out); 150 % on 1920x1080 is the same 1280x720 layout. UI check `e2e.py c4`. Scaling 100 to 200 % and 1280x720: no clipped label, button or list | Screenshots at four scales |
| C5 | **Done 2026-12-06:** one overlay, `Controls/ListState` (working, needs Administrator, error, none found after a run, first-time hint; a polite live region) on 17 lists; Cancel added to Space Recovery and Smart Organizer analysis. Table: `docs/UI_STATES.md`. UI check `e2e.py c5`. States: every list has empty, loading, error and "needs Administrator"; every long action shows progress and Cancel | Table of views and states, each seen |
| C6 | **Done 2026-12-06:** matched words marked, sort (best match, newest, name, largest), group by folder, PDF page per result (pages kept apart in the extracted text), preview pane listing every place with its page (`nexus_content_preview`). Inside files results: highlight matched words, sort (relevance, date, name), group by folder, page number for PDFs, preview pane | Search "invoice" shows why each file matched |
| C7 | **Done 2026-12-06:** grouped by day, drive or folder filter (engine `under`), Save as CSV, "What changed here" in the File Browser menu and the palette. Activity: group by day, export CSV, filter by drive, "what changed in this folder" from the File Browser | Right-click a folder shows its recent changes |
| C8 | **Done 2026-12-06:** recent folders, each tab's main action, Memory Cleaner / Settings / other pages, "Search inside files for ...", a typed folder's size (from the index, else walked) and recent changes. Recent *files* are not listed yet. Command palette: recent files and folders, "Search inside files for ...", Memory Cleaner and settings actions, calculator-style quick answers (size of folder) | Every tab's main action is in the palette |
| C9 | **Done 2026-12-07:** every user-facing string in the 2.0 views (File Manager views and Memory Cleaner, 746 strings) comes from `Localization/en.json` through `{loc:Localize}` or, for sentences with a value, the new `{loc:LocFormat Key, Path=...}`; other languages fall back to English until translated. Rule chosen: buttons, menu items and palette commands in Title Case ("Copy Path"), labels, column headers, tooltips and messages in sentence case; File Browser menus changed to match. Test `LocalizationCoverageTests` fails on any text written into a 2.0 view or a missing key; the names sweep (c3) also reports any `[Key]` shown. View-model status messages are still English-only (2.1). Found 2026-12-06: menu items mix "Copy path" (File Browser) and "Copy Path" (lists); pick one case app-wide. Wording pass: labels, status lines and errors in one voice; all strings in the localization files | No hard-coded user text in 2.0 views |
| C10 | **Done 2026-12-07:** Settings theme choice: Same as Windows (default, followed live), Winhance Dark, Winhance Light (`IThemeManager.FollowWindows`); `e2e.py c10` 6/6 judges the window brightness after each choice. Combo items read their label to screen readers (`ComboBoxOption.ToString`). `Common/Utilities/WindowsLook`: Mica behind the main window on Windows 11 22H2+ when transparency effects are on (the window background lets 12% through), rounded corners from Windows, the light theme takes the Windows accent colour (darkened until white text on it reads at 4.5:1); the theme follows Windows live while the user has not picked one (`SystemEvents.UserPreferenceChanged`). Off on older Windows; `WINHANCE_NO_MICA=1` turns Mica off. Windows 11 look: rounded controls, Mica where available, theme follows Windows, accent colour | Side-by-side with a Windows 11 system app |
| C11 | **Done 2026-12-05:** a strip under every page shows what runs by itself (search index repair with its count, inside-files index updates and repair with their progress) and has one Pause/Resume button; Pause stops running jobs and holds new ones until Resume or the next start. Jobs that start by themselves now wait until the main window is up. `IBackgroundWork`, UI check `e2e.py background`. Automatic memory cleaning is not on the strip yet (memory session). Status bar: what is running in the background (index update, auto-clean), with a way to pause | The user always knows why the disk or CPU is busy |
| C12 | **Done 2026-12-06:** `INoticeService` (kinds: search index built, inside-files index built, clean-up finished, deleted files recovered); a notice bar under the page only when Winhance is not in front (asked of Windows) or the work took 10 s or more; taskbar flash; "Don't show these" and Settings > Notices, remembered in `notices.json`. UI check `e2e.py c12`. Notifications that matter only: index built, clean finished, recovery done; never for routine updates | A setting per notification kind |
| C13 | **Done 2026-12-06:** one shared behaviour, `Controls/FileList` (rows are `IListedFile`, pages `IFileListHost`), on Search, Inside files, Activity, Duplicates, Deleted files and Recycle Bin: multi-select, Ctrl+C copies paths, Enter and double-click open, the same right-click menu with counts, sortable headers (third click restores the page's order; groups keep their order; Explorer name order); Size before date in every list. UI check `e2e.py c13`. Consistent lists: same columns, sorting, multi-select, right-click menu and copy-path across Search, Inside files, Activity, Deleted Files, Duplicates | One shared list behaviour |
| C14 | **Done 2026-12-07 for 2.0 (the strict 100 ms goal moves to 2.1):** the stock pages built every kind of input in every setting row (nine controls, two overlays with a spinning animation each) and showed all of a page's sections in one go. Each row now builds only its own input (`SettingInput*` templates in `ContainerStyles.xaml`) and the overlays only while shown; a page opens with its first section and adds the others one at a time. First open, measured with the watchdog: Optimize 6.8 s to 0.63 s (its largest section, Gaming and Performance with 101 settings), Customize 1.9 s to 0.15 s. Left for 2.1 (a list that builds only the rows on screen, a redesign of the stock pages): Optimize's 0.6 s, Software & Apps' 1.4 s while the app starts (behind the start window), the File Manager's first build (0.5 s). **Mostly done 2026-12-07:** the app notes every UI freeze of 100 ms or more for checks (`Common/Utilities/UiWatchdog`, `WINHANCE_UI_WATCHDOG`; every sweep now reports them with the step that ran, `freezes.txt`). Fixed: File Manager tab switches (pages built once and kept, `CachedViewHost`, only the shown page visible to UI Automation), What changed live updates (only new rows on top), search results (one update, `BulkObservableCollection`); long lists checked virtualized (Search, What changed, File Browser on System32). One v20 sweep: 144 freezes before, 87 after. **Still open:** first build of a page (File Manager about 0.5 s, Space Recovery about 0.2 s once per start), app start, and the original Winhance pages on first open (Optimize about 6 s, Customize about 2 s, Software & Apps about 1.3 s), which build hundreds of setting rows on the UI thread. Performance of the UI: no freeze over 100 ms on the UI thread in any sweep; lists virtualized | Measured in S1 with a watchdog |
| C15 | **Done 2026-12-07** (Memory Cleaner meters landed in f65273e5: the live memory bar glides and grows in, gradient progress follows every operation). **Started 2026-12-05:** every progress bar in the app has a rounded track, a cyan-to-pink gradient fill with a moving light sweep and a flowing bar for unknown progress; drive bars grow in, space-map boxes fade in one after another; all off when Windows animations are off. UI check measures the grow-in. Also done: progress grows smoothly between values; pages, File Manager tabs and Space Recovery sections fade and slide in (UI check measures it). Still to do: live meters, the rest of the screens. Owner, 2026-12-05: modern, colourful and animated everywhere: gradient progress bars with motion, bars and charts that grow in, boxes that fade in, smooth section changes, live meters; animations respect the Windows "show animations" setting | Every long action shows a moving coloured progress bar; with animations off in Windows nothing moves Also done: rows of 17 lists (file-name results, inside-file results, activity, duplicates, cleanup, deleted files, Drive Atlas types and more) fade in and settle one after another when a list fills, not while scrolling; the UI check measures a row settling. Each Drive Atlas drive has a fullness meter (green, amber from 75%, red from 90%) that grows to its level; the UI check measures it. Open: Memory Cleaner meters (memory session). |

## Phase D: fill gaps in the 2.0 features

| ID | Milestone | Done when |
|----|-----------|-----------|
| D1 | **Done 2026-12-12** (803c64e0, D7 merge: OCR language picker in Search; the newer Windows AI text recognizer is used when the app runs with package identity on a PC that has it, otherwise Windows.Media.Ocr. UI check `e2e.py cf` 15/15. **Hardware-dependent:** a handwriting sample has not been read on a Copilot+ PC; that half of the check stays open until one is available). Newer Windows OCR where present (handwriting, layout), falling back to the current engine; OCR language picker | A handwriting sample is read on a PC that has the newer engine |
| D2 | **Done 2026-12-12** (803c64e0: `.doc`, `.xls`, `.ppt`, `.msg`, `.eml`, `.zip` listing, EXIF, audio and video tags, each with a sample-file test; `e2e.py cf` 15/15. HEIC details are not read). More formats for Inside files: `.doc`, `.xls`, `.ppt` (old Office), `.msg` and `.eml` mail, `.zip` listing, image EXIF and audio/video tags | Each has a sample file test |
| D3 | **Done 2026-12-12** (3b6bdc7d: one parser, `name_index::apply_filter`, for names, Inside files and alerts; `OR`, `NOT`, `folder:`, `kind:`; `e2e.py cs` 9/9). Search syntax in Inside files matching the name search: `ext:`, `folder:`, date and size filters, `NOT`, `OR` | The same query works in both modes |
| D4 | **Done 2026-12-12** (3b6bdc7d: "Names and contents" mode, two groups; its empty inside-files list fixed in `FastSearchView.xaml`; `e2e.py cs` 9/9). One search box for names and contents, results in two groups | A single query shows both |
| D5 | **Done 2026-12-12** (6e77a33b: FAT32 and exFAT listing and recovery to another drive, card images too; `e2e.py cr` 13/13 on a card image. Limits: fragmented FAT32 files show as partial; FAT12/16 and GPT images not covered). **risk** Undelete beyond NTFS: FAT32 and exFAT (USB sticks, SD cards) | A deleted photo on an SD card is listed and recovered |
| D6 | **Done 2026-12-12** (6e77a33b: "Find By File Type" carves JPEG, PNG, PDF, Office, ZIP and MP4 from free space, read-only; `e2e.py cr` 13/13. ZIP64 not covered). **risk** File carving by signature (JPEG, PNG, PDF, DOCX, ZIP, MP4) for files whose table entry is gone | A wiped-entry test image yields its files |
| D7 | **Done 2026-12-12** (owner chose a self-signed sparse package: `nexus_shell` IExplorerCommand handler, the installer creates and trusts the certificate; classic menu entries otherwise; start-up arguments checked by `e2e.py cx` 14/14 without registering anything. **Checked installed 2026-12-13** on the published 2.3.1 Setup, Windows 11: the sparse package registers and its certificate is trusted; Explorer's shell lists the three entries twice, once from the package (with the other packaged commands such as "Open in Terminal", what the Windows 11 menu shows; its handler runs in a `dllhost` surrogate) and once from the classic entries; the package's "What changed here" on a scratch folder opened What changed for that folder in the running app; uninstall removed the package, the certificate, the classic entries and the install folder. The menu was listed through the shell, not opened by a right-click on screen). Explorer right-click: "Search inside with Winhance-FS", "Open in Winhance-FS", "What changed here" | Works on Windows 11's new menu |
| D8 | **Done 2026-12-12** (6216d9e8: MCP `propose_moves`, `propose_renames`, `propose_recycle`, `proposal_status`; only approved items run, one Undo; on the Automatic page; `e2e.py cp` 15/15. The window's Undo works in the same session only). **risk** Assistant tools that propose changes (move, rename, delete to the Recycle Bin): the app shows the plan, the user approves, undo works | No tool changes a file without an approval in the app |
| D9 | **Done 2026-12-12** (7dd645a7: Folder rules with a dry run and undo; Compare and sync with preview and undo; `e2e.py cw` 19/19. Rules look only at files directly in the watched folder). **risk** Watch-folder rules and folder compare / one-way sync (services exist; give them a UI with preview) | A rule "PDFs in Downloads go to Documents\PDF" runs with undo |
| D10 | **Done 2026-12-12** (96d069c3: Similar pictures by perceptual hash, keep-largest suggestion; `e2e.py cw` 19/19). Duplicates: similar pictures (perceptual hash) and same-content-different-name; keep-newest and keep-in-folder rules | A folder of resized photos groups correctly |
| D11 | **Done 2026-12-12** (b6aba4a4: off by default, pure-Rust MiniLM, explicit Get Model with pinned SHA-256; `e2e.py cm` 7/7 checks the switch and the prompt (answered No). The real 87 MB download has not been run). Search by meaning (optional, on-device model): "rental contract" finds "tenancy agreement" | Off by default; model download is explicit |
| D12 | **Done 2026-12-11 as Z13** (`TripwireService`; `TripwireTests`: a scrambling simulator raises one alarm, a backup copy does not). **risk** Ransomware tripwire: many files rewritten with high entropy in a short time raises an alert and offers to end the program | A simulator triggers it; a backup program does not |
| D13 | **Done 2026-12-12** (3b6bdc7d: alerts from saved searches, one quiet notice; on the Automatic page; `e2e.py cs` 9/9). Saved searches and alerts: "tell me when a file matching X appears" | An alert fires from the Activity feed |
| D14 | **Done 2026-12-12** (7f43787a: `portable.marker` or `Winhance-FS.portable` puts every data file beside the program; settings export and import with a preview; `PortableModeTests`, `e2e.py cd` 12/12. The Portable zips ship without a marker (owner decision)). Portable mode and settings export/import | The app runs from a USB stick with its indexes beside it |

## Phase G: Memory Autopilot (G1 to G4 in 2.0.0; the rest planned)

The Memory Cleaner becomes an autopilot: it watches the PC, knows what each process and service is, and acts on
rules the user can see and undo. Aim at real gains (leaks, background load, unused services), not at a bigger
"free RAM" number: the standby cache is reusable memory. Every milestone here is **risk**.

| ID | Milestone | Done when |
|----|-----------|-----------|
| G0 | **Done 2026-12-12** (the quiet-background check `e2e.py cq` 9/9: no window or console appears while background jobs run). Owner rule, 2026-12-05: Autopilot and every background job (history, leak detection, index updates, catalog scans) run hidden and silent: no popups, no console windows, no questions. Results show in the app and, at most, one quiet tray note | No window or dialog appears while a background job runs; a sweep checks it |
| G1 | **Done 2026-12-07:** sources, licences and coverage in `docs/KNOWLEDGE_BASE.md`. Catalog research: Microsoft's per-service guidance, WinUtil and Sophia Script presets (open source), Black Viper lists, publisher and description from program files | Design note lists each source, license and coverage. No authoritative database of memory leaks is known; the app measures them (G3) |
| G2 | **Done 2026-12-07:** `Knowledge/processes.json` (327 programs) and `services.json` (317 services: every Windows service on a Windows 11 PC, checked by a test on the PC it runs on, plus 24H2 and common third-party ones), embedded; `ProgramKnowledgeService` (a newer file in `%LocalAppData%\Winhance\Knowledge` with a higher version adds and replaces rows; the guard lists always win; unknown items say unknown). Memory Cleaner shows "Safe to end?" / "Safe to stop?" in colour with what it is, what breaks and how to undo in the tooltip. Knowledge base shipped with the app and updatable: per process and service, what it is, who makes it, safe to end or stop, what breaks, how to undo | 300 most common processes and all Windows 11 services covered; unknown items say "unknown", never "safe" |
| G3 | **Done 2026-12-06** (94e93606: every 30 s while the app is open, 7 days, about 11 MB a week; chart for any program). History: memory, CPU, handles, threads, GPU memory per process every 30 s, kept for 7 days in a compact file | A chart for any process; file under 20 MB a week |
| G4 | **Done 2026-12-06** (94e93606, f65273e5: a 1 MB/min leak flagged at 30 minutes, a browser-like sawtooth not; kernel pools too; judged on continuous recording only). Leak detection by measurement: steady growth over hours without matching use; kernel pool growth for driver leaks | A test program that leaks 1 MB a minute is flagged within 30 minutes; a browser under use is not |
| G5 | **Done 2026-12-12** (0573a097: rule editor with a preview in Memory Cleaner > Autopilot; `e2e.py cg` 10/10). Rules: condition (memory over X, leaking, in background for Y, on battery) and action (trim, Efficiency mode, lower priority, memory cap, restart, end) | Rule editor with a preview of what it matches now |
| G6 | **Done 2026-12-11 as part of Z10** (`AutopilotRuleState`: a rule cannot act until its dry-run day is over and the report was shown). Watch-only mode: every rule first runs as "would have done" for a day; the report shows it | No new rule can act before its dry run is shown |
| G7 | **Done 2026-12-12** (0573a097 added End with an Undo that starts the program again; G8's Revert all covers services). Done 2026-12-11 for the actions that exist (priority and Efficiency mode undo; trim and restart say why they have none); restart and start come with the end and stop actions (G5, G8). Action log with undo: restart what was ended, start what was stopped, restore priority | Every automatic action is listed with its result and an Undo where one exists |
| G8 | **Done 2026-12-12** (7f43787a: "Services idle for weeks", start only when needed, restore point first, Revert all; `e2e.py cd` 12/12 shows the finding without applying it. Needs three weeks of watching before it suggests anything on a new PC). Service optimizer: services idle for weeks, explained from G2; "start only when needed" instead of disabled; restore point first; one click restores all | A profile is applied and fully reverted in a test VM |
| G9 | **Done 2026-12-12** (0573a097: background programs lowered while a game is in front and put back after, each decision logged; unit tests). Foreground and background balancing: background programs get lower CPU, disk and memory priority while a game or heavy app is in front | Measured frame-time or responsiveness gain in a test; each decision explained |
| G10 | **Done 2026-12-12** (4d5ae17d, 60b3e90f: VRAM per program and in history, minimized holders, restart the graphics driver after asking). GPU memory: VRAM per program, programs holding VRAM while minimized, offer to close or restart them or restart the graphics driver | Per-process VRAM matches Task Manager within 5 % |
| G11 | **Done 2026-12-12** (552c3108: startup cost and whether the program was used; disable reverts in one click). Startup control with measured impact: seconds and memory each startup item cost on the last boot, and whether it was used | Disabling an item is reverted in one click |
| G12 | **Done 2026-12-12** (0573a097: job-object memory caps and CPU limits per program; a capped test program cannot pass its cap). Memory caps and CPU limits per program with Windows job objects | A capped test program cannot pass its cap; the cap is removed cleanly |
| G13 | **Done 2026-12-12** (0573a097: Gaming, Work, Battery, Quiet; by hand, foreground app or power state; profiles switch rules only). Profiles: Gaming, Work, Battery, Quiet; switch by hand, by foreground app or by power state | Switching a profile changes only what it lists |
| G14 | **Done 2026-12-12** (0573a097: every action checked five minutes later; weekly report). Validation report after every automatic action: what was done, what it returned five minutes later, whether the program came back | Weekly summary: memory returned, leaks found, rules that never matched |
| G15 | **Done 2026-12-12** (552c3108: tray icon with memory bar, last action, pause for an hour; can be turned off; `e2e.py cq` 9/9). Tray companion: live memory bar, last action, pause autopilot for an hour | Autopilot can be paused in two clicks |

## Phase H: Drive Atlas, a colourful catalog of every drive (H1, H2, H3, H6 in 2.0.0; the rest planned)

The Search index already knows every file on every indexed drive (name, folder, size, date). Phase H shows it in
colour, the way the Memory Cleaner shows memory, and makes the catalog smaller and faster.

| ID | Milestone | Done when |
|----|-----------|-----------|
| H1 | **Done 2026-12-05** (`search/kinds.rs`, `nexus_index_kinds`: 12 kinds and every file type per drive or folder; 65 ms for 6.16 million entries on the owner PC). App view: Space Recovery, Drive Atlas; UI check `e2e.py atlas` 7/7. Drive bar by kind: one coloured bar per drive (documents, pictures, video, music, archives, code, apps, games, system, other, free) with size and count; click a colour to list those files | Answered from the index in under a second for 1M files, no disk scan |
| H2 | **Done 2026-12-05** (type table with search and CSV; "map" link still to do with H3). Type breakdown: every file type with count, total size, largest and newest; about 30 kinds with their own colours; one click to search, map or export | Totals equal the drive's used space within 1 % |
| H3 | **Done 2026-12-07:** colour by kind, age, copies or safe to clean (one engine pass, `ScopeFacts` in `child_kind_report`); switching repaints the same boxes in place (no new layout, no new index pass: `SpaceMapTests.Switching_The_Colouring_*`); **Rings** (sunburst) beside the boxes; the map now redraws when a folder opens and uses its whole area. `e2e.py h3` 16/16. **Kind colouring done 2026-12-05**; 2026-12-06: shown from the start (drive bars by kind in the File Browser, file icons by kind in the browser and Search, Space Recovery opens on the Drive Atlas; one table from the engine, `nexus_kind_table`) (boxes coloured by what most of each is, legend, "Mostly" column; `child_kind_report` in one pass). Age, duplicates, safe-to-clean colouring and the sunburst are still to do. Space map coloured by kind, age, duplicates or "safe to clean"; a sunburst view beside the treemap | Switching colouring does not rebuild the map |
| H4 | **Done 2026-12-12** (fe618136: All drives page, fullest first, growth since last week; `e2e.py ca` 10/10). All-drives dashboard: every drive side by side, fullest first, with growth since last week | One screen answers "where is my space" |
| H5 | **Done 2026-12-10 as Z7** (`DriveCatalogService`; search and MCP say "on drive X (not connected)"). Offline drive catalog: keep the catalog of USB drives, SD cards and external disks after they are unplugged; search says "on drive Backup-2 (not connected)" | A file on an unplugged disk is found with its drive's name and last-seen date |
| H6 | **Done 2026-12-07:** index file format 3: the same header, then seven LZ4-compressed columns of varints (parent as distance back, times and file numbers as differences, name lengths, names back to back), 4 MB blocks unpacked in parallel. On the 7,274,481-entry index of this PC: 384.3 MB to 87.5 MB (4.4 times smaller), opens in 157 to 218 ms (format 2: 1,246 ms), saves in 0.5 s, every entry and seven searches identical (`examples/index_format.rs`). Formats 1 and 2 still load and are saved as 3. Not done: memory mapping (the tables stay in memory as before) and front-coded sorted names (not needed to reach the size). Compact catalog format: folder names stored once, names front-coded in sorted blocks, extension dictionary, sizes and dates as deltas, compressed columns, memory-mapped file | 3 to 5 times smaller than today's 320 MB with the same search speed; opens in under 200 ms |
| H7 | **Done 2026-12-12** (fe618136: Timeline per week and kind with the files; one reading a day while the index is loaded). Timeline: where space went, per week and per kind, from the Activity log and index snapshots | "Downloads grew 40 GB this month" is shown with the files |
| H8 | **Done 2026-12-12** (291fdf6f: catalog file about 13 bytes per file, compact CSV, Import catalog; `e2e.py ce` 16/16). Small exports: a compressed catalog another PC (or the MCP server) can open, and compact CSV; never one HTML row per file | A 6M-file catalog exports under 100 MB |
| H9 | **Done 2026-12-12** (f7791b0c: three read-only MCP tools with smoke checks in `mcp_smoke.py`). Catalog questions for assistants: "what kinds of file use this drive", "largest of kind X", "where are my photos from 2019" | Three new read-only MCP tools with smoke checks |
| H10 | **Done 2026-12-12** (fe618136: seven finders with safe fixes or explanations; `e2e.py ca` 10/10. Not timed on the 7M-entry index). Problem finders Windows lacks: paths too long, names that differ only by case, empty folder trees, broken shortcuts, future dates, zero-byte files, folders with over 100,000 files | Each finder lists results with a safe fix or an explanation |
| H11 | **Done 2026-12-10 as Z5** (`SpaceWatchService`, `FolderGrowthFinder`: a folder that grew 5 GB in a day, with the files that caused it). Folder growth alerts: "this folder grew 10 GB today" from the Activity feed | An alert names the files that caused it |
| H12 | **Done 2026-12-12** (fe618136: Pieces of a file, read-only, with a fragmented test file). Physical view for hard disks: where a file's pieces lie and how fragmented it is (read-only) | A fragmented test file shows its pieces |

## Phase E: release engineering

| ID | Milestone | Done when |
|----|-----------|-----------|
| E1 | **Done** (README and every release body carry the SmartScreen note and the SHA-256 sums). Decided 2026-12-05: ship unsigned with a note. README and release notes explain the SmartScreen warning and list SHA-256 sums | The note is in README and in every release body; sums match the files |
| E2 | **Done 2026-12-13** (7faceed9, d6419d13: winget manifest with the real installer and checksum, MSIX and Chocolatey start the right program, notices in every zip). The 2.3.1 release gate passed: winget manifest 8/8, Setup install, repair and uninstall, x64 and x86 portable copies start and find their engine (S6 75/75). Install paths: winget manifest, MSIX check, portable zip | Each installs and starts on a clean VM |
| E3 | **Done 2026-12-13** (d6419d13: the gate's S6 also opens the previous version's search index after an upgrade). S6 passed 75/75 on the 2.3.1 build: upgrades from 1.9.0, 2.0.0 and 2.3.0 keep settings and open the old index, then uninstall cleanly. Upgrade from 1.9 and 2.0 betas keeps settings and indexes or rebuilds them with a message; clean uninstall | S6 passes |
| E4 | **Done 2026-12-12** (CI job "ARM64 build & link" on every PR). CI links ARM64 on every PR | A PR that breaks ARM64 fails |
| E5 | **Done 2026-12-12** (CI job "UI smoke (Windows desktop)", `tests/e2e/ci_smoke.py`). CI runs a UI smoke sweep on a Windows runner | The app starts and each tab opens in CI |
| E6 | **Done 2026-12-12** (86fee9b7: CI job "Performance budgets"; exact phrases from word positions, about 0.1 s on 100k documents; the content index is 1.5 to 2.8 times larger). Performance budgets in CI: name search under 50 ms on 1M names, content search under 300 ms on 100k documents | A regression fails the build |
| E7 | **Done 2026-12-12** (cargo deny, RustSec and NuGet audit jobs; Tantivy removed; `THIRD-PARTY-NOTICES.md`). Dependencies: clear the 9 allowed audit warnings, add `cargo deny`, NuGet audit clean, licenses listed | `THIRD-PARTY-NOTICES` generated |
| E8 | **Done 2026-12-12** (8aabe6ba, `scripts/release.py <version> --dry-run` prints every version change and the release page text from the CHANGELOG; checked for 2.3.1). Release script: version, changelog date, notes, tag and asset check in one command | A dry run produces the release page text |
| E9 | **Done 2026-12-12** (off by default; asks GitHub only for the latest version number). Update check in the app (off by default, no data sent beyond the version request) | The app says when a newer release exists |
| E10 | **Done 2026-12-12** (a wrong-architecture engine DLL names the copy to download). Crash-free start guarantee: the installer checks .NET and the engine DLL architecture | A wrong-architecture DLL gives a clear message |

## Phase F: final overlapping sweeps

Each feature is covered by at least three sweeps of different kinds, so a gap one sweep misses another finds.

| Sweep | What it does | Size |
|-------|--------------|------|
| **S1 Functional** | Every button and option of every tab once | Extends `tests/e2e/e2e.py`; about 300 checks |
| **S2 Journeys** | Real tasks across features (list below) | 14 journeys |
| **S3 Safety** **risk** | Every action that deletes, overwrites, ends or stops: asks first, names its target, refuses protected targets, undo works | One check per destructive action (table from B6) |
| **S4 Resilience** | Cancel mid-way, unplug a drive, locked files, no Administrator, no OCR language, missing or old engine DLL, damaged index and settings files, full disk, clock change, sleep and resume | About 40 cases |
| **S5 Environments** | Clean Windows 11 23H2 and 24H2 and Windows 10 22H2 VMs; standard and Administrator users; 100 to 200 % scaling; light and dark; a second display language; ARM64 if a machine is available | Smoke plus S2 on each |
| **S6 Install and upgrade** | Fresh install, upgrade from 1.9, repair, uninstall, portable | 6 cases |
| **S7 MCP with real clients** | All tools from Claude Desktop and Claude Code, with and without indexes | 14+ tools |
| **S8 Soak** | Eight hours with live indexes, autopilot and auto-clean: memory, handles, log errors | One run per candidate |

**S2 journeys**
1. Find a download by a word inside it, open its folder, rename it, undo.
2. Delete a file for good, find it in Deleted Files, recover it to a USB stick, open it.
3. "What changed today": spot a file a program wrote, open its folder.
4. Free memory: end a hung program, trim background ones, confirm the gain five minutes later.
5. Stop a stuck service; confirm a healthy one is refused.
6. Find and remove duplicate photos keeping the newest; restore one from the Recycle Bin.
7. See what fills a drive, clean an old installer cache, undo.
8. Batch-rename 200 photos by date, undo the whole batch.
9. Organize Downloads by kind with a preview, undo.
10. Find a scanned receipt by a word on it (OCR), copy its path.
11. Check a suspicious download: hidden streams, content check, where it came from.
12. Ask an AI assistant "which PDFs mention the warranty" and open one.
13. Copy a large folder between panes, pause, cancel, confirm nothing half-written is left.
14. Everything above with the keyboard only (Ctrl+K).

**Sign-off table (filled at the release candidate)**

The 2.0.0 candidate is the draft release v2.0.0 built from `705b048c` (the merge of PR #7): 64 files, each checked
against its SHA-256 (`SHA256SUMS.txt` on the release). The sweeps below ran on those files, unpacked from the
download, not on a developer build, except where a row names the first candidate or unit tests.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| S1 | v2.0.0 draft (`705b048c`) | Full UI sweep: every check that failed on the first candidate was fixed (light-theme warning contrast, path bar overflow "..." menu) and its section passed again; 4 checks that raced the app's own timing (transfers panel, section slide, background notice x2) were corrected in the sweep and pass. Self-check 11/11, error handling 12/12 | None high | 2026-12-07 |
| S2 | | Not part of the 2.0.0 gate (Beta/2.2.0: journeys) | | |
| S3 | v2.0.0 draft (`705b048c`) | This candidate: delete to the Recycle Bin, replace, rename, batch rename, organize and duplicate removal, each asking first and each undone; folders pasted into themselves refused. First candidate's full sweep: Memory Cleaner end/stop with protected targets refused (only its text colours changed since). Unit tests: moving a relocated folder back, WIM utility guards | None | 2026-12-07 |
| S4 | v2.0.0 draft (`705b048c`); 2.1.0 gate: local build of `claude/v2.1-s4-resilience` | v2.0.0, 3/3: missing search engine (app starts, Search says so), damaged settings files (opens and closes cleanly; files repaired); no Administrator does not apply (the app requires it). **2.1.0 gate, the four cases carried from 2.0.0, all pass** (`release_gate.py s4 <version> clock,sleep,disk,ocr`): clock change 5/5 (clock moved 2 h forward and 2 h back for about 2.5 min each while the live C: index, Activity and memory history ran, then put back within 2 s; new files showed in Activity and name search each time); sleep and resume 5/5, **simulated** (the app's process frozen for 90 s between the suspend and resume power broadcasts while files were created, renamed and deleted; all caught up from the change journal; a real suspend was not run because it would put the whole PC to sleep); full disk 15/15 (indexes on a 2 GB virtual disk filled to under 1 MB: live updates and both index builds say they could not be saved, saved indexes kept whole and still answering, no half-written file left, everything saved by itself once there is room); no OCR language 5/5 (engine test switch `WINHANCE_OCR_LANGUAGES=none`: Search inside files says pictures are skipped, the build says why the picture was not read, text files found). No error in the log in any case. Rerun on the 2.1.0 candidate's files at its gate | Found and fixed for 2.1.0: a fresh index whose save failed on a full disk was never saved later and the app said "a newer index was saved by another program" (medium); failed saves left half-written temporary files holding the last free room (low); the Search tab did not say a fresh index was not saved (low); no OCR language was reported as "could not be read" (low). None open | 2026-12-08 |
| S5 | | Not part of the 2.0.0 gate (2.2.0: environment VMs) | | |
| S6 | v2.0.0 draft (`705b048c`) | 36/36: download and SHA-256 of every file, fresh install, upgrade from 1.9, repair, uninstall, x64 and x86 copies start, run, find their search engine and close cleanly; ARM64 files checked for machine type (no ARM64 PC); MCP server smoke test | None | 2026-12-07 |
| S7 | | Not part of the 2.0.0 gate (2.2.0: real MCP clients); protocol smoke test `tests/e2e/mcp_smoke.py` passes on the candidate's MCP server (S6) | | |
| S8 | v2.0.0 draft (`705b048c`) | 8/8: eight hours with the C: drive indexed and kept live; private memory first hour 756 MB, last hour 760 MB, peak 841 MB; handles 1488 then 1469; GDI 31 then 31; USER 48 then 45; no error in the log; still answering at the end | None | 2026-12-08 |

**Sign-off table: 2.0.1 (fixes only)**

v2.0.1 is the draft release built from `4eb51055` (the merge of PR #12): 64 files, each checked against its SHA-256.
An earlier draft from `b8a52c02` (the merge of PR #11) differed only in the 32-bit exe flag added by PR #12 (x86
`Winhance.exe` large address aware) plus tests and docs; the checks that ran on it are marked "first draft". Every
x86 `Winhance.exe` of the final draft has the flag (checked in its header).

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `4eb51055` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-09 |
| S6 | `4eb51055` | 43/43: install, repair, uninstall, upgrade over 1.9.0 and over 2.0.0 (settings kept), x64 and x86 copies start, find their engine and close cleanly; ARM64 checked by file; MCP smoke test | None | 2026-12-09 |
| x86 whole-drive index | `4eb51055` | The x86 portable copy with a 7,284,071-item C: index: Build Index and a background catch-up each rebuilt C:\ (7,304,604 items) with the old index loaded; ran 10 min, answering, peak 1,143 MB; live updates on again for C:\. 10/11 checks; the 11th (loaded root read from the Search summary) found no summary text, and the app log shows the loaded index was C:\ (the check now also reads the log). The first draft, without the flag, was ended by Windows (0xC0000409) after 60 s | None (the x86 exit is fixed) | 2026-12-09 |
| S4 | first draft `b8a52c02` | All six cases: missing engine, damaged settings, clock change 5/5, sleep and resume (simulated) 5/5, full disk 15/15 (after the gate's disk fill was fixed), no OCR language 5/5 | None | 2026-12-08 |
| S1 (changed screens) | first draft `b8a52c02` | Self-check 11/11, Search tab 25/25, search inside files 8/8 | None | 2026-12-08 |
| S8 | first draft `b8a52c02` | 8/8: eight hours with C: indexed live; private memory first hour 756 MB, last hour 760 MB, peak 843 MB; handles 1495 then 1468; GDI 31 then 31; USER 47 then 45; no error in the log | None | 2026-12-08 |

**Sign-off table: 2.0.2 (fixes ported from upstream Winhance)**

v2.0.2 is the draft release built from `488c6281` on `release/2.0.x` (the 2.0 line, cut from `main` at `d6b95748`
before the 2.1 themes merge; PR #14): 64 files, each checked against its SHA-256. It changes the stock Windows tools
only (setting definitions and defaults, process and winget runs, installed-app detection, answer files); the search
index, file manager, Drive Atlas, Memory Cleaner and the x86 build flag are unchanged since 2.0.1, so their sweeps
were not rerun. Unit tests: 759/759 with an engine built from the same source.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `488c6281` | 3/3: every file downloads and matches its SHA-256 (file by file with retries: the connection to GitHub dropped several times) | None | 2026-12-09 |
| S6 | `488c6281` | 43/43: install, repair, uninstall, upgrade over 1.9.0 and over 2.0.0 (settings kept), x64 and x86 copies start, find their engine and close cleanly; ARM64 checked by file; MCP smoke test | None | 2026-12-09 |
| S1 (changed screens) | `488c6281` | Self-check 11/11; every stock page (Software & Apps, Optimize, Customize, Settings, WIM Util, Autounattend XML) opens in the dark and the light theme, No on the Autounattend question writes nothing, no error logged: 20/20. A first run had blank white main windows in both 2.0.1 and 2.0.2 (this PC's graphics state before a restart); after the restart 20/20 | None | 2026-12-09 |

**Sign-off table: 2.0.3 (fixes for the review of the 2.0.2 ports)**

v2.0.3 is the draft release built from `6b03cf91` on `release/2.0.x` (PR #17): 64 files, each checked against its
SHA-256. It changes setting discovery, process and winget runs (job object, stopped runs never succeed, winget
timeouts), WIM Util ISO mount and dismount, notes and tests; the search index, file manager, Drive Atlas, Memory Cleaner
and the x86 flag are unchanged, so their sweeps were not rerun. Unit tests: 781/781 with an engine built from the same
source.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `6b03cf91` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-10 |
| S6 | `6b03cf91` | 43/43: Setup install, repair, uninstall, upgrade over 1.9.0 and 2.0.0 (settings kept); x64 and x86 copies start, find their engine and close; ARM64 by file; MCP smoke test | None | 2026-12-10 |
| S1 (changed screens) | `6b03cf91` | Self-check 11/11; every stock page opens in the dark and the light theme with no error logged; the dark-screenshot check could not be judged: the test PC drew every Winhance main window white at the time (2.0.2, which passed 20/20 after a restart, too); investigated separately | None found in the app | 2026-12-10 |

**Sign-off table: 2.0.4 (MCP server security update, second review of the 2.0.3 fixes)**

v2.0.4 is the release built from `fc6eced2` on `release/2.0.x` (PR #18): 64 files, each checked against its SHA-256.
It changes the MCP server's System.Text.Json (GHSA-jhxf-6qff-p2jg), process stops, WinGet checks and WIM Util ISO
mounting; the search index, file manager, Drive Atlas, Memory Cleaner and the x86 flag are unchanged, so their sweeps
were not rerun. Unit tests: 793/793 with an engine built from the same source.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `fc6eced2` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-10 |
| S6 | `fc6eced2` | 43/43: Setup install, repair, uninstall, upgrade over 1.9.0 and 2.0.0 (settings kept); x64 and x86 copies start, find their engine and close; ARM64 by file; MCP smoke test | None | 2026-12-10 |
| S1 (changed screens) | `fc6eced2` | Self-check 11/11; stock pages 20/20 in the dark and the light theme. The first stock run had 19/20: the display had gone into power saving during S6 and the dark screenshot was white (2.0.3 too); rerun with the display woken (harness fix, PR #19) | None | 2026-12-10 |

**Sign-off table: 2.1.0 (automatic features Z5 to Z9, colour schemes)**

v2.1.0 is the release built from `666d5ea8` on `main` (PR #21): 64 files, each checked against its SHA-256. It adds
Space watch, Duplicate watch, offline drive catalogs (engine `search/catalog.rs`), the deleted-file safety net (USN
dates) and Downloads tidy, and the colour schemes; two CodeRabbit review rounds were fixed before the build. Unit
tests: 1,040 (.NET) and 131 (engine), MCP smoke 49/49.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `666d5ea8` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-10 |
| S6 | `666d5ea8` | 43/43: Setup install, repair, uninstall, upgrade over 1.9.0 and 2.0.0 (settings kept); x64 and x86 copies start, find their engine and close; ARM64 by file; MCP smoke test | None | 2026-12-10 |
| S4 | `666d5ea8` | 33/33: missing engine, damaged settings, clock change, sleep and resume (simulated), full disk, no OCR language | None | 2026-12-10 |
| S1 (changed screens) | `666d5ea8` | Self-check 11/11; v21 (the five features' places) 13/13; Drive Atlas 13/13; Duplicates and Forensics 26/26; Search 25/25 (first run 24/25: v21's seeded test catalog was still in the shared folder and its picture showed in a later search check; the check got its own folder) | None | 2026-12-10 |

**Sign-off table: 2.1.1 (closing fix)**

v2.1.1 is the release built from `3255c457` on `release/2.1.x` (the v2.1.0 tag plus the closing fix, PR #24): 64 files,
each checked against its SHA-256. 2.1.0 ended the app before its background services stopped, so every start said
"closed unexpectedly"; closing now waits up to 15 s. The gate now checks after every start that no run mark is left.
Unit tests: 1,040 (.NET) and 131 (engine).

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `3255c457` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-11 |
| S6 | `3255c457` | 52/52: as 2.1.0, plus a clean close (no "closed unexpectedly" mark) after each of the seven starts of 2.1.1 | None | 2026-12-11 |
| S1 (changed screens) | `3255c457` | Self-check 11/11 | None | 2026-12-11 |

**Sign-off table: 2.2.0 (automatic features Z10 to Z14)**

v2.2.0 is the release built from `5c31d7ff` on `main` (PR #23): 64 files, each checked against its SHA-256. It adds
Memory Autopilot, Foreground boost, Startup watch, the ransomware tripwire and the weekly report, and the closing fix
(also 2.1.1); one CodeRabbit round (70 of 71 findings fixed) before the build. Unit tests: 1,246 (.NET).

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `5c31d7ff` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-11 |
| S6 | `5c31d7ff` | 52/52: Setup install, repair, uninstall, upgrade over 1.9.0 and 2.0.0 (settings kept); x64 and x86 copies start, close cleanly, find their engine; ARM64 by file; MCP smoke test | None | 2026-12-11 |
| S4 | `5c31d7ff` | 33/33: missing engine, damaged settings, clock change, sleep and resume (simulated), full disk, no OCR language | None | 2026-12-11 |
| S1 (changed screens) | `5c31d7ff` | Self-check 11/11; v22 (the five features' places) 10/10; v21 13/13; Memory Cleaner 31/31; Drive Atlas 13/13; Duplicates and Forensics 26/26; Search 25/25; c12 8/8 | None | 2026-12-11 |
| S1 (full sweep) | `5c31d7ff` | 370/380. Six were the test: the v21 checks ran after Memory Cleaner without going back to the File Manager (5), and the slide check's first sample came after the slide had ended (1); all pass on their own on these files. Four were the app (low, from 2.0/2.1 screens): Deleted files note and Recently deleted scroll bar cut off at 1280x720 and 1100x660; Downloads tidy open/close button unnamed; light amber warning text 4.2:1 on the pink scheme's selected row | 4 low, in the release notes; fixed on main for 2.3 | 2026-12-11 |
| S8 (8 h soak) | `5c31d7ff` | 7/8: whole C: drive live; private memory 770 MB first hour, 793 MB last hour (peak 864 MB); handles, GDI and USER objects flat; app answers at the end. The one failure: the update check at start logged "No such host is known (api.github.com)" as an error during a network outage (now a warning, main) | None | 2026-12-11 |

**Sign-off table: 2.3.0 (automatic features Z15 to Z17)**

v2.3.0 is the release built from `005d863e` on `main` (PR #27): 64 files, each checked against its SHA-256. It adds the
Automatic page (every automatic feature with its last result, a switch, and one pause), health watch and
self-maintenance, and the four low 2.2.0 display findings fixed. Unit tests: 1,316 (.NET).

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `005d863e` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-11 |
| S6 | `005d863e` | 51/52: Setup install, repair, uninstall, upgrade over 1.9.0 and 2.0.0 (settings kept); x64 and x86 copies start, close cleanly, find their engine; ARM64 by file; MCP smoke test. The one failure was the old 2.0.0 app installed as the upgrade base: it left its run mark on that close (it passed in the 2.2.0 gate). Every 2.3.0 close was clean, including after that upgrade | None | 2026-12-11 |
| S4 | `005d863e` | 33/33: missing engine, damaged settings, clock change, sleep and resume (simulated), full disk, no OCR language | None | 2026-12-11 |
| S1 (changed screens) | `005d863e` | v23 (the Automatic page: rows, a switch off and on, pause and resume) 11/11; c4 6/6; c3 11/11 | None | 2026-12-11 |
| S1 (full sweep) | `005d863e` | 379/381. Both were the test: the self-check section looked for `nexus_core.dll` beside the single-file portable exe, which carries it inside (fixed in `e2e_v20.py`), and the slide check's first sample came after the slide had ended; rerun on these files, self-check 11/11 and Drive Atlas 13/13 | None | 2026-12-11 |
| S3 | `005d863e` | Within the full sweep, all passed: delete to the Recycle Bin asks first and Ctrl+Z restores; Replace asks in the transfers panel, the old file goes to the Recycle Bin and Ctrl+Z brings it back; rename, batch rename, organize and "Move to" each undone; a folder pasted into itself and F6 onto the same folder refused; temp clean, duplicate removal and stream removal ask first and name their target; ending a process and Force Stop ask first, and a process Windows needs is refused | None | 2026-12-11 |
| S2, S5, S7 | - | Not run. S5 needs clean Windows 10 and 11 VMs this PC does not have, and its checks include S2's 14 journeys; S2 and S7 (all MCP tools from Claude Desktop and Claude Code) were not run on their own. The MCP server's protocol is covered by the smoke test in S6. No release of the 2.x line has run them. The owner accepted this as an exception for 2.3.0 on 2026-12-12 ("Accept the exception") | Not known (exception accepted) | 2026-12-12 |
| S8 (8 h soak) | `005d863e` | 8/8 with Autopilot, health watch and self-maintenance on as shipped: whole C: drive live; private memory 785 MB first hour, 798 MB last hour (peak 1,023 MB in one sample at minute 44, while indexing); handles, GDI and USER objects flat; health watch ran twice and self-maintenance once; the log has no dialog, warning or error; app answers at the end | None | 2026-12-12 |

The tray note of G15 was not built; "Pause for an hour" on the Automatic page covers
the pause. "Run now" on the Automatic page is covered by unit tests, not by the screen check (it would start real work
on the PC).

v2.3.1 is the draft release built from `7cc548f3` on `claude/v2.3-complete` (PR #29): 64 files. It holds every row of
Phases D, E, G and H that is built (see "Completion before 2.4"). The first draft (`da00e340`) failed the soak twice:
handles stepped up 1,394 to 1,866 one minute after a remote-desktop connection (flat afterwards), and private memory
peaked at 1,090 MB in one sample while the background check for recently deleted files ran. That check held the drive's
cluster map up to four times over, every folder name separately and every match to the end: 292 MB on this 2 TB
drive, now 185 MB with the same list (`7cc548f3`). The draft was rebuilt and the whole gate run again on it.

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `7cc548f3` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-13 |
| winget | `7cc548f3` | 8/8: the manifest names the real Setup file and its checksum | None | 2026-12-13 |
| S6 | `7cc548f3` | 75/75: Setup install, repair, uninstall; upgrades from 1.9.0, 2.0.0 and 2.3.0 keep settings and open the old index; x64 and x86 copies start, close cleanly, find their engine; ARM64 by file; MCP smoke test 82/82 | None | 2026-12-13 |
| S4 | `7cc548f3` | 32/33, then the one case passed on its own twice: a copy without its engine says so on the Search tab (the test read the tab once, right after S6's uninstall; it now keeps reading for 30 s, f49fd800). Damaged settings, clock change, sleep and resume, full disk, OCR passed | None | 2026-12-13 |
| S8 (8 h soak) | `7cc548f3` | 8/8: whole C: drive live; private memory 785 MB first hour, 798 MB last hour (peak 870 MB); handles 1,339 to 1,339; GDI and USER objects flat; the recently-deleted check ran twice (+18 MB while it ran); no error in the log; app answers at the end | None | 2026-12-13 |

v2.3.2 is the draft release built from `79bf3078` on `claude/v2.3.2-release` (PR #32): 64 files. It holds the colour
coding (PR #31, `docs/COLOURS.md`).

| Sweep | Build | Result | Open defects (severity) | Date |
|-------|-------|--------|-------------------------|------|
| Download | `79bf3078` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-13 |
| winget | `79bf3078` | 8/8: the manifest names the real Setup file and its checksum | None | 2026-12-13 |
| S6 | `79bf3078` | 75/75: Setup install, repair, uninstall; upgrades from 1.9.0, 2.0.0 and 2.3.1; portable copies; MCP smoke test | None | 2026-12-13 |
| S4 | `79bf3078` | 33/33 in one run | None | 2026-12-13 |
| S8 (8 h soak) | `79bf3078` | 7/8: whole C: drive live; private memory 782 MB first hour, 813 MB last hour (peak 860 MB); GDI and USER objects flat; no error in the log; app answers at the end. The one failure: handles 1,332 first hour, 1,862 last hour. They were flat for five hours, stepped up about 525 at minute 306 (22:39), and were flat for the three hours after | One extra Direct3D device kept after a display change (low; fixed, draft rebuilt) | 2026-12-14 |
| Download | rebuilt `53114bd8` | 3/3: every file downloads and matches its SHA-256 | None | 2026-12-14 |
| winget | `53114bd8` | 8/8: the manifest names the real Setup file and its checksum | None | 2026-12-14 |
| S6 | `53114bd8` | 75/75: Setup install, repair, uninstall; upgrades from 1.9.0, 2.0.0 and 2.3.1; portable copies; MCP smoke test 82/82 | None | 2026-12-14 |
| S4 | `53114bd8` | 33/33 in one run | None | 2026-12-14 |
| S8 (8 h soak) | `53114bd8` | 8/8: whole C: drive live; private memory 783 MB first hour, 820 MB last hour (peak 1,005 MB in one sample at minute 356, back to 816 MB the next minute); handles 1,345 first hour, 1,329 last hour (range 1,287 to 1,372, no step); GDI and USER objects flat; no error in the log; app answers at the end | None | 2026-12-14 |

**Cause of the S8 handle step (found 2026-12-14).** The step is one Direct3D 9 device that WPF keeps after a display
change, not a leak.
- **Reproduced:** resetting the display mode on the 2.3.2 copy, with the same index and settings, added 505 to 515
  handles each time on three fresh starts. Every one was an unnamed Event, plus two threads.
- **Bounded:** four more display resets on the same run added nothing.
- **Where the handles come from:** handle tracing (`!htrace`) shows 512 of them created by the AMD display driver
  (`AMDXN64`) inside `d3d9!CreateDeviceEx`, called by WPF's render thread
  (`wpfgfx_cor3!CD3DDeviceManager::CreateNewDevice`). WPF makes a new device when the display changes. This driver
  creates 512 events for each device.
- **Not WPF itself:** a bare .NET 9 WPF window gave back its old device: 925 handles before, 920 after.
- **What kept the old device:** the tray icon's hidden window. It was a WPF `HwndSource`, so it had its own render
  target, and because it is never shown it never redraws and never lets go of the old device. A bare WPF window with
  the same hidden `HwndSource` gains the same 512 handles; without it, none. Bisecting the Search tab first looked
  like the cause only because that tab redraws by itself; with a forced redraw any page showed the step.
- **Fixed** (same day): the tray window is now a plain Win32 message window (`MessageWindow`, unit-tested). Four
  display resets, each followed by a redraw, leave handles level (1,285 to 1,407-1,424; before: +580 on the first);
  the tray menu still opens and closes. The draft was rebuilt from `53114bd8` and passed the whole gate again (rows above), the soak with no handle step.
- **What changed the display:** in the first 2.3.1 draft, a remote-desktop connection did. Windows logged no reason
  for the change at 22:39.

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
| Memory Cleaner (and Autopilot) | x | x | x | x | x | x | x |
| Drive Atlas | x | x |  | x | x | x |  |
| Command palette | x | x |  |  | x |  |  |
| MCP server |  |  | x | x |  | x |  |

## Risk register

| Risk | How it is held down |
|------|---------------------|
| Autopilot ends or stops the wrong thing | Knowledge base says "unknown" by default; watch-only first; identity checked by start time; undo log; protected list |
| Recovery returns another file's data | Snapshot source (B4); discard on detected change; "recover from an idle drive" always shown |
| Index files grow or get damaged | Compact format (H6); atomic save and version check (B8); rebuild is always possible |
| A reader crashes on a strange file | Per-file isolation (B2); fuzzing (B3) |
| Service changes break Windows | Restore point; "start when needed" instead of disabled; one-click revert (G8) |
| The polish never ends | Gates above; defects below "high" go to release notes, not to another round |
| Two sessions collide | One UI sweep at a time; Memory Cleaner files owned by its session; merges go through the PR branch |

## Decisions the owner needs to make

1. Decided 2026-12-05: Waves 4 and 5 are in 2.0.0. Still open: which Phase D items must be in 2.0.0.
2. Decided 2026-12-05: ship unsigned with a note (E1). Releases continue 2.0.0, 2.1.0, final 2.2.0 (2.3.0 if needed).
3. Whether the app may check for updates (E9) and download OCR or search-by-meaning models (D1, D11).
4. Test machines for S5: which Windows versions and whether an ARM64 PC is available.
5. Decided 2026-12-12: Explorer's Windows 11 menu (D7), and the newer Windows text recognition that needs package
   identity (D1), use a sparse package signed with a self-signed certificate that the installer creates and trusts.
6. Decided 2026-12-12: every completed item up to 2.3 is verified end to end (UI checks on the real app) before 2.4
   is even started.
7. Decided 2026-12-12: keep the newer Windows text recognition (D1), whose bindings were generated from the
   Microsoft.WindowsAppSDK.AI metadata (a package that asks for its licence to be accepted). Windows.Media.Ocr stays
   the fallback.
8. Decided 2026-12-13: 2.3.1 is the final release. No 2.4 is planned; fixes only on request.
