# Actions that delete, overwrite or end something

Audit of 2026-12-05 for the 2.0 release (release plan B6). Every action in the app that can lose data or end
something is listed with what it asks, where the data goes, whether it can be undone, and the test that proves it.
"Unit" tests are in `tests/Winhance.Tests`, "UI" tests in `tests/e2e`.

Two rules hold everywhere in the File Manager:

- A delete goes to the Recycle Bin, and the old file of a "Replace" goes there too. Nothing is overwritten in place.
- Network and removable drives have no Recycle Bin. Windows deletes permanently there without asking, so the app
  never hands such a delete to Windows: the File Browser asks for a **permanent delete by name**, and Cleanup,
  Space Map and Duplicate Finder **keep the file** and say why.

## File Manager

| Action | Asks first | Where the data goes | Undo | Test |
|--------|------------|---------------------|------|------|
| File Browser: Delete | Yes, names the item (or the first five) | Recycle Bin; permanent only on a drive without one, asked as "Permanently delete" | Ctrl+Z (not for a permanent delete) | Unit `PermanentDeleteTests`, `TransferAndUndoTests.Recycle_AndUndo_RestoresTheItems`; UI browser sweep |
| File Browser: Move (F6), Cut and Paste | No (same as Explorer) | Moved; across drives copied, verified, then removed | Ctrl+Z | Unit `TransferAndUndoTests.Move_WithinADrive_AndUndoMovesBack`; UI browser sweep |
| File Browser: name conflict, Replace | Yes, shows both files | Old file to the Recycle Bin | Ctrl+Z | Unit `TransferAndUndoTests.Conflicts_Skip_KeepBoth_And_Replace_NeverOverwriteInPlace` |
| File Browser: Rename (F2) | Rename box | Refused when the name is taken | Ctrl+Z | Unit `BrowserTabsAndTransfersTests.RenameAndNewFolder_CanBeUndone` |
| Space Recovery: Cleanup | Yes, lists the paths | Recycle Bin | Ctrl+Z in the File Browser | Unit `CleanupAdvisorTests.Chosen_Items_Go_To_The_Recycle_Bin_After_Asking_And_Undo_Brings_Them_Back` |
| Space Recovery: Space Map delete | Yes, names item, size and path; refuses a whole drive | Recycle Bin | Ctrl+Z | Unit `SpaceMapTests.The_Selected_Item_Goes_To_The_Recycle_Bin_After_Asking_With_Undo` |
| Space Recovery: Clean Selected (temp folders) | Yes, names each folder; says it cannot be undone | **Permanent** (files older than 24 hours; junctions not followed; the folder itself kept) | No | UI: the question and the No button; unit `DestructiveActionSafetyTests.Clean_Selected_*` (the delete) |
| Space Recovery: Relocate a model folder | Yes, names from and to | Moved, a link is left behind | Move Back | Unit `ModelRelocationTests` (service) |
| Space Recovery: Move Back | Yes, names from and to | Moved back beside the link first, then the link gives way; if anything fails, what moved is put back and the link kept | Relocate again | Unit `ModelRelocationTests.MoveBack_*` (same drive, across drives, a file in use part-way) |
| Duplicate Finder: Delete Marked | Yes, lists the paths; re-checks each file byte for byte; always keeps one copy | Recycle Bin | Restore from the Recycle Bin (Forensics tab or Windows) | UI duplicates sweep; unit tests cover the permanent path only |
| Batch Rename: Apply | No; live preview, conflicts block it | Renamed, never over another file | Undo Last Batch | Unit `FileManagerRegressionTests.BatchRename_*`; UI sweep |
| Smart Organizer: Apply | No; preview first | Moved to a free name | Undo | Unit `FileManagerRegressionTests.Organizer_*`; UI sweep |
| Forensics: Remove hidden streams | Yes, names each stream (file : stream, the first 10); says it cannot be undone | **Permanent** | No | Unit `ForensicsTests.Streams_AreFound_Classified_Previewed_AndRemovedWithoutTouchingTheFile`; the result names what was removed |
| Forensics: Replace with previous version | Yes, names the file and the snapshot date | The current file is **kept**, renamed "(before restore ...)" next to it | Rename it back | Unit `DestructiveActionSafetyTests.Replacing_A_File_With_A_Previous_Version_Keeps_The_Current_One` |
| Forensics: Restore a copy | Windows asks before overwriting | New file | - | Same test |
| Forensics: Restore from the Recycle Bin | No | Refused when the target exists | - | Unit `ForensicsTests.RecycleBin_RestoreNeverOverwrites_AndRefusesItemsOutsideTheBin` |
| Forensics: Recover deleted files | Folder picker; refuses the same drive | New files only, never over one | - | Unit `DeletedFilesTests.Recovery_Refuses_The_Same_Drive_And_Skips_Files_That_Cannot_Come_Back` |

