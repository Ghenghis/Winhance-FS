"""Search completion (plan D3, D4, D13): one query syntax for names and contents, one search box with the results in
two groups (Names, Inside files), and alerts for saved searches.

Both indexes are the sweep's own (WINHANCE_FS_INDEX and WINHANCE_CONTENT_INDEX, set by e2e.py) and hold only a small
sandbox folder under the sweep folder; every drive is unticked before the name index is built, so no real file can
show in a screenshot. Saved-search alerts are left to the unit tests: a new file is seen through live index updates,
which a sweep does not start (and e2e.py turns the alerts off with WINHANCE_SEARCH_ALERTS=0).
"""
import os
import re
import time

FILES = {
    'invoice march.txt': 'the invoice for march',
    'receipt april.txt': 'a receipt for april',
    'invoice draft.txt': 'an invoice draft',
    'invoice old.md': 'an old invoice',
    'notes.txt': 'nothing here',
}

QUERY = 'invoice OR receipt ext:txt NOT draft'
EXPECTED = {'invoice march.txt', 'receipt april.txt'}


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait
    folder = os.path.join(e2e.SB, 'complete-search')

    def make_folder() -> None:
        os.makedirs(folder, exist_ok=True)
        for name, text in FILES.items():
            with open(os.path.join(folder, name), 'w', encoding='utf-8') as fh:
                fh.write(text)

    def all_rows(list_name):
        """Every row, also those the list has not drawn: in a window of usual size a group shows a few rows, and the
        sweep's inside-files index holds other sweeps' files too, which can come first."""
        out = ui('listall', Name=list_name)
        if out.startswith('NOT FOUND'):
            return []
        return [r for r in out.splitlines() if r.strip()]

    def listed(list_name):
        """The sandbox files a list shows: by full path (an inside-files row is named by it) or by name in a row that
        also shows the sandbox folder, never a same-named file of another folder."""
        def ours(row, name):
            low = row.lower()
            cells = [c.strip() for c in re.split(r' :: | \| ', row)]
            return os.path.join(folder, name).lower() in low or (name in cells and folder.lower() in low)
        return {name for name in FILES if any(ours(r, name) for r in all_rows(list_name))}

    def build_names() -> bool:
        if 'WINHANCE_FS_INDEX' not in os.environ:
            raise SystemExit("e2e_complete_search: refusing to build over the user's own search index")
        ui('radio', Name='Search file names'); time.sleep(0.5)

        def all_off():
            states = [l for l in ui('checks').splitlines() if l.startswith('Index drive ')]
            for l in states:
                if not l.endswith('= Off'):
                    ui('check', Name=l.split(' = ')[0], Value='off')
            return bool(states) and all(l.endswith('= Off') for l in ui('checks').splitlines() if l.startswith('Index drive '))

        unticked = wait(all_off, timeout=30, step=1)
        ui('setnamed', Name='Folder to index', Value=folder)
        ui('btnname', Value='Add Folder'); time.sleep(1)
        if not unticked:
            raise RuntimeError('drives still ticked; not building (would index a real drive)')
        ui('btnname', Value='Build Index')
        return wait(lambda: re.search(r'Indexed \d', ui('texts', Value='Indexed|failed')) is not None, timeout=120, step=1)

    def build_contents() -> bool:
        ui('radio', Name='Search inside files'); time.sleep(1.5)
        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...'); time.sleep(0.5)
        ui('btnname', Value='Build content index')
        return wait(lambda: 'Indexed ' in ui('texts', Value='^Indexed |could not be built'), timeout=120, step=2)

    def combined_cs() -> None:
        make_folder()
        # In the full sweep the section before may have left another page open (the Automatic page).
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2)
        out = ui('tab', Value='Search'); time.sleep(1.5)
        check('Search tab selectable', 'selected' in out, out)
        check('the name index of the sandbox folder is built', build_names(), ui('texts', Value='Indexed|failed')[:200])
        check('the inside-files index of the sandbox folder is built', build_contents(), ui('texts', Value='^Indexed |could not')[:200])

        ui('radio', Name='Search names and inside files'); time.sleep(1)
        ui('setnamed', Name='Search files', Value=QUERY)
        names_ok = wait(lambda: listed('Search results') == EXPECTED, timeout=20, step=0.5)
        check(f'D4: one search box; the Names group lists the matching names for "{QUERY}" (D3 syntax)',
              names_ok, all_rows('Search results')[:5])
        inside_ok = wait(lambda: listed('Files whose contents match') == EXPECTED, timeout=20, step=0.5)
        check('D4: the Inside files group lists the files whose contents match the same query',
              inside_ok, all_rows('Files whose contents match')[:8])
        heads = ui('texts', Value=r'^(Names|Inside files)$')
        check('the two groups have headings', 'Names' in heads and 'Inside files' in heads, heads[:120])
        shot('cs-two-groups')

        ui('radio', Name='Search inside files'); time.sleep(1)
        ui('setnamed', Name='Words to find inside files', Value=QUERY)
        same = wait(lambda: any(n in ui('names', Value=folder[:2]) for n in EXPECTED), timeout=20, step=0.5)
        check('D3: the same query works in the Inside files mode alone', same, ui('texts', Value='file|No indexed')[:160])
        ui('setnamed', Name='Words to find inside files', Value='')
        ui('radio', Name='Search file names'); time.sleep(0.5)
        ui('setnamed', Name='Search files', Value='')

    return [combined_cs]
