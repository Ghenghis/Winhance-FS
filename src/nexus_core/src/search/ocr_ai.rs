//! Plan D1: Windows' newer text recognition (`Microsoft.Windows.AI.Imaging.TextRecognizer`, Copilot+ PCs), used
//! instead of the OCR engine built into Windows (Windows.Media.Ocr, [`super::ocr`]) when this PC has it.
//!
//! It is part of the Windows App SDK, not of Windows, and Windows lets only an app with package identity that declares
//! the `systemAIModels` capability use it. Winhance-FS gets that identity from the sparse package its Setup registers
//! on Windows 11 (`extras/explorer/AppxManifest.xml`, owner decision 2026-12-12); portable copies have none. Each
//! condition is checked in turn, once per process, and the first one that fails is the reason reported (the content
//! index status shows it next to the engine in use):
//!
//! 1. a 64-bit processor (x64 or ARM64): the Windows App SDK has no 32-bit AI APIs;
//! 2. not turned off for a test (`WINHANCE_OCR_ENGINE=classic`);
//! 3. package identity (`GetCurrentPackageFullName`);
//! 4. the Windows App SDK runtime installed: its framework package is added to this process with Windows 11's dynamic
//!    dependency API (kernelbase `TryCreatePackageDependency`, `AddPackageDependency`, looked up at run time so the
//!    engine still loads on Windows 10);
//! 5. `TextRecognizer::GetReadyState()` is `Ready`. The model is never downloaded (`EnsureReadyAsync` is not called:
//!    whether the app may download OCR models is the owner's open decision 3); Windows installs it on Copilot+ PCs.
//!
//! Every failure falls back silently to Windows.Media.Ocr; a picture the newer engine cannot read is read with the
//! classic one. The newer engine reads every language it knows by itself: the OCR language picked in the app applies to
//! the classic engine only.

/// Why the newer engine is not used.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Unavailable {
    /// 32-bit Winhance-FS.
    Processor,
    /// `WINHANCE_OCR_ENGINE=classic`.
    TurnedOff,
    /// No package identity (portable copy, Windows 10, or the Setup's package not registered).
    NoIdentity,
    /// The Windows App SDK runtime is not installed (or could not be added to the process).
    NoRuntime,
    /// Windows has no such engine on this PC (not a Copilot+ PC), or Windows says it is not supported here.
    NotOnThisPc,
    /// The engine is there but its model is not installed yet (Windows Update installs it).
    NotReady,
    /// Turned off by the user in Windows' settings.
    DisabledByUser,
    /// It said ready but could not be started.
    Failed,
}

impl Unavailable {
    /// The reason, for the status line.
    pub fn reason(self) -> &'static str {
        match self {
            Unavailable::Processor => "not available to 32-bit programs",
            Unavailable::TurnedOff => "turned off (WINHANCE_OCR_ENGINE=classic)",
            Unavailable::NoIdentity => {
                "needs the Setup install of Winhance-FS on Windows 11 (package identity)"
            }
            Unavailable::NoRuntime => "the Windows App SDK runtime is not installed",
            Unavailable::NotOnThisPc => "not on this PC (it needs a Copilot+ PC)",
            Unavailable::NotReady => "its model is not installed yet (Windows Update installs it)",
            Unavailable::DisabledByUser => "turned off in Windows' settings",
            Unavailable::Failed => "it could not be started",
        }
    }
}

/// `Microsoft.Windows.AI.AIFeatureReadyState`: Ready, NotReady, NotSupportedOnCurrentSystem, DisabledByUser.
const READY: i32 = 0;
const NOT_READY: i32 = 1;
const DISABLED_BY_USER: i32 = 3;

/// The selection: each check runs only when the ones before it passed (so nothing is loaded or asked for in a
/// portable copy). `ready` is the engine's ready state, None when it could not be asked (no such engine).
pub fn choose(
    processor: bool,
    turned_off: bool,
    identity: impl FnOnce() -> bool,
    runtime: impl FnOnce() -> bool,
    ready: impl FnOnce() -> Option<i32>,
) -> Result<(), Unavailable> {
    if !processor {
        return Err(Unavailable::Processor);
    }
    if turned_off {
        return Err(Unavailable::TurnedOff);
    }
    if !identity() {
        return Err(Unavailable::NoIdentity);
    }
    if !runtime() {
        return Err(Unavailable::NoRuntime);
    }
    match ready() {
        Some(READY) => Ok(()),
        Some(NOT_READY) => Err(Unavailable::NotReady),
        Some(DISABLED_BY_USER) => Err(Unavailable::DisabledByUser),
        _ => Err(Unavailable::NotOnThisPc),
    }
}

