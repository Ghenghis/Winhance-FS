"""Plan D7 check (mode cx): what Explorer's right-click menu entries do in the app.

Explorer's entries (classic menu, and Windows 11's through the Setup's sparse package) start Winhance.exe with
"--open", "--search-inside" or "--what-changed" and a folder; when Winhance-FS is already running, that second start
(or the Windows 11 handler) hands the request to it on its pipe. This section does what Explorer does, without
Explorer and without adding anything to Explorer's menu or the registry: it starts the app's own exe with each switch
while the sweep's app runs, then checks the page the running app shows (and the startup log line it writes). Then it
closes the app and starts it once with a request (the first start), and looks at the Settings row (never clicks Add).

usage: python e2e.py cx
"""
import os
import subprocess
import time
import uuid


def install(e2e):
    ui, check, shot, wait, SB, EXE, LOGDIR = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.SB, e2e.EXE, e2e.LOGDIR
    startup = os.path.join(LOGDIR, 'WinhanceStartupLog.txt')

    def log_lines():
        try:
            with open(startup, encoding='utf-8', errors='ignore') as fh:
                return fh.read().splitlines()
        except OSError:
            return []

    def folder(name):
        path = os.path.join(SB, 'explorer-cx', f'{name}-{uuid.uuid4().hex[:6]}')
        os.makedirs(path, exist_ok=True)
        with open(os.path.join(path, 'note.txt'), 'w', encoding='utf-8') as fh:
            fh.write('explorer check')
        return path

    def hand_over(command_line, action, path, timeout=30):
        """Starts Winhance.exe as Explorer does (an exact command line) and waits for the running app to show it."""
        before = len(log_lines())
        e2e.mark(f'explorer request: {command_line}')
        subprocess.Popen(command_line)
        expected = f'Explorer request shown: {action} {path}'
        shown = wait(lambda: any(expected in l for l in log_lines()[before:]), timeout=timeout, step=0.5)
        time.sleep(1.5)
        return shown, [l for l in log_lines()[before:] if 'Explorer request' in l or 'running instance' in l]

    def explorer_open_cx() -> None:
        path = folder('open')
        shown, lines = hand_over(f'"{EXE}" --open "{path}"', 'Open', path)
        check('cx: "Open in Winhance-FS" hands the folder to the running app', shown, ' | '.join(lines)[:300])
        check('cx: the second start said it handed the request over',
              any('Handed the Explorer request to the running instance' in l for l in lines), ' | '.join(lines)[:300])
        edits = ui('edits')
        check('cx: the File Browser shows the folder', path.lower() in edits.lower(), edits[:300])
        shot('cx-open')

    def explorer_drive_cx() -> None:
        # Explorer's "%V" for a drive is "C:\": its backslash escapes the closing quote (the app reads C:" as C:\).
        shown, lines = hand_over(f'"{EXE}" --open "C:\\"', 'Open', 'C:\\')
        check('cx: "Open in Winhance-FS" on a drive opens the drive', shown, ' | '.join(lines)[:300])
        shot('cx-drive')

    def explorer_search_cx() -> None:
        path = folder('search')
        shown, lines = hand_over(f'"{EXE}" --search-inside "{path}"', 'SearchInside', path)
        check('cx: "Search inside with Winhance-FS" shows Search inside files', shown, ' | '.join(lines)[:300])
        said = ui('texts', Value='not in the index yet|Searching inside')
        check('cx: Inside files offers to read the folder (or searches it)', path.lower() in said.lower(), said[:300])
        shot('cx-search-inside')

    def explorer_changes_cx() -> None:
        path = folder('changes')
        shown, lines = hand_over(f'"{EXE}" --what-changed "{path}"', 'WhatChanged', path)
        check('cx: "What changed here" shows Activity', shown, ' | '.join(lines)[:300])
        combos = ui('combos')
        check('cx: Activity is set to the folder', path.lower() in combos.lower(), combos[:300])
        shot('cx-what-changed')

    def explorer_ignored_cx() -> None:
        # A folder that does not exist, and a switch the app does not have: the running app shows nothing.
        before = len(log_lines())
        subprocess.Popen(f'"{EXE}" --open "{os.path.join(SB, "explorer-cx", "missing-" + uuid.uuid4().hex[:6])}"')
        subprocess.Popen(f'"{EXE}" --run "{SB}"')
        time.sleep(8)
        shown = [l for l in log_lines()[before:] if 'Explorer request shown' in l]
        check('cx: a missing folder or an unknown switch is ignored', not shown, ' | '.join(shown)[:300])

    def explorer_first_start_cx() -> None:
        # The first start with a request: close the app, start it with "--what-changed", the page shows the folder.
        path = folder('first')
        subprocess.run(['powershell', '-NoProfile', '-Command',
                        "$p=Get-Process Winhance -ErrorAction SilentlyContinue; if($p){[void]$p.CloseMainWindow(); [void]$p.WaitForExit(15000)}"],
                       capture_output=True)
        shown, lines = hand_over(f'"{EXE}" --what-changed "{path}"', 'WhatChanged', path, timeout=150)
        check('cx: a first start with "What changed here" opens Activity for the folder', shown, ' | '.join(lines)[:300])
        combos = ui('combos')
        check('cx: Activity is set to the folder after a first start', path.lower() in combos.lower(), combos[:300])
        shot('cx-first-start')

    def explorer_settings_cx() -> None:
        # The Settings row for a portable copy: it says where the entries are. Add is never clicked here (it would
        # change this PC's Explorer menu).
        # Settings is a navigation button, not a text: pressed as the other modes do (cd), then its row is waited for.
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings')
        pattern = "Explorer's right-click menu|Not in Explorer's menu|In Explorer's menu for you|Added by the setup"
        wait(lambda: "Explorer's right-click menu" in ui('texts', Value=pattern), timeout=20, step=1)
        said = ui('texts', Value=pattern)
        check("cx: Settings has the Explorer's right-click menu row with its state",
              "Explorer's right-click menu" in said and any(state in said for state in ("Not in Explorer's menu", "In Explorer's menu for you", 'Added by the setup')), said[:300])
        shot('cx-settings')

    return [explorer_open_cx, explorer_drive_cx, explorer_search_cx, explorer_changes_cx, explorer_ignored_cx,
            explorer_first_start_cx, explorer_settings_cx]
