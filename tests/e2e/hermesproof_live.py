"""Winhance-FS beside a real HermesProof: HermesProof makes tasks, locks, presence and evidence in a temporary project, and
Winhance-FS must see exactly that, change nothing there, and never answer that a file is free while another agent holds it.

    python tests/e2e/hermesproof_live.py <Winhance-FS-MCP.exe> <HermesProof folder>

Sample files can be wrong in the same way as the program that reads them; this check cannot (it was written after locks in
<id>.lockdir folders were missed). HermesProof runs with a home folder of its own, so nothing of the user's setup is touched.
Not part of CI: it needs a HermesProof checkout or release with its packages, and Node.
"""
import ctypes
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time

FAILED = []
ctypes.windll.kernel32.SetErrorMode(0x8003)  # a server that crashes ends with an error, not with a box on the screen


def check(name, ok, seen=None):
    print(('PASS  ' if ok else 'FAIL  ') + name + ('' if ok else f'  [{str(seen)[:600]}]'), flush=True)
    if not ok:
        FAILED.append(name)


class Server:
    def __init__(self, command, env, cwd=None):
        self.p = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, cwd=cwd, text=True,
                                  encoding='utf-8', creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        self.n = 0
        self.ask('initialize', {'protocolVersion': '2024-11-05', 'capabilities': {}, 'clientInfo': {'name': 'live-check', 'version': '1'}})
        self.p.stdin.write(json.dumps({'jsonrpc': '2.0', 'method': 'notifications/initialized'}) + '\n')
        self.p.stdin.flush()

    def ask(self, method, params=None):
        self.n += 1
        self.p.stdin.write(json.dumps({'jsonrpc': '2.0', 'id': self.n, 'method': method, 'params': params or {}}) + '\n')
        self.p.stdin.flush()
        for line in self.p.stdout:
            reply = json.loads(line)
            if reply.get('id') == self.n:
                if 'error' in reply:
                    raise RuntimeError(f"{method} {params}: {reply['error']}")
                return reply['result']
        raise RuntimeError('the server ended: ' + self.p.stderr.read()[-1500:])

    def tool(self, name, **arguments):
        text = self.ask('tools/call', {'name': name, 'arguments': arguments})['content'][0]['text']
        try:
            return json.loads(text)
        except json.JSONDecodeError:
            return {'text': text}

    def close(self):
        self.p.stdin.close()
        try:
            self.p.wait(20)
        except subprocess.TimeoutExpired:
            self.p.kill()


def snapshot(folder):
    out = {}
    for d, _, files in os.walk(folder):
        for f in files:
            p = os.path.join(d, f)
            with open(p, 'rb') as fh:
                out[os.path.relpath(p, folder)] = hashlib.sha256(fh.read()).hexdigest()
    return out


