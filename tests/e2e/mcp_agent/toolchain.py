"""Agent contract WF-39, WF-42 to WF-45, WF-47 to WF-49 over real stdio: toolchain_check and gate_summary on a small
Unity project in a temporary folder. Nothing found on PATH is run and the project stays as it was."""
import hashlib
import json
import os
import time
import _winapi

TOOLS = ['toolchain_check', 'gate_summary']
GATES = ['input', 'controls', 'camera', 'geometry', 'collision', 'physics', 'loop']
CLASSES = ['Input', 'Controls', 'Camera', 'Geometry', 'Collision', 'Physics', 'GameLoop']


def _write(root, rel, text, age_hours):
    path = os.path.join(root, *rel.split('/'))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8') as fh:
        fh.write(text)
    stamp = time.time() - age_hours * 3600
    os.utime(path, (stamp, stamp))


def _results(root, classes, age_hours):
    cases = ''.join(f'<test-case fullname="{c}Tests.Works" classname="{c}Tests" result="Passed"/>' for c in classes)
    _write(root, 'TestResults/results.xml', f'<test-run id="2"><test-suite name="Game">{cases}</test-suite></test-run>', age_hours)


def _snapshot(root):
    return {os.path.join(d, f): (os.stat(os.path.join(d, f)).st_size, os.stat(os.path.join(d, f)).st_mtime_ns) for d, _, files in os.walk(root) for f in files}


def _finish(c, r, tool):
    """The result; on a busy PC the call may answer queued first, and asking again gives it when it is done."""
    end = time.time() + 60
    while r.get('status') == 'queued' and time.time() < end:
        time.sleep(1)
        r = c.tool(tool, requestId='tool-again', projectId='prj-toolsmoke')
    return r


