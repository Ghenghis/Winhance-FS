"""1.8.0 checks: tabs, path bar, transfers panel and name conflicts, Undo, quick-search hotkey (imported by e2e.py)."""
import os, time, subprocess, ctypes


def install(e2e):
    ui, check, ls, wait, rows, shot, set_panes, write, SB = (
        e2e.ui, e2e.check, e2e.ls, e2e.wait, e2e.rows, e2e.shot, e2e.set_panes, e2e.write, e2e.SB)

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def click(name, timeout=8):
        """Invoke a button by name once it appears (e.g. a conflict choice)."""
        return wait(lambda: 'invoked' in ui('btnname', Value=name), timeout, 0.4)

    def read(p):
        return open(p, encoding='utf-8').read() if os.path.exists(p) else None

    def in_recycle_bin(name, folder):
        out = subprocess.run(['powershell', '-NoProfile', '-Command',
                              "(New-Object -ComObject Shell.Application).NameSpace(10).Items() | ? { $_.Name -eq '" + name + "' } | % { $_.ExtendedProperty('System.Recycle.DeletedFrom') }"],
                             capture_output=True, text=True).stdout.lower()
        return folder.lower() in out

    def press(gesture):
        """Press a global hotkey such as 'Win+Alt+Space' (SendKeys cannot send the Windows key)."""
        vk = {'Ctrl': 0x11, 'Alt': 0x12, 'Shift': 0x10, 'Win': 0x5B, 'Space': 0x20}
        keys = [vk.get(k, ord(k.upper()[0])) for k in gesture.split('+')]
        user32 = ctypes.windll.user32
        for k in keys:
            user32.keybd_event(k, 0, 0, 0)
        time.sleep(0.05)
        for k in reversed(keys):
            user32.keybd_event(k, 0, 2, 0)  # KEYEVENTF_KEYUP

    def browser_v18():
        L, R = os.path.join(SB, 'left'), os.path.join(SB, 'right')
        ui('clicktext', Value='File Browser'); time.sleep(1)
        set_panes(L, R)

        # --- tabs
        before = names('Tab ')
        ui('select', Index=0, Value='sub'); ui('keys', Value='^t'); time.sleep(1.2)
        after = names('Tab ')
        check('Ctrl+T opens a tab in the active pane', len(after) == len(before) + 1, ','.join(after))
        ui('select', Index=0, Value='sub'); ui('keys', Value='{ENTER}'); time.sleep(1.2)
        check('the new tab navigates on its own', 'gamma.txt' in rows(0), ','.join(rows(0)))
        check('the tab is named after its folder', 'Tab sub' in names('Tab '), ','.join(names('Tab ')))
        shot('tabs')
        ui('select', Index=0, Value='gamma.txt'); ui('keys', Value='^{TAB}'); time.sleep(1.2)
        check('Ctrl+Tab switches to the other tab and its folder', 'sub' in rows(0) and 'gamma.txt' not in rows(0), ','.join(rows(0)))
        ui('select', Index=0, Value='sub'); ui('keys', Value='^{TAB}'); time.sleep(1.2)
        ui('select', Index=0, Value='gamma.txt'); ui('keys', Value='^w'); time.sleep(1.2)
        check('Ctrl+W closes the tab', len(names('Tab ')) == len(before) and 'sub' in rows(0), ','.join(names('Tab ')))
        ui('select', Index=0, Value='sub'); ui('keys', Value='^+t'); time.sleep(1.2)
        check('Ctrl+Shift+T reopens the closed tab', len(names('Tab ')) == len(before) + 1 and 'gamma.txt' in rows(0), ','.join(rows(0)))
        ui('select', Index=0, Value='gamma.txt'); ui('keys', Value='^w'); time.sleep(1)
        set_panes(L, R)

        # --- path bar (left pane: C: > Temp > fmtest > left)
        ui('btnname', Value='Folders in left', Index=0); time.sleep(1)
        items = ui('menuitems')
        check('the path-bar arrow lists subfolders', 'sub' in items, items.replace('\n', ','))
        shot('path-bar-folders')
        ui('menu', Value='sub')
        check('picking a subfolder from the arrow opens it', wait(lambda: 'gamma.txt' in rows(0), 6), ','.join(rows(0)))
        out = ui('btnname', Value='Open fmtest', Index=0)
        if out.startswith('NOT FOUND'):
            # A narrow window hides the first folders of a long path; "..." lists them (plan C4).
            ui('btnname', Value='Earlier folders in the path', Index=0); time.sleep(1)
            out = ui('menu', Value='fmtest')
            out = 'invoked' if 'fmtest' in out and not out.startswith('NOT FOUND') else out
        time.sleep(1.2)
        check('clicking a folder in the path bar opens it', 'invoked' in out and {'left', 'right'} <= set(rows(0)), out + ' ' + ','.join(rows(0)))
        set_panes(L, R)

        # --- conflict prompt: Replace sends the old file to the Recycle Bin; Ctrl+Z brings it back
        write(os.path.join(L, 'conflict.txt'), 'new version')
        write(os.path.join(R, 'conflict.txt'), 'old')
        set_panes(L, R)
        ui('select', Index=0, Value='conflict.txt'); ui('keys', Value='{F5}')
        # Checked while the job waits for an answer: a finished job leaves the panel after 6 s by design.
        check('the transfers panel is shown', wait(lambda: 'Transfers' in ui('texts', Value='^Transfers$'), 5))
        check('a name conflict asks in the transfers panel', click('Replace'))
        shot('transfer-conflict-replaced')
        check('Replace puts the new file in place', wait(lambda: read(os.path.join(R, 'conflict.txt')) == 'new version'))
        check('the replaced file is in the Recycle Bin', wait(lambda: in_recycle_bin('conflict.txt', 'fmtest\\right'), 5))
        ui('select', Index=1, Value='conflict.txt'); ui('keys', Value='^z')
        check('Ctrl+Z undoes Replace (old file back)', wait(lambda: read(os.path.join(R, 'conflict.txt')) == 'old', 10), str(read(os.path.join(R, 'conflict.txt'))))

        # Skip leaves both
        ui('select', Index=0, Value='conflict.txt'); ui('keys', Value='{F5}')
        check('Skip keeps the existing file', click('Skip') and wait(lambda: read(os.path.join(R, 'conflict.txt')) == 'old', 3))

        # --- delete, then undo restores from the Recycle Bin
        ui('select', Index=0, Value='conflict.txt'); ui('keys', Value='{DELETE}'); time.sleep(1)
        e2e.ps('msgbox.ps1', '-Title', 'Confirm Delete', '-Button', 'Yes')
        check('delete still goes to the Recycle Bin', wait(lambda: 'conflict.txt' not in ls(L)))
        ui('select', Index=0, Value='sub'); ui('keys', Value='^z')
        check('Ctrl+Z restores a deleted file', wait(lambda: read(os.path.join(L, 'conflict.txt')) == 'new version', 10), ','.join(ls(L)))

        # --- rename + undo
        ui('select', Index=0, Value='conflict.txt'); ui('keys', Value='{F2}'); time.sleep(1)
        e2e.ps('dlg.ps1', '-Title', 'Rename', '-SetText', 'renamed-v18.txt', '-Click', 'Rename')
        check('rename applies', wait(lambda: 'renamed-v18.txt' in ls(L)))
        ui('select', Index=0, Value='sub'); ui('keys', Value='^z')
        check('Ctrl+Z undoes a rename', wait(lambda: 'conflict.txt' in ls(L) and 'renamed-v18.txt' not in ls(L)))

        # --- quick search from anywhere: the browser shows which hotkey was free on this PC
        hint = next((t for t in ui('texts', Value='^Quick search: ').splitlines() if t.strip()), '')
        gesture = hint.replace('Quick search: ', '').strip()
        check('the File Browser shows the quick-search hotkey', gesture != '', hint)
        if gesture:
            press(gesture); time.sleep(1.5)
            opened = wait(lambda: ui('window', Value='Winhance quick search').startswith('open'), 5)
            check(f'{gesture} opens quick search', opened)
        else:
            opened = False
        if opened:
            shot('quick-search')
            subprocess.run(['powershell', '-NoProfile', '-Command', "Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.SendKeys]::SendWait('{ESC}')"])
            check('Esc closes quick search', wait(lambda: 'closed' in ui('window', Value='Winhance quick search'), 5))

    return [browser_v18]
