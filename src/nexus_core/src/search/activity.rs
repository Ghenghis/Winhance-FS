//! "What changed": a bounded log of file activity seen by live index updates.
//!
//! Each change-journal close record becomes at most one event (a file's journal records accumulate their reasons
//! until it is closed), so a download written in many pieces is one "created" event, not hundreds. The log keeps
//! the newest events (a count and an age limit), can be saved next to the index, and answers queries that by
//! default hide the churn of Windows and programs (system folders, app data, temporary files).

use serde::{Deserialize, Serialize};
use std::collections::VecDeque;
use std::io::{BufRead, Write};
use std::path::Path;

/// What happened to a file or folder.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Kind {
    Created,
    Deleted,
    Renamed,
    Moved,
    Modified,
}

/// One activity event.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Event {
    /// Unix seconds (from the change journal).
    pub time: i64,
    pub kind: Kind,
    pub path: String,
    /// Path before a rename or move.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub old_path: Option<String>,
    pub is_dir: bool,
    pub size: u64,
    /// Hidden or system item.
    #[serde(default)]
    pub hidden: bool,
}

/// Events kept at most.
pub const DEFAULT_CAPACITY: usize = 50_000;
/// Events older than this are dropped (seconds).
pub const MAX_AGE: i64 = 30 * 24 * 3600;
/// Repeated writes to the same file within this many seconds are one "modified" event.
const MERGE_WINDOW: i64 = 120;

/// Newest-last ring of events.
#[derive(Debug, Clone)]
pub struct Log {
    events: VecDeque<Event>,
    capacity: usize,
}

impl Default for Log {
    fn default() -> Self {
        Log::with_capacity(DEFAULT_CAPACITY)
    }
}

/// A query over the log.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Query {
    /// Only events at or after this time (unix seconds); 0 for all.
    #[serde(default)]
    pub since: i64,
    /// Only these kinds; empty for all.
    #[serde(default)]
    pub kinds: Vec<Kind>,
    /// Case-insensitive part of the path (or old path).
    #[serde(default)]
    pub text: String,
    /// Hide Windows, program and temporary churn (default true).
    #[serde(default = "yes")]
    pub my_files_only: bool,
    #[serde(default)]
    pub include_folders: bool,
    #[serde(default = "default_limit")]
    pub limit: usize,
}

fn yes() -> bool {
    true
}

fn default_limit() -> usize {
    500
}

impl Default for Query {
    fn default() -> Self {
        Query {
            since: 0,
            kinds: Vec::new(),
            text: String::new(),
            my_files_only: true,
            include_folders: false,
            limit: default_limit(),
        }
    }
}

/// Query result, newest first.
#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Answer {
    pub events: Vec<Event>,
    /// Matching events before the limit.
    pub total: usize,
    /// Time of the oldest event the log still holds (0: empty).
    pub oldest: i64,
}

/// Folders and files that are Windows' or programs' own business, not the user's.
pub fn is_noise(path: &str, hidden: bool) -> bool {
    if hidden {
        return true;
    }
    let p = path.to_lowercase();
    let rest = p.get(2..).unwrap_or(&p); // after "C:"
    const FOLDERS: [&str; 16] = [
        "\\windows\\",
        "\\windows.old\\",
        "\\program files\\",
        "\\program files (x86)\\",
        "\\programdata\\",
        "\\$recycle.bin\\",
        "\\system volume information\\",
        "\\$extend\\",
        "\\recovery\\",
        "\\appdata\\",
        "\\.git\\",
        "\\node_modules\\",
        "\\__pycache__\\",
        "\\.vs\\",
        "\\.cache\\",
        "\\msocache\\",
    ];
    if FOLDERS
        .iter()
        .any(|f| rest.starts_with(f) || rest.contains(f))
    {
        return true;
    }
    let name = rest.rsplit('\\').next().unwrap_or(rest);
    name.starts_with("~$")
        || name.starts_with(".~lock.")
        || [
            ".tmp",
            ".temp",
            ".crdownload",
            ".partial",
            ".part",
            ".etl",
            ".log",
        ]
        .iter()
        .any(|e| name.ends_with(e))
        || matches!(name, "desktop.ini" | "thumbs.db" | "ntuser.dat")
        || rest.starts_with("\\pagefile.sys")
        || rest.starts_with("\\hiberfil.sys")
        || rest.starts_with("\\swapfile.sys")
}

impl Log {
    pub fn with_capacity(capacity: usize) -> Log {
        Log {
            events: VecDeque::new(),
            capacity: capacity.max(1),
        }
    }

