//! The COM side: three `IExplorerCommand` classes, their class factory, `DllGetClassObject` and `DllCanUnloadNow`.

use crate::{arguments, message, pipe_name, Verb};
use std::ffi::c_void;
use windows::core::{implement, w, Interface, Result, GUID, HRESULT, PCWSTR, PWSTR};
use windows::Win32::Foundation::{
    CloseHandle, BOOL, CLASS_E_CLASSNOTAVAILABLE, CLASS_E_NOAGGREGATION, E_FAIL, E_NOTIMPL,
    E_POINTER, GENERIC_WRITE, HMODULE, S_FALSE,
};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, WriteFile, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_NONE, OPEN_EXISTING,
};
use windows::Win32::System::Com::{CoTaskMemFree, IBindCtx, IClassFactory, IClassFactory_Impl};
use windows::Win32::System::LibraryLoader::{
    GetModuleFileNameW, GetModuleHandleExW, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
    GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
};
use windows::Win32::System::Pipes::WaitNamedPipeW;
use windows::Win32::System::RemoteDesktop::ProcessIdToSessionId;
use windows::Win32::System::Threading::GetCurrentProcessId;
use windows::Win32::UI::Shell::{
    IExplorerCommand, IExplorerCommand_Impl, IShellItemArray, SHStrDupW, ShellExecuteW,
    ECF_DEFAULT, ECS_ENABLED, ECS_HIDDEN, SIGDN_FILESYSPATH,
};
use windows::Win32::UI::WindowsAndMessaging::{AllowSetForegroundWindow, ASFW_ANY, SW_SHOWNORMAL};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// The folder of this DLL (the install folder, which also holds Winhance.exe).
fn own_folder() -> Option<std::path::PathBuf> {
    let mut module = HMODULE::default();
    // SAFETY: the address is a function of this DLL; the handle is not reference-counted (UNCHANGED_REFCOUNT).
    unsafe {
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            PCWSTR(own_folder as *const () as *const u16),
            &mut module,
        )
        .ok()?;
    }
    let mut buf = vec![0u16; 32_768];
    // SAFETY: the buffer is writable and its length is passed.
    let len = unsafe { GetModuleFileNameW(module, &mut buf) } as usize;
    if len == 0 || len >= buf.len() {
        return None;
    }
    let path = std::path::PathBuf::from(String::from_utf16_lossy(&buf[..len]));
    path.parent().map(|p| p.to_path_buf())
}

/// The file-system path of the first selected item, or None (nothing selected, or not a folder on disk).
fn first_path(items: Option<&IShellItemArray>) -> Option<String> {
    let items = items?;
    // SAFETY: plain COM calls on a live array; the returned string is freed with CoTaskMemFree.
    unsafe {
        if items.GetCount().ok()? == 0 {
            return None;
        }
        let item = items.GetItemAt(0).ok()?;
        let name = item.GetDisplayName(SIGDN_FILESYSPATH).ok()?;
        let text = name.to_string().ok();
        CoTaskMemFree(Some(name.0 as *const c_void));
        text
    }
}

/// Hands the request to the running Winhance-FS on its pipe. False when it is not running (or did not answer).
fn send_to_running_app(verb: Verb, path: &str) -> bool {
    let mut session = 0u32;
    // SAFETY: plain call with a valid out pointer.
    if unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session) }.is_err() {
        return false;
    }
    let name = wide(&pipe_name(session));
    for attempt in 0..2 {
        // SAFETY: the name is a NUL-terminated wide string; the handle is closed below.
        let handle = unsafe {
            CreateFileW(
                PCWSTR(name.as_ptr()),
                GENERIC_WRITE.0,
                FILE_SHARE_NONE,
                None,
                OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES(0),
                None,
            )
        };
        match handle {
            Ok(handle) => {
                // The app brings its window to the front: let it.
                // SAFETY: plain calls; the handle is open.
                unsafe {
                    let _ = AllowSetForegroundWindow(ASFW_ANY);
                    let bytes = message(verb, path).into_bytes();
                    let mut written = 0u32;
                    let ok = WriteFile(handle, Some(&bytes), Some(&mut written), None).is_ok()
                        && written as usize == bytes.len();
                    let _ = CloseHandle(handle);
                    return ok;
                }
            }
            Err(_) if attempt == 0 => {
                // Busy with another request, or not there: wait a little once.
                // SAFETY: NUL-terminated name.
                if !unsafe { WaitNamedPipeW(PCWSTR(name.as_ptr()), 2000) }.as_bool() {
                    return false;
                }
            }
            Err(_) => return false,
        }
    }
    false
}

