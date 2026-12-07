"""Release-candidate checks on the files that will be published (docs/FINAL_RELEASE_PLAN.md, Phase F).

The candidate is a draft GitHub release made by build-release.yml (workflow_dispatch, draft=true). Its files are
downloaded into WINHANCE_RC_DIR (default %TEMP%\\winhance-rc\\<version>) and checked here:

  python tests/e2e/release_gate.py download v2.0.0   # the draft's files, then their SHA-256
  python tests/e2e/release_gate.py s6 v2.0.0         # install, repair, uninstall, upgrade from 1.9, portable, MCP
  python tests/e2e/release_gate.py s4 v2.0.0         # missing engine, damaged settings files (more via e2e.py)
  python tests/e2e/release_gate.py s8 v2.0.0 [hours] # soak: live index and memory history, sampled every minute

The UI sweeps (S1/S3, and the S4 modes selfcheck and errors) run on the candidate with WINHANCE_E2E_EXE set to the
portable copy this script unpacks (printed by `s6`). Results go to <dir>\\gate-<step>.txt. Nothing here deletes a
file of the user's; damaged-settings checks back the files up first and put them back after.
"""
import glob
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
import zipfile

LOGDIR = r'C:\ProgramData\Winhance\Logs'
STARTUP = os.path.join(LOGDIR, 'WinhanceStartupLog.txt')
APPDATA = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance')
HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
results = []


def rc_dir(version):
    return os.environ.get('WINHANCE_RC_DIR') or os.path.join(os.environ['TEMP'], 'winhance-rc', version)


def check(name, ok, detail=''):
    results.append((name, bool(ok), detail))
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f'  [{detail}]' if detail and not ok else ''), flush=True)


def wait(pred, timeout=10, step=0.5):
    end = time.time() + timeout
    while time.time() < end:
        if pred():
            return True
        time.sleep(step)
    return pred()


def ps(command, timeout=300):
    r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command],
                       capture_output=True, text=True, timeout=timeout)
    return (r.stdout + r.stderr).strip()


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest().upper()


def lines():
    return open(STARTUP, encoding='utf-8', errors='ignore').read().splitlines() if os.path.exists(STARTUP) else []


def close_all():
    ps("Get-Process Winhance -ErrorAction SilentlyContinue | ForEach-Object { [void]$_.CloseMainWindow(); if (-not $_.WaitForExit(30000)) { Stop-Process -Id $_.Id -Force } }", 90)


def start_and_close(exe, label, linger=8):
    """Starts exe, waits for the startup to finish, closes it, and checks nothing was logged as an error."""
    close_all()
    before = len(lines())
    subprocess.Popen([exe], cwd=os.path.dirname(exe))
    started = wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l for l in lines()[before:]), 180, 1)
    time.sleep(linger)
    running = 'Winhance' in ps('(Get-Process Winhance -ErrorAction SilentlyContinue).ProcessName')
    close_all()
    time.sleep(2)
    new = lines()[before:]
    errors = [l for l in new if 'Error' in l or 'Exception' in l]
    check(f'{label}: starts, runs and closes without an error', started and running and not errors, (started, running, errors[:3]))
    return started and running and not errors


def has_engine(exe):
    folder = os.path.dirname(exe)
    if os.path.exists(os.path.join(folder, 'nexus_core.dll')):
        return True
    with open(exe, 'rb') as fh:
        return b'nexus_core.dll' in fh.read()


def engine_works(exe):
    """Starts exe, opens File Manager > Search and checks it does not say the engine is missing."""
    close_all()
    before = len(lines())
    subprocess.Popen([exe], cwd=os.path.dirname(exe))
    wait(lambda: any('OnStartup method completed' in l for l in lines()[before:]), 180, 1)
    time.sleep(6)
    uia = os.path.join(HERE, 'uia.ps1')
    uia2 = os.path.join(HERE, 'uia2.ps1')
    ps(f"& '{uia}' -Action click -Name 'File Manager'")
    time.sleep(4)
    ps(f"& '{uia2}' -Action tab -Value 'Search'")
    time.sleep(3)
    missing = ps(f"& '{uia2}' -Action texts -Value 'nexus_core'")
    present = ps(f"& '{uia2}' -Action names -Value 'Build Index'")
    close_all()
    return 'nexus_core' not in missing and 'Build Index' in present


def version_of(exe):
    return ps(f"(Get-Item -LiteralPath '{exe}').VersionInfo.ProductVersion")


