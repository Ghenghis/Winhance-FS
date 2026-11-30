"""2.0.0 Memory Cleaner checks (imported by e2e.py; mode 'memory').

Drives the real page and verifies every result outside the app: memory figures, quick and deep clean, a hung window
found and ended from the process list, a 300 MB process trimmed, a test service stuck starting force-stopped from the
service list, and a suggestion applied. Only processes and a service the sweep creates itself are ended or stopped.
"""
import os
import subprocess
import time
import uuid

POWERSHELL = os.path.expandvars(r'%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe')
SC = os.path.expandvars(r'%SystemRoot%\System32\sc.exe')
PING = os.path.expandvars(r'%SystemRoot%\System32\PING.EXE')


def alive(pid):
    out = subprocess.run(['tasklist', '/FI', f'PID eq {pid}', '/NH'], capture_output=True, text=True).stdout
    return str(pid) in out


def working_set_mb(pid):
    out = subprocess.run([POWERSHELL, '-NoProfile', '-Command', f'(Get-Process -Id {pid}).WorkingSet64 / 1MB'],
                         capture_output=True, text=True).stdout.strip()
    try:
        return float(out.replace(',', '.'))
    except ValueError:
        return -1


def hung_window(title):
    """A window whose thread blocks: Windows reports it "Not responding" within seconds."""
    cmd = ("Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; "
           f"$f.Text = '{title}'; $f.Show(); [System.Windows.Forms.Application]::DoEvents(); "
           "[System.Threading.Thread]::Sleep(180000)")
    return subprocess.Popen([POWERSHELL, '-NoProfile', '-Command', cmd])


