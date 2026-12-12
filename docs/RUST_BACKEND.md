# Rust engine (`nexus_core`)

`src/nexus_core` builds `nexus_core.dll`. The app and the MCP server call it through a JSON interface
(`src/nexus_core/src/ffi/search_api.rs`, described in [ARCHITECTURE.md](ARCHITECTURE.md)).

This page has one section per module in `src/nexus_core/src/search/`: what it does, its file format, its limits
and how it fails. Error messages are quoted as the code writes them.

## Build and test

```powershell
cargo build --release --manifest-path src/Cargo.toml
cargo test  --release --manifest-path src/Cargo.toml
```

Build the engine before `dotnet build` or `dotnet test`: the C# tests load the DLL.

Dependencies that matter for the formats below: `rayon` (parallel work), `regex` (name queries), `zip` and
`flate2` (Office files, stored text), `pdf-extract` (PDF text) and the `windows` crate (volume access, OCR, PDF
page drawing). `tantivy` is an optional dependency behind the `fulltext` feature. The feature is off by default
and the app does not use it.

## `name_index`: the file-name index

Every file and folder name under the indexed roots is kept in memory as one table: name, parent, flags, size,
modified time and, for drives read from the file table, the NTFS file number. A query is a parallel scan over
the names.

**How a root is read**

