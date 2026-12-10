//! Reads changes from an NTFS volume's change journal (the USN journal), for live index updates.
//!
//! Opening the volume needs Administrator rights, as reading the drive table does. Only drive roots indexed from
//! the drive table ("mft") are kept up to date this way; their file reference numbers are what the journal reports.

use crate::{NexusError, Result};

/// A file was created.
pub const REASON_FILE_CREATE: u32 = 0x0000_0100;
/// A file was deleted (reported when its last handle closes).
pub const REASON_FILE_DELETE: u32 = 0x0000_0200;
/// The name before a rename or move.
pub const REASON_RENAME_OLD_NAME: u32 = 0x0000_1000;
/// The name after a rename or move.
pub const REASON_RENAME_NEW_NAME: u32 = 0x0000_2000;
/// Attributes or times changed.
pub const REASON_BASIC_INFO_CHANGE: u32 = 0x0000_8000;
/// A hard link was added or removed.
pub const REASON_HARD_LINK_CHANGE: u32 = 0x0001_0000;
/// The data was written, extended or truncated.
pub const REASON_DATA: u32 = 0x0000_0001 | 0x0000_0002 | 0x0000_0004;
/// The record is the summary written when the last handle closes.
pub const REASON_CLOSE: u32 = 0x8000_0000;

/// File reference numbers without the sequence number (as the drive table reader stores them).
pub const FRN_MASK: u64 = 0x0000_FFFF_FFFF_FFFF;

/// Where a volume's journal is: which journal, and the next change to read.
#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Journal {
    pub id: u64,
    pub next_usn: i64,
}

/// One change from the journal.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UsnChange {
    /// File reference number (sequence number removed).
    pub frn: u64,
    /// The sequence number that was part of the file reference number.
    pub seq: u16,
    /// Parent folder's file reference number (sequence number removed).
    pub parent: u64,
    pub reason: u32,
    pub attrs: u32,
    pub name: String,
    /// When the change was recorded (unix seconds).
    pub time: i64,
}

/// Changes read, and where to continue next time.
pub struct ReadOutcome {
    pub changes: Vec<UsnChange>,
    pub next_usn: i64,
}

/// Files the journal saw deleted, from its oldest record to now.
#[derive(Debug, Clone, Default)]
pub struct JournalDeletions {
    /// One close record per deleted file (folders left out).
    pub deleted: Vec<UsnChange>,
    /// When the oldest record the journal still holds was written (unix seconds): deletions before it are not
    /// known. None when the journal is empty.
    pub oldest: Option<i64>,
}

/// Keeps the records that say a file (not a folder) was deleted.
pub fn deletions_only(changes: Vec<UsnChange>) -> Vec<UsnChange> {
    const ATTR_DIRECTORY: u32 = 0x10;
    changes
        .into_iter()
        .filter(|c| c.reason & REASON_FILE_DELETE != 0 && c.attrs & ATTR_DIRECTORY == 0)
        .collect()
}

#[cfg(windows)]
#[repr(C)]
struct ReadUsnJournalDataV0 {
    start_usn: i64,
    reason_mask: u32,
    return_only_on_close: u32,
    timeout: u64,
    bytes_to_wait_for: u64,
    usn_journal_id: u64,
}

