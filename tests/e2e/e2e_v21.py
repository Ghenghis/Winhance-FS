"""2.1 automatic features (Z5-Z9): each one's place in the app is there and readable.

The background parts are covered by unit tests and are switched off during a sweep (see e2e.py), except in the v21
mode, which runs Space watch and lists one found copy so their places can be checked; this mode only checks what a
user sees. It changes nothing: no switch is flipped, so the user's own settings files stay as they are.
"""
import time


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def texts(pattern):
        return ui('texts', Value=pattern).strip()

    def to_file_manager():
        """In the full sweep these run after Memory Cleaner (Advanced Tools): go back to the File Manager first."""
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager')
        wait(lambda: 'Forensics' in ui('names', Value='Forensics'), timeout=20, step=0.5)

    def space_watch_v21() -> None:
        to_file_manager()
        # The service takes its first reading 2 minutes after the app appears: open the page again until it shows.
        def opened():
            ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
            ui('radio', Name='Drive Atlas'); time.sleep(2)
            return texts(r'^Space watch$') != ''
        shown = wait(opened, timeout=240, step=10)
        check('Drive Atlas shows the Space watch block (Z5)', shown, texts(r'^Space watch$')[:80])
        said = texts(r'fills in about|steady|freeing space|learning|Learning')
        check('each fixed drive has a forecast or says it is still learning', said != '', said.replace('\n', ' | ')[:200])
        shot('v21-space-watch')

    def duplicate_watch_v21() -> None:
        to_file_manager()
        out = ui('tab', Value='Duplicates'); time.sleep(1.5)
        check('Duplicates tab selectable', 'selected' in out, out)
        shown = wait(lambda: texts(r'New downloads you already have') != '', timeout=20, step=1)
        check('Duplicate Finder shows "New downloads you already have" (Z6)', shown, texts(r'New downloads you already have')[:80])
        shot('v21-duplicate-watch')

    def deleted_watch_v21() -> None:
        to_file_manager()
        out = ui('tab', Value='Forensics'); time.sleep(1.5)
        check('Forensics tab selectable', 'selected' in out, out)
        ui('radio', Name='Deleted files'); time.sleep(1)
        shown = wait(lambda: texts(r'Recently deleted \(checked automatically\)') != '', timeout=20, step=1)
        check('Deleted files shows "Recently deleted (checked automatically)" (Z8)', shown)
        said = texts(r'Last checked|Not checked yet|No recently deleted files were found')
        check('the list says when it was last checked (or that it has not been yet)', said != '', said.replace('\n', ' | ')[:200])
        shot('v21-recently-deleted')

    def downloads_tidy_v21() -> None:
        to_file_manager()
        ui('clicktext', Value='Smart Organizer'); time.sleep(1.2)
        shown = wait(lambda: texts(r'^Downloads tidy$') != '', timeout=20, step=1)
        check('Smart Organizer shows the Downloads tidy panel (Z9)', shown)
        names = ui('names', Value='Downloads tidy')
        check('the panel has its on/off switch (left as it is)', 'Downloads tidy on or off' in names, names.replace('\n', ' | ')[:200])
        shot('v21-downloads-tidy')

    def drive_catalog_v21() -> None:
        to_file_manager()
        out = ui('tab', Value='Search'); time.sleep(1.5)
        check('Search tab selectable', 'selected' in out, out)
        shown = wait(lambda: texts(r'Catalogued drives') != '', timeout=20, step=1)
        check('Search shows the "Catalogued drives" section (Z7)', shown, texts(r'Catalogued drives')[:80])
        shot('v21-catalogued-drives')

    checks = [duplicate_watch_v21, deleted_watch_v21, downloads_tidy_v21, drive_catalog_v21, space_watch_v21]
    if not getattr(e2e, 'V21_PREPARED', False):
        # Other sweeps (the full one too) keep Space watch off and the duplicate list empty (see e2e.py): what those
        # two checks wait for cannot appear there. The v21 mode runs them.
        print('v21: Space watch and Duplicate watch are checked in the v21 mode only', flush=True)
        checks = [c for c in checks if c not in (duplicate_watch_v21, space_watch_v21)]
    if drive_catalog_v21 in checks and not getattr(e2e, 'V21_CATALOG', False):
        # The section shows only with a catalog; the v21 mode makes one (see e2e.py), other sweeps have none unless a
        # USB drive happens to be plugged in.
        print('v21: no drive catalog was made for this sweep; the Catalogued drives check is left out', flush=True)
        checks.remove(drive_catalog_v21)
    return checks
