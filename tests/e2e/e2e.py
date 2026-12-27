"""Winhance end-to-end sweep harness.

Drives the real app through UI Automation (PowerShell helpers next to this file) against a throwaway sandbox in
C:/Temp/fmtest and verifies every result on disk. Never touches system settings: the non-File-Manager pages are
only navigated to and screenshotted; nothing on them is clicked.

usage: python e2e.py <sweep-name>
"""
import os, sys, time, shutil, subprocess, glob, re, ctypes

SWEEP = sys.argv[1] if len(sys.argv) > 1 else 'sweep'
# Results can quote app text (✓, accents): never let the console's code page stop a sweep.
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
W = os.path.dirname(os.path.abspath(__file__)).replace('\\', '/')
SB = r'C:\Temp\fmtest'
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
# WINHANCE_E2E_EXE runs a sweep on another build, such as the release candidate's files (plan Phase F gate).
EXE = os.environ.get('WINHANCE_E2E_EXE') or os.path.join(REPO, 'src', 'Winhance.WPF', 'bin', 'Debug', 'net9.0-windows', 'Winhance.exe')
SHOTS = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', SWEEP)
LOGDIR = r'C:\ProgramData\Winhance\Logs'
os.makedirs(SHOTS, exist_ok=True)
# The app under test keeps its own content index (Search > Inside files), never the user's.
os.environ['WINHANCE_CONTENT_INDEX'] = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', 'content-index.bin')
os.environ['WINHANCE_CONTENT_AUTOUPDATE'] = '0'  # sweeps build the content index themselves
# Plan D11: a search-by-meaning model is looked for (and could only be downloaded) in the sweep's own folder, never
# the user's %LOCALAPPDATA%\Winhance\models. The cm mode begins with the switch as a new user has it (off).
os.environ['WINHANCE_MODELS_DIR'] = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', 'models')
if SWEEP == 'cm':
    _switch = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', 'content-index.meaning.json')
    if os.path.exists(_switch):
        os.remove(_switch)
os.environ['WINHANCE_DUPLICATE_WATCH'] = '0'  # no Downloads watching (or notices) during a sweep
os.environ['WINHANCE_DELETED_WATCH'] = '0'  # no automatic deleted-file check during a sweep (Z8)
os.environ['WINHANCE_SEARCH_ALERTS'] = '0'  # no saved-search notices during a sweep (D13)
# What Space watch (Z5) and Duplicate watch (Z6) keep is the sweep's own in every mode, never the user's: Space watch
# saves its drive readings and notice times, and opening the Duplicate Finder prunes (and saves) the list.
_E2E_DIR = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e')
os.environ['WINHANCE_SPACE_HISTORY'] = os.path.join(_E2E_DIR, 'space-history.json')
# The Drive Atlas's all-drives history (H4) and space timeline readings (H7) are the sweep's own too.
os.environ['WINHANCE_DRIVE_WEEKS'] = os.path.join(_E2E_DIR, 'drive-weeks.json')
os.environ['WINHANCE_SPACE_TIMELINE_FILE'] = os.path.join(_E2E_DIR, 'space-timeline.json')
os.environ['WINHANCE_SPACE_TIMELINE'] = '0'  # no daily timeline round during a sweep (the Atlas reads it on demand)
_dup = os.path.join(_E2E_DIR, 'duplicate-watch')
os.makedirs(_dup, exist_ok=True)
_dup_list = os.path.join(_dup, 'list.json')
os.environ['WINHANCE_DUPLICATE_WATCH_FILE'] = _dup_list
# Two v21 checks need more: Space watch running, and one found copy listed. Only the v21 mode sets that up; every
# other sweep (the full one too) keeps Space watch off and the list empty, and e2e_v21 leaves those two checks out.
V21_PREPARED = SWEEP == 'v21'
if not V21_PREPARED:
    os.environ['WINHANCE_SPACE_WATCH'] = '0'  # no drive-filling or folder-growth notices during a sweep (Z5)
    if os.path.exists(_dup_list):
        os.remove(_dup_list)  # left by a v21 run: an empty list shows no section
else:
    # Duplicate watch's section shows only when it has found something: one found copy, both files there and as
    # recorded (same size and write time), so the entry is not pruned as gone or changed.
    import json
    _content = b'%PDF-1.4 e2e duplicate watch ' * 400
    _stamp = int(time.time())
    for _n in ('report-download.pdf', 'report-original.pdf'):
        with open(os.path.join(_dup, _n), 'wb') as _fh:
            _fh.write(_content)
        os.utime(os.path.join(_dup, _n), (_stamp, _stamp))
    _now = time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime(_stamp))
    with open(_dup_list, 'w', encoding='utf-8') as _fh:
        json.dump({'Version': 1, 'Entries': [{'Path': os.path.join(_dup, 'report-download.pdf'), 'Size': len(_content),
                   'ModifiedUtc': _now, 'Copies': [os.path.join(_dup, 'report-original.pdf')], 'FoundUtc': _now,
                   'Dismissed': False}]}, _fh)
