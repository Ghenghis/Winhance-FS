//! Plan H10: problems Windows does not point out, found in one pass over the name index (no disk scan): paths too
//! long for most programs, names in one folder that differ only by case, folder trees without a single file,
//! shortcuts (whose targets the app checks on disk), modified dates in the future, empty (zero-byte) files and folders
//! with very many files directly inside.
//!
//! A child module of `name_index`, so it reads the index tables directly.

use super::*;
use std::collections::hash_map::DefaultHasher;
use std::hash::{Hash, Hasher};

/// A path this long (UTF-16 units, as Windows counts) or longer breaks most programs: the classic limit is 260 with
/// the end mark, so 259 characters is the longest that works everywhere.
pub const LONG_PATH: usize = 260;

/// "A folder with very many files": more than this directly inside.
pub const CROWDED: u64 = 100_000;

/// A modified date more than a day ahead is "in the future" (a day of slack for time zones and clocks).
const FUTURE_SLACK: i64 = 86_400;

/// Folders whose empty subfolders and empty files belong to Windows or to programs (they expect them there).
const LEAVE_ALONE: &[&str] = &[
    r"\windows\",
    r"\program files\",
    r"\program files (x86)\",
    r"\programdata\",
    r"\$recycle.bin\",
    r"\system volume information\",
    r"\appdata\",
    r"\windowsapps\",
    r"\.git\",
    r"\node_modules\",
];

/// Empty files that are empty on purpose (markers).
const MARKERS: &[&str] = &[
    ".gitkeep",
    ".keep",
    ".nomedia",
    "__init__.py",
    "py.typed",
    ".placeholder",
];

/// One finding.
#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ProblemItem {
    pub path: String,
    /// Bytes (zero-byte files: 0; long paths: the path's length in characters).
    pub size: u64,
    /// Long paths: entries at or under the path; empty trees: folders in the tree; crowded folders: files directly
    /// inside; case clashes: names that clash.
    pub count: u64,
    /// Future dates: the modified time (Unix seconds); otherwise 0.
    #[serde(skip_serializing_if = "is_zero")]
    pub mtime: i64,
    /// Case clashes: the names that differ only by case.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub names: Vec<String>,
}

fn is_zero(v: &i64) -> bool {
    *v == 0
}

/// The findings of one kind: `longPaths`, `caseClashes`, `emptyFolders`, `shortcuts`, `futureDates`, `zeroByte`,
/// `crowded`.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProblemList {
    pub kind: &'static str,
    /// How many there are (the list holds at most the limit).
    pub total: u64,
    pub items: Vec<ProblemItem>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProblemReport {
    pub folder: Option<String>,
    pub lists: Vec<ProblemList>,
    /// False when some file sizes or dates are not in the index (zero-byte files and future dates may be missed).
    pub complete: bool,
    pub ms: u64,
}

/// What to look for.
#[derive(Debug, Clone, Copy)]
pub struct ProblemOptions {
    /// Unix seconds now (future dates are measured from it).
    pub now: i64,
    /// Most items per list.
    pub limit: usize,
    /// Paths this long or longer are listed.
    pub long_path: usize,
    /// Folders with more files than this directly inside are listed.
    pub crowded: u64,
}

impl Default for ProblemOptions {
    fn default() -> Self {
        ProblemOptions {
            now: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs() as i64)
                .unwrap_or(0),
            limit: 500,
            long_path: LONG_PATH,
            crowded: CROWDED,
        }
    }
}

/// Whether a path (lower case) is in a place whose empty folders and files are left alone.
pub fn left_alone(lower_path: &str) -> bool {
    let probe = format!("{lower_path}\\");
    LEAVE_ALONE.iter().any(|p| probe.contains(p))
}

/// Whether an empty file is empty on purpose.
pub fn is_marker(name: &str) -> bool {
    let lower = name.to_lowercase();
    MARKERS.contains(&lower.as_str()) || lower.ends_with(".lock") || lower == "lock"
}