    pub fn len(&self) -> usize {
        self.events.len()
    }

    pub fn is_empty(&self) -> bool {
        self.events.is_empty()
    }

    /// Adds events (any order). A write to a file already reported as created or modified a moment ago updates
    /// that event instead of adding another one.
    pub fn push(&mut self, events: impl IntoIterator<Item = Event>, now: i64) {
        for e in events {
            if e.kind == Kind::Modified {
                let recent = self
                    .events
                    .iter_mut()
                    .rev()
                    .take_while(|x| e.time - x.time <= MERGE_WINDOW)
                    .find(|x| x.path == e.path && matches!(x.kind, Kind::Created | Kind::Modified));
                if let Some(x) = recent {
                    x.size = e.size;
                    if x.kind == Kind::Modified {
                        x.time = x.time.max(e.time);
                    }
                    continue;
                }
            }
            // Keep time order: journal batches from several drives can interleave slightly.
            let at = self
                .events
                .iter()
                .rposition(|x| x.time <= e.time)
                .map_or(0, |p| p + 1);
            self.events.insert(at, e);
        }
        while self.events.len() > self.capacity {
            self.events.pop_front();
        }
        while self.events.front().is_some_and(|e| now - e.time > MAX_AGE) {
            self.events.pop_front();
        }
    }

    pub fn query(&self, q: &Query) -> Answer {
        let text = q.text.trim().to_lowercase();
        let mut total = 0usize;
        let limit = q.limit.clamp(1, 10_000);
        let mut events = Vec::new();
        for e in self.events.iter().rev() {
            if e.time < q.since {
                break;
            }
            if (!q.kinds.is_empty() && !q.kinds.contains(&e.kind))
                || (e.is_dir && !q.include_folders)
                || (q.my_files_only && is_noise(&e.path, e.hidden))
                || (!text.is_empty()
                    && !e.path.to_lowercase().contains(&text)
                    && !e
                        .old_path
                        .as_deref()
                        .is_some_and(|o| o.to_lowercase().contains(&text)))
            {
                continue;
            }
            total += 1;
            if events.len() < limit {
                events.push(e.clone());
            }
        }
        Answer {
            events,
            total,
            oldest: self.events.front().map_or(0, |e| e.time),
        }
    }

    /// Saves as JSON lines (written to a temporary file, then moved into place).
    pub fn save(&self, path: &Path) -> std::io::Result<()> {
        let tmp = path.with_extension("tmp");
        {
            let mut out = std::io::BufWriter::new(std::fs::File::create(&tmp)?);
            for e in &self.events {
                serde_json::to_writer(&mut out, e)?;
                out.write_all(b"\n")?;
            }
            out.flush()?;
        }
        std::fs::rename(&tmp, path)
    }

