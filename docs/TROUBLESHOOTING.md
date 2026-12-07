# Troubleshooting

Each section starts with the message you see, then the cause and the fix. Messages are quoted as the app, the
engine or the MCP server writes them.

For the MCP server's own setup problems, see [MCP.md](MCP.md#troubleshooting).

## Windows warns before running the download (SmartScreen)

**What you see:** "Windows protected your PC" with the publisher shown as unknown, when you start the installer
or `Winhance.exe` for the first time. Your browser may also warn about the download.

**Why:** Winhance-FS releases are not code-signed. This is a decision of the project, recorded in
[FINAL_RELEASE_PLAN.md](FINAL_RELEASE_PLAN.md): all releases ship unsigned. SmartScreen warns about any unsigned program that few people have run yet. The warning does not mean something
was found in the file.

**What to do:** check that the file is the one that was published, then run it.

1. Download the file and the `.sha256` file next to it from
   [GitHub Releases](https://github.com/Ghenghis/Winhance-FS/releases). Use no other site.
2. Compute the hash of your download in PowerShell:

   ```powershell
   (Get-FileHash .\Winhance-x64-Portable-vX.Y.Z.zip -Algorithm SHA256).Hash
   ```

3. Compare it with the hash in the `.sha256` file. Letter case does not matter. Every character must match.
4. If they match, choose **More info**, then **Run anyway** in the SmartScreen window.
5. If they do not match, do not run the file. Delete it and download again.

The hash proves the file is the one on the release page. It does not replace a signature: it cannot prove who
made the release.

## The search engine is missing or does not match

| Message | Where |
|---------|-------|
| `The search engine (nexus_core.dll) is missing or does not match this version of Winhance-FS.` | Search tab |
| `The search engine (nexus_core.dll) is missing` | Inside files, Deleted Files |
| `The search engine (nexus_core.dll) is out of date` | Inside files, Deleted Files |
| `The search engine (nexus_core.dll) is not available.` or `... could not be loaded.` | MCP server |

**Why:** `nexus_core.dll` must sit next to `Winhance.exe` and must be the build that shipped with it. The
message appears when the file is not there, when it comes from another version (a function the app needs is not
in it), or when it was built for another processor type (for example an x64 DLL next to an ARM64 app).

**Fix for a release download:**

- Unzip the whole archive into an empty folder. Do not copy `Winhance.exe` alone, and do not unzip over an
  older version.
- Use the download that matches your PC: x64 for most PCs, ARM64 for ARM PCs.
- If security software removed the DLL, restore it or unzip again.
- The MCP server is one file with the engine inside. If it reports the engine as unavailable, download it
  again.

**Fix for a source build:** build the engine first, then the app.

```powershell
cargo build --release --manifest-path src/Cargo.toml
dotnet build Winhance.sln
```

The build prints `Note: nexus_core.dll not found; search will report the engine as missing` when the DLL was
not there to copy.

The rest of the app keeps working without the engine. Search, quick search, Inside files, Activity, the space
map, index-based duplicates and Deleted Files need it.

## The search index is damaged or cannot be read

| Message | Meaning |
|---------|---------|
| `The saved index could not be read. Click Build Index to make a new one.` | The Search tab could not load `search-index.bin`. |
| `Index file is damaged` | The file's contents are not consistent. |
| `Not a Winhance-FS search index (or an older format)` | The file is not a search index. |
| `No search index yet. Build one first.` or `No search index yet: open File Manager → Search and choose Build Index.` | There is no index file. |

**Fix:** open **File Manager → Search**, tick the drives and click **Build Index**. A whole NTFS drive takes
seconds. The new index replaces the old file.

If that does not help, close Winhance-FS and any assistant that runs the MCP server, delete these files and
build again:

```
%LOCALAPPDATA%\Winhance-FS\search-index.bin
%LOCALAPPDATA%\Winhance-FS\search-index.lock
```

Deleting `search-index.activity.jsonl` as well clears the Activity tab's history.

`The index could not be saved (retried later): ...` means the disk is full or the folder cannot be written. The
index in memory keeps working, and saving is tried again.

## The content index is damaged or from another version

| Message | Meaning |
|---------|---------|
| `the content index file is damaged; build it again` | `content-index.bin` is cut short or not consistent. |
| `the content index was made by another version; build it again` | The file's format version is not the one this build reads. This is normal after an update that changes the format. |
| `There is no index yet: add folders and click Build Index.` | No content index has been built. |
| `The content index is already being built` | A build is running. Wait for it or cancel it. |
| `Folder not found: <folder>` | A folder you added does not exist. Remove it from the list. |

**Fix:** open **Search → Inside files** and click **Build Index**. If the old file cannot be read, every file
is read again, which takes longer than an update.

If the message stays, close the app, delete `%LOCALAPPDATA%\Winhance-FS\content-index.bin`, add your folders
again and build.

## Pictures and scans are not found (no OCR language)

| Message | Where |
|---------|-------|
| `Windows has no OCR language for your languages: pictures are skipped (Settings > Time & language > Language > add a language with OCR).` | Inside files panel |
| `Windows has no OCR language installed for your languages` | Build report, per file |

**Why:** text in pictures and scanned PDFs is read by the OCR engine that is part of Windows. It works only for
languages that have the OCR component installed, and it uses the languages of your Windows profile.

**Fix:**

1. Open **Settings → Time & language → Language & region**.
2. Add a language that offers optical character recognition, or open the options of a language you already
   have and install its OCR feature.
3. Come back to **Search → Inside files**. The panel lists the OCR languages it found
   (`OCR languages on this PC: ...`).
4. Click **Build Index**. Files that failed for this reason are read again.

To see or add OCR languages from an Administrator PowerShell:

```powershell
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*'
Add-WindowsCapability -Online -Name 'Language.OCR~~~en-US~0.0.1.0'
```

Other reasons a picture or scan has no text:

- **Read pictures and scans (OCR)** is unticked. The reason is then `OCR is off` or
  `scanned pages were not read: OCR is off`.
- The picture is smaller than 48 pixels on a side.
- The file is online-only (OneDrive and other cloud folders). Such files are skipped, never downloaded. Make
  the file available offline first.
- The picture is smaller than 2 KB or larger than 60 MB, or the PDF is larger than 200 MB. Such files are
  skipped.
- A scanned PDF has more than 30 scanned pages. Only the first 30 are read with OCR.

## A feature says it needs Administrator rights

`Winhance.exe` asks for Administrator rights when it starts, so these messages are rare in the app. They are
common in the MCP server, which runs with the rights of the assistant that started it.

| Message | Meaning | Fix |
|---------|---------|-----|
| `reading the drive table needs Administrator rights`, followed by a note that folders were scanned instead | The drive was indexed by walking its folders. The index works, but the build is slower and the drive is not live. | Build the index in the app. For the MCP server, run the assistant as Administrator or index folders instead of whole drives. |
| `reading the drive's change journal needs Administrator rights` | Live updates cannot start. | Same as above. |
| `live updates need a whole NTFS drive read from its drive table (as Administrator)` | The root is a folder, a drive that is not NTFS, or a drive that was walked. | Index the whole drive (tick `C:\`, not a folder) in the app. Folders are refreshed by building again. |
| `Reading a drive's file table needs Administrator rights and an NTFS drive.` | The MCP tool `deleted_files` could not open the drive. | Use **Forensics → Deleted Files** in the app, or run the assistant as Administrator. |
| `Reading snapshots usually needs Administrator rights.` | The MCP tool `previous_versions` found nothing it could read. | Use **Forensics → Previous Versions** in the app. |

If the app itself was started without elevation (for example by a launcher that strips it), close it and start
it with **Run as administrator**.

## Live updates are off for a drive

The Search tab says which drives are live and gives a reason for the others. The Activity tab shows the same
reason instead of an empty list.

| Reason | Fix |
|--------|-----|
| `the index was saved without a change-journal position (an older version, or the journal was not available): rebuild it to turn on live updates` | Click **Build Index** once. |
| `the drive's change journal was not available when it was indexed (...); rebuilding helps only once the journal is available` | The drive has no NTFS change journal. Windows keeps one on system drives. Rebuild after the journal exists. |
| `the drive's change journal was recreated: rebuild the index to turn live updates on again` | Click **Build Index**. |
| `the drive's change journal can no longer be read from where the index left off (...): rebuild the index to turn live updates on again` | The app was closed for long enough that the journal no longer holds the changes since the last save. Click **Build Index**. |
| `A newer index was saved by another program; it is used from now on.` | Not an error. The MCP server or another copy of the app saved a newer index. |

## Deleted Files: a file cannot be recovered

| Message | Meaning | What you can do |
|---------|---------|-----------------|
| `choose a folder on another drive: saving to the same drive could overwrite the file being recovered` | Recovery never writes to the drive it reads. | Pick a folder on a different drive, for example a USB stick. |
| `that deleted file is no longer in the drive table: its record was reused by a new file` | Windows reused the entry after the scan. | Nothing. The entry is gone. Check **Previous Versions** and your backups. |
| `that record of the drive table could not be read (it may be damaged); scan again` | The entry failed its checks. | Scan again. |
| `the drive was in use: N part(s) of the file were taken by another file during the copy, so the copy is not kept; try again when the drive is idle` | Another program wrote to the freed space while it was copied. | Close other programs and try again. |
| `cannot recover this file: every part of it now belongs to other files` | Overwritten. | Nothing. |
| `cannot recover this file: the file was compressed by NTFS` or `... encrypted (EFS)` | These files cannot be rebuilt from the entry. | Nothing in this version. |
| `all of it reads back blank: the drive probably erased it (TRIM), unless the file really was blank` | An SSD erased the space after the delete. | Recovery gives a file of blank bytes. Check **Previous Versions** and your backups. |

Recover while the drive is idle. On a busy drive, a copy that looks complete can hold some of another file's
data. Open the recovered file and check it before you rely on it.

## Still stuck

- The app log is in `%ProgramData%\Winhance\Logs`. Crash reports are in `%LOCALAPPDATA%\Winhance\CrashLogs`.
- Logs can contain file and folder paths. Read a log before you share it.
- Report problems at [GitHub Issues](https://github.com/Ghenghis/Winhance-FS/issues).