/// Whether `WINHANCE_OCR_ENGINE=classic` keeps the classic engine (to compare the two on a Copilot+ PC).
fn turned_off() -> bool {
    std::env::var("WINHANCE_OCR_ENGINE").is_ok_and(|v| v.trim().eq_ignore_ascii_case("classic"))
}

/// The Windows App SDK runtimes tried, newest first (2.x has one framework per major version, 1.x one per minor).
pub const RUNTIMES: [&str; 3] = [
    "Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe",
    "Microsoft.WindowsAppRuntime.1.8_8wekyb3d8bbwe",
    "Microsoft.WindowsAppRuntime.1.7_8wekyb3d8bbwe",
];

#[cfg(windows)]
mod imp {
    use super::super::windows_ai::Graphics::Imaging::ImageBuffer;
    use super::super::windows_ai::Windows::AI::Imaging::TextRecognizer;
    use super::Unavailable;
    use std::ffi::c_void;
    use std::sync::OnceLock;
    use windows::core::{s, w, HRESULT, PCWSTR, PWSTR};
    use windows::Graphics::Imaging::SoftwareBitmap;
    use windows::Win32::Foundation::{APPMODEL_ERROR_NO_PACKAGE, ERROR_INSUFFICIENT_BUFFER};
    use windows::Win32::Storage::Packaging::Appx::GetCurrentPackageFullName;
    use windows::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
    use windows::Win32::System::Memory::{GetProcessHeap, HeapFree, HEAP_FLAGS};

    static ENGINE: OnceLock<Result<TextRecognizer, Unavailable>> = OnceLock::new();

    fn engine() -> &'static Result<TextRecognizer, Unavailable> {
        ENGINE.get_or_init(|| {
            super::super::ocr::init_winrt();
            super::choose(
                cfg!(any(target_arch = "x86_64", target_arch = "aarch64")),
                super::turned_off(),
                has_identity,
                add_runtime,
                ready_state,
            )?;
            TextRecognizer::CreateAsync()
                .and_then(|op| op.get())
                .map_err(|_| Unavailable::Failed)
        })
    }

    /// Whether the newer engine reads pictures in this process (checked once).
    pub fn status() -> Result<(), Unavailable> {
        engine().as_ref().map(|_| ()).map_err(|e| *e)
    }

    /// The text of a picture, read with the newer engine (one line of text per line).
    pub fn recognize(bitmap: &SoftwareBitmap) -> Result<String, String> {
        let recognizer = engine()
            .as_ref()
            .map_err(|e| format!("Windows AI text recognition: {}", e.reason()))?;
        let buffer = ImageBuffer::CreateForSoftwareBitmap(bitmap)
            .map_err(|e| format!("Windows AI text recognition: {}", e.message()))?;
        let result = recognizer
            .RecognizeTextFromImage(&buffer)
            .map_err(|e| format!("Windows AI text recognition failed: {}", e.message()))?;
        let mut text = String::new();
        if let Ok(lines) = result.Lines() {
            for line in lines.iter().flatten() {
                if let Ok(t) = line.Text() {
                    text.push_str(&t.to_string_lossy());
                    text.push('\n');
                }
            }
        }
        Ok(text)
    }

    fn has_identity() -> bool {
        let mut len = 0u32;
        // SAFETY: asking for the length only (null buffer).
        let err = unsafe { GetCurrentPackageFullName(&mut len, PWSTR::null()) };
        err != APPMODEL_ERROR_NO_PACKAGE && (err.is_ok() || err == ERROR_INSUFFICIENT_BUFFER)
    }

    /// `TryCreatePackageDependency` (Windows 11 kernelbase).
    type TryCreate = unsafe extern "system" fn(
        user: *mut c_void,
        family: PCWSTR,
        min_version: u64,
        architectures: i32,
        lifetime: i32,
        lifetime_artifact: PCWSTR,
        options: i32,
        id: *mut PWSTR,
    ) -> HRESULT;

    /// `AddPackageDependency` (Windows 11 kernelbase).
    type Add = unsafe extern "system" fn(
        id: PCWSTR,
        rank: i32,
        options: i32,
        context: *mut *mut c_void,
        full_name: *mut PWSTR,
    ) -> HRESULT;

    /// PackageDependencyProcessorArchitectures: Neutral (1) and this process's processor.
    const ARCHITECTURES: i32 = if cfg!(target_arch = "aarch64") {
        0x1 | 0x10
    } else {
        0x1 | 0x4
    };

    fn free(p: PWSTR) {
        if !p.is_null() {
            // SAFETY: the dynamic dependency API allocates its strings on the process heap.
            unsafe {
                let _ = HeapFree(
                    GetProcessHeap().unwrap_or_default(),
                    HEAP_FLAGS(0),
                    Some(p.0 as *const c_void),
                );
            }
        }
    }

    /// Adds the newest installed Windows App SDK runtime to this process (for the rest of its life).
    fn add_runtime() -> bool {
        // SAFETY: kernelbase is loaded in every process; the names are NUL-terminated; the functions, when found,
        // have the documented signatures above.
        unsafe {
            let Ok(kernelbase) = GetModuleHandleW(w!("kernelbase.dll")) else {
                return false;
            };
            let (Some(try_create), Some(add)) = (
                GetProcAddress(kernelbase, s!("TryCreatePackageDependency")),
                GetProcAddress(kernelbase, s!("AddPackageDependency")),
            ) else {
                return false; // Windows 10: no dynamic dependencies in Windows itself
            };
            let try_create: TryCreate = std::mem::transmute(try_create);
            let add: Add = std::mem::transmute(add);
            for family in super::RUNTIMES {
                let family: Vec<u16> = family.encode_utf16().chain(Some(0)).collect();
                let mut id = PWSTR::null();
                // Process lifetime (0), no options: fails when no such runtime is installed.
                let created = try_create(
                    std::ptr::null_mut(),
                    PCWSTR(family.as_ptr()),
                    0,
                    ARCHITECTURES,
                    0,
                    PCWSTR::null(),
                    0,
                    &mut id,
                );
                if created.is_err() || id.is_null() {
                    continue;
                }
                let mut context = std::ptr::null_mut();
                let mut full_name = PWSTR::null();
                let added = add(PCWSTR(id.0), 0, 0, &mut context, &mut full_name);
                free(full_name);
                free(id);
                if added.is_ok() {
                    return true;
                }
            }
            false
        }
    }

    fn ready_state() -> Option<i32> {
        TextRecognizer::GetReadyState().ok().map(|s| s.0)
    }
}

