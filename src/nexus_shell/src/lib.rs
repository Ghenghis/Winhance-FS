//! Explorer's Windows 11 right-click menu entries of Winhance-FS (plan D7): "Open in Winhance-FS", "Search inside
//! with Winhance-FS" and "What changed here", on a folder and inside a folder. Windows 11's new menu shows only
//! entries of packaged apps, given as `IExplorerCommand` COM classes: this DLL serves the three classes the sparse
//! package of the Setup install declares (`extras/explorer/AppxManifest.xml`, which runs it in a COM surrogate,
//! dllhost.exe, not in Explorer).
//!
//! Choosing an entry hands the folder to Winhance-FS: to the running app on its pipe when it is open (no UAC prompt),
//! otherwise by starting `Winhance.exe --open "<folder>"` (or `--search-inside`, `--what-changed`) from the folder
//! this DLL is in. The app checks every request (`ExplorerLaunchRequest` in Winhance.Core): only these three
//! switches and a folder that exists. The classic menu (Show more options) has the same entries from the registry.

/// The three entries.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Verb {
    /// "Open in Winhance-FS".
    Open,
    /// "Search inside with Winhance-FS".
    SearchInside,
    /// "What changed here".
    WhatChanged,
}

/// The COM class ids, as in the package manifest (ExplorerPackageTests checks them).
pub const CLSID_OPEN: u128 = 0x027BC00E_930C_4CB9_8103_1762A17E0577;
/// See [`CLSID_OPEN`].
pub const CLSID_SEARCH_INSIDE: u128 = 0xA1CF7AA3_C875_47A4_A434_B520F0212BB5;
/// See [`CLSID_OPEN`].
pub const CLSID_WHAT_CHANGED: u128 = 0x45C3C7C5_6008_4503_BAD8_397A87C01284;

impl Verb {
    /// The verb a COM class id stands for.
    pub fn from_clsid(clsid: u128) -> Option<Verb> {
        match clsid {
            CLSID_OPEN => Some(Verb::Open),
            CLSID_SEARCH_INSIDE => Some(Verb::SearchInside),
            CLSID_WHAT_CHANGED => Some(Verb::WhatChanged),
            _ => None,
        }
    }

    /// The menu text (the same as the classic menu's, `ExplorerMenuEntry.TitleOf`).
    pub fn title(self) -> &'static str {
        match self {
            Verb::Open => "Open in Winhance-FS",
            Verb::SearchInside => "Search inside with Winhance-FS",
            Verb::WhatChanged => "What changed here",
        }
    }

    /// The command-line switch of Winhance.exe.
    pub fn switch(self) -> &'static str {
        match self {
            Verb::Open => "--open",
            Verb::SearchInside => "--search-inside",
            Verb::WhatChanged => "--what-changed",
        }
    }

    /// Whether the entry shows for `path`: a folder on disk; "Open" also for a drive.
    pub fn shows_for(self, path: &str) -> bool {
        !path.is_empty() && (self == Verb::Open || !is_drive_root(path))
    }
}

/// `C:\` (or `C:`).
pub fn is_drive_root(path: &str) -> bool {
    let b = path.as_bytes();
    (b.len() == 2 || (b.len() == 3 && (b[2] == b'\\' || b[2] == b'/')))
        && b[0].is_ascii_alphabetic()
        && b[1] == b':'
}

/// The arguments Winhance.exe is started with. A trailing backslash is doubled so that it does not escape the
/// closing quote (`"C:\\"` reads back as `C:\`).
pub fn arguments(verb: Verb, path: &str) -> String {
    let tail = if path.ends_with('\\') { "\\" } else { "" };
    format!("{} \"{path}{tail}\"", verb.switch())
}

/// The message written to the running app's pipe: the switch, a newline, the folder, a newline.
pub fn message(verb: Verb, path: &str) -> String {
    format!("{}\n{path}\n", verb.switch())
}

/// The running app's pipe in a Windows session (`ExplorerLaunchChannel` in the app makes it).
pub fn pipe_name(session: u32) -> String {
    format!(r"\\.\pipe\Winhance-FS.Explorer.{session}")
}

#[cfg(windows)]
mod com;

#[cfg(windows)]
pub use com::{DllCanUnloadNow, DllGetClassObject};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn each_class_id_is_one_entry() {
        assert_eq!(Verb::from_clsid(CLSID_OPEN), Some(Verb::Open));
        assert_eq!(
            Verb::from_clsid(CLSID_SEARCH_INSIDE),
            Some(Verb::SearchInside)
        );
        assert_eq!(
            Verb::from_clsid(CLSID_WHAT_CHANGED),
            Some(Verb::WhatChanged)
        );
        assert_eq!(Verb::from_clsid(0), None);
    }

    #[test]
    fn a_drive_shows_only_open() {
        assert!(Verb::Open.shows_for(r"C:\"));
        assert!(!Verb::SearchInside.shows_for(r"C:\"));
        assert!(!Verb::WhatChanged.shows_for("D:"));
        assert!(Verb::WhatChanged.shows_for(r"C:\Users"));
        assert!(
            !Verb::Open.shows_for(""),
            "not a folder on disk (This PC, a library)"
        );
    }

    #[test]
    fn the_arguments_survive_a_drive_root() {
        assert_eq!(arguments(Verb::Open, r"C:\"), r#"--open "C:\\""#);
        assert_eq!(
            arguments(Verb::SearchInside, r"C:\My Docs"),
            r#"--search-inside "C:\My Docs""#
        );
    }

    #[test]
    fn the_message_is_two_lines() {
        assert_eq!(
            message(Verb::WhatChanged, r"C:\x"),
            "--what-changed\nC:\\x\n"
        );
        assert_eq!(pipe_name(1), r"\\.\pipe\Winhance-FS.Explorer.1");
    }
}
