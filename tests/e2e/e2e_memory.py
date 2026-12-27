"""2.0.0 Memory Cleaner checks (imported by e2e.py; mode 'memory').

Drives the real page and verifies every result outside the app: memory figures, quick and deep clean, a hung window
found and ended from the process list, a 300 MB process trimmed, a test service stuck starting force-stopped from the
service list, and a suggestion applied. Only processes and a service the sweep creates itself are ended or stopped:
every confirmation is read first and answered Yes only when it names the sweep's own process or service.
"""
import os
import shutil
import subprocess
import tempfile
import time
import uuid
from typing import Any, Callable, List, Protocol

POWERSHELL = os.path.expandvars(r'%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe')
SC = os.path.expandvars(r'%SystemRoot%\System32\sc.exe')
PING = os.path.expandvars(r'%SystemRoot%\System32\PING.EXE')
TIMEOUT = 60  # seconds for any helper command


def alive(proc: subprocess.Popen) -> bool:
    """Whether the sweep's own child process is still running (its handle, not a reusable PID)."""
    return proc.poll() is None


def working_set_mb(pid: int) -> float:
    try:
        out = subprocess.run([POWERSHELL, '-NoProfile', '-Command', f'(Get-Process -Id {pid}).WorkingSet64 / 1MB'],
                             capture_output=True, text=True, timeout=TIMEOUT).stdout.strip()
        return float(out.replace(',', '.'))
    except (ValueError, subprocess.TimeoutExpired):
        return -1


def hung_window(title: str) -> subprocess.Popen:
    """A window whose thread blocks: Windows reports it "Not responding" within seconds."""
    cmd = ("Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; "
           f"$f.Text = '{title}'; $f.Show(); [System.Windows.Forms.Application]::DoEvents(); "
           "[System.Threading.Thread]::Sleep(180000)")
    return subprocess.Popen([POWERSHELL, '-NoProfile', '-Command', cmd])


def memory_hog() -> subprocess.Popen:
    return subprocess.Popen([POWERSHELL, '-NoProfile', '-Command',
                             '$a = New-Object byte[] (300MB); for ($i = 0; $i -lt $a.Length; $i += 4096) { $a[$i] = 1 }; Start-Sleep -Seconds 180'])


def stop(procs: List[subprocess.Popen]) -> None:
    for p in procs:
        if p.poll() is None:
            p.kill()


def host_state(exe: str, timeout: float = TIMEOUT) -> str:
    """'running', 'absent' or 'unknown' (the query failed or timed out) for the sweep's copy of PING (its service's
    host). Unknown is never taken as either answer."""
    # The quick look first: the copy's file name is its own, and Windows ends the test service 30 seconds after its start,
    # so an answer that takes seconds can come too late.
    if timeout > 0:
        try:
            quick = subprocess.run(['tasklist', '/fo', 'csv', '/nh', '/fi', f'imagename eq {os.path.basename(exe)}'], capture_output=True, text=True, timeout=timeout)
            if quick.returncode == 0 and os.path.basename(exe).lower() in quick.stdout.lower():
                return 'running'
        except (subprocess.TimeoutExpired, OSError):
            pass
    literal = exe.replace("'", "''")
    script = (f"try {{ $n = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {{ $_.ExecutablePath -eq '{literal}' }}).Count; "
              "'COUNT=' + $n } catch { 'ERROR' }")
    if timeout <= 0:
        return 'unknown'  # no time left: no probe, no answer
    try:
        result = subprocess.run([POWERSHELL, '-NoProfile', '-Command', script], capture_output=True, text=True, timeout=timeout)
    except (subprocess.TimeoutExpired, OSError):  # timed out, or PowerShell could not be started
        return 'unknown'
    out = result.stdout.strip()
    # Only a successful run that printed exactly one count is an answer; anything else (CIM error, PowerShell failure,
    # stray output) is unknown, never "absent".
    if result.returncode != 0 or not out.startswith('COUNT=') or not out[6:].isdigit():
        return 'unknown'
    return 'running' if int(out[6:]) > 0 else 'absent'