os.environ['WINHANCE_DOWNLOADS_TIDY'] = '0'  # Downloads tidy never runs during a sweep (Z9)
os.environ['WINHANCE_FOLDER_RULES'] = '0'  # folder rules never act in the background during a sweep (D9)
os.environ['WINHANCE_FOLDER_RULES_FILE'] = os.path.join(_E2E_DIR, 'folder-rules.json')  # the sweep's own rules, never the user's
os.environ['WINHANCE_FOLDER_SYNC_FILE'] = os.path.join(_E2E_DIR, 'folder-sync.json')  # the sweep's own sync list (D9)
os.environ['WINHANCE_FOREGROUND_BOOST'] = '0'  # background work is never held for the window in front (Z11)
os.environ['WINHANCE_WEEKLY_REPORT'] = '0'  # no weekly report (or its notice) during a sweep (Z14)
os.environ['WINHANCE_WEEKLY_REPORT_FILE'] = os.path.join(_E2E_DIR, 'weekly-reports.json')
os.environ['WINHANCE_NOTICE_LOG'] = os.path.join(_E2E_DIR, 'notice-log.json')  # a sweep's clean-ups are its own
os.environ['WINHANCE_TRIPWIRE'] = '0'  # the ransomware tripwire does not watch the user's folders during a sweep (Z13)
# Startup watch (Z12) never measures or posts notices during a sweep; opening its section uses the sweep's own file.
os.environ['WINHANCE_STARTUP_WATCH'] = '0'
os.environ['WINHANCE_STARTUP_WATCH_FILE'] = os.path.join(_E2E_DIR, 'startup-watch.json')
os.environ['WINHANCE_AUTOPILOT'] = '0'  # Memory Autopilot never watches or acts during a sweep (Z10)
os.environ['WINHANCE_AUTOPILOT_FILE'] = os.path.join(_E2E_DIR, 'autopilot.json')  # the sweep's own rules, never the user's
os.environ['WINHANCE_SELF_MAINTENANCE'] = '0'  # the app's own logs and leftovers are not cleared during a sweep (Z15)
os.environ['WINHANCE_HEALTH_WATCH'] = '0'  # no drive health check (or its note) during a sweep (Z16)
os.environ['WINHANCE_AUTOMATIC_FILE'] = os.path.join(_E2E_DIR, 'automatic-features.json')  # the sweep's switches (Z17)
# Assistant proposals (plan D8): the app watches the sweep's own queue, never the user's.
os.environ['WINHANCE_FS_PROPOSALS'] = os.path.join(_E2E_DIR, 'proposals')
# The file-name index too: the Search check deletes and rebuilds it, so a sweep must never touch the user's own
# (2026-12-06: it did). Modes that need the real drives indexed (the drive colours) use the real one, read-only.
REAL_INDEX_MODES = {'colours', 'c78'}  # neither deletes or rebuilds the index
if SWEEP not in REAL_INDEX_MODES and 'WINHANCE_FS_INDEX' not in os.environ:
    # The cs mode rebuilds the index with five files of one kind: in its own file, so the shared one (built by v15,
    # read by the atlas and ce modes) keeps its kinds (2026-12-12: atlas then had one kind to click and failed).
    os.environ['WINHANCE_FS_INDEX'] = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e',
                                                   'search-index-cs.bin' if SWEEP == 'cs' else 'search-index.bin')
# Drive catalogs (2.1, plan Z7) a sweep makes of plugged-in USB drives go to its own folder, never the user's.
# v21 seeds a catalog of its own: kept apart, so its file never shows up in another mode's search checks.
if 'WINHANCE_FS_CATALOGS' not in os.environ:
    os.environ['WINHANCE_FS_CATALOGS'] = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e',
                                                      'catalogs-v21' if SWEEP == 'v21' else 'catalogs')
# An earlier v21 run (before it had its own folder) left its test catalog in the sweeps' default shared folder: drop
# just that catalog (serial E2E0-0001, made by seed_drive_catalog), and only there, never in a folder set from outside.
_shared = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', 'catalogs')
# Every other sweep starts with that shared folder empty: a catalog left there (the ce import, 2026-12-12: a whole
# drive) shows its files as extra "(not connected)" rows in every later search check. Only this folder, never one set
# from outside or the user's.
if SWEEP != 'v21' and os.path.normcase(os.environ['WINHANCE_FS_CATALOGS']) == os.path.normcase(_shared):
    for _old in glob.glob(os.path.join(_shared, '*')):
        if os.path.splitext(_old)[1].lower() in ('.wfscat', '.json', '.lock'):
            os.remove(_old)


def seed_drive_catalog():
    """The v21 mode checks the Search tab's "Catalogued drives" section, which shows only with a catalog: one is made
    of a small temporary folder through the engine (no USB drive needed). Returns False when the engine is not found."""
    import ctypes, json
    folder = os.environ['WINHANCE_FS_CATALOGS']
    stick = os.path.join(os.environ.get('TEMP', W), 'winhance-e2e', 'catalog-stick')
    os.makedirs(stick, exist_ok=True)
    with open(os.path.join(stick, 'holiday-e2e.jpg'), 'wb') as fh:
        fh.write(b'x' * 100)
    for dll in (os.path.join(os.path.dirname(EXE), 'nexus_core.dll'), os.path.join(REPO, 'src', 'target', 'release', 'nexus_core.dll')):
        if os.path.exists(dll):
            break
    else:
        return False
    lib = ctypes.CDLL(dll)
    lib.nexus_catalog_build.restype = ctypes.c_void_p
    lib.nexus_catalog_build.argtypes = [ctypes.c_char_p]
    lib.nexus_free_string.argtypes = [ctypes.c_void_p]
    lib.nexus_catalog_begin()
    reply = lib.nexus_catalog_build(json.dumps({'root': stick, 'folder': folder, 'serial': 'E2E0-0001', 'label': 'E2E stick'}).encode())
    try:
        return bool(json.loads(ctypes.string_at(reply).decode()).get('ok'))
    finally:
        lib.nexus_free_string(reply)


