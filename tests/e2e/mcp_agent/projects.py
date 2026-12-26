"""Agent contract WF-13, WF-14, WF-15, WF-19: project_inventory over the real protocol.

Everything it looks at is made here, in the temporary folder it is given: two clones, a worktree, a Godot project and an
exported game. Git only runs on these fixtures, without the user's settings.
"""
import base64
import json
import os
import shutil
import stat
import subprocess
import time

TOOLS = ['project_inventory']
FIELDS = {'projects', 'variants', 'matchEvidence', 'unprotected'}


def _write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8', newline='\n') as fh:
        fh.write(text)


def _fixture(folder):
    settings = os.path.join(folder, 'gitconfig')
    _write(settings, '[user]\n\tname = Smoke\n\temail = smoke@example.com\n[init]\n\tdefaultBranch = main\n[core]\n\tautocrlf = false\n')
    env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=settings, GIT_TERMINAL_PROMPT='0')
    for name in ('GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE'):
        env.pop(name, None)

    def git(at, *args):
        subprocess.run(['git', *args], cwd=at, env=env, check=True, capture_output=True, timeout=60)

    work = os.path.join(folder, 'work')
    lagoon = os.path.join(work, 'Lagoon')
    _write(os.path.join(lagoon, 'project.godot'), 'config_version=5\n[application]\nconfig/name="Lagoon"\nrun/main_scene="res://main.tscn"\nconfig/features=PackedStringArray("4.4")\n')
    remote = os.path.join(folder, 'remote.git')
    git(folder, 'init', '-q', '--bare', remote)
    git(lagoon, 'init', '-q')
    git(lagoon, 'add', '-A')
    git(lagoon, 'commit', '-q', '-m', 'first')
    git(lagoon, 'remote', 'add', 'origin', remote)
    git(lagoon, 'push', '-q', '-u', 'origin', 'main')
    git(work, 'clone', '-q', remote, 'check')
    git(os.path.join(work, 'check'), 'checkout', '-q', '--detach')
    git(lagoon, 'worktree', 'add', '-q', os.path.join(work, 'Lagoon-fish'), '-b', 'fish')
    _write(os.path.join(work, 'Lagoon-fish', 'fish.gd'), 'extends Node\n')
    git(os.path.join(work, 'Lagoon-fish'), 'add', '-A')
    git(os.path.join(work, 'Lagoon-fish'), 'commit', '-q', '-m', 'fish')
    _write(os.path.join(work, 'Play', 'Lagoon.exe'), 'MZ')
    _write(os.path.join(work, 'Play', 'Lagoon.pck'), 'GDPC')
    # A remote address with a password in it: neither may come back.
    git(os.path.join(work, 'check'), 'remote', 'set-url', 'origin', 'https://smoke:hunter2@example.com/Quay/Lagoon.git')
    return work


def _finish(c, names, root, reply):
    """The finished job's result: from job_status when this server has it, else from the tool itself by the job's id."""
    job = reply.get('data', {}).get('jobId', '')
    for _ in range(300):
        if 'job_status' in names:
            r = c.tool('job_status', requestId='projects-job', jobId=job)
            if r.get('data', {}).get('state') not in ('queued', 'running'):
                return r.get('data', {}).get('result') or r
        else:
            r = c.tool('project_inventory', requestId='projects-job', rootRef=root, cursor=job)
            if r.get('status') != 'queued':
                return r.get('data', {})
        time.sleep(0.1)
    return {}