- A whole NTFS drive (`C:\`) is read from the Master File Table with `mft_raw`. If that fails, the Windows
  enumeration call (`FSCTL_ENUM_USN_DATA`) is tried. Both need Administrator rights. The root's method is then
  `mft`.
- If both fail, the drive is walked folder by folder and the root records why, for example
  `reading the drive table needs Administrator rights`. The root's method is then `scan`.
- Folders and drives that are not NTFS are always walked. Junctions and symbolic links are listed but never
  followed.
- Roots nested inside other roots, and duplicates, are dropped before the build.

**File format** (`search-index.bin`), little-endian:

| Part | Content |
|------|---------|
| Magic | 8 bytes, `WFSIDX02`. `WFSIDX01` files from before 1.9.0 still load. |
| Header | Build time (i64, unix seconds), build duration (u64, ms), build ID (u64; format 2 only). |
| Roots | Count (u32). For each: path, method, entry count (u64), error text, and in format 2 the change journal ID (u64) and next position (i64, -1 for none). |
| Entries | Count (u32). For each: parent position (u32), flags (1 byte), size (u64), modified time (i64), file number (u64; format 2 only), name. |

Strings are a u32 length followed by UTF-8 bytes. A parent always comes before its children.

Saving writes `search-index.<pid>.tmp` and renames it into place, under an exclusive lock file
(`search-index.lock`). Deleted entries and replaced names are dropped on save.

**Limits**

- Entry positions are 32-bit. A file that claims more than 200,000,000 entries is refused as damaged.
- A stored string longer than 65,536 bytes is refused as damaged.
- A format 1 index has no file numbers, so it cannot be kept live. Rebuild it once.
- Roots read by a folder walk are not updated by themselves. Build the index again to refresh them.

**Failure modes**

| Message | Cause |
|---------|-------|
| `Not a Winhance-FS search index (or an older format)` | The file does not start with a known magic. |
| `Index file is damaged` | A count or string length is out of range, a parent points forward, or a name is not UTF-8. |
| `Choose at least one drive or folder to index` | The root list is empty. |
| `<path> is not a folder or drive` | A root is a file. |
| `Cancelled` | The build was cancelled. The loaded index stays as it was. |

A build that completes but cannot be saved still becomes the loaded index. The reply carries `saveError`.

## `mft_raw`: the raw MFT reader

Reads an NTFS volume's Master File Table directly. The table is found from the boot sector, its extents come
from record 0 (`$MFT` itself), and it is read in 16 MB chunks and parsed in parallel.

Each record in use yields every one of its names (hard links included, 8.3 short names skipped) with the parent
folder, attributes, size and modified time. `undelete` uses the same reader for records that are not in use.

**Limits**

- Needs Administrator rights, because the volume is opened for reading.
- NTFS only. Record sizes from 512 to 65,536 bytes in multiples of 512.
- A record whose update sequence does not check out (torn or invalid) is skipped.

**Failure modes**

| Message | Cause |
|---------|-------|
| `reading the drive table needs Administrator rights` | The volume could not be opened. |
| `not an NTFS volume` | The boot sector is not NTFS. |
| `unexpected NTFS geometry` | Cluster or record size out of range. |
| `unexpected end of volume` | A read past the end of the volume. |
| `$MFT record not in use` | Record 0 is not valid. |
| `the drive table is split across an attribute list` | The MFT's own extent list does not fit in record 0. |

When the raw reader fails, `name_index` tries the Windows enumeration call and then a folder walk, so a build
still finishes.

## `usn`: the change journal reader

Reads changes from an NTFS volume's change journal (the USN journal) for live index updates. Only drive roots
indexed from the file table (`mft`) can be kept live, because the journal reports the same file numbers.

**How live updates run** (`live_loop` in `ffi/search_api.rs`)

- Every 2 seconds by default, each live drive's journal is read from the position saved in the index.
- Changes are applied to a copy of the index while a search still holds the old one.
- When more than 20 percent of the table is deleted entries or dead name text, the index is compacted.
- The index and the activity log are saved at most every 60 seconds by default.
- The journal position is taken before the file table is read, so changes made during a build are replayed.

**Limits**

- Needs Administrator rights.
- Only `USN_RECORD_V2` records are read. V3 records are skipped.
- A journal keeps a limited history. If the app was closed for long enough that the saved position is gone, the
  drive stops being live until the index is rebuilt.

**Failure modes**

| Message | Cause |
|---------|-------|
| `reading the drive's change journal needs Administrator rights` | The volume could not be opened. |
| `the drive has no change journal (...)` | The journal could not be queried. |
| `the drive's change journal was recreated` | The journal ID differs from the one in the index. |
| `the drive's change journal can no longer be read from where the index left off (...)` | The saved position was overwritten, or the journal is being deleted. |

A drive that fails this way is marked not live, with the message followed by
`rebuild the index to turn live updates on again`. Other reasons a root is not live:

- `live updates need a whole NTFS drive read from its drive table (as Administrator)`: the root is a folder, or
  was walked.
- `the index was saved without a change-journal position ...: rebuild it to turn on live updates`: a format 1
  index, or the journal was not available.
- `the drive's change journal was not available when it was indexed ...`: rebuilding helps only once the journal
  exists.

## `activity`: the "what changed" log

A bounded log of file activity seen by live updates. One event per file close: a file's journal records
accumulate their reasons until it is closed, so a download written in many pieces is one "created" event.

Event kinds: created, deleted, renamed, moved, modified.

**File format** (`search-index.activity.jsonl`, next to the index file): one JSON object per line with `time`
(unix seconds), `kind`, `path`, `oldPath` (renames and moves), `isDir`, `size` and `hidden`. Saving writes a
temporary file and renames it into place. Unreadable lines are skipped on load, and a missing file is an empty
log.

**Limits**

- At most 50,000 events. Events older than 30 days are dropped.
- Repeated writes to the same file within 120 seconds are one "modified" event.
- Only drives with live updates produce events. Nothing is recorded while live updates are off, except that
  changes made while the app was closed are replayed from the journal at the next start.
- "Only my files" hides hidden and system items, Windows and program folders at the drive root, app data and
  tool folders (`AppData`, `.git`, `node_modules`, `__pycache__`, `.vs`, `.cache`), and temporary or log files
  by name.

**Failure modes**: a save that fails is retried at the next save. There is no error message for the user.

## `undelete`: deleted files still in the file table

When NTFS deletes a file it clears the record's in-use flag and frees its clusters. The record keeps the name,
parent folder, size, times and cluster list until it is reused. `scan` lists those records. `recover` copies one
file's clusters to a folder on another drive.

**Verdicts**

| Verdict | Meaning |
|---------|---------|
| Recoverable | None of its clusters were reused, or the data is inside the record. |
| Partial | Some clusters now belong to other files, or some sampled parts read back blank. The copy will have damaged parts. |
| Overwritten | Every cluster was reused. Hidden unless asked for. |
| Erased | The clusters are free but read back blank (all `0x00` or `0xFF`): an SSD erased them (TRIM). The engine sets this after a recovery in which every cluster read back blank. The copy is kept and should be checked. |
| Unsupported | Cannot be recovered from the record: compressed by NTFS, encrypted (EFS), data described in another record, or an incomplete cluster list. |

Reuse is read from the volume's `$Bitmap`. Blank space is found by sampling up to three clusters per file
(first, middle, last), and only for the files shown. During a scan, a file whose samples all read back blank
stays Recoverable with a warning (`... the drive probably erased it (TRIM), unless the file really was blank`),
because an erased file and a file of zeros look the same.

**What recovery checks**

- The record is read again and must still describe the same file (name and, when given, sequence number).
- The destination must be an existing folder on another drive.
- An existing file is never overwritten.
- Clusters that other files own now are written as zeros, never copied.
- The `$Bitmap` is read before and after the copy. If a cluster the copy read is now in use, the copy is
  discarded.

**Limits**

- Needs Administrator rights. NTFS only. Read-only on the scanned drive.
- A scan returns at most 1,000 files unless the caller sets another limit.
- **Clusters reused during a copy cannot always be detected.** Windows does not allow locking a drive that is in
  use. A cluster taken by another file and freed again between the two bitmap reads cannot be seen. On a busy
  drive, a copy that looks complete can hold some of another file's data. Recover while the drive is idle.
- On an SSD, TRIM usually erases the data within seconds of the delete.
- A verdict of Recoverable means the clusters are free, not that the bytes are intact.

**Failure modes**

| Message | Cause |
|---------|-------|
| `<root>: give a drive such as C:\` | The root is not a drive. |
| `the drive's $Bitmap record is damaged`, `... is not in use`, `... could not be read` | The allocation map could not be loaded. |
| `that deleted file is no longer in the drive table: its record was reused by a new file` | The record changed since the scan. |
| `that record of the drive table could not be read (it may be damaged); scan again` | The record failed its checks. |
| `cannot recover this file: <reason>` | An Unsupported file. |
| `cannot recover this file: its cluster list is incomplete` | The cluster list ends before the file's size. |
| `cannot recover this file: every part of it now belongs to other files` | Overwritten. |
| `the drive was in use: N part(s) of the file were taken by another file during the copy, so the copy is not kept; try again when the drive is idle` | The bitmap changed during the copy. |
| `choose a folder on another drive: saving to the same drive could overwrite the file being recovered` | Destination on the scanned drive. |
| `<folder>: folder not found` | The destination does not exist. |

## `content`: the content index (search inside files)

A word index of the folders the user chose. It is the engine's own index, not Tantivy.

Each word keeps the documents it is in, with how often and where (word positions), so an update only reads files
that changed and an exact phrase is checked in the index without reading the files. Results are ranked with BM25,
with a bonus when the file name matches too.

**Query**: all words must match, in the file or its name. `"Quoted text"` is an exact phrase. A word of three or
more letters also matches longer words that start with it. Results can be limited to kinds (`text`, `html`,
`rtf`, `office`, `pdf`, `image`) and to a folder.

**File format** (`content-index.bin`):

| Part | Content |
|------|---------|
| Magic | 8 bytes, `WFSCONT1`. |
| Version | u32, currently 5. Versions 3 and 4 still load (no word positions: their phrases are checked by reading the files, and the next update adds the positions). Any other version is refused. |
| Header | Build time (i64, unix seconds), OCR on or off (1 byte). |
| Folders | Count, then each folder as the user listed it, then each folder's real path. |
| Vocabulary | Count, then the sorted words. A word's ID is its position. |
| Documents | Count. For each: path, size, modified time (i64, nanoseconds), kind (1 byte), read state (1 byte), positions kept (1 byte), word total, optional note, optional stored text (deflate-compressed). |
| Word lists | For each word: its document count, then the byte length and bytes of its (document, count) pairs with delta-coded documents, then the byte length and bytes of its positions: for each of those documents that keeps positions, as many delta-coded positions as its count. A position counts every run of letters and digits, one-letter ones too. |
| Footer | `WFSCEND1` and the xxh3 of everything before it. |

Counts and lengths are variable-length integers (7 bits per byte). Saving writes `content-index.tmp`, syncs it
to disk and renames it into place.

**Limits**

- Words are runs of letters and digits, lower-cased, 2 to 40 characters long.
- At most 200,000 distinct words are kept per document. Word positions are kept for documents of up to 200,000
  words; an exact phrase in a longer one is checked by reading its text.
- **Stored text cap:** PDFs and OCR'd pictures keep up to 8 MB of their text in the index (compressed), for
  previews. Other kinds are read again from disk for a preview.
- **Online-only cloud files are skipped.** A file with the offline or recall-on-access attributes (OneDrive and
  other cloud placeholders) is counted and never opened, so it is never downloaded.
- Folders never entered: names that start with `.` or `$`, and `node_modules`, `__pycache__`, `AppData`,
  `$Recycle.Bin`, `System Volume Information`, `Windows`, `Program Files`, `Program Files (x86)`, `ProgramData`,
  `bin`, `obj`, `target`. Symbolic links and junctions are not followed.
- The index changes only when Build Index runs. There is no live update for file contents in 2.0.
- One build at a time. A second request gets `The content index is already being built`.
- A folder that cannot be reached during a build (an unplugged drive) keeps the files it had.

**Failure modes**

| Message | Cause |
|---------|-------|
| `the content index file is damaged; build it again` | Wrong magic, a truncated file, or an out-of-range value. |
| `the content index was made by another version; build it again` | The version number is not 3, 4 or 5. |
| `Folder not found: <folder>` | A new folder in the list does not exist. |
| `The content index is already being built` | A build is running. |

A file that cannot be read does not fail the build. It is recorded with a reason. Files that failed for a
passing reason (locked, I/O error) are read again at the next build. Files that failed because of their content
(encrypted, damaged) are read again only when they change.

## `extract`: text from files

Turns one file into text for the content index. Every extractor only reads.

| Kind | Extensions | Largest file indexed |
|------|------------|-------------------|
| Text and code | The list in `TEXT_EXTENSIONS` (`txt`, `md`, source code, config, logs and more) | 32 MB |
| HTML | `html`, `htm`, `xhtml`, `mht`, `mhtml` | 32 MB |
| RTF | `rtf` | 32 MB |
| Office | `docx`, `docm`, `dotx`, `xlsx`, `xlsm`, `pptx`, `pptm`, `odt`, `ods`, `odp`, `epub` | 200 MB |
| PDF | `pdf` | 200 MB |
| Image | `png`, `jpg`, `jpeg`, `bmp`, `gif`, `tif`, `tiff`, `jfif`, `webp`, `heic` | 60 MB |

**Limits**

- A file's kind comes from its extension only. Other extensions are not indexed.
- Empty files, files larger than the size in the table, and pictures smaller than 2 KB are skipped.
- Text files are decoded as UTF-8 or UTF-16 with a byte-order mark, then UTF-8, then Windows-1252. A file with
  NUL bytes in its first 8 KB is refused as `not a text file`.
- Old binary Office formats (`doc`, `xls`, `ppt`) are not read.
- Files are opened with the no-recall flag, so a file that became online-only fails to open instead of being
  downloaded.
- PDF pages with almost no text are treated as scans. With OCR on, at most 30 such pages per PDF are read with
  OCR.

**Failure modes** (recorded per file, shown in the build report)

| Message | Cause |
|---------|-------|
| `not a text file` | Binary content with a text extension. |
| `not a valid Office file` | The zip container could not be opened. |
| `the PDF could not be read` | The PDF text reader failed or panicked. A panic is caught. With OCR on, the PDF is then tried with OCR. |
| `encrypted` | A password-protected PDF. It is not tried with OCR. |
| `scanned pages were not read: OCR is off` | A scanned PDF with OCR turned off. |
| `OCR is off` | A picture with OCR turned off. |
| `scanned; read with OCR up to a page that could not be read (...)` | OCR stopped part way. The pages read are kept and the file is read again at the next build. |

## `ocr`: on-device text recognition

Uses the OCR engine built into Windows 10 and 11 (`Windows.Media.Ocr`). Scanned PDF pages are drawn with
`Windows.Data.Pdf` first. Nothing is sent anywhere.

**Limits**

- **OCR needs a Windows OCR language.** The engine is created from the languages of the user's Windows profile
  that have OCR installed. With none, pictures and scans are skipped.
- Pictures smaller than 48 pixels on either side are not read.
- Larger pictures are scaled down to the largest size the Windows engine accepts.
- PDF pages are drawn at about 200 dots per inch, never larger than the engine accepts.
- Recognition quality is whatever the Windows engine gives. The app does not correct it.

**Failure modes**

| Message | Cause |
|---------|-------|
| `Windows has no OCR language installed for your languages` | No profile language has OCR installed. |
| `not a picture Windows can read` | Windows could not decode the file's format. |
| `the picture could not be decoded` | A damaged picture. |
| `the file could not be opened`, `the file could not be read` | Access or I/O error. |
| `Windows could not open the PDF` | The Windows PDF reader refused the file. |
| `the PDF page could not be drawn` | One page failed to render. |

## Older code in the crate

`src/nexus_core/src/ffi/mod.rs`, `indexer/` and `watcher/` come from the first design and are still compiled.
The app and the MCP server do not call them. `search/tantivy_engine.rs` is compiled only with the `fulltext`
feature.