## Advanced Tools

| Action | Asks first | What happens | Undo | Test |
|--------|------------|--------------|------|------|
| Memory Cleaner: End process, End tree, End all not responding | Yes, lists name, PID and memory; Windows-critical processes are refused | The process ends; unsaved work in it is lost | No | Unit `MemoryCleanerViewModelTests.Ending_Processes_Asks_First_Skips_Critical_Ones_And_Reports`; UI memory sweep |
| Memory Cleaner: Stop, Force Stop, Restart a service | Yes, names the service | Service stopped; Force Stop may end its host process | Start it again | Force Stop: unit and UI. Stop and Restart: **no test** |
| Memory Cleaner: apply a suggestion | Yes for "end" and "force stop" | As above | - | Unit `Suggestions_Are_Found_And_Applied` |
| Memory Cleaner: Restart Explorer | Yes | Explorer restarts | - | Unit (the question only) |
| Memory Cleaner: Trim, Quick, Deep, Auto clean | No | Memory lists only; no data is lost | - | Unit and UI |
| Environment Doctor: Fix, Prefer | Yes, old and new value of each variable | Written after a full backup; rolled back if a value does not read back | Restore backup | Unit `EnvironmentDoctorTests.Apply_RollsBack_WhenValuesDoNotReadBack` |
| Environment Doctor: Restore backup | Yes, names the backup and each variable that changes, is removed or comes back; nothing to do is said without asking | Written after a new backup | Restore backup | Unit `EnvironmentDoctorTests.Restoring_A_Backup_Names_The_Variables_It_Changes` |
| WIM Util: Delete install.wim / install.esd | Yes | **Permanent** (only the image named) | No | Unit `WimUtilSafetyTests.Deleting_An_Image_Removes_Only_That_File` |
| WIM Util: Convert WIM/ESD | Yes; says the source image is deleted (English text only so far) | Source **deleted** after a successful convert | No | **No test** |
| WIM Util: Extract ISO | Yes when the working folder has files | Working folder **emptied** first; a link inside is removed as a link, what it points to is untouched | No | Unit `WimUtilSafetyTests.Clearing_A_Folder_Removes_A_Link_Inside_But_Not_What_It_Points_To` |
| WIM Util: Add an answer file | No | A different `autounattend.xml` already there is kept, renamed "(before adding ...)" | Rename it back | Unit `WimUtilSafetyTests.Adding_An_Answer_File_*` |
| WIM Util: Clean up the working folder | No | Removed, only when it is a `WinhanceWIM` folder | No | Unit `WimUtilSafetyTests.Clean_Up_Removes_Only_A_WinhanceWIM_Working_Folder` |
| WIM Util: Create ISO | Windows asks before overwriting | Old ISO replaced | No | **No test** |

## Open items

These are known and tracked in the release plan (B6). None deletes without a question.

1. WIM Util's Convert and Create ISO run DISM and `oscdimg`, which need administrator rights and the Windows ADK,
   so they have no automated test (the file handling around them has). Their warning texts are in English; other
   languages fall back to English, as for all new 2.0 text.
2. Memory Cleaner's plain Stop and Restart of a service have no test (a test would stop a real service).

Closed 2026-12-07: Relocate can be undone (Move Back); WIM Util's delete, answer file, clean-up and ISO check are
tested; extracting an ISO no longer empties a folder that a junction inside the working folder points to.

Closed 2026-12-06: Replace with previous version keeps the current file (renamed next to it); Clean Selected's
delete is tested (old files only, junctions not followed, the folder itself kept); Remove hidden streams and
Restore backup name what they change; downloading `autounattend.xml` keeps a different file that was there
("autounattend (before download ...).xml"). Memory Cleaner's plain Stop/Restart stays untested on purpose: a test
would have to stop a real service on the machine.