impl NameIndex {
    /// Finds the problems under `folder` (the whole index when `None`); see the module notes.
    pub fn problems(&self, folder: Option<&str>, opts: ProblemOptions) -> Result<ProblemReport> {
        let start = Instant::now();
        let n = self.len();
        let target = match folder.filter(|f| !f.trim().is_empty()) {
            Some(f) => Some(self.find_folder(f).ok_or_else(|| {
                NexusError::InvalidPath(format!("{f} is not a folder in the search index"))
            })?),
            None => None,
        };

        // Which entries are in scope: walk up once per chain and remember.
        const UNKNOWN: u8 = 2;
        let mut inside = vec![UNKNOWN; n];
        if let Some(t) = target {
            inside[t as usize] = 1;
        }
        let mut trail: Vec<u32> = Vec::new();
        for i in 0..n as u32 {
            if inside[i as usize] != UNKNOWN {
                continue;
            }
            trail.clear();
            let mut at = i;
            let found = loop {
                if at == NONE || trail.len() > 4096 {
                    break target.is_none();
                }
                let known = inside[at as usize];
                if known != UNKNOWN {
                    break known == 1;
                }
                if target.is_none() && self.flags[at as usize] & FLAG_ROOT != 0 {
                    break true;
                }
                trail.push(at);
                at = self.parent[at as usize];
            };
            for &t in &trail {
                inside[t as usize] = found as u8;
            }
        }
        let live = |i: u32| inside[i as usize] == 1 && !self.deleted(i);

        // Path lengths in UTF-16 units, parents first (memoised walk for entries whose parent comes later).
        let mut plen = vec![0u32; n];
        // A computed length is never 0 (every name has a character), so 0 means "not yet".
        let mut chain: Vec<u32> = Vec::new();
        for i in 0..n as u32 {
            if plen[i as usize] != 0 {
                continue;
            }
            chain.clear();
            let mut at = i;
            while at != NONE && plen[at as usize] == 0 && chain.len() < 4096 {
                chain.push(at);
                at = self.parent[at as usize];
            }
            let mut base: Option<u32> = if at != NONE && plen[at as usize] != 0 {
                Some(at)
            } else {
                None
            };
            for &c in chain.iter().rev() {
                let own = self.name(c).encode_utf16().count() as u32;
                plen[c as usize] = match base {
                    None => own.max(1),
                    Some(p) => {
                        let sep = if self.name(p).ends_with('\\') { 0 } else { 1 };
                        plen[p as usize] + sep + own
                    }
                };
                base = Some(c);
            }
        }

        // Entries and folders in each subtree, files directly inside each folder (parents before children).
        // u32 counts keep these tables small on a 7-million-entry index.
        let mut entries = vec![0u32; n];
        let mut folders = vec![0u32; n];
        let mut direct_files = vec![0u32; n];
        for i in (0..n).rev() {
            let flags = self.flags[i];
            if flags & FLAG_DELETED != 0 {
                continue;
            }
            entries[i] = entries[i].saturating_add(1);
            if flags & FLAG_DIR != 0 {
                folders[i] = folders[i].saturating_add(1);
            }
            let p = self.parent[i];
            if p != NONE && (p as usize) < i {
                entries[p as usize] = entries[p as usize].saturating_add(entries[i]);
                folders[p as usize] = folders[p as usize].saturating_add(folders[i]);
                if flags & FLAG_DIR == 0 {
                    direct_files[p as usize] = direct_files[p as usize].saturating_add(1);
                }
            }
        }
        let totals = self.totals();
        let is_top =
            |i: u32| -> bool { Some(i) == target || self.flags[i as usize] & FLAG_ROOT != 0 };

        let mut long_paths = Vec::new();
        let mut empty = Vec::new();
        let mut shortcuts = Vec::new();
        let mut future = Vec::new();
        let mut zero = Vec::new();
        let mut crowded = Vec::new();
        let mut complete = true;
        for i in 0..n as u32 {
            if !live(i) {
                continue;
            }
            let iu = i as usize;
            let flags = self.flags[iu];
            let dir = flags & FLAG_DIR != 0;
            let p = self.parent[iu];
            // Long paths: the outermost entry that is too long.
            if plen[iu] as usize >= opts.long_path
                && (p == NONE || (plen[p as usize] as usize) < opts.long_path || is_top(i))
            {
                long_paths.push((plen[iu] as u64, entries[iu] as u64, i));
            }
            if dir {
                if direct_files[iu] as u64 > opts.crowded {
                    crowded.push((direct_files[iu] as u64, i));
                }
                if !is_top(i)
                    && totals.files[iu] == 0
                    && flags & (FLAG_SYSTEM | FLAG_HIDDEN) == 0
                    && p != NONE
                    && (is_top(p) || totals.files[p as usize] > 0)
                {
                    empty.push((folders[iu] as u64, i));
                }
                continue;
            }
            let name = self.name(i);
            if name.len() > 4 && name[name.len() - 4..].eq_ignore_ascii_case(".lnk") {
                shortcuts.push(i);
            }
            if flags & FLAG_NO_STAT != 0 {
                complete = false;
                continue;
            }
            let m = self.mtime[iu];
            if m != UNKNOWN_TIME && m > opts.now + FUTURE_SLACK {
                future.push((m, i));
            }
            if self.size[iu] == 0 && flags & (FLAG_SYSTEM | FLAG_HIDDEN) == 0 && !is_marker(name) {
                zero.push(i);
            }
        }

        // Places Windows and programs keep for themselves are left out (checked on the few candidates only, on the
        // part of the path below the folder looked at or the indexed root, so a folder inside AppData can be looked at).
        let below_top = |i: u32| -> String {
            let top = target.unwrap_or_else(|| {
                let mut at = i;
                while self.parent[at as usize] != NONE {
                    at = self.parent[at as usize];
                }
                at
            });
            let full = self.lower_path(i);
            let top_path = self.lower_path(top);
            let rest = full.strip_prefix(&top_path).unwrap_or(&full);
            format!("\\{}", rest.trim_start_matches('\\'))
        };
        empty.retain(|&(_, i)| !left_alone(&below_top(i)));
        zero.retain(|&i| !left_alone(&below_top(i)));

        let limit = opts.limit.clamp(1, 100_000);
        let item = |i: u32, size: u64, count: u64, mtime: i64| ProblemItem {
            path: self.full_path(i),
            size,
            count,
            mtime,
            names: Vec::new(),
        };
        let mut lists = Vec::new();

        long_paths.sort_unstable_by(|a, b| b.0.cmp(&a.0).then(b.1.cmp(&a.1)));
        lists.push(ProblemList {
            kind: "longPaths",
            total: long_paths.len() as u64,
            items: long_paths
                .iter()
                .take(limit)
                .map(|&(len, count, i)| item(i, len, count, 0))
                .collect(),
        });

        let clashes = self.case_clashes(&live);
        lists.push(ProblemList {
            kind: "caseClashes",
            total: clashes.len() as u64,
            items: clashes
                .into_iter()
                .take(limit)
                .map(|(folder, names)| ProblemItem {
                    path: self.full_path(folder),
                    size: 0,
                    count: names.len() as u64,
                    mtime: 0,
                    names,
                })
                .collect(),
        });

        empty.sort_unstable_by(|a, b| b.0.cmp(&a.0).then(a.1.cmp(&b.1)));
        lists.push(ProblemList {
            kind: "emptyFolders",
            total: empty.len() as u64,
            items: empty
                .iter()
                .take(limit)
                .map(|&(count, i)| item(i, 0, count, 0))
                .collect(),
        });

        lists.push(ProblemList {
            kind: "shortcuts",
            total: shortcuts.len() as u64,
            items: shortcuts
                .iter()
                .take(limit.max(5_000))
                .map(|&i| item(i, self.size[i as usize], 0, 0))
                .collect(),
        });

        future.sort_unstable_by_key(|a| std::cmp::Reverse(a.0));
        lists.push(ProblemList {
            kind: "futureDates",
            total: future.len() as u64,
            items: future
                .iter()
                .take(limit)
                .map(|&(m, i)| item(i, self.size[i as usize], 0, m))
                .collect(),
        });

        lists.push(ProblemList {
            kind: "zeroByte",
            total: zero.len() as u64,
            items: zero.iter().take(limit).map(|&i| item(i, 0, 0, 0)).collect(),
        });

        crowded.sort_unstable_by_key(|a| std::cmp::Reverse(a.0));
        lists.push(ProblemList {
            kind: "crowded",
            total: crowded.len() as u64,
            items: crowded
                .iter()
                .take(limit)
                .map(|&(count, i)| item(i, 0, count, 0))
                .collect(),
        });

        Ok(ProblemReport {
            folder: target.map(|t| self.full_path(t)),
            lists,
            complete,
            ms: start.elapsed().as_millis() as u64,
        })
    }

