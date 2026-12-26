"""The agent board of the agent contract (WF-29) over the real server process: who works on what in a pinned project, who
may edit a file, what is stuck, bounded pages, and that nothing is written into HermesProof's folder. The folder is made
here, as HermesProof's own source lays it out; everything is temporary."""
import datetime
import hashlib
import json
import os
import time

TOOLS = ['work_board']
PROJECT = 'prj-board'


def write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8', newline='\n') as fh:
        fh.write(text if isinstance(text, str) else json.dumps(text))


def ago(minutes):
    return (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(minutes=minutes)).strftime('%Y-%m-%dT%H:%M:%S.000Z')


def sha(text):
    return hashlib.sha256(text.encode()).hexdigest()


def chain(entries):
    """A ledger by HermesProof's rule: the hash of the entry with sorted names, and the hash of the one before it."""
    lines, before, before_id = [], None, None
    for entry in entries:
        entry = dict(entry, prev_entry_id=before_id, prev_hash=before)
        entry['entry_hash'] = sha(json.dumps(entry, sort_keys=True, separators=(',', ':'), ensure_ascii=False))
        before, before_id = entry['entry_hash'], entry['id']
        lines.append(json.dumps(entry))
    return '\n'.join(lines) + '\n'


def state_of(folder):
    return sorted((os.path.join(at, f), os.stat(os.path.join(at, f)).st_mtime_ns, os.stat(os.path.join(at, f)).st_size) for at, _, files in os.walk(folder) for f in files)