def install(e2e):
    ui, check, wait, shot, ps = e2e.ui, e2e.check, e2e.wait, e2e.shot, e2e.ps

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def texts(pattern):
        return [t for t in ui('texts', Value=pattern).splitlines() if t.strip()]

    def combo(name, value):
        for line in ui('combos').splitlines():
            if f'] {name} =' in line:
                return ui('combo', Index=int(line[1:line.index(']')]), Value=value)
        return f'NO COMBO {name}'

    def rows():
        return [r for r in ui('rows', Index=0).splitlines() if r.strip()]

    def open_page():
        ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)

    def memory_overview():
        open_page()
        check('Memory Cleaner opens from Advanced Tools', 'Memory overview' in names('Memory overview') and 'Processes section' in names('Processes section'))
        ui('radio', Name='Memory overview'); time.sleep(1)
        sizes = texts(r'^\d+(\.\d)? (GB|MB)')
        check('the memory map shows real figures (total, available, standby, free...)', len(sizes) >= 5, sizes[:8])
        check('it runs as Administrator, so the cache lists are read', not texts('^Not running as Administrator'))

        ui('btnname', Value='Quick Clean')
        done = wait(lambda: bool(texts('^Quick clean at')), timeout=60, step=1)
        result = texts('^Quick clean at')
        check('Quick Clean frees memory and says how much', done and 'available' in (result or [''])[0], result)
        check('Quick Clean ran its two operations', len(texts('^✓ ')) == 2, texts('^[✓✗] '))

        ui('btnname', Value='Deep Clean')
        done = wait(lambda: bool(texts('^Deep clean at')), timeout=120, step=1)
        steps = texts('^[✓✗] ')
        check('Deep Clean runs all seven operations successfully', done and len(steps) == 7 and all(s.startswith('✓') for s in steps), steps)
        shot('memory-overview')

    def memory_processes():
        title = 'wfs-e2e-hung-' + uuid.uuid4().hex[:8]
        hung = hung_window(title)
        hog = subprocess.Popen([POWERSHELL, '-NoProfile', '-Command',
                                '$a = New-Object byte[] (300MB); for ($i = 0; $i -lt $a.Length; $i += 4096) { $a[$i] = 1 }; Start-Sleep -Seconds 180'])
        try:
            wait(lambda: working_set_mb(hog.pid) > 250, timeout=30, step=1)
            time.sleep(6)  # Windows marks the window hung after a few seconds
            ui('radio', Name='Processes section'); time.sleep(1)
            combo('Process filter', 'Not responding')
            ui('btnname', Value='Refresh')
            wait(lambda: any(r.startswith('powershell.exe') for r in rows()), timeout=20, step=1)
            listed = rows()
            check('the hung window is listed under "Not responding"', any(title in r for r in listed) or any(r.startswith('powershell.exe') and 'Not responding' in r for r in listed), listed[:5])
            shot('memory-processes-not-responding')
            ui('select', Index=0, Value='powershell.exe')
            ui('btnname', Value='End Process'); time.sleep(1)
            msg = ps('msgbox.ps1', '-Title', 'End processes')
            check('ending asks first and names the process', f'({hung.pid})' in msg, msg[:200])
            ps('msgbox.ps1', '-Title', 'End processes', '-Button', 'Yes')
            check('Yes ends the hung program', wait(lambda: not alive(hung.pid), timeout=15))

            combo('Process filter', 'All processes')
            ui('setnamed', Name='Find process', Value=str(hog.pid)); time.sleep(1)
            ui('btnname', Value='Refresh')
            wait(lambda: any(r.startswith('powershell.exe') for r in rows()), timeout=20, step=1)
            before = working_set_mb(hog.pid)
            ui('select', Index=0, Value='powershell.exe')
            ui('btnname', Value='Trim Memory')
            trimmed = wait(lambda: bool(texts('^Trimmed 1 of 1')), timeout=20, step=1)
            after = working_set_mb(hog.pid)
            check('Trim Memory moves a 300 MB process out of RAM', trimmed and before > 250 and 0 <= after < 100, f'{before:.0f} MB -> {after:.0f} MB')

            ui('select', Index=0, Value='powershell.exe')
            ui('btnname', Value='End Process Tree'); time.sleep(1)
            ps('msgbox.ps1', '-Title', 'End processes', '-Button', 'Yes')
            check('End Process Tree ends it', wait(lambda: not alive(hog.pid), timeout=15))
            ui('setnamed', Name='Find process', Value='')

            combo('Process filter', 'All processes')
            ui('setnamed', Name='Find process', Value='csrss'); time.sleep(1)
            ui('select', Index=0, Value='csrss.exe')
            ui('btnname', Value='End Process'); time.sleep(1.5)
            status = texts('cannot be ended')
            check('a process Windows needs is refused without asking', bool(status) and 'NO MESSAGEBOX' in ps('msgbox.ps1', '-Title', 'End processes'), status)
            ui('setnamed', Name='Find process', Value='')
        finally:
            for p in (hung, hog):
                if p.poll() is None:
                    p.kill()

    def memory_services():
        name = 'WfsE2eStuck' + uuid.uuid4().hex[:6]
        subprocess.run([SC, 'create', name, 'binPath=', f'{PING} -n 300 127.0.0.1', 'start=', 'demand'], capture_output=True)
        starter = subprocess.Popen([SC, 'start', name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            ui('radio', Name='Services section'); time.sleep(2)
            wait(lambda: len(rows()) > 0, timeout=30, step=1)
            summary = texts(r'^\d+ of \d+ services; \d+ running')
            running = int(summary[0].split(';')[1].split()[0]) if summary else 0
            check('the service list shows the running services', running > 40, summary)
            combo('Service filter', 'Stuck starting or stopping')
            ui('btnname', Value='Refresh')
            wait(lambda: any(name in r for r in rows()), timeout=20, step=1)
            listed = rows()
            check('a service stuck starting is listed as stuck', any(name in r and 'Starting' in r for r in listed), listed[:4])
            shot('memory-services-stuck')
            ui('select', Index=0, Value=name)
            ui('btnname', Value='Force Stop'); time.sleep(1)
            msg = ps('msgbox.ps1', '-Title', 'Force stop services')
            check('Force Stop asks first', name in msg, msg[:200])
            ps('msgbox.ps1', '-Title', 'Force stop services', '-Button', 'Yes')
            done = wait(lambda: bool(texts('^Force stop: 1 of 1 done')), timeout=40, step=1)
            state = subprocess.run([SC, 'query', name], capture_output=True, text=True).stdout
            check('Force Stop ends the stuck service', done and 'STOPPED' in state, (texts('^Force stop') or [''])[0] + ' | ' + state.replace('\n', ' ')[:160])
            combo('Service filter', 'Running')
        finally:
            if starter.poll() is None:
                starter.kill()
            subprocess.run([SC, 'delete', name], capture_output=True)

    def memory_suggestions():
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
                ps('msgbox.ps1', '-Title', 'Memory Cleaner', '-Button', 'Yes')
                check('applying the suggestion ends it', wait(lambda: not alive(hung.pid), timeout=15))
        finally:
            if hung.poll() is None:
                hung.kill()

    return [memory_overview, memory_processes, memory_services, memory_suggestions]