    /// Folders holding names that differ only by case (possible in case-sensitive folders, used by WSL and Git), with
    /// the clashing names; sorted by folder position.
    fn case_clashes(&self, live: &(dyn Fn(u32) -> bool + Sync)) -> Vec<(u32, Vec<String>)> {
        let mut keys: Vec<(u32, u64, u32)> = (0..self.len() as u32)
            .into_par_iter()
            .filter(|&i| live(i) && self.flags[i as usize] & FLAG_ROOT == 0)
            .map(|i| {
                let mut h = DefaultHasher::new();
                self.name(i).to_lowercase().hash(&mut h);
                (self.parent[i as usize], h.finish(), i)
            })
            .collect();
        keys.par_sort_unstable();
        let mut out: Vec<(u32, Vec<String>)> = Vec::new();
        let mut at = 0;
        while at < keys.len() {
            let mut end = at + 1;
            while end < keys.len() && keys[end].0 == keys[at].0 && keys[end].1 == keys[at].1 {
                end += 1;
            }
            if end - at > 1 {
                // Same folder, same hash: group by the lower-case name itself (a hash can collide).
                let mut groups: HashMap<String, Vec<String>> = HashMap::new();
                for k in &keys[at..end] {
                    let name = self.name(k.2).to_string();
                    groups.entry(name.to_lowercase()).or_default().push(name);
                }
                for (_, mut names) in groups {
                    names.sort();
                    names.dedup();
                    if names.len() > 1 {
                        out.push((keys[at].0, names));
                    }
                }
            }
            at = end;
        }
        out.sort_by(|a, b| a.0.cmp(&b.0).then(a.1.cmp(&b.1)));
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// An index built by hand: `(parent position, name, is folder, size, mtime)` after a root `Q:\` at position 0.
    fn made(entries: &[(u32, &str, bool, u64, i64)]) -> NameIndex {
        let mut index = NameIndex::default();
        index.push(r"Q:\", NONE, FLAG_DIR | FLAG_ROOT, 0, UNKNOWN_TIME, 5);
        for (k, &(parent, name, dir, size, mtime)) in entries.iter().enumerate() {
            index.push(
                name,
                parent,
                if dir { FLAG_DIR } else { 0 },
                size,
                mtime,
                100 + k as u64,
            );
        }
        index
    }

    fn list<'a>(r: &'a ProblemReport, kind: &str) -> &'a ProblemList {
        r.lists.iter().find(|l| l.kind == kind).unwrap()
    }

