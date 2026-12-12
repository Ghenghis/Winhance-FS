"""Drive Atlas pages before 2.4 (plan H4, H7, H10, H12): all drives, timeline, problems, pieces of a file.

Run with `python tests/e2e/e2e.py ca`. Nothing here changes the user's files or settings: the problem finders and the
physical view look at a fixture under the sweep's own TEMP folder, and the drive history and timeline readings are the
sweep's own (WINHANCE_DRIVE_WEEKS, WINHANCE_SPACE_TIMELINE_FILE in e2e.py). No fix is pressed (it would ask first).
"""
import os
import re
import time


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait
    fixture = os.path.join(os.environ.get('TEMP', '.'), 'winhance-e2e', 'atlas-problems')

    def texts(pattern):
        out = ui('texts', Value=pattern).strip()
        return out if re.search(pattern, out) else ''

    def names(pattern):
        return [n for n in ui('names', Value='').splitlines() if re.search(pattern, n)]

    def open_atlas(page):
        # In the full sweep the section before may have left another page open (Memory Cleaner, Automatic page).
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2)
        ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
        ui('radio', Name='Drive Atlas'); time.sleep(1)
        ui('radio', Name=page); time.sleep(1)

    def build_fixture():
        os.makedirs(os.path.join(fixture, 'old', 'inner'), exist_ok=True)
        with open(os.path.join(fixture, 'keep.txt'), 'w', encoding='utf-8') as fh:
            fh.write('x' * 300_000)
        open(os.path.join(fixture, 'failed-download.zip'), 'wb').close()
        future = os.path.join(fixture, 'camera.jpg')
        with open(future, 'wb') as fh:
            fh.write(b'x')
        ahead = time.time() + 40 * 86400
        os.utime(future, (ahead, ahead))

    def drives_ca() -> None:
        open_atlas('All drives')
        said = r'drive.*: .* free of .*Fullest'
        shown = wait(lambda: texts(said) != '', timeout=30, step=1)
        check('All drives lists every drive with what is free, fullest first (H4)', shown, texts(r'Fullest|drive')[:160])
        # One row per drive: "G: Google Drive (fixed): 1.29 TB used of 1.86 TB (69%) · 587.99 GB free; +37.23 GB since
        # Thu 10 Dec; ...". The same text is the name of more than one element of a row, and the meter's used part is
        # named by its "used of" text alone (no growth): count each drive's row once and leave the meter out.
        rows = list(dict.fromkeys(names(r'^\S+.* \((fixed|removable)\): .* used of .*%\)')))
        summary = re.search(r'(\d+) drives?:', texts(r'drives?: '))
        count = int(summary.group(1)) if summary else -1
        meters = names(r'^[\d.,]+ \w?B used of .*%\) · ')
        check('each drive shows a meter, used and free space, and its growth or that growth needs an earlier day',
              len(rows) == count and len(meters) > 0 and all(('since' in r) or ('earlier day' in r) for r in rows),
              [f'{count} drives in the summary'] + rows[:4] + meters[:1])
        shares = [int(m.group(1)) for r in rows for m in [re.search(r'\((\d+)\s?%\)', r)] if m]
        check('fullest first', shares == sorted(shares, reverse=True), shares)
        shot('ca-all-drives')

    def timeline_ca() -> None:
        open_atlas('Timeline')
        said = r'Compared .* readings kept|No readings yet|One reading so far'
        shown = wait(lambda: texts(said) != '', timeout=60, step=1)
        check('the Timeline says what it compared, or how it fills when there are no readings yet (H7)', shown, texts(said)[:160])
        shot('ca-timeline')

    def problems_ca() -> None:
        build_fixture()
        open_atlas('Problems')
        ui('setnamed', Name='Folder to look in', Value=fixture); time.sleep(0.5)
        ui('btnname', Value='Find problems')
        found = wait(lambda: texts(r'problem\(s\) found in|No problems found') != '', timeout=60, step=1)
        check('Find problems looks through the folder and says what it found (H10)', found, texts(r'problem|found')[:160])
        groups = names(r'^(Empty folder trees|Empty \(zero-byte\) files|Dates in the future): ')
        check('empty folder trees, empty files and future dates are each listed with an explanation', len(groups) >= 3, groups[:4])
        shot('ca-problems')

    def pieces_ca() -> None:
        build_fixture()
        open_atlas('Pieces of a file')
        ui('setnamed', Name='File to look at', Value=os.path.join(fixture, 'keep.txt')); time.sleep(0.5)
        ui('btnname', Value='Read pieces')
        said = r'^In (one piece|\d+ pieces)|^No pieces of its own'
        shown = wait(lambda: texts(said) != '', timeout=30, step=1)
        check('Pieces of a file says how many pieces the file is in (H12)', shown, texts(said)[:120])
        strip = names(r'^(part of the file|other data or free space)$')
        check('a strip of the drive shows where the pieces lie', len(strip) > 0, strip[:4])
        shot('ca-pieces')
        ui('radio', Name='Kinds of file'); time.sleep(0.5)

    return [drives_ca, timeline_ca, problems_ca, pieces_ca]
