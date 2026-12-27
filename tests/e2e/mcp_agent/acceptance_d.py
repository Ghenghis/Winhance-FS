"""Agent contract WF-23, WF-30, WF-32, WF-37 as an assistant meets them: a plan one tool made is carried to propose_repair
and on to what the app will read. Works in a temporary folder; the only permission changed is one this script sets on
that folder and takes back."""
import hashlib
import json
import os
import subprocess
import time

TOOLS = ['access_diagnose', 'propose_repair', 'storage_plan', 'job_status', 'volume_list']


def _write(root, relative, data):
    path = os.path.join(root, *relative.split('/'))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as fh:
        fh.write(data)
    return path


def _json(*parts):
    with open(os.path.join(*parts), encoding='utf-8') as fh:
        return json.load(fh)


def _ollama(root):
    """One whole model, one that lost a part, and a file no model names."""
    def blob(data, keep=True):
        name = 'sha256-' + hashlib.sha256(data).hexdigest()
        if keep:
            _write(root, 'blobs/' + name, data)
        return {'mediaType': 'application/vnd.ollama.image.model', 'digest': name.replace('-', ':'), 'size': len(data)}

    _write(root, 'manifests/registry.ollama.ai/library/whole/latest', json.dumps({'schemaVersion': 2, 'layers': [blob(b'GGUF whole')]}).encode())
    _write(root, 'manifests/registry.ollama.ai/library/half/latest', json.dumps({'schemaVersion': 2, 'layers': [blob(b'GGUF half', keep=False)]}).encode())
    _write(root, 'blobs/chats.db', b'mine')


def _server(like, env, name):
    """A server of this check's own, for a client with this name."""
    server = type(like)(env)
    server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': name, 'version': '1'}})
    server.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
    return server


def run(c, env, check, folder):
    drives = c.tool('volume_list', requestId='acc-d-0', scope='connected', limit=100)['data']['volumes']
    here = next((v for v in drives if v.get('root', '').lower() == folder[:3].lower()), {})
    if here.get('match') != 'unique':
        print('SKIP  acceptance D: the drive of the temporary folder has no certain identity', flush=True)
        return
    env = {**env, 'WINHANCE_FS_AGENT_DATA': os.path.join(folder, 'agent'), 'WINHANCE_FS_DRIVES': os.path.join(folder, 'library')}
    mine, other = _server(c, env, 'claude'), _server(c, env, 'somebody-else')
    try:
        _copies(mine, env, check, folder, here)
        _own_permission_plan(mine, other, env, check, os.path.join(folder, 'Harbor'), here)
    finally:
        for server in (mine, other):
            server.p.stdin.close()
            server.p.wait(timeout=20)


