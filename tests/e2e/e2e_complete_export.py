"""Completion before 2.4 (plan H8): Drive Atlas exports a drive as a catalog file and as CSV; Search imports it.

Everything stays in the sweep's own places: the index is the sweep's (WINHANCE_FS_INDEX, see e2e.py), the exports go
to %TEMP%\\winhance-e2e\\exports and the import goes to the sweep's catalog folder (WINHANCE_FS_CATALOGS). Nothing of
the user's is read or changed. The save and open dialogs are the Windows ones: dlg.ps1 types the full path into the
dialog's file name box and presses Save or Open.

Run with `python tests/e2e/e2e.py ce`.
"""
import gzip
import subprocess
import os
import shutil
import time

EXPORTS = os.path.join(os.environ.get('TEMP', r'C:\Temp'), 'winhance-e2e', 'exports')
CATALOG = os.path.join(EXPORTS, 'ce-export.wfscatalog')
CSV = os.path.join(EXPORTS, 'ce-export.csv.gz')


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def texts(pattern):
        return ui('texts', Value=pattern).strip()

    def open_atlas():
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager')
        wait(lambda: 'Forensics' in ui('names', Value='Forensics'), timeout=20, step=0.5)
        ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
        ui('radio', Name='Drive Atlas'); time.sleep(1)
        said = r'read from the index|no search index|search engine|has no drives'
        wait(lambda: texts(said) != '', timeout=120, step=2)
        if 'read from the index' in texts(said):
            return True
        # Run on its own, no earlier section left the sweep's index built: index the sandbox folder only (every
        # drive unticked first, as c1 does), then open the Atlas again.
        os.makedirs(e2e.SB, exist_ok=True)
        with open(os.path.join(e2e.SB, 'ce-sample.txt'), 'w', encoding='utf-8') as fh:
            fh.write('ce export sample')
        ui('tab', Value='Search'); time.sleep(1.5)
        ui('radio', Name='Search file names'); time.sleep(0.5)
        wait(lambda: any(l.startswith('Index drive ') for l in ui('checks').splitlines()), timeout=30, step=1)
        for line in [l for l in ui('checks').splitlines() if l.startswith('Index drive ') and not l.endswith('= Off')]:
            ui('check', Name=line.split(' = ')[0], Value='off')
        if any(l.startswith('Index drive ') and not l.endswith('= Off') for l in ui('checks').splitlines()):
            return False  # never index a real drive
        ui('setnamed', Name='Folder to index', Value=e2e.SB)
        ui('btnname', Value='Add Folder'); time.sleep(1)
        ui('btnname', Value='Build Index')
        wait(lambda: bool(texts(r'^Indexed ')), timeout=120, step=1)
        ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
        ui('radio', Name='Drive Atlas'); time.sleep(1)
        wait(lambda: texts(said) != '', timeout=120, step=2)
        return 'read from the index' in texts(said)

    def save_as(path, title='Save As', button='Save'):
        """Types the full path into Windows' file dialog and presses Save / Open. When that fails the dialog is closed
        (Cancel), so a failed step never leaves the app behind a modal dialog."""
        ok, out = False, ''
        try:
            out = e2e.ps('dlg.ps1', '-Title', title, '-SetText', path, '-Click', button, timeout=60)
            ok = 'clicked' in out
        except Exception as ex:  # noqa: BLE001  (a time-out: recorded as the step's result)
            out = repr(ex)
        finally:
            if not ok:
                try:
                    e2e.ps('dlg.ps1', '-Title', title, '-Close', timeout=30)
                except Exception:  # noqa: BLE001
                    pass
                e2e.close_dialogs()
        return ok, out

    def export_catalog_ce() -> None:
        shutil.rmtree(EXPORTS, ignore_errors=True)
        os.makedirs(EXPORTS, exist_ok=True)
        if not open_atlas():
            check('Drive Atlas has an indexed drive to export (build the sweep index first: mode v15 or the full sweep)', False,
                  texts(r'index|engine')[:160])
            return
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Export this drive as a catalog file')
        ok, out = save_as(CATALOG)
        check('Export catalog asks where to save the .wfscatalog file', ok, out)
        written = wait(lambda: os.path.isfile(CATALOG), timeout=60, step=1)
        check('the catalog file is written', written, CATALOG)
        said = wait(lambda: texts(r'^Exported [\d,]+ files and') != '', timeout=30, step=1)
        check('Drive Atlas says how many files it exported, and where', said, texts(r'Exported|could not')[:200])
        if written:
            with open(CATALOG, 'rb') as fh:
                head = fh.read(8)
            check('the file is a Winhance-FS catalog', head == b'WFSCATX1', head)
        shot('ce-export-catalog')

    def export_csv_ce() -> None:
        if not open_atlas():
            check('Drive Atlas has an indexed drive to export', False, texts(r'index|engine')[:160])
            return
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', "Export this drive's files as CSV")
        ok, out = save_as(CSV)
        check('Export CSV asks where to save the .csv.gz file', ok, out)
        written = wait(lambda: os.path.isfile(CSV), timeout=120, step=1)
        check('the CSV file is written', written, CSV)
        said = wait(lambda: texts(r'^Exported [\d,]+ files of') != '', timeout=30, step=1)
        check('Drive Atlas says how many files it listed', said, texts(r'Exported|could not')[:200])
        if written:
            with gzip.open(CSV, 'rt', encoding='utf-8') as fh:
                header = fh.readline().strip()
                first = fh.readline().strip()
            check('the CSV is gzip with path, size, modified and kind', header == 'path,size,modified,kind' and first.count(',') >= 3,
                  [header, first[:120]])
        shot('ce-export-csv')

    def import_catalog_ce() -> None:
        if not os.path.isfile(CATALOG):
            check('an exported catalog to import (export_catalog_ce runs first)', False, CATALOG)
            return
        def empty_catalogs(folder):
            """Closes the app, removes the catalogs in the sweep's own folder (only there) and starts the app again."""
            if os.path.normcase(folder) != os.path.normcase(os.path.join(os.environ.get('TEMP', r'C:\Temp'), 'winhance-e2e', 'catalogs')):
                return
            subprocess.run(['powershell', '-NoProfile', '-Command',
                            "$p=Get-Process Winhance -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq '" + e2e.EXE + "' }; "
                            "foreach ($x in $p) { [void]$x.CloseMainWindow(); [void]$x.WaitForExit(20000) }"], capture_output=True)
            for name in os.listdir(folder):
                if os.path.splitext(name)[1].lower() in ('.wfscat', '.json', '.lock'):
                    os.remove(os.path.join(folder, name))
            e2e.restart_app()

        def to_search():
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager')
            wait(lambda: 'Forensics' in ui('names', Value='Forensics'), timeout=20, step=0.5)
            out = ui('tab', Value='Search'); time.sleep(1.5)
            return out

        out = to_search()
        check('Search tab selectable', 'selected' in out, out)
        # An earlier run's import stays in the sweep's catalog folder and would show "Catalogued drives" before this
        # one: remove the catalogs there (the sweep's own folder only, never a folder set from outside or the user's)
        # with the app closed, so the list the app reads at start is empty and the check below proves this import.
        # The section's header says how many: "Catalogued drives (0)" is still listed while the section is hidden.
        if texts(r'^Catalogued drives \([1-9]') != '':
            folder = os.environ.get('WINHANCE_FS_CATALOGS', '')
            if os.path.normcase(folder) != os.path.normcase(os.path.join(os.environ.get('TEMP', r'C:\Temp'), 'winhance-e2e', 'catalogs')):
                check("the sweep's own catalog folder is in use (earlier imports can be removed)", False, folder)
                return
            empty_catalogs(folder)
            to_search()
        check('no catalogued drive is listed before the import (an earlier import cannot pass the check below)',
              texts(r'^Catalogued drives \([1-9]') == '', texts(r'Catalogued drives')[:80])
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Import a drive catalog file')
        ok, out = save_as(CATALOG, title='Import a drive catalog', button='Open')
        check('Import catalog asks for the file', ok, out)
        said = wait(lambda: texts(r'^Imported the catalog of') != '', timeout=60, step=1)
        check('Search says the catalog was imported, with its file count', said, texts(r'Imported|Could not')[:200])
        shown = wait(lambda: texts(r'^Catalogued drives \(1\)') != '', timeout=20, step=1)
        check('the imported catalog is listed under Catalogued drives (the only one)', shown, texts(r'Catalogued drives')[:80])
        shot('ce-import-catalog')
        # Leave no catalog behind: in a full sweep the sections after this one search too, and the imported files
        # would show there as extra "(not connected)" rows.
        empty_catalogs(os.environ.get('WINHANCE_FS_CATALOGS', ''))
        to_search()

    return [export_catalog_ce, export_csv_ce, import_catalog_ce]
