"""Agent contract WF-11, WF-12, WF-32, WF-35: access_diagnose. Works in a temporary folder; the only program that has a file
open is this script, and the only permission changed is the one this script sets on that folder and takes back."""
import hashlib
import json
import os
import subprocess
import time

TOOLS = ['access_diagnose']


def run(c, env, check, folder):
    work = os.path.join(folder, 'Game', 'Assets')
    os.makedirs(work)
    scene, plain = os.path.join(work, 'scene.txt'), os.path.join(work, 'plain.txt')
    for file in (scene, plain):
        with open(file, 'w', encoding='utf-8') as fh:
            fh.write('scene')
    plans = os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'plans')
    before = _state(folder)

    def ask(target, operation, request='access-1'):
        return c.tool('access_diagnose', requestId=request, targetRef=target, operation=operation)

    drives = c.tool('volume_list', requestId='access-0', scope='connected')['data']['volumes']
    here = next((v for v in drives if v.get('root', '').lower() == folder[:3].lower()), None)
    if here is None:
        print('SKIP  access_diagnose on a real file: the temporary folder is not on a local drive', flush=True)
        return
    ref = lambda path: here['volumeId'] + ':' + path[3:].replace('\\', '/')

    r = ask(ref(plain), 'write')
    check('access_diagnose answers in the contract envelope', r.get('schemaVersion') == 1 and r.get('requestId') == 'access-1' and r.get('status') == 'ok'
          and r['snapshot'].get('volumeId') == here['volumeId'] and {'cause', 'owners', 'requiredRights', 'options'} <= set(r['data']), r)
    check('access_diagnose: nothing stops a normal file', r['data'].get('cause') == 'none' and r['data']['owners'] == [], r)

    with open(scene, 'r+', encoding='utf-8'):
        r = ask(ref(scene), 'rename')
        data = r['data']
        owner = data['owners'][0] if data.get('owners') else {}
        check('access_diagnose names the program that has the file open', data.get('cause') == 'sharing_violation' and owner.get('pid') == os.getpid()
              and owner.get('startId') and owner.get('startedAt') and owner.get('session') == 'same', r)
        check('access_diagnose: a lock is about its owner, never about rights', data['options'][:1] == ['inspect_lock_owner'] and data['requiredRights'] == []
              and 'ownership' not in json.dumps(r).lower() and 'repair_acl' not in json.dumps(r), r)
        check('access_diagnose: a file inside holds its folder', ask(ref(os.path.dirname(work)), 'rename')['data'].get('cause') == 'sharing_violation')
    big = os.path.join(folder, 'Big')
    os.makedirs(os.path.join(big, 'In'))
    for i in range(520):
        open(os.path.join(big, f'{i}.txt'), 'w').close()
    with open(os.path.join(big, 'In', 'deep.txt'), 'w'):
        r = ask(ref(big), 'rename')
        check('access_diagnose finds a file open deep in a big folder', r['data'].get('cause') == 'sharing_violation' and os.getpid() in [o.get('pid') for o in r['data']['owners']], r)
    os.remove(os.path.join(big, 'In', 'deep.txt'))
    before.update({k: v for k, v in _state(folder).items() if k.startswith(big)})
    check('access_diagnose: free again after it is closed', ask(ref(scene), 'rename')['data'].get('cause') == 'none')

    r = ask(ref(os.path.join(work, 'Old', 'gone.txt')), 'read')
    check('access_diagnose: a missing path says where it stops', r['data'].get('cause') == 'missing_path' and r['data']['summary'].startswith('Old '), r)

    secret = '111111-222222-333333-444444-555555-666666-777777-888888'
    r = ask(secret, 'read')
    check('access_diagnose never repeats what is not a target', r.get('reasonCode') == 'invalid_target' and '111111' not in json.dumps(r), r)
    check('access_diagnose takes no letter, no way up and no stream', [ask(t, 'read').get('reasonCode') for t in (plain, here['volumeId'] + ':../x', ref(plain) + ':s')] == ['invalid_target'] * 3)
    check('access_diagnose: unknown ids and operations are typed errors', [ask('vol-none:x', 'read').get('reasonCode'), ask('prj-none', 'read').get('reasonCode'), ask(ref(plain), 'delete').get('reasonCode'), ask(ref(plain), 'read', 'two words').get('reasonCode')]
          == ['unknown_volume', 'unknown_project', 'invalid_operation', 'invalid_request_id'])

    # A project pinned by the app: here, then on a drive that is away.
    if here.get('match') == 'unique':
        library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
        os.makedirs(os.path.dirname(library), exist_ok=True)
        away = 'vol-' + 'c' * 20
        marker = hashlib.sha256('\n'.join(['Folder', '', '', '', '']).encode()).hexdigest()[:20]
        for step, (volume, cause) in enumerate(((here['volumeId'], 'none'), (away, 'offline_volume'))):
            _write(library, step, {'version': 1, 'generation': 5, 'projects': [{'id': 'prj-access', 'name': 'Game', 'volumeId': volume, 'relativePath': os.path.dirname(work)[3:], 'engine': 'Folder', 'marker': marker}],
                                   'volumes': [{'id': away, 'label': 'Media C', 'lastRoot': 'Q:\\', 'pastRoots': 'Q:', 'match': 'Unique', 'lastSeenUtc': '2026-01-01T00:00:00Z', 'generation': 2}]})
            r = ask('prj-access', 'write')
            check(f'access_diagnose takes a project id ({cause})', r['data'].get('cause') == cause and ('path' in r['data']) == (cause == 'none')
                  and r.get('status') == ('ok' if cause == 'none' else 'offline'), r)
            if cause == 'none':
                _denied(ask, check, os.path.dirname(work), plans)
        _write(library, 2, {'version': 1, 'generation': 6, 'projects': [], 'volumes': []})
        ask(ref(plain), 'read')

    check('access_diagnose changed no file', _state(folder) == before, _state(folder))