def run(c, env, check, folder):
    ask = lambda **args: c.tool('project_inventory', requestId='projects-1', **args)
    check('project_inventory: an unknown drive is a typed error', ask(rootRef='vol-none:').get('reasonCode') == 'unknown_root')
    check('project_inventory: a bad request id is refused', c.tool('project_inventory', requestId='two words', rootRef='x').get('reasonCode') == 'invalid_request_id')
    drives = c.tool('volume_list', requestId='projects-0', scope='connected', limit=100)['data']['volumes']
    drive = next((v for v in drives if v.get('root', '').lower() == os.path.splitdrive(folder)[0].lower() + '\\'), None)
    if drive is None or drive['match'] == 'ambiguous' or shutil.which('git') is None:
        print('SKIP  project_inventory on real folders: no certain drive for the temporary folder, or no Git', flush=True)
        return

    names = {t['name'] for t in c.request('tools/list')['result']['tools']}
    work = _fixture(folder)
    root = drive['volumeId'] + ':' + os.path.splitdrive(work)[1].lstrip('\\').replace('\\', '/')
    before = {p: os.stat(p).st_mtime_ns for d, _, fs in os.walk(work) for p in (os.path.join(d, f) for f in fs)}
    check('project_inventory refuses a way out of the drive', ask(rootRef=root + '/../..').get('reasonCode') == 'invalid_root')
    check('project_inventory refuses a folder that is not there', ask(rootRef=root + '/none').get('reasonCode') == 'missing')

    r = ask(rootRef=root, limit=2)
    check('project_inventory starts a job', r.get('status') == 'queued' and {'jobId', 'subscriptionId'} <= set(r.get('data', {})) and r.get('snapshot', {}).get('volumeId') == drive['volumeId'], r)
    first = _finish(c, names, root, r)
    check('its result has the contract fields', FIELDS <= set(first), first)
    pages, cursor = [first], first.get('nextCursor')
    while cursor and len(pages) < 10:
        r = ask(rootRef=root, limit=2, cursor=cursor)
        check('a further page answers in the envelope', r.get('schemaVersion') == 1 and r.get('status') == 'ok' and r.get('snapshot', {}).get('source') == 'cache' and FIELDS <= set(r.get('data', {})), r)
        pages.append(r.get('data', {}))
        cursor = r.get('nextCursor')
    seen = [v for p in pages for v in p.get('variants', [])]
    kinds = {os.path.basename(v['path'].rstrip('\\')): v['kind'] for v in seen if v.get('path')}
    check('every place is listed once over the pages', len(seen) == first.get('total') == 4 and len({v['variantId'] for v in seen}) == 4, seen)
    if drive['match'] == 'unique':
        check('the worktree, the clone for checking and the exported game stay separate from the project',
              kinds == {'Lagoon': 'authoring', 'Lagoon-fish': 'linked_worktree', 'check': 'validation_clone', 'Play': 'player_build'}, kinds)
    project = first['projects'][0]
    main = next((v for v in seen if v['kind'] == 'authoring'), {})
    check('they are one project with one copy to work in', len({p['projectId'] for g in pages for p in g['projects']}) == 1 and project['name'] == 'Lagoon' and project.get('workIn') == main.get('variantId'), project)
    check('a clean main branch with an unpublished worktree is protected',
          main.get('work', {}).get('changed') == 0 and main.get('protection') == 'protect_unique'
          and any(u['variantId'] == main['variantId'] and u['decision'] == 'protect_unique' for p in pages for u in p['unprotected']), main)
    check('the Godot project tells its version and the missing main scene',
          main.get('engines', [{}])[0].get('version') == '4.4' and main['engines'][0]['missingLinks'] == [{'what': 'main scene', 'target': 'res://main.tscn'}], main)
    text = json.dumps(pages)
    check('pages hold two variants each, as asked', [len(p['variants']) for p in pages] == [2, 2], [len(p['variants']) for p in pages])
    check('no remote password or user name is returned', 'example.com/quay/lagoon' in text and 'hunter2' not in text and 'smoke:' not in text)

    same = _finish(c, names, root, ask(rootRef=root, since=first.get('deltaToken')))
    check('nothing is listed when nothing changed', same.get('unchanged') is True and same.get('variants') == [] and same.get('deltaToken') == first.get('deltaToken'), same)
    stale = base64.b64encode(b'inv-gone:2').decode()
    check('a cursor of an inventory that is gone is refused', ask(rootRef=root, cursor=stale).get('reasonCode') == 'stale_cursor')
    check('a cursor is only good for its own folder', ask(rootRef=root + '/Lagoon', cursor=first.get('nextCursor')).get('reasonCode') == 'stale_cursor')
    after = {p: os.stat(p).st_mtime_ns for d, _, fs in os.walk(work) for p in (os.path.join(d, f) for f in fs)}
    check('project_inventory changes nothing in the projects', before == after)
    for d, _, fs in os.walk(folder):
        for f in fs:
            os.chmod(os.path.join(d, f), stat.S_IWRITE)  # Git's objects are read-only; the folder is removed afterwards
