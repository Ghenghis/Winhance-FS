"""Release-candidate checks on the files that will be published (docs/FINAL_RELEASE_PLAN.md, Phase F).

The candidate is a draft GitHub release made by build-release.yml (workflow_dispatch, draft=true). Its files are
downloaded into WINHANCE_RC_DIR (default %TEMP%\\winhance-rc\\<version>) and checked here:

  python tests/e2e/release_gate.py download v2.0.0   # the draft's files, then their SHA-256
  python tests/e2e/release_gate.py winget v2.0.0     # the winget manifest against the release's files (installs nothing)
  python tests/e2e/release_gate.py s6 v2.0.0         # winget, install, repair, uninstall, upgrade from 1.9, 2.0 and the
                                                     # last release (settings and search index kept), portable, MCP
  python tests/e2e/release_gate.py s4 v2.0.0 [cases] # missing engine, damaged settings, clock change, sleep and
                                                     # resume, full disk, no OCR language (engine,settings,clock,
                                                     # sleep,disk,ocr; default all; more via e2e.py)
  python tests/e2e/release_gate.py s8 v2.0.0 [hours] # soak: live index and memory history, sampled every minute

The UI sweeps (S1/S3, and the S4 modes selfcheck and errors) run on the candidate with WINHANCE_E2E_EXE set to the
portable copy this script unpacks (printed by `s6`). Results go to <dir>\\gate-<step>.txt. Nothing here deletes a
file of the user's; damaged-settings checks back the files up first and put them back after.
"""
import glob
import hashlib
import json
import os
import re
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
    return bool(ok)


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


def lines_since(before):
    """Startup-log lines written since it had `before` lines; all of them if the app started the log afresh."""
    now = lines()
    return now[before:] if len(now) >= before else now


def close_all():
    ps("Get-Process Winhance -ErrorAction SilentlyContinue | ForEach-Object { [void]$_.CloseMainWindow(); if (-not $_.WaitForExit(30000)) { Stop-Process -Id $_.Id -Force } }", 90)


def start_and_close(exe, label, linger=8, old_baseline=False):
    """Starts exe, waits for the startup to finish, closes it, and checks nothing was logged as an error."""
    close_all()
    # The app writes this mark at start and removes it at the end of a clean exit; one left behind makes the next
    # start say "Winhance closed unexpectedly" (2.1.0 left it on every exit).
    marker = os.path.join(os.environ.get('LOCALAPPDATA', ''), 'Winhance', 'running.marker')
    if os.path.exists(marker):
        os.remove(marker)
    before = len(lines())
    subprocess.Popen([exe], cwd=os.path.dirname(exe))
    # An older version stops at its update offer once a newer release is published: that is a finished start too.
    started = wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l or 'Update available:' in l
                               for l in lines_since(before)), 180, 1)
    time.sleep(linger)
    running = 'Winhance' in ps('(Get-Process Winhance -ErrorAction SilentlyContinue).ProcessName')
    close_all()
    time.sleep(2)
    new = lines_since(before)
    errors = [l for l in new if 'Error' in l or 'Exception' in l]
    check(f'{label}: starts, runs and closes without an error', started and running and not errors, (started, running, errors[:3]))
    # Only an older release used as an upgrade baseline may stop at its update offer (a candidate must close cleanly:
    # declining the offer goes on with a normal start).
    offered_update = old_baseline and any('Update available:' in l for l in new)
    clean = offered_update or not os.path.exists(marker)
    check(f'{label}: closes cleanly (no "closed unexpectedly" mark left)', clean, marker)
    return started and running and not errors and clean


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
    wait(lambda: any('OnStartup method completed' in l for l in lines_since(before)), 180, 1)
    time.sleep(6)
    uia = os.path.join(HERE, 'uia.ps1')
    uia2 = os.path.join(HERE, 'uia2.ps1')
    ps(f"& '{uia}' -Action click -Name 'File Manager'")
    time.sleep(4)
    present = ''
    for _ in range(10):  # up to about a minute: open the Search tab, wait for its Build Index button
        ps(f"& '{uia2}' -Action tab -Value 'Search'")
        time.sleep(3)
        present = ps(f"& '{uia2}' -Action names -Value 'Build Index'")
        if 'Build Index' in present:
            break
    missing = ps(f"& '{uia2}' -Action texts -Value 'nexus_core'")
    close_all()
    return 'nexus_core' not in missing and 'Build Index' in present


def version_of(exe):
    return ps(f"(Get-Item -LiteralPath '{exe}').VersionInfo.ProductVersion")


def previous_release(number):
    """The newest published (not draft) release before `number`, as '2.3.0'; None when gh cannot say."""
    def key(v):
        return tuple(int(x) for x in re.findall(r'\d+', v.split('-')[0])[:3])
    r = subprocess.run(['gh', 'release', 'list', '--exclude-drafts', '--limit', '50', '--json', 'tagName,isPrerelease'],
                       capture_output=True, text=True, cwd=REPO)
    try:
        tags = [t['tagName'].lstrip('v') for t in json.loads(r.stdout) if not t.get('isPrerelease')]
    except ValueError:
        return None
    older = [t for t in tags if re.fullmatch(r'\d+\.\d+\.\d+', t) and key(t) < key(number)]
    return max(older, key=key) if older else None


def pe_machine(path):
    with open(path, 'rb') as fh:
        data = fh.read(4096)
    pe = int.from_bytes(data[0x3C:0x40], 'little')
    return {0x8664: 'x64', 0x14C: 'x86', 0xAA64: 'ARM64'}.get(int.from_bytes(data[pe + 4:pe + 6], 'little'), 'unknown')


def answer_first_start():
    """On a Windows account that never had Winhance: the answers a person gives once, so that no question waits for somebody (a restore
    point and a registry backup at the first start, the welcome page, the support question when closing). Settings that are there are
    left alone."""
    local = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance')
    for path, text in ((os.path.join(local, 'Config', 'UserPreferences.json'), json.dumps({'SkipSystemBackup': True, 'RegistryBackupCompleted': True, 'DontShowSupport': True})),
                       (os.path.join(local, 'welcome-shown'), '')):
        if not os.path.exists(path):
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, 'w', encoding='utf-8') as fh:
                fh.write(text)


def unpack(zip_path, into):
    if os.path.isdir(into):
        shutil.rmtree(into)
    with zipfile.ZipFile(zip_path) as z:
        z.extractall(into)
    found = glob.glob(os.path.join(into, '**', 'Winhance.exe'), recursive=True)
    return found[0] if found else None


def unpack_missing(version, d):
    """On a PC where s6 ran they are there already; on a clean machine of its own a step unpacks what it needs."""
    for name, folder in ((f'Winhance-x64-FrameworkDependent-{version}.zip', 'x64-framework-dependent'), (f'Winhance-x64-Portable-{version}.zip', 'x64-portable')):
        into = os.path.join(d, 'unpacked', folder)
        if os.path.exists(os.path.join(d, name)) and not glob.glob(os.path.join(into, '**', 'Winhance.exe'), recursive=True):
            unpack(os.path.join(d, name), into)


