"""Pass 2, attack on what an assistant can reach: names that hide what a path is, arguments nobody expects, and files other
programs of the user can write. Nothing outside the area's own folder is ever changed, whatever the server answers."""
import json
import os
import subprocess
import uuid

TOOLS = []
ODD = ['a' * 40_000, 'x\x00y', '\u202egnp.exe', '(((((', '<!DOCTYPE a [<!ENTITY b SYSTEM "file:///c:/windows/win.ini">]>']


def _names(c, env, check, folder):
    windows = os.environ.get('SystemRoot', r'C:\Windows')
    link, mine = os.path.join(folder, 'link'), os.path.join(folder, 'mine.txt')
    with open(mine, 'w', encoding='utf-8') as fh:
        fh.write('x')
    subprocess.run(['cmd', '/c', 'mklink', '/J', link, windows], capture_output=True, check=True)
    queue = env['WINHANCE_FS_PROPOSALS']
    before = set(os.listdir(queue)) if os.path.isdir(queue) else set()
    try:
        hidden = ['\\\\.\\' + windows + '\\notepad.exe', '//./' + windows.replace('\\', '/') + '/notepad.exe', os.path.join(link, 'notepad.exe')]
        r = c.tool('propose_renames', paths=hidden, newNames=['a.exe', 'b.exe', 'c.exe'], reason='x')
        check('propose_renames knows Windows under a device name and behind a junction', 'proposalId' not in r and 'Nothing to propose' in r.get('error', ''), r)
        r = c.tool('propose_recycle', paths=hidden, reason='x')
        check('propose_recycle knows it too', 'proposalId' not in r, r)
        for place in ('\\\\.\\' + windows, link):
            r = c.tool('propose_moves', paths=[mine], destinationFolder=place, reason='x')
            check(f'propose_moves puts nothing into Windows ({"device name" if place[0] == chr(92) else "junction"})', 'proposalId' not in r, r)
    finally:
        os.rmdir(link)
    check('nothing of that was written to the queue', (set(os.listdir(queue)) if os.path.isdir(queue) else set()) == before)


def _arguments(c, check):
    """Every text argument of every tool, with texts nobody expects: each is answered, and no answer shows the inside of the program."""
    bad = []
    for tool in c.request('tools/list')['result']['tools']:
        schema = tool['inputSchema']
        if tool['name'] == 'build_search_index':
            continue
        given = {n: 'a-1' if n == 'requestId' else p.get('enum', ['x'])[0] if p.get('type') != 'array' else ['x'] for n, p in schema.get('properties', {}).items() if n in schema.get('required', [])}
        for name, prop in schema.get('properties', {}).items():
            if 'string' not in (prop.get('type') if isinstance(prop.get('type'), list) else [prop.get('type')]):
                continue
            for text in ODD:
                r = c.request('tools/call', {'name': tool['name'], 'arguments': {**given, name: text}})
                said = json.dumps(r)
                if ('result' not in r and 'error' not in r) or 'Exception' in said or '\\n   at ' in said:
                    bad.append((tool['name'], name, text[:20], said[:200]))
    check('every tool answers arguments nobody expects', not bad, bad[:3])


def _files(c, env, check, folder):
    """A drive library with a hole in it, and a plan nobody can show, as another program may leave them."""
    library, data = os.path.join(folder, 'drives'), os.path.join(folder, 'agent')
    os.makedirs(library)
    os.makedirs(os.path.join(data, 'plans'))
    with open(os.path.join(library, 'library.json'), 'w', encoding='utf-8') as fh:
        json.dump({'version': 1, 'generation': 1, 'volumes': [None], 'projects': [{}]}, fh)
    plan = 'plan-' + uuid.uuid4().hex
    with open(os.path.join(data, 'plans', plan + '.json'), 'w', encoding='utf-8') as fh:
        json.dump({'plan': {'id': plan, 'operation': 'eject', 'steps': [None]}, 'digest': 'x'}, fh)
    server = type(c)({**env, 'WINHANCE_FS_DRIVES': library, 'WINHANCE_FS_AGENT_DATA': data})
    try:
        server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'attack', 'version': '1'}})
        server.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
        r = server.tool('volume_list', requestId='att-1', scope='connected')
        check('a damaged drive library does not take the drives away', r.get('status') == 'ok' and r['data']['volumes'], r)
        r = server.tool('propose_repair', requestId='att-2', planId=plan, operation='eject')
        check('a plan with a hole is not a plan', r.get('reasonCode') == 'plan_unavailable', r)
        r = server.tool('propose_repair', requestId='att-3', planId=plan, operation='connect_client')
        check('an assistant cannot ask for a connection', 'proposalId' not in json.dumps(r), r)
    finally:
        server.p.stdin.close()
        server.p.wait(timeout=10)


def run(c, env, check, folder):
    os.makedirs(folder)
    _names(c, env, check, folder)
    _arguments(c, check)
    _files(c, env, check, folder)
