"""Agent contract WF-20, WF-21, WF-22, WF-24: storage_plan. Works in a temporary folder with made-up files and models."""
import base64
import ctypes
import glob
import hashlib
import json
import os
import random
import time

TOOLS = ['storage_plan']


def _write(root, relative, data):
    path = os.path.join(root, *relative.split('/'))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as fh:
        fh.write(data)
    return path


def _fixture(root):
    film = random.Random(1).randbytes(2_000_000)
    _write(root, 'Films/film.mp4', film)
    _write(root, 'Downloads/film.mp4', film)
    _write(root, 'same size.mp4', random.Random(2).randbytes(2_000_000))
    _write(root, 'Downloads/ship.blend', b'drawn by hand' * 100)
    for name in ('setup.exe', 'setup (1).exe'):  # the same installer, downloaded twice
        _write(root, 'Downloads/' + name, b'MZ' * 600_000)
        with open(os.path.join(root, 'Downloads', name + ':Zone.Identifier'), 'wb') as fh:
            fh.write(b'[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://dl.example.com/setup.exe?token=not-to-be-shown\r\n')
    _write(root, 'tool/tool.csproj', b'<Project/>')
    _write(root, 'tool/bin/tool.dll', b'built' * 1000)
    _write(root, 'tool/bin/notes.txt', b'mine')
    os.link(os.path.join(root, 'same size.mp4'), os.path.join(root, 'same file.mp4'))

    # Two tags of Ollama share their weights; one model came with its publisher's license; one may be the user's own.
    def blob(data):
        name = hashlib.sha256(data).hexdigest()
        _write(root, 'ollama/blobs/sha256-' + name, data)
        return 'sha256:' + name

    def model(tag, weights, **others):
        layers = [{'mediaType': 'application/vnd.ollama.image.' + kind, 'digest': digest} for kind, digest in {'model': weights, **others}.items()]
        _write(root, 'ollama/manifests/registry.ollama.ai/library/' + tag, json.dumps({'schemaVersion': 2, 'layers': layers}).encode())

    shared, alone = blob(b'shared weights' * 1000), blob(b'own weights' * 1000)
    model('llama3/8b', shared)
    model('llama3/latest', shared)
    model('phi3/mini', alone, license=blob(b'MIT License'))
    model('my-finetune/latest', blob(b'tuned weights' * 1000), template=blob(b'{{ .Mine }}'))
    _write(root, 'ollama/blobs/chats.db', b'database')
    _write(root, 'ollama/blobs/quantize.py', b'print()')


def _short(path):
    """The name such as C:\\Users\\JOHNSM~1 that some drives keep for a folder; the path itself where there is none."""
    buffer = ctypes.create_unicode_buffer(32768)
    return buffer.value if ctypes.windll.kernel32.GetShortPathNameW(path, buffer, len(buffer)) else path


def _finished(c, env, reply, known=None):
    """The plan of a queued job and the job's result: through job_status where that tool is there, else from the plan
    file it leaves (known: the plan that was there before)."""
    polled = any(t['name'] == 'job_status' for t in c.request('tools/list')['result']['tools'])
    until = time.time() + 60
    while time.time() < until:
        if polled:
            status = c.tool('job_status', requestId='storage-job', jobId=reply['data']['jobId']).get('data', {})
            if status.get('state') in ('done', 'failed', 'cancelled'):
                result = status.get('result') or {}
                return result.get('planId'), result
        else:
            files = glob.glob(os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'storage', 'splan-*.json'))
            plans = [n for n in (os.path.basename(f)[:-5] for f in files) if '.' not in n and n != known]
            if plans:
                return plans[0], None
        time.sleep(0.2)
    return None, None