    fn opts() -> ProblemOptions {
        ProblemOptions {
            now: 1_800_000_000,
            ..ProblemOptions::default()
        }
    }

    #[test]
    fn every_finder_finds_its_problem_and_leaves_the_rest() {
        let long = "x".repeat(260);
        let index = made(&[
            /* 1 */ (0, "Docs", true, 0, 1),
            /* 2 */ (1, "a.txt", false, 10, 1_700_000_000),
            /* 3 */ (1, "empty.txt", false, 0, 1_700_000_000),
            /* 4 */ (1, "Readme.md", false, 5, 1),
            /* 5 */ (1, "README.md", false, 6, 1),
            /* 6 */ (0, "Old", true, 0, 1),
            /* 7 */ (6, "Inner", true, 0, 1),
            /* 8 */ (7, "Deeper", true, 0, 1),
            /* 9 */ (1, "gone.lnk", false, 300, 1),
            /* 10 */ (1, "camera.jpg", false, 99, 1_900_000_000),
            /* 11 */ (1, &long, true, 0, 1),
            /* 12 */ (11, "deep.txt", false, 1, 1),
            /* 13 */ (1, ".gitkeep", false, 0, 1),
        ]);

        let r = index.problems(None, opts()).unwrap();

        let longp = list(&r, "longPaths");
        assert_eq!(
            longp.total, 1,
            "only the outermost too-long entry: {longp:?}"
        );
        assert!(longp.items[0].path.ends_with(&long));
        assert_eq!(longp.items[0].count, 2, "the folder and the file in it");

        let clash = list(&r, "caseClashes");
        assert_eq!(clash.items[0].path, r"Q:\Docs");
        assert_eq!(
            clash.items[0].names,
            vec!["README.md".to_string(), "Readme.md".to_string()]
        );

        let empty = list(&r, "emptyFolders");
        assert_eq!(empty.total, 1, "Inner and Deeper are inside Old: {empty:?}");
        assert_eq!(
            (empty.items[0].path.as_str(), empty.items[0].count),
            (r"Q:\Old", 3)
        );

        assert_eq!(list(&r, "shortcuts").items[0].path, r"Q:\Docs\gone.lnk");
        let future = list(&r, "futureDates");
        assert_eq!((future.total, future.items[0].mtime), (1, 1_900_000_000));
        let zero = list(&r, "zeroByte");
        assert_eq!(
            zero.items
                .iter()
                .map(|i| i.path.as_str())
                .collect::<Vec<_>>(),
            vec![r"Q:\Docs\empty.txt"],
            ".gitkeep is empty on purpose"
        );
        assert_eq!(list(&r, "crowded").total, 0);
    }