def pe_machine(path):
    with open(path, 'rb') as fh:
        data = fh.read(4096)
    pe = int.from_bytes(data[0x3C:0x40], 'little')
    return {0x8664: 'x64', 0x14C: 'x86', 0xAA64: 'ARM64'}.get(int.from_bytes(data[pe + 4:pe + 6], 'little'), 'unknown')


def unpack(zip_path, into):
    if os.path.isdir(into):
        shutil.rmtree(into)
    with zipfile.ZipFile(zip_path) as z:
        z.extractall(into)
    found = glob.glob(os.path.join(into, '**', 'Winhance.exe'), recursive=True)
    return found[0] if found else None


def save(version, step):
    out = os.path.join(rc_dir(version), f'gate-{step}.txt')
    with open(out, 'w', encoding='utf-8') as fh:
        for name, ok, detail in results:
            fh.write(f"{'PASS' if ok else 'FAIL'}\t{name}\t{detail}\n")
    passed = sum(1 for _, ok, _ in results if ok)
    print(f'== {step}: {passed}/{len(results)} passed; results in {out}')
    return passed == len(results)


# ------------------------------------------------------------------ download
def download(version):
    d = rc_dir(version)
    os.makedirs(d, exist_ok=True)
    out = subprocess.run(['gh', 'release', 'download', version, '--dir', d, '--clobber'], capture_output=True, text=True, cwd=REPO)
    check('the draft release downloads', out.returncode == 0, out.stderr.strip()[:300])
    sums = sorted(glob.glob(os.path.join(d, '*.sha256')))
    check('every file has a .sha256', len(sums) > 10, len(sums))
    bad = []
    for s in sums:
        target = s[:-len('.sha256')]
        expected = open(s, encoding='utf-8-sig').read().split()[0].upper()
        if not os.path.exists(target) or sha256(target) != expected:
            bad.append(os.path.basename(target))
    check('every file matches its SHA-256', not bad, bad)
    with open(os.path.join(d, 'SHA256SUMS.txt'), 'w', encoding='utf-8') as fh:
        for s in sums:
            target = s[:-len('.sha256')]
            if os.path.exists(target):
                fh.write(f'{sha256(target)}  {os.path.basename(target)}\n')
    return save(version, 'download')