def _denied(ask, check, project, plans):
    """The project's folder refuses this account: the answer is a plan for the user, and nothing is changed."""
    icacls = lambda *a: subprocess.run(['icacls', project, *a], capture_output=True, text=True).stdout
    account = subprocess.run(['whoami', '/user', '/fo', 'csv', '/nh'], capture_output=True, text=True).stdout.strip().split('"')[-2]
    icacls('/deny', f'*{account}:(OI)(CI)(RD)')
    try:
        denied = icacls()
        old = set(_state(plans))
        r = ask('prj-access', 'read')
        data = r['data']
        new = set(_state(plans)) - old
        check('access_diagnose offers a plan for a project folder that refuses its owner', data.get('cause') == 'acl_denied' and data['requiredRights'] == ['list the folder']
              and data['options'][:1] == ['repair_acl'] and data.get('planOperation') == 'repair_acl' and str(data.get('planId')).startswith('plan-') and len(new) == 1, r)
        check('access_diagnose: the same question has the same plan', ask('prj-access', 'read')['data'].get('planId') == data.get('planId') and set(_state(plans)) - old == new)
        check('access_diagnose changes no permission, and tells no account id', icacls() == denied and account not in json.dumps(r), r)
        for file in new:
            os.remove(file)
    finally:
        icacls('/remove:d', f'*{account}')


def _write(file, step, value):
    with open(file, 'w', encoding='utf-8') as fh:
        json.dump(value, fh)
    os.utime(file, (time.time() + 60 + step * 5,) * 2)  # the server reads it again when its time changes


def _state(folder):
    out = {}
    for at, dirs, files in os.walk(folder):
        for name in files:
            info = os.stat(os.path.join(at, name))
            out[os.path.join(at, name)] = (info.st_size, info.st_mtime_ns)
        out.update({os.path.join(at, d): None for d in dirs})
    return out