V21_CATALOG = V21_PREPARED and seed_drive_catalog()
results = []

# Keep the display on while a check runs, and turn it back on if it is off: with the display off WPF does not draw a
# window opened then, so screenshots come back white (2026-12-06, 2026-12-09; see display.py). Ends with this process.
sys.path.insert(0, W)
import display  # noqa: E402  (next to this file)
display.keep_display_on()


def ps(script, *args, timeout=90):
    r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
                        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; & '" + f'{W}/{script}' + "' " + ' '.join(str(a) if re.fullmatch(r'-[A-Za-z]+', str(a)) else "'" + str(a).replace("'", "''") + "'" for a in args)],
                       capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=timeout)
    return (r.stdout + r.stderr).strip()


WELCOME = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance', 'welcome-shown')


def ui(action, **kw):
    args = ['-Action', action]
    for k, v in kw.items():
        if v is True:
            args.append(f'-{k}')
        else:
            args += [f'-{k}', str(v)]
    return ps('uia2.ps1', *args)


def shot(name):
    out = ps('shot.ps1', '-Out', os.path.join(SHOTS, f'{len(os.listdir(SHOTS)):02d}-{name}.png'))
    # A picture of one flat colour even after turning the display back on is not the window: never let it pass (a
    # white one passed the light-theme check, 2026-12-09).
    if 'BLANK' in out:
        check(f'screenshot {name} shows the window', False, out)
    return out


# Plan C14: the app notes every UI freeze of 100 ms or more here; the timeline says which step was running then.
WATCHDOG = os.path.join(SHOTS, 'watchdog.txt')
TIMELINE = os.path.join(SHOTS, 'timeline.txt')
os.environ.setdefault('WINHANCE_UI_WATCHDOG', WATCHDOG)
for _f in (WATCHDOG, TIMELINE):
    if os.path.exists(_f):
        os.remove(_f)


def mark(text):
    with open(TIMELINE, 'a', encoding='utf-8') as fh:
        fh.write(f"{time.strftime('%H:%M:%S')}.{int(time.time() * 1000) % 1000:03d} {text}\n")


def freeze_report():
    """Plan C14: every UI freeze of 100 ms or more in this sweep, with the step that was running (from the timeline)."""
    if not os.path.exists(WATCHDOG):
        print('\n== UI freezes: no watchdog file (app built without it?)')
        return []
    steps = []
    if os.path.exists(TIMELINE):
        for line in open(TIMELINE, encoding='utf-8'):
            t, _, what = line.rstrip('\n').partition(' ')
            steps.append((t, what))
    freezes = []
    for line in open(WATCHDOG, encoding='utf-8'):
        m = re.match(r'(\d\d:\d\d:\d\d\.\d+) froze (\d+) ms on (.*)', line.strip())
        if not m:
            continue
        t, ms, where = m.group(1), int(m.group(2)), m.group(3)
        before = [w for st, w in steps if st <= t]
        freezes.append((t, ms, where, before[-1] if before else ''))
    with open(os.path.join(SHOTS, 'freezes.txt'), 'w', encoding='utf-8') as fh:
        for f in freezes:
            fh.write('\t'.join(map(str, f)) + '\n')
    print(f'\n== UI freezes of 100 ms or more: {len(freezes)}' + (f' (longest {max(f[1] for f in freezes)} ms)' if freezes else ''))
    for t, ms, where, step in sorted(freezes, key=lambda f: -f[1])[:15]:
        print(f'  {ms:5d} ms at {t} on {where}  after: {step[:90]}')
    return freezes


def check(name, ok, detail=''):
    mark(f"check {'PASS' if ok else 'FAIL'}: {name}")
    results.append((name, bool(ok), detail))
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f'  [{detail}]' if detail and not ok else ''), flush=True)


def ls(p):
    return sorted(os.listdir(p)) if os.path.isdir(p) else []


def wait(pred, timeout=10, step=0.3):
    end = time.time() + timeout
    while time.time() < end:
        if pred():
            return True
        time.sleep(step)
    return pred()


def write(p, text='x'):
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, 'w', encoding='utf-8') as fh:
        fh.write(text)


# ---------------------------------------------------------------- fixture
def build_fixture():
    if os.path.isdir(SB):
        shutil.rmtree(SB)
    for f in ['alpha.txt', 'beta.txt', 'IMG_0001.jpg', 'IMG_0002.jpg', 'IMG_0003.jpg', 'Résumé café.txt',
              'a file with a very long name that keeps going and going to test column clipping.txt']:
        write(os.path.join(SB, 'left', f), f)
    write(os.path.join(SB, 'left', 'sub', 'gamma.txt'), 'gamma')
    write(os.path.join(SB, 'left', 'folderA', 'inner.txt'), 'inner')
    os.makedirs(os.path.join(SB, 'right'))
    for i in range(1, 5):
        write(os.path.join(SB, 'rename', f'IMG_000{i}.jpg'), f'p{i}')
    write(os.path.join(SB, 'rename', 'readme.txt'), 'doc')
    for f in ['report.pdf', 'notes.txt', 'todo.txt', 'photo1.jpg', 'photo2.png', 'song.mp3', 'data.csv', 'archive.zip', 'script.py']:
        write(os.path.join(SB, 'organize', f), f)
    os.makedirs(os.path.join(SB, 'organized-elsewhere'))


