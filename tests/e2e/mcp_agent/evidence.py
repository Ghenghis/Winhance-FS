"""Evidence area of the agent contract (WF-05 to WF-07, WF-28, WF-29, WF-40, WF-41, WF-50) over real server processes:
results that hold, one job shared by several servers, its takeover when the server that works on it is killed, bounded
pages and the redacted handoff. Everything is in temporary folders."""
import hashlib
import json
import os
import time

TOOLS = ['evidence_lookup', 'job_status', 'job_unsubscribe', 'agent_handoff']
PROJECT = 'prj-evidence'


def write(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as fh:
        fh.write(data if isinstance(data, bytes) else data.encode())


def sha(data):
    return hashlib.sha256(data if isinstance(data, bytes) else data.encode()).hexdigest()


def another(c, env):
    """A second MCP client: a server process of its own."""
    other = type(c)(env)
    other.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'second', 'version': '1'}})
    other.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
    return other


def library(env, project, stamp):
    file = os.path.join(env['WINHANCE_FS_DRIVES'], 'library.json')
    write(file, json.dumps({'version': 1, 'generation': 5, 'volumes': [], 'projects': [project] if project else []}))
    os.utime(file, (stamp, stamp))


def run(c, env, check, folder):
    check('evidence_lookup: an unknown project is a typed error',
          c.tool('evidence_lookup', requestId='ev-1', projectId='prj-none', checkId='x').get('reasonCode') == 'unknown_project')
    check('job_status: an unknown job is a typed error', c.tool('job_status', requestId='ev-2', jobId='job-none').get('reasonCode') == 'unknown_job')
    check('job ids that are paths are refused', c.tool('job_status', requestId='ev-3', jobId='..\\x').get('reasonCode') == 'invalid_id')
    check('agent_handoff: an unknown project is a typed error', c.tool('agent_handoff', requestId='ev-4', projectId='prj-none').get('reasonCode') == 'unknown_project')

    game = os.path.join(folder, 'Harbor Game')
    write(os.path.join(game, 'README.md'), 'hello')
    write(os.path.join(game, 'Assets', 'Collider.cs'), 'radius = 1')
    drive = os.path.splitdrive(os.path.abspath(game))[0] + '\\'
    volumes = c.tool('volume_list', requestId='ev-5', scope='connected', limit=100)['data']['volumes']
    here = next((v for v in volumes if v.get('root', '').lower() == drive.lower()), {})
    if here.get('match') != 'unique':
        print('SKIP  evidence on a real project: this PC\'s temporary drive reports no unique identity', flush=True)
        return
    marker = sha('\n'.join(['Folder', '', '', '', '']))[:20]
    library(env, {'id': PROJECT, 'name': 'Harbor Game', 'volumeId': here['volumeId'], 'relativePath': os.path.abspath(game)[3:], 'engine': 'Folder', 'marker': marker}, time.time() + 20)
    data = env['WINHANCE_FS_AGENT_DATA']

    def receipt(name, check_id, inputs, outcome='Passed', summary='42 tests', at='2026-12-26T12:00:00Z'):
        write(os.path.join(data, 'evidence', PROJECT, name + '.json'), json.dumps({
            'id': name, 'projectId': PROJECT, 'checkId': check_id, 'outcome': outcome, 'startedUtc': at, 'endedUtc': at, 'summary': summary,
            'numbers': {'passed': 42}, 'localRefs': ['C:\\logs\\run.log'], 'inputs': [{'name': n, 'fingerprint': f} for n, f in inputs]}))

    # WF-05: an unrelated edit keeps a result, a related one ends it.
    receipt('rcp-1', 'gate:collision', [('file:Assets/Collider.cs', sha('radius = 1'))])
    write(os.path.join(game, 'README.md'), 'something else')
    r = c.tool('evidence_lookup', requestId='ev-6', projectId=PROJECT, checkId='gate.collision')
    check('evidence_lookup: an unrelated README edit keeps the result', r.get('status') == 'ok' and r['data'].get('decision') == 'reuse' and r['data'].get('receiptId') == 'rcp-1', r)
    same = c.tool('evidence_lookup', requestId='ev-7', projectId=PROJECT, checkId='gate.collision', since=r.get('deltaToken'))
    check('evidence_lookup: nothing changed since', same.get('reasonCode') == 'unchanged' and same['data'].get('decision') == 'reuse', same)
    write(os.path.join(game, 'Assets', 'Collider.cs'), 'radius = 2')
    r = c.tool('evidence_lookup', requestId='ev-8', projectId=PROJECT, checkId='gate.collision')
    check('evidence_lookup: a collider edit ends it and is named', r['data'].get('decision') == 'rerun_affected' and r['data'].get('invalidatedBy') == ['file:Assets/Collider.cs'], r)
    r = c.tool('evidence_lookup', requestId='ev-9', projectId=PROJECT, checkId='never-ran')
    check('evidence_lookup: a check without a result names the known ones', r['data'].get('decision') == 'rerun_affected' and r['data'].get('knownChecks') == ['gate:collision'], r)

    for i in range(20):
        receipt(f'rcp-replay{i}', f'replay:{i}', [('tool:x', '1')], at='2026-12-26T14:00:00Z')
    r = c.tool('evidence_lookup', requestId='ev-9b', projectId=PROJECT, checkId='gate.collision')
    check('evidence_lookup: a check is found however many newer ones there are', r['data'].get('receiptId') == 'rcp-1' and r['data'].get('invalidatedBy') == ['file:Assets/Collider.cs'], r)
    r = c.tool('evidence_lookup', requestId='ev-9c', projectId=PROJECT, checkId='never-ran')
    check('evidence_lookup: at most 20 known checks are named', len(r['data'].get('knownChecks', [])) == 20, r)
    for i in range(20):
        os.remove(os.path.join(data, 'evidence', PROJECT, f'rcp-replay{i}.json'))

    # WF-07: pages of the same moment, and a cursor that belongs to another request.
    receipt('rcp-2', 'many', [(f'tool:part{i}', '1') for i in range(120)])
    r = c.tool('evidence_lookup', requestId='ev-10', projectId=PROJECT, checkId='many', limit=50)
    seen, cursor = list(r['data']['inputsMissing']), r.get('nextCursor')
    foreign = c.tool('agent_handoff', requestId='ev-11', projectId=PROJECT, cursor=cursor)
    receipt('rcp-3', 'many', [('tool:other', '1')], at='2026-12-26T13:00:00Z')
    while cursor:
        page = c.tool('evidence_lookup', requestId='ev-12', projectId=PROJECT, checkId='many', limit=50, cursor=cursor)
        seen += page['data']['inputsMissing']
        cursor = page.get('nextCursor')
    check('evidence_lookup: the next pages stay on the snapshot of the first', seen == [f'tool:part{i}' for i in range(120)] and r['data']['page']['totals']['inputsMissing'] == 120, len(seen))
    check('a cursor of another request is a typed error', foreign.get('reasonCode') == 'foreign_cursor' and foreign.get('status') == 'failed', foreign)
    check('something that is not a cursor is a typed error',
          c.tool('evidence_lookup', requestId='ev-13', projectId=PROJECT, checkId='many', cursor='bm9wZTox').get('reasonCode') == 'invalid_cursor')

    # WF-06, WF-28, WF-41: 60 MB to read at 10 MB a second is a job. Two servers ask for it; one works.
    big = os.urandom(1 << 20) * 60
    write(os.path.join(game, 'Assets', 'world.bin'), big)
    receipt('rcp-4', 'world', [('file:Assets/world.bin', sha(big))])
    limits = os.path.join(data, 'budget', 'limits.json')
    write(limits, json.dumps({'external': 10, 'internal': 10, 'pauseForBuilds': False}))
    first, second = another(c, env), another(c, env)
    try:
        a = first.tool('evidence_lookup', requestId='ev-20', projectId=PROJECT, checkId='world')
        b = second.tool('evidence_lookup', requestId='ev-21', projectId=PROJECT, checkId='world')
        check('two servers asked for the same reading: one job, the second joins it',
              a.get('status') == b.get('status') == 'queued' and a['data']['jobId'] == b['data']['jobId'] and a['data']['joined'] is False and b['data']['joined'] is True, [a, b])
        job = a['data']['jobId']
        time.sleep(2.5)
        r = c.tool('job_status', requestId='ev-22', jobId=job)
        d = r['data']
        check('job_status: a third server sees its progress, speed and who waits',
              d.get('state') == 'running' and 0 < d.get('completed', 0) < d.get('total', 0) == len(big) and d.get('unit') == 'bytes' and d.get('subscriberCount') == 2
              and 0 < d.get('perSecond', 0) < 13 * (1 << 20) and d.get('etaConfidence') in ('low', 'medium', 'high') and 'checkpointRef' in d, r)
        r = c.tool('job_unsubscribe', requestId='ev-23', jobId=job, subscriptionId='sub-guess')
        check('job_unsubscribe: only a real subscription can leave', r.get('reasonCode') == 'unknown_subscription', r)
        first.p.kill()  # the server that does the work dies without a word
        first.p.wait(timeout=20)
        write(limits, json.dumps({'external': 0, 'internal': 0, 'pauseForBuilds': False}))
        until = time.time() + 45
        while time.time() < until:
            r = second.tool('job_status', requestId='ev-24', jobId=job)
            if r['data'].get('state') not in ('queued', 'running'):
                break
            time.sleep(0.5)
        check('the waiting server takes over from the killed one and finishes', r['data'].get('state') == 'done' and r['data'].get('attempt') == 2
              and r['data'].get('result', {}).get('decision') == 'reuse', r)

        write(limits, json.dumps({'external': 10, 'internal': 10, 'pauseForBuilds': False}))
        time.sleep(2.5)  # a server reads the limits again after two seconds
        a = second.tool('evidence_lookup', requestId='ev-25', projectId=PROJECT, checkId='world')
        b = c.tool('evidence_lookup', requestId='ev-26', projectId=PROJECT, checkId='world')
        left = second.tool('job_unsubscribe', requestId='ev-27', jobId=a['data']['jobId'], subscriptionId=a['data']['subscriptionId'])
        check('job_unsubscribe: one client leaves and the job goes on', left.get('data') == {'detached': True, 'jobContinues': True}, left)
        left = c.tool('job_unsubscribe', requestId='ev-28', jobId=b['data']['jobId'], subscriptionId=b['data']['subscriptionId'])
        check('job_unsubscribe: the last one stops it', left.get('data') == {'detached': True, 'jobContinues': False}, left)
        until = time.time() + 20
        while time.time() < until and r['data'].get('state') != 'cancelled':
            r = c.tool('job_status', requestId='ev-29', jobId=b['data']['jobId'])
            time.sleep(0.2)
        check('job_status: the stopped job is cancelled', r.get('status') == 'cancelled' and r['data'].get('state') == 'cancelled', r)
        second.p.stdin.close()
        second.p.wait(timeout=20)
        check('the second server exits cleanly', second.p.returncode == 0, second.p.returncode)
    finally:
        for server in (first, second):
            if server.p.poll() is None:
                server.p.kill()
        os.remove(limits)

    # WF-29, WF-40, WF-50: the handoff, without and with HermesProof.
    receipt('rcp-5', 'leaky', [('file:README.md', 'old')], 'Failed', 'see C:\\Users\\Jo Smith\\run 1.log token=ghp_abcdefghijklmnopqrst')
    r = c.tool('evidence_lookup', requestId='ev-30a', projectId=PROJECT, checkId='leaky')
    check('evidence_lookup tells no path or secret someone wrote into a summary', r['data'].get('receiptId') == 'rcp-5' and not any(t in json.dumps(r) for t in ('Jo Smith', 'ghp_')), r)
    r = c.tool('agent_handoff', requestId='ev-30', projectId=PROJECT)
    text, d = json.dumps(r), r.get('data', {})
    check('agent_handoff has every part and waits for the user\'s review', r.get('status') == 'ok' and {'manifest', 'unresolved', 'redactions', 'reviewState'} <= set(d) and d['reviewState'] == 'pending', r)
    check('agent_handoff holds no path of this PC, name or secret', not any(t in text for t in ('Jo Smith', 'ghp_', 'C:\\\\', 'run.log', 'wfs-mcp')) and 'secrets' in d['redactions'], text)
    check('agent_handoff: without HermesProof direct edits stay blocked', d['coordination']['hermesProof'] is False and d['coordination']['directEdits'] == 'blocked', d.get('coordination'))
    same = c.tool('agent_handoff', requestId='ev-31', projectId=PROJECT, since=r.get('deltaToken'))
    check('agent_handoff: nothing listed when nothing changed', same.get('reasonCode') == 'unchanged' and same['data']['unresolved'] == [], same)
    hermes = os.path.join(game, '.hermes3d_orchestrator')
    write(os.path.join(hermes, 'tasks', 'WF-ART.json'), json.dumps({'id': 'WF-ART', 'owner': 'codex-astra', 'title': 'Cockpit art', 'status': 'claimed', 'depends_on': ['WF-PHYS']}))
    r = c.tool('agent_handoff', requestId='ev-32', projectId=PROJECT)
    kinds = {(u['kind'], u['what']) for u in r['data']['unresolved']}
    check('agent_handoff: HermesProof\'s open task and what it waits for are listed', r['data']['coordination']['hermesProof'] is True and {('task', 'WF-ART'), ('dependency', 'WF-PHYS')} <= kinds, r)
    check('nothing was written into HermesProof\'s folder', os.listdir(hermes) == ['tasks'] and os.listdir(os.path.join(hermes, 'tasks')) == ['WF-ART.json'])
    check('the server wrote no handoff file', not os.path.isdir(os.path.join(data, 'handoffs')))

    library(env, None, time.time() + 25)