#[cfg(windows)]
pub use imp::{recognize, status};

/// Not Windows: never available.
#[cfg(not(windows))]
pub fn status() -> Result<(), Unavailable> {
    Err(Unavailable::NotOnThisPc)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;

    fn never<T>() -> T {
        panic!("not asked: an earlier condition failed")
    }

    #[test]
    fn the_newer_engine_needs_every_condition_in_turn() {
        assert_eq!(
            choose(true, false, || true, || true, || Some(0)),
            Ok(()),
            "a Copilot+ PC with the Setup install"
        );
        assert_eq!(
            choose(false, false, never, never, never),
            Err(Unavailable::Processor)
        );
        assert_eq!(
            choose(true, true, never, never, never),
            Err(Unavailable::TurnedOff)
        );
        assert_eq!(
            choose(true, false, || false, never, never),
            Err(Unavailable::NoIdentity),
            "a portable copy: nothing else is asked"
        );
        assert_eq!(
            choose(true, false, || true, || false, never),
            Err(Unavailable::NoRuntime)
        );
        assert_eq!(
            choose(true, false, || true, || true, || None),
            Err(Unavailable::NotOnThisPc)
        );
        assert_eq!(
            choose(true, false, || true, || true, || Some(1)),
            Err(Unavailable::NotReady)
        );
        assert_eq!(
            choose(true, false, || true, || true, || Some(2)),
            Err(Unavailable::NotOnThisPc)
        );
        assert_eq!(
            choose(true, false, || true, || true, || Some(3)),
            Err(Unavailable::DisabledByUser)
        );
    }

    #[test]
    fn each_check_runs_once_and_in_order() {
        let order = Cell::new(0);
        let step = |n: i32| {
            assert_eq!(order.get(), n - 1, "step {n} in order");
            order.set(n);
        };
        let _ = choose(
            true,
            false,
            || {
                step(1);
                true
            },
            || {
                step(2);
                true
            },
            || {
                step(3);
                Some(0)
            },
        );
        assert_eq!(order.get(), 3);
    }

    /// On this PC (a test process has no package identity) the classic engine is used, and the reason says why.
    #[test]
    fn without_package_identity_the_classic_engine_is_used() {
        if cfg!(not(any(target_arch = "x86_64", target_arch = "aarch64"))) {
            assert_eq!(status(), Err(Unavailable::Processor));
            return;
        }
        let s = status();
        assert!(
            matches!(
                s,
                Err(Unavailable::NoIdentity | Unavailable::TurnedOff | Unavailable::NotOnThisPc)
            ),
            "{s:?}"
        );
    }
}