/// Starts Winhance.exe (beside this DLL) with the request. It asks for administrator rights (UAC), as always.
fn start_app(verb: Verb, path: &str) -> Result<()> {
    let folder = own_folder().ok_or_else(|| windows::core::Error::from(E_FAIL))?;
    let exe = wide(&folder.join("Winhance.exe").to_string_lossy());
    let args = wide(&arguments(verb, path));
    let dir = wide(&folder.to_string_lossy());
    // SAFETY: NUL-terminated wide strings that outlive the call.
    let result = unsafe {
        ShellExecuteW(
            None,
            w!("open"),
            PCWSTR(exe.as_ptr()),
            PCWSTR(args.as_ptr()),
            PCWSTR(dir.as_ptr()),
            SW_SHOWNORMAL,
        )
    };
    // ShellExecute returns a value above 32 on success.
    if result.0 as isize > 32 {
        Ok(())
    } else {
        Err(E_FAIL.into())
    }
}

fn dup(text: &str) -> Result<PWSTR> {
    let w = wide(text);
    // SAFETY: NUL-terminated; the shell frees the copy.
    unsafe { SHStrDupW(PCWSTR(w.as_ptr())) }
}

#[implement(IExplorerCommand)]
struct Command {
    verb: Verb,
}

impl IExplorerCommand_Impl for Command_Impl {
    fn GetTitle(&self, _items: Option<&IShellItemArray>) -> Result<PWSTR> {
        dup(self.verb.title())
    }

    fn GetIcon(&self, _items: Option<&IShellItemArray>) -> Result<PWSTR> {
        let folder = own_folder().ok_or_else(|| windows::core::Error::from(E_FAIL))?;
        dup(&format!(
            "{},0",
            folder.join("Winhance.exe").to_string_lossy()
        ))
    }

    fn GetToolTip(&self, _items: Option<&IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetCanonicalName(&self) -> Result<GUID> {
        Ok(GUID::from_u128(match self.verb {
            Verb::Open => crate::CLSID_OPEN,
            Verb::SearchInside => crate::CLSID_SEARCH_INSIDE,
            Verb::WhatChanged => crate::CLSID_WHAT_CHANGED,
        }))
    }

    fn GetState(&self, items: Option<&IShellItemArray>, _ok_to_be_slow: BOOL) -> Result<u32> {
        // Without an item (inside a folder, on some builds) the entry shows; choosing it then does nothing.
        let shows = match items {
            None => true,
            Some(_) => first_path(items).is_some_and(|p| self.verb.shows_for(&p)),
        };
        Ok(if shows {
            ECS_ENABLED.0 as u32
        } else {
            ECS_HIDDEN.0 as u32
        })
    }

    fn Invoke(&self, items: Option<&IShellItemArray>, _bind: Option<&IBindCtx>) -> Result<()> {
        let Some(path) = first_path(items).filter(|p| self.verb.shows_for(p)) else {
            return Ok(());
        };
        if send_to_running_app(self.verb, &path) {
            return Ok(());
        }
        start_app(self.verb, &path)
    }

    fn GetFlags(&self) -> Result<u32> {
        Ok(ECF_DEFAULT.0 as u32)
    }

    fn EnumSubCommands(&self) -> Result<windows::Win32::UI::Shell::IEnumExplorerCommand> {
        Err(E_NOTIMPL.into())
    }
}

#[implement(IClassFactory)]
struct Factory {
    verb: Verb,
}

impl IClassFactory_Impl for Factory_Impl {
    fn CreateInstance(
        &self,
        outer: Option<&windows::core::IUnknown>,
        iid: *const GUID,
        object: *mut *mut c_void,
    ) -> Result<()> {
        if object.is_null() || iid.is_null() {
            return Err(E_POINTER.into());
        }
        // SAFETY: checked for null above; COM hands valid pointers.
        unsafe { *object = std::ptr::null_mut() };
        if outer.is_some() {
            return Err(CLASS_E_NOAGGREGATION.into());
        }
        let command: IExplorerCommand = Command { verb: self.verb }.into();
        // SAFETY: valid interface id and out pointer.
        unsafe { command.query(iid, object).ok() }
    }

