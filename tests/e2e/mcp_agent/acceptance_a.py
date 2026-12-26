"""Acceptance of the drive and brief features as an assistant sees them (agent contract WF-01, WF-03, WF-04, WF-08 to WF-10,
WF-34): what the server tells without a main index, a brief that stays small and walks no folder, a drive in trouble told
the same by every tool, and short names wherever a place is asked for. Reads this PC's drives; writes only into the
temporary folders."""
import __main__
import ctypes
import datetime
import hashlib
import json
import os
import time

TOOLS = []
PROJECT = 'prj-acceptance'


def write(path, value):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8') as fh:
        fh.write(value if isinstance(value, str) else json.dumps(value, ensure_ascii=False))


def sha(text):
    return hashlib.sha256(text.encode()).hexdigest()


class IoCounters(ctypes.Structure):
    _fields_ = [(n, ctypes.c_ulonglong) for n in ('read_ops', 'write_ops', 'other_ops', 'read', 'written', 'other')]


def file_calls(process):
    """How many file operations a process made so far, as Windows counts them."""
    counters = IoCounters()
    if not ctypes.windll.kernel32.GetProcessIoCounters(ctypes.c_void_p(int(process._handle)), ctypes.byref(counters)):
        raise OSError('Windows does not count for the server')
    return counters.read_ops + counters.other_ops


def another(c, env):
    other = type(c)(env)
    other.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'acceptance', 'version': '1'}})
    other.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
    return other


def discovery(c, env, check, folder):
    """WF-10, WF-03: no main index, one drive catalogued earlier, one drive of the library away."""
    check('acceptance: there is no main index yet', not os.path.exists(env['WINHANCE_FS_INDEX']))
    catalogs, stick = env['WINHANCE_FS_CATALOGS'], os.path.join(folder, 'stick')
    write(os.path.join(stick, 'harbour-map.txt'), 'x')
    __main__.catalog_call('nexus_catalog_build', {'root': stick, 'folder': catalogs, 'serial': 'ACCE-9A7E', 'label': 'Old stick'})
    library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
    write(library, {'version': 1, 'generation': 9, 'projects': [], 'volumes': [
        {'id': 'vol-' + 'c' * 20, 'generation': 4, 'match': 'Unique', 'nickname': 'Blue case', 'label': 'Media', 'model': 'Generic USB Bridge', 'serial': '1A2B-3C4D',
         'fileSystem': 'NTFS', 'totalBytes': 10 ** 12, 'lastRoot': 'X:\\', 'pastRoots': 'X:', 'lastSeenUtc': '2026-12-01T00:00:00Z', 'isExternal': True}]})
    os.utime(library, (time.time() + 40,) * 2)
    r = c.tool('volume_list', requestId='acc-1', scope='offline')
    d = r['data']
    stick_row = next((v for v in d['volumes'] if v['aliases'] == ['Old stick']), {})
    check('WF-10: without a main index the catalogued drives are listed with their coverage and age',
          stick_row.get('match') == 'unconfirmed' and stick_row.get('catalogFiles') == 1 and stick_row.get('catalogAgeSeconds', -1) >= 0, r)
    blue = next((v for v in d['volumes'] if v['aliases'] == ['Blue case']), {})
    check('WF-03: a drive that is away keeps its device, role, name, size and last place',
          (blue.get('status'), blue.get('device'), blue.get('role'), blue.get('lastRoot'), blue.get('lastFour')) == ('offline', 'Generic USB Bridge', 'external', 'X:\\', '3C4D')
          and blue.get('root') is None and '1A2B-3C4D' not in json.dumps(r) and 'ACCE-9A7E' not in json.dumps(r), blue)
    agent = {t['name'] for t in c.request('tools/list')['result']['tools']} - {'search_files', 'largest_files', 'search_index_status', 'build_search_index', 'find_duplicates', 'hidden_streams',
             'check_file_contents', 'previous_versions', 'recycle_bin', 'folder_sizes', 'deleted_files', 'recent_changes', 'search_file_contents', 'memory_status', 'file_kinds', 'largest_of_kind',
             'photos_by_year', 'propose_moves', 'propose_renames', 'propose_recycle', 'proposal_status'}
    check('WF-10: the tools are named with their versions', set(d['capabilities']) == {n + '@1' for n in agent} and 'disabled' not in d, d['capabilities'])
    check('WF-10: the missing index is named with what lacks for it', [m['service'] for m in d.get('missing', [])] == ['search_index'] and 'catalogued' in d['missing'][0]['means'], d.get('missing'))
    p = d.get('permissions', {})
    check('WF-10: what the server may do is said', p.get('changesFiles') is False and p.get('administrator') in (True, False) and set(p.get('proposes', [])) == {'propose_moves', 'propose_renames', 'propose_recycle', 'propose_repair'}, p)
    found = c.tool('search_files', query='harbour-map')
    check('WF-10: and the search finds a file of the catalogued drive', [os.path.basename(f['path']) for f in found.get('results', [])] == ['harbour-map.txt'], found)
    r = c.tool('usb_diagnose', requestId='acc-2', volumeId=stick_row.get('volumeId', ''))
    check('usb_diagnose: an id volume_list gave is not called unknown', r.get('status') == 'offline' and r.get('reasonCode') == 'offline', r)

    off = another(c, dict(env, WINHANCE_FS_AGENT_OFF='usb_diagnose,propose_repair'))
    try:
        d = off.tool('volume_list', requestId='acc-3', scope='connected')['data']
        check('WF-10: what was turned off on this PC is named and gone', d.get('disabled') == ['propose_repair', 'usb_diagnose'] and set(d['capabilities']) == {n + '@1' for n in agent - {'usb_diagnose', 'propose_repair'}}
              and 'propose_repair' not in d['permissions']['proposes'] and 'usb_diagnose' not in {t['name'] for t in off.request('tools/list')['result']['tools']}, d)
    finally:
        off.p.stdin.close()
        off.p.wait(timeout=20)
    __main__.catalog_call('nexus_catalog_forget', {'folder': catalogs, 'serial': 'ACCE-9A7E'})