def run(c, env, check, folder):
    root = os.path.join(folder, 'place')
    _fixture(root)
    before = {p: os.stat(p).st_mtime_ns for p in glob.glob(root + '/**/*', recursive=True)}

    drives = c.tool('volume_list', requestId='storage-1', scope='connected', limit=100)['data']['volumes']
    drive = os.path.splitdrive(root)[0] + '\\'
    volume = next((v for v in drives if v.get('root', '').upper() == drive.upper()), None)
    if volume is None or volume['match'] == 'ambiguous':
        print('SKIP  storage_plan: the drive of the temporary folder has no certain identity', flush=True)
        return
    ref = volume['rootRef'] + os.path.relpath(root, drive).replace('\\', '/')

    r = c.tool('storage_plan', requestId='storage-2', rootRef=ref, goal='inspect', limit=2)
    check('storage_plan runs as a job', r.get('status') == 'queued' and r['data'].get('jobId') and r['data'].get('subscriptionId'), r)
    plan, result = _finished(c, env, r)
    check('storage_plan finishes', plan, r)
    start = base64.b64encode(f'{plan}:0'.encode()).decode()
    r = c.tool('storage_plan', requestId='storage-3', rootRef=ref, goal='inspect', cursor=start, limit=2)
    data = r.get('data', {})
    check('storage_plan answers with the fields of the contract', r.get('status') == 'ok'
          and {'verifiedBytes', 'conditionalBytes', 'protectedBytes', 'planId', 'reasons'} <= set(data), r)
    short = _short(root)
    if short.lower() != root.lower():
        r2 = c.tool('storage_plan', requestId='storage-3s', rootRef=volume['rootRef'] + os.path.relpath(short, drive).replace('\\', '/'), goal='inspect', cursor=start, limit=2)
        check('storage_plan: a folder asked for by its old short name is the same folder', r2.get('status') == 'ok' and r2['data'].get('planId') == data.get('planId'), r2)
    if result is not None:
        check('the finished job has the same numbers', [result[k] for k in ('verifiedBytes', 'conditionalBytes', 'protectedBytes')] == [data[k] for k in ('verifiedBytes', 'conditionalBytes', 'protectedBytes')], result)
    check('storage_plan: every byte is in one number',
          data['verifiedBytes'] + data['conditionalBytes'] + data['protectedBytes'] + data['recycleBinBytes'] == data['allocatedBytes'], data)
    copy = data['candidates'][0]
    check('storage_plan: only the exact copy is verified, the best placed one is kept',
          copy['verified'] and copy['paths'] == [os.path.join(root, 'Downloads', 'film.mp4')] and copy['keptCopy'] == os.path.join(root, 'Films', 'film.mp4')
          and 3_200_000 <= data['verifiedBytes'] < 3_300_000, data)
    check('storage_plan: a second hard link is counted once', data.get('extraHardLinks') == 1, data)
    models = {m['name']: m for m in data.get('models', [])}
    check('storage_plan: a blob two tags share is not offered for either',
          models['llama3:8b']['freesBytes'] == 0 and models['llama3:8b']['sharedWith'] == ['llama3:latest'] and models['phi3:mini']['freesBytes'] > 0, models)
    check('storage_plan: a model that nothing shows to come from a registry may be your own',
          models['my-finetune:latest']['freesBytes'] == 0 and 'replacement' not in models['my-finetune:latest'] and len(models['my-finetune:latest']['customRisk']) == 2, models)

    seen, cursor = list(data['candidates']), data.get('nextCursor')
    while cursor:
        page = c.tool('storage_plan', requestId='storage-4', rootRef=ref, goal='inspect', cursor=cursor, limit=2)
        seen += page['data']['candidates']
        cursor = page.get('nextCursor')
    text = json.dumps(seen)
    check('storage_plan pages through every candidate once', [s['number'] for s in seen] == list(range(1, data['candidatesTotal'] + 1)), seen)
    check('storage_plan: a database, a script, an unknown file and equal sizes are never candidates',
          not any(n in text for n in ('chats.db', 'quantize.py', 'ship.blend', 'same size.mp4', 'same file.mp4')), seen)
    free = {p for s in seen if 'blocked' not in s for p in s.get('paths', [])}
    check('storage_plan: what is not blocked can all go; the copy that stays is blocked',
          free == {os.path.join(root, 'Downloads', n) for n in ('film.mp4', 'setup (1).exe')} or free == {os.path.join(root, 'Downloads', n) for n in ('film.mp4', 'setup.exe')}, seen)
    check('storage_plan: notes in a build folder block it', any(s['name'] == 'bin in tool' and 'blocked' in s for s in seen), seen)
    check('storage_plan names the site of a download, not its address', 'dl.example.com' in text and 'not-to-be-shown' not in text, seen)

    r = c.tool('storage_plan', requestId='storage-5', rootRef=ref, goal='backup')
    plan, _ = _finished(c, env, r, known=plan)
    start = base64.b64encode(f'{plan}:0'.encode()).decode()
    data = c.tool('storage_plan', requestId='storage-6', rootRef=ref, goal='backup', cursor=start, limit=100)['data']
    left = {os.path.basename(o['path']) for o in data['omissions']}
    check('storage_plan backup: what is left out is listed in full, and nothing unknown is',
          'setup.exe' in left and not left & {'ship.blend', 'film.mp4', 'chats.db', 'quantize.py', 'notes.txt'} and len(data['omissions']) == data['omissionsTotal']
          and data['includedFiles'] + data['omittedFiles'] == data['files'], data)

    def code(**args):
        return c.tool('storage_plan', **{'requestId': 'storage-7', 'rootRef': ref, 'goal': 'inspect', **args}).get('reasonCode')

    check('storage_plan: a cursor of another goal or folder is refused', code(cursor=start) == 'stale_cursor' and code(cursor='bm9uZTox') == 'stale_cursor')
    check('storage_plan refuses unknown drives, goals and paths that leave the drive', code(rootRef='vol-none:') == 'unknown_volume' and code(goal='delete') == 'invalid_goal'
          and code(rootRef=volume['rootRef'] + '../Windows') == 'invalid_root_ref' and code(rootRef=ref + '/Downloads/setup.exe:Zone.Identifier') == 'invalid_root_ref'
          and code(rootRef=ref + '/nothing here') == 'not_found')
    check('storage_plan changed no file', before == {p: os.stat(p).st_mtime_ns for p in glob.glob(root + '/**/*', recursive=True)})