def _copies(c, env, check, folder, here):
    """What storage_plan prepares to copy, and how it reaches the user's review."""
    agent = env['WINHANCE_FS_AGENT_DATA']
    ref = lambda path: here['volumeId'] + ':' + path[3:].replace('\\', '/')

    def storage(source, goal, into):
        """The finished storage_plan, with the copy it prepared and the list of files of each step of that copy."""
        r = c.tool('storage_plan', requestId='acc-d-1', rootRef=ref(source), goal=goal, copyTo=ref(into))
        until = time.time() + 60
        while time.time() < until:
            data = c.tool('job_status', requestId='acc-d-2', jobId=r['data']['jobId'])['data']
            if data.get('state') in ('done', 'failed', 'cancelled'):
                break
            time.sleep(0.2)
        result = data.get('result') or {}
        plan = _json(agent, 'plans', result['copy']['planId'] + '.json')['plan'] if 'planId' in result.get('copy', {}) else {'steps': []}
        files = {f['path'].replace('\\', '/') for s in plan['steps'] for f in _json(agent, 'copies', s['data']['manifest'] + '.json')['files']}
        return result, files

    # A project that has a model file in it is no model folder: a backup of it holds all of it.
    game = os.path.join(folder, 'Harbor')
    everything = {'project.godot', 'scripts/main.gd', 'ai/voices/speech.safetensors', 'ai/voices/config.json'}
    for name in everything:
        _write(game, name, name.encode())
    for goal in ('backup', 'relocate'):
        result, files = storage(game, goal, os.path.join(folder, 'Backup'))
        check(f'storage_plan {goal}: the copy of a project with a model file in it is a copy of the whole project', files == everything, [result.get('copy'), sorted(files)])

    models = os.path.join(folder, 'ollama')
    _ollama(models)
    result, files = storage(models, 'backup', os.path.join(folder, 'Backup'))
    check('storage_plan backup: a backup of a model folder leaves nothing out', 'blobs/chats.db' in files and len(files) == 4, [result.get('copy'), sorted(files)])
    result, files = storage(models, 'relocate', os.path.join(folder, 'NewModels'))
    notes = ' '.join(result['copy'].get('notes', []))
    check('storage_plan relocate: models move whole with their manifests', len(files) == 2 and any(f.startswith('manifests/') for f in files), [result.get('copy'), sorted(files)])
    check('storage_plan relocate: what stays behind is named', 'half:latest' in notes, result.get('copy'))

    # The plan of the copy is this client's own and goes to the review; the storage plan itself is not a repair.
    r = c.tool('propose_repair', requestId='acc-d-3', planId=result['copy']['planId'], operation=result['copy']['operation'])
    check('the copy storage_plan prepared can be proposed', r.get('status') == 'ok' and r['data'].get('state') == 'waiting', r)
    r = c.tool('propose_repair', requestId='acc-d-4', planId=result['planId'], operation='copy_verified')
    check('propose_repair says that a storage plan is not a repair, instead of asking for another one', r.get('status') == 'failed' and 'copyTo' in json.dumps(r), r)
    check('nothing was copied', not os.path.exists(os.path.join(folder, 'Backup')) and not os.path.exists(os.path.join(folder, 'NewModels')))


def _own_permission_plan(c, other, env, check, project, here):
    """A permission plan is made for the client that asked, and it says how it reaches the user."""
    library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
    marker = hashlib.sha256('\n'.join(['Godot', '', '', '', '']).encode()).hexdigest()[:20]

    account = subprocess.run(['whoami', '/user', '/fo', 'csv', '/nh'], capture_output=True, text=True).stdout.strip().split('"')[-2]
    icacls = lambda *a: subprocess.run(['icacls', project, *a], capture_output=True, text=True)
    os.makedirs(os.path.dirname(library), exist_ok=True)
    with open(library, 'w', encoding='utf-8') as fh:
        json.dump({'version': 1, 'generation': 5, 'volumes': [], 'projects': [
            {'id': 'prj-acceptd', 'name': 'Harbor', 'volumeId': here['volumeId'], 'relativePath': project[3:], 'engine': 'Godot', 'marker': marker}]}, fh)
    icacls('/deny', f'*{account}:(OI)(CI)(RD)')
    try:
        r = c.tool('access_diagnose', requestId='acc-d-5', targetRef='prj-acceptd', operation='read')
        data = r['data']
        check('access_diagnose has a plan for the project folder that refuses its owner', data.get('planOperation') == 'repair_acl' and data.get('planId'), r)
        check('access_diagnose: the next step is one that can be taken: nothing waits in the app yet', 'Approve the repair in' not in data.get('nextStep', '') and 'Repairs' in data.get('nextStep', ''), r)
        r = other.tool('propose_repair', requestId='acc-d-6', planId=data['planId'], operation='repair_acl')
        check('a permission plan made for one client is not another client\'s to propose', r.get('reasonCode') == 'other_principal', r)
        r = c.tool('propose_repair', requestId='acc-d-7', planId=data['planId'], operation='repair_acl')
        check('its own client can propose it', r.get('status') == 'ok' and r['data'].get('state') == 'waiting', r)
    finally:
        icacls('/remove:d', f'*{account}')