def run(c, env, check, folder):
    discovery(c, env, check, folder)
    data = env['WINHANCE_FS_AGENT_DATA']
    here = next((v for v in c.tool('volume_list', requestId='acc-10', scope='connected', limit=100)['data']['volumes']
                 if v.get('root', '').lower() == os.path.splitdrive(os.path.abspath(folder))[0].lower() + '\\'), {})
    check('WF-03: the drive Windows runs from is called that', c.tool('volume_list', requestId='acc-11', scope='connected', limit=100)['data']['volumes'][0].get('role') in ('windows', 'internal', 'external')
          and (here.get('root', '')[:2].upper() != os.environ['SystemDrive'].upper() or here.get('role') == 'windows'), here)
    if here.get('match') != 'unique':
        print('SKIP  the brief of a real project: this PC\'s temporary drive reports no unique identity', flush=True)
        return
    library = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
    stamp = [time.time() + 50]

    def pin(at, name, engine='Folder', line=''):
        marker = sha('\n'.join([engine, '', '', line, '']))[:20]
        write(library, {'version': 1, 'generation': 10, 'volumes': [], 'projects': [{'id': PROJECT, 'name': name, 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(at)[3:], 'engine': engine, 'marker': marker}]})
        stamp[0] += 5
        os.utime(library, (stamp[0],) * 2)

    def brief(rid, **args):
        return c.tool('project_brief', requestId=rid, projectId=PROJECT, **{'detail': 'summary', **args})

    def receipt(name, check_id, outcome, at):
        write(os.path.join(data, 'evidence', PROJECT, name + '.json'), {'id': name, 'projectId': PROJECT, 'checkId': check_id, 'outcome': outcome, 'startedUtc': at, 'endedUtc': at,
              'summary': 'done', 'inputs': [{'name': 'file:ground.gd', 'fingerprint': sha('friction = 1')}]})

    # WF-04: one call, in 2048 bytes, and as few file operations in a tree of folders as in an empty one.
    game = os.path.join(folder, 'Harbor')
    line = 'config/name="Harbor"'
    write(os.path.join(game, 'project.godot'), line + '\n')
    write(os.path.join(game, 'ground.gd'), 'friction = 1')
    write(os.path.join(game, 'package.json'), '{}')
    pin(game, 'Harbor', 'Godot', line)
    receipt('rcp-1', 'gate:physics', 'Passed', '2026-12-26T12:00:00Z')
    first = brief('acc-20')
    d = first['data']
    check('WF-04: the brief has the place, engine, checks and next step', first['status'] == 'ok' and d['path'].lower() == game.lower() and d['engine'] == 'Godot' and d['evidenceRefs'] == ['rcp-1']
          and [(k['check'], k['outcome']) for k in d['checks']] == [('gate:physics', 'passed')] and d['blockers'] == [] and d['nextAction'], first)

    def calls():
        brief('acc-21', since=first['deltaToken'])
        start = file_calls(c.p)
        for _ in range(5):
            again = brief('acc-22', detail='delta', since=first['deltaToken'])
        return file_calls(c.p) - start, again

    few, _ = calls()
    for i in range(300):
        write(os.path.join(game, 'levels', f'l{i}', 'a', 'level.tscn'), 'x')
    many, again = calls()
    check('WF-04: an unchanged brief walks no folder of the project', again['data']['changed'] == [] and many <= few + 1000, (few, many))  # one walk of the 600 folders is more than that
    write(os.path.join(game, 'package.json'), '{"dependencies": {"a": "1"}}')
    receipt('rcp-2', 'gate:collision', 'Failed', '2026-12-26T13:00:00Z')
    r = brief('acc-23', detail='delta', since=first['deltaToken'])
    check('WF-04: a changed dependency and a new result are named', r['data']['changed'] == ['dependency files', 'recorded checks'] and r['data']['checks'][0] == {'check': 'gate:collision', 'outcome': 'failed', 'at': '2026-12-26T13:00:00Z'}
          and r['data']['evidenceRefs'] == ['rcp-1'] and 'gate:collision failed' in r['data']['nextAction'], r)
    r = brief('acc-24', detail='delta', since='nonsense')
    check('WF-04: "nothing changed" is never said without knowing', any('not known' in w for w in r['warnings']), r)
    long = os.path.join(folder, '\u6e2f' * 100, '\u6e2f' * 40)
    os.makedirs(long)
    pin(long, '\u6e2f' * 200)
    for i in range(5):
        receipt(f'rcp-long{i}', 'gate:' + 'n' * 80 + str(i), 'Passed', '2026-12-26T12:00:00Z')
    text = c.request('tools/call', {'name': 'project_brief', 'arguments': {'requestId': 'r' * 96, 'projectId': PROJECT, 'detail': 'delta', 'since': '-'.join(['0'] * 8)}})['result']['content'][0]['text']
    r = json.loads(text)
    check('WF-04: the brief stays within 2048 bytes with the longest names', len(text.encode()) <= 2048 and r['status'] == 'ok' and r['data'].get('path', '').lower() == long.lower(), (len(text.encode()), r))

    # WF-34: a short name in place of a rootRef.
    pin(game, 'Harbor', 'Godot', line)
    aliases = os.path.join(data, 'drivecare', 'aliases.json')
    write(aliases, [{'name': 'games', 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(folder)[3:]}])
    r = c.tool('access_diagnose', requestId='acc-30', targetRef='@games/Harbor/ground.gd', operation='read')
    check('WF-34: access_diagnose takes a short name', r['status'] == 'ok' and r['data']['path'].lower() == os.path.join(game, 'ground.gd').lower(), r)
    for tool, args in (('project_inventory', {'rootRef': '@games/Harbor'}), ('storage_plan', {'rootRef': '@games/Harbor', 'goal': 'inspect'})):
        r = c.tool(tool, requestId='acc-31', **args)
        check(f'WF-34: {tool} takes a short name', r['status'] == 'queued' and r['snapshot'].get('volumeId') == here['volumeId'], r)
        until = time.time() + 60
        while time.time() < until and c.tool('job_status', requestId='acc-32', jobId=r['data']['jobId'])['data']['state'] in ('queued', 'running'):
            time.sleep(0.2)
    r = c.tool('project_inventory', requestId='acc-33', rootRef='@nothing/Harbor')
    check('WF-34: a name nobody gave is refused', r.get('reasonCode') == 'unknown_root', r)
    os.remove(aliases)

    # WF-09: the drive had errors before it was plugged in last. Every tool says so, and none reads the project.
    health = os.path.join(data, 'drivecare', 'health.json')
    kept = open(health, encoding='utf-8').read() if os.path.exists(health) else None
    ago = lambda minutes: (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(minutes=minutes)).strftime('%Y-%m-%dT%H:%M:%SZ')
    if here['volumeId'] in {h['volumeId'] for h in c.tool('volume_list', requestId='acc-40', scope='connected', limit=100)['data']['health'] if h['ioState'] in ('healthy', 'watch')}:
        ready = brief('acc-41')
        write(health, {here['volumeId']: {'clearedUtc': '0001-01-01T00:00:00Z', 'connections': [{'device': '\\Device\\Harddisk9\\DR99', 'arrivedUtc': ago(600), 'signs': [{'timeUtc': ago(30 + i), 'signal': 'Error'} for i in range(3)]}]}})
        time.sleep(5.5)  # the server looks again after five seconds
        states = {h['volumeId']: h['ioState'] for h in c.tool('volume_list', requestId='acc-42', scope='connected', limit=100)['data']['health']}
        check('WF-09: errors of its last connection stop the drive, and only that one', states.pop(here['volumeId']) == 'stop' and 'stop' not in states.values(), states)
        r = brief('acc-43', detail='delta', since=ready['deltaToken'])
        check('WF-09: the brief of a project on it gives no path and no "work here"', r['status'] == 'blocked' and r['reasonCode'] == 'pause_io' and 'path' not in r['data'] and 'errors' in r['data']['blockers'][0]
              and 'Do not' in r['data']['nextAction'] and r['data']['changed'] == ['drive health'], r)
        r = c.tool('evidence_lookup', requestId='acc-44', projectId=PROJECT, checkId='gate.physics')
        check('WF-09: evidence_lookup answers with a typed error', r.get('status') == 'blocked' and r.get('reasonCode') == 'io_error' and 'left alone' in r['data']['message'], r)
        r = c.tool('access_diagnose', requestId='acc-45', targetRef=PROJECT, operation='write')
        check('WF-09: access_diagnose does not say "try again"', r['data']['cause'] == 'damaged_storage' and 'retry' not in r['data']['options'], r)
        write(os.path.join(data, 'release', PROJECT + '.json'), {'projectId': PROJECT, 'version': '1.0.0'})
        r = c.tool('agent_handoff', requestId='acc-46', projectId=PROJECT)
        check('WF-09: the handoff of a release still answers, and calls nothing ready', r.get('status') == 'ok' and r['data']['release']['ready'] is False, r)
        os.remove(os.path.join(data, 'release', PROJECT + '.json'))
        os.remove(health)
        if kept is not None:
            write(health, kept)
        time.sleep(5.5)
    else:
        print('SKIP  a drive in trouble: this PC\'s temporary drive is not healthy', flush=True)

    write(library, {'version': 1, 'generation': 11, 'volumes': [], 'projects': []})
    os.utime(library, (stamp[0] + 5,) * 2)