/// Parses the output of `FSCTL_READ_USN_JOURNAL`: the next USN, then `USN_RECORD_V2` records (V3 records,
/// with 128-bit reference numbers, are skipped: NTFS writes V2 unless asked otherwise).
pub fn parse_records(bytes: &[u8]) -> (i64, Vec<UsnChange>) {
    if bytes.len() < 8 {
        return (0, Vec::new());
    }
    let next = i64::from_le_bytes(bytes[0..8].try_into().unwrap());
    let mut changes = Vec::new();
    let mut offset = 8usize;
    while offset + 60 <= bytes.len() {
        let rec = &bytes[offset..];
        let len = u32::from_le_bytes(rec[0..4].try_into().unwrap()) as usize;
        if len < 60 || offset + len > bytes.len() {
            break;
        }
        let major = u16::from_le_bytes(rec[4..6].try_into().unwrap());
        if major == 2 {
            let full = u64::from_le_bytes(rec[8..16].try_into().unwrap());
            let frn = full & FRN_MASK;
            let parent = u64::from_le_bytes(rec[16..24].try_into().unwrap()) & FRN_MASK;
            let filetime = i64::from_le_bytes(rec[32..40].try_into().unwrap());
            let reason = u32::from_le_bytes(rec[40..44].try_into().unwrap());
            let attrs = u32::from_le_bytes(rec[52..56].try_into().unwrap());
            let name_len = u16::from_le_bytes(rec[56..58].try_into().unwrap()) as usize;
            let name_off = u16::from_le_bytes(rec[58..60].try_into().unwrap()) as usize;
            if name_off >= 60 && name_off + name_len <= len {
                let units: Vec<u16> = rec[name_off..name_off + name_len]
                    .as_chunks::<2>()
                    .0
                    .iter()
                    .map(|c| u16::from_le_bytes(*c))
                    .collect();
                changes.push(UsnChange {
                    frn,
                    seq: (full >> 48) as u16,
                    parent,
                    reason,
                    attrs,
                    name: String::from_utf16_lossy(&units),
                    time: filetime / 10_000_000 - 11_644_473_600,
                });
            }
        }
        offset += len;
    }
    (next, changes)
}

/// The file reference number (sequence number removed) of the file or folder at `path`, without following
/// links: `Ok(None)` when nothing has that name, `Err` when it cannot be told (access denied, bad name, ...).
#[cfg(windows)]
pub fn file_reference(path: &str) -> Result<Option<u64>> {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{CloseHandle, ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND};
    use windows::Win32::Storage::FileSystem::{
        CreateFileW, GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE,
        FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
    };
    let full = if path.starts_with(r"\\") {
        path.to_string()
    } else {
        format!(r"\\?\{path}")
    };
    let wide: Vec<u16> = full.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = match unsafe {
        CreateFileW(
            PCWSTR(wide.as_ptr()),
            0x80, // FILE_READ_ATTRIBUTES
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            None,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            None,
        )
    } {
        Ok(h) => h,
        Err(e)
            if e.code() == ERROR_FILE_NOT_FOUND.to_hresult()
                || e.code() == ERROR_PATH_NOT_FOUND.to_hresult() =>
        {
            return Ok(None)
        }
        Err(e) => {
            return Err(NexusError::Windows(format!(
                "{path} could not be checked ({e})"
            )))
        }
    };
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    let ok = unsafe { GetFileInformationByHandle(handle, &mut info) };
    let _ = unsafe { CloseHandle(handle) };
    ok.map_err(|e| NexusError::Windows(format!("{path} could not be checked ({e})")))?;
    Ok(Some(
        (((info.nFileIndexHigh as u64) << 32) | info.nFileIndexLow as u64) & FRN_MASK,
    ))
}

/// Not available off Windows.
#[cfg(not(windows))]
pub fn file_reference(_path: &str) -> Result<Option<u64>> {
    Err(NexusError::Windows("only available on Windows".into()))
}

/// An open volume whose journal can be read.
#[cfg(windows)]
pub struct Reader {
    handle: windows::Win32::Foundation::HANDLE,
}

#[cfg(windows)]
unsafe impl Send for Reader {}

#[cfg(windows)]
impl Drop for Reader {
    fn drop(&mut self) {
        let _ = unsafe { windows::Win32::Foundation::CloseHandle(self.handle) };
    }
}