# ------------------------------------------------------------------ S6
def s6(version):
    d = rc_dir(version)
    number = version.lstrip('v')
    work = os.path.join(d, 'unpacked')
    os.makedirs(work, exist_ok=True)
    close_all()  # an app left running would hold the folders unpacked last time

    # Portable and framework-dependent zips run from where they are unpacked.
    for name, label in ((f'Winhance-x64-Portable-{version}.zip', 'x64 portable'),
                        (f'Winhance-x64-FrameworkDependent-{version}.zip', 'x64 framework-dependent'),
                        (f'Winhance-x86-Portable-{version}.zip', 'x86 portable')):
        z = os.path.join(d, name)
        if not os.path.exists(z):
            check(f'{label}: file in the release', False, name)
            continue
        exe = unpack(z, os.path.join(work, label.replace(' ', '-')))
        check(f'{label}: holds Winhance.exe', exe is not None)
        if not exe:
            continue
        folder = os.path.dirname(exe)
        check(f'{label}: version {number}', version_of(exe).startswith(number), version_of(exe))
        check(f'{label}: the guide is beside the app', os.path.exists(os.path.join(folder, 'Guide', 'guide', 'optimize.html')))
        # Self-contained builds are one file: the engine is packed inside Winhance.exe and unpacked when it starts.
        check(f'{label}: the search engine is beside the app or packed inside it', has_engine(exe))
        start_and_close(exe, label)
        check(f'{label}: the search engine works (Search does not say it is missing)', engine_works(exe))
        if label == 'x64 portable':
            print(f'PORTABLE {exe}')
    for name, label in ((f'Winhance-ARM64-Portable-{version}.zip', 'ARM64 portable'), (f'Winhance-ARM64-{version}.zip', 'ARM64')):
        z = os.path.join(d, name)
        exe = unpack(z, os.path.join(work, label.replace(' ', '-'))) if os.path.exists(z) else None
        engine = os.path.join(os.path.dirname(exe), 'nexus_core.dll') if exe else ''
        machines = (pe_machine(exe) if exe else 'missing', pe_machine(engine) if engine and os.path.exists(engine) else 'packed')
        check(f'{label}: built for ARM64 with its search engine (cannot run here: checked by file)',
              exe is not None and machines[0] == 'ARM64' and machines[1] in ('ARM64', 'packed') and has_engine(exe), machines)

    # MCP server: the protocol smoke test on the released exe.
    z = os.path.join(d, f'Winhance-FS-MCP-x64-{version}.zip')
    mcp_dir = os.path.join(work, 'mcp')
    if os.path.exists(z):
        if os.path.isdir(mcp_dir):
            shutil.rmtree(mcp_dir)
        zipfile.ZipFile(z).extractall(mcp_dir)
        mcp = (glob.glob(os.path.join(mcp_dir, '**', 'Winhance-FS-MCP.exe'), recursive=True) or [None])[0]
        out = subprocess.run([sys.executable, os.path.join(HERE, 'mcp_smoke.py'), mcp], capture_output=True, text=True, timeout=600) if mcp else None
        check('MCP server: protocol smoke test passes', out is not None and out.returncode == 0, out and (out.stdout + out.stderr)[-400:])
    else:
        check('MCP server: file in the release', False, z)

    # Installer: fresh install, repair, uninstall, then upgrade from 1.9.
    setup = os.path.join(d, f'Winhance-FS-Setup-{version}.exe')
    app = os.path.join(os.environ['ProgramFiles'], 'Winhance-FS', 'Winhance.exe')
    uninstaller = os.path.join(os.environ['ProgramFiles'], 'Winhance-FS', 'unins000.exe')

    def install(exe, label):
        close_all()
        r = subprocess.run([exe, '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', f'/LOG={os.path.join(d, label + ".log")}'], timeout=900)
        return r.returncode == 0

    def uninstall(label):
        close_all()
        if not os.path.exists(uninstaller):
            return False
        r = subprocess.run([uninstaller, '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'], timeout=600)
        return r.returncode == 0 and wait(lambda: not os.path.exists(app), 60, 1)

    if os.path.exists(app):
        check('nothing of Winhance-FS installed before the install checks', False, app)
        return save(version, 's6')
    check('Setup: installs silently', install(setup, 'install') and os.path.exists(app))
    check(f'Setup: installs version {number}', version_of(app).startswith(number), version_of(app))
    check('Setup: the guide is installed', os.path.exists(os.path.join(os.path.dirname(app), 'Guide', 'guide', 'optimize.html')))
    start_and_close(app, 'installed app')
    check('Setup again over the same version (repair)', install(setup, 'repair') and os.path.exists(app))
    start_and_close(app, 'repaired app')
    settings_before = {f: sha256(f) for f in glob.glob(os.path.join(APPDATA, '*.json'))}
    check('Uninstall: removes the app', uninstall('uninstall'))
    check('Uninstall: keeps your settings', all(os.path.exists(f) for f in settings_before), [f for f in settings_before if not os.path.exists(f)])

    old = os.path.join(d, 'previous', 'Winhance-FS-Setup-v1.9.0.exe')
    if not os.path.exists(old):
        os.makedirs(os.path.dirname(old), exist_ok=True)
        subprocess.run(['gh', 'release', 'download', 'v1.9.0', '--pattern', 'Winhance-FS-Setup-v1.9.0.exe', '--dir', os.path.dirname(old), '--clobber'], cwd=REPO)
    check('1.9.0 Setup is available for the upgrade check', os.path.exists(old))
    if os.path.exists(old):
        check('Upgrade: 1.9.0 installs', install(old, 'install-1.9') and version_of(app).startswith('1.9'), version_of(app))
        start_and_close(app, '1.9.0 app')
        kept = sorted(os.path.basename(f) for f in glob.glob(os.path.join(APPDATA, '*.json')))
        check(f'Upgrade: {version} installs over 1.9.0', install(setup, 'upgrade') and version_of(app).startswith(number), version_of(app))
        start_and_close(app, 'upgraded app')
        now = sorted(os.path.basename(f) for f in glob.glob(os.path.join(APPDATA, '*.json')))
        readable = True
        for f in glob.glob(os.path.join(APPDATA, '*.json')):
            try:
                json.load(open(f, encoding='utf-8-sig'))
            except (ValueError, OSError):
                readable = False
        check('Upgrade: settings files kept and readable', set(kept) <= set(now) and readable, (kept, now))
        check('Upgrade: uninstall afterwards', uninstall('uninstall-after-upgrade'))
    return save(version, 's6')


