# File Manager

The File Manager is the section Winhance-FS adds to Winhance. It has ten tabs. Each is described in
[FEATURES.md](FEATURES.md).

| Tab | What it is for | Described in |
|-----|----------------|--------------|
| File Browser | Two panes with tabs, copy and move between panes, undo, transfers panel | [File Browser](FEATURES.md#file-browser--available) |
| Search | Find files by name on whole drives; **Inside files** finds them by their contents | [Search](FEATURES.md#search--available), [Search inside files](FEATURES.md#search-inside-files--available) |
| Batch Rename | Rename many files with a live preview | [Batch Rename](FEATURES.md#batch-rename--available) |
| Smart Organizer | Sort a folder's files into subfolders, with a preview and undo | [Smart Organizer](FEATURES.md#smart-organizer--available) |
| Space Recovery | Temporary files, model folders, package caches, cleanup suggestions, space map | [Space Recovery](FEATURES.md#space-recovery--available) |
| Environment | Diagnose and repair environment variables and PATH | [Environment Doctor](FEATURES.md#environment-doctor--available) |
| Duplicates | Find files with identical content | [Duplicate Finder](FEATURES.md#duplicate-finder--available) |
| Forensics | Hidden streams, content check, previous versions, Recycle Bin, deleted files | [Forensics](FEATURES.md#forensics--available) |
| Activity | What changed on your drives | [Activity](FEATURES.md#activity--available) |
| Projects | Drives and projects by what they are, path fixes, access problems, storage plans, repairs with undo, AI assistants, coding agents | [Projects](FEATURES.md#projects--available) |

On any tab, **Ctrl+K** opens the command palette. The File Browser's keyboard shortcuts are in [FEATURES.md](FEATURES.md#file-browser--available).

Things to know:

- Winhance-FS runs as Administrator. Reading a drive's file table, live updates and Deleted Files need it.
- There are two indexes. The search index (file names, whole drives) is built on the Search tab. The content
  index (words inside files, folders you choose) is built under Search, Inside files. Building one does not
  build the other.
- Deletes go to the Recycle Bin. Rename, organize, copy, move and delete can be undone as [FEATURES.md](FEATURES.md#undo-and-safety) describes.

For developers: [ARCHITECTURE.md](ARCHITECTURE.md) and [RUST_BACKEND.md](RUST_BACKEND.md).

The January 2026 version of this page described a design, much of which was never built. It is in the git
history.