# ---------------------------------------------------------------- app lifecycle
# Every visible window of Winhance but its main one (a Save As, a rename or a confirmation dialog) gets WM_CLOSE, which
# is Cancel for a dialog. A section that fails with a dialog open must not leave it: the app could not close then, and
# the next mode's start found "Another instance of Winhance is already running" (2026-12-12).
_CLOSE_DIALOGS = r'''
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class E2eDlg {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public static int CloseOthers(int pid, IntPtr main) {
    int n = 0;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && h != main && IsWindowVisible(h)) { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); n++; }
      return true;
    }, IntPtr.Zero);
    return n;
  }
}
"@
foreach ($p in @(Get-Process Winhance -ErrorAction SilentlyContinue)) { "closed $([E2eDlg]::CloseOthers($p.Id, $p.MainWindowHandle)) window(s) of $($p.Id)" }
'''


def close_dialogs():
    """Closes any dialog Winhance has open (see _CLOSE_DIALOGS)."""
    try:
        r = subprocess.run(['powershell', '-NoProfile', '-Command', _CLOSE_DIALOGS], capture_output=True, text=True, timeout=60)
        out = r.stdout.strip()
        if out and not re.fullmatch(r'(closed 0 window\(s\) of \d+\s*)+', out):
            print(f'  (left-over dialogs closed: {out})', flush=True)
        time.sleep(1)
    except (OSError, subprocess.SubprocessError):
        pass


def restart_app():
    mark('app (re)start')
    close_dialogs()  # a dialog left open stops the window from closing
    subprocess.run(['powershell', '-NoProfile', '-Command',
                    "$p=Get-Process Winhance -ErrorAction SilentlyContinue; if($p){[void]$p.CloseMainWindow(); [void]$p.WaitForExit(15000)}"],
                   capture_output=True)
    startup = os.path.join(LOGDIR, 'WinhanceStartupLog.txt')
    before = sum(1 for _ in open(startup, encoding='utf-8', errors='ignore'))
    subprocess.Popen(['powershell', '-NoProfile', '-Command', f"Start-Process -FilePath '{EXE}' -WorkingDirectory '{os.path.dirname(EXE)}'"])

    def started():
        lines = open(startup, encoding='utf-8', errors='ignore').read().splitlines()[before:]
        return any('OnStartup method completed' in l or 'Error during startup' in l for l in lines)
    # 240 s: on a busy PC the start has taken over two minutes with no error (Software & Apps reading what is
    # installed took 84 s on 2026-12-12); the check is about errors, the time is reported.
    t0 = time.time()
    ok = wait(started, timeout=240, step=1)
    lines = open(startup, encoding='utf-8', errors='ignore').read().splitlines()[before:]
    errors = [l for l in lines if 'Error' in l]
    check('app starts without startup errors', ok and not errors,
          ' || '.join(errors[:3])[:300] if errors else '' if ok else f'not started after {time.time() - t0:.0f} s')
    time.sleep(2)


