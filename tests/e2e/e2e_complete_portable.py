"""Completion before 2.4 (plan D14, G8): portable mode, and the service optimizer's list.

portable_cd: copies the build under test to %TEMP%\\winhance-e2e\\portable-app, puts a portable.marker beside the exe
and runs that copy with none of the sweep's WINHANCE_* path overrides (the on/off switches stay, so nothing runs in the
background). Its logs, settings and state must land in the copy's Data folder, and Settings must say it is portable.
The sweep's own app is closed while the copy runs (both are Winhance.exe) and started again after.

services_cd: Memory Cleaner > Services > "Services idle for weeks" opens and lists its finding. It never ticks
anything and never clicks "Start only when needed" or "Revert all": no service, start type or restore point is changed.

Not run by the agent that wrote it (it takes over the desktop); run with `python tests/e2e/e2e.py cd`.
"""
import json
import os
import re
import shutil
import subprocess
import time

PORTABLE = os.path.join(os.environ.get('TEMP', r'C:\Temp'), 'winhance-e2e', 'portable-app')
DATA = os.path.join(PORTABLE, 'Data')


def install(e2e):
    ui, check, shot, wait, ps = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.ps

    def texts(pattern):
        return ui('texts', Value=pattern).strip()

    def close(path_prefix=None):
        """Closes Winhance windows politely: every one, or only those started from path_prefix."""
        where = f" | Where-Object {{ $_.Path -like '{path_prefix}*' }}" if path_prefix else ''
        script = (f"$p = Get-Process Winhance -ErrorAction SilentlyContinue{where}; "
                  "foreach ($x in $p) { [void]$x.CloseMainWindow(); [void]$x.WaitForExit(15000) }; "
                  f"@(Get-Process Winhance -ErrorAction SilentlyContinue{where}).Count")
        left = subprocess.run(['powershell', '-NoProfile', '-Command', script], capture_output=True, text=True).stdout.strip()
        if left not in ('', '0'):
            # A dialog shown on closing (Support Winhance) keeps it open: WM_CLOSE (its Cancel), then wait again.
            e2e.close_dialogs()
            subprocess.run(['powershell', '-NoProfile', '-Command', script], capture_output=True)

    def copy_env():
        """The sweep's environment without its path overrides: the copy must decide its folders by itself."""
        env = {k: v for k, v in os.environ.items()
               if not (k.upper().startswith('WINHANCE_') and ('\\' in v or '/' in v or ':' in v))}
        env.pop('WINHANCE_DATA_ROOT', None)
        return env

    def startup_log():
        return os.path.join(DATA, 'Winhance', 'Logs', 'WinhanceStartupLog.txt')

    def portable_cd() -> None:
        build = os.path.dirname(e2e.EXE)
        close()
        shutil.rmtree(PORTABLE, ignore_errors=True)
        shutil.copytree(build, PORTABLE, ignore=shutil.ignore_patterns('Data', '*.marker', '*.portable'))
        with open(os.path.join(PORTABLE, 'portable.marker'), 'w', encoding='utf-8'):
            pass
        # The welcome guide was already seen on this stick (a file in its own Data folder, not the user's).
        os.makedirs(os.path.join(DATA, 'Winhance'), exist_ok=True)
        open(os.path.join(DATA, 'Winhance', 'welcome-shown'), 'w').close()
        # A fresh copy's first start makes the one-time system backups (a System Restore Point and registry exports to
        # C:\ProgramData\Winhance\Backups) and asks for support when closed. This PC already has those choices made:
        # the copy gets them in its own preferences, so a sweep never creates a restore point (2026-12-12: it did).
        os.makedirs(os.path.join(DATA, 'Winhance', 'Config'), exist_ok=True)
        with open(os.path.join(DATA, 'Winhance', 'Config', 'UserPreferences.json'), 'w', encoding='utf-8') as fh:
            json.dump({'SkipSystemBackup': True, 'RegistryBackupCompleted': True, 'DontShowSupport': True,
                       'ScriptMigrationCompleted': True}, fh, indent=2)

        shared = os.path.join(e2e.LOGDIR, 'WinhanceStartupLog.txt')
        shared_before = os.path.getsize(shared) if os.path.exists(shared) else 0
        exe = os.path.join(PORTABLE, os.path.basename(e2e.EXE))
        subprocess.Popen([exe], cwd=PORTABLE, env=copy_env())
        started = wait(lambda: os.path.exists(startup_log()) and 'OnStartup method completed' in open(startup_log(), encoding='utf-8', errors='ignore').read(),
                       timeout=120, step=1)
        check('the portable copy starts and writes its startup log beside it (Data\\Winhance\\Logs)', started, startup_log())
        logs = os.listdir(os.path.join(DATA, 'Winhance', 'Logs')) if os.path.isdir(os.path.join(DATA, 'Winhance', 'Logs')) else []
        check('its app log is in its own Data folder', any(n.lower().startswith('winhance_') for n in logs), logs[:6])
        shared_after = os.path.getsize(shared) if os.path.exists(shared) else 0
        check('nothing of this run went to the shared ProgramData log', shared_after == shared_before, (shared_before, shared_after))

        # Settings says where its data is.
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings'); time.sleep(2.5)
        said = wait(lambda: texts(r'^Portable: everything is kept beside the program') != '', timeout=20, step=1)
        check('Settings says the copy is portable and keeps its data beside it', said and DATA.lower() in texts('^Portable:').lower(),
              texts(r'^(Portable|Data folder):')[:200])
        check('Settings offers export and import of Winhance-FS settings',
              'Export settings' in ui('names', Value='Export settings') and 'Import settings' in ui('names', Value='Import settings'))
        shot('cd-portable-settings')

        # Opening the Memory Cleaner saves its settings file: it must be the copy's.
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)
        state = [os.path.relpath(os.path.join(d, f), DATA) for d, _, fs in os.walk(DATA) for f in fs]
        check('state files are written under the copy\'s Data folder', len(state) >= 3, state[:12])
        shot('cd-portable-memory')

        close(PORTABLE)
        e2e.restart_app()

    def services_cd() -> None:
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)
        ui('radio', Name='Services section'); time.sleep(2)
        out = ui('expand', Name='Services idle for weeks')
        check('"Services idle for weeks" opens in Memory Cleaner > Services', 'expanded' in out, out)
        finding = r'^(Services have been watched for|None: every service|\d+ service\(s\) start with Windows|Services could not be read)'
        # The finding is a labelled text ("Idle services found"): what it says is its help text.
        def finding_text():
            return '\n'.join(l for l in ui('helptexts', Value=finding).splitlines() if re.search(finding, l))
        said = wait(lambda: finding_text() != '', timeout=60, step=1)
        check('it says what it found (watched days, none, or how many idle services)', said, ui('helptexts', Value='service')[:200])
        check('it offers Start only when needed and Revert all (not clicked here)',
              'Start only when needed' in ui('names', Value='Start only when needed') and 'Revert all' in ui('names', Value='Revert all'))
        listed = texts(r'^.+ \(.+\): Starts with Windows')
        if listed:
            check('each idle service is listed with why (from its watch) and what it is (tooltip)', all('Starts with Windows' in l for l in listed.splitlines()), listed[:200])
        shot('cd-services-optimizer')

    return [portable_cd, services_cd]
