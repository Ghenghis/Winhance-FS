"""path_audit (agent contract WF-16, WF-18, WF-46) against a made-up home folder.

The server is started a second time with APPDATA, LOCALAPPDATA and USERPROFILE in the area's own temporary folder, so the
user's own app lists are not even read. The project's drive was at Q: before; Q: does not exist on a test PC.
"""
import ctypes
import hashlib
import json
import os
import time

TOOLS = ['path_audit']


def run(c, env, check, folder):
    r = c.tool('path_audit', requestId='paths-1', projectId='prj-none')
    check('path_audit: an unknown project is a typed error', r.get('status') == 'failed' and r.get('reasonCode') == 'unknown_project', r)
    check('path_audit: a bad request id is refused', c.tool('path_audit', requestId='two words', projectId='prj-none').get('reasonCode') == 'invalid_request_id')

    home = os.path.join(folder, 'home')
    project = os.path.join(folder, 'Game')
    roaming = os.path.join(home, 'AppData', 'Roaming')
    hub = os.path.join(roaming, 'UnityHub', 'projects-v1.json')
    for path in (os.path.dirname(hub), project, os.path.join(home, 'AppData', 'Local')):
        os.makedirs(path)
    old = 'Q' + project[1:]
    with open(hub, 'w', encoding='utf-8') as fh:
        json.dump({'data': {old: {'path': old, 'containingFolderPath': os.path.dirname(old), 'version': '2022.3.10f1'},
                            old + ' 6': {'path': old + ' 6', 'version': '6000.0.1f1'}}}, fh)
    with open(hub, 'rb') as fh:
        before = fh.read()

    here = next((v for v in c.tool('volume_list', requestId='paths-2', scope='connected')['data']['volumes']
                 if (v.get('root') or '')[:1].lower() == project[0].lower()), {})
    if here.get('match') != 'unique':
        print("SKIP  path_audit on the real drive: this PC's Windows drive reports no unique identity", flush=True)
        return
    library = os.path.join(folder, 'drives')
    data = os.path.join(folder, 'agent')
    os.makedirs(library)
    marker = hashlib.sha256('\n'.join(['Folder', '', '', '', '']).encode()).hexdigest()[:20]
    with open(os.path.join(library, 'library.json'), 'w', encoding='utf-8') as fh:
        json.dump({'version': 1, 'generation': 3,
                   'projects': [{'id': 'prj-paths', 'name': 'Harbor', 'volumeId': here['volumeId'], 'relativePath': project[3:], 'engine': 'Folder', 'marker': marker}],
                   'volumes': [{'id': here['volumeId'], 'label': 'Media A', 'match': 'Unique', 'generation': 3, 'lastRoot': 'Q:\\', 'pastRoots': 'Q:', 'lastSeenUtc': '2026-01-01T00:00:00Z'}]}, fh)

    server = type(c)({**env, 'WINHANCE_FS_DRIVES': library, 'WINHANCE_FS_AGENT_DATA': data,
                      'APPDATA': roaming, 'LOCALAPPDATA': os.path.join(home, 'AppData', 'Local'), 'USERPROFILE': home})
    try:
        server.request('initialize', {'protocolVersion': '2025-03-26', 'capabilities': {}, 'clientInfo': {'name': 'paths-check', 'version': '1'}})
        server.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})
        tools = {t['name'] for t in server.request('tools/list')['result']['tools']}
        r = server.tool('path_audit', requestId='paths-3', projectId='prj-paths')
        check('path_audit runs as a job', r.get('status') == 'queued' and r['data'].get('jobId') and r['data'].get('subscriptionId'), r)

        # The finished audit leaves its plan for the user's review.
        plans = os.path.join(data, 'plans')
        deadline = time.time() + 60
        while time.time() < deadline and not (os.path.isdir(plans) and any(n.endswith('.json') for n in os.listdir(plans))):
            time.sleep(0.1)
        found = [n for n in os.listdir(plans) if n.endswith('.json')] if os.path.isdir(plans) else []
        plan = {}
        if found:
            with open(os.path.join(plans, found[0]), encoding='utf-8') as fh:
                plan = json.load(fh)['plan']
        steps = plan.get('steps', [])
        check('path_audit makes a patch_refs plan for the one row that is old',
              plan.get('operation') == 'patch_refs' and len(steps) == 1 and steps[0]['target'].lower() == os.path.realpath(hub).lower()
              and steps[0]['after'].count(project) == 2 and ' 6' not in steps[0]['before'], plan)
        check('the plan names who asked, the project and its drive',
              plan.get('principal') == 'paths-check' and plan.get('projectId') == 'prj-paths' and here['volumeId'] in plan.get('volumes', {}), plan)
        if 'job_status' in tools:
            state = {}
            while time.time() < deadline:
                state = server.tool('job_status', requestId='paths-4', jobId=r['data']['jobId']).get('data', {})
                if state.get('state') not in ('queued', 'running'):
                    break
                time.sleep(0.1)
            result = state.get('result') or {}
            check('the finished job has the contract\'s fields and the planId',
                  all(k in result for k in ('broken', 'affected', 'proposedTargets', 'unsupported')) and result.get('planId') == plan.get('id')
                  and result.get('proposedTotal') == 3 and result['proposedTargets'][0].get('after'), state)

            # With nothing left to fix, a normal user's server still does not know every scheduled task.
            with open(hub, 'wb') as fh:
                fh.write(b'{"data":{}}')
            jid = server.tool('path_audit', requestId='paths-5', projectId='prj-paths', limit=7)['data']['jobId']
            deadline = time.time() + 60
            while time.time() < deadline:
                state = server.tool('job_status', requestId='paths-6', jobId=jid).get('data', {})
                if state.get('state') not in ('queued', 'running'):
                    break
                time.sleep(0.1)
            result = state.get('result') or {}
            admin = bool(ctypes.windll.shell32.IsUserAnAdmin())
            untold = any('administrator' in n for n in result.get('notChecked', []))
            clear = result.get('nextAction', '').startswith('Nothing names')
            check('path_audit gives no all-clear while Windows keeps tasks from it',
                  result.get('brokenTotal') == 0 and untold == (not admin) and clear == (not result.get('notChecked')), state)
            with open(hub, 'wb') as fh:
                fh.write(before)
        with open(hub, 'rb') as fh:
            check('the server changed nothing', fh.read() == before)
    finally:
        server.p.stdin.close()
        server.p.wait(timeout=20)