# ------------------------------------------------------------------ S4
def s4(version):
    d = rc_dir(version)
    # The framework-dependent build has the search engine as a file of its own (the portable build packs it inside
    # Winhance.exe), so it is the one a missing or damaged engine file can happen to.
    folder = os.path.join(d, 'unpacked', 'x64-framework-dependent')
    exe = (glob.glob(os.path.join(folder, '**', 'Winhance.exe'), recursive=True) or [None])[0]
    if not exe:
        check('the x64 framework-dependent copy is unpacked (run s6 first)', False)
        return save(version, 's4')

    # Missing search engine: the app starts, the File Manager says what is missing, nothing crashes.
    broken = os.path.join(d, 'unpacked', 'no-engine')
    if os.path.isdir(broken):
        shutil.rmtree(broken)
    shutil.copytree(os.path.dirname(exe), broken)
    os.remove(os.path.join(broken, 'nexus_core.dll'))
    close_all()
    before = len(lines())
    subprocess.Popen([os.path.join(broken, 'Winhance.exe')], cwd=broken)
    started = wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l for l in lines()[before:]), 180, 1)
    time.sleep(6)
    uia = os.path.join(HERE, 'uia.ps1')
    uia2 = os.path.join(HERE, 'uia2.ps1')
    ps(f"& '{uia}' -Action click -Name 'File Manager'")
    time.sleep(4)
    ps(f"& '{uia2}' -Action tab -Value 'Search'")
    time.sleep(3)
    said = ps(f"& '{uia2}' -Action texts -Value 'nexus_core|search engine'")
    check('missing search engine: the app starts and the Search tab says the engine is missing',
          started and 'nexus_core.dll' in said, said[:300])
    close_all()

    # Damaged settings files: each is read back from its backup or started fresh, and the app starts.
    names = ['favorites.json', 'history.json', 'browser-session.json']
    backup = os.path.join(d, 'settings-backup')
    os.makedirs(backup, exist_ok=True)
    for n in names:
        for suffix in ('', '.bak'):
            src = os.path.join(APPDATA, n + suffix)
            if os.path.exists(src):
                shutil.copy2(src, os.path.join(backup, n + suffix))
    try:
        for n in names:
            with open(os.path.join(APPDATA, n), 'w', encoding='utf-8') as fh:
                fh.write('{ damaged by the release check')
        # These files belong to the File Manager, which reads them when it opens.
        close_all()
        before = len(lines())
        subprocess.Popen([exe], cwd=os.path.dirname(exe))
        wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l for l in lines()[before:]), 180, 1)
        time.sleep(6)
        ps(f"& '{os.path.join(HERE, 'uia.ps1')}' -Action click -Name 'File Manager'")
        time.sleep(8)
        close_all()
        new = lines()[before:]
        errors = [l for l in new if 'Error' in l or 'Exception' in l]
        ok = not errors
        check('damaged settings files: the app opens the File Manager and closes without an error', ok, errors[:3])
        readable = []
        for n in names:
            p = os.path.join(APPDATA, n)
            try:
                if os.path.exists(p):
                    json.load(open(p, encoding='utf-8-sig'))
                readable.append(True)
            except ValueError:
                readable.append(False)
        check('damaged settings files: repaired or replaced after a start', ok and all(readable), dict(zip(names, readable)))
    finally:
        close_all()
        for n in names:
            for suffix in ('', '.bak'):
                b = os.path.join(backup, n + suffix)
                if os.path.exists(b):
                    shutil.copy2(b, os.path.join(APPDATA, n + suffix))
    return save(version, 's4')


