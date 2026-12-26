"""Acceptance of evidence, shared jobs, pages, the HermesProof bridge, tools, exports and performance (WF-05 to WF-07,
WF-28, WF-29, WF-39, WF-41, WF-47, WF-48) as assistants see them: real server processes that share one data folder, on
small projects in a temporary folder. The servers of these checks have a drive library and data folder of their own."""
import hashlib
import json
import os
import shutil
import sys
import time

TOOLS = ['evidence_lookup', 'job_status', 'agent_handoff', 'project_inventory', 'toolchain_check', 'gate_summary']


def write(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as fh:
        fh.write(data if isinstance(data, bytes) else data.encode())


def marker(engine, name=''):
    return hashlib.sha256('\n'.join([engine, '', '', name, '']).encode()).hexdigest()[:20]


def finish(c, r, tool, **args):
    """The answer; on a busy PC a call may answer queued first, and asking again gives it when it is done."""
    end = time.time() + 60
    while r.get('status') == 'queued' and time.time() < end:
        time.sleep(0.5)
        r = c.tool(tool, requestId='b-again', **args)
    return r


def result_of(c, job):
    end = time.time() + 90
    r = {}
    while time.time() < end:
        r = c.tool('job_status', requestId='b-job', jobId=job, limit=100)
        if r['data'].get('state') not in ('queued', 'running'):
            break
        time.sleep(0.2)
    return r['data'].get('result') or r


def run(c, env, check, folder):
    env = dict(env, WINHANCE_FS_DRIVES=os.path.join(folder, 'drives'), WINHANCE_FS_AGENT_DATA=os.path.join(folder, 'agent'))
    data = env['WINHANCE_FS_AGENT_DATA']
    open_servers = []

    def server(**more):
        """An MCP client with a server process of its own."""
        s = type(c)(dict(env, **more))
        s.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': f'client {len(open_servers)}', 'version': '1'}})
        s.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
        open_servers.append(s)
        return s

    try:
        first = server()
        drive = os.path.splitdrive(os.path.abspath(folder))[0] + '\\'
        volumes = first.tool('volume_list', requestId='b-1', scope='connected', limit=100)['data']['volumes']
        here = next((v for v in volumes if v.get('root', '').lower() == drive.lower()), {})
        if here.get('match') != 'unique':
            print('SKIP  acceptance of evidence and jobs: this PC\'s temporary drive reports no unique identity', flush=True)
            return
        projects = []

        def pin(name, engine, mark):
            projects.append({'id': 'prj-' + name, 'name': name, 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(os.path.join(folder, name))[3:], 'engine': engine, 'marker': mark})
            file = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
            write(file, json.dumps({'version': 1, 'generation': 5, 'volumes': [], 'projects': projects}))
            os.utime(file, (time.time() + len(projects),) * 2)

        def receipt(project, name, check_id, outcome, at, inputs=(('commit', 'x'),)):
            write(os.path.join(data, 'evidence', 'prj-' + project, name + '.json'), json.dumps({
                'id': name, 'projectId': 'prj-' + project, 'checkId': check_id, 'outcome': outcome, 'startedUtc': at, 'endedUtc': at, 'summary': '', 'numbers': {}, 'localRefs': [],
                'inputs': [{'name': n, 'fingerprint': f} for n, f in inputs]}))

        # ---- WF-06, WF-07, WF-41: two assistants ask for one inventory. One worker, held to the limit, and both read all of it.
        work = os.path.join(folder, 'work')
        big = os.urandom(3 << 20)
        for name in ('Harbor', 'Harbor copy'):
            write(os.path.join(work, name, 'project.godot'), 'config_version=5\n[application]\nconfig/name="Harbor"\n')
            write(os.path.join(work, name, 'hull.blend'), big)
        write(os.path.join(data, 'budget', 'limits.json'), json.dumps({'external': 2, 'internal': 2, 'pauseForBuilds': False}))
        second = server()
        ref = here['volumeId'] + ':' + os.path.abspath(work)[3:].replace('\\', '/')
        started = time.time()
        a = first.tool('project_inventory', requestId='b-2', rootRef=ref, limit=1)
        b = second.tool('project_inventory', requestId='b-3', rootRef=ref, limit=1)
        check('two assistants ask for the same inventory: exactly one worker starts',
              a.get('status') == b.get('status') == 'queued' and a['data']['jobId'] == b['data']['jobId'] and a['data']['joined'] is False and b['data']['joined'] is True, [a, b])
        page = result_of(second, b['data']['jobId'])
        check('an inventory keeps to the reading limit', time.time() - started > 1.5, f'{time.time() - started:.1f} s for 6 MB at 2 MB a second')
        seen, cursor = [v['variantId'] for v in page.get('variants', [])], page.get('nextCursor')
        while cursor and len(seen) < 5:
            page = second.tool('project_inventory', requestId='b-4', rootRef=ref, limit=1, cursor=cursor)
            seen += [v['variantId'] for v in page['data'].get('variants', [])] or [page.get('reasonCode')]
            cursor = page.get('nextCursor')
        check('the assistant that joined pages through all of it with its own server', len(seen) == len(set(seen)) == 2 and all(s.startswith('chk-') for s in seen), seen)
        a = first.tool('project_inventory', requestId='b-5', rootRef=ref, limit=1)
        b = second.tool('project_inventory', requestId='b-6', rootRef=ref, limit=50)
        check('another page size is still the same inventory', a['data'].get('jobId') == b['data'].get('jobId'), [a, b])
        result_of(first, a['data']['jobId'])
        os.remove(os.path.join(data, 'budget', 'limits.json'))

        # ---- WF-07: more replays than fit on a page are counted, and the next page is of the same moment.
        game = os.path.join(folder, 'Harbor')
        write(os.path.join(game, 'project.godot'), 'config_version=5\n[application]\nconfig/name="Harbor"\nconfig/features=PackedStringArray("9.9")\n')
        write(os.path.join(game, 'export_presets.cfg'), '[preset.0]\nname="Browser"\nplatform="Web"\nexport_path="out/index.html"\n[preset.0.options]\n')
        os.makedirs(os.path.join(game, 'out'))
        write(os.path.join(game, '.python-version'), '1.2.3\n')
        for i in range(25):
            write(os.path.join(game, 'replays', f'lap{i:02}.replay.json'), '{ "name": "lap%02d" }' % i)
        pin('Harbor', 'Godot', marker('Godot', 'config/name="Harbor"'))
        r = finish(first, first.tool('gate_summary', requestId='b-7', projectId='prj-Harbor', limit=10), 'gate_summary', projectId='prj-Harbor', limit=10)
        if r.get('reasonCode') == 'changed':
            check('the fixture is recognised as the pinned project', False, r)
            return
        names, cursor = [x['name'] for x in r['data'].get('replayRefs', [])], r.get('nextCursor')
        check('gate_summary says that a list was cut, by what, and how long it is',
              len(names) == 10 and r['data'].get('page', {}).get('totals', {}).get('replayRefs') == 25 and r['data']['page'].get('truncatedBy') == 'limit' and cursor, r)
        write(os.path.join(game, 'replays', 'lap00a.replay.json'), '{ "name": "late" }')
        while cursor and len(names) < 60:
            page = second.tool('gate_summary', requestId='b-8', projectId='prj-Harbor', limit=10, cursor=cursor)
            names += [x['name'] for x in page['data'].get('replayRefs', [])]
            cursor = page.get('nextCursor')
        check('gate_summary: the next pages are of the same moment, whichever server gives them', names == [f'lap{i:02}' for i in range(25)], names)
        check('gate_summary: what is not a cursor is a typed error', first.tool('gate_summary', requestId='b-9', projectId='prj-Harbor', cursor='bm9wZTox').get('reasonCode') == 'invalid_cursor')

        # ---- WF-05: a pass that a later failure of the same check replaced proves nothing.
        receipt('Harbor', 'rcp-old', 'physics', 'Passed', '2026-12-25T10:00:00Z')
        receipt('Harbor', 'rcp-new', 'physics', 'Failed', '2026-12-26T10:00:00Z')
        receipt('Harbor', 'rcp-input', 'input', 'Passed', '2026-12-24T10:00:00Z')
        r = first.tool('project_brief', requestId='b-10', projectId='prj-Harbor', detail='summary')
        check('project_brief refers only to checks whose last result passed', r['data'].get('evidenceRefs') == ['rcp-input'], r)

        # ---- WF-39, WF-47: the tools and the export of a real PC, before anything long runs.
        python = server(PATH=os.path.dirname(sys.executable) + ';' + os.environ.get('SystemRoot', 'C:\\Windows') + '\\System32')
        started = time.time()
        r = finish(python, python.tool('toolchain_check', requestId='b-11', projectId='prj-Harbor'), 'toolchain_check', projectId='prj-Harbor')
        found = next((t for t in r['data'].get('conflicts', []) if t['tool'] == 'python'), {})
        check('toolchain_check: an unexpected Python names the path that resolves and something that can be undone',
              found.get('path', '').lower() == os.path.join(os.path.dirname(sys.executable), 'python.exe').lower() and found.get('wanted') == '1.2.3' and 'stays as it is' in found.get('suggestion', '') + found.get('reason', '')
              or 'Closing the terminal undoes it' in found.get('suggestion', ''), r['data'].get('conflicts'))
        export = (r['data'].get('exports') or [{}])[0]
        check('toolchain_check: a missing export template stops the export at once',
              export.get('state') == 'stop' and [x['id'] for x in export.get('checks', []) if x['state'] == 'stop'] == ['template'] and time.time() - started < 30, export)

        # ---- WF-48: another graphics card or route is never a pass.
        def measured(name, gpu, route, ms, at):
            write(os.path.join(game, 'perf', name + '.perf.json'), json.dumps({'capturedUtc': at, 'machine': {'gpu': gpu}, 'route': route, 'frameTimesMs': [ms] * 200, 'peakMemoryMb': 900, 'stallsMs': [1]}))

        def compared():
            return finish(first, first.tool('gate_summary', requestId='b-12', projectId='prj-Harbor'), 'gate_summary', projectId='prj-Harbor')['data'].get('performance') or {}

        measured('one', 'RTX 4070', 'harbor', 10, '2026-12-20T10:00:00Z')
        measured('two', 'RTX 4070', 'harbor', 10, '2026-12-21T10:00:00Z')
        same = compared()
        measured('two', 'RTX 5090', 'harbor', 5, '2026-12-21T10:00:00Z')
        card = compared()
        measured('two', 'RTX 4070', 'tunnel', 5, '2026-12-21T10:00:00Z')
        route = compared()
        check('gate_summary: runs of one machine and route are compared, others are incomparable, however fast',
              same.get('verdict') == 'pass' and card.get('verdict') == route.get('verdict') == 'incomparable' and card.get('metrics') == route.get('metrics') == [] and card.get('reasons') and route.get('reasons'), [same, card, route])

        # ---- WF-29: without HermesProof everything can be read and nothing edited; with it, its evidence is passed on.
        r = first.tool('agent_handoff', requestId='b-13', projectId='prj-Harbor')
        check('without HermesProof the project can be read and direct edits stay blocked', r.get('status') == 'ok' and r['data']['coordination']['directEdits'] == 'blocked' and 'propose' in r['data']['coordination']['rule'], r)
        tools = {t['name']: t.get('annotations', {}) for t in first.request('tools/list')['result']['tools']}
        changing = sorted(n for n, a in tools.items() if not a.get('readOnlyHint'))
        check('no tool edits a project: assistants propose, index, or leave a job',
              changing == ['build_search_index', 'job_unsubscribe', 'propose_moves', 'propose_recycle', 'propose_renames', 'propose_repair'] and not any(w in n for n in tools for w in ('approve', 'execute', 'run_')), changing)
        write(os.path.join(game, '.hermes3d_orchestrator', 'evidence', 'ledger.ndjson'),
              json.dumps({'id': 'ev_1', 'ts_utc': '2026-12-26T17:14:36Z', 'task_id': 'WF-ART', 'kind': 'note', 'summary': 'log in C:\\Users\\Jo Smith\\x', 'prev_hash': None, 'entry_hash': 'aa11'}) + '\n')
        r = first.tool('agent_handoff', requestId='b-14', projectId='prj-Harbor')
        refs = r['data']['coordination'].get('evidence', [])
        check('agent_handoff passes HermesProof\'s evidence on as references', [(e.get('id'), e.get('taskId'), e.get('entryHash')) for e in refs] == [('ev_1', 'WF-ART', 'aa11')] and 'Jo Smith' not in json.dumps(r), r)

        # ---- WF-05: when the drive must not be read, that is an answer too. (Here its lease cannot be written.)
        blocked = os.path.join(folder, 'agent-blocked')
        write(os.path.join(blocked, 'leases'), 'a file where the leases folder belongs')
        shutil.copytree(os.path.join(data, 'evidence'), os.path.join(blocked, 'evidence'))
        write(os.path.join(blocked, 'evidence', 'prj-Harbor', 'rcp-file.json'), json.dumps({
            'id': 'rcp-file', 'projectId': 'prj-Harbor', 'checkId': 'files', 'outcome': 'Passed', 'startedUtc': '2026-12-26T12:00:00Z', 'endedUtc': '2026-12-26T12:00:00Z', 'summary': '', 'numbers': {}, 'localRefs': [],
            'inputs': [{'name': 'file:project.godot', 'fingerprint': 'a' * 64}]}))
        write(os.path.join(blocked, 'release', 'prj-Harbor.json'), json.dumps({'projectId': 'prj-Harbor', 'version': '1.0.0', 'features': '', 'limitations': '', 'migration': '', 'rollback': ''}))
        stuck = server(WINHANCE_FS_AGENT_DATA=blocked)
        for tool, args in (('evidence_lookup', {'checkId': 'files'}), ('agent_handoff', {})):
            r = stuck.tool(tool, requestId='b-15', projectId='prj-Harbor', **args)
            # A handoff still says what is known; it only may not call anything proven.
            fits = r.get('reasonCode') and r.get('status') not in ('ok', None) if tool == 'evidence_lookup' else \
                'reuse' not in [e.get('decision') for e in r['data']['manifest']['evidence']] and r['data']['release']['ready'] is False
            check(f'{tool}: a drive that cannot be read now is a typed answer', r.get('schemaVersion') == 1 and fits, r)
    finally:
        for s in open_servers:
            s.p.kill()
            s.p.wait(timeout=20)
