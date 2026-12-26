"""Acceptance of WF-15, WF-20, WF-22 and WF-24 as an assistant sees it, where one tool's answer goes into another: a storage
plan's copy into propose_repair, its candidates into propose_recycle. Everything is made in the temporary folder it is given;
Git only runs on these fixtures, without the user's settings."""
import ctypes
import ctypes.wintypes
import json
import os
import random
import shutil
import stat
import subprocess
import time

TOOLS = ['storage_plan', 'project_inventory', 'propose_repair']
MB = 1 << 20


def _write(root, relative, data):
    path = os.path.join(root, *relative.split('/'))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as fh:
        fh.write(data)
    return path


def _sparse(path, length):
    """Gives a file a length it does not take on the disk, as a virtual disk has."""
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.CreateFileW.restype = ctypes.wintypes.HANDLE
    kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.wintypes.DWORD, ctypes.wintypes.DWORD, ctypes.c_void_p, ctypes.wintypes.DWORD, ctypes.wintypes.DWORD, ctypes.wintypes.HANDLE]
    kernel.DeviceIoControl.argtypes = [ctypes.wintypes.HANDLE, ctypes.wintypes.DWORD, ctypes.c_void_p, ctypes.wintypes.DWORD, ctypes.c_void_p, ctypes.wintypes.DWORD, ctypes.POINTER(ctypes.wintypes.DWORD), ctypes.c_void_p]
    kernel.SetFilePointerEx.argtypes = [ctypes.wintypes.HANDLE, ctypes.c_longlong, ctypes.c_void_p, ctypes.wintypes.DWORD]
    kernel.SetEndOfFile.argtypes = kernel.CloseHandle.argtypes = [ctypes.wintypes.HANDLE]
    handle = kernel.CreateFileW(path, 0xC0000000, 0, None, 3, 0, None)
    done = ctypes.wintypes.DWORD()
    # Python's own truncate would write the zeros.
    made = kernel.DeviceIoControl(handle, 0x900C4, None, 0, None, 0, ctypes.byref(done), None) and kernel.SetFilePointerEx(handle, length, None, 0) and kernel.SetEndOfFile(handle)
    kernel.CloseHandle(handle)
    return bool(made)


def _result(c, reply):
    """The result of a queued job."""
    until = time.time() + 60
    while time.time() < until:
        r = c.tool('job_status', requestId='accept-job', jobId=reply.get('data', {}).get('jobId', ''))
        if r.get('data', {}).get('state') not in ('queued', 'running'):
            return r['data'].get('result') or r
        time.sleep(0.1)
    return {}


def _files(root):
    return sorted(os.path.relpath(os.path.join(d, f), root) for d, _, fs in os.walk(root) for f in fs)


def _copied(env, plan_id):
    """The files a copy plan would copy, from the plan and the list beside it."""
    data = env['WINHANCE_FS_AGENT_DATA']
    with open(os.path.join(data, 'plans', plan_id + '.json'), encoding='utf-8') as fh:
        steps = json.load(fh)['plan']['steps']
    names = []
    for step in steps:
        with open(os.path.join(data, 'copies', step['data']['manifest'] + '.json'), encoding='utf-8') as fh:
            names += [f['path'] for f in json.load(fh)['files']]
    return sorted(names)


def _copies(c, env, check, place, ref):
    """WF-22: the copy a backup plan prepares holds everything, whatever lies in the folder."""
    projects = os.path.join(place, 'Projects')
    _write(projects, 'Harbor/main.c', b'int main;')
    _write(projects, 'Harbor/art/hero.blend', b'drawn by hand')
    _write(projects, 'Painter/models/style.safetensors', b'my own training')  # two folders down, as in LM Studio
    _write(projects, 'notes.txt', b'remember')
    r = c.tool('storage_plan', requestId='accept-1', rootRef=ref + '/Projects', goal='backup', copyTo=ref + '/Backup')
    plan = _result(c, r)
    copy = plan.get('copy', {})
    check('storage_plan backup: the copy of a folder of projects with a model in it holds every file',
          copy.get('planId') and _copied(env, copy['planId']) == _files(projects), plan)
    r = c.tool('propose_repair', requestId='accept-2', planId=copy.get('planId', ''), operation='copy_verified')
    check('the copy of a storage plan can be proposed', r.get('status') == 'ok' and r['data'].get('state') == 'waiting', r)
    r = c.tool('propose_repair', requestId='accept-3', planId=plan.get('planId', ''), operation='copy_verified')
    check('propose_repair says what to do with the id of the storage plan itself',
          r.get('reasonCode') == 'not_a_repair_plan' and 'copyTo' in r['data']['message'] and 'propose_recycle' in r['data']['message'], r)

    # A model folder: a backup holds all of it; a move takes the complete models and names what it leaves.
    store = os.path.join(place, 'ollama')
    weights = 'b' * 64
    _write(store, 'blobs/sha256-' + weights, b'GGUF weights')
    _write(store, 'blobs/quantize.py', b'print()')
    layer = {'mediaType': 'application/vnd.ollama.image.model', 'digest': 'sha256:' + weights, 'size': 12}
    _write(store, 'manifests/registry.ollama.ai/library/tiny/latest', json.dumps({'layers': [layer]}).encode())
    _write(store, 'manifests/registry.ollama.ai/library/half/latest', json.dumps({'layers': [{**layer, 'digest': 'sha256:' + 'c' * 64}]}).encode())
    plan = _result(c, c.tool('storage_plan', requestId='accept-4', rootRef=ref + '/ollama', goal='backup', copyTo=ref + '/Backup'))
    copy = plan.get('copy', {})
    check('storage_plan backup: the copy of a model folder holds its scripts and incomplete models too',
          copy.get('planId') and _copied(env, copy['planId']) == _files(store), plan)
    plan = _result(c, c.tool('storage_plan', requestId='accept-5', rootRef=ref + '/ollama', goal='relocate', copyTo=ref + '/Models'))
    copy = plan.get('copy', {})
    check('storage_plan relocate: the copy of a model folder names the models it leaves out',
          copy.get('planId') and len(_copied(env, copy['planId'])) == 2 and any(n.startswith('half:latest') for n in copy.get('notCopied', [])), plan)