# ------------------------------------------------------------------ S8
def s8(version, hours):
    """Soak: the candidate runs for `hours` with a live search index of the system drive and memory history on.
    Every minute its private memory, handles, threads and GDI/USER objects are written down; at the end the last hour
    must not be above the first by more than 15 % (and 60 MB), and the log must hold no error."""
    d = rc_dir(version)
    exe = (glob.glob(os.path.join(d, 'unpacked', 'x64-portable', '**', 'Winhance.exe'), recursive=True) or [None])[0]
    if not exe:
        check('the x64 portable copy is unpacked (run s6 first)', False)
        return save(version, 's8')
    samples_path = os.path.join(d, 'soak-samples.csv')
    log_before = {f: os.path.getsize(f) for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log'))}
    close_all()
    # Its own index file, so the user's index is never touched.
    env = dict(os.environ, WINHANCE_FS_INDEX=os.path.join(d, 'soak-index.bin'))
    subprocess.Popen([exe], cwd=os.path.dirname(exe), env=env)
    wait(lambda: 'Winhance' in ps('(Get-Process Winhance -ErrorAction SilentlyContinue).ProcessName'), 120, 2)
    time.sleep(40)
    # A live index of the system drive (the app's own index file; built from the NTFS table in about a minute).
    uia = os.path.join(HERE, 'uia.ps1')
    uia2 = os.path.join(HERE, 'uia2.ps1')
    ps(f"& '{uia}' -Action click -Name 'File Manager'")
    time.sleep(4)
    ps(f"& '{uia2}' -Action tab -Value 'Search'")
    time.sleep(3)
    checks = ps(f"& '{uia2}' -Action checks")
    drive = os.environ.get('SystemDrive', 'C:')
    for line in checks.splitlines():
        if line.startswith('Index drive ') and drive in line and line.endswith('= Off'):
            ps(f"& '{uia2}' -Action check -Name '{line.split(' = ')[0]}' -Value on")
    ps(f"& '{uia2}' -Action btnname -Value 'Build Index'")
    built = wait(lambda: bool(ps(f"& '{uia2}' -Action texts -Value '^Indexed '")), 1800, 10)
    check(f'soak: the {drive} drive is indexed and kept live', built)
    with open(samples_path, 'w', encoding='utf-8') as fh:
        fh.write('minute,private_mb,working_mb,handles,threads,gdi,user,cpu_s\n')
    end = time.time() + hours * 3600
    minute = 0
    while time.time() < end:
        out = ps("$p = Get-Process Winhance -ErrorAction SilentlyContinue | Select-Object -First 1; if ($p) { "
                 "Add-Type -Name G -Namespace W -MemberDefinition '[DllImport(\"user32.dll\")] public static extern uint GetGuiResources(System.IntPtr h, uint f);' -ErrorAction SilentlyContinue; "
                 "'{0},{1},{2},{3},{4},{5},{6}' -f [math]::Round($p.PrivateMemorySize64/1MB,1), [math]::Round($p.WorkingSet64/1MB,1), $p.HandleCount, $p.Threads.Count, "
                 "[W.G]::GetGuiResources($p.Handle,0), [W.G]::GetGuiResources($p.Handle,1), [math]::Round($p.TotalProcessorTime.TotalSeconds,1) }", 60)
        if not out or ',' not in out:
            check('soak: the app keeps running', False, f'gone at minute {minute}: {out[:200]}')
            break
        with open(samples_path, 'a', encoding='utf-8') as fh:
            fh.write(f'{minute},{out.splitlines()[-1]}\n')
        minute += 1
        time.sleep(max(1, 60 - 2))
    rows = [l.split(',') for l in open(samples_path, encoding='utf-8').read().splitlines()[1:]]
    rows = [[float(x) for x in r] for r in rows if len(r) == 8]
    if len(rows) >= 120:
        first, last = rows[:60], rows[-60:]
        avg = lambda rs, i: sum(r[i] for r in rs) / len(rs)
        for i, name in ((1, 'private memory MB'), (3, 'handles'), (5, 'GDI objects'), (6, 'USER objects')):
            a, b = avg(first, i), avg(last, i)
            check(f'soak: {name} does not keep growing (first hour {a:.0f}, last hour {b:.0f})', b <= a * 1.15 + (60 if i == 1 else 50), (a, b))
        peak = max(r[1] for r in rows)
        check(f'soak: private memory stays under 1 GB with the whole drive live (peak {peak:.0f} MB)', peak < 1024, peak)
    else:
        check('soak: ran at least two hours', False, len(rows))
    errors = []
    for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')):
        with open(f, encoding='utf-8', errors='ignore') as fh:
            fh.seek(log_before.get(f, 0))
            errors += [l.strip() for l in fh if '[ERROR]' in l]
    check('soak: no error in the log', not errors, errors[:5])
    still = 'Winhance' in ps('(Get-Process Winhance -ErrorAction SilentlyContinue).ProcessName')
    check('soak: the app is still running and answers', still and 'Responding' in ps("(Get-Process Winhance | Select-Object -First 1).Responding | ForEach-Object { if ($_) { 'Responding' } }"))
    close_all()
    return save(version, 's8')


if __name__ == '__main__':
    step, version = sys.argv[1], sys.argv[2]
    ok = {'download': lambda: download(version), 's6': lambda: s6(version), 's4': lambda: s4(version),
          's8': lambda: s8(version, float(sys.argv[3]) if len(sys.argv) > 3 else 8.0)}[step]()
    sys.exit(0 if ok else 1)