def save(version, step):
    out = os.path.join(rc_dir(version), f'gate-{step}.txt')
    with open(out, 'w', encoding='utf-8') as fh:
        for name, ok, detail in results:
            fh.write(f"{'PASS' if ok else 'FAIL'}\t{name}\t{detail}\n")
    passed = sum(1 for _, ok, _ in results if ok)
    print(f'== {step}: {passed}/{len(results)} passed; results in {out}')
    return passed == len(results)


# ------------------------------------------------------------------ download
def fetch_assets(d, names, fetch, attempts=5, pause=lambda attempt: time.sleep(10 * (attempt + 1))):
    """Downloads each asset into d with fetch(name) -> bool, file by file and retried, so a dropped connection costs
    one file and not the whole release. The .sha256 files come first. A .sha256 counts only when it was downloaded in
    this run: if every attempt fails it is a failure (an older copy left in d is removed, so nothing checks against
    it), and a payload already in d is kept only when it matches a .sha256 downloaded in this run. Returns the names
    that failed."""
    refreshed = set()
    failed = []

    def matches(target):
        expected = open(target + '.sha256', encoding='utf-8-sig').read().split()[0].upper()
        return os.path.exists(target) and sha256(target) == expected

    for name in sorted(names, key=lambda n: not n.endswith('.sha256')):  # the checksums first
        target = os.path.join(d, name)
        is_sum = name.endswith('.sha256')
        fresh_sum = name + '.sha256' in refreshed
        ok = not is_sum and fresh_sum and matches(target)  # already here and matching this run's checksum
        attempt = 0
        while not ok and attempt < attempts:
            if fetch(name):
                # A payload whose .sha256 was not refreshed is not checked here: that .sha256 is already a failure.
                ok = is_sum or not fresh_sum or matches(target)
            if not ok:
                pause(attempt)
            attempt += 1
        if ok and is_sum:
            refreshed.add(name)
        if not ok:
            failed.append(name)
            if is_sum and os.path.exists(target):
                os.remove(target)
    return failed


def download(version):
    d = rc_dir(version)
    os.makedirs(d, exist_ok=True)
    listing = subprocess.run(['gh', 'release', 'view', version, '--json', 'assets', '--jq', '.assets[].name'],
                             capture_output=True, text=True, cwd=REPO)
    names = [n for n in listing.stdout.split() if n]

    def fetch(name):
        out = subprocess.run(['gh', 'release', 'download', version, '--pattern', name, '--dir', d, '--clobber'],
                             capture_output=True, text=True, cwd=REPO)
        return out.returncode == 0

    failed = fetch_assets(d, names, fetch)
    check('the draft release downloads', bool(names) and not failed, (len(names), failed[:5], listing.stderr.strip()[:200]))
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


# ------------------------------------------------------------------ winget (plan E2)
REPOSITORY = 'Ghenghis/Winhance-FS'


def manifest_fields(text):
    """The `key: value` lines of a winget manifest (nested installer entries included), as (key, value) pairs."""
    out = []
    for line in text.splitlines():
        m = re.match(r"^\s*-?\s*([A-Za-z0-9]+):\s*(.*?)\s*$", line)
        if m and not line.lstrip().startswith('#'):
            out.append((m.group(1), m.group(2).strip("'\"")))
    return out


def winget_check(version):
    """The release's winget manifest: every installer URL is a file of this release, its SHA-256 matches that file,
    the version is this one, schema 1.6 or later, and `winget validate` accepts it when winget is here. Reads only."""
    d = rc_dir(version)
    number = version.lstrip('v')
    z = os.path.join(d, f'Winhance-WinGet-Manifest-{version}.zip')  # the name build-release.yml gives it
    if not check('winget: the manifest is in the release', os.path.exists(z), z):
        return
    folder = os.path.join(d, 'unpacked', 'winget')
    if os.path.isdir(folder):
        shutil.rmtree(folder)
    zipfile.ZipFile(z).extractall(folder)
    files = sorted(glob.glob(os.path.join(folder, '**', '*.yaml'), recursive=True))
    fields = {os.path.basename(f): manifest_fields(open(f, encoding='utf-8-sig').read()) for f in files}
    kinds = sorted(v for f in fields.values() for k, v in f if k == 'ManifestType')
    check('winget: version, installer and default-locale manifests', {'version', 'installer', 'defaultLocale'} <= set(kinds) or kinds == ['singleton'], kinds)
    schema = sorted({v for f in fields.values() for k, v in f if k == 'ManifestVersion'})
    check('winget: one manifest schema, 1.6.0 or later', len(schema) == 1 and tuple(int(x) for x in schema[0].split('.')) >= (1, 6, 0), schema)
    versions = sorted({v for f in fields.values() for k, v in f if k == 'PackageVersion'})
    check(f'winget: package version {number}', versions == [number], versions)
    installers = []
    for f in fields.values():
        url = None
        for k, v in f:
            if k == 'InstallerUrl':
                url = v
            elif k == 'InstallerSha256' and url:
                installers.append((url, v.upper()))
                url = None
    check('winget: at least one installer with its SHA-256', bool(installers), installers)
    prefix = f'https://github.com/{REPOSITORY}/releases/download/{version}/'
    for url, expected in installers:
        name = url[len(prefix):] if url.startswith(prefix) else None
        path = os.path.join(d, name) if name else None
        check(f'winget: {url.rsplit("/", 1)[-1]} is a file of release {version}', bool(path) and os.path.exists(path), url)
        if path and os.path.exists(path):
            actual = sha256(path)
            check(f'winget: SHA-256 of {name} matches the manifest', actual == expected, (actual, expected))
    if shutil.which('winget'):
        out = subprocess.run(['winget', 'validate', '--manifest', folder], capture_output=True, text=True, encoding='utf-8', errors='replace')
        said = (out.stdout + out.stderr).strip()
        check('winget: `winget validate` accepts the manifest', out.returncode == 0 and 'succeeded' in said.lower(), said[-300:])
    else:
        print('winget is not installed here: schema not checked by winget itself', flush=True)


def winget(version):
    winget_check(version)
    return save(version, 'winget')


# ------------------------------------------------------------------ upgrade: the search index of the previous version (plan E3)
SEED_ENGINE = r"""
import ctypes, json, sys
dll = ctypes.CDLL(sys.argv[1])
dll.nexus_index_build.restype = ctypes.c_void_p
dll.nexus_index_build.argtypes = [ctypes.c_char_p]
dll.nexus_free_string.argtypes = [ctypes.c_void_p]
ptr = dll.nexus_index_build(json.dumps({'roots': [sys.argv[2]], 'save_to': sys.argv[3]}).encode('utf-8'))
try:
    print(ctypes.string_at(ptr).decode('utf-8'))
finally:
    dll.nexus_free_string(ptr)
"""


