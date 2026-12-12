"""Completion before 2.4 (plan D8): an assistant's proposal is approved in the app, only the ticked items run, and
Undo puts them back.

A proposal is dropped into the sweep's own queue folder (WINHANCE_FS_PROPOSALS, set by e2e.py; the format is the one
the MCP server's propose_moves writes) for a sandbox folder in %TEMP%\\winhance-e2e\\proposal-sandbox. The app shows
the notice "An assistant proposes 3 changes"; Open shows the review window; one item is unticked; Approve moves the
other two; Undo moves them back. Nothing of the user's is read or changed.

Not run by the agent that wrote it (it takes over the desktop); run with `python tests/e2e/e2e.py cp`.
"""
import datetime
import json
import os
import secrets
import shutil
import time

SANDBOX = os.path.join(os.environ.get('TEMP', r'C:\Temp'), 'winhance-e2e', 'proposal-sandbox')
WINDOW = 'Assistant proposal - Winhance-FS'


def drop_proposal(queue, sandbox):
    """Writes a pending move proposal for a.txt, b.txt and c.txt into sandbox\\sorted, as propose_moves does."""
    now = datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    pid = now.strftime('%Y%m%d-%H%M%S') + '-' + secrets.token_hex(3)
    dest = os.path.join(sandbox, 'sorted')
    changes = [{'number': i + 1, 'kind': 'Move', 'path': os.path.join(sandbox, n), 'to': dest, 'target': os.path.join(dest, n),
                'isFolder': False, 'outcome': 'Pending'} for i, n in enumerate(('a.txt', 'b.txt', 'c.txt'))]
    proposal = {'id': pid, 'kind': 'Move', 'reason': 'Sort the sandbox files (e2e cp)', 'client': 'e2e sweep',
                'createdUtc': now.isoformat().replace('+00:00', 'Z'),
                'expiresUtc': (now + datetime.timedelta(hours=24)).isoformat().replace('+00:00', 'Z'),
                'changes': changes, 'refused': [], 'state': 'Pending'}
    os.makedirs(queue, exist_ok=True)
    tmp = os.path.join(queue, pid + '.json.tmp')
    with open(tmp, 'w', encoding='utf-8') as fh:
        json.dump(proposal, fh, indent=2)
    os.replace(tmp, os.path.join(queue, pid + '.json'))
    return pid


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def win(action, **kw):
        return ui(action, Window=WINDOW, **kw)

    def proposals_cp() -> None:
        queue = os.environ.get('WINHANCE_FS_PROPOSALS', '')
        if not queue or 'winhance-e2e' not in queue.lower():
            check('the sweep has its own proposal queue (WINHANCE_FS_PROPOSALS)', False, queue)
            return
        shutil.rmtree(SANDBOX, ignore_errors=True)
        os.makedirs(os.path.join(SANDBOX, 'sorted'))
        for name in ('a.txt', 'b.txt', 'c.txt'):
            with open(os.path.join(SANDBOX, name), 'w', encoding='utf-8') as fh:
                fh.write(name)
        pid = drop_proposal(queue, SANDBOX)
        proposal_file = os.path.join(queue, pid + '.json')

        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager')
        shown = wait(lambda: ui('texts', Value='^An assistant proposes 3 changes').strip() != '', timeout=90, step=1)
        check('the app shows the notice "An assistant proposes 3 changes" by itself', shown, ui('texts', Value='assistant')[:200])
        check('nothing changed before approval', all(os.path.isfile(os.path.join(SANDBOX, n)) for n in ('a.txt', 'b.txt', 'c.txt'))
              and not os.listdir(os.path.join(SANDBOX, 'sorted')))
        out = ui('invokename', Value='Open notice')
        opened = wait(lambda: 'open' in ui('window', Value=WINDOW), timeout=20, step=0.5)
        check('Open on the notice shows the review window', opened, out)
        if not opened:
            return
        time.sleep(1)
        listed = win('texts', Value=r'proposal-sandbox\\[abc]\.txt$')
        check('the review lists every item with where it goes', listed.count('.txt') >= 3, listed[:300])
        out = win('check', Name='b.txt', Value='off')
        check('an item can be unticked', 'Off' in out, out)
        check('the review says 2 of 3 are ticked', win('texts', Value='2 of 3 ticked$').strip() != '', win('texts', Value='ticked')[:120])
        shot('cp-review')

        out = win('invokename', Value='Approve')
        done = wait(lambda: win('texts', Value='^2 of 2 moved').strip() != '', timeout=30, step=0.5)
        check('Approve runs and says what it did', done, win('texts', Value='moved|Skipped|Failed|Could not')[:200])
        check('exactly the ticked items were moved',
              os.path.isfile(os.path.join(SANDBOX, 'sorted', 'a.txt')) and os.path.isfile(os.path.join(SANDBOX, 'sorted', 'c.txt'))
              and os.path.isfile(os.path.join(SANDBOX, 'b.txt')) and not os.path.exists(os.path.join(SANDBOX, 'sorted', 'b.txt')),
              sorted(os.listdir(SANDBOX)) + sorted(os.listdir(os.path.join(SANDBOX, 'sorted'))))
        with open(proposal_file, encoding='utf-8-sig') as fh:
            data = json.load(fh)
        outcomes = [c.get('outcome') for c in data.get('changes', [])]
        check('the result is written back for proposal_status', data.get('state') == 'Done' and outcomes == ['Done', 'NotTicked', 'Done'],
              [data.get('state'), outcomes])
        shot('cp-approved')

        out = win('invokename', Value='Undo')
        undone = wait(lambda: win('texts', Value='^Undone').strip() != '', timeout=30, step=0.5)
        check('Undo in the review window says it was undone', undone, out)
        check('Undo moved the items back',
              all(os.path.isfile(os.path.join(SANDBOX, n)) for n in ('a.txt', 'b.txt', 'c.txt')) and not os.listdir(os.path.join(SANDBOX, 'sorted')),
              sorted(os.listdir(SANDBOX)))
        with open(proposal_file, encoding='utf-8-sig') as fh:
            check('the proposal is marked undone', json.load(fh).get('state') == 'Undone')
        shot('cp-undone')
        win('invokename', Value='Close')
        closed = wait(lambda: 'closed' in ui('window', Value=WINDOW), timeout=10, step=0.5)
        check('Close closes the review window', closed)
        shutil.rmtree(SANDBOX, ignore_errors=True)

    return [proposals_cp]
