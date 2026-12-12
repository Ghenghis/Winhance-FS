"""G0 check (mode cq): no automatic feature opens a window or asks a question while it works.

Owner rule G0 (2026-12-05): Autopilot and every background job run hidden and silent: no popups, no console windows, no
questions. This section turns the automatic features on for one run of the app (a normal sweep keeps most of them off),
asks the ones that have a "Run now" for a run at once, lets everything run for a few minutes, and watches every
top-level window of Winhance and of any process it starts. Passing means: the only visible window is the main window,
the tray companion's window (G15) exists and is never shown, and no dialog, console or other window appeared.

What it changes stays the sweep's own: every feature's state file points into the sweep's folder (set in e2e.py and
below). Downloads tidy (it moves files) and Self-maintenance (it clears the user's own old Winhance logs) stay off;
Autopilot rules only watch during their first day, so nothing is acted on.

usage: python e2e.py cq          (WINHANCE_CQ_MINUTES sets how long it watches; 4 by default)
"""
import ctypes
import ctypes.wintypes as wt
import os
import time

MINUTES = float(os.environ.get('WINHANCE_CQ_MINUTES', '4'))

# Background features a sweep keeps off, turned on for this check (each reads only, or writes only the sweep's files).
ON_FOR_THIS_CHECK = (
    'WINHANCE_CONTENT_AUTOUPDATE', 'WINHANCE_DUPLICATE_WATCH', 'WINHANCE_DELETED_WATCH', 'WINHANCE_SPACE_WATCH',
    'WINHANCE_FOREGROUND_BOOST', 'WINHANCE_WEEKLY_REPORT', 'WINHANCE_TRIPWIRE', 'WINHANCE_STARTUP_WATCH',
    'WINHANCE_AUTOPILOT', 'WINHANCE_HEALTH_WATCH', 'WINHANCE_INDEX_GUARD',
)

# Never turned on here: Downloads tidy moves the user's files; Self-maintenance clears the user's old Winhance logs.
STAYS_OFF = ('WINHANCE_DOWNLOADS_TIDY', 'WINHANCE_SELF_MAINTENANCE')

# The features the Automatic page can run at once (the others run on their own timers during the watch).
RUN_NOW = ('Health watch',)

user32 = ctypes.WinDLL('user32', use_last_error=True)
kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
WNDENUMPROC = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
user32.EnumWindows.argtypes = [WNDENUMPROC, wt.LPARAM]
user32.GetWindowThreadProcessId.argtypes = [wt.HWND, ctypes.POINTER(wt.DWORD)]
user32.GetWindowTextW.argtypes = [wt.HWND, wt.LPWSTR, ctypes.c_int]
user32.GetClassNameW.argtypes = [wt.HWND, wt.LPWSTR, ctypes.c_int]
user32.IsWindowVisible.argtypes = [wt.HWND]
user32.IsIconic.argtypes = [wt.HWND]
user32.GetWindowLongW.argtypes = [wt.HWND, ctypes.c_int]
user32.GetWindowLongW.restype = ctypes.c_long

GWL_STYLE, GWL_EXSTYLE = -16, -20
WS_CAPTION = 0x00C00000
WS_EX_NOACTIVATE = 0x08000000
WS_EX_TOOLWINDOW = 0x00000080
TH32CS_SNAPPROCESS = 0x2


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [('dwSize', wt.DWORD), ('cntUsage', wt.DWORD), ('th32ProcessID', wt.DWORD),
                ('th32DefaultHeapID', ctypes.c_size_t), ('th32ModuleID', wt.DWORD), ('cntThreads', wt.DWORD),
                ('th32ParentProcessID', wt.DWORD), ('pcPriClassBase', ctypes.c_long), ('dwFlags', wt.DWORD),
                ('szExeFile', ctypes.c_wchar * 260)]