def _space(c, check, place, ref):
    """WF-20 and WF-24: what a file takes, not what it holds; one file with two names; the way to the Recycle Bin."""
    disks = os.path.join(place, 'disks')
    one, two = _write(disks, 'vm/disk.vhdx', b'boot' * 25_000), _write(disks, 'old/disk copy.vhdx', b'boot' * 25_000)
    if not (_sparse(one, 64 * MB) and _sparse(two, 64 * MB)):
        print('SKIP  storage_plan on sparse files: the temporary folder is on a file system without them', flush=True)
        return
    film = _write(disks, 'film.mp4', random.Random(5).randbytes(2 * MB))
    os.link(film, os.path.join(disks, 'film again.mp4'))
    plan = _result(c, c.tool('storage_plan', requestId='accept-6', rootRef=ref + '/disks', goal='inspect'))
    sure = [x for x in plan.get('candidates', []) if x['verified']]
    check('storage_plan: a sparse virtual disk and two links to one file do not inflate what can be freed',
          plan.get('logicalBytes') == 128 * MB + 4 * MB and 2 * MB <= plan['allocatedBytes'] < 3 * MB and plan.get('extraHardLinks') == 1
          and [os.path.splitext(x['name'])[1] for x in sure] == ['.vhdx'] and sure[0]['bytes'] == plan['verifiedBytes'] < MB, plan)
    r = c.tool('propose_recycle', paths=[p for x in plan.get('candidates', []) if 'blocked' not in x for p in x['paths']], reason='An exact copy')
    check('the candidates of a storage plan can be proposed for the Recycle Bin', r.get('proposed') == 1 and not r.get('refused'), r)
    check('and stay where they are', os.path.exists(one) and os.path.exists(two))


def _remote(c, check, folder, place, ref):
    """WF-15: two repositories that only say they come from the same place."""
    if shutil.which('git') is None:
        print('SKIP  project_inventory on a shared remote address: no Git', flush=True)
        return
    settings = _write(folder, 'gitconfig', b'[user]\n\tname = Smoke\n\temail = smoke@example.com\n[init]\n\tdefaultBranch = main\n')
    env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=settings, GIT_TERMINAL_PROMPT='0')
    for name in ('GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE'):
        env.pop(name, None)
    for name in ('one', 'two'):
        at = os.path.dirname(_write(place, f'git/{name}/{name}.txt', name.encode()))
        for args in (['init', '-q'], ['add', '-A'], ['commit', '-q', '-m', name], ['remote', 'add', 'origin', 'https://example.com/Quay/Harbor.git'],
                     ['update-ref', 'refs/remotes/origin/main', 'HEAD']):
            subprocess.run(['git', *args], cwd=at, env=env, check=True, capture_output=True, timeout=60)
    found = _result(c, c.tool('project_inventory', requestId='accept-7', rootRef=ref + '/git'))
    variants = found.get('variants', [])
    check('project_inventory: the same remote address alone is never coverage',
          len(variants) == 2 and all(v['work']['state'] == 'clean' and v['protection'] == 'unknown' for v in variants)
          and {u['variantId'] for u in found['unprotected']} == {v['variantId'] for v in variants}
          and any(m['kind'] == 'same_remote_address' for m in found['matchEvidence']), found)
    for d, _, fs in os.walk(os.path.join(place, 'git')):
        for f in fs:
            os.chmod(os.path.join(d, f), stat.S_IWRITE)  # Git's objects are read-only; the folder is removed afterwards


def run(c, env, check, folder):
    place = os.path.join(folder, 'place')
    os.makedirs(place)
    drive = os.path.splitdrive(place)[0] + '\\'
    volume = next((v for v in c.tool('volume_list', requestId='accept-0', scope='connected', limit=100)['data']['volumes'] if v.get('root', '').upper() == drive.upper()), None)
    if volume is None or volume['match'] != 'unique':
        print('SKIP  acceptance on real folders: the drive of the temporary folder reports no unique identity', flush=True)
        return
    ref = volume['rootRef'] + os.path.relpath(place, drive).replace('\\', '/')
    kept = [env['WINHANCE_FS_PROPOSALS'], env['WINHANCE_FS_AGENT_DATA']]
    before = [set(os.listdir(k)) if os.path.isdir(k) else set() for k in kept]
    _copies(c, env, check, place, ref)
    _space(c, check, place, ref)
    _remote(c, check, folder, place, ref)
    # Later checks count the proposals and look at what the server leaves.
    for at, names in zip(kept, before):
        for name in set(os.listdir(at)) - names if os.path.isdir(at) else ():
            path = os.path.join(at, name)
            shutil.rmtree(path) if os.path.isdir(path) else os.remove(path)