#[cfg(windows)]
impl Reader {
    /// Opens the volume of a drive root such as `C:\`.
    pub fn open(root: &str) -> Result<Reader> {
        use windows::core::PCWSTR;
        use windows::Win32::Storage::FileSystem::{
            CreateFileW, FILE_FLAG_BACKUP_SEMANTICS, FILE_SHARE_DELETE, FILE_SHARE_READ,
            FILE_SHARE_WRITE, OPEN_EXISTING,
        };
        if root.len() < 2 || root.as_bytes()[1] != b':' {
            return Err(NexusError::InvalidPath(format!(
                "{root} is not a drive root"
            )));
        }
        let volume: Vec<u16> = format!(r"\\.\{}", &root[..2])
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let handle = unsafe {
            CreateFileW(
                PCWSTR(volume.as_ptr()),
                0x8000_0000, // GENERIC_READ
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                None,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                None,
            )
        }
        .map_err(|_| {
            NexusError::PermissionDenied(
                "reading the drive's change journal needs Administrator rights".into(),
            )
        })?;
        Ok(Reader { handle })
    }

    /// The journal's identity and next USN (where a newly built index starts listening).
    pub fn query(&self) -> Result<Journal> {
        use windows::Win32::System::Ioctl::FSCTL_QUERY_USN_JOURNAL;
        use windows::Win32::System::IO::DeviceIoControl;
        #[repr(C)]
        #[derive(Default)]
        struct UsnJournalDataV0 {
            id: u64,
            first_usn: i64,
            next_usn: i64,
            lowest_valid_usn: i64,
            max_usn: i64,
            maximum_size: u64,
            allocation_delta: u64,
        }
        let mut data = UsnJournalDataV0::default();
        let mut returned = 0u32;
        unsafe {
            DeviceIoControl(
                self.handle,
                FSCTL_QUERY_USN_JOURNAL,
                None,
                0,
                Some(&mut data as *mut _ as *mut _),
                std::mem::size_of::<UsnJournalDataV0>() as u32,
                Some(&mut returned),
                None,
            )
        }
        .map_err(|e| NexusError::Windows(format!("the drive has no change journal ({e})")))?;
        Ok(Journal {
            id: data.id,
            next_usn: data.next_usn,
        })
    }

    /// Reads changes after `from`, up to about `max_bytes` of records. Fails with [`NexusError::Index`] when
    /// the journal was deleted or recreated, or the changes were already discarded (the index must be rebuilt).
    pub fn read(&self, from: Journal, max_bytes: usize) -> Result<ReadOutcome> {
        use windows::Win32::System::Ioctl::FSCTL_READ_USN_JOURNAL;
        use windows::Win32::System::IO::DeviceIoControl;
        #[repr(C)]
        struct ReadUsnJournalDataV0 {
            start_usn: i64,
            reason_mask: u32,
            return_only_on_close: u32,
            timeout: u64,
            bytes_to_wait_for: u64,
            usn_journal_id: u64,
        }
        let current = self.query()?;
        if current.id != from.id {
            return Err(NexusError::Index(
                "the drive's change journal was recreated".into(),
            ));
        }
        let mut input = ReadUsnJournalDataV0 {
            start_usn: from.next_usn,
            reason_mask: 0xFFFF_FFFF,
            return_only_on_close: 0,
            timeout: 0,
            bytes_to_wait_for: 0,
            usn_journal_id: from.id,
        };
        let mut buffer = vec![0u64; 64 * 1024]; // 512 KB, 8-byte aligned
        let mut changes = Vec::new();
        let mut read = 0usize;
        loop {
            let mut returned = 0u32;
            let ok = unsafe {
                DeviceIoControl(
                    self.handle,
                    FSCTL_READ_USN_JOURNAL,
                    Some(&input as *const _ as *const _),
                    std::mem::size_of::<ReadUsnJournalDataV0>() as u32,
                    Some(buffer.as_mut_ptr() as *mut _),
                    (buffer.len() * 8) as u32,
                    Some(&mut returned),
                    None,
                )
            };
            if let Err(e) = ok {
                // 1181 ERROR_JOURNAL_ENTRY_DELETED, 1178/1179 journal being deleted / not active.
                return Err(NexusError::Index(format!(
                    "the drive's change journal can no longer be read from where the index left off ({e})"
                )));
            }
            let bytes = unsafe {
                std::slice::from_raw_parts(buffer.as_ptr() as *const u8, returned as usize)
            };
            let (next, mut batch) = parse_records(bytes);
            let empty = batch.is_empty();
            changes.append(&mut batch);
            read += returned as usize;
            if next <= input.start_usn || empty {
                input.start_usn = next.max(input.start_usn);
                break;
            }
            input.start_usn = next;
            if read >= max_bytes {
                break;
            }
        }
        Ok(ReadOutcome {
            changes,
            next_usn: input.start_usn,
        })
    }

