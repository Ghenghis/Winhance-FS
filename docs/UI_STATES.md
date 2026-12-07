# What each list shows when it has no rows (plan C5)

Every list below uses the same overlay, `Controls/ListState`. It hides while the list has rows. Otherwise it shows
one state, checked in this order:

1. **Working**: a flowing bar and what is being done.
2. **Needs Administrator**: only where the list needs it and Winhance runs without it.
3. **Error**.
4. **None found**: after a run on this list that found nothing.
5. **First-time hint**: before any run.

Screen readers hear each change, because the text is a polite live region. Long actions also show a progress bar and
a **Cancel** button next to the button that starts them. Errors while rows are shown go to the page's status line.

| Page, list | First-time hint | Working | None found | Long action: progress and Cancel |
|---|---|---|---|---|
| Search, file names | how to search, or how to build the index first | building the index | (status line: "No matches") | Build Index: progress, Cancel |
| Search, inside files | what it finds | reading the files | (status line) | Build content index: progress, Cancel |
| Activity, recent changes | no changes yet | (live, no run) | (not applicable) | (none: it updates live) |
| Duplicates | add folders and Find Duplicates | comparing files | no duplicates in these folders | Find Duplicates: progress, Cancel |
| Forensics, hidden streams | Find Hidden Streams | looking for streams | no hidden streams | Cancel |
| Forensics, content check | Check Contents | checking contents | nothing suspicious | Cancel |
| Forensics, previous versions | pick a file, Find Versions | looking for versions | Windows kept none | Cancel |
| Forensics, Recycle Bin | Recycle Bin to list | reading the bin | the Recycle Bin is empty | Cancel |
| Forensics, deleted files | choose a drive, Find Deleted Files | reading the file table | none on this drive; **needs Administrator** | Cancel |
| Environment, problems | Scan | checking | no problems found | (a scan takes under a second) |
| Environment, backups | none yet; one is saved before every change | (not applicable) | (not applicable) | (not applicable) |
| Clean-up | Find suggestions | looking for things to clean | nothing to clean | Stop |
| Space Recovery, analyze drive | Analyze | analyzing the drive | nothing to recover | Analyze: **Cancel (new)** |
| Space Recovery, Drive Atlas | pick a drive | reading the drive | none of this kind | (read from the index: instant) |
| Space Recovery, space map | pick a folder or drive | measuring folders | this folder is empty | (read from the index: instant) |
| Smart Organizer | Analyze | sorting files into groups | nothing to organize | Analyze: **Cancel (new)** |

"Needs Administrator" applies only to the deleted-files list. Winhance asks for Administrator rights when it starts
and closes if they are refused, so the state shows only if that check itself failed.

Seen in `e2e.py c5`, which takes screenshots of:

- Duplicates before and after a run that found nothing.
- Previous versions, which had no empty state before.
- Deleted files left alone while another Forensics section ran.
- Environment.

Unit tests are in `ListStateTests`.

Not covered yet:

- **File Browser panes**: they show their own loading spinner on the tab. An empty folder shows an empty list. This
  belongs with the File Browser polish.
- **Batch Rename preview**: it fills as files are added, so it has no run to wait for.
