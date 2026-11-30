"""1.9.0 checks: context-menu extras and Copy path, Space Recovery's cleanup suggestions and space map, and the
Duplicates tab's search-index option (imported by e2e.py)."""
import os
import subprocess
import time


def install(e2e):
    ui, check, wait, shot, set_panes, SB = e2e.ui, e2e.check, e2e.wait, e2e.shot, e2e.set_panes, e2e.SB

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def clipboard():
        return subprocess.run(['powershell', '-NoProfile', '-Command', 'Get-Clipboard -Raw'],
                              capture_output=True, text=True).stdout.strip()

    def browser_v19():
        L, R = os.path.join(SB, 'left'), os.path.join(SB, 'right')
        ui('clicktext', Value='File Browser'); time.sleep(1)
        set_panes(L, R)

        wanted = ['Copy path', 'Copy as quoted path', 'Open terminal here', 'Open in VS Code']
        ui('select', Index=0, Value='sub'); ui('keys', Value='+{F10}')
        opened = wait(lambda: all(w in ui('menuitems') for w in wanted), 6, 0.4)
        items = ui('menuitems')
        check('the context menu has Copy path, Open terminal here and Open in VS Code', opened, items.replace('\n', ','))
        shot('context-menu-v19')
        ui('keys', Value='{ESC}'); time.sleep(0.5)

        ui('select', Index=0, Value='sub'); ui('keys', Value='^+c')
        want = os.path.join(L, 'sub').lower()
        copied_ok = wait(lambda: clipboard().lower() == want, 6, 0.4)
        check('Ctrl+Shift+C copies the selected path', copied_ok, clipboard())

    def space_v19():
        ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
        check('Space Recovery offers three sections',
              all(n in names('') for n in ('Analyze drive', 'Cleanup suggestions', 'Space map')))

        ui('radio', Name='Cleanup suggestions'); time.sleep(1)
        out = ui('btnname', Value='Find cleanup suggestions')
        check('the cleanup section has Find suggestions', 'invoked' in out, out)
        found = wait(lambda: ui('texts', Value=r'suggestions, |Nothing to clean up').strip() != '', timeout=120, step=2)
        status = ui('texts', Value=r'suggestions, |Nothing to clean up|Looking')
        check('cleanup suggestions finish with a summary', found, status.replace('\n', ' | '))
        check('nothing is removed without asking', 'Send ticked items to the Recycle Bin' in names('Send '))
        shot('cleanup-suggestions')

        ui('radio', Name='Space map'); time.sleep(1)
        shown = wait(lambda: ui('texts', Value=r'Double-click|search index|search engine').strip() != '', timeout=60, step=2)
        check('the space map shows the indexed drives or says what it needs', shown,
              ui('texts', Value=r'Double-click|search index|search engine').replace('\n', ' | ')[:200])
        check('the space map has its list and Up button', 'Items by size' in names('Items') and 'Up one level' in names('Up '))
        shot('space-map')

        ui('radio', Name='Analyze drive'); time.sleep(1)
        check('Analyze drive brings the drive analysis back', 'Clean Selected' in names('Clean '))

    def duplicates_v19():
        ui('clicktext', Value='Duplicates'); time.sleep(1.2)
        out = ui('check', Name='Use the search index', Value='on')
        check('the Duplicates tab has "Use the search index"', 'On' in out, out)
        ui('setnamed', Name='Folder to add', Value=os.path.join(SB, 'left'))
        ui('btnname', Value='Add'); time.sleep(0.5)
        ui('btnname', Value='Find Duplicates')
        done = wait(lambda: ui('texts', Value=r'^Checked |search index|Scan failed').strip() != '', timeout=90, step=2)
        msg = ui('texts', Value=r'^Checked |search index|Scan failed')
        # A finished scan, or a clear "not in the index" message; a crash or other failure is not a pass.
        good = done and ('Checked ' in msg or 'search index' in msg) and 'Scan failed: Unable' not in msg and 'Exception' not in msg
        check('an index scan finishes with a result or says what it needs', good, msg.replace('\n', ' | ')[:200])
        shot('duplicates-index')
        ui('check', Name='Use the search index', Value='off')

    return [browser_v19, space_v19, duplicates_v19]
