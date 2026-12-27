# MCP tool reference

Generated from the server's own tool list by `python scripts/mcp_reference.py`. Do not edit it by hand: the build
fails when this page and the program disagree. Setup, examples and how proposals work: [MCP.md](MCP.md).

36 tools.

| Tool | Effect |
|------|--------|
| [`access_diagnose`](#access_diagnose) | Reads only |
| [`agent_handoff`](#agent_handoff) | Reads only |
| [`build_search_index`](#build_search_index) | Writes only Winhance-FS records, never your files |
| [`check_file_contents`](#check_file_contents) | Reads only |
| [`deleted_files`](#deleted_files) | Reads only |
| [`evidence_lookup`](#evidence_lookup) | Reads only |
| [`file_kinds`](#file_kinds) | Reads only |
| [`find_duplicates`](#find_duplicates) | Reads only |
| [`folder_sizes`](#folder_sizes) | Reads only |
| [`gate_summary`](#gate_summary) | Reads only |
| [`hidden_streams`](#hidden_streams) | Reads only |
| [`job_status`](#job_status) | Reads only |
| [`job_unsubscribe`](#job_unsubscribe) | Writes only Winhance-FS records, never your files |
| [`largest_files`](#largest_files) | Reads only |
| [`largest_of_kind`](#largest_of_kind) | Reads only |
| [`memory_status`](#memory_status) | Reads only |
| [`path_audit`](#path_audit) | Reads only |
| [`photos_by_year`](#photos_by_year) | Reads only |
| [`previous_versions`](#previous_versions) | Reads only |
| [`project_brief`](#project_brief) | Reads only |
| [`project_inventory`](#project_inventory) | Reads only |
| [`proposal_status`](#proposal_status) | Reads only |
| [`propose_moves`](#propose_moves) | Writes only Winhance-FS records, never your files |
| [`propose_recycle`](#propose_recycle) | Writes only Winhance-FS records, never your files |
| [`propose_renames`](#propose_renames) | Writes only Winhance-FS records, never your files |
| [`propose_repair`](#propose_repair) | Writes only Winhance-FS records, never your files |
| [`recent_changes`](#recent_changes) | Reads only |
| [`recycle_bin`](#recycle_bin) | Reads only |
| [`search_file_contents`](#search_file_contents) | Reads only |
| [`search_files`](#search_files) | Reads only |
| [`search_index_status`](#search_index_status) | Reads only |
| [`storage_plan`](#storage_plan) | Reads only |
| [`toolchain_check`](#toolchain_check) | Reads only |
| [`usb_diagnose`](#usb_diagnose) | Reads only |
| [`volume_list`](#volume_list) | Reads only |
| [`work_board`](#work_board) | Reads only |

## access_diagnose

Explains why reading, writing, renaming or moving one file or folder fails, instead of guessing: the drive is away or locked, the path or a link is broken, a program has the file open (and which one), the permissions, antivirus or a policy, encryption, no space, a file that is only in the cloud, or too long a path. cause names it, nextStep is the least disruptive thing to do. sharing_violation is about a program, not about permissions: wait or have it closed, never change rights for it. Nothing is changed. When Winhance-FS could help, planId names a saved plan: it asks a program to close all its windows (never forced) or gives the user's own account one right. The user sees it only once you give it to propose_repair with planOperation; servicePlanId is one more request_close plan, for a service.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `targetRef` | string | yes | volumeId:relative/path with a volumeId from volume_list (forward slashes, no letter), a short name of its pathAliases (@games/Harbor), or a projectId for the project's own folder. |
| `operation` | string | yes | read, write, rename or move: what failed. |

## agent_handoff

A preview of a pinned project's handoff, without paths of this PC, names or secrets: the project and commit, open HermesProof tasks, which checks passed and whether they still hold, what is unresolved, and what still blocks a release. Nothing is sent: the user reviews and exports it in Winhance-FS > Projects > Evidence and jobs. coordination says who may edit files directly and names HermesProof's newest evidence by id and hash; Winhance gives no locks or approvals.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `50` | Most rows of each list per page, 1-100 (default 50). |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, the lists are left empty. |

## build_search_index

Builds (or rebuilds) the search index for drives like 'C:\' or folders, and saves it for the Winhance-FS app too. It replaces the shared index file; no user file is changed. Whole NTFS drives are read from the file table in seconds when this server runs as Administrator; otherwise folders are scanned, which can take minutes for a whole drive. If the current index covers drives or folders that are not in 'roots', the build is refused unless replace=true, so the app's index is not narrowed by accident.

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `roots` | list of string | yes | Drives and folders to index, e.g. ["C:\\", "D:\\Projects"]. Replaces the previous index. |
| `replace` | boolean | no, `false` | Set to true to replace an index that covers drives or folders not listed in 'roots'. |

## check_file_contents

Reads each file's header and measures its entropy to flag programs disguised as documents (a .jpg that is really an .exe), files that look encrypted (random content with no valid header, or a known ransomware extension), and wrong extensions. Only suspicious files are listed.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `path` | string | yes | File or folder to check. |
| `recursive` | boolean | no, `true` | Include subfolders (default true). |

## deleted_files

Lists files deleted from an NTFS, FAT32 or exFAT drive (also emptied from the Recycle Bin or Shift+Deleted) whose entries are still in the drive's file table or folders (or in a FAT32/exFAT disk image file), newest first, with their old path, size, date and whether they can be recovered: 'recoverable', 'partial' (some space reused or blank), 'erased' (an SSD wiped the freed space, common within seconds on SSDs), 'overwritten' or 'unsupported'. Reads the drive directly: needs Administrator rights. Read-only: to recover, use Forensics > Deleted files in Winhance-FS, which saves to another drive.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `drive` | string | yes | Drive to read, e.g. "C:\\" or "E:", or the full path of a FAT32/exFAT disk image file. |
| `filter` | string | no | Only files whose name or old path contains this text (optional). |
| `includeOverwritten` | boolean | no, `false` | Also list files whose space was entirely reused (default false). |
| `limit` | integer | no, `50` | Maximum files (default 50). |

## evidence_lookup

Call this before running a test or check of a pinned project again. It compares what the last result depended on (files, tools, commit...) with the project as it is now. decision: reuse (it passed and nothing it depends on changed: do not run it again), rerun_affected (run it; invalidatedBy names what changed, inputsMissing what cannot be told), join (the same check is running now: follow jobId with job_status) or invalidate (the project's drive is away, so nothing can be said). Much to read is answered with status queued: poll job_status for the same answer.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `checkId` | string | yes | The check, as in knownChecks; write '.' for ':' (gate.collision). |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `50` | Most names per page, 1-100 (default 50). |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, no names are listed. |

## file_kinds

Shows what kinds of file take the space on each indexed drive, or in one folder: documents, pictures, video, music, archives, code, apps, disk images, data, fonts, system and other, with their size, file count and share, plus the file types (extensions) that take the most space with their largest file. Answers 'what is using my D: drive?' from the search index in milliseconds, without scanning the disk.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `folder` | string | no | Drive or folder, e.g. D:\ or C:\Users\Me. Empty = every indexed drive and folder. |
| `types` | integer | no, `10` | How many file types to list per drive or folder, 0-100 (default 10). |

## find_duplicates

Finds files with identical content (size, quick hash, then SHA-256) in one or more folders and reports the space they waste, largest sets first. Junctions and links are not followed and hard links are not counted. Read-only: to remove copies, use the Duplicates tab in Winhance-FS, which re-checks every file and uses the Recycle Bin.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `folders` | list of string | yes | Folders to compare, e.g. ["C:\\Users\\Me\\Pictures", "D:\\Backup"]. |
| `minSizeMb` | number | no, `1` | Ignore files smaller than this many megabytes (default 1). |
| `maxSets` | integer | no, `20` | Maximum duplicate sets to list (default 20). |

## folder_sizes

Shows what takes the space in a folder or drive: its subfolders and files with their total sizes, largest first (like WizTree or TreeSize). With largest=true, lists the largest folders anywhere below it instead. Uses the search index, so it answers in milliseconds without scanning the disk; files with several names (hard links) count once per name.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `folder` | string | no | Folder or drive, e.g. C:\ or C:\Users\Me. Empty = the indexed drives and folders. |
| `largest` | boolean | no, `false` | false (default): what is directly inside. true: the largest folders anywhere below. |
| `count` | integer | no, `25` | How many rows to return, 1-200 (default 25). |

## gate_summary

Reads the engine's own test results (Unity, Godot GUT or gdUnit, Unreal automation) for input, controls, camera, geometry, collision, physics and the core loop, and which changed files made a result stale; recorded replays; the last performance comparison; the app's last try; assets without a source or licence; and the user's feedback. decision: hold_art (a gate is missing, failed or stale: no work on looks, other work may go on), provisional_continue (all gates pass, the user has not decided: this is not an approval), continue, reopen_affected (the user asked for changes to the parts in reopened, and only those) or not_a_game. pendingFeedback stays pending until the user decides in Winhance-FS; silence is never a yes. Files it reads: *.replay.json {name, engine, build, seed, stepMs, controllers[], inputs[{t}], endState, played{endState, atUtc}, samples[]} and *.perf.json {machine{gpu, cpu}, route, replay, frameTimesMs[], memoryMb[], stallsMs[]}; a test counts for a gate by its name or its category gate:collision. Nothing is run. May answer queued: ask job_status, or call again.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, the lists are empty. |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `20` | Most entries of each list per page, 1-100 (default 20); page has the totals when a list is longer. |

## hidden_streams

Lists NTFS alternate data streams, which Explorer never shows: download markers (Zone.Identifier, with the website a file came from), metadata from Windows and sync apps, unrecognized hidden data, and Windows programs hidden inside a stream (a malware technique). Most worrying first.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `path` | string | yes | File or folder to check. |
| `recursive` | boolean | no, `true` | Include subfolders (default true). |

## job_status

A job another tool started or joined: its state (queued, running, done, failed, cancelled), how far it is, its speed, how long it may still take and how sure that is, how many wait for it, and when done the tool's answer under result. Works for jobs of other assistants too. Long lists in result come in pages (cursor). Poll every few seconds, not faster.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `jobId` | string | yes | The jobId from the queued reply. |
| `cursor` | string | no | nextCursor of the previous page of the result. |
| `limit` | integer | no, `50` | Most rows of each list per page, 1-100 (default 50). |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, the result's lists are left empty. |

## job_unsubscribe

Say that you no longer need a job's result. The job goes on while anybody else waits for it (jobContinues) and stops otherwise. Only the subscription you were given with the job can be left.

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `jobId` | string | yes | The jobId from the queued reply. |
| `subscriptionId` | string | yes | The subscriptionId from the same reply. |

## largest_files

Lists the largest files on all indexed drives, or under one folder, to see what uses disk space. Optionally only some file types. Uses the search index, so it answers in milliseconds.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `folder` | string | no | Folder to look in, e.g. C:\Users\Me\Downloads. Empty = everything indexed. |
| `extensions` | string | no | Only these extensions, e.g. 'mp4;mkv' or 'iso'. Empty = all types. |
| `count` | integer | no, `25` | How many files to return, 1-200 (default 25). |

## largest_of_kind

Lists the largest files of one kind (video, pictures, music, documents, archives, code, apps, disk images, data, fonts, system or other; also photos, movies, audio) on all indexed drives or under one folder, largest first. The kind comes from the extension, as Drive Atlas in Winhance-FS counts it. Answers 'what are my biggest videos?' from the search index in milliseconds.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `kind` | string | yes | The kind, e.g. 'video', 'pictures', 'disk images' or 'archives'. |
| `folder` | string | no | Folder or drive to look in, e.g. D:\ or C:\Users\Me\Downloads. Empty = everything indexed. |
| `count` | integer | no, `25` | How many files to return, 1-200 (default 25). |

## memory_status

How the PC's memory is used (in use, modified, standby cache, free, compressed, committed), the programs using the most memory, programs that are not responding or suspended, services stuck starting or stopping, programs, handle counts or kernel pools that grew steadily over the last 6 hours (leaks found by measurement in the history the app records), and what the Winhance-FS Memory Cleaner suggests cleaning with the memory each would release. Read-only: nothing is ended, trimmed or purged; the user does that in Advanced Tools > Memory Cleaner.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `top` | integer | no, `15` | How many of the programs using the most memory to list (default 15). |

## path_audit

Finds what still names a pinned project's old folder after its drive changed letter or the folder moved: Unity Hub, Unity, Godot, Unreal, VS Code and Rider lists, MCP client and project settings, shortcuts, links, and scheduled tasks such as a backup that would write to another drive. Also lists assets a Unity or Godot project uses and no longer has. Runs as a job: poll job_status with the jobId; data.result has broken, affected, proposedTargets (field by field, before and after), unsupported (with the reason), notChecked (what could not be looked at) and, when something can be fixed, a planId for propose_repair with operation patch_refs. Changes nothing itself.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `limit` | integer | no, `50` | Most entries in each list of the result, 1-100 (default 50); the totals are always given. |

## photos_by_year

Answers 'where are my photos from 2019?'. Without a year: how many pictures (or another kind) there are per year, newest year first, with their size and the largest one. With a year: the pictures of that year with their paths, newest first, and the folders that hold most of them. The year is the file's modified time (cameras and phones keep it when photos are copied); the photo's own EXIF date is not read. From the search index; no file is opened.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `year` | integer | no | Optional year, e.g. 2019. Empty = a count per year. |
| `folder` | string | no | Folder or drive to look in, e.g. D:\ or C:\Users\Me\Pictures. Empty = everything indexed. |
| `kind` | string | no, `"pictures"` | Kind of file (default 'pictures'; also video, music, documents...). |
| `count` | integer | no, `50` | With a year: how many files to list, 1-500 (default 50). |

## previous_versions

Lists earlier copies of a file or folder kept in Windows snapshots (Volume Shadow Copies from System Restore and backups), compared with the current file. To restore one, use the Forensics tab in Winhance-FS.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `path` | string | yes | File or folder path. It may already be deleted. |

## project_brief

Finds a project the user pinned in Winhance-FS, on whatever letter its drive has now, and says whether it can be worked on: its path, branch, commit, what stops it and the next step. A path is only given when the drive and the project are certain and the drive may be used; never use a remembered path when there is none. checks is the last result of its newest checks (evidence_lookup says whether one still holds). With since, changed names what differs: the drive, location, branch, commit, staged files, dependency files, recorded checks and drive health; edits that are not staged are not looked at. Get project ids from volume_list. Small and fast: no folder is scanned.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `detail` | string | yes | summary, or delta to be told what changed since the token in since. |
| `since` | string | no | deltaToken of an earlier brief of this project. |

## project_inventory

Finds the Git, Unity, Godot and Unreal projects below a folder and compares their copies. projects: each project with workIn, the variant to work in (null while the evidence does not decide it: ask the user to pin one). variants: every place, by kind (authoring, linked_worktree, validation_clone, clone, copy, player_build, bare_repository, submodule), with branch, commit, engine details and its local work. matchEvidence: what ties variants together and what was compared. unprotected: variants whose work was not proven to exist elsewhere; protect_unique means it is only there. The same remote address is never proof. projectId only groups variants here: the other tools take a variant's pinnedProjectId, and one without it has to be pinned by the user first. Nothing is run or changed. Starts a job and answers queued: read the result with job_status, then further pages here with nextCursor.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `rootRef` | string | yes | Where to look: a rootRef of volume_list or project_brief (volumeId:folder/below), a short name (@games/below), or the projectId of a pinned project. |
| `cursor` | string | no | nextCursor of the previous page; or the jobId of an inventory, for its result. |
| `limit` | integer | no, `25` | Most variants per page, 1-100 (default 25). The first page of a search someone else started is as long as they asked. |
| `since` | string | no | deltaToken of an earlier inventory: when nothing changed since, nothing is listed. |

## proposal_status

Reports a proposal made with propose_moves, propose_renames or propose_recycle: 'pending' (waiting for the user), 'done' (approved: each item's outcome is done, skipped, failed or notTicked), 'rejected', 'expired' or 'undone'. Without an id, lists the latest proposals.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `id` | string | no | The proposalId a propose_ tool returned. Leave empty to list the latest proposals. |
| `limit` | integer | no, `10` | When listing: how many, 1-50 (default 10). |

## propose_moves

Proposes moving files or folders into a folder. Nothing is changed by this tool: it writes a proposal that the user reviews in the Winhance-FS app (a notice 'An assistant proposes N changes'), ticks the items to run and approves or rejects. Approved items can be undone in the app. Proposals expire after 24 hours. Call proposal_status with the returned proposalId to learn what the user decided and what was done. Each item is checked first: it must exist, must not be a drive, part of Windows, an installed program, program settings (AppData) or one of the user's main folders themselves; a folder cannot go into itself; an item whose name is already taken in the destination is refused as a name conflict. Refused items are listed with the reason.

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `paths` | list of string | yes | Full paths of the files or folders to move (up to 500). |
| `destinationFolder` | string | yes | Full path of the existing folder to move them into. |
| `reason` | string | yes | Why, in a sentence the user will read (for example 'Sort the 2019 holiday photos into one folder'). |

## propose_recycle

Proposes sending files or folders to the Recycle Bin (never a permanent delete). Nothing is changed by this tool: it writes a proposal that the user reviews in the Winhance-FS app (a notice 'An assistant proposes N changes'), ticks the items to run and approves or rejects. Approved items can be undone in the app. Proposals expire after 24 hours. Call proposal_status with the returned proposalId to learn what the user decided and what was done. Each item is checked first: it must exist, not be protected (drives, Windows, installed programs, AppData, the user's main folders) and be on a drive with a Recycle Bin (not USB sticks, memory cards or network drives).

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `paths` | list of string | yes | Full paths of the files or folders to send to the Recycle Bin. |
| `reason` | string | yes | Why, in a sentence the user will read (for example 'These 12 installers are already installed'). |

## propose_renames

Proposes new names for files or folders (in the same folder). Nothing is changed by this tool: it writes a proposal that the user reviews in the Winhance-FS app (a notice 'An assistant proposes N changes'), ticks the items to run and approves or rejects. Approved items can be undone in the app. Proposals expire after 24 hours. Call proposal_status with the returned proposalId to learn what the user decided and what was done. Each item is checked first: it must exist and not be protected (drives, Windows, installed programs, AppData, the user's main folders); the new name must be a valid Windows name without a folder; a name already taken (or given twice) is refused as a name conflict.

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `paths` | list of string | yes | Full paths of the files or folders to rename. |
| `newNames` | list of string | yes | The new name of each item, in the same order as paths (a name only, such as 'Holiday 2019.jpg'). |
| `reason` | string | yes | Why, in a sentence the user will read. |

## propose_repair

Queues a plan for the user's review in the Winhance-FS app. The planId comes from an inspection (path_audit, access_diagnose, the copy of storage_plan...) and names a fixed plan: nothing in it can be changed here. Nothing runs: the user sees every step, approves or rejects it in the app, and can undo it there. There is no tool that approves or runs a plan. Call again with the same requestId and arguments to learn what was decided (state).

Writes only Winhance-FS records, never your files.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `planId` | string | yes | The planId an inspection returned. It is valid for 24 hours and for the drives as they were. |
| `operation` | string | yes | The operation the plan is for. |

## recent_changes

Lists files created, changed, renamed, moved or deleted recently on the drives the Winhance-FS app keeps live (whole NTFS drives indexed as Administrator), newest first, from the activity the app records. Windows, program, app-data and temporary files are hidden unless myFilesOnly is false. Answers questions like 'where did the file I just downloaded go?' or 'what did I change today?'. Kept for 30 days.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `period` | string | no, `"today"` | How far back: 'hour', 'today' (default), 'week' or 'month', or a number of hours such as '6'. |
| `kinds` | string | no | Only these kinds, comma-separated: created, modified, renamed, moved, deleted (default: all). |
| `filter` | string | no | Only changes whose path (or old path) contains this text (optional). |
| `myFilesOnly` | boolean | no, `true` | Hide Windows, program and temporary files (default true). |
| `limit` | integer | no, `50` | Maximum changes to list, 1-500 (default 50). |

## recycle_bin

Lists deleted items in the current user's Recycle Bin on every drive, newest first, with original location, deletion date and size. To restore, use the Forensics tab in Winhance-FS.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `filter` | string | no | Only items whose original path contains this text (optional). |
| `limit` | integer | no, `50` | Maximum items (default 50). |

## search_file_contents

Finds files by the words inside them: documents (Word, Excel, PowerPoint, old and new, OpenDocument, PDF, RTF, HTML, EPUB), text, notes and code, mail (.eml, Outlook .msg), the file names inside zip archives, photo details (camera, date taken, title), music and video tags, and pictures or scanned PDFs read with Windows' on-device OCR. Searches the folders the user indexed in the Winhance-FS app (File Manager > Search > Inside files); it does not build or change the index. All words must appear (in the file or its name); put "exact phrases" in quotes; a word of 3+ letters also matches longer words starting with it. The search_files syntax works here too: 'invoice OR receipt', !word or NOT word, ext:pdf, folder:C:\Docs, size:<1mb, dm:7d. Returns paths with a snippet around the match.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `query` | string | yes | Words to find, e.g. 'invoice acme' or '"rental agreement" 2026'. |
| `kinds` | string | no | Only these kinds, comma-separated: text, html, rtf, office, pdf, image, mail, archive, media (default: all). |
| `folder` | string | no | Only files below this folder (optional). |
| `limit` | integer | no, `25` | Maximum files to list, 1-200 (default 25). |

## search_files

Finds files and folders by name on every drive or folder in the Winhance-FS index, in milliseconds. Query rules (case-insensitive): all words must appear in the name ('tax 2024'); "quoted text" is one term; * and ? match the whole name ('*.iso', 'IMG_????.jpg'); a term containing \ matches the full path ('projects\ readme', 'C:\Users\Me\Documents\ report'); !word or NOT word excludes; 'invoice OR receipt' needs one of the words; ext:pdf;docx keeps those types; file: or folder: keeps only files or folders; folder:C:\Projects keeps only items below that folder; size:>1gb, size:<10kb, size:10mb..2gb filter by size (folders by their total size); dm:today, dm:7d (last 7 days), dm:>30d (older than 30 days), dm:2024-03, dm:2024-01..2024-06 filter by modified date; regex:^IMG_\d+\.jpe?g$ matches the name with a regular expression (!regex: excludes). Results include size and modified date. Results also include files on USB disks, SD cards and external drives the app catalogued when they were plugged in: those carry 'drive' (its label), and 'notConnected' with 'driveLastSeen' when the drive is unplugged now. kind:pictures (or photos, video, music, documents, archives, code, apps, disk-images, data, fonts, system, other) keeps files of that kind. With catalogFile, searches an exported catalog file (.wfscatalog, made in Winhance-FS Drive Atlas on this PC or another) instead, read-only.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `query` | string | yes | What to look for, using the rules above. May be empty when sort is 'size' or 'modified'. |
| `sort` | string | no, `"relevance"` | 'relevance' (best name match, default), 'size' (largest first) or 'modified' (newest first). |
| `limit` | integer | no, `50` | Maximum results to return, 1-500 (default 50). |
| `catalogFile` | string | no | Optional: path of an exported catalog file (.wfscatalog) to search instead of the index. It is only read. |

## search_index_status

Shows which drives and folders the search index covers, how many items it holds and when it was built.

Reads only.

No arguments.

## storage_plan

Reads every file below a folder on one of the user's drives and sorts what it takes on the disk into four numbers that never overlap: verifiedBytes (exact copies compared in full, or verified elsewhere), conditionalBytes (likely, only on the condition the reason names), protectedBytes (never offered; unknown files are here too) and recycleBinBytes. goal: inspect (what could be freed, with AI models of Ollama and LM Studio), backup (what a backup must hold and may leave out), retire (what would be lost if the place were erased) or relocate (what can move to another drive). Sparse and compressed files count for the room they take, hard links once, cloud files are never fetched. It runs as a job: poll job_status with the jobId; the plan is its result. It changes nothing. Give the paths of candidates that are not blocked to propose_recycle when the user wants them gone; the user approves there. With copyTo, backup and relocate also prepare a copy (copy.planId, not planId): give it to propose_repair with operation copy_verified. It copies the whole folder, also what the plan would leave out; relocating a model folder of Ollama or LM Studio copies its complete models, and copy.notCopied names the rest. nextCursor lists the rest of the candidates, then every file or folder the plan leaves out and why.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `rootRef` | string | yes | Where to look: rootRef from volume_list or project_brief, 'volumeId:folder/on/the/drive', or a short name (@games/below). 'volumeId:' is the whole drive. |
| `goal` | string | yes | inspect, backup, retire or relocate. |
| `cursor` | string | no | nextCursor of a finished plan, for more of it. Give the same rootRef and goal; nothing is read again. |
| `limit` | integer | no, `20` | Most candidates or omissions per answer, 1-100 (default 20). The first answer of a plan someone else started is as long as they asked. |
| `copyTo` | string | no | For backup and relocate: the folder the copy goes into, 'volumeId:folder/on/the/drive'. Nothing is copied before the user approves it. |

## toolchain_check

Says which copy of Node, Python, .NET, Rust, Java, Git and Git LFS a project really gets from PATH and whether that is the version it pins; which Unity, Godot or Unreal editors are installed; what changed since the app's last check; and whether each export can start (editor, export template, packages, room, destination drive). conflicts and missing carry the resolving path and one suggestion that can be undone. Never start an export whose state is stop or unknown. Nothing found is run. May answer queued: ask job_status, or call again.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | yes | The projectId from volume_list. |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, the lists are empty. |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `50` | Most entries of each list per page, 1-100 (default 50). |

## usb_diagnose

Explains a connected drive's USB link: the hubs between it and the PC, the speed class it runs at, the class its enclosure can do, which of the two is the limit and one thing to try. Passive: nothing is written, reset or speed-tested. super_speed_plus does not tell 10 from 20 Gbps. port has the user's own name for the socket when they gave one; where an unnamed socket is on the case is not known. measured is the user's last speed test since the drive was connected, in MB/s read; it is not the link's signalling rate.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `volumeId` | string | yes | The volumeId from volume_list. |

## volume_list

Lists the user's drives by what they are, not by their letter: connected drives, and drives seen before that are not connected now, with when and where they were last seen and the projects the user pinned on them. match says how certain the identity is: unique, weak (no usable identity), ambiguous (a clone or copy) or unconfirmed (known only from an old catalog). Only a unique drive can hold a project you may work on. generation goes up each time a drive is attached or changes letter: paths read under an older number are out of date. role is windows, internal or external. health tells for each connected drive whether it may be read: healthy, watch, stop (leave it alone, it has errors) or unknown. pathAliases are the user's short names for folders; they stay right when the letter changes, and access_diagnose, project_inventory and storage_plan take them in place of a rootRef (@games/Harbor). The first page also tells what this server may do (permissions), what is turned off (disabled) and which services are missing.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `scope` | string | yes | connected, offline or all. |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `50` | Most drives per page, 1-100 (default 50). |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, no drives are listed. |

## work_board

Call this before you start work in a pinned project, and when you are stuck: who works on what now, over all projects the user pinned, read from their HermesProof folders. projects (last sign of life; ledger: whole, broken, unchecked or none), agents (status, task, what they wait for), tasks (state, owner, dependencies, what blocks them), locks, requests nobody answered, open bug tickets, and findings: what is stuck, the next step, and a message ready for the agent concerned. With projectId and relativePath, file says whether that file may be edited now, and by whom. Nothing is claimed or locked here: do that in HermesProof itself.

Reads only.

| Argument | Type | Needed | What it is |
|----------|------|--------|------------|
| `requestId` | string | yes | Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96). |
| `projectId` | string | no | Only this project: the projectId from volume_list. |
| `relativePath` | string | no | A file or folder of that project, from its folder on (Assets/Player.cs): who may edit it now? |
| `agent` | string | no | Your owner name in HermesProof (codex-impl-01), to be told whether you may edit relativePath. |
| `cursor` | string | no | nextCursor of the previous page. |
| `limit` | integer | no, `50` | Most rows of each list per page, 1-100 (default 50). |
| `since` | string | no | deltaToken of an earlier reply: when nothing changed since, the lists are left empty. |