def seed_index(engine, folder, index_file):
    """Builds a name index of `folder` (a few test files) into `index_file` with the engine of the version installed
    now, in a process of its own so the engine file is not held when the next version is installed over it. The
    index is the gate's own file, never the user's. Returns the number of items, or 0."""
    os.makedirs(os.path.join(folder, 'sub'), exist_ok=True)
    for name in ('upgrade-notes.txt', 'upgrade-photo.jpg', os.path.join('sub', 'upgrade-report.pdf')):
        with open(os.path.join(folder, name), 'w', encoding='utf-8') as fh:
            fh.write(name)
    for f in glob.glob(index_file + '*'):
        os.remove(f)
    if not os.path.exists(engine):
        return 0
    r = subprocess.run([sys.executable, '-c', SEED_ENGINE, engine, folder, index_file], capture_output=True, text=True, timeout=120)
    try:
        reply = json.loads(r.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        print(f'seeding the index failed: {(r.stdout + r.stderr)[-300:]}', flush=True)
        return 0
    entries = reply.get('entries') or reply.get('Entries') or 0
    return entries if os.path.exists(index_file) else 0


def app_log_since(sizes):
    lines_ = []
    for f in sorted(glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')), key=os.path.getmtime):
        with open(f, encoding='utf-8', errors='ignore') as fh:
            fh.seek(sizes.get(f, 0))
            lines_ += fh.read().splitlines()
    return lines_


def index_after_upgrade(exe, index_file, entries, prev):
    """Starts the upgraded app on the index the previous version made: the index must be loaded with the same items,
    or set aside and built again with a message (the Search tab shows it, the log says so)."""
    close_all()
    sizes = {f: os.path.getsize(f) for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log'))}
    subprocess.Popen([exe], cwd=os.path.dirname(exe), env=dict(os.environ, WINHANCE_FS_INDEX=index_file))
    kept = re.compile(r'Search index checked and loaded at start: ([\d,]+) items')
    rebuilt = re.compile(r'Search index self-check: .*building .* again|The saved search index was damaged')
    found = {}

    def outcome():
        for line in app_log_since(sizes):
            m = kept.search(line)
            if m:
                found['kept'] = int(m.group(1).replace(',', ''))
            elif rebuilt.search(line):
                found['rebuilt'] = line.strip()
        return bool(found)
    wait(outcome, 150, 2)
    if found.get('rebuilt'):
        # Built again in the background: wait for it, then the same folder must be in the index again.
        wait(lambda: any(re.search(r'Search index: [\d,]+ items in \d+ ms', l) for l in app_log_since(sizes)), 120, 2)
    close_all()
    ok = abs(found.get('kept', -10) - entries) <= 1 or bool(found.get('rebuilt'))  # the root itself may count or not
    check(f'Upgrade from {prev}: the search index it made is kept ({entries} items) or built again with a message',
          ok, found or 'no "checked and loaded" or "building ... again" line in the app log within 150 s')


# ------------------------------------------------------------------ S6
def s6(version):
    d = rc_dir(version)
    number = version.lstrip('v')
    winget_check(version)
    answer_first_start()
    # Every app started here uses its own (empty) search index: never the user's, and no rebuild of a whole drive.
    os.environ['WINHANCE_FS_INDEX'] = os.path.join(d, 's6-index.bin')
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
        # Its fixture calls the engine by itself: the one of this release, which lies beside the framework-dependent app.
        engine = glob.glob(os.path.join(work, 'x64-framework-dependent', '**', 'nexus_core.dll'), recursive=True)
        smoke_env = dict(os.environ, **({'WINHANCE_NEXUS_CORE_DLL': engine[0]} if engine and not os.environ.get('WINHANCE_NEXUS_CORE_DLL') else {}))
        out = subprocess.run([sys.executable, os.path.join(HERE, 'mcp_smoke.py'), mcp], capture_output=True, text=True, timeout=600, env=smoke_env) if mcp else None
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

    # Upgrade from 1.9, from 2.0 and from the last release before this one.
    for prev in [p for p in dict.fromkeys(('1.9.0', '2.0.0', previous_release(number) or '2.0.0')) if p != number]:
        old = os.path.join(d, 'previous', f'Winhance-FS-Setup-v{prev}.exe')
        if not os.path.exists(old):
            os.makedirs(os.path.dirname(old), exist_ok=True)
            subprocess.run(['gh', 'release', 'download', f'v{prev}', '--pattern', f'Winhance-FS-Setup-v{prev}.exe', '--dir', os.path.dirname(old), '--clobber'], cwd=REPO)
        check(f'{prev} Setup is available for the upgrade check', os.path.exists(old))
        if not os.path.exists(old):
            continue
        check(f'Upgrade: {prev} installs', install(old, f'install-{prev}') and version_of(app).startswith(prev), version_of(app))
        start_and_close(app, f'{prev} app', old_baseline=True)
        # A search index made by the previous version's own engine (of a test folder, into the gate's own file).
        seeded_file = os.path.join(d, f'upgrade-{prev}-index.bin')
        seeded = seed_index(os.path.join(os.path.dirname(app), 'nexus_core.dll'), os.path.join(d, 'upgrade-folder'), seeded_file)
        check(f'Upgrade: {prev} makes a search index with its own engine (a test folder, not your index)', seeded > 0, seeded)
        kept = sorted(os.path.basename(f) for f in glob.glob(os.path.join(APPDATA, '*.json')))
        check(f'Upgrade: {version} installs over {prev}', install(setup, f'upgrade-{prev}') and version_of(app).startswith(number), version_of(app))
        start_and_close(app, f'app upgraded from {prev}')
        if seeded:
            index_after_upgrade(app, seeded_file, seeded, prev)
        now = sorted(os.path.basename(f) for f in glob.glob(os.path.join(APPDATA, '*.json')))
        readable = True
        for f in glob.glob(os.path.join(APPDATA, '*.json')):
            try:
                json.load(open(f, encoding='utf-8-sig'))
            except (ValueError, OSError):
                readable = False
        check(f'Upgrade from {prev}: settings files kept and readable', set(kept) <= set(now) and readable, (kept, now))
        check(f'Upgrade from {prev}: uninstall afterwards', uninstall(f'uninstall-after-upgrade-{prev}'))
    return save(version, 's6')


# ------------------------------------------------------------------ S4
# Cases: 'engine' and 'settings' (the v2.0.0 gate, on the candidate's framework-dependent copy) and 'clock', 'sleep',
# 'disk' and 'ocr' (added for the 2.1.0 gate, on the candidate's portable copy, or on WINHANCE_GATE_EXE: a local
# build). `s4 v2.1.0 clock,sleep` runs only those. The 2.1.0 cases change the system clock for a few minutes and
# put it back, freeze the app's process for 90 s, and attach a small virtual disk (no drive letter) that is removed
# after. Every index they build is their own (WINHANCE_FS_INDEX and WINHANCE_CONTENT_INDEX), never the user's.
S4_CASES = ('engine', 'settings', 'clock', 'sleep', 'disk', 'ocr')
UIA = os.path.join(HERE, 'uia.ps1')
UIA2 = os.path.join(HERE, 'uia2.ps1')
SANDBOX = r'C:\Temp\winhance-s4'  # outside the profile's Temp folder, which Activity counts as noise


def s4(version, cases=None):
    cases = list(cases or S4_CASES)
    unknown = sorted(set(cases) - set(S4_CASES))
    if unknown:
        raise SystemExit(f"unknown S4 case(s) {unknown}; known: {', '.join(S4_CASES)}")
    step = 's4' if set(cases) == set(S4_CASES) else 's4-' + '-'.join(cases)
    d = rc_dir(version)
    os.makedirs(d, exist_ok=True)
    answer_first_start()
    unpack_missing(version, d)
    if 'engine' in cases or 'settings' in cases:
        s4_engine_settings(d, cases)
    live = [c for c in ('clock', 'sleep', 'disk') if c in cases]
    if live or 'ocr' in cases:
        exe = os.environ.get('WINHANCE_GATE_EXE') or (glob.glob(os.path.join(d, 'unpacked', 'x64-portable', '**', 'Winhance.exe'), recursive=True) or [None])[0]
        if not exe or not os.path.exists(exe):
            check('the x64 portable copy is unpacked (run s6 first) or WINHANCE_GATE_EXE names a build', False, exe)
        else:
            print(f'S4 build: {exe} ({version_of(exe)})', flush=True)
            if live:
                s4_live(d, exe, live)
            if 'ocr' in cases:
                s4_ocr(d, exe)
    return save(version, step)


def s4_engine_settings(d, cases):
    # The framework-dependent build has the search engine as a file of its own (the portable build packs it inside
    # Winhance.exe), so it is the one a missing or damaged engine file can happen to.
    folder = os.path.join(d, 'unpacked', 'x64-framework-dependent')
    exe = (glob.glob(os.path.join(folder, '**', 'Winhance.exe'), recursive=True) or [None])[0]
    if not exe:
        check('the x64 framework-dependent copy is unpacked (run s6 first)', False)
        return

    if 'engine' in cases:
        # Missing search engine: the app starts, the File Manager says what is missing, nothing crashes.
        broken = os.path.join(d, 'unpacked', 'no-engine')
        if os.path.isdir(broken):
            shutil.rmtree(broken)
        shutil.copytree(os.path.dirname(exe), broken)
        os.remove(os.path.join(broken, 'nexus_core.dll'))
        close_all()
        before = len(lines())
        subprocess.Popen([os.path.join(broken, 'Winhance.exe')], cwd=broken)
        started = wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l for l in lines_since(before)), 180, 1)
        time.sleep(6)
        ps(f"& '{UIA}' -Action click -Name 'File Manager'")
        time.sleep(4)
        ps(f"& '{UIA2}' -Action tab -Value 'Search'")
        # Read until the notice is there (a start right after an uninstall can be slow), opening the tab again if needed.
        said = ''

        def notice():
            nonlocal said
            said = ps(f"& '{UIA2}' -Action texts -Value 'nexus_core|search engine'")
            if 'nexus_core.dll' not in said:
                ps(f"& '{UIA2}' -Action tab -Value 'Search'")
            return 'nexus_core.dll' in said
        wait(notice, 30, 2)
        check('missing search engine: the app starts and the Search tab says the engine is missing',
              started and 'nexus_core.dll' in said, f'started={started}; ' + said[:300])
        close_all()

    if 'settings' not in cases:
        return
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
        wait(lambda: any('OnStartup method completed' in l or 'Error during startup' in l for l in lines_since(before)), 180, 1)
        time.sleep(6)
        ps(f"& '{UIA}' -Action click -Name 'File Manager'")
        time.sleep(8)
        close_all()
        new = lines_since(before)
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


# --- helpers for the 2.1.0 cases
def ui(action, **kw):
    """uia2.ps1 on the running app, e.g. ui('tab', Value='Search'); returns what it prints."""
    args = ' '.join(f"-{k} '{str(v).replace(chr(39), chr(39) * 2)}'" for k, v in kw.items())
    r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
                        f"[Console]::OutputEncoding=[Text.Encoding]::UTF8; & '{UIA2}' -Action {action} {args}"],
                       capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=120)
    return (r.stdout + r.stderr).strip()


