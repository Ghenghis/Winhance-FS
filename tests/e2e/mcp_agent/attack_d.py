"""Pass 2, speed and scale, as an assistant meets it: whatever it asks for, one reply stays small enough to read. Everything
it looks at is made here, in the temporary folder it is given."""
import json
import os
import time

TOOLS = ['project_inventory', 'job_status']
MOST = 100 * 1024
COPIES = 110


def _projects(folder):
    """Godot projects with long names and scenes, more than one reply can hold."""
    for n in range(COPIES):
        at = os.path.join(folder, f'A game with a rather long name that nobody would type twice {n:03}')
        os.makedirs(at)
        with open(os.path.join(at, 'project.godot'), 'w', encoding='utf-8', newline='\n') as fh:
            fh.write(f'config_version=5\n[application]\nconfig/name="Game {n}"\nrun/main_scene="res://scene 0.tscn"\n')
        for scene in range(10):
            with open(os.path.join(at, f'a scene of this game with a long name of its own, number {scene}, that takes its place in a reply.tscn'), 'w') as fh:
                fh.write('[gd_scene format=3]\n')


def run(c, env, check, folder):
    drives = c.tool('volume_list', requestId='attack-d-0', scope='connected', limit=100)['data']['volumes']
    here = next((v for v in drives if v.get('root', '').lower() == folder[:3].lower()), {})
    if here.get('match') != 'unique':
        print('SKIP  attack D: the drive of the temporary folder has no certain identity', flush=True)
        return
    _projects(folder)
    copies = os.path.join(folder, 'copies')
    os.makedirs(copies)
    for n in range(1200):
        with open(os.path.join(copies, f'LICENSE {n}.txt'), 'wb') as fh:
            fh.write(b'the same text')
    found = c.tool('find_duplicates', folders=[copies], minSizeMb=0)
    files = (found.get('sets') or [{}])[0]
    check('find_duplicates: of a file with 1200 copies the first are listed and the rest counted',
          len(files.get('files', [])) == 1000 and files.get('moreFiles') == 200 and found.get('extraCopies') == 1199, str(found)[:200])

    root = here['volumeId'] + ':' + folder[3:].replace('\\', '/')
    job = c.tool('project_inventory', requestId='attack-d-1', rootRef=root, limit=1)['data']['jobId']
    until = time.time() + 60
    while time.time() < until:
        reply = c.tool('job_status', requestId='attack-d-2', jobId=job, limit=100)
        if reply['data']['state'] not in ('queued', 'running'):
            break
        time.sleep(0.2)
    result = reply['data'].get('result') or {}
    seen, cursor, sizes = [v['variantId'] for v in result.get('variants', [])], result.get('nextCursor'), []
    while cursor and len(sizes) < COPIES:
        page = c.tool('project_inventory', requestId='attack-d-3', rootRef=root, cursor=cursor, limit=100)
        sizes.append(len(json.dumps(page, ensure_ascii=False).encode()))
        seen += [v['variantId'] for v in page['data'].get('variants', [])]
        cursor = page.get('nextCursor')
    check('project_inventory: a page of 100 long entries is cut to a size one can read', sizes and max(sizes) <= MOST, sizes)
    check('project_inventory: the pages together hold every project once', len(seen) == COPIES == len(set(seen)), len(seen))