kernel32.CreateToolhelp32Snapshot.restype = wt.HANDLE
kernel32.Process32FirstW.argtypes = [wt.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
kernel32.Process32NextW.argtypes = [wt.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]


def processes():
    """(pid, parent pid, exe name) of every process."""
    snap = kernel32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    found = []
    entry = PROCESSENTRY32W()
    entry.dwSize = ctypes.sizeof(PROCESSENTRY32W)
    try:
        ok = kernel32.Process32FirstW(snap, ctypes.byref(entry))
        while ok:
            found.append((entry.th32ProcessID, entry.th32ParentProcessID, entry.szExeFile))
            ok = kernel32.Process32NextW(snap, ctypes.byref(entry))
    finally:
        kernel32.CloseHandle(snap)
    return found


def winhance_family():
    """Winhance's process IDs and every process started under them (a console a job would open belongs to one)."""
    procs = processes()
    roots = {pid for pid, _, exe in procs if exe.lower() == 'winhance.exe'}
    family = set(roots)
    grew = True
    while grew:
        grew = False
        for pid, parent, _ in procs:
            if parent in family and pid not in family:
                family.add(pid)
                grew = True
    return roots, family


def top_windows(pids):
    """Every top-level window of the given processes: (hwnd, pid, class, title, visible, minimized, style, exstyle)."""
    found = []

    def each(hwnd, _):
        pid = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids:
            cls = ctypes.create_unicode_buffer(256)
            title = ctypes.create_unicode_buffer(512)
            user32.GetClassNameW(hwnd, cls, 256)
            user32.GetWindowTextW(hwnd, title, 512)
            found.append((int(hwnd or 0), pid.value, cls.value, title.value, bool(user32.IsWindowVisible(hwnd)),
                          bool(user32.IsIconic(hwnd)), user32.GetWindowLongW(hwnd, GWL_STYLE) & 0xFFFFFFFF,
                          user32.GetWindowLongW(hwnd, GWL_EXSTYLE) & 0xFFFFFFFF))
        return True

    user32.EnumWindows(WNDENUMPROC(each), 0)
    return found


def is_window_a_person_sees(w):
    """A visible window that takes focus: a window or a dialog. WPF tooltips and drop-downs (no-activate popups) are
    not counted: they come from the mouse, not from background work."""
    _, _, cls, _, visible, _, _, exstyle = w
    return visible and not (exstyle & WS_EX_NOACTIVATE) and cls != 'tooltips_class32'


def describe(w):
    hwnd, pid, cls, title, visible, minimized, style, exstyle = w
    return f'{title or "(no title)"} [{cls}, pid {pid}, hwnd {hwnd:#x}{", dialog" if cls == "#32770" else ""}]'


def install(e2e):
    check, ps = e2e.check, e2e.ps

    def complete_quiet():
        saved = {k: os.environ.get(k) for k in ON_FOR_THIS_CHECK + STAYS_OFF}
        try:
            for k in ON_FOR_THIS_CHECK:
                os.environ[k] = '1'
            for k in STAYS_OFF:
                os.environ[k] = '0'
            os.environ.setdefault('WINHANCE_TRIPWIRE_LOG', os.path.join(e2e._E2E_DIR, 'tripwire.json'))
            os.environ.setdefault('WINHANCE_FOREGROUND_BOOST_FILE', os.path.join(e2e._E2E_DIR, 'foreground-boost.json'))
            # A fresh switchboard: every automatic feature (and the tray icon) is on.
            switches = os.environ.get('WINHANCE_AUTOMATIC_FILE')
            if switches and os.path.exists(switches):
                os.remove(switches)
            e2e.restart_app()

            roots, family = winhance_family()
            check('Winhance is running for the quiet check', bool(roots), sorted(roots))
            start = [w for w in top_windows(family) if is_window_a_person_sees(w)]
            main = [w for w in start if 'Winhance' in w[3]]
            check('at the start the only window is the main window (G0)', len(start) == 1 and len(main) == 1,
                  '; '.join(describe(w) for w in start))
            main_hwnd = main[0][0] if main else None

            # The features with a "Run now" run at once; the others run by their own timers while we watch.
            ps('uia.ps1', '-Action', 'click', '-Name', 'Automatic')
            time.sleep(3)
            for name in RUN_NOW:
                out = ps('uia.ps1', '-Action', 'click', '-Name', f'Run now: {name}')
                check(f'Run now asked of {name}', 'invoked' in out, out)

            seen = {}
            tray_seen = False
            tray_shown = []
            end = time.time() + MINUTES * 60
            while time.time() < end:
                roots, family = winhance_family()
                for w in top_windows(family):
                    if w[3] == 'Winhance tray':
                        tray_seen = True
                        if w[4]:
                            tray_shown.append(describe(w))
                        continue
                    if w[0] != main_hwnd and is_window_a_person_sees(w):
                        seen.setdefault(w[0], describe(w))
                time.sleep(2)

            check(f'no window, dialog or console appeared in {MINUTES:g} minutes of automatic work (G0)', not seen,
                  ' || '.join(seen.values())[:400])
            check('the tray companion is there and its window is never shown (G15)', tray_seen and not tray_shown,
                  'not found' if not tray_seen else '; '.join(tray_shown))
            alive = [w for w in top_windows(winhance_family()[1]) if w[0] == main_hwnd]
            check('the main window is still there and was not closed or replaced', bool(alive))
            e2e.shot('cq-after-quiet-run')
        finally:
            for k, v in saved.items():
                if v is None:
                    os.environ.pop(k, None)
                else:
                    os.environ[k] = v

    return [complete_quiet]