def current_log():
    logs = sorted(glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')), key=os.path.getmtime)
    return logs[-1] if logs else None


# ---------------------------------------------------------------- tests
def pages():
    for page in ['Software & Apps', 'Optimize', 'Customize', 'Advanced  Tools', 'Settings', 'File Manager']:
        out = ps('uia.ps1', '-Action', 'click', '-Name', page)
        time.sleep(2.5)
        shot('page-' + page.replace(' ', '').replace('&', 'and'))
        check(f'page opens: {page.strip()}', 'invoked' in out, out)


def set_panes(left, right):
    ui('setedit', Index=1, Value=left)
    ui('btnhelp', Value='Refresh', Index=0)
    ui('setedit', Index=2, Value=right)
    ui('btnhelp', Value='Refresh', Index=1)
    time.sleep(1)


def rows(i):
    return [r.split(' | ')[0] for r in ui('rows', Index=i).splitlines() if r.strip()]


def browser():
    L, R = os.path.join(SB, 'left'), os.path.join(SB, 'right')
    ui('clicktext', Value='File Browser'); time.sleep(1)
    set_panes(L, R)
    lr = rows(0)
    check('browser lists sandbox (incl. unicode + long names)', 'Résumé café.txt' in lr and any(n.startswith('a file with a very long') for n in lr) and 'sub' in lr, ','.join(lr))
    shot('browser-loaded')

    # multi-select copy F5
    ui('select', Index=0, Value='alpha.txt'); ui('select', Index=0, Value='beta.txt', Add=True); ui('keys', Value='{F5}')
    check('F5 copies multi-selection to other pane', wait(lambda: {'alpha.txt', 'beta.txt'} <= set(ls(R))) and {'alpha.txt', 'beta.txt'} <= set(ls(L)))
    check('right pane refreshes after copy', wait(lambda: 'alpha.txt' in rows(1), 5))

    # copy again -> name conflict: the transfers panel asks; Keep both gives a unique name, never overwrites
    ui('select', Index=0, Value='alpha.txt'); ui('keys', Value='{F5}')
    wait(lambda: 'invoked' in ui('btnname', Value='Keep Both'), 8, 0.4)
    check('copy onto existing name keeps both (no overwrite)', wait(lambda: any(n.startswith('alpha') and n != 'alpha.txt' for n in ls(R))), ','.join(ls(R)))

    # move folder F6
    ui('select', Index=0, Value='folderA'); ui('keys', Value='{F6}')
    check('F6 moves a folder with contents', wait(lambda: os.path.isfile(os.path.join(R, 'folderA', 'inner.txt')) and not os.path.exists(os.path.join(L, 'folderA'))))

    # rename F2 (invalid then valid)
    ui('select', Index=1, Value='beta.txt'); ui('keys', Value='{F2}'); time.sleep(1)
    out = ps('dlg.ps1', '-Title', 'Rename', '-SetText', 'bad:name.txt', '-Click', 'Rename'); time.sleep(0.6)
    out2 = ps('dlg.ps1', '-Title', 'Rename', '-Read')
    check('rename rejects invalid characters', 'not allowed' in out2 and 'beta.txt' in ls(R), out2)
    shot('rename-validation')
    ps('dlg.ps1', '-Title', 'Rename', '-SetText', 'renamed.txt', '-Click', 'Rename')
    check('F2 rename applies', wait(lambda: 'renamed.txt' in ls(R) and 'beta.txt' not in ls(R)))

    # rename cancel keeps name
    ui('select', Index=1, Value='renamed.txt'); ui('keys', Value='{F2}'); time.sleep(1)
    ps('dlg.ps1', '-Title', 'Rename', '-SetText', 'should-not-apply.txt', '-Click', 'Cancel'); time.sleep(0.8)
    check('rename Cancel changes nothing', 'renamed.txt' in ls(R) and 'should-not-apply.txt' not in ls(R))

    # context menu items + delete via menu with confirm -> recycle bin
    items = ''
    for _ in range(3):  # Shift+F10 can race window activation; retry before judging
        ui('select', Index=1, Value='alpha.txt'); ui('keys', Value='+{F10}'); time.sleep(1.2)
        items = ui('menuitems')
        if 'Delete' in items:
            break
        ui('keys', Value='{ESC}')
    needed = ['Open', 'Cut', 'Copy', 'Paste', 'Rename', 'Delete', 'Copy to Left Pane', 'Move to Left Pane', 'New Folder', 'Refresh', 'Open in Explorer', 'Properties']
    check('context menu has all items', all(n in items for n in needed), items.replace('\n', ','))
    shot('context-menu')
    ui('menu', Value='Delete'); time.sleep(1)
    msg = ps('msgbox.ps1', '-Title', 'Confirm Delete')
    check('delete asks for confirmation (Recycle Bin wording)', 'Recycle Bin' in msg, msg)
    shot('dialog-delete-confirm')
    ps('msgbox.ps1', '-Title', 'Confirm Delete', '-Button', 'No'); time.sleep(0.8)
    check('delete No keeps the file', 'alpha.txt' in ls(R))
    ui('select', Index=1, Value='alpha.txt'); ui('keys', Value='{DELETE}'); time.sleep(1)
    ps('msgbox.ps1', '-Title', 'Confirm Delete', '-Button', 'Yes')
    check('delete Yes removes the file', wait(lambda: 'alpha.txt' not in ls(R)))
    rb = subprocess.run(['powershell', '-NoProfile', '-Command',
                         "(New-Object -ComObject Shell.Application).NameSpace(10).Items() | ? { $_.Name -eq 'alpha.txt' } | % { $_.ExtendedProperty('System.Recycle.DeletedFrom') }"],
                        capture_output=True, text=True).stdout
    check('deleted file is in the Recycle Bin', 'fmtest\\right' in rb.lower() or 'fmtest\\right' in rb, rb.strip())

    # Explorer clipboard holding a COPY of left\IMG_0002; then cut IMG_0003 in-app and paste
    subprocess.run(['powershell', '-NoProfile', '-STA', '-Command',
                    "Add-Type -AssemblyName System.Windows.Forms; $c=New-Object System.Collections.Specialized.StringCollection; [void]$c.Add('" + os.path.join(L, 'IMG_0002.jpg') + "'); [System.Windows.Forms.Clipboard]::SetFileDropList($c)"])
    ui('select', Index=0, Value='IMG_0003.jpg'); ui('keys', Value='^x')
    ui('select', Index=1, Value='renamed.txt'); ui('keys', Value='^v')
    check('cut+paste moves only the cut file (Explorer clipboard not misused)',
          wait(lambda: 'IMG_0003.jpg' in ls(R)) and 'IMG_0003.jpg' not in ls(L) and 'IMG_0002.jpg' in ls(L) and 'IMG_0002.jpg' not in ls(R))
    # Explorer copy -> paste copies
    subprocess.run(['powershell', '-NoProfile', '-STA', '-Command',
                    "Add-Type -AssemblyName System.Windows.Forms; $c=New-Object System.Collections.Specialized.StringCollection; [void]$c.Add('" + os.path.join(L, 'IMG_0002.jpg') + "'); [System.Windows.Forms.Clipboard]::SetFileDropList($c)"])
    ui('select', Index=1, Value='renamed.txt'); ui('keys', Value='^v')
    check('Explorer copy pasted in app is a copy', wait(lambda: 'IMG_0002.jpg' in ls(R)) and 'IMG_0002.jpg' in ls(L))
    # app copy -> clipboard readable by Explorer with copy effect
    ui('select', Index=1, Value='IMG_0002.jpg'); ui('keys', Value='^c'); time.sleep(0.5)
    cb = subprocess.run(['powershell', '-NoProfile', '-STA', '-Command',
                         "Add-Type -AssemblyName System.Windows.Forms; ([System.Windows.Forms.Clipboard]::GetFileDropList() -join ','); $d=[System.Windows.Forms.Clipboard]::GetData('Preferred DropEffect'); if($d){$b=New-Object byte[] 4; [void]$d.Read($b,0,4); [BitConverter]::ToInt32($b,0)}"],
                        capture_output=True, text=True).stdout.split()
    check('Ctrl+C puts Explorer-compatible copy on clipboard', any('IMG_0002.jpg' in x for x in cb) and '5' in cb, ' '.join(cb))
    # paste folder into itself is refused
    ui('select', Index=1, Value='folderA'); ui('keys', Value='^c'); time.sleep(0.3)
    set_panes(L, os.path.join(R, 'folderA'))
    ui('select', Index=1, Value='inner.txt'); ui('keys', Value='^v'); time.sleep(1.5)
    check('pasting a folder into itself is refused', not os.path.exists(os.path.join(R, 'folderA', 'folderA')))
    set_panes(L, R)

    # new folder
    before = set(ls(R))
    ui('select', Index=1, Value='renamed.txt'); ui('keys', Value='^+n')
    check('Ctrl+Shift+N creates a folder', wait(lambda: any(n.startswith('New Folder') for n in set(ls(R)) - before)))

    # navigation: Enter on folder opens it, Backspace goes up, Back button returns
    ui('select', Index=0, Value='sub'); ui('keys', Value='{ENTER}'); time.sleep(1.2)
    check('Enter on a folder navigates into it', 'gamma.txt' in rows(0))
    ui('keys', Value='{BACKSPACE}'); time.sleep(1.2)
    check('Backspace navigates up', 'sub' in rows(0))
    ui('btnhelp', Value='Go Back', Index=0); time.sleep(1.2)
    check('Back button returns to previous folder', 'gamma.txt' in rows(0))
    ui('btnhelp', Value='Go Up', Index=0); time.sleep(1.2)
    check('Up button navigates to parent', 'sub' in rows(0))
    shot('browser-after-ops')


def batch_rename():
    D = os.path.join(SB, 'rename')
    ui('clicktext', Value='Batch Rename'); time.sleep(1.2)
    ui('setedit', Index=1, Value=D); ui('setedit', Index=2, Value='*.jpg')
    ui('btnname', Value='Clear All'); ui('btnname', Value='+ Find/Replace'); time.sleep(0.6)
    ui('setedit', Index=3, Value='IMG_'); ui('setedit', Index=4, Value='Vacation_')
    ps('uia.ps1', '-Action', 'focus', '-Name', 'Add Files...'); time.sleep(1.5)
    texts = ui('texts', Value='files selected')
    check('typed source path loads files (filter honoured)', '4 files selected' in texts, texts)
    prev = ui('rows', Index=0).splitlines()
    check('live preview updates without clicking Refresh', len(prev) == 4 and all('Vacation_' in p for p in prev), ' / '.join(prev))
    check('preview numbers rows', prev and prev[0].startswith('1 |'), prev[0] if prev else '')
    shot('batch-preview')
    ui('btnname', Value='Apply Rename'); time.sleep(2)
    check('apply renames only matching files', wait(lambda: sorted(ls(D)) == ['Vacation_0001.jpg', 'Vacation_0002.jpg', 'Vacation_0003.jpg', 'Vacation_0004.jpg', 'readme.txt']), ','.join(ls(D)))
    ui('btnname', Value='Undo Last Batch'); time.sleep(2)
    check('undo restores original names', wait(lambda: sorted(ls(D)) == ['IMG_0001.jpg', 'IMG_0002.jpg', 'IMG_0003.jpg', 'IMG_0004.jpg', 'readme.txt']), ','.join(ls(D)))
    ui('setedit', Index=1, Value=os.path.join(SB, 'does-not-exist')); ps('uia.ps1', '-Action', 'focus', '-Name', 'Add Files...'); time.sleep(1)
    check('missing folder reported clearly', 'not found' in ui('texts', Value='not found').lower() or '0 files' in ui('texts', Value='files selected'))


def organizer():
    D = os.path.join(SB, 'organize')
    E = os.path.join(SB, 'organized-elsewhere')
    ui('clicktext', Value='Smart Organizer'); time.sleep(1.2)
    ui('setedit', Index=1, Value=D); ui('btnname', Value='Analyze'); time.sleep(2)
    t = ui('texts', Value='Found')
    check('analyze categorizes files', 'Found 9 files in 5 categories' in t, t)
    shot('organizer-analyzed')
    ui('btnname', Value='Apply Organization'); time.sleep(2.5)
    moved = {r: ls(os.path.join(D, r)) for r in ['Documents', 'Images', 'Archives', 'Code', 'Audio']}
    check('apply moves files into category folders', sum(len(v) for v in moved.values()) == 9, str(moved))
    ui('btnname', Value='Undo'); time.sleep(2.5)
    check('undo restores files and removes empty folders', wait(lambda: len([f for f in ls(D) if os.path.isfile(os.path.join(D, f))]) == 9 and not any(os.path.isdir(os.path.join(D, f)) for f in ls(D))), ','.join(ls(D)))
    # second apply without re-analyze must be refused (plan cleared after apply) -> analyze again, move elsewhere
    ui('btnname', Value='Analyze'); time.sleep(2)
    ps('uia.ps1', '-Action', 'click', '-Name', 'Move to:'); time.sleep(0.5)
    ui('setedit', Index=2, Value=E)
    ui('btnname', Value='Apply Organization'); time.sleep(2.5)
    ok = sum(len(ls(os.path.join(E, d))) for d in ls(E) if os.path.isdir(os.path.join(E, d))) == 9
    check('"Move to" organizes into another folder', ok, ','.join(ls(E)))
    ui('btnname', Value='Undo'); time.sleep(2.5)
    check('undo of "Move to" restores source', wait(lambda: len(ls(D)) == 9), ','.join(ls(D)))
    ps('uia.ps1', '-Action', 'click', '-Name', 'Same folder with subfolders')


def space_recovery():
    ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
    ui('radio', Name='Analyze drive'); time.sleep(0.8)  # 2.0: the tab opens on the Drive Atlas
    ui('btnname', Value='Analyze')
    ok = wait(lambda: 'Found' in ui('texts', Value='Found|No recovery'), timeout=150, step=3)
    t = ui('texts', Value='Recoverable|Found')
    check('analysis completes with a non-zero total', ok and re.search(r'[1-9][\d.]* (KB|MB|GB|TB) Recoverable', t), t.replace('\n', ' | '))
    r = ui('rows', Index=0).splitlines()
    names = [x.split(' | ')[0] for x in r]
    check('no duplicate locations', len(names) == len(set(names)), ','.join(names))
    shot('space-recovery')
    subprocess.Popen(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', f'{W}/uia2.ps1', '-Action', 'btnname', '-Value', 'Clean Selected'])
    time.sleep(3)
    msg = ps('msgbox.ps1', '-Title', 'Confirm Clean')
    check('clean asks for confirmation naming the folder', 'Temp' in msg and 'cannot be undone' in msg, msg[:120])
    shot('dialog-clean-confirm')
    ps('msgbox.ps1', '-Title', 'Confirm Clean', '-Button', 'No'); time.sleep(1)
    check('clean No cancels', 'cancel' in ui('texts', Value='cancel').lower())


def log_check(log_before_lines):
    log = current_log()
    lines = open(log, encoding='utf-8', errors='ignore').read().splitlines()
    new = lines[log_before_lines:] if log_before_lines <= len(lines) else lines
    exc = [l for l in new if re.search(r'exception|\[ERROR\]', l, re.I)]
    check('no exceptions/errors logged during sweep', not exc, ' || '.join(exc[:3])[:300])


if __name__ == '__main__':
    t0 = time.time()
    build_fixture()
    # The first-run welcome covers the File Manager; sweeps start past it (guide_a8 tests it on purpose).
    os.makedirs(os.path.dirname(WELCOME), exist_ok=True)
    if not os.path.exists(WELCOME):
        open(WELCOME, 'w').close()
    restart_app()
    log = current_log()
    base = sum(1 for _ in open(log, encoding='utf-8', errors='ignore')) if log else 0
    sections = [pages, browser, batch_rename, organizer, space_recovery]
    if SWEEP != 'sweep1':
        sys.path.insert(0, W)
        import e2e_extended
        sections[2:2] = e2e_extended.install(sys.modules[__name__])
        import e2e_env
        sections += e2e_env.install(sys.modules[__name__])
        import e2e_v14
        sections += e2e_v14.install(sys.modules[__name__])
        import e2e_v15
        sections += e2e_v15.install(sys.modules[__name__])
        import e2e_v18
        sections += e2e_v18.install(sys.modules[__name__])
        import e2e_v19
        sections += e2e_v19.install(sys.modules[__name__])
        import e2e_v20
        sections += e2e_v20.install(sys.modules[__name__])
        import e2e_memory
        sections += e2e_memory.install(sys.modules[__name__])
        import e2e_v21
        sections += e2e_v21.install(sys.modules[__name__])
        import e2e_v22
        sections += e2e_v22.install(sys.modules[__name__])
        import e2e_v23
        sections += e2e_v23.install(sys.modules[__name__])
        import e2e_colours
        sections += e2e_colours.install(sys.modules[__name__])
        import e2e_complete_search
        sections += e2e_complete_search.install(sys.modules[__name__])
        if SWEEP == 'cq':
            # G0: turns the automatic features on and restarts the app, so it runs in its own mode only.
            import e2e_complete_quiet
            sections += e2e_complete_quiet.install(sys.modules[__name__])
        import e2e_complete_autopilot
        sections += e2e_complete_autopilot.install(sys.modules[__name__])
        import e2e_complete_atlas
        sections += e2e_complete_atlas.install(sys.modules[__name__])
        import e2e_complete_export
        sections += e2e_complete_export.install(sys.modules[__name__])
        import e2e_complete_formats
        sections += e2e_complete_formats.install(sys.modules[__name__])
        import e2e_complete_proposals
        sections += e2e_complete_proposals.install(sys.modules[__name__])
        if SWEEP == 'cd':
            # D14, G8: runs a portable copy of the app (closing and restarting the sweep's own), so it has its own mode.
            import e2e_complete_portable
            sections += e2e_complete_portable.install(sys.modules[__name__])
        import e2e_complete_recovery
        sections += e2e_complete_recovery.install(sys.modules[__name__])
        import e2e_complete_rules
        sections += e2e_complete_rules.install(sys.modules[__name__])
        import e2e_complete_meaning
        sections += e2e_complete_meaning.install(sys.modules[__name__])
        if SWEEP == 'cx':
            # D7: starts second copies of the exe and restarts the app, so it runs in its own mode only.
            import e2e_complete_explorer
            sections += e2e_complete_explorer.install(sys.modules[__name__])
    only = {'v14': ('duplicates', 'forensics'), 'v15': ('search_tab',), 'browser': ('browser', 'browser_extras', 'browser_v18'),
            'v18': ('browser', 'browser_v18'), 'v19': ('browser', 'browser_v19', 'space_v19', 'duplicates_v19'),
            'v20': ('forensics_v20', 'activity_v20', 'palette_v20', 'content_v20', 'atlas_v20', 'selfcheck_v20', 'background_v20', 'errors_v20', 'help_v20', 'guide_a8'),
            'content': ('content_v20',),
            'atlas': ('atlas_v20',),
            'selfcheck': ('selfcheck_v20',),
            'background': ('background_v20',),
            'errors': ('errors_v20',),
            'help': ('help_v20',),
            'guide': ('guide_a8',),
            'colours': ('colours_v20',),
            'c78': ('c78_v20',),
            'c6': ('c6_v20',),
            'c12': ('notices_c12',),
            'c13': ('lists_c13',),
            'c5': ('states_c5',),
            'c3': ('names_c3',),
            'c2': ('keys_c2',),
            'c4': ('layout_c4',),
            'c1': ('look_c1',),
            'c10': ('theme_c10',),
            'h3': ('space_h3',),
            'stock': ('stock_pictures',),
            'v21': ('space_watch_v21', 'duplicate_watch_v21', 'deleted_watch_v21', 'downloads_tidy_v21', 'drive_catalog_v21'),
            'v22': ('autopilot_v22', 'startup_v22', 'foreground_v22', 'tripwire_v22', 'weekly_report_v22'),
            'v23': ('automatic_v23', 'switch_v23', 'pause_v23'),
            # 2.3.2: colour coding (docs/COLOURS.md): every area's colour in each theme and coding, and the picker
            'colours23': ('colours_232', 'colours_settings_232'),
            'cs': ('combined_cs',),
            'cq': ('complete_quiet',),
            'cg': ('autopilot_cg',),
            'ca': ('drives_ca', 'timeline_ca', 'problems_ca', 'pieces_ca'),
            'ce': ('export_catalog_ce', 'export_csv_ce', 'import_catalog_ce'),
            'cf': ('formats_cf', 'ocr_language_cf'),
            'cp': ('proposals_cp',),
            'cd': ('portable_cd', 'services_cd'),
            'cr': ('deleted_on_card_cr', 'found_by_type_cr'),
            'cw': ('folder_rules_cw', 'folder_sync_cw', 'similar_pictures_cw'),
            'cm': ('meaning_cm',),
            # D7: Explorer's right-click menu requests (starts the app's exe with each switch; adds nothing to Explorer)
            'cx': ('explorer_open_cx', 'explorer_drive_cx', 'explorer_search_cx', 'explorer_changes_cx', 'explorer_ignored_cx',
                   'explorer_first_start_cx', 'explorer_settings_cx'),
            'services': ('memory_overview', 'memory_services'),
            'memory': ('memory_overview', 'memory_processes', 'memory_services', 'memory_suggestions', 'memory_history')}.get(SWEEP)
    if only:  # just the sections new in that release
        ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        sections = [s for s in sections if s.__name__ in only]
    for section in sections:
        mark(f'section {section.__name__}')
        try:
            section()
        except Exception as ex:  # keep sweeping; record the crash as a failure
            check(f'{section.__name__} section ran to completion', False, repr(ex))
            close_dialogs()  # never leave a dialog of a failed step open for the next section
    log_check(base)
    freeze_report()
    passed = sum(1 for _, ok, _ in results if ok)
    print(f'\n== {SWEEP}: {passed}/{len(results)} passed in {time.time() - t0:.0f}s; screenshots in {SHOTS}')
    with open(os.path.join(SHOTS, 'results.txt'), 'w', encoding='utf-8') as fh:
        for n, ok, d in results:
            fh.write(f"{'PASS' if ok else 'FAIL'}\t{n}\t{d}\n")
    # Non-zero exit when anything failed, so scripts and CI can rely on the result.
    sys.exit(0 if results and passed == len(results) else 1)
