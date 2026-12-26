"""Agent contract WF-30: propose_repair queues a plan and nothing more. The plan is written by hand, as an inspection
or the app would write it; what the app decides is written into the proposal by hand too."""
import hashlib
import json
import os
import time
import uuid
from datetime import datetime, timedelta, timezone

TOOLS = ['propose_repair']
STEP = {'verb': 'set value', 'target': 'settings.json', 'before': 'D:\\Game', 'after': 'F:\\Game', 'data': {'key': 'root'}}


def _plan(env, operation, volumes=None, principal=None):
    """A plan as RepairPlanStore saves it: the digest is over the compact JSON of the plan, in the order of its record."""
    plan_id = 'plan-' + uuid.uuid4().hex
    now = datetime.now(timezone.utc).replace(microsecond=0)
    later = now + timedelta(hours=1)
    plan = {'id': plan_id, 'operation': operation, 'title': 'Fix 1 path', 'steps': [STEP],
            'createdUtc': now.strftime('%Y-%m-%dT%H:%M:%SZ'), 'expiresUtc': later.strftime('%Y-%m-%dT%H:%M:%SZ')}
    if principal:
        plan['principal'] = principal
    plan.update({'volumes': volumes or {}, 'notes': [], 'reversible': True})
    text = json.dumps(plan, separators=(',', ':'))
    folder = os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'plans')
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, plan_id + '.json'), 'w', encoding='utf-8') as fh:
        fh.write(json.dumps({'plan': plan, 'digest': hashlib.sha256(text.encode()).hexdigest()}))
    return plan_id


def _own_plans(c, env, check, folder):
    """A client that gives a title beside its name, as most do: plans are made for it under one name, so it can propose
    its own. Where path_audit is there too, it goes the whole way from the audit to the proposal. The server is started
    again with APPDATA, LOCALAPPDATA and USERPROFILE in the area's own folder: the user's app lists are not read."""
    home, project, library = (os.path.join(folder, n) for n in ('home', 'Game', 'drives'))
    roaming, local = (os.path.join(home, 'AppData', n) for n in ('Roaming', 'Local'))
    hub = os.path.join(roaming, 'UnityHub', 'projects-v1.json')
    for path in (os.path.dirname(hub), local, project, library):
        os.makedirs(path)
    old = 'Q' + project[1:]  # the project's drive was at Q: before
    with open(hub, 'w', encoding='utf-8') as fh:
        json.dump({'data': {old: {'path': old, 'containingFolderPath': os.path.dirname(old), 'version': '2022.3.10f1'}}}, fh)
    here = next((v for v in c.tool('volume_list', requestId='rep-20', scope='connected')['data']['volumes']
                 if (v.get('root') or '')[:1].lower() == project[0].lower()), {})
    if here.get('match') == 'unique':
        marker = hashlib.sha256('\n'.join(['Folder', '', '', '', '']).encode()).hexdigest()[:20]
        with open(os.path.join(library, 'library.json'), 'w', encoding='utf-8') as fh:
            json.dump({'version': 1, 'generation': 3,
                       'projects': [{'id': 'prj-repairs', 'name': 'Harbor', 'volumeId': here['volumeId'], 'relativePath': project[3:], 'engine': 'Folder', 'marker': marker}],
                       'volumes': [{'id': here['volumeId'], 'label': 'Media A', 'match': 'Unique', 'generation': 3, 'lastRoot': 'Q:\\', 'pastRoots': 'Q:', 'lastSeenUtc': '2026-01-01T00:00:00Z'}]}, fh)

    env = {**env, 'WINHANCE_FS_DRIVES': library, 'WINHANCE_FS_AGENT_DATA': os.path.join(folder, 'agent'), 'APPDATA': roaming, 'LOCALAPPDATA': local, 'USERPROFILE': home}
    server = type(c)(env)
    try:
        server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'claude-code', 'title': 'Claude Code', 'version': '1'}})
        server.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
        r = server.tool('propose_repair', requestId='rep-21', planId=_plan(env, 'patch_refs', principal='Claude Code'), operation='patch_refs')
        check('a client with a title can propose the plan made for it', r.get('status') == 'ok' and r.get('data', {}).get('state') == 'waiting', r)

        if 'path_audit' not in {t['name'] for t in server.request('tools/list')['result']['tools']} or here.get('match') != 'unique':
            print('SKIP  from path_audit to propose_repair: no path_audit in this build, or this PC\'s drive reports no unique identity', flush=True)
            return
        plans = os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'plans')
        before = set(os.listdir(plans))
        r = server.tool('path_audit', requestId='rep-22', projectId='prj-repairs')
        made, deadline = [], time.time() + 60
        while time.time() < deadline and not made:
            time.sleep(0.1)
            made = [n[:-5] for n in set(os.listdir(plans)) - before if n.endswith('.json')]
        r = server.tool('propose_repair', requestId='rep-23', planId=made[0], operation='patch_refs') if made else r
        check('a client with a title goes from path_audit to propose_repair', bool(made) and r.get('status') == 'ok' and r['data'].get('state') == 'waiting', r)
    finally:
        server.p.stdin.close()
        server.p.wait(timeout=20)