def main():
    exe, hermes = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    root = os.path.realpath(tempfile.mkdtemp(prefix='winhance-hermes-'))
    project = os.path.join(root, 'Harbor')
    home = os.path.join(root, 'home')
    os.makedirs(os.path.join(project, 'src'))
    os.makedirs(home)
    with open(os.path.join(project, 'src', 'dock.py'), 'w') as fh:
        fh.write('print()\n')
    env = dict(os.environ, USERPROFILE=home, HOME=home, APPDATA=os.path.join(home, 'Roaming'), LOCALAPPDATA=os.path.join(home, 'Local'),
               MCP_LOCK_WORKSPACE=project, HERMES3D_WORKSPACE=project)
    before = snapshot(hermes) if os.path.getsize(os.path.join(hermes, 'package.json')) and '--deep' in sys.argv else None
    h = Server(['node', os.path.join(hermes, 'src', 'server.mjs')], env, cwd=project)
    try:
        for owner in ('codex-one', 'claude-two'):
            r = h.tool('hermes_claim_task', owner=owner, taskId=f'T-{owner}', summary=f'Work of {owner}')
            check(f'HermesProof: {owner} claims a task', r.get('ok') is True, r)
        r = h.tool('hermes_lock_files', owner='codex-one', taskId='T-codex-one', files=['src/dock.py'], reason='live check')
        check('HermesProof: a file is locked', r.get('ok') is True, r)
        h.tool('hermes_enqueue_task', enqueued_by='codex-one', task_id='T-later', title='Paint the dock', summary='Waits for the first')
        h.tool('hermes_update_presence', owner='codex-one', status='active', currentTaskId='T-codex-one')
        h.tool('hermes_append_evidence', owner='codex-one', taskId='T-codex-one', kind='note', summary='one')
        state = os.path.join(project, '.hermes3d_orchestrator')
        check('HermesProof keeps its files in the project', os.path.isdir(os.path.join(state, 'locks')), os.listdir(project))
        there = snapshot(state)

        wenv = dict(os.environ, WINHANCE_FS_DRIVES=os.path.join(root, 'drives'), WINHANCE_FS_AGENT_DATA=os.path.join(root, 'agent'))
        w = Server([exe], wenv)
        try:
            drive = os.path.splitdrive(project)[0] + '\\'
            volume = next(v for v in w.tool('volume_list', requestId='l1', scope='connected')['data']['volumes'] if v.get('root', '').upper() == drive.upper())
            os.makedirs(wenv['WINHANCE_FS_DRIVES'], exist_ok=True)
            library = os.path.join(wenv['WINHANCE_FS_DRIVES'], 'library.json')
            marker = hashlib.sha256('\n'.join(['Folder', '', '', '', '']).encode()).hexdigest()[:20]
            with open(library, 'w', encoding='utf-8') as fh:
                json.dump({'version': 1, 'generation': 3, 'volumes': [], 'projects': [{'id': 'prj-harbor', 'name': 'Harbor', 'volumeId': volume['volumeId'],
                           'relativePath': project[3:], 'engine': 'Folder', 'marker': marker}]}, fh)
            os.utime(library, (time.time() + 5,) * 2)

            seen = w.tool('agent_handoff', requestId='l2', projectId='prj-harbor')
            words = seen['data'].get('coordination', {})
            check('Winhance-FS sees the coordinator', words.get('hermesProof') is True and not words.get('problem'), seen)
            check('Winhance-FS sees the lock and who has it', [(k.get('file'), k.get('owner')) for k in words.get('locks', [])] == [('src/dock.py', 'codex-one')], words)
            work = {t.get('id') for t in seen['data'].get('manifest', {}).get('work', [])}
            check('Winhance-FS sees the open tasks', {'T-codex-one', 'T-claude-two', 'T-later'} <= work, work)
            if any(t['name'] == 'work_board' for t in w.ask('tools/list')['tools']):
                r = w.tool('work_board', requestId='l3', projectId='prj-harbor', relativePath='src/dock.py')
                check('work_board names the agent that holds the file', 'codex-one' in json.dumps(r['data']), r)
                check('work_board shows the agent that said it is there', any('codex-one' in json.dumps(a) for a in r['data'].get('agents', [])), r['data'].get('agents'))
            check('Winhance-FS changed nothing in that folder', snapshot(state) == there, None)

            h.tool('hermes_release_files', owner='codex-one', files=['src/dock.py'])
            seen = w.tool('agent_handoff', requestId='l4', projectId='prj-harbor')
            check('Winhance-FS sees that the file is free again', seen['data'].get('coordination', {}).get('locks') == [], seen['data'].get('coordination'))
        finally:
            w.close()
    finally:
        h.close()
        if before is not None:
            check('HermesProof itself was not changed', snapshot(hermes) == before)
        shutil.rmtree(root, ignore_errors=True)
    print(f"== HermesProof live: {'all passed' if not FAILED else str(len(FAILED)) + ' failed'}")
    return 1 if FAILED else 0


if __name__ == '__main__':
    sys.exit(main())
