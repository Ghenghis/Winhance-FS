"""Drive care through the real server (agent contract WF-09, WF-25, WF-26, WF-34, WF-38): the health, port and short names
in volume_list and usb_diagnose, and the check a user puts before a backup command. Reads this PC's drives; writes only
into the temporary agent folder."""
import json
import os
import subprocess

TOOLS = []
MAY_RUN = 42  # not 0: a server from before the option ends with 0, whatever the drives are
MARK = 'Checks backup guards: --check-backup ends with 42 when the backup may run.'


def write(file, value):
    os.makedirs(os.path.dirname(file), exist_ok=True)
    with open(file, 'w', encoding='utf-8') as fh:
        json.dump(value, fh)


def run(c, env, check, folder):
    data = env['WINHANCE_FS_AGENT_DATA']
    system = os.environ['SystemDrive'] + '\\'
    r = c.tool('volume_list', requestId='care-1', scope='connected')
    here = next(v for v in r['data']['volumes'] if v.get('root') == system)
    health = {h['volumeId']: h for h in r['data']['health']}
    mine = health.get(here['volumeId'], {})
    check('volume_list tells the health of every connected drive', len(health) == len(r['data']['volumes'])
          and all(h['ioState'] in ('healthy', 'watch', 'stop', 'unknown') and isinstance(h.get('retryEvents'), int) for h in health.values()), health)
    check('a drive that is not healthy has a reason', mine.get('ioState') == 'healthy' or mine.get('reason'), mine)
    check('volume_list no longer says health is not watched', not any('not watched' in w for w in r['warnings']), r['warnings'])

    u = c.tool('usb_diagnose', requestId='care-2', volumeId=here['volumeId'])
    if u.get('status') in ('ok', 'unsupported') and 'controller' in u.get('data', {}):
        check('usb_diagnose tells the health and invents no socket', u['data'].get('health', {}).get('ioState') == mine.get('ioState')
              and not (u['data'].get('port') or {}).get('name') and 'measured' not in u['data'], u)

    token = r['deltaToken']
    write(os.path.join(data, 'drivecare', 'aliases.json'), [{'name': 'smoke', 'volumeId': here['volumeId'], 'relativePath': 'Temp\\Games'}])
    r = c.tool('volume_list', requestId='care-3', scope='connected', since=token)
    names = next((v.get('pathAliases') for v in r['data']['volumes'] if v['volumeId'] == here['volumeId']), None)
    check('volume_list gives the short names as references without a letter', names == [{'name': '@smoke', 'rootRef': here['volumeId'] + ':Temp/Games'}], r)

    # The preflight before a backup command: yesterday's letter is another drive today.
    source, target = os.path.join(folder, 'source'), os.path.join(folder, 'backup')
    os.makedirs(source)
    os.makedirs(target)
    with open(os.path.join(source, 'a.txt'), 'w', encoding='utf-8') as fh:
        fh.write('a')
    guards = os.path.join(data, 'guards')

    def guard(guard_id, volume_id):
        write(os.path.join(guards, guard_id + '.json'), {
            'id': guard_id, 'name': 'Nightly', 'createdUtc': '2026-01-01T00:00:00Z',
            'sources': [{'path': source, 'volumeId': here['volumeId'], 'drive': 'Work'}],
            'destinations': [{'path': target, 'volumeId': volume_id, 'drive': 'Backup disk'}]})
        p = subprocess.run([c.p.args[0], '--check-backup', guard_id], env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=60)
        return p.returncode, p.stdout.decode(errors='replace') + p.stderr.decode(errors='replace')

    if here['match'] == 'unique' and mine.get('ioState') != 'stop' and os.path.splitdrive(folder)[0].upper() == system[:2].upper():
        code, said = guard('grd-right', here['volumeId'])
        check('a backup whose drives are the right ones may run', code == MAY_RUN, (code, said))
    with open(c.p.args[0], 'rb') as fh:
        check('the server tells in its version information that it knows the check', MARK.encode('utf-16-le') in fh.read())
    code, said = guard('grd-swapped', 'vol-' + 'b' * 20)
    log = open(os.path.join(guards, 'guards.log'), encoding='utf-8').read()
    check('a backup is stopped when another drive has the letter', code == 1 and 'Backup disk' in said, (code, said))
    check('the reason is logged and nothing was written to the new drive', 'STOPPED Nightly' in log and 'Backup disk' in log and os.listdir(target) == [], log)
    p = subprocess.run([c.p.args[0], '--check-backup', 'grd-none'], env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=60)
    check('an unknown backup guard never passes', p.returncode == 1, p.returncode)
    # health.json: only when Windows logged something against a drive of this PC in the last day.
    leases = os.path.join(data, 'leases')
    check('the server leaves no ports, speeds or leases behind', set(os.listdir(os.path.join(data, 'drivecare'))) - {'health.json'} == {'aliases.json'} and not (os.path.isdir(leases) and os.listdir(leases)),
          os.listdir(data))
    os.remove(os.path.join(data, 'drivecare', 'aliases.json'))