def run(c, env, check, folder):
    check('work_board: an unknown project is a typed error', c.tool('work_board', requestId='bd-1', projectId='prj-none').get('reasonCode') == 'unknown_project')
    check('work_board: ids that are paths are refused', c.tool('work_board', requestId='bd-2', projectId='..\\x').get('reasonCode') == 'invalid_id')
    check('work_board: a path without its project is a typed error', c.tool('work_board', requestId='bd-3', relativePath='README.md').get('reasonCode') == 'project_needed')
    r = c.tool('work_board', requestId='bd-4')
    check('work_board: with nothing pinned the board is empty', r.get('status') == 'ok' and r['data']['projects'] == r['data']['findings'] == r['data']['agents'] == [], r)

    game = os.path.join(folder, 'Harbor Game')
    write(os.path.join(game, 'README.md'), 'hello')
    drive = os.path.splitdrive(os.path.abspath(game))[0] + '\\'
    volumes = c.tool('volume_list', requestId='bd-5', scope='connected', limit=100)['data']['volumes']
    here = next((v for v in volumes if v.get('root', '').lower() == drive.lower()), {})
    if here.get('match') != 'unique':
        print('SKIP  the board on a real project: this PC\'s temporary drive reports no unique identity', flush=True)
        return
    library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')

    def pin(projects, later):
        write(library, {'version': 1, 'generation': 7, 'volumes': [], 'projects': projects})
        os.utime(library, (time.time() + later, time.time() + later))

    pin([{'id': PROJECT, 'name': 'Harbor Game', 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(game)[3:], 'engine': 'Folder', 'marker': sha('\n'.join(['Folder', '', '', '', '']))[:20]}], 60)
    r = c.tool('work_board', requestId='bd-6', projectId=PROJECT, relativePath='README.md', agent='codex')
    check('work_board: without HermesProof nothing may be edited directly', r.get('status') == 'ok' and r['data']['projects'][0]['hermesProof'] is False and r['data']['file']['mayEdit'] is False, r)

    hermes = os.path.join(game, '.hermes3d_orchestrator')

    def put(name, value):
        write(os.path.join(hermes, *name.split('/')), value)

    def lock(number, file, owner, beat, left):
        put(f'locks/{number:024x}.lockdir/metadata.json', {'lock_id': f'{number:024x}', 'file': file, 'owner': owner, 'task_id': 'WF-ART', 'heartbeat_utc': ago(beat), 'expires_utc': ago(-left), 'history': []})

    put('presence/codex.json', {'owner': 'codex', 'status': 'working', 'task_id': 'WF-ART', 'waiting_on': None, 'updated_utc': ago(50), 'expires_utc': ago(48), 'note': 'token: abcdef0123456789abcdef'})
    put('presence/claude.json', {'owner': 'claude', 'status': 'waiting', 'task_id': None, 'waiting_on': 'WF-ART', 'updated_utc': ago(1), 'expires_utc': ago(-1)})
    lock(1, 'Assets/Art', 'codex', 50, 40)
    lock(2, 'docs/notes.md', 'claude', 100, -10)
    put('tasks/claimed/WF-ART.json', {'task_schema_version': 1, 'task_id': 'WF-ART', 'title': 'Paint the quay in D:\\Work\\Harbor', 'claimed_by': 'codex', 'claimed_utc': ago(60), 'heartbeat_utc': ago(50), 'ttl_minutes': 120})
    put('tasks/pending/WF-SEA.json', {'task_schema_version': 1, 'task_id': 'WF-SEA', 'title': 'Waves', 'depends_on': ['WF-ART']})
    put('handoffs/handoff_1.json', {'id': 'handoff_1', 'status': 'requested', 'requester': 'claude', 'current_owner': 'codex', 'files': ['Assets/Art'], 'requested_utc': ago(45)})
    entries = [{'id': f'ev_{i}', 'ts_utc': ago(60 - i), 'owner': 'codex', 'task_id': 'WF-ART', 'kind': 'note', 'summary': f'Größe {i}', 'data': {'b': i, 'a': [1.5, None]}} for i in range(3)]
    put('evidence/ledger.ndjson', chain(entries))
    before = state_of(hermes)

    r = c.tool('work_board', requestId='bd-7', projectId=PROJECT)
    d = r['data']
    check('work_board: the project, its last sign of life and a ledger checked by its hashes',
          r.get('status') == 'ok' and d['projects'][0]['hermesProof'] is True and d['projects'][0]['ledger'] == 'whole' and d['projects'][0].get('lastSignOfLife'), r)
    check('work_board: agents with their task and what they wait for',
          {(a['agent'], a['status'], a.get('taskId'), a.get('waitsFor')) for a in d['agents']} == {('codex', 'working', 'WF-ART', None), ('claude', 'waiting', 'WF-ART', 'WF-ART')}, d['agents'])
    check('work_board: tasks with what blocks them', {(t['taskId'], t['state'], t.get('owner'), tuple(t.get('blockedBy', []))) for t in d['tasks']} == {('WF-ART', 'claimed', 'codex', ()), ('WF-SEA', 'pending', None, ('WF-ART',))}, d['tasks'])
    check('work_board: locks with owner and end', {(x['file'], x['owner'], x['hasRunOut']) for x in d['locks']} == {('Assets/Art', 'codex', False), ('docs/notes.md', 'claude', True)}, d['locks'])
    found = {f['kind']: f for f in d['findings']}
    check('work_board: findings, the severe ones first, with a next step and a ready message',
          set(found) == {'silent_agent', 'lock_ran_out', 'no_answer'} and d['findings'][0]['severity'] == 'high' and found['silent_agent']['agent'] == 'codex'
          and all(f['nextStep'] and f['message'].startswith('HermesProof: ') for f in d['findings']), d['findings'])
    text = json.dumps(r)
    check('work_board holds no secret and no path of this PC', 'abcdef0123' not in text and 'D:\\\\Work' not in text and 'wfs-mcp' not in text and '[path]' in text, text)

    def may(path, agent=None):
        return c.tool('work_board', requestId='bd-8', projectId=PROJECT, relativePath=path, **({'agent': agent} if agent else {}))['data']['file']

    check('work_board: the owner of the lock may edit, nobody else', may('Assets/Art/quay.png', 'codex')['mayEdit'] is True and may('Assets/Art/quay.png', 'claude')['mayEdit'] is False
          and 'codex' in may('Assets\\Art\\quay.png')['reason'] and may('README.md', 'codex')['mayEdit'] is False)
    check('work_board: a path out of the project is refused', 'plain place' in may('Assets/Art/../../README.md', 'codex')['reason'])

    same = c.tool('work_board', requestId='bd-9', projectId=PROJECT, since=r.get('deltaToken'))
    check('work_board: nothing listed when nothing changed', same.get('reasonCode') == 'unchanged' and same['data']['agents'] == same['data']['findings'] == [], same)
    page = c.tool('work_board', requestId='bd-10', projectId=PROJECT, limit=1)
    agents, cursor = [a['agent'] for a in page['data']['agents']], page.get('nextCursor')
    while cursor:
        page = c.tool('work_board', requestId='bd-11', projectId=PROJECT, limit=1, cursor=cursor)
        agents, cursor = agents + [a['agent'] for a in page['data']['agents']], page.get('nextCursor')
    check('work_board: small pages hold every agent once', sorted(agents) == ['claude', 'codex'], agents)
    check('work_board writes nothing into HermesProof\'s folder', state_of(hermes) == before)

    put('evidence/ledger.ndjson', chain(entries).replace('ev_1"', 'ev_x"', 1))
    put('tasks/pending/WF-HALF.json', '{"task_id": "WF-HALF", "tit')
    r = c.tool('work_board', requestId='bd-12', projectId=PROJECT)
    check('work_board: a changed ledger entry is the first finding', r['data']['projects'][0]['ledger'] == 'broken' and r['data']['findings'][0]['kind'] == 'ledger_broken', r)
    check('work_board: a damaged file is told and the rest still read', r.get('status') == 'partial' and any('WF-HALF.json' in w for w in r.get('warnings', [])) and len(r['data']['tasks']) == 2, r)
    pin([], 80)