    /// Loads a saved log; unreadable lines are skipped, a missing file is an empty log.
    pub fn load(path: &Path, capacity: usize, now: i64) -> Log {
        let mut log = Log::with_capacity(capacity);
        if let Ok(file) = std::fs::File::open(path) {
            let events = std::io::BufReader::new(file)
                .lines()
                .map_while(Result::ok)
                .filter_map(|l| serde_json::from_str::<Event>(&l).ok());
            log.push(events, now);
        }
        log
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ev(time: i64, kind: Kind, path: &str) -> Event {
        Event {
            time,
            kind,
            path: path.into(),
            old_path: None,
            is_dir: false,
            size: 1,
            hidden: false,
        }
    }

    #[test]
    fn windows_and_program_churn_is_noise_user_files_are_not() {
        for p in [
            r"C:\Windows\System32\config\SOFTWARE",
            r"C:\Users\Me\AppData\Local\Google\Chrome\User Data\x",
            r"C:\Users\Me\AppData\Local\Temp\x.dat",
            r"C:\Windows\Temp\x.dat",
            r"C:\ProgramData\Microsoft\x.dat",
            r"C:\Users\Me\Documents\~$report.docx",
            r"C:\Users\Me\Downloads\movie.mkv.crdownload",
            r"D:\code\app\node_modules\left-pad\index.js",
            r"D:\code\app\.git\index",
            r"C:\$Recycle.Bin\S-1-5\$R1.txt",
            r"C:\pagefile.sys",
        ] {
            assert!(is_noise(p, false), "{p}");
        }
        for p in [
            r"C:\Users\Me\Documents\report.docx",
            r"C:\Users\Me\Downloads\movie.mkv",
            r"D:\Photos\2026\beach.jpg",
            r"E:\Backup\windows-notes.txt",
            r"C:\Temp\scratch\notes.txt", // the user's own folder; Windows' temp folders are below AppData or Windows
        ] {
            assert!(!is_noise(p, false), "{p}");
        }
        assert!(
            is_noise(r"C:\Users\Me\Documents\secret.txt", true),
            "hidden items are noise"
        );
    }

    #[test]
    fn repeated_writes_merge_and_order_is_kept() {
        let mut log = Log::default();
        log.push(
            [
                ev(100, Kind::Created, r"C:\a.txt"),
                ev(110, Kind::Modified, r"C:\a.txt"),
                ev(105, Kind::Created, r"C:\b.txt"),
                ev(130, Kind::Modified, r"C:\c.txt"),
                ev(140, Kind::Modified, r"C:\c.txt"),
                ev(400, Kind::Modified, r"C:\c.txt"),
            ],
            400,
        );
        let paths: Vec<(i64, Kind, &str)> = log
            .events
            .iter()
            .map(|e| (e.time, e.kind, e.path.as_str()))
            .collect();
        assert_eq!(
            paths,
            [
                (100, Kind::Created, r"C:\a.txt"),
                (105, Kind::Created, r"C:\b.txt"),
                (140, Kind::Modified, r"C:\c.txt"),
                (400, Kind::Modified, r"C:\c.txt"),
            ],
            "a write right after the create is part of it; writes far apart are separate"
        );
    }

    #[test]
    fn the_log_keeps_the_newest_events_within_its_limits() {
        let mut log = Log::with_capacity(3);
        log.push(
            (0..5).map(|i| ev(i, Kind::Created, &format!(r"C:\{i}"))),
            10,
        );
        assert_eq!(log.len(), 3);
        assert_eq!(log.events.front().unwrap().time, 2);
        let mut aged = Log::default();
        aged.push(
            [
                ev(0, Kind::Created, r"C:\old"),
                ev(MAX_AGE + 5, Kind::Created, r"C:\new"),
            ],
            MAX_AGE + 5,
        );
        assert_eq!(aged.len(), 1, "older than 30 days is dropped");
    }

    #[test]
    fn queries_filter_by_time_kind_text_and_noise() {
        let mut log = Log::default();
        let mut renamed = ev(50, Kind::Renamed, r"C:\Users\Me\Documents\final.docx");
        renamed.old_path = Some(r"C:\Users\Me\Documents\draft.docx".into());
        let mut folder = ev(60, Kind::Created, r"C:\Users\Me\Projects");
        folder.is_dir = true;
        log.push(
            [
                ev(10, Kind::Created, r"C:\Users\Me\Downloads\setup.exe"),
                ev(20, Kind::Modified, r"C:\Users\Me\AppData\Roaming\x.json"),
                ev(30, Kind::Deleted, r"D:\Photos\blurry.jpg"),
                renamed,
                folder,
            ],
            60,
        );
        let all = log.query(&Query::default());
        assert_eq!(all.total, 3, "AppData and folders are hidden by default");
        assert_eq!(all.events[0].kind, Kind::Renamed, "newest first");
        assert_eq!(all.oldest, 10);

        let q = |f: &dyn Fn(&mut Query)| {
            let mut q = Query::default();
            f(&mut q);
            log.query(&q)
        };
        assert_eq!(q(&|q| q.since = 25).total, 2);
        assert_eq!(
            q(&|q| q.kinds = vec![Kind::Deleted]).events[0].path,
            r"D:\Photos\blurry.jpg"
        );
        assert_eq!(
            q(&|q| q.text = "DRAFT".into()).total,
            1,
            "the old name matches too"
        );
        assert_eq!(q(&|q| q.my_files_only = false).total, 4);
        assert_eq!(q(&|q| q.include_folders = true).total, 4);
        let one = q(&|q| q.limit = 1);
        assert_eq!((one.total, one.events.len()), (3, 1));
    }

    #[test]
    fn the_log_survives_a_save_and_load() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("activity.jsonl");
        let mut log = Log::default();
        let mut moved = ev(20, Kind::Moved, r"D:\new\a.txt");
        moved.old_path = Some(r"D:\old\a.txt".into());
        log.push([ev(10, Kind::Created, r"D:\x.txt"), moved], 20);
        log.save(&file).unwrap();
        std::fs::OpenOptions::new()
            .append(true)
            .open(&file)
            .unwrap()
            .write_all(b"not json\n")
            .unwrap();
        let back = Log::load(&file, 100, 20);
        assert_eq!(back.events, log.events);
        assert!(Log::load(&dir.path().join("none"), 100, 0).is_empty());
    }
}
