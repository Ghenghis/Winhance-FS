"""What an assistant sees when Winhance-FS's own data folder is in trouble: it cannot be made, or what is in it is damaged.
Every answer keeps the contract's form and says what is wrong; nothing ends the server."""
import os
import time

TOOLS = ['project_inventory', 'storage_plan', 'job_status', 'propose_repair', 'work_board']


def _contract(r):
    return r.get('schemaVersion') == 1 and r.get('status') and isinstance(r.get('data'), dict)


def _wait(c, r):
    until = time.time() + 40
    while time.time() < until:
        s = c.tool('job_status', requestId='attack-job', jobId=r.get('data', {}).get('jobId', ''))
        if s.get('data', {}).get('state') not in ('queued', 'running'):
            return s
        time.sleep(0.1)
    return {}


def _calls(ref):
    return [('project_inventory', {'rootRef': ref}), ('storage_plan', {'rootRef': ref, 'goal': 'inspect'}), ('job_status', {'jobId': 'job-' + 'a' * 32}), ('work_board', {}),
            ('propose_repair', {'planId': 'plan-' + 'a' * 32, 'operation': 'copy_verified'})]


def run(c, env, check, folder):
    place = os.path.join(folder, 'place', 'Harbor')
    os.makedirs(place)
    with open(os.path.join(place, 'project.godot'), 'w', encoding='utf-8') as fh:
        fh.write('config/name="Harbor"\n')
    drive = os.path.splitdrive(folder)[0] + '\\'
    volume = next((v for v in c.tool('volume_list', requestId='attack-0', scope='connected', limit=100)['data']['volumes'] if v.get('root', '').upper() == drive.upper()), None)
    if volume is None or volume['match'] != 'unique':
        print('SKIP  a data folder in trouble: the drive of the temporary folder reports no unique identity', flush=True)
        return
    ref = volume['rootRef'] + os.path.relpath(place, drive).replace('\\', '/')

    # The data folder cannot be made: a file has its name.
    blocked = os.path.join(folder, 'blocked')
    with open(blocked, 'w', encoding='utf-8') as fh:
        fh.write('a file')
    server = type(c)({**env, 'WINHANCE_FS_AGENT_DATA': os.path.join(blocked, 'agent')})
    server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'smoke', 'version': '1'}})
    replies = {name: server.tool(name, requestId='attack-1', **args) for name, args in _calls(ref)}
    check('a data folder that cannot be written: every tool answers in the contract envelope', all(_contract(r) for r in replies.values()), replies)
    check('and the ones that need it say so', all(replies[n].get('reasonCode') in ('io_error', 'access_denied') and 'could not be read or written' in replies[n]['data'].get('message', '')
                                                  for n in ('project_inventory', 'storage_plan')), replies)
    server.p.stdin.close()
    server.p.wait(20)

    # Everything in it was cut short or emptied (the PC lost power), or is whole and says nothing.
    data = os.path.join(folder, 'data')
    for damage in (lambda b: b[:len(b) // 2], lambda b: b'{}', lambda b: bytes(len(b))):
        server = type(c)({**env, 'WINHANCE_FS_AGENT_DATA': data})
        server.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'smoke', 'version': '1'}})
        found = _wait(server, server.tool('project_inventory', requestId='attack-2', rootRef=ref))
        replies = {name: server.tool(name, requestId='attack-3', **args) for name, args in _calls(ref)}
        check('damaged files in the data folder: the work is done again and every tool answers',
              found.get('data', {}).get('state') == 'done' and all(_contract(r) for r in replies.values()), (found, replies))
        server.p.stdin.close()
        server.p.wait(20)
        for at, _, files in os.walk(data):
            for name in files:
                with open(os.path.join(at, name), 'r+b') as fh:
                    text = fh.read()
                    fh.seek(0)
                    fh.truncate()
                    fh.write(damage(text))