    /// Every file deletion the journal still holds (one close record per file), and when its oldest record was
    /// written. Reads the whole journal; the drive filters it to deletions, so the reply stays small. `stop` ends
    /// the read early with an error.
    pub fn deletions(&self, stop: &dyn Fn() -> bool) -> Result<JournalDeletions> {
        let current = self.query()?;
        let mut buffer = vec![0u64; 8 * 1024]; // 64 KB, 8-byte aligned
                                               // StartUsn 0 is the journal's first record: its time tells how far back the journal reaches.
        let first = ReadUsnJournalDataV0 {
            start_usn: 0,
            reason_mask: 0xFFFF_FFFF,
            return_only_on_close: 0,
            timeout: 0,
            bytes_to_wait_for: 0,
            usn_journal_id: current.id,
        };
        let oldest = self
            .read_once(&first, &mut buffer)?
            .1
            .first()
            .map(|c| c.time);
        let mut input = ReadUsnJournalDataV0 {
            reason_mask: REASON_FILE_DELETE,
            return_only_on_close: 1,
            ..first
        };
        let mut deleted = Vec::new();
        loop {
            if stop() {
                return Err(NexusError::Index("Cancelled".into()));
            }
            let (next, batch) = self.read_once(&input, &mut buffer)?;
            deleted.extend(deletions_only(batch));
            if next <= input.start_usn || next >= current.next_usn {
                break;
            }
            input.start_usn = next;
        }
        Ok(JournalDeletions { deleted, oldest })
    }

    /// One `FSCTL_READ_USN_JOURNAL` call: the next USN and the records returned.
    fn read_once(
        &self,
        input: &ReadUsnJournalDataV0,
        buffer: &mut [u64],
    ) -> Result<(i64, Vec<UsnChange>)> {
        use windows::Win32::System::Ioctl::FSCTL_READ_USN_JOURNAL;
        use windows::Win32::System::IO::DeviceIoControl;
        let mut returned = 0u32;
        unsafe {
            DeviceIoControl(
                self.handle,
                FSCTL_READ_USN_JOURNAL,
                Some(input as *const _ as *const _),
                std::mem::size_of::<ReadUsnJournalDataV0>() as u32,
                Some(buffer.as_mut_ptr() as *mut _),
                (buffer.len() * 8) as u32,
                Some(&mut returned),
                None,
            )
        }
        .map_err(|e| {
            NexusError::Index(format!(
                "the drive's change journal could not be read ({e})"
            ))
        })?;
        let bytes =
            unsafe { std::slice::from_raw_parts(buffer.as_ptr() as *const u8, returned as usize) };
        Ok(parse_records(bytes))
    }
}

/// Not available off Windows.
#[cfg(not(windows))]
pub struct Reader;

#[cfg(not(windows))]
impl Reader {
    pub fn open(_root: &str) -> Result<Reader> {
        Err(NexusError::Windows("only available on Windows".into()))
    }

    pub fn query(&self) -> Result<Journal> {
        Err(NexusError::Windows("only available on Windows".into()))
    }

    pub fn read(&self, _from: Journal, _max_bytes: usize) -> Result<ReadOutcome> {
        Err(NexusError::Windows("only available on Windows".into()))
    }