    #[test]
    fn crowded_folders_count_the_files_directly_inside() {
        let mut entries: Vec<(u32, &str, bool, u64, i64)> =
            vec![(0, "Many", true, 0, 1), (1, "Sub", true, 0, 1)];
        let names: Vec<String> = (0..12).map(|k| format!("f{k}.dat")).collect();
        entries.extend(names.iter().map(|n| (1u32, n.as_str(), false, 1u64, 1i64)));
        entries.extend(names.iter().map(|n| (2u32, n.as_str(), false, 1u64, 1i64)));
        let index = made(&entries);

        let r = index
            .problems(
                None,
                ProblemOptions {
                    crowded: 10,
                    ..opts()
                },
            )
            .unwrap();

        let c = list(&r, "crowded");
        assert_eq!(c.total, 2);
        assert_eq!((c.items[0].count, c.items[1].count), (12, 12));
        assert_eq!(
            index
                .problems(None, opts())
                .unwrap()
                .lists
                .iter()
                .find(|l| l.kind == "crowded")
                .unwrap()
                .total,
            0
        );
    }

    #[test]
    fn a_folder_scope_and_places_windows_keeps_are_respected() {
        let index = made(&[
            /* 1 */ (0, "Windows", true, 0, 1),
            /* 2 */ (1, "Empty", true, 0, 1),
            /* 3 */ (1, "x.log", false, 0, 1),
            /* 4 */ (0, "Mine", true, 0, 1),
            /* 5 */ (4, "Empty", true, 0, 1),
            /* 6 */ (4, "y.txt", false, 0, 1),
            /* 7 */ (0, "Other", true, 0, 1),
            /* 8 */ (7, "z.txt", false, 0, 1),
        ]);

        let all = index.problems(None, opts()).unwrap();
        assert_eq!(
            list(&all, "emptyFolders")
                .items
                .iter()
                .map(|i| i.path.as_str())
                .collect::<Vec<_>>(),
            vec![r"Q:\Mine\Empty"]
        );
        assert_eq!(
            list(&all, "zeroByte").total,
            2,
            "Mine and Other, not Windows"
        );

        let mine = index.problems(Some(r"Q:\Mine"), opts()).unwrap();
        assert_eq!(mine.folder.as_deref(), Some(r"Q:\Mine"));
        assert_eq!(
            list(&mine, "zeroByte")
                .items
                .iter()
                .map(|i| i.path.as_str())
                .collect::<Vec<_>>(),
            vec![r"Q:\Mine\y.txt"]
        );
        assert!(index.problems(Some(r"Q:\Nope"), opts()).is_err());
    }

    #[test]
    fn a_real_folder_is_read_from_its_index() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        fs::create_dir_all(p.join(r"keep\a\b")).unwrap();
        fs::write(p.join("zero.bin"), b"").unwrap();
        fs::write(p.join("full.bin"), b"1").unwrap();
        let index = NameIndex::build(
            &[p.to_string_lossy().into_owned()],
            &BuildControl::default(),
        )
        .unwrap();

        let r = index.problems(None, ProblemOptions::default()).unwrap();

        assert!(list(&r, "emptyFolders").items[0].path.ends_with("keep"));
        assert_eq!(list(&r, "emptyFolders").items[0].count, 3);
        assert!(list(&r, "zeroByte").items[0].path.ends_with("zero.bin"));
        assert_eq!(list(&r, "zeroByte").total, 1);
    }
}
