"""UI smoke test for CI (plan E5): the app starts, each main page and each File Manager section opens, the search
engine is loaded, nothing is logged as an error, and the app closes cleanly. About two minutes.

    python tests/e2e/ci_smoke.py [path\\to\\Winhance.exe]     # default: the Release build of src/Winhance.WPF

Meant for a CI runner (a fresh Windows account, run as administrator: the app asks for administrator rights). Every
file the app keeps is moved to a temporary folder and every automatic feature is off (the WINHANCE_* switches the
UI sweeps use), so nothing of the account's own is read or changed. On a PC with Winhance-FS settings of its own,
the first-start preferences are only written when there are none.

Exit code 0 when every check passed. Results go to stdout and, as a list, to results.txt in WINHANCE_CI_SMOKE_DIR
(default <temp>\\winhance-ci-smoke), where the app's own files for the run are kept too.
"""
import glob
import json
import os
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
EXE = os.path.abspath(sys.argv[1]) if len(sys.argv) > 1 else os.path.join(REPO, 'src', 'Winhance.WPF', 'bin', 'Release', 'net9.0-windows', 'Winhance.exe')
LOGDIR = r'C:\ProgramData\Winhance\Logs'
STARTUP = os.path.join(LOGDIR, 'WinhanceStartupLog.txt')
WORK = os.environ.get('WINHANCE_CI_SMOKE_DIR') or os.path.join(tempfile.gettempdir(), 'winhance-ci-smoke')
DEADLINE = time.time() + 5 * 60  # the whole smoke; CI also has a job timeout
MAIN_PAGES = ['Software & Apps', 'Optimize', 'Customize', 'Advanced  Tools', 'Settings', 'File Manager']
FILE_MANAGER_SECTIONS = ['File Browser', 'Batch Rename', 'Smart Organizer', 'Space Recovery']
results = []


def check(name, ok, detail=''):
    results.append((name, bool(ok), detail))
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f'  [{detail}]' if detail and not ok else ''), flush=True)
    return ok


def ps(command, timeout=90):
    try:
        r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
                            '[Console]::OutputEncoding=[Text.Encoding]::UTF8; ' + command],
                           capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=timeout)
        return (r.stdout + r.stderr).strip()
    except subprocess.TimeoutExpired:
        return 'TIMEOUT'


def script(name, *args):
    quoted = ' '.join("'" + str(a).replace("'", "''") + "'" if not str(a).startswith('-') else str(a) for a in args)
    return ps(f"& '{os.path.join(HERE, name)}' {quoted}")


def wait(pred, timeout, step=1.0):
    end = min(time.time() + timeout, DEADLINE)
    while time.time() < end:
        if pred():
            return True
        time.sleep(step)
    return pred()


def startup_lines():
    return open(STARTUP, encoding='utf-8', errors='ignore').read().splitlines() if os.path.exists(STARTUP) else []


