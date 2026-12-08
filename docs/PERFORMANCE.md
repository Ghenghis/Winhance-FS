# Performance

Measured numbers only. Each table says the machine and the date. Reproduce them with
`python tests/perf/scale.py` (it makes the sandbox once, in `%TEMP%\winhance-scale`, and drives `nexus_core.dll`
directly, the same calls the app makes); the raw results are in `tests/perf/results/`.

**Machine:** AMD Ryzen 5 5600X (6 cores), 32 GB RAM, NVMe SSD, Windows 11 Pro 22621. **Date:** 2026-12-06.

## A real drive

The owner's C: drive, read from its file table as Administrator.

| Measure | Result |
|---------|--------|
| Build from the drive table | 4.5 s for 6,157,524 items |
| Index file on disk | 306 MB (about 52 bytes per item) |
| Load the saved index at start | 1.1 s (7,261,035 items on the day of the memory test) |
| Memory the loaded index holds | 394 MB (was 425 MB) |
| More memory while it is kept up to date live | 56 MB (was 425 MB) |
| Highest memory while live, including a save | 587 MB (was 1,365 MB) |
| Search "invoice" | 34 ms |
| Search "readme" (40,743 found) | 37 ms |
| Search "ext:pdf tax" | 52 ms |
| Search "*.dll" (130,694 found) | 47 ms |
| Search "size:>1gb" | 13 ms |
| A search that finds nothing | 25 ms |

Searches are the median of 7 runs with the index already loaded; the first 200 results are returned.

## 1,000,000 names and 100,000 documents (plan B9)

A generated sandbox: 1,000,000 empty files with real-looking names in 1,000-file folders, and 100,000 documents
(text, Markdown, HTML, CSV, JSON, RTF and Word; 1 to 4 KB of words each, 256 MB in all).

| Measure | Result |
|---------|--------|
| Name index: build (folder walk, 1,101,225 items) | 0.4 s |
| Name index: file on disk | 60 MB |
| Name index: memory held | 71 MB |
| Name index: load from disk | 0.19 s |
| Name search "pelican" (34,723 found) | 8.5 ms |
| Name search "ext:pdf lantern" | 13.9 ms |
| Name search "*.mp4" (66,667 found) | 11.2 ms |
| A name search that finds nothing | 5.0 ms |
| Content index: first build, files just written | 85 s |
| Content index: build, files in the disk cache | 2.8 s |
| Content index: update with nothing changed | 0.7 s |
| Content index: file on disk | 29 MB |
| Content index: peak memory during the build | 270 MB |
| Search inside files, one word (99,116 found) | 23 ms |
| Search inside files, two words (98,310 found) | 45 ms |
| Search inside files, a word found nowhere | 10 ms |
| Search inside files, an exact phrase (worst case, see below) | 1.7 s |
| Engine with both indexes loaded, after searches | 118 MB (was 348 MB) |
| The app (Winhance.exe) with both indexes loaded, a minute after searching | 321 MB private, 396 MB working set (was 417 MB private) |

**The first content build** is slow mainly because it reads every file from disk for the first time; on this
machine the files had just been written, so antivirus scanning of new files is included. Later builds read only
new and changed files.

**Exact phrases** ("granite velvet") are checked against each candidate's text, which is read again from disk. In
this sandbox every document contains both words, so all 100,000 are checked; with real documents, whose words are
far less alike, far fewer are. Measured before the fixes below it took 8.3 s.

## What this test changed

Plan B9 found two problems, both fixed on 2026-12-06:

- **Exact-phrase search** checked candidates one at a time: 8.3 s. They are now checked on all cores: 1.7 s.
- **Content index build memory** peaked at 1,064 MB, because every document kept its own copy of each of its
  words until the end. Words now get a number when a file is read, so each is held once: 401 MB, and the build is
  twice as fast (5.6 s to 2.8 s warm; an update with nothing changed 3.4 s to 0.7 s).

## Memory (plan B14)

Budget: the app under 400 MB with both indexes loaded for 1,000,000 files. Measured with the app started on the
sandbox indexes (`WINHANCE_FS_INDEX`, `WINHANCE_CONTENT_INDEX`), the File Manager's Search tab used for both
kinds of search; without any index the app holds about 200 MB. Five things were fixed on 2026-12-06:

- **Content index words were held twice**: a list per document (needed only to save) and a list per word, both
  8 bytes per pair. Now only the lists per word are kept, packed as variable-length numbers, and saved in that
  form: 217 MB became 45 MB for 100,000 documents, and searches are as fast or faster. Indexes saved by the
  previous version still load (and are saved in the new form at the next update).
- **Name tables kept spare room**: loading grew every table by doubling. They are now sized from the file:
  122 MB became 64 MB for 1.1 million names.
- **Live updates mapped every file number** in a hash table (about 67 bytes per file, 480 MB for a 7-million-item
  drive), even for folders that cannot be followed live. Now only drives followed live get a map, and it is a
  sorted list of positions (4 bytes per file) plus a small table of changes since.
- **The first new file doubled every table** of a loaded index (400 MB more on the 7-million-item drive). Large
  tables now grow by a sixteenth.
- **Each save made a compacted copy** of the whole index first (once a minute while live). It now writes the
  kept entries straight from the index.

Eight hours with the C: drive indexed and kept live (soak test S8 on the v2.0.0 release files, 2026-12-08): private
memory 756 MB in the first hour and 760 MB in the last (peak 841 MB), handles 1488 then 1469, GDI 31 then 31, USER
48 then 45, no error in the log. See the sign-off table in `FINAL_RELEASE_PLAN.md`.

## Limits

| Limit | Value | What happens |
|-------|-------|--------------|
| Text read per file (text, HTML, RTF) | 32 MB | The rest of the file is not indexed; the file shows a note |
| Office files and PDFs | 200 MB | Larger files are listed with a note, not read |
| Pictures (OCR) | 60 MB, 30 pages per scanned PDF | Larger ones are skipped with a note |
| Distinct words per document | 200,000 | Further words are not indexed |
| Word length | 40 characters | Longer "words" (hashes, base64) are not indexed |
| Text kept for previews and phrases (PDF, OCR) | 8 MB per file | Phrases beyond it are not found |
| Name search results per query | 200 by default | The total is still counted |

## What the speed depends on

- The name index keeps every name in memory. A query is a parallel scan over all names, so its time grows with
  the number of items (about 5 ms per million on this machine, plus the time to sort what was found).
- The drive table is read in 16 MB chunks and parsed in parallel. Without Administrator rights, or on drives that
  are not NTFS, folders are walked instead: fast when the folders are in the disk cache, minutes for a whole cold
  drive.
- Live updates read the change journal every 2 seconds and save the index at most once a minute.
- OCR is the slowest step of a content build.