def end_test_service_host(exe: str) -> None:
    """Ends the sweep's own service host: the process running its uniquely named copy of PING, whatever the UI did.
    Each candidate is opened once, its program path is read on that handle, and only then is it ended through the
    same handle, so a process ID reused by another program in between is never touched."""
    import ctypes
    from ctypes import wintypes
    literal = exe.replace("'", "''")  # a PowerShell single-quoted string
    script = f"Get-CimInstance Win32_Process | Where-Object {{ $_.ExecutablePath -eq '{literal}' }} | ForEach-Object {{ $_.ProcessId }}"
    try:
        out = subprocess.run([POWERSHELL, '-NoProfile', '-Command', script], capture_output=True, text=True, timeout=TIMEOUT).stdout
    except subprocess.TimeoutExpired:
        return
    k32 = ctypes.WinDLL('kernel32', use_last_error=True)
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    k32.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    terminate_and_query = 0x0001 | 0x1000  # PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION
    for pid in (int(x) for x in out.split() if x.strip().isdigit()):
        h = k32.OpenProcess(terminate_and_query, False, pid)
        if not h:
            continue
        try:
            buf = ctypes.create_unicode_buffer(1024)
            size = wintypes.DWORD(len(buf))
            if k32.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)) and os.path.normcase(buf.value) == os.path.normcase(exe):
                k32.TerminateProcess(h, 1)
        finally:
            k32.CloseHandle(h)


def sc(*args: str, timeout: float = TIMEOUT) -> str:
    if timeout <= 0:
        return ''  # no time left: no probe
    try:
        return subprocess.run([SC, *args], capture_output=True, text=True, timeout=timeout).stdout
    except subprocess.TimeoutExpired:
        return ''


class Harness(Protocol):
    """What e2e.py passes to install()."""
    ui: Callable[..., str]
    check: Callable[..., None]
    wait: Callable[..., bool]
    shot: Callable[[str], None]
    ps: Callable[..., str]
    SB: str