def log_sizes():
    return {f: os.path.getsize(f) for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log'))}


def log_errors(sizes):
    bad = []
    for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')):
        with open(f, encoding='utf-8', errors='ignore') as fh:
            fh.seek(sizes.get(f, 0))
            bad += [line.strip() for line in fh if '[ERROR]' in line or 'Unhandled' in line]
    return bad


def isolate():
    """The app's files go to WORK and its automatic features are off (as in tests/e2e/e2e.py)."""
    os.makedirs(WORK, exist_ok=True)
    env = dict(os.environ)
    for name, file in (('WINHANCE_FS_INDEX', 'search-index.bin'), ('WINHANCE_CONTENT_INDEX', 'content-index.bin'),
                       ('WINHANCE_FS_CATALOGS', 'catalogs'), ('WINHANCE_SPACE_HISTORY', 'space-history.json'),
                       ('WINHANCE_DUPLICATE_WATCH_FILE', 'duplicate-watch.json'), ('WINHANCE_NOTICE_LOG', 'notice-log.json'),
                       ('WINHANCE_WEEKLY_REPORT_FILE', 'weekly-reports.json'), ('WINHANCE_STARTUP_WATCH_FILE', 'startup-watch.json'),
                       ('WINHANCE_AUTOPILOT_FILE', 'autopilot.json'), ('WINHANCE_AUTOMATIC_FILE', 'automatic-features.json'),
                       ('WINHANCE_FOREGROUND_BOOST_FILE', 'foreground-boost.json'), ('WINHANCE_UPDATE_CHECK_FILE', 'update-check.json'),
                       ('WINHANCE_TRIPWIRE_LOG', 'tripwire.log'), ('WINHANCE_UI_WATCHDOG', 'watchdog.txt')):
        env[name] = os.path.join(WORK, file)
    for switch in ('WINHANCE_CONTENT_AUTOUPDATE', 'WINHANCE_DUPLICATE_WATCH', 'WINHANCE_DELETED_WATCH', 'WINHANCE_SPACE_WATCH',
                   'WINHANCE_DOWNLOADS_TIDY', 'WINHANCE_FOREGROUND_BOOST', 'WINHANCE_WEEKLY_REPORT', 'WINHANCE_TRIPWIRE',
                   'WINHANCE_STARTUP_WATCH', 'WINHANCE_AUTOPILOT', 'WINHANCE_SELF_MAINTENANCE', 'WINHANCE_HEALTH_WATCH',
                   'WINHANCE_FS_DRIVE_CATALOG'):
        env[switch] = '0'
    # First start on a fresh account: no restore point and registry backup (and so no dialog about them), no welcome
    # page, no support (donation) question when closing. Written only when this account has no Winhance preferences yet.
    local = os.environ['LOCALAPPDATA']
    prefs = os.path.join(local, 'Winhance', 'Config', 'UserPreferences.json')
    if not os.path.exists(prefs):
        os.makedirs(os.path.dirname(prefs), exist_ok=True)
        with open(prefs, 'w', encoding='utf-8') as fh:
            json.dump({'SkipSystemBackup': True, 'RegistryBackupCompleted': True, 'DontShowSupport': True}, fh)
    welcome = os.path.join(local, 'Winhance', 'welcome-shown')
    if not os.path.exists(welcome):
        open(welcome, 'w').close()
    return env


def other_windows(pid):
    """Titles of the app's top-level windows other than the main one (dialogs it opened by itself)."""
    out = ps("Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes; $AE=[System.Windows.Automation.AutomationElement]; "
             f"$c=New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, {pid}); "
             "$main=(Get-Process -Id " + str(pid) + ").MainWindowHandle.ToInt64(); "
             "foreach ($w in $AE::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $c)) { "
             "if ($w.Current.NativeWindowHandle -ne $main -and $w.Current.Name -and "
             "$w.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window) { 'WINDOW: ' + $w.Current.Name } }")
    return [line[8:] for line in out.splitlines() if line.startswith('WINDOW: ')]


def close_app():
    """Asks the app to close; when it is still there after 30 s, notes its windows (what held it up), then ends it."""
    out = ps("Get-Process Winhance -ErrorAction SilentlyContinue | ForEach-Object { [void]$_.CloseMainWindow(); "
             "if (-not $_.WaitForExit(30000)) { 'STUCK ' + $_.Id } }", 90)
    for line in out.splitlines():
        if line.startswith('STUCK '):
            pid = int(line[6:])
            print(f'the app did not close within 30 s; its windows: {other_windows(pid)}', flush=True)
            ps(f"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue", 30)


def main():
    if not check('the app is built', os.path.exists(EXE), EXE):
        return 1
    env = isolate()
    close_app()
    marker = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance', 'running.marker')
    if os.path.exists(marker):
        os.remove(marker)
    before = len(startup_lines())
    sizes = log_sizes()
    proc = subprocess.Popen([EXE], cwd=os.path.dirname(EXE), env=env)
    try:
        def started():
            new = startup_lines()[before:] if len(startup_lines()) >= before else startup_lines()
            return any('OnStartup method completed' in line or 'Error during startup' in line for line in new)
        ok = wait(started, 180)
        new = startup_lines()[before:]
        check('the app starts (main window shown, startup finished)', ok and any('OnStartup method completed' in line for line in new),
              [line for line in new if 'Error' in line][:3] or 'no "OnStartup method completed" within 3 minutes')
        if not ok:
            return 1
        time.sleep(3)
        dialogs = other_windows(proc.pid)
        check('no dialog opened by itself at start', not dialogs, dialogs)

        for page in MAIN_PAGES:
            out = script('uia.ps1', '-Action', 'click', '-Name', page)
            time.sleep(2.5)
            check(f'page opens: {page.replace("  ", " ")}', 'invoked' in out or 'selected' in out, out[:200])
            check(f'{page.replace("  ", " ")}: the app still answers', 'yes' in ps(
                f"$p = Get-Process -Id {proc.pid} -ErrorAction SilentlyContinue; if ($p -and $p.Responding) {{ 'yes' }}"))
            if time.time() > DEADLINE:
                break

        # The File Manager is open now (the last page): each of its sections, then the search engine.
        for section in FILE_MANAGER_SECTIONS:
            out = script('uia2.ps1', '-Action', 'clicktext', '-Value', section)
            time.sleep(2)
            check(f'File Manager section opens: {section}', 'NOT FOUND' not in out and 'NO WINDOW' not in out, out[:200])
        script('uia2.ps1', '-Action', 'clicktext', '-Value', 'File Browser')
        time.sleep(2)
        present = ''
        for _ in range(6):
            script('uia2.ps1', '-Action', 'tab', '-Value', 'Search')
            time.sleep(3)
            present = script('uia2.ps1', '-Action', 'names', '-Value', 'Build Index')
            if 'Build Index' in present:
                break
        missing = script('uia2.ps1', '-Action', 'texts', '-Value', 'nexus_core')
        check('Search opens and the search engine is loaded', 'Build Index' in present and 'nexus_core' not in missing,
              (present[:120], missing[:200]))
        dialogs = other_windows(proc.pid)
        check('no dialog left open', not dialogs, dialogs)
    finally:
        close_app()
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            proc.kill()
    time.sleep(2)
    new = startup_lines()[before:]
    errors = [line for line in new if 'Error' in line or 'Exception' in line] + log_errors(sizes)
    check('no error in the startup log or the app log, closing included', not errors, errors[:5])
    check('closes cleanly (no "closed unexpectedly" mark left)', not os.path.exists(marker), marker)
    return 0 if all(ok for _, ok, _ in results) else 1


if __name__ == '__main__':
    code = main()
    os.makedirs(WORK, exist_ok=True)
    with open(os.path.join(WORK, 'results.txt'), 'w', encoding='utf-8') as fh:
        for name, ok, detail in results:
            fh.write(f"{'PASS' if ok else 'FAIL'}\t{name}\t{detail}\n")
    passed = sum(1 for _, ok, _ in results if ok)
    print(f'== CI smoke: {passed}/{len(results)} passed')
    sys.exit(code)