def run(c, env, check, folder):
    for tool in TOOLS:
        check(f'{tool}: an unknown project is a typed error', c.tool(tool, requestId='tool-1', projectId='prj-none').get('reasonCode') == 'unknown_project')
        check(f'{tool}: a bad request id is refused', c.tool(tool, requestId='two words', projectId='prj-none').get('reasonCode') == 'invalid_request_id')

    root = os.path.join(folder, 'Harbor')
    library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
    drive = os.path.splitdrive(os.path.abspath(root))[0].upper() + '\\'
    cursor, here = None, {}
    while True:
        page = c.tool('volume_list', requestId='tool-2', scope='connected', **({'cursor': cursor} if cursor else {}))
        here = next((v for v in page['data']['volumes'] if v.get('root') == drive), here)
        cursor = page.get('nextCursor')
        if not cursor:
            break
    if here.get('match') != 'unique':
        print('SKIP  toolchain on a pinned project: this drive reports no unique identity', flush=True)
        return

    _write(root, 'ProjectSettings/ProjectVersion.txt', 'm_EditorVersion: 1999.1.1f1\n', 5)
    _write(root, 'Assets/Scripts/PlayerController.cs', 'public class PlayerController { }', 5)
    for name in CLASSES:
        _write(root, f'Assets/Tests/{name}Tests.cs', f'public class {name}Tests {{ {"PlayerController p;" if name == "Controls" else ""} }}', 5)
    _write(root, '.nvmrc', '1.2.3\n', 5)
    _write(root, 'global.json', '{ "sdk": { "version": "1.0.100", "rollForward": "disable" } }', 5)
    _results(root, [n for n in CLASSES if n != 'Collision'], 3)
    marker = hashlib.sha256('\n'.join(['Unity', '', '', '', '']).encode()).hexdigest()[:20]

    def save(projects, ahead):
        os.makedirs(os.path.dirname(library), exist_ok=True)
        with open(library, 'w', encoding='utf-8') as fh:
            json.dump({'version': 1, 'generation': 5, 'projects': projects, 'volumes': []}, fh)
        os.utime(library, (time.time() + ahead,) * 2)

    save([{'id': 'prj-toolsmoke', 'name': 'Harbor', 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(root)[3:], 'engine': 'Unity', 'marker': marker}], 60)
    before = _snapshot(root)

    r = _finish(c, c.tool('toolchain_check', requestId='tool-3', projectId='prj-toolsmoke'), 'toolchain_check')
    data = r.get('data', {})
    check('toolchain_check answers in the contract envelope', r.get('schemaVersion') == 1 and r.get('status') in ('ok', 'partial') and {'resolvedTools', 'conflicts', 'missing'} <= set(data), r)
    wrong = {x['tool']: x for x in data.get('conflicts', []) + data.get('missing', [])}
    check('toolchain_check: Node and .NET that are not what the project pins come with a suggestion',
          {'node', 'dotnet'} <= set(wrong) and all(w.get('suggestion') for w in wrong.values()), wrong)
    check('toolchain_check: a conflict names the path that resolves', all(w.get('path') for w in data.get('conflicts', [])), data.get('conflicts'))
    export = (data.get('exports') or [{}])[0]
    check('toolchain_check: an editor that is not installed stops the export', export.get('state') == 'stop' and export['checks'][0]['state'] == 'stop', export)
    same = _finish(c, c.tool('toolchain_check', requestId='tool-4', projectId='prj-toolsmoke', since=r.get('deltaToken', '')), 'toolchain_check')
    check('toolchain_check: nothing is repeated when nothing changed', same.get('reasonCode') == 'unchanged' and same['data']['resolvedTools'] == [], same)

    r = _finish(c, c.tool('gate_summary', requestId='tool-5', projectId='prj-toolsmoke'), 'gate_summary')
    data = r.get('data', {})
    gates = {g['id']: g for g in data.get('gates', [])}
    check('gate_summary lists every gate', list(gates) == GATES and {'stale', 'replayRefs', 'pendingFeedback'} <= set(data), r)
    check('gate_summary: a missing collision test holds the looks and nothing else',
          data.get('decision') == 'hold_art' and data.get('blockedWork') == ['visual_polish'] and gates['collision']['passed'] is False and gates['physics']['passed'] is True, data)

    _results(root, CLASSES, 2)
    r = _finish(c, c.tool('gate_summary', requestId='tool-6', projectId='prj-toolsmoke'), 'gate_summary')
    check('gate_summary: all gates passed is still no approval', r['data'].get('decision') == 'provisional_continue' and all(g['review'] == 'pending' for g in r['data']['gates']), r)
    _write(root, 'Assets/Scripts/PlayerController.cs', 'public class PlayerController { int speed; }', 1)
    r = _finish(c, c.tool('gate_summary', requestId='tool-7', projectId='prj-toolsmoke'), 'gate_summary')
    check('gate_summary: a changed controller makes only its own gate stale',
          [s['id'] for s in r['data']['stale']] == ['gate:controls'] and r['data']['stale'][0]['changed'] == ['Assets/Scripts/PlayerController.cs'], r['data'].get('stale'))

    after = _snapshot(root)
    changed = [p for p in set(before) | set(after) if before.get(p) != after.get(p) and not p.endswith(('results.xml', 'PlayerController.cs'))]
    check('the project was only read', not changed, changed)
    agent = env.get('WINHANCE_FS_AGENT_DATA', '')
    # The evidence checks put receipts of their own there.
    receipts = [f for folder, _, files in os.walk(os.path.join(agent, 'evidence')) if 'prj-toolsmoke' in folder for f in files] if agent else []
    check('the server writes no receipts and no feedback', not receipts and not os.path.isdir(os.path.join(agent, 'feedback')), receipts)

    shared, link = os.path.join(folder, 'Shared'), os.path.join(root, 'Assets', 'Shared')
    os.makedirs(shared, exist_ok=True)
    _winapi.CreateJunction(shared, link)
    try:
        r = _finish(c, c.tool('gate_summary', requestId='tool-link', projectId='prj-toolsmoke'), 'gate_summary')
        check('gate_summary: a linked folder is named and makes the reply partial',
              r.get('status') == 'partial' and any('Assets/Shared' in n for n in r['data'].get('notes') or []), r)
    finally:
        os.rmdir(link)  # the junction itself, not what it leads to

    save([{'id': 'prj-toolsmoke', 'name': 'Harbor', 'volumeId': 'vol-' + 'b' * 20, 'relativePath': 'Harbor', 'engine': 'Unity', 'marker': marker}], 120)
    r = c.tool('gate_summary', requestId='tool-8', projectId='prj-toolsmoke')
    check('gate_summary: a project whose drive is away gets no gates', r.get('status') == 'offline' and 'gates' not in r['data'], r)
    save([], 180)