def run(c, env, check, folder):
    def propose(request, plan, operation):
        return c.tool('propose_repair', requestId=request, planId=plan, operation=operation)

    tools = {t['name']: t for t in c.request('tools/list')['result']['tools']}
    schema = tools['propose_repair']['inputSchema']
    check('propose_repair takes exactly the contract\'s arguments', set(schema['required']) == {'requestId', 'planId', 'operation'} == set(schema['properties']), schema)
    check('propose_repair names the eight operations', schema['properties']['operation'].get('enum') == [
        'patch_refs', 'copy_verified', 'request_close', 'repair_acl', 'restore_letter', 'folder_mount', 'eject', 'guard_backup'], schema)
    check('no tool approves or runs a repair', not [n for n in tools if any(w in n for w in ('approve', 'execute', 'run_', 'apply'))], sorted(tools))

    plan = _plan(env, 'patch_refs')
    r = propose('rep-1', plan, 'patch_refs')
    data = r.get('data', {})
    check('propose_repair queues a plan for the app', r.get('status') == 'ok' and data.get('proposalId', '').startswith('prop-')
          and 'Repairs' in data.get('reviewIn', '') and data.get('expiresAt', '').endswith('Z') and data.get('state') == 'waiting', r)
    check('propose_repair answers no way to run it', set(data) == {'proposalId', 'reviewIn', 'expiresAt', 'state', 'summary'}, data)
    check('the same request gives the same proposal', propose('rep-1', plan, 'patch_refs').get('data') == data)
    other = _plan(env, 'patch_refs')
    check('a request id used with other arguments is refused', propose('rep-1', other, 'patch_refs').get('reasonCode') == 'request_id_reused')
    check('an operation that does not exist is refused', propose('rep-2', other, 'run_shell').get('reasonCode') == 'unknown_operation')
    r = propose('rep-10', _plan(env, 'connect_client'), 'connect_client')
    check('connecting an assistant is only made in the app: a plan for it is refused, and it is not named as a choice',
          r.get('reasonCode') == 'unknown_operation' and 'connect_client' not in json.dumps(r.get('data')), r)
    check('an operation the plan is not for is refused', propose('rep-3', other, 'eject').get('reasonCode') == 'operation_mismatch')
    r = propose('rep-4', 'plan-none', 'patch_refs')
    check('a plan that is not there is stale', r.get('status') == 'stale' and r.get('reasonCode') == 'plan_unavailable', r)
    check('a path is not a plan id', propose('rep-5', '..\\..\\x', 'patch_refs').get('reasonCode') == 'plan_unavailable')
    check('a bad request id is refused', propose('two words', other, 'patch_refs').get('reasonCode') == 'invalid_request_id')
    r = propose('rep-6', _plan(env, 'patch_refs', {'vol-' + 'a' * 20: 1}), 'patch_refs')
    check('a plan of a drive that is not here is stale', r.get('status') == 'stale' and r.get('reasonCode') == 'volume_changed', r)
    check('a plan of another client is refused', propose('rep-7', _plan(env, 'patch_refs', principal='somebody else'), 'patch_refs').get('reasonCode') == 'other_principal')

    plans = os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'plans', other + '.json')
    with open(plans, encoding='utf-8') as fh:
        text = fh.read()
    with open(plans, 'w', encoding='utf-8') as fh:
        fh.write(text.replace('settings.json', 'other.json'))
    check('a plan somebody changed is not queued', propose('rep-8', other, 'patch_refs').get('reasonCode') == 'plan_unavailable')

    # The user rejects it in the app: the same request learns that, and the plan is used up.
    file = os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'repairs', data.get('proposalId', '') + '.json')
    with open(file, encoding='utf-8') as fh:
        proposal = json.load(fh)
    proposal.update(state='Rejected', summary='Rejected by the user; nothing was changed.')
    with open(file, 'w', encoding='utf-8') as fh:
        json.dump(proposal, fh)
    r = propose('rep-1', plan, 'patch_refs')
    check('the client learns what the user decided', r.get('data', {}).get('state') == 'rejected', r)
    check('a plan that was decided on is not queued again', propose('rep-9', plan, 'patch_refs').get('reasonCode') == 'plan_used')
    check('the server ran nothing', not os.path.exists(os.path.join(env['WINHANCE_FS_AGENT_DATA'], 'runs')))
    _own_plans(c, env, check, folder)
