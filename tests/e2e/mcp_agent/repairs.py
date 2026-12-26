"""Agent contract WF-30: propose_repair queues a plan and nothing more. The plan is written by hand, as an inspection
or the app would write it; what the app decides is written into the proposal by hand too."""
import hashlib
import json
import os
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