def log_mark():
    return {f: os.path.getsize(f) for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log'))}, len(lines())


def log_problems(mark):
    """What was logged since `mark` as an error: [ERROR] lines of the app log, unhandled exceptions anywhere."""
    sizes, start = mark
    bad = []
    for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')):
        with open(f, encoding='utf-8', errors='ignore') as fh:
            fh.seek(sizes.get(f, 0))
            bad += [l.strip() for l in fh if '[ERROR]' in l or 'Unhandled' in l]
    return bad + [l for l in lines()[start:] if 'Unhandled' in l or 'Error during startup' in l]


def responding():
    return ps("$p = Get-Process Winhance -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | "
              "Select-Object -First 1; if ($p -and $p.Responding) { 'yes' }").endswith('yes')


def app_pid():
    out = ps("(Get-Process Winhance -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1).Id")
    return int(out) if out.isdigit() else None


def launch(exe, env):
    """Starts exe with extra environment variables and opens File Manager > Search."""
    close_all()
    before = len(lines())
    subprocess.Popen([exe], cwd=os.path.dirname(exe), env=dict(os.environ, **env))
    started = wait(lambda: any('OnStartup method completed' in l for l in lines_since(before)), 180, 1)
    time.sleep(6)
    ps(f"& '{UIA}' -Action click -Name 'File Manager'")
    time.sleep(4)
    ui('tab', Value='Search')
    time.sleep(3)
    return started


def names_mode():
    ui('tab', Value='Search')
    time.sleep(1)
    ui('radio', Name='Search file names')
    time.sleep(1)


def inside_mode():
    ui('tab', Value='Search')
    time.sleep(1)
    ui('radio', Name='Search inside files')
    time.sleep(1.5)


def live_text():
    """The Search tab's live-updates line (its text is the help text of the line labelled "Live index updates")."""
    return ui('helptexts', Value='.')


def index_system_drive():
    """Builds the name index of the system drive (kept up to date from its change journal); returns the message."""
    names_mode()
    drive = os.environ.get('SystemDrive', 'C:')
    wait(lambda: any(l.startswith('Index drive ') for l in ui('checks').splitlines()), 30, 1)
    for line in ui('checks').splitlines():
        if line.startswith('Index drive ') and drive in line and line.endswith('= Off'):
            ui('check', Name=line.split(' = ')[0], Value='on')
    pattern = '^Indexed |^Indexing failed'
    before = ui('texts', Value=pattern)
    ui('btnname', Value='Build Index')
    wait(lambda: ui('texts', Value=pattern) not in ('', before), 1800, 5)
    return ui('texts', Value=pattern)


def names_has(name):
    return any(r.split(' | ')[0].strip() == name for r in ui('rows', Index=0).splitlines())


def in_names(name, present=True, timeout=60):
    """Whether a name search lists `name` (or, with present=False, no longer lists it) within `timeout` s."""
    names_mode()
    ui('setnamed', Name='Search files', Value=name)
    ok = wait(lambda: names_has(name) == present, timeout, 2)
    ui('setnamed', Name='Search files', Value='')
    return ok


def in_activity(name, timeout=60):
    """Whether Activity (period: last 7 days) lists a change of `name` within `timeout` s."""
    ui('tab', Value='Activity')
    time.sleep(1.5)
    combos = ui('combos').splitlines()
    period = next((l[1:l.index(']')] for l in combos if 'Time period' in l), None)
    if period is not None and not any('Time period' in l and 'Last 7 days' in l for l in combos):
        ui('combo', Index=period, Value='Last 7 days')
        time.sleep(1)
    ui('setnamed', Name='Filter activity', Value=name)
    ok = wait(lambda: any(name in n for n in ui('names', Value=SANDBOX[:3]).splitlines()), timeout, 2)
    ui('setnamed', Name='Filter activity', Value='')
    return ok


def touch(folder, prefix):
    name = f'{prefix}-{os.urandom(4).hex()}.txt'
    with open(os.path.join(folder, name), 'w', encoding='utf-8') as fh:
        fh.write(prefix)
    return name


# --- clock change, sleep and resume, full disk: one app session with a live index of the system drive
def s4_live(d, exe, cases):
    if os.path.isdir(SANDBOX):
        shutil.rmtree(SANDBOX)
    os.makedirs(SANDBOX)
    store = os.path.join(d, 's4-live')
    vhd = mount = None
    if 'disk' in cases:
        # The session keeps its index files on a small virtual disk, filled later in the full-disk case.
        vhd, mount = os.path.join(d, 's4-full.vhdx'), os.path.join(d, 's4-full')
        attached = attach_vhd(vhd, mount)
        check('full disk: a 2 GB virtual disk is attached as the index folder', attached, mount)
        if attached:
            store = mount
        else:
            cases = [c for c in cases if c != 'disk']
    os.makedirs(store, exist_ok=True)
    for f in glob.glob(os.path.join(store, 'search-index*')) + glob.glob(os.path.join(store, 'content-index*')):
        os.remove(f)
    env = {'WINHANCE_FS_INDEX': os.path.join(store, 'search-index.bin'),
           'WINHANCE_CONTENT_INDEX': os.path.join(store, 'content-index.bin'),
           'WINHANCE_CONTENT_AUTOUPDATE': '0'}
    mark = log_mark()
    try:
        started = launch(exe, env)
        msg = index_system_drive() if started else ''
        live = wait(lambda: 'Kept up to date' in live_text(), 60, 3)
        check('live session: the app starts and the system drive is indexed and kept up to date',
              started and msg.startswith('Indexed') and live, (started, msg[:200], live_text()[:200]))
        if started and live:
            for case, run in (('clock', s4_clock), ('sleep', s4_sleep), ('disk', lambda: s4_disk(store))):
                if case in cases:
                    try:
                        run()
                    except Exception as e:  # one broken case must not stop the others
                        check(f'{case}: the case ran to the end', False, repr(e)[:300])
    finally:
        close_all()
        if vhd:
            detach_vhd(vhd, mount)
    probs = log_problems(mark)
    check('live session: no error in the log, closing included', not probs, probs[:3])


def shift_clock(hours):
    """Moves the system clock by `hours` (relative, so moving it back by the same amount is exact)."""
    ps(f'Set-Date -Adjust (New-TimeSpan -Hours {hours}) | Out-Null')


def s4_clock():
    mark = log_mark()
    wall0, mono0 = time.time(), time.monotonic()
    shifted = 0
    try:
        for hours, label in ((2, 'forward'), (-2, 'back')):
            shift_clock(hours)
            shifted += hours
            name = touch(SANDBOX, f's4-clock-{label}')
            seen, found = in_activity(name), in_names(name)
            time.sleep(70)  # a checkpoint save of the index and memory-history samples at the moved time
            check(f'clock moved {label} 2 hours: the app keeps running, a new file shows in Activity and in name search',
                  responding() and seen and found, (seen, found))
            shift_clock(-hours)
            shifted -= hours
        name = touch(SANDBOX, 's4-clock-after')
        seen, found = in_activity(name), in_names(name)
        check('clock put back: the app keeps running and new files still show in Activity and in name search',
              responding() and seen and found, (seen, found))
    finally:
        if shifted:
            shift_clock(-shifted)
        drift = time.time() - (wall0 + time.monotonic() - mono0)
        if abs(drift) > 2:
            true_ms = int((wall0 + time.monotonic() - mono0) * 1000)
            ps(f'Set-Date -Date ([DateTimeOffset]::FromUnixTimeMilliseconds({true_ms}).LocalDateTime) | Out-Null')
        ps('w32tm /resync /nowait 2>&1 | Out-Null')
        drift = time.time() - (wall0 + time.monotonic() - mono0)
        check('clock: the system clock is put back (within 2 s)', abs(drift) <= 2, f'{drift:+.1f} s')
    probs = log_problems(mark)
    check('clock: no error in the log', not probs, probs[:3])


WM_POWERBROADCAST, PBT_APMSUSPEND, PBT_APMRESUMESUSPEND, PBT_APMRESUMEAUTOMATIC = 0x0218, 0x0004, 0x0007, 0x0012


def power_event(pid, event):
    """Sends WM_POWERBROADCAST(event) to every top-level window of the process, as Windows does around sleep."""
    import ctypes
    from ctypes import wintypes
    user32 = ctypes.windll.user32
    hwnds = []
    proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def each(hwnd, _):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid:
            hwnds.append(hwnd)
        return True

    user32.EnumWindows(proc(each), 0)
    result = ctypes.c_size_t()
    for hwnd in hwnds:
        user32.SendMessageTimeoutW(wintypes.HWND(hwnd), WM_POWERBROADCAST, wintypes.WPARAM(event), wintypes.LPARAM(0),
                                   0x0002, 3000, ctypes.byref(result))  # SMTO_ABORTIFHUNG
    return len(hwnds)


def freeze(pid, frozen):
    """Suspends (or resumes) every thread of the process: no code of it runs meanwhile, as during sleep."""
    import ctypes
    kernel32, ntdll = ctypes.windll.kernel32, ctypes.windll.ntdll
    kernel32.OpenProcess.restype = ctypes.c_void_p
    handle = kernel32.OpenProcess(0x0800, False, pid)  # PROCESS_SUSPEND_RESUME
    if not handle:
        return False
    try:
        call = ntdll.NtSuspendProcess if frozen else ntdll.NtResumeProcess
        call.argtypes = [ctypes.c_void_p]
        return call(ctypes.c_void_p(handle)) == 0
    finally:
        kernel32.CloseHandle(ctypes.c_void_p(handle))


def s4_sleep():
    """Sleep and resume, simulated: a real suspend would put this PC to sleep with everything else on it. The app's
    process is frozen for 90 s (none of its code runs, as in sleep) while files change, with the suspend and resume
    power broadcasts Windows sends around it; then it must answer and catch up from the change journal."""
    mark = log_mark()
    old, gone = touch(SANDBOX, 's4-sleep-old'), touch(SANDBOX, 's4-sleep-gone')
    ready = in_names(old) and in_names(gone)
    pid = app_pid()
    windows = power_event(pid, PBT_APMSUSPEND) if pid else 0
    frozen = bool(pid) and freeze(pid, True)
    try:
        new = touch(SANDBOX, 's4-sleep-new')
        renamed = old.replace('-old-', '-renamed-')
        os.rename(os.path.join(SANDBOX, old), os.path.join(SANDBOX, renamed))
        os.remove(os.path.join(SANDBOX, gone))
        time.sleep(90)
    finally:
        if frozen:
            freeze(pid, False)
    if pid:
        power_event(pid, PBT_APMRESUMEAUTOMATIC)
        power_event(pid, PBT_APMRESUMESUSPEND)
    check('sleep (simulated): the app is frozen for 90 s with the suspend broadcast',
          ready and frozen and windows > 0, (ready, frozen, windows))
    check('resume: the app answers again within 30 s', wait(responding, 30, 1))
    seen = in_activity(new, timeout=90)
    found, moved, removed = in_names(new), in_names(renamed), in_names(gone, present=False)
    check('resume: changes made while it slept show in Activity and in name search (new, renamed, deleted)',
          seen and found and moved and removed, dict(activity=seen, new=found, renamed=moved, deleted=removed))
    names_mode()
    check('resume: still kept up to date', 'Kept up to date' in live_text(), live_text()[:200])
    probs = log_problems(mark)
    check('sleep and resume: no error in the log', not probs, probs[:3])


def diskpart(script):
    path = os.path.join(os.environ['TEMP'], 'winhance-s4-diskpart.txt')
    with open(path, 'w', encoding='ascii') as fh:
        fh.write(script)
    r = subprocess.run(['diskpart', '/s', path], capture_output=True, text=True, timeout=300)
    return r.returncode, r.stdout


def attach_vhd(vhd, mount):
    """A 2 GB expandable virtual disk, NTFS, mounted on an empty folder (no drive letter, so nothing pops up)."""
    detach_vhd(vhd, mount)  # one left over from a run that was stopped
    os.makedirs(mount, exist_ok=True)
    code, out = diskpart(f'create vdisk file="{vhd}" maximum=2048 type=expandable\nselect vdisk file="{vhd}"\n'
                         f'attach vdisk\ncreate partition primary\nformat fs=ntfs quick label=S4FULL\nassign mount="{mount}"\n')
    total = shutil.disk_usage(mount).total if os.path.isdir(mount) else 0
    return code == 0 and 0 < total < 3 << 30


def detach_vhd(vhd, mount):
    if mount and os.path.lexists(mount):
        # The mount point first: once the disk is gone it would be left as a link to nothing.
        subprocess.run(['mountvol', os.path.join(mount, ''), '/D'], capture_output=True, timeout=60)
    if os.path.exists(vhd):
        diskpart(f'select vdisk file="{vhd}"\ndetach vdisk\n')
        try:
            os.remove(vhd)
        except OSError:
            pass
    if mount and os.path.lexists(mount):
        try:
            os.rmdir(mount)
        except OSError:
            pass


def fill(folder):
    """Takes all the free room of the volume `folder` is on (allocated, not written: quick)."""
    for margin in (1 << 20, 8 << 20, 64 << 20):
        free = shutil.disk_usage(folder).free
        try:
            with open(os.path.join(folder, 'filler-1.bin'), 'wb') as fh:
                fh.truncate(max(0, free - margin))
            break
        except OSError:
            continue  # the room changed meanwhile; measure again
    try:
        with open(os.path.join(folder, 'filler-2.bin'), 'wb') as fh:
            while True:
                fh.write(b'\0' * 65536)
                fh.flush()
    except OSError:
        pass


def name_index_intact(path):
    """Header, footer and build id of a saved name index: (intact, build id)."""
    try:
        with open(path, 'rb') as fh:
            head = fh.read(32)
            fh.seek(-16, os.SEEK_END)
            tail = fh.read(16)
    except OSError:
        return False, None
    return head[:8] == b'WFSIDX03' and tail[:8] == b'WFSEND02', head[24:32].hex()


def s4_disk(store):
    mark = log_mark()
    names_file, content_file = os.path.join(store, 'search-index.bin'), os.path.join(store, 'content-index.bin')
    inside = os.path.join(SANDBOX, 'inside')
    os.makedirs(inside, exist_ok=True)
    w1, w2 = 'zq' + os.urandom(4).hex(), 'zq' + os.urandom(4).hex()
    with open(os.path.join(inside, 'notes.txt'), 'w', encoding='utf-8') as fh:
        fh.write(f'Minutes: the {w1} project starts on Monday.')
    # Enough different words for an index of several MB: a tiny index fits in what NTFS keeps for a file's own
    # record, so it could still be saved on a full disk.
    for n in range(30):
        with open(os.path.join(inside, f'bulk-{n:02d}.txt'), 'w', encoding='ascii') as fh:
            fh.write(' '.join(os.urandom(5).hex() for _ in range(15000)))
    msg_pattern = '^Indexed |could not be built'

    def build_content():
        inside_mode()
        before = ui('texts', Value=msg_pattern)
        ui('btnname', Value='Build content index')
        wait(lambda: ui('texts', Value=msg_pattern) not in ('', before), 180, 2)
        return ui('texts', Value=msg_pattern)

    def content_finds(word, file):
        inside_mode()
        ui('setnamed', Name='Words to find inside files', Value=word)
        ok = wait(lambda: any(n.lower().endswith(file) for n in ui('names', Value=inside[:2]).splitlines()), 20, 1)
        ui('setnamed', Name='Words to find inside files', Value='')
        return ok

    inside_mode()
    ui('setnamed', Name='Folder to add', Value=inside)
    ui('btnname', Value='Add Folder...')
    time.sleep(0.5)
    msg = build_content()
    check('full disk: a content index is saved on the small disk while there is room',
          msg.startswith('Indexed') and os.path.exists(content_file), msg[:200])
    content_before = sha256(content_file) if os.path.exists(content_file) else None

    fill(store)
    free = shutil.disk_usage(store).free
    check('full disk: the disk is full (under 1 MB free)', free < 1 << 20, free)
    intact, build_before = name_index_intact(names_file)

    # 1. Live updates cannot save: they say so and keep going.
    touch(SANDBOX, 's4-disk-change')
    names_mode()
    said = wait(lambda: 'could not be saved' in live_text(), 180, 5)
    check('full disk: live updates say the index could not be saved and keep running', said and responding(), live_text()[:300])

    # 2. A content index build cannot be saved: it says why; the saved one is kept and still answers.
    with open(os.path.join(inside, 'later.txt'), 'w', encoding='utf-8') as fh:
        fh.write(f'Later: {w2} arrives on Friday.')
    msg = build_content()
    check('full disk: building the content index says it could not be saved for lack of room',
          'could not be built' in msg and ('space' in msg.lower() or 'disk' in msg.lower()), msg[:300])
    check('full disk: the saved content index is unchanged and no half-written file is left',
          content_before is not None and sha256(content_file) == content_before
          and not os.path.exists(os.path.join(store, 'content-index.tmp')), os.listdir(store))
    check('full disk: the content index still finds what it found before', content_finds(w1, 'notes.txt'))

    # 3. A name index build finishes and is used, says it was not saved; the saved file is left as it was.
    msg = index_system_drive()
    check('full disk: building the name index finishes and says it was not saved', msg.startswith('Indexed') and 'Not saved' in msg, msg[:300])
    probe = touch(SANDBOX, 's4-disk-probe')
    check('full disk: the new name index is in use and kept up to date', in_names(probe), live_text()[:200])
    left = [f for f in os.listdir(store) if f.endswith('.tmp')]
    now_intact, build_now = name_index_intact(names_file)
    check('full disk: the saved name index is left whole and no half-written file is left',
          intact and now_intact and build_now == build_before and not left, (intact, now_intact, build_before, build_now, left))

    # 4. Room again: the next checkpoint saves the new build by itself, and the content index builds.
    for f in glob.glob(os.path.join(store, 'filler-*.bin')):
        os.remove(f)
    touch(SANDBOX, 's4-disk-room')
    names_mode()
    saved = wait(lambda: name_index_intact(names_file)[1] not in (None, build_before)
                 and not any(t in live_text() for t in ('could not be saved', 'newer index')), 240, 5)
    check('full disk: with room again the new name index is saved by itself (no "newer index" message)', saved,
          (name_index_intact(names_file), live_text()[:300]))
    msg = build_content()
    check('full disk: with room again the content index builds and finds the new file',
          msg.startswith('Indexed') and content_finds(w2, 'later.txt'), msg[:200])
    probs = log_problems(mark)
    check('full disk: no error in the log', not probs, probs[:3])


# --- no OCR language
def s4_ocr(d, exe):
    """Windows without an OCR language for the user, through the engine's test switch WINHANCE_OCR_LANGUAGES=none
    (2.1.0; uninstalling the user's OCR language would change the PC)."""
    folder = os.path.join(SANDBOX, 'ocr')
    if os.path.isdir(folder):
        shutil.rmtree(folder)
    os.makedirs(folder)
    word = 'zq' + os.urandom(4).hex()
    with open(os.path.join(folder, 'meeting-notes.txt'), 'w', encoding='utf-8') as fh:
        fh.write(f'Minutes: the {word} project starts on Monday.')
    png = os.path.join(folder, 'whiteboard.png')
    ps("Add-Type -AssemblyName System.Drawing; $b=New-Object System.Drawing.Bitmap 1000,200; "
       "$g=[System.Drawing.Graphics]::FromImage($b); $g.Clear([System.Drawing.Color]::White); "
       "$f=New-Object System.Drawing.Font('Segoe UI',40); "
       "$g.DrawString('Quarterly Pelican Roadmap',$f,[System.Drawing.Brushes]::Black,20,50); "
       f"$b.Save('{png}',[System.Drawing.Imaging.ImageFormat]::Png)")
    store = os.path.join(d, 's4-ocr')
    os.makedirs(store, exist_ok=True)
    for f in glob.glob(os.path.join(store, '*')):
        os.remove(f)
    env = {'WINHANCE_OCR_LANGUAGES': 'none', 'WINHANCE_CONTENT_AUTOUPDATE': '0',
           'WINHANCE_CONTENT_INDEX': os.path.join(store, 'content-index.bin'),
           'WINHANCE_FS_INDEX': os.path.join(store, 'search-index.bin')}
    mark = log_mark()
    try:
        started = launch(exe, env)
        inside_mode()
        wait(lambda: bool(ui('texts', Value='OCR language')), 30, 1)
        info = ui('texts', Value='OCR language')
        check('no OCR language: the app starts and Search inside files says pictures are skipped',
              started and 'no OCR language' in info, info[:300] or 'no OCR line (a build without WINHANCE_OCR_LANGUAGES?)')
        for line in ui('checks').splitlines():
            if 'OCR' in line and line.endswith('= Off'):
                ui('check', Name=line.split(' = ')[0], Value='on')
        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...')
        # Build only once the app says the folder is added (a click straight after can come before it is in the list).
        wait(lambda: bool(ui('texts', Value='^Added ')), 20, 0.5)
        ui('btnname', Value='Build content index')
        if not wait(lambda: bool(ui('texts', Value='^Indexed |could not be built')), 60, 2):
            ui('btnname', Value='Build content index')  # once more, if the first click was not taken
        wait(lambda: bool(ui('texts', Value='^Indexed |could not be built')), 180, 2)
        msg = ui('texts', Value='^Indexed |could not be built')
        check('no OCR language: the content index builds with OCR ticked and says the picture was not read for want of an OCR language',
              msg.startswith('Indexed') and 'no OCR language' in msg and 'with OCR' not in msg and 'could not be read' not in msg, msg[:300])
        ui('setnamed', Name='Words to find inside files', Value=word)
        found = wait(lambda: any(n.lower().endswith('meeting-notes.txt') for n in ui('names', Value=folder[:2]).splitlines()), 20, 1)
        check('no OCR language: words in the text file are found', found)
        check('no OCR language: the app keeps running', responding())
    finally:
        close_all()
    probs = log_problems(mark)
    check('no OCR language: no error in the log', not probs, probs[:3])


# ------------------------------------------------------------------ S8
def s8(version, hours):
    """Soak: the candidate runs for `hours` with a live search index of the system drive and memory history on.
    Every minute its private memory, handles, threads and GDI/USER objects are written down; at the end the last hour
    must not be above the first by more than 15 % (and 60 MB), and the log must hold no error."""
    d = rc_dir(version)
    answer_first_start()
    unpack_missing(version, d)
    exe = (glob.glob(os.path.join(d, 'unpacked', 'x64-portable', '**', 'Winhance.exe'), recursive=True) or [None])[0]
    if not exe:
        check('the x64 portable copy is unpacked (run s6 first)', False)
        return save(version, 's8')
    samples_path = os.path.join(d, 'soak-samples.csv')
    log_before = {f: os.path.getsize(f) for f in glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log'))}
    # Its own index file, so the user's index is never touched. Opened and indexed the way the other trials do it: with fixed
    # pauses instead, a slow first start once left the drive without an index, and three hours were spent on an idle app.
    os.makedirs(SANDBOX, exist_ok=True)
    started = launch(exe, {'WINHANCE_FS_INDEX': os.path.join(d, 'soak-index.bin')})
    drive = os.environ.get('SystemDrive', 'C:')
    msg = index_system_drive() if started else 'the app did not start'
    live = msg.startswith('Indexed') and in_names(touch(SANDBOX, 's8-first'))
    check(f'soak: the {drive} drive is indexed and kept live (a file made just now is found)', live,
          (msg[:300], ui('checks')[:300], live_text()[:300]))
    if not live:  # Hours of an app without an index would say nothing.
        close_all()
        return save(version, 's8')
    print(f'      {msg[:200]}', flush=True)
    with open(samples_path, 'w', encoding='utf-8') as fh:
        fh.write('minute,private_mb,working_mb,handles,threads,gdi,user,cpu_s\n')
    churn = os.path.join(SANDBOX, 's8-churn')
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
        # Something for the live index to follow, also on a machine that nobody uses: 100 new files a minute, the last 100 deleted.
        shutil.rmtree(os.path.join(churn, str(minute - 1)), ignore_errors=True)
        os.makedirs(os.path.join(churn, str(minute)), exist_ok=True)
        for i in range(100):
            touch(os.path.join(churn, str(minute)), f's8-{i}')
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
    shutil.rmtree(churn, ignore_errors=True)
    check('soak: the index is still live at the end (a file made just now is found)', in_names(touch(SANDBOX, 's8-last')), live_text()[:300])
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


# ------------------------------------------------------------------ x86 with a whole-drive index
def app_log_lines():
    """Lines of the newest app log (each start writes a new one)."""
    logs = sorted(glob.glob(os.path.join(LOGDIR, 'Winhance_Log_*.log')), key=os.path.getmtime)
    return open(logs[-1], encoding='utf-8', errors='ignore').read().splitlines() if logs else []


# A finished build or background catch-up, as the app logs it (the same pattern before and after Build Index).
REBUILT = r'Search index: [\d,]+ items in \d+ ms|Search index caught up'


def x86big(version, minutes=10):
    """The 32-bit build with a copy of the user's whole-drive name index (the original is only read): it loads it,
    then a rebuild is started with Build Index while that index is still in memory (old and new side by side, the
    case that ended the 2 GB build). The rebuild must finish, and the app keep running, answering, and under 2.5 GB."""
    d = rc_dir(version)
    exe = os.path.join(d, 'unpacked', 'x86-portable', 'Winhance.exe')
    user_index = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance-FS', 'search-index.bin')
    if not (os.path.exists(exe) and os.path.exists(user_index)):
        check('x86 big index: the x86 portable copy and a whole-drive index exist', False, (exe, user_index))
        return save(version, 'x86big')
    copy = os.path.join(d, 'x86big-index.bin')
    shutil.copyfile(user_index, copy)
    uia = os.path.join(HERE, 'uia.ps1')
    uia2 = os.path.join(HERE, 'uia2.ps1')
    probe = ("$p = Get-Process Winhance -ErrorAction SilentlyContinue | Select-Object -First 1; "
             "if ($p) { '{0},{1}' -f $p.Responding, [math]::Round($p.PrivateMemorySize64/1MB) } else { 'gone' }")
    close_all()
    try:
        before = len(lines())
        subprocess.Popen([exe], cwd=os.path.dirname(exe), env=dict(os.environ, WINHANCE_FS_INDEX=copy))
        check('x86 big index: starts', wait(lambda: any('OnStartup method completed' in l for l in lines_since(before)), 240, 1))

        def loaded():
            for l in app_log_lines():
                m = re.search(r'Search index checked and loaded at start: ([\d,]+) items', l)
                if m:
                    return int(m.group(1).replace(',', ''))
            return 0
        wait(lambda: loaded() > 0, 120, 2)
        entries = loaded()
        check(f'x86 big index: a whole-drive index is loaded ({entries:,} items, at least 1,000,000)', entries >= 1_000_000, entries)

        # Rebuild while the loaded index stays in memory.
        ps(f"& '{uia}' -Action click -Name 'File Manager'")
        time.sleep(4)
        present = ''
        for _ in range(10):
            ps(f"& '{uia2}' -Action tab -Value 'Search'")
            time.sleep(3)
            present = ps(f"& '{uia2}' -Action names -Value 'Build Index'")
            if 'Build Index' in present:
                break
        check('x86 big index: the Search tab answers (Build Index is there)', 'Build Index' in present, present[:200])
        drive = os.environ.get('SystemDrive', 'C:')
        root = re.compile(r'(^|[\s(,:])' + re.escape(drive + '\\') + r'(?=[\s),]|$)')
        summary = next((t for t in ps(f"& '{uia2}' -Action texts -Value ' items '").splitlines() if ' items · ' in t), '')
        # The summary line may be hidden in a short window; the app log names the loaded index's root too
        # ("Live search index updates ... on C:\\" right after it is loaded).
        by_summary = ' · ' in summary and bool(root.search(summary.split(' · ')[1]))

        def live_lines():
            return [l for l in app_log_lines() if 'Live search index updates' in l]

        def root_live_now():
            # The log names the root when live updates start or fall behind; the Search tab's live line shows the
            # current state (live updates that start late are not logged).
            if any(root.search(l.split(' on ', 1)[1]) for l in live_lines() if ' on ' in l):
                return True
            text = ps(f"& '{uia2}' -Action helptexts -Value '.'")
            return 'Kept up to date as files change: ' in text and bool(
                root.search(text.split('Kept up to date as files change: ', 1)[1].split(' · ', 1)[0]))
        by_log = by_summary or wait(root_live_now, 60, 3)
        check(f'x86 big index: the loaded index is the {drive}\\ drive', by_summary or by_log, (summary[:120], [l[:120] for l in live_lines()][:2]))
        built_before = sum(1 for l in app_log_lines() if re.search(REBUILT, l))
        ps(f"& '{uia2}' -Action btnname -Value 'Build Index'")

        def rebuilt():
            return sum(1 for l in app_log_lines() if re.search(REBUILT, l)) > built_before
        samples = []
        done = False
        end = time.time() + minutes * 60
        while time.time() < end:
            samples.append(ps(probe, 60).strip())
            done = done or rebuilt()
            time.sleep(10)
        gone = [x for x in samples if x == 'gone']
        stuck = [x for x in samples if x.startswith('False')]
        peak = max((int(x.split(',')[1]) for x in samples if ',' in x), default=0)
        # Any rebuild finished after the button (the one it started, or a background catch-up of the same drive) held
        # the old index and the new one side by side: the case being tested. It must cover the system drive.
        finished = [l for l in app_log_lines() if re.search(REBUILT, l)][built_before:]
        check('x86 big index: a rebuild finishes after Build Index while the old index is loaded', done and bool(finished),
              [l[:160] for l in finished][-2:])
        # The root itself (C:\), not a folder in it: "(C:\ mft)" in a build line, "building C:\ again" before a catch-up.
        log = app_log_lines()
        caught = False
        if any('caught up' in l for l in finished):
            # The catch-up that finished names its roots in the last "building ... again" line before it.
            last = max(i for i, l in enumerate(log) if 'Search index caught up' in l)
            started = [l for l in log[:last] if 'again in the background' in l and 'building' in l]
            caught = bool(started) and bool(root.search(started[-1].split('building', 1)[1]))
        check(f'x86 big index: the rebuilt index is the {drive}\\ drive', any(root.search(l) for l in finished) or caught,
              [l[:200] for l in finished][-2:])
        live = ''
        if any(x != 'gone' for x in samples[-1:]):
            ps(f"& '{uia2}' -Action tab -Value 'Search'")

            def kept():
                text = ps(f"& '{uia2}' -Action helptexts -Value '.'")
                if 'Kept up to date as files change: ' not in text:
                    return False
                kept_roots = text.split('Kept up to date as files change: ', 1)[1].split(' · ', 1)[0]  # live roots only
                return bool(root.search(kept_roots))
            live = wait(kept, 120, 5)
        check(f'x86 big index: live updates are on again for {drive}\\ after the rebuild', bool(live))
        check(f'x86 big index: keeps running for {minutes:g} min', not gone, samples[-3:])
        check('x86 big index: the window keeps answering (no sample "not responding")', not stuck, (len(stuck), len(samples)))
        check(f'x86 big index: memory stays under 2.5 GB (peak {peak} MB)', 0 < peak < 2560, peak)
        errors = [l for l in lines_since(before) if 'Error' in l or 'Exception' in l]
        check('x86 big index: no error in the startup log', not errors, errors[:3])
    finally:
        close_all()
        try:
            os.remove(copy)
        except OSError:
            pass
    return save(version, 'x86big')

if __name__ == '__main__':
    step, version = sys.argv[1], sys.argv[2]
    # Every step keeps the display on (and turns it back on first): S6 alone takes about ten minutes, long enough for
    # the display to go off, and with it off WPF draws nothing for the next sweep's screenshots (see display.py).
    sys.path.insert(0, HERE)
    import display
    display.keep_display_on()
    ok = {'download': lambda: download(version), 's6': lambda: s6(version), 'winget': lambda: winget(version),
          'x86big': lambda: x86big(version, float(sys.argv[3]) if len(sys.argv) > 3 else 10),
          's4': lambda: s4(version, sys.argv[3].split(',') if len(sys.argv) > 3 else None),
          's8': lambda: s8(version, float(sys.argv[3]) if len(sys.argv) > 3 else 8.0)}[step]()
    sys.exit(0 if ok else 1)