def install(e2e: Any) -> List[Callable[[], None]]:
    h: Harness = e2e
    ui, check, wait, shot, ps = h.ui, h.check, h.wait, h.shot, h.ps

    def names(prefix: str) -> List[str]:
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def texts(pattern: str) -> List[str]:
        return [t for t in ui('texts', Value=pattern).splitlines() if t.strip()]

    def combo(name: str, value: str, took: Callable[[], bool] = lambda: True) -> bool:
        """Selects a value in the named combo box and confirms it by what the page then shows (took). The box's own
        reported value cannot be used: Windows' UI Automation reports it empty for these boxes."""
        for _ in range(3):
            line = next((l for l in ui('combos').splitlines() if f'] {name} =' in l), None)
            if line is None:
                return False
            ui('combo', Index=int(line[1:line.index(']')]), Value=value)
            if wait(took, timeout=10, step=1):
                return True
        return False

    def rows() -> List[str]:
        return [r for r in ui('rows', Index=0).splitlines() if r.strip()]

    def set_field(name: str, value: str) -> bool:
        """Replaces the whole text of the named box, reads it back, and tries again when it differs (stray keystrokes
        reaching the app while the sweep runs have appended to it before)."""
        for _ in range(3):
            ui('setnamed', Name=name, Value=value)
            time.sleep(0.4)
            values = [l.split('] ', 1)[1] if '] ' in l else '' for l in ui('edits').splitlines()]
            if value in values:
                return True
        return False

    def own_rows(pid: int) -> List[str]:
        """Process rows whose PID column (the third cell) is the sweep's own process."""
        return [r for r in rows() if len(r.split('|')) > 2 and r.split('|')[2].strip() == str(pid)]

    def show_only(pid: int) -> bool:
        """Narrows the process list to the sweep's own process (search by its PID) and confirms that it is the only row,
        so a selection can never land on another program's row."""
        set_field('Find process', str(pid)); time.sleep(1)
        ui('btnname', Value='Refresh')
        return wait(lambda: len(rows()) == 1 and len(own_rows(pid)) == 1, timeout=20, step=1)

    def confirm_if(title: str, expected: str) -> str:
        """Reads the confirmation and answers Yes only when it names the sweep's own target (else No)."""
        msg = ps('msgbox.ps1', '-Title', title)
        ps('msgbox.ps1', '-Title', title, '-Button', 'Yes' if expected in msg else 'No')
        return msg

    def open_page() -> None:
        ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)

    def memory_overview() -> None:
        open_page()
        check('Memory Cleaner opens from Advanced Tools', 'Memory overview' in names('Memory overview') and 'Processes section' in names('Processes section'))
        ui('radio', Name='Memory overview'); time.sleep(1)
        sizes = texts(r'^\d+(\.\d)? (GB|MB)')
        check('the memory map shows real figures (total, available, standby, free...)', len(sizes) >= 5, sizes[:8])
        check('it runs as Administrator, so the cache lists are read', not texts('^Not running as Administrator'))

        # Real motion: right after Refresh Memory Map the bar is drawn narrower and grows to full width, segment by
        # segment (the same measurement as the Drive Atlas bar).
        out = ui('growth', Name='Refresh Memory Map', Value=r'^Memory composition$')
        samples = [tuple(int(x) for x in w.split('@')) for w in out.split() if '@' in w]
        drawn = [w for w, _ in samples if w > 0]
        partial = [w for w in drawn if w < max(drawn, default=0) * 0.98]
        # The bar also updates live every 2 seconds; its four parts' rounded widths can then add up a pixel apart.
        grew = len(drawn) > 3 and len(partial) >= 1 and drawn[-1] >= max(drawn) * 0.99
        check('the memory bar grows in when it is redrawn (animation)', grew, samples[:14])
        segments = names('In use: ') + names('Modified: ') + names('Standby (cache): ') + names('Free: ')
        check('the memory bar has its four coloured parts with their sizes', len(segments) >= 4, segments[:4])

        ui('btnname', Value='Quick Clean')
        done = wait(lambda: bool(texts('^Quick clean at')), timeout=60, step=1)
        result = texts('^Quick clean at')
        check('Quick Clean reports the memory it made available', done and 'available' in (result or [''])[0], result)
        check('Quick Clean ran its two operations', len(texts('^✓ ')) == 2, texts('^[✓✗] '))

        ui('btnname', Value='Deep Clean')
        done = wait(lambda: bool(texts('^Deep clean at')), timeout=120, step=1)
        # The summary line can show a moment before the list of steps is drawn: wait for the steps themselves.
        wait(lambda: len(texts('^[✓✗] ')) >= 7, timeout=15, step=1)
        steps = texts('^[✓✗] ')
        check('Deep Clean runs all seven operations successfully', done and len(steps) == 7 and all(s.startswith('✓') for s in steps), steps)
        shot('memory-overview')

    def memory_processes() -> None:
        title = 'wfs-e2e-hung-' + uuid.uuid4().hex[:8]
        hung = hung_window(title)
        procs = [hung]
        try:
            hog = memory_hog()
            procs.append(hog)
            wait(lambda: working_set_mb(hog.pid) > 250, timeout=30, step=1)
            time.sleep(6)  # Windows marks the window hung after a few seconds
            ui('radio', Name='Processes section'); time.sleep(1)
            set_field('Find process', ''); time.sleep(0.5)
            # Taken when the list shows rows and every one is marked "Not responding".
            chosen = combo('Process filter', 'Not responding', lambda: bool(rows()) and all('Not responding' in r for r in rows()))
            check('the "Not responding" filter shows only programs that are not responding', chosen, rows()[:3])
            # The row is found by the fixture's own PID, never by the first matching name, so the filter's state can
            # never put another program's row under the cursor.
            alone = show_only(hung.pid)
            listed = own_rows(hung.pid)
            check('the hung window is listed under "Not responding"', alone and 'Not responding' in listed[0], rows()[:3])
            shot('memory-processes-not-responding')
            if alone:
                ui('select', Index=0, Value='powershell.exe')
                ui('btnname', Value='End Process'); time.sleep(1)
                msg = confirm_if('End processes', f'({hung.pid})')  # Yes only when it names the fixture's PID
            else:
                msg = 'not asked: the fixture row could not be isolated'
            check('ending asks first and names the process', f'({hung.pid})' in msg, msg[:200])
            check('Yes ends the hung program', wait(lambda: not alive(hung), timeout=15))

            # Taken when the memory hog (it has no window, so "Not responding" hides it) is listed by its PID.
            set_field('Find process', str(hog.pid)); time.sleep(0.5)
            check('the "All processes" filter lists every process', combo('Process filter', 'All processes', lambda: len(own_rows(hog.pid)) == 1), rows()[:3])
            alone = show_only(hog.pid)
            before = working_set_mb(hog.pid)
            ui('select', Index=0, Value='powershell.exe')
            ui('btnname', Value='Trim Memory')
            trimmed = wait(lambda: bool(texts('^Trimmed 1 of 1')), timeout=20, step=1)
            after = working_set_mb(hog.pid)
            check('Trim Memory moves a 300 MB process out of RAM', trimmed and before > 250 and 0 <= after < 100,
                  f'{before:.0f} MB -> {after:.0f} MB | rows: {rows()[:2]} | status: {texts("^(Trimmed|Select|Reading|Could)")[:2]}')

            ui('select', Index=0, Value='powershell.exe')
            ui('btnname', Value='End Process Tree'); time.sleep(1)
            confirm_if('End processes', f'({hog.pid})')
            check('End Process Tree ends it', wait(lambda: not alive(hog), timeout=15))
            set_field('Find process', '')

            combo('Process filter', 'All processes')
            set_field('Find process', 'csrss'); time.sleep(1)
            ui('select', Index=0, Value='csrss.exe')
            ui('btnname', Value='End Process'); time.sleep(1.5)
            status = texts('cannot be ended')
            asked = ps('msgbox.ps1', '-Title', 'End processes')
            if 'NO MESSAGEBOX' not in asked:
                ps('msgbox.ps1', '-Title', 'End processes', '-Button', 'No')
            check('a process Windows needs is refused without asking', bool(status) and 'NO MESSAGEBOX' in asked, status)
            set_field('Find process', '')
        finally:
            stop(procs)

    def memory_services() -> None:
        # The test service runs a copy of PING under a name of its own, so cleanup can match its host exactly.
        name = 'WfsE2eStuck' + uuid.uuid4().hex[:6]
        folder = tempfile.mkdtemp(prefix=name + '-')
        exe = os.path.join(folder, name + '.exe')
        starter = None
        attempted = False  # once sc create was called, cleanup deletes the service and checks it is gone
        try:
            # Setup is inside the cleanup scope: a failure while copying or creating still removes what was made.
            shutil.copyfile(PING, exe)
            attempted = True
            sc('create', name, 'binPath=', f'"{exe}" -n 300 127.0.0.1', 'start=', 'demand')  # program path quoted
            ui('radio', Name='Services section'); time.sleep(2)
            wait(lambda: len(rows()) > 0, timeout=30, step=1)
            summary = texts(r'^\d+ of \d+ services; \d+ running')
            running = int(summary[0].split(';')[1].split()[0]) if summary else 0
            check('the service list shows the running services', running > 40, summary)
            # Started only now: Windows' service manager gives up on a service that does not start within 30 seconds,
            # and the steps below must happen while it is still starting.
            starter = subprocess.Popen([SC, 'start', name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            combo('Service filter', 'Starting or stopping')
            ui('btnname', Value='Refresh')
            wait(lambda: any(name in r for r in rows()), timeout=20, step=1)
            listed = rows()
            check('a service stuck starting is listed as starting', any(name in r and 'Starting' in r for r in listed), listed[:4])
            shot('memory-services-stuck')
            ui('select', Index=0, Value=name)
            ui('btnname', Value='Force Stop'); time.sleep(1)
            msg = confirm_if('Force stop services', name)
            check('Force Stop asks first', name in msg, msg[:200])
            # It never ran, so no process is tied to it with certainty: Force Stop ends nothing and says why.
            done = wait(lambda: bool(texts('^Force stop: 0 of 1 done')), timeout=40, step=1)
            result = (texts('^Force stop: ') or [''])[0]  # the status line, not the button label
            state, host = sc('query', name), host_state(exe)
            check('Force Stop leaves a service that never ran alone and says why',
                  done and 'cannot be tied to the service' in result and 'START_PENDING' in state and host == 'running',
                  result[:200] + f' | host {host} | ' + state.replace('\n', ' ')[:120])
            combo('Service filter', 'Running')
        finally:
            try:
                if starter is not None:
                    stop([starter])
                end_test_service_host(exe)
            finally:
                try:
                    if attempted:
                        cleanup_service(name, exe)
                finally:
                    shutil.rmtree(folder, ignore_errors=True)

    def cleanup_service(name: str, exe: str) -> None:
        """Deletes the test service and confirms, within 30 seconds, that its host exited and the service is gone.
        Every probe gets only the time left; the last answers are what is reported."""
        sc('delete', name)
        deadline = time.time() + 30
        last_host, last_query = 'unknown', ''
        while time.time() < deadline:
            last_host = host_state(exe, timeout=deadline - time.time())
            if time.time() < deadline:
                last_query = sc('query', name, timeout=deadline - time.time())
            if last_host == 'absent' and 'FAILED 1060' in last_query:
                break
            time.sleep(max(0.0, min(1.0, deadline - time.time())))
        gone = last_host == 'absent' and 'FAILED 1060' in last_query
        check('the test service and its process are removed afterwards', gone, f"host: {last_host} | {last_query.strip()[:160]}")

    def memory_suggestions() -> None:
        title = 'wfs-e2e-suggest-' + uuid.uuid4().hex[:8]
        hung = hung_window(title)
        try:
            time.sleep(9)
            ui('radio', Name='Memory overview'); time.sleep(1)
            ui('btnname', Value='Find What to Clean')
            found = wait(lambda: bool(texts(r'suggestion\(s\)|Nothing needs cleaning')), timeout=40, step=1)
            summary = texts(r'suggestion\(s\)|Nothing needs cleaning')
            check('Find What to Clean summarizes what it found', found, summary)
            suggested = [n for n in names('End ') if 'not responding' in n]
            target = [n for n in suggested if 'powershell.exe' in n]
            check('the hung window is suggested for ending', bool(target), suggested[:5])
            check('no part of Windows is suggested for ending', not any(x in n for n in suggested for x in ('dwm.exe', 'csrss.exe', 'explorer.exe')), suggested[:5])
            shot('memory-suggestions')
            if target:
                ui('btnname', Value=target[0]); time.sleep(1)
                msg = confirm_if('Memory Cleaner', title)  # Yes only for the sweep's own window
                check('applying the suggestion ends it', title in msg and wait(lambda: not alive(hung), timeout=15), msg[:200])
        finally:
            stop([hung])

    def memory_history() -> None:
        # Real motion: a section slides up into place when it is shown (measured on the Overview, whose element tree
        # is small enough to sample during the 260 ms slide).
        ui('radio', Name='Processes section'); time.sleep(1.5)
        out = ui('slide', Name='Memory overview', Value='Refresh Memory Map')
        tops = [float(t.split('@')[0]) for t in out.split() if '@' in t and t.split('@')[0] not in ('none', '-Infinity', 'Infinity')]
        slid = len(tops) > 2 and tops[0] > tops[-1] + 2 and all(b <= a + 0.5 for a, b in zip(tops, tops[1:]))
        check('a Memory Cleaner section slides into place when shown (animation)', slid, out.split()[:8])
        ui('radio', Name='History section'); time.sleep(2)
        recording = wait(lambda: bool(texts('^Recording every 30 seconds in the background')), timeout=20, step=1)
        check('memory history records in the background from the start', recording, texts('^(Recording|On;|Off|History)')[:2])
        listed = wait(lambda: len(rows()) > 0, timeout=40, step=2)
        # The history keeps 6 hours, so the top row can be a program that ran briefly long ago (one sample, no chart).
        # Select the first shown row whose process still runs (and is the first row of that name, as select matches
        # by name), then wait for its chart (two samples, 30 s apart).
        if listed:
            alive = set(e2e.ps_cmd('(Get-Process).Id -join " "').split()) if hasattr(e2e, 'ps_cmd') else set(
                subprocess.run(['powershell', '-NoProfile', '-Command', '(Get-Process).Id -join " "'],
                               capture_output=True, text=True).stdout.split())
            seen = set()
            for r in rows():
                cells = [c.strip() for c in r.split('|')]
                if len(cells) > 1 and cells[0] not in seen:
                    seen.add(cells[0])
                    if cells[1] in alive:
                        ui('select', Index=0, Value=cells[0]); time.sleep(1)
                        break
        charted = listed and wait(lambda: bool(texts(': memory over ')), timeout=70, step=3)
        check('the History section lists the recorded programs with a chart', charted, rows()[:2])
        # G0: background jobs start no console, window or tool: the app has no child processes while it records.
        script = ("$app = (Get-Process Winhance | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1).Id; "
                  "try { 'CHILDREN=' + @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { $_.ParentProcessId -eq $app }).Count } catch { 'ERROR' }")
        try:
            out = subprocess.run([POWERSHELL, '-NoProfile', '-Command', script], capture_output=True, text=True, timeout=TIMEOUT).stdout.strip()
        except (subprocess.TimeoutExpired, OSError):
            out = 'ERROR'
        check('background jobs run hidden: the app has started no console or tool process', out == 'CHILDREN=0', out)
        shot('memory-history')

    return [memory_overview, memory_processes, memory_services, memory_suggestions, memory_history]