    fn LockServer(&self, _lock: BOOL) -> Result<()> {
        Ok(())
    }
}

/// COM entry point: the class factory of one of the three menu entries.
///
/// # Safety
/// Called by COM with a valid class id, interface id and out pointer.
#[no_mangle]
pub unsafe extern "system" fn DllGetClassObject(
    clsid: *const GUID,
    iid: *const GUID,
    object: *mut *mut c_void,
) -> HRESULT {
    if clsid.is_null() || iid.is_null() || object.is_null() {
        return E_POINTER;
    }
    *object = std::ptr::null_mut();
    let Some(verb) = Verb::from_clsid((*clsid).to_u128()) else {
        return CLASS_E_CLASSNOTAVAILABLE;
    };
    let factory: IClassFactory = Factory { verb }.into();
    factory.query(iid, object)
}

/// COM entry point: the DLL stays loaded while the surrogate runs (it is small).
#[no_mangle]
pub extern "system" fn DllCanUnloadNow() -> HRESULT {
    S_FALSE
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED};
    use windows::Win32::UI::Shell::{
        IShellItem, SHCreateItemFromParsingName, SHCreateShellItemArrayFromShellItem,
    };

    fn command(clsid: u128) -> IExplorerCommand {
        let mut factory: *mut c_void = std::ptr::null_mut();
        // SAFETY: valid pointers to locals.
        let hr = unsafe {
            DllGetClassObject(&GUID::from_u128(clsid), &IClassFactory::IID, &mut factory)
        };
        assert!(hr.is_ok(), "{hr:?}");
        // SAFETY: DllGetClassObject returned an IClassFactory with one reference.
        let factory = unsafe { IClassFactory::from_raw(factory) };
        // SAFETY: plain COM call.
        unsafe {
            factory.CreateInstance::<Option<&windows::core::IUnknown>, IExplorerCommand>(None)
        }
        .expect("an IExplorerCommand")
    }

    fn items(path: &str) -> IShellItemArray {
        let w = wide(path);
        // SAFETY: NUL-terminated path; plain shell calls.
        unsafe {
            let item: IShellItem = SHCreateItemFromParsingName(PCWSTR(w.as_ptr()), None).unwrap();
            SHCreateShellItemArrayFromShellItem(&item).unwrap()
        }
    }

    fn text(p: PWSTR) -> String {
        // SAFETY: the string came from SHStrDupW and is freed here.
        unsafe {
            let s = p.to_string().unwrap();
            CoTaskMemFree(Some(p.0 as *const c_void));
            s
        }
    }

    /// The DLL as Explorer uses it, loaded in this process (nothing is registered): each class gives its entry,
    /// shown on a folder; on a drive only "Open" shows. Choosing an entry (Invoke) is not called: it would start
    /// the app.
    #[test]
    fn the_classes_give_the_three_entries() {
        // SAFETY: balanced with CoUninitialize below.
        let _ = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
        {
            let folder = std::env::temp_dir();
            let folder = folder.to_string_lossy();
            for (clsid, title) in [
                (crate::CLSID_OPEN, "Open in Winhance-FS"),
                (crate::CLSID_SEARCH_INSIDE, "Search inside with Winhance-FS"),
                (crate::CLSID_WHAT_CHANGED, "What changed here"),
            ] {
                let cmd = command(clsid);
                // SAFETY: plain COM calls on a live object.
                unsafe {
                    assert_eq!(text(cmd.GetTitle(None).unwrap()), title);
                    assert_eq!(cmd.GetCanonicalName().unwrap(), GUID::from_u128(clsid));
                    assert_eq!(
                        cmd.GetState(&items(&folder), false).unwrap(),
                        ECS_ENABLED.0 as u32
                    );
                    let on_drive = cmd.GetState(&items(r"C:\"), false).unwrap();
                    let expected = if clsid == crate::CLSID_OPEN {
                        ECS_ENABLED
                    } else {
                        ECS_HIDDEN
                    };
                    assert_eq!(on_drive, expected.0 as u32, "{title} on a drive");
                    assert!(text(cmd.GetIcon(None).unwrap()).ends_with("Winhance.exe,0"));
                }
            }

            let mut factory: *mut c_void = std::ptr::null_mut();
            // SAFETY: valid pointers to locals.
            let hr = unsafe {
                DllGetClassObject(&GUID::from_u128(1), &IClassFactory::IID, &mut factory)
            };
            assert_eq!(hr, CLASS_E_CLASSNOTAVAILABLE);
            assert!(factory.is_null());
        }
        // SAFETY: balances CoInitializeEx.
        unsafe { CoUninitialize() };
    }
}
