"""2.0.0 checks: Forensics > Deleted Files lists files deleted for good; the Activity tab shows what changed
(imported by e2e.py)."""
import os
import time
import uuid


def install(e2e):
    ui, check, wait, shot, SB = e2e.ui, e2e.check, e2e.wait, e2e.shot, e2e.SB

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def status():
        return ui('texts', Value=r'deleted file|No deleted files|Could not read|Reading the file table').strip()

    def forensics_v20():
        out = ui('tab', Value='Forensics'); time.sleep(1.5)
        check('Forensics tab selectable', 'selected' in out, out)
        ui('radio', Name='Deleted files'); time.sleep(1)
        check('the Deleted Files section has its drive list, filter and Recover To',
              'Drive to scan for deleted files' in names('Drive to scan')
              and 'Deleted file name contains' in names('Deleted file')
              and 'Recover To...' in names('Recover To'))
        note = ui('texts', Value='TRIM')
        check('the section explains what SSDs do to deleted files', 'TRIM' in note, note[:200])

        # Files deleted for good (not through the Recycle Bin) are listed by name. Other programs reuse freed
        # drive-table entries within seconds on a busy system drive, so 40 are deleted and some must be listed.
        prefix = f'wfs-e2e-deleted-{uuid.uuid4().hex[:10]}-'
        for n in range(40):
            path = os.path.join(SB, f'{prefix}{n}.txt')
            with open(path, 'wb') as fh:
                fh.write(os.urandom(64 * 1024))
                fh.flush()
                os.fsync(fh.fileno())
        for n in range(40):
            os.remove(os.path.join(SB, f'{prefix}{n}.txt'))

        ui('setnamed', Name='Deleted file name contains', Value=prefix)
        ui('btnname', Value='Find Deleted Files')
        done = wait(lambda: status() != '' and 'Reading the file table' not in status(), timeout=120, step=2)
        msg = status()
        listed = [n for n in names(SB[:3]) if prefix in n]
        check('files deleted for good are found in the drive table with their folder',
              done and 'deleted file(s)' in msg and len(listed) > 0 and all(n.lower().startswith(SB.lower()) for n in listed),
              f'{len(listed)} listed; ' + msg.replace('\n', ' | ')[:240])
        shot('forensics-deleted-files')

    def activity_v20():
        out = ui('tab', Value='Activity'); time.sleep(1.5)
        check('Activity tab selectable', 'selected' in out, out)
        check('the Activity tab has its period, kind and name filters and the list',
              all(n in names('') for n in ('Time period', 'Kind of change', 'Filter activity', 'Recent changes')))
        state = ui('texts', Value=r'^Watching |^Live updates are off')
        if 'Watching' not in state:
            check('without live updates the tab says why', 'Live updates are off' in state, state[:200])
            return
        name = f'wfs-e2e-activity-{uuid.uuid4().hex[:10]}.txt'
        path = os.path.join(SB, name)
        with open(path, 'w', encoding='utf-8') as fh:
            fh.write('hello')
        ui('setnamed', Name='Filter activity', Value=name)
        seen = wait(lambda: any(name in n for n in names(SB[:3])), timeout=30, step=1)
        check('a new file shows up in the feed within seconds', seen, state[:200])
        os.remove(path)
        gone = wait(lambda: 'Deleted' in ui('texts', Value='^Deleted$'), timeout=30, step=1)
        check('deleting it shows up too', gone)
        shot('activity')
        ui('setnamed', Name='Filter activity', Value='')

    return [forensics_v20, activity_v20]