    pub fn deletions(&self, _stop: &dyn Fn() -> bool) -> Result<JournalDeletions> {
        Err(NexusError::Windows("only available on Windows".into()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(frn: u64, parent: u64, reason: u32, attrs: u32, name: &str) -> Vec<u8> {
        let units: Vec<u16> = name.encode_utf16().collect();
        let len = (60 + units.len() * 2 + 7) & !7;
        let mut r = vec![0u8; len];
        r[0..4].copy_from_slice(&(len as u32).to_le_bytes());
        r[4..6].copy_from_slice(&2u16.to_le_bytes());
        r[8..16].copy_from_slice(&(frn | (7u64 << 48)).to_le_bytes()); // with a sequence number
        r[16..24].copy_from_slice(&(parent | (3u64 << 48)).to_le_bytes());
        // 2023-11-14 22:13:20 UTC as a FILETIME (100 ns since 1601).
        let filetime: i64 = (1_700_000_000 + 11_644_473_600) * 10_000_000;
        r[32..40].copy_from_slice(&filetime.to_le_bytes());
        r[40..44].copy_from_slice(&reason.to_le_bytes());
        r[52..56].copy_from_slice(&attrs.to_le_bytes());
        r[56..58].copy_from_slice(&((units.len() * 2) as u16).to_le_bytes());
        r[58..60].copy_from_slice(&60u16.to_le_bytes());
        for (i, u) in units.iter().enumerate() {
            r[60 + i * 2..62 + i * 2].copy_from_slice(&u.to_le_bytes());
        }
        r
    }

    #[test]
    fn parses_records_and_strips_sequence_numbers() {
        let mut bytes = 4242i64.to_le_bytes().to_vec();
        bytes.extend(record(40, 5, REASON_FILE_CREATE, 0x20, "notes.txt"));
        bytes.extend(record(
            41,
            40,
            REASON_RENAME_NEW_NAME | REASON_CLOSE,
            0x10,
            "Fotos 2024",
        ));
        let (next, changes) = parse_records(&bytes);
        assert_eq!(next, 4242);
        assert_eq!(changes.len(), 2);
        assert_eq!(changes[0].frn, 40);
        assert_eq!(changes[0].parent, 5);
        assert_eq!(changes[0].name, "notes.txt");
        assert_eq!(
            changes[0].time, 1_700_000_000,
            "the record's time, in Unix seconds"
        );
        assert_eq!(changes[1].reason, REASON_RENAME_NEW_NAME | REASON_CLOSE);
        assert_eq!(changes[1].attrs, 0x10);
        assert_eq!(parse_records(&bytes[..8]).1.len(), 0);
        assert_eq!(parse_records(&[1, 2]).1.len(), 0);
    }

    #[test]
    fn records_keep_the_sequence_number_apart() {
        let mut bytes = 1i64.to_le_bytes().to_vec();
        bytes.extend(record(
            40,
            5,
            REASON_FILE_DELETE | REASON_CLOSE,
            0x20,
            "a.txt",
        ));
        let (_, changes) = parse_records(&bytes);
        assert_eq!((changes[0].frn, changes[0].seq), (40, 7));
    }

    #[test]
    fn only_deleted_files_are_kept_as_deletions() {
        let mut bytes = 1i64.to_le_bytes().to_vec();
        bytes.extend(record(
            40,
            5,
            REASON_FILE_DELETE | REASON_CLOSE,
            0x20,
            "gone.txt",
        ));
        bytes.extend(record(
            41,
            5,
            REASON_FILE_DELETE | REASON_CLOSE,
            0x10,
            "Gone folder",
        ));
        bytes.extend(record(42, 5, REASON_DATA | REASON_CLOSE, 0x20, "kept.txt"));
        let kept = deletions_only(parse_records(&bytes).1);
        let names: Vec<&str> = kept.iter().map(|c| c.name.as_str()).collect();
        assert_eq!(
            names,
            ["gone.txt"],
            "folders and other changes are left out"
        );
    }
}
