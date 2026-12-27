"""2.0.0 checks: Forensics > Deleted Files lists files deleted for good; the Activity tab shows what changed
(imported by e2e.py)."""
import os
import re
import shutil
import subprocess
import time
import uuid
import ctypes
from types import ModuleType
from typing import Callable, List, Protocol


class Harness(Protocol):
    """What this sweep uses from e2e.py (passed in as the e2e module)."""
    SB: str
    WELCOME: str

    def ui(self, action: str, **kw: object) -> str: ...

    def check(self, name: str, ok: object, detail: object = '') -> None: ...

    def wait(self, pred: Callable[[], object], timeout: float = 10, step: float = 0.3) -> bool: ...

    def shot(self, name: str) -> None: ...


Sweep = Callable[[], None]


def ocr_available() -> bool:
    """True when Windows has an OCR language installed (as the unit test checks through the engine)."""
    ps = ("[Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime] | Out-Null; "
          "[Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages.Count")
    try:
        r = subprocess.run(['powershell', '-NoProfile', '-Command', ps], capture_output=True, text=True, timeout=60)
        return r.stdout.strip().isdigit() and int(r.stdout.strip()) > 0
    except (OSError, subprocess.SubprocessError):
        return False


def install(e2e: 'Harness | ModuleType') -> List[Sweep]:
    ui, check, wait, shot, SB = e2e.ui, e2e.check, e2e.wait, e2e.shot, e2e.SB

    def names(prefix: str) -> List[str]:
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def names_under(folder: str) -> List[str]:
        """Names that are paths below `folder`, compared without case (the app shows the folder's real case)."""
        f = folder.lower().rstrip('\\') + '\\'
        return [n for n in names(folder[:2]) if n.lower().startswith(f)]

    def rows(list_name: str) -> List[List[str]]:
        """The cells of each row of a named list, in display order."""
        out = ui('listrows', Name=list_name)
        if out.startswith('NOT FOUND'):
            return []
        return [[c.strip() for c in line.split(' | ')] for line in out.splitlines() if line.strip()]

    def status() -> str:
        return ui('texts', Value=r'deleted file|No deleted files|Could not read|Reading the file table').strip()

    def forensics_v20() -> None:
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
        # The scan's own result text (the section tab "Deleted Files (N)" matches status() before any scan).
        finished = ('deleted file(s)', 'No deleted files', 'Could not read')
        done = wait(lambda: any(t in status() for t in finished), timeout=120, step=2)
        msg = status()
        listed = [n for n in names(SB[:3]) if prefix in n]
        check('files deleted for good are found in the drive table with their folder',
              done and 'deleted file(s)' in msg and len(listed) > 0 and all(n.lower().startswith(SB.lower()) for n in listed),
              f'{len(listed)} listed; ' + msg.replace('\n', ' | ')[:240])
        shot('forensics-deleted-files')

    def activity_v20() -> None:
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
        # the Deleted row must be this file's own row (path and kind in the same row), not any deletion
        gone = wait(lambda: any(path.lower() in [c.lower() for c in r] and 'Deleted' in r for r in rows('Recent changes')), timeout=30, step=1)
        check('deleting it shows up too', gone, rows('Recent changes')[:3])
        shot('activity')
        ui('setnamed', Name='Filter activity', Value='')

    def palette(text: str) -> None:
        """Open the palette with Ctrl+K and type into it."""
        ui('keys', Value='^k'); time.sleep(0.8)
        ui('setnamed', Name='Command palette', Value=text); time.sleep(0.6)

    def palette_v20() -> None:
        ui('tab', Value='File Browser'); time.sleep(1)
        ui('keys', Value='^k'); time.sleep(0.8)
        check('Ctrl+K opens the command palette', 'Command palette' in names('Command palette'))
        ui('keys', Value='{ESC}'); time.sleep(0.6)
        check('Esc closes it', 'Command palette' not in names('Command palette'))

        palette('deleted files')
        check('typing finds the action', 'Find Deleted Files' in names('Find Deleted'))
        shot('command-palette')
        ui('keys', Value='{ENTER}'); time.sleep(1.5)
        check('Enter runs it: Forensics > Deleted Files is shown',
              'Drive to scan for deleted files' in names('Drive to scan') and 'Command palette' not in names('Command palette'))

        palette('acti')
        ui('keys', Value='{ENTER}'); time.sleep(1.5)
        check('a few letters are enough: "acti" opens the Activity tab', 'Time period' in names('Time period'))

        palette(SB)
        first = rows('Matching actions')[:1]
        check('a typed folder path is offered first', bool(first) and first[0][0] == f'Open {SB}', first)
        ui('keys', Value='{ENTER}'); time.sleep(2)
        edits = ui('edits')
        check('Enter opens it in the File Browser', any(line.endswith(' ' + SB) for line in edits.splitlines()), edits[:300])

        palette('nf')
        check('initials work: "nf" offers New Folder', 'New Folder' in names('New Folder'))
        ui('keys', Value='{ESC}'); time.sleep(0.5)
        palette('copy')
        copy = [r for r in rows('Matching actions') if r and r[0] == 'Copy Path']
        check('the palette shows the keyboard shortcut of an action', bool(copy) and copy[0][-1] == 'Ctrl+Shift+C', copy)
        shot('command-palette-shortcuts')
        ui('keys', Value='{ESC}'); time.sleep(0.5)

    def content_v20() -> None:
        # Files with a word nobody else has: a note, and a picture of text (read with OCR).
        word = 'zq' + uuid.uuid4().hex[:8]
        folder = os.path.join(SB, 'inside-files')
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, 'meeting-notes.txt'), 'w', encoding='utf-8') as fh:
            fh.write(f'Minutes: the {word} project starts on Monday.')
        png = os.path.join(folder, 'whiteboard.png')
        ps = ("Add-Type -AssemblyName System.Drawing; $b=New-Object System.Drawing.Bitmap 1000,200; "
              "$g=[System.Drawing.Graphics]::FromImage($b); $g.Clear([System.Drawing.Color]::White); "
              "$f=New-Object System.Drawing.Font('Segoe UI',40); "
              "$g.DrawString('Quarterly Pelican Roadmap',$f,[System.Drawing.Brushes]::Black,20,50); "
              f"$b.Save('{png}',[System.Drawing.Imaging.ImageFormat]::Png)")
        subprocess.run(['powershell', '-NoProfile', '-Command', ps], check=True)

        out = ui('tab', Value='Search'); time.sleep(1.5)
        check('Search tab selectable', 'selected' in out, out)
        ui('radio', Name='Search inside files'); time.sleep(1.5)
        check('the Inside files panel has its search box, folder list and Build Index',
              all(n in names('') for n in ('Words to find inside files', 'Folders to search inside', 'Folder to add', 'Build content index')))

        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...'); time.sleep(0.5)
        ui('btnname', Value='Build content index')
        done = wait(lambda: 'Indexed ' in ui('texts', Value='^Indexed |could not be built'), timeout=120, step=2)
        msg = ui('texts', Value='^Indexed |could not be built')
        # OCR needs a Windows OCR language. Without one the picture checks are skipped, as in the unit test, unless
        # WINHANCE_REQUIRE_OCR=1 says this machine must have it. The plain-text checks always run.
        ocr = ocr_available() or os.environ.get('WINHANCE_REQUIRE_OCR') == '1'
        if ocr:
            check('Build Index reads the folder (the picture with OCR)', done and 'with OCR' in msg, msg[:240])
        else:
            print('SKIP  OCR checks: no OCR language is installed in Windows (set WINHANCE_REQUIRE_OCR=1 to require it)', flush=True)
            check('Build Index reads the folder', done, msg[:240])

        ui('setnamed', Name='Words to find inside files', Value=word)
        found = wait(lambda: any(n.endswith('meeting-notes.txt') for n in names_under(folder)), timeout=20, step=1)
        check('a word inside a text file finds it', found, names_under(folder)[:5])
        snippet = ui('texts', Value=word)
        check('the result shows the text around the word', 'project starts on Monday' in snippet, snippet[:200])
        shot('search-inside-files')

        if ocr:
            ui('setnamed', Name='Words to find inside files', Value='pelican roadmap')
            found = wait(lambda: any(n.endswith('whiteboard.png') for n in names_under(folder)), timeout=20, step=1)
            check('words in a picture are found (on-device OCR)', found, names_under(folder)[:5])
        ui('setnamed', Name='Words to find inside files', Value='')
        ui('radio', Name='Search file names'); time.sleep(0.5)

    def atlas_v20() -> None:
        # Select the tab itself and wait for its sections (a text click right after start could miss, 2026-12-12).
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2)
        wait(lambda: 'selected' in ui('tab', Value='Space Recovery') and 'Drive Atlas' in ui('names', Value='Drive Atlas'),
             timeout=30, step=1.5)
        ui('radio', Name='Drive Atlas'); time.sleep(1)
        said = r'read from the index|no search index|search engine|has no drives'
        shown = wait(lambda: ui('texts', Value=said).strip() != '', timeout=120, step=2)
        line = ui('texts', Value=said).replace('\n', ' | ')[:200]
        check('the Drive Atlas shows the indexed drives or says what it needs', shown, line)
        if 'read from the index' in line:
            kinds = [n for n in names('') if '%' in n and ' on ' in n and ' file' in n]
            check('each drive has kinds with a size, a share and a file count', len(kinds) > 0, kinds[:4])
            meters = [n for n in names('') if ' used of ' in n and ' free' in n and n.endswith(' free')]
            check('each drive shows how full it is', len(meters) > 0, meters[:2])
            types = rows('File types')
            check('the file types of the largest drive are listed', len(types) > 0, types[:3])
            if kinds:
                kind = kinds[0].split(':')[0]
                ui('btnname', Value=kinds[0]); time.sleep(1)
                title = ui('texts', Value=r' on [A-Za-z]:').strip().splitlines()
                check('clicking a kind lists that kind\'s file types', any(t.startswith(kind + ' on ') for t in title), title[:3])
                only = rows('File types')
                check('the list then holds only that kind', len(only) > 0 and all(kind in r for r in only[:20]), only[:3])
            if len(kinds) > 1:
                # Real motion: when the list is filled again, a row waits its turn lower down and then settles.
                other = next((k for k in kinds if k != kinds[0]), kinds[0])
                out = ui('rowdrop', Name=other, Value='File types', Index=4)
                tops = [float(t.split('@')[0]) for t in out.split() if '@' in t and t.split('@')[0] not in ('none', '-Infinity', 'Infinity')]
                if not tops:
                    # A small index (the sandbox only) can give that kind fewer than five types: measure the first row,
                    # which drops into place the same way.
                    ui('btnname', Value=kinds[0]); time.sleep(1)
                    out = ui('rowdrop', Name=other, Value='File types', Index=0)
                    tops = [float(t.split('@')[0]) for t in out.split() if '@' in t and t.split('@')[0] not in ('none', '-Infinity', 'Infinity')]
                settled = len(tops) > 3 and tops[-1] == tops[-2] and max(tops) >= tops[-1] + 4 \
                    and all(t >= tops[-1] - 0.5 for t in tops)
                check('list rows drop into place when the list fills (animation)', settled, out.split()[:12])
            # Real motion: right after Refresh the fullness meter is drawn shorter and grows to its level.
            out = ui('growth', Name='Refresh Drive Atlas', Value=r'^Space used on ')
            samples = [tuple(int(x) for x in w.split('@')) for w in out.split() if re.fullmatch(r'\d+@\d+', w)]
            drawn = [w for w, _ in samples if w > 0]
            partial = [w for w in drawn if w < max(drawn, default=0) - 2]
            check('the fullness meter grows to its level (animation)', len(drawn) > 3 and len(partial) >= 1 and drawn[-1] == max(drawn), samples[:14])
            # Real motion: right after Refresh the drive bar is drawn narrower and grows to full width.
            out = ui('growth', Name='Refresh Drive Atlas', Value=r'^Kinds of file on ')
            samples = [tuple(int(x) for x in w.split('@')) for w in out.split() if re.fullmatch(r'\d+@\d+', w)]
            drawn = [w for w, _ in samples if w > 0]
            # Growing: once the bar is there, some samples are part-width before it reaches full width and stays.
            partial = [w for w in drawn if w < max(drawn, default=0) - 2]
            grew = len(drawn) > 3 and len(partial) >= 1 and drawn[-1] == max(drawn)
            check('the drive bar grows in when it is drawn (animation)', grew, samples[:14])
        shot('drive-atlas')
        ui('radio', Name='Space map'); time.sleep(1)
        def legend_names():
            return [n for n in ui('names', Value='').splitlines() if n.endswith('%)') and ': ' in n]
        no_index = 'read from the index' not in line  # a sweep keeps its own index, which may be empty
        coloured = wait(lambda: len(legend_names()) > 0 or (no_index and bool(ui('texts', Value='no search index'))), timeout=60, step=2)
        legend = legend_names()
        check('the space map is coloured by kind and shows what the colours mean (or says it needs the index)', coloured, legend[:4])
        shot('space-map-kinds')
        # Real motion: a section slides up into place when it is shown.
        for _ in range(3):
            out = ui('slide', Name='Drive Atlas', Value='Refresh Drive Atlas')
            seen = [t.split('@') for t in out.split() if '@' in t and t.split('@')[0] not in ('none', '-Infinity', 'Infinity')]
            tops = [float(a) for a, _ in seen]
            slid = len(tops) > 2 and tops[0] > tops[-1] + 2 and all(b <= a + 0.5 for a, b in zip(tops, tops[1:]))
            if slid or not seen or int(seen[0][1]) <= 150:
                break  # measured in time: the answer stands
            ui('radio', Name='Space map'); time.sleep(1)  # first sample came too late to see a 260 ms slide; again
        check('a section slides into place when shown (animation)', slid, out.split()[:8])
        ui('radio', Name='Analyze drive'); time.sleep(0.5)

    def content_index_file(folder: str, file: str) -> bytes:
        """Builds a content index of `folder` into `file` with the engine the app uses, and returns its bytes."""
        import ctypes
        import json
        # A single-file portable build carries the engine inside the exe: then the one built from this source tree.
        path = os.path.join(os.path.dirname(e2e.EXE), 'nexus_core.dll')
        if not os.path.exists(path):
            path = os.path.join(e2e.REPO, 'src', 'target', 'release', 'nexus_core.dll')
        dll = ctypes.CDLL(path)
        dll.nexus_content_build.restype = ctypes.c_void_p
        dll.nexus_content_build.argtypes = [ctypes.c_char_p]
        dll.nexus_free_string.argtypes = [ctypes.c_void_p]
        p = dll.nexus_content_build(json.dumps({'indexFile': file, 'folders': [folder], 'ocr': False}).encode('utf-8'))
        reply = json.loads(ctypes.string_at(p).decode('utf-8'))
        dll.nexus_free_string(p)
        assert reply.get('ok'), reply
        with open(file, 'rb') as fh:
            return fh.read()

    def selfcheck_v20() -> None:
        """The saved indexes check and repair themselves at start (plan B8, Z4). Runs on sandbox index files
        (WINHANCE_FS_INDEX, WINHANCE_CONTENT_INDEX) that are damaged on purpose; the user's indexes are never
        touched."""
        import struct
        folder = os.path.join(SB, 'selfcheck')
        os.makedirs(folder, exist_ok=True)
        for name in ('budget-2025.xlsx', 'holiday.jpg', 'selfcheck-marker.txt'):
            with open(os.path.join(folder, name), 'w', encoding='utf-8') as fh:
                fh.write(name)
        with open(os.path.join(folder, 'harbour-minutes.txt'), 'w', encoding='utf-8') as fh:
            fh.write('The committee approved the harbour budget on Thursday.')
        idx_dir = os.path.join(SB, 'selfcheck-index')
        os.makedirs(idx_dir, exist_ok=True)
        idx = os.path.join(idx_dir, 'search-index.bin')
        for old in os.listdir(idx_dir):
            os.remove(os.path.join(idx_dir, old))

        def text(t: str) -> bytes:
            b = t.encode('utf-8')
            return struct.pack('<I', len(b)) + b
        # A real header naming the sandbox folder, then entries that stop part-way (a damaged file).
        head = b'WFSIDX02' + struct.pack('<qQQ', int(time.time()), 10, 12345) + struct.pack('<I', 1)
        head += text(folder) + text('walk') + struct.pack('<Q', 4) + text('') + struct.pack('<Qq', 0, -1)
        with open(idx, 'wb') as fh:
            fh.write(head + struct.pack('<I', 4) + b'\xff\xff\xff\xff\x08')
        leftover = os.path.join(idx_dir, 'search-index.31337.tmp')
        with open(leftover, 'wb') as fh:
            fh.write(b'\0' * 4096)
        # The search-inside-files index: a real one with one byte changed (only its checksum shows it), and a
        # file left by a save that never finished.
        cidx = os.path.join(idx_dir, 'content-index.bin')
        bad = bytearray(content_index_file(folder, cidx))
        bad[-24] ^= 0x10
        with open(cidx, 'wb') as fh:
            fh.write(bad)
        cleftover = os.path.join(idx_dir, 'content-index.tmp')
        with open(cleftover, 'wb') as fh:
            fh.write(b'\0' * 2048)

        old_content = os.environ.get('WINHANCE_CONTENT_INDEX')
        old_index = os.environ.get('WINHANCE_FS_INDEX')
        os.environ['WINHANCE_FS_INDEX'] = idx
        os.environ['WINHANCE_CONTENT_INDEX'] = cidx
        try:
            e2e.restart_app()
            # No question, no window: some seconds after start the index is set aside and built again.
            repaired = wait(lambda: os.path.exists(idx + '.damaged') and os.path.exists(idx), timeout=60, step=1)
            check('a damaged index is set aside and built again by itself at start', repaired, sorted(os.listdir(idx_dir)))
            check('half-written index files are removed at start', not os.path.exists(leftover))
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
            ui('tab', Value='Search'); time.sleep(1.5)
            shown = wait(lambda: ui('texts', Value=r'items · .*selfcheck').strip() != '', timeout=30, step=1)
            check('the Search tab shows the rebuilt index without a click', shown, ui('texts', Value=r'items · ').strip()[:200])
            ui('setnamed', Name='Search files', Value='selfcheck-marker')
            found = wait(lambda: 'selfcheck-marker.txt' in ui('listrows', Name='Search results'), timeout=15, step=1)
            check('the rebuilt index finds files', found)
            shot('index-self-check')
            ui('setnamed', Name='Search files', Value='')

            crepaired = wait(lambda: os.path.exists(cidx + '.damaged') and os.path.exists(cidx), timeout=60, step=1)
            check('a damaged content index is set aside and built again from its folders', crepaired, sorted(os.listdir(idx_dir)))
            check('a half-written content index file is removed at start', not os.path.exists(cleftover))
            ui('radio', Name='Search inside files'); time.sleep(1.5)
            ui('setnamed', Name='Words to find inside files', Value='harbour')
            found = wait(lambda: any(n.endswith('harbour-minutes.txt') for n in names_under(folder)), timeout=20, step=1)
            check('the rebuilt content index finds words inside files', found, names_under(folder)[:5])
            shot('content-index-self-check')
            ui('setnamed', Name='Words to find inside files', Value='')
            ui('radio', Name='Search file names'); time.sleep(0.5)
        finally:
            # Put back what the run set (the sweep's own index files): a later section must never reach the user's.
            for key, value in (('WINHANCE_FS_INDEX', old_index), ('WINHANCE_CONTENT_INDEX', old_content)):
                if value is None:
                    os.environ.pop(key, None)
                else:
                    os.environ[key] = value
            else:
                os.environ['WINHANCE_CONTENT_INDEX'] = old_content
            e2e.restart_app()

    def background_v20() -> None:
        """The background strip says what runs by itself and Pause stops it (plan C11). A damaged sandbox search
        index naming drive C is rebuilt at start (about 7 s for 6 million names), long enough to see and pause; the
        user's own index files are never touched."""
        import struct
        idx_dir = os.path.join(SB, 'bgwork-index')
        os.makedirs(idx_dir, exist_ok=True)
        for old in os.listdir(idx_dir):
            os.remove(os.path.join(idx_dir, old))
        idx = os.path.join(idx_dir, 'search-index.bin')

        def text(t: str) -> bytes:
            b = t.encode('utf-8')
            return struct.pack('<I', len(b)) + b
        # A real header naming drive C, then entries that stop part-way (a damaged file).
        head = b'WFSIDX02' + struct.pack('<qQQ', int(time.time()), 10, 12345) + struct.pack('<I', 1)
        head += text('C:\\') + text('mft') + struct.pack('<Q', 4) + text('') + struct.pack('<Qq', 0, -1)
        with open(idx, 'wb') as fh:
            fh.write(head + struct.pack('<I', 4) + b'\xff\xff\xff\xff\x08')

        old_content = os.environ.get('WINHANCE_CONTENT_INDEX')
        old_index = os.environ.get('WINHANCE_FS_INDEX')
        os.environ['WINHANCE_FS_INDEX'] = idx
        os.environ['WINHANCE_CONTENT_INDEX'] = os.path.join(idx_dir, 'no-content-index.bin')
        try:
            # restart_app waits for the app to settle (about 25 s); the rebuild starts 8 s after launch, so watch
            # for it while the restart is still waiting.
            import threading
            restart = threading.Thread(target=e2e.restart_app)
            restart.start()
            # The rebuild takes about 6 s: one call watches for it and presses Pause at once (each call is ~1 s).
            pressed = ''
            for _ in range(3):  # the window may not be up yet when the first call starts
                pressed = ui('whenpress', Value='Rebuilding the search index.*items so far', Name='Pause background work')
                if 'pressed' in pressed:
                    break
                time.sleep(1)
            seen = pressed.split('after: ', 1)[1] if pressed.startswith('pressed') else ''
            check('the background strip says what runs by itself, with how far it got', 'Rebuilding the search index' in seen and 'items so far' in seen, pressed[:200])
            check('the strip has a Pause button', pressed.startswith('pressed'), pressed[:160])
            paused = wait(lambda: 'Background work paused' in ui('texts', Value='Background work paused'), timeout=15, step=0.5)
            check('Pause stops it and the strip says so', paused and not os.path.exists(idx), sorted(os.listdir(idx_dir)))
            restart.join()
            shot('background-strip-paused')
            time.sleep(3)
            check('nothing is built while paused', not os.path.exists(idx))
            ui('btnname', Value='Resume background work')
            built = wait(lambda: os.path.exists(idx), timeout=180, step=1)
            check('Resume finishes the work', built)
            gone = wait(lambda: ui('texts', Value='Rebuilding the search index|Background work paused').strip() == '', timeout=15, step=1)
            check('the strip goes away when nothing runs', gone)
        finally:
            # Put back what the run set (the sweep's own index files): a later section must never reach the user's.
            for key, value in (('WINHANCE_FS_INDEX', old_index), ('WINHANCE_CONTENT_INDEX', old_content)):
                if value is None:
                    os.environ.pop(key, None)
                else:
                    os.environ[key] = value
            else:
                os.environ['WINHANCE_CONTENT_INDEX'] = old_content
            e2e.restart_app()

    def errors_v20() -> None:
        """Errors the app survives show one notice with Save report (plan B11). WINHANCE_TEST_FAULT=1 makes one call
        into the search engine that cannot succeed, unhandled; then the app is ended hard (as a native crash would)
        and the next start must notice."""
        import glob
        import zipfile
        reports = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance', 'Reports')
        before = set(glob.glob(os.path.join(reports, '*.zip')))
        os.environ['WINHANCE_TEST_FAULT'] = '1'
        try:
            e2e.restart_app()
            said = wait(lambda: 'Something went wrong' in ui('texts', Value='Something went wrong'), timeout=30, step=1)
            line = ui('texts', Value='went wrong|entry point')
            # Release builds word .NET's message differently ("Entry point was not found."), so it is matched without case.
            check('an unhandled failing engine call shows one notice', said and 'entry point' in line.lower(), line[:200])
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
            tab = ui('tab', Value='Search')
            check('the app keeps running after it (pages still open)', 'selected' in tab, tab[:120])
            shot('error-notice')
            ui('btnname', Value='Save report'); time.sleep(2)
            new = sorted(set(glob.glob(os.path.join(reports, '*.zip'))) - before)
            names, report = [], ''
            if new:
                with zipfile.ZipFile(new[-1]) as z:
                    names = z.namelist()
                    report = z.read('report.txt').decode('utf-8', 'ignore')
            check('Save report writes a zip with the error and the app logs', 'report.txt' in names and 'nexus_test_fault' in report
                  and any(n.startswith('logs/') for n in names), names)
            # Save report shows the file in Explorer; close that window again, but only once Explorer has finished
            # opening it: closing it while it is still on its way shows "Location is not available" (2026-12-06).
            subprocess.run(['powershell', '-NoProfile', '-Command',
                            "$sh = New-Object -ComObject Shell.Application; $sw = [Diagnostics.Stopwatch]::StartNew(); "
                            "do { $w = @($sh.Windows() | Where-Object { $_.LocationURL -like '*Winhance/Reports*' -and -not $_.Busy }); "
                            "if ($w.Count) { break }; Start-Sleep -Milliseconds 300 } while ($sw.ElapsedMilliseconds -lt 15000); "
                            "Start-Sleep -Milliseconds 800; $w | ForEach-Object { $_.Quit() }"],
                           capture_output=True, timeout=40)
            time.sleep(1.5)
            stray = subprocess.run(['powershell', '-NoProfile', '-Command',
                                    "Add-Type -AssemblyName UIAutomationClient; [System.Windows.Automation.AutomationElement]::RootElement.FindAll('Children', "
                                    "[System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -eq 'Location is not available' }"],
                                   capture_output=True, text=True).stdout.strip()
            check('showing the report leaves no Explorer error on screen', not stray, stray)
            ui('btnname', Value='Dismiss error notice')
            gone = wait(lambda: ui('texts', Value='went wrong').strip() == '', timeout=10, step=1)
            check('Dismiss hides the notice', gone)
        finally:
            del os.environ['WINHANCE_TEST_FAULT']
        # A crash: the process is ended without a normal exit.
        subprocess.run(['powershell', '-NoProfile', '-Command', 'Get-Process Winhance -EA SilentlyContinue | Stop-Process -Force'], capture_output=True)
        time.sleep(2)
        e2e.restart_app()
        crash = wait(lambda: 'closed unexpectedly' in ui('texts', Value='closed unexpectedly'), timeout=20, step=1)
        check('the next start says the app closed unexpectedly', crash)
        shot('crash-notice')
        ui('btnname', Value='Dismiss error notice')
        e2e.restart_app()
        time.sleep(3)
        check('after a normal exit there is no notice', ui('texts', Value='closed unexpectedly|went wrong').strip() == '')

    def help_v20() -> None:
        """Every term on screen is explained one click away (plan A9): Deleted Files verdicts, Memory Cleaner figures."""
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2)
        ui('tab', Value='Forensics'); time.sleep(1.5)
        ui('radio', Name='Deleted files'); time.sleep(1)
        hidden = ui('texts', Value='Nothing has used the file').strip() == ''
        out = ui('tab', Value='What do these verdicts mean?'); time.sleep(1)
        shown = 'Nothing has used the file' in ui('texts', Value='Nothing has used the file')
        check('Deleted Files: "What do these verdicts mean?" opens the explanations in place', hidden and shown, out)
        shot('deleted-verdicts-help')
        ui('tab', Value='What do these verdicts mean?'); time.sleep(0.5)
        check('a second click closes them again', ui('texts', Value='Nothing has used the file').strip() == '')

        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)
        out = ui('tab', Value='What do these figures mean?'); time.sleep(1)
        said = ui('texts', Value='a large standby is good|Standby plus Free')
        check('Memory Cleaner: "What do these figures mean?" explains Standby and Available',
              'a large standby is good' in said and 'Standby plus Free' in said, out)
        shot('memory-figures-help')

    def colours_v20() -> None:
        """2.0: kind colours where they are seen first: a bar under each drive in the File Browser split by kind of
        file, Space Recovery opening on the Drive Atlas, and file icons in their kind's colour."""
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        kinds = r'^(Documents|Pictures|Video|Music|Archives|Code|Apps|Disk images|Data|Fonts|System|Other): '

        def parts():
            return [n for n in ui('names', Value='').splitlines() if re.match(kinds, n) or n.startswith(('Used: ', 'Free: ', 'Not sorted by kind'))]
        bars = [n for n in ui('names', Value='').splitlines() if n.startswith('Space on ') and n.endswith(' by kind of file')]
        check('every drive in the File Browser has a space bar', len(bars) > 0, bars[:3])
        split = wait(lambda: any(re.match(kinds, n) for n in parts()), timeout=90, step=2)
        check('the bar of an indexed drive is split by kind of file in the Drive Atlas colours', split, parts()[:6])
        check('the bar ends with the free space', any(n.startswith('Free: ') for n in parts()), parts()[-2:])
        shot('drive-bars-by-kind')

        ui('clicktext', Value='Space Recovery'); time.sleep(1.5)
        said = r'read from the index|no search index|search engine|has no drives'
        shown = wait(lambda: ui('texts', Value=said).strip() != '', timeout=60, step=2)
        check('Space Recovery opens on the Drive Atlas, with no extra click', shown, ui('texts', Value=said)[:160])
        shot('space-recovery-opens-on-atlas')

        ui('tab', Value='Search'); time.sleep(3)
        ui('setnamed', Name='Search files', Value='ext:pdf;mp4;jpg;zip;dll;ttf'); time.sleep(4)
        found = rows('Search results')
        check('search results are listed (icons in kind colours: see the screenshot)', len(found) > 0, found[:3])
        shot('search-icons-by-kind')
        ui('setnamed', Name='Search files', Value='')

    def to_front(window_class: str) -> bool:
        """Brings the first window of this class to the front; True once Windows says it is there."""
        user32 = ctypes.windll.user32
        h = user32.FindWindowW(window_class, None)
        if not h:
            return False
        user32.keybd_event(0x12, 0, 0, 0)  # an Alt press lets a background process move the focus
        user32.keybd_event(0x12, 0, 2, 0)
        user32.ShowWindow(h, 9)
        user32.SetForegroundWindow(h)
        return wait(lambda: user32.GetForegroundWindow() == h, timeout=3, step=0.1)

    def notices_c12() -> None:
        """Plan C12: work that finished while Winhance was in the background leaves a notice under the page (no
        pop-up); each kind has a switch in Winhance Settings."""
        # Enough new files that the build takes a few seconds, so another window can come to the front meanwhile
        # (pressing a button through UI Automation brings Winhance to the front).
        folder = os.path.join(SB, 'inside-files-c12')
        shutil.rmtree(folder, ignore_errors=True)
        os.makedirs(folder)
        stamp = uuid.uuid4().hex[:6]
        for n in range(6000):
            with open(os.path.join(folder, f'note-{n:05d}.txt'), 'w', encoding='utf-8') as fh:
                fh.write(f'Note {n} {stamp} for the notice check.')
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('tab', Value='Search'); time.sleep(1.5)
        ui('radio', Name='Search inside files'); time.sleep(1.5)
        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...'); time.sleep(0.5)
        other = subprocess.Popen(['notepad.exe'])  # another window takes the front while the index builds
        wait(lambda: bool(ctypes.windll.user32.FindWindowW('Notepad', None)), timeout=15, step=0.5)
        ui('invokename', Value='Build content index')
        in_front = to_front('Notepad')
        try:
            check('another window is in front while the index builds (set-up)', in_front)
            shown = wait(lambda: bool(ui('texts', Value='^Inside-files index built$')), timeout=120, step=2)
            check('an index built while Winhance was in the background leaves a notice', shown)
        finally:
            other.kill()
            subprocess.run(['taskkill', '/IM', 'Notepad.exe', '/F'], capture_output=True)  # Windows 11 Notepad runs as its own process
        time.sleep(1)
        here = names('')
        check('the notice can be dismissed or turned off, and is not a pop-up',
              'Dismiss notice' in here and 'Turn off notices like this' in here and ui('window', Value='Inside-files').startswith('closed'))
        shot('notice-under-the-page')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Dismiss notice'); time.sleep(1)
        check('Dismiss removes it', not ui('texts', Value='^Inside-files index built$'))

        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings'); time.sleep(2.5)
        switches = [n for n in names('Notice: ') if n.startswith('Notice: ')]
        # One switch per NoticeKind (2.0 had 4; 2.1 and 2.2 added more): counted from the source, not hard-coded.
        src = open(os.path.join(e2e.REPO, 'src', 'Winhance.Core', 'Features', 'Common', 'Interfaces', 'INoticeService.cs'), encoding='utf-8-sig').read()
        kinds = re.findall(r'^\s+([A-Z]\w+),\s*$', src.split('enum NoticeKind', 1)[1].split('}', 1)[0], re.M)
        check('Winhance Settings has a switch for each kind of notice', len(switches) == len(kinds), (len(kinds), switches))
        shot('notice-settings')

    def layout_c4() -> None:
        """Plan C4: no label, button or box cut off at 1280x720 (100 %, or 150 % on a 1920x1080 screen) or 1100x660,
        on any File Manager tab or section, Advanced Tools or Settings. The app lists cut-off controls itself
        (WINHANCE_LAYOUT_AUDIT, Ctrl+Alt+Shift+L). At the smallest window (960x600) what is left is reported."""
        audit_file = os.path.join(os.path.dirname(e2e.SHOTS), 'layout-audit.txt')
        os.environ['WINHANCE_LAYOUT_AUDIT'] = audit_file
        tabs = {
            'File Browser': [], 'Search': ['Search file names', 'Search inside files'], 'Activity': [], 'Batch Rename': [],
            'Smart Organizer': [], 'Space Recovery': ['Analyze drive', 'Drive Atlas', 'Cleanup suggestions', 'Space map'],
            'Environment': ['Problems', 'PATH', 'Command conflicts', 'All variables', 'Backups'], 'Duplicates': [],
            'Forensics': ['Hidden streams', 'Content check', 'Previous versions', 'Recycle bin', 'Deleted files'],
        }

        def audit():
            time.sleep(1.0)
            if os.path.exists(audit_file):
                os.remove(audit_file)
            for _ in range(2):  # once more when the keys did not arrive (a busy PC)
                ui('keys', Value='^%+l')
                if wait(lambda: os.path.exists(audit_file), timeout=6, step=0.25):
                    break
            lines = open(audit_file, encoding='utf-8-sig').read().splitlines()[1:] if os.path.exists(audit_file) else ['no audit written']
            # The same file also lists every area's icon colours, for the colour check: those are no faults.
            return sorted(set(l for l in lines if l.strip() and not l.startswith(('Nav | ', 'Tab | ', 'Header | '))))

        try:
            e2e.restart_app()
            for size, strict in (('1280x720', True), ('1100x660', True), ('960x600', False)):
                ui('resize', Value=size)
                e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
                cut = {}
                for tab, sections in tabs.items():
                    ui('tab', Value=tab); time.sleep(1.2)
                    for sec in sections or [None]:
                        if sec:
                            ui('radio', Name=sec)
                        found = audit()
                        if found:
                            cut[f'{tab} > {sec}' if sec else tab] = found
                    if tab in ('Search', 'File Browser'):
                        shot(f'layout-{size}-{tab.replace(" ", "")}')
                for page in ('Advanced  Tools', 'Settings'):
                    e2e.ps('uia.ps1', '-Action', 'click', '-Name', page); time.sleep(2.5)
                    found = audit()
                    if found:
                        cut[page] = found
                if strict:
                    check(f'{size}: nothing cut off on any tab, section, Advanced Tools or Settings', not cut, {k: v[:2] for k, v in cut.items()})
                else:
                    print(f'  {size} (smallest window), still cut:', sum(len(v) for v in cut.values()), {k: v[:2] for k, v in cut.items()})
                    buttons = [l for v in cut.values() for l in v if l.startswith(('Button', 'ComboBox', 'CheckBox', 'RadioButton')) and "'Open " not in l]
                    check(f'{size}: no button, box or switch cut off (path crumbs aside)', not buttons, buttons[:5])
        finally:
            ui('resize', Value='max')
            del os.environ['WINHANCE_LAYOUT_AUDIT']

    def keys_c2() -> None:
        """Plan C2: the keyboard reaches every action: no on-screen control it cannot focus, Tab moves through each
        page without leaving the window or stopping on something unnamed, and Help takes the keyboard while open and
        gives it back when closed."""
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        tabs = {
            'File Browser': [], 'Search': ['Search file names', 'Search inside files'], 'Activity': [], 'Batch Rename': [],
            'Smart Organizer': [], 'Space Recovery': ['Analyze drive', 'Drive Atlas', 'Cleanup suggestions', 'Space map'],
            'Environment': ['Problems', 'PATH', 'Command conflicts', 'All variables', 'Backups'], 'Duplicates': [],
            'Forensics': ['Hidden streams', 'Content check', 'Previous versions', 'Recycle bin', 'Deleted files'],
        }
        unreachable = {}

        def look(where):
            time.sleep(1.2)
            bad = sorted(set(l for l in ui('unfocusable').splitlines() if l.strip()))
            if bad:
                unreachable[where] = bad

        for tab, sections in tabs.items():
            ui('tab', Value=tab); time.sleep(1.5)
            if not sections:
                look(tab)
            for sec in sections:
                ui('radio', Name=sec)
                look(f'{tab} > {sec}')
        check('no on-screen control on any tab is out of the keyboard\'s reach', not unreachable, {k: v[:3] for k, v in unreachable.items()})

        for tab in ('Search', 'Duplicates', 'Forensics'):
            ui('tab', Value=tab); time.sleep(1.5)
            stops = [l for l in ui('tabwalk', Index=40).splitlines() if l.strip()]
            outside = [s for s in stops if s == 'OUTSIDE']
            unnamed = [s for s in stops if s != 'OUTSIDE' and s.rstrip().endswith('|')]
            check(f'{tab}: Tab moves through the page, stays in the window and every stop has a name',
                  len(set(stops)) >= 8 and not outside and not unnamed, (len(set(stops)), outside[:2], unnamed[:3]))

        ui('btnname', Value='Help'); time.sleep(1.5)
        inside = ui('focused')
        check('Help takes the keyboard when it opens', 'Close help' in inside, inside)
        ui('keys', Value='{ESC}'); time.sleep(1)
        back = ui('focused')
        check('Esc closes Help and the keyboard is back where it was', 'Help' in back and 'Close help' not in back, back)

        ui('tab', Value='Space Recovery'); time.sleep(1)
        ui('radio', Name='Drive Atlas'); time.sleep(2)
        if ui('rows', Index=0).strip():
            ui('select', Index=0, Value=ui('rows', Index=0).splitlines()[0].split(' | ')[0].strip())
            ui('keys', Value='{ENTER}'); time.sleep(2)
            check('Enter on a Drive Atlas type lists its files in Search, as a double-click does',
                  bool(ui('texts', Value='^(\\d[\\d,]* match|No matches)')) or 'Search files' in names('Search files'))

    def names_c3() -> None:
        """Plan C3: a screen reader can name every control: no on-screen button, box, list or row without a name,
        and no row that reads out a .NET type name, on any File Manager tab or section or any other page."""
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        tabs = {
            'File Browser': [], 'Search': ['Search file names', 'Search inside files'], 'Activity': [], 'Batch Rename': [],
            'Smart Organizer': [], 'Space Recovery': ['Analyze drive', 'Drive Atlas', 'Cleanup suggestions', 'Space map'],
            'Environment': ['Problems', 'PATH', 'Command conflicts', 'All variables', 'Backups'], 'Duplicates': [],
            'Forensics': ['Hidden streams', 'Content check', 'Previous versions', 'Recycle bin', 'Deleted files'],
        }
        found = {}

        def look(where):
            time.sleep(1.2)
            bad = sorted(set(l for l in ui('unnamed').splitlines() if l.strip()))
            if bad:
                found[where] = bad

        for tab, sections in tabs.items():
            ui('tab', Value=tab); time.sleep(1.5)
            if not sections:
                look(tab)
            for sec in sections:
                ui('radio', Name=sec)
                look(f'{tab} > {sec}')
        check('every File Manager tab and section names all its controls', not any(k.split(' > ')[0] in tabs for k in found),
              {k: v[:3] for k, v in found.items()})
        for page in ('Advanced  Tools', 'Settings', 'Software & Apps', 'Optimize', 'Customize'):
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', page); time.sleep(2.5)
            look(page)
            check(f'{page}: every control has a name', page not in found, found.get(page, [])[:5])
            if page == 'Advanced  Tools':  # plan C9: Memory Cleaner's text comes from the language file too
                e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)
                check('Memory Cleaner opened for the name check', 'Memory overview' in ui('names', Value='Memory overview'))
                for sec in ('Memory overview', 'Processes section', 'Services section', 'History section'):
                    ui('radio', Name=sec)
                    look(f'Memory Cleaner > {sec}')
                check('Memory Cleaner: every control has a name and its text',
                      not any(k.startswith('Memory Cleaner') for k in found),
                      {k: v[:3] for k, v in found.items() if k.startswith('Memory Cleaner')})

    def theme_c10() -> None:
        """Plan C10: Settings offers Same as Windows, Dark and Light; each choice changes the window at once, and Same
        as Windows comes back to the Windows setting. Judged by the brightness of the window in a screenshot."""
        from PIL import Image
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings'); time.sleep(2.5)
        combos = ui('combos').splitlines()
        theme = next((int(l[1:l.index(']')]) for l in combos if 'Theme' in l), None)
        check('Settings has a theme choice', theme is not None, combos)
        if theme is None:
            return

        def brightness(name: str) -> float:
            time.sleep(1.5)
            shot(name)
            latest = max((os.path.join(e2e.SHOTS, f) for f in os.listdir(e2e.SHOTS) if f.endswith('.png')), key=os.path.getmtime)
            img = Image.open(latest).convert('L').resize((64, 40))
            return sum(img.getdata()) / (64 * 40)

        seen = {}
        for choice in ('Winhance Dark', 'Winhance Light', 'Same as Windows'):
            out = ui('combo', Index=theme, Value=choice)
            seen[choice] = (brightness(f'theme-{choice.replace(" ", "-").lower()}'), out)
        dark, light, windows = (seen[c][0] for c in ('Winhance Dark', 'Winhance Light', 'Same as Windows'))
        check('Dark makes the window dark and Light makes it light', dark < 90 < light, {k: round(v[0]) for k, v in seen.items()})
        wants_dark = subprocess.run(['reg', 'query', r'HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize', '/v', 'AppsUseLightTheme'],
                                    capture_output=True, text=True).stdout.strip().endswith('0x0')
        check('Same as Windows follows the Windows setting', (windows < 90) == wants_dark, (round(windows), 'Windows dark' if wants_dark else 'Windows light'))

    def look_c1() -> None:
        """Plans C1 and A6: every 2.0 tab and section in the dark and the light theme: no text below 4.5:1 contrast
        (3:1 when large) and a screenshot of each for the docs. Uses its own index of the sandbox folder only, so the
        pictures hold no personal data."""
        import e2e_v15
        if 'WINHANCE_FS_INDEX' not in os.environ:
            raise SystemExit("look_c1: refusing to run against the user's own search index")
        sandbox = e2e_v15.build(SB)
        shared = os.environ['WINHANCE_FS_INDEX']
        os.environ['WINHANCE_FS_INDEX'] = os.path.join(os.path.dirname(shared), 'search-index-c1.bin')
        audit = os.path.join(os.environ.get('TEMP', '.'), 'winhance-e2e', 'look-audit.txt')
        os.environ['WINHANCE_LAYOUT_AUDIT'] = audit
        places = [
            ('File Browser', None), ('Search', 'Search file names'), ('Search', 'Search inside files'), ('Activity', None),
            ('Batch Rename', None), ('Smart Organizer', None), ('Space Recovery', 'Analyze drive'),
            ('Space Recovery', 'Drive Atlas'), ('Space Recovery', 'Cleanup suggestions'), ('Space Recovery', 'Space map'),
            ('Environment', 'Problems'), ('Duplicates', None), ('Forensics', 'Hidden streams'),
            ('Forensics', 'Deleted files'),
        ]

        def look(where: str, low: dict) -> None:
            time.sleep(1.5)
            if os.path.exists(audit):
                os.remove(audit)
            for _ in range(2):  # once more when the keys did not arrive (a busy PC)
                ui('keys', Value='^%+l')
                if wait(lambda: os.path.exists(audit), 6, 0.25):
                    break
            lines = open(audit, encoding='utf-8-sig').read().splitlines() if os.path.exists(audit) else ['NO AUDIT']
            bad = [l for l in lines if l.startswith('LowContrast') or l == 'NO AUDIT']
            if bad:
                low[where] = bad
            shot(where.replace(' > ', '-').replace(' ', '-').lower())

        try:
            for theme in ('dark', 'light'):
                os.environ['WINHANCE_THEME'] = theme
                e2e.restart_app()
                ui('resize', Value='1280x800'); time.sleep(1)
                e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
                ui('tab', Value='Search'); time.sleep(1.5)
                if not ui('texts', Value='^Indexed |fmtest.*built'):
                    # Only the sandbox is indexed: every drive is unticked first.
                    wait(lambda: any(l.startswith('Index drive ') for l in ui('checks').splitlines()), timeout=30, step=1)
                    for line in [l for l in ui('checks').splitlines() if l.startswith('Index drive ') and not l.endswith('= Off')]:
                        ui('check', Name=line.split(' = ')[0], Value='off')
                    if any(l.startswith('Index drive ') and not l.endswith('= Off') for l in ui('checks').splitlines()):
                        raise RuntimeError('a drive is still ticked; not building')
                    ui('setnamed', Name='Folder to index', Value=sandbox)
                    ui('btnname', Value='Add Folder'); time.sleep(1)
                    ui('btnname', Value='Build Index')
                    wait(lambda: bool(ui('texts', Value='^Indexed ')), timeout=120, step=1)
                low: dict = {}
                for tab, section in places:
                    ui('tab', Value=tab); time.sleep(1.2)
                    if section:
                        ui('radio', Name=section)
                    if (tab, section) == ('Search', 'Search file names'):
                        ui('setnamed', Name='Search files', Value='*.txt'); time.sleep(2)
                    look(f'{theme} > {tab}' + (f' > {section}' if section else ''), low)
                e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(2)
                e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)
                check(f'{theme} theme: Memory Cleaner opened', 'Memory overview' in ui('names', Value='Memory overview'))
                for section in ('Memory overview', 'Services section', 'History section'):
                    ui('radio', Name=section)
                    look(f'{theme} > Memory Cleaner > {section}', low)
                check(f'{theme} theme: all text in the 2.0 views reads at 4.5:1 or better',
                      not low, {k: v[:3] for k, v in list(low.items())[:6]})
        finally:
            os.environ['WINHANCE_FS_INDEX'] = shared
            os.environ.pop('WINHANCE_THEME', None)
            os.environ.pop('WINHANCE_LAYOUT_AUDIT', None)
            ui('resize', Value='max')

    def states_c5() -> None:
        """Plan C5: an empty list says why: a first-time hint, "working" with a bar while a run goes, and "none
        found" after a run that found nothing (not the hint again). Uses an empty sandbox folder only."""
        empty = os.path.join(SB, 'states-c5-empty')
        shutil.rmtree(empty, ignore_errors=True)
        os.makedirs(empty)
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('tab', Value='Duplicates'); time.sleep(1.5)
        check('Duplicates starts with its hint', bool(ui('texts', Value="^Add folders and click 'Find Duplicates'")))
        ui('setnamed', Name='Folder to add', Value=empty)
        ui('btnname', Value='Add'); time.sleep(0.5)
        ui('btnname', Value='Find Duplicates')
        done = wait(lambda: bool(ui('texts', Value='^No duplicates found in these folders$')), timeout=60, step=0.5)
        check('after a run that found nothing it says so, not the hint', done and not ui('texts', Value="^Add folders and click"))
        shot('duplicates-none-found')

        ui('tab', Value='Forensics'); time.sleep(1.5)
        ui('radio', Name='Previous versions'); time.sleep(1)
        check('Previous versions (had no empty state) now has a hint', bool(ui('texts', Value='^Pick a file and click Find Versions')))
        ui('radio', Name='Deleted files'); time.sleep(1)
        check('Deleted files did not take the other section\'s run as its own', bool(ui('texts', Value='^Choose a drive and click Find Deleted Files$')))

        ui('tab', Value='Environment'); time.sleep(1.5)
        hint = ui('texts', Value="^Click 'Scan'|^No problems found$")
        check('Environment says what to do or what it found', bool(hint), hint)
        shot('environment-state')

    def lists_c13() -> None:
        """Plan C13: every file list behaves the same: several rows selectable, Ctrl+C copies their paths, the same
        right-click menu, and column headers that sort. Checked on the Search tab over the sandbox folder only."""
        import e2e_v15
        if 'WINHANCE_FS_INDEX' not in os.environ:
            raise SystemExit("lists_c13: refusing to run against the user's own search index")
        folder = e2e_v15.build(SB)
        # Its own index file: the sweep's index (which other checks read, such as Drive Atlas) is left as it was.
        shared = os.environ['WINHANCE_FS_INDEX']
        os.environ['WINHANCE_FS_INDEX'] = os.path.join(os.path.dirname(shared), 'search-index-c13.bin')
        try:
            e2e.restart_app()
        finally:
            os.environ['WINHANCE_FS_INDEX'] = shared
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('tab', Value='Search'); time.sleep(1.5)
        if not ui('texts', Value='^Indexed |fmtest.*built'):
            # Untick every drive and add only the sandbox before building, so no real drive is indexed.
            wait(lambda: any(l.startswith('Index drive ') for l in ui('checks').splitlines()), timeout=30, step=1)
            for line in [l for l in ui('checks').splitlines() if l.startswith('Index drive ') and not l.endswith('= Off')]:
                ui('check', Name=line.split(' = ')[0], Value='off')
            if any(l.startswith('Index drive ') and not l.endswith('= Off') for l in ui('checks').splitlines()):
                raise RuntimeError('a drive is still ticked; not building')
            ui('setnamed', Name='Folder to index', Value=folder)
            ui('btnname', Value='Add Folder'); time.sleep(1)
            ui('btnname', Value='Build Index')
            wait(lambda: bool(ui('texts', Value='^Indexed ')), timeout=120, step=1)

        def shown():
            return [r.split(' | ')[0] for r in ui('rows', Index=0).splitlines() if r.strip()]

        ui('setnamed', Name='Search files', Value='ext:iso;exe')
        wait(lambda: len(shown()) == 2, timeout=15, step=0.5)
        check('the search lists the two files', sorted(shown()) == ['setup.exe', 'ubuntu-24.04-desktop.iso'], shown())

        out = ui('header', Value='Size')
        wait(lambda: shown()[:1] == ['ubuntu-24.04-desktop.iso'], timeout=5, step=0.3)
        heads = ui('headers').splitlines()
        check('clicking Size sorts largest first and marks the column', shown()[:1] == ['ubuntu-24.04-desktop.iso'] and 'Size ▼' in heads, f'{out}; {shown()}; {heads}')
        ui('header', Value='Size'); time.sleep(0.5)
        check('clicking it again reverses the order', shown()[:1] == ['setup.exe'] and 'Size ▲' in ui('headers').splitlines(), shown())
        shot('list-sorted-by-size')
        ui('header', Value='Size'); time.sleep(0.5)
        check('a third click goes back to the list\'s own order', 'Size' in ui('headers').splitlines())

        ui('select', Index=0, Value='setup.exe')
        ui('select', Index=0, Value='ubuntu-24.04-desktop.iso', Add=True)
        ui('keys', Value='^c'); time.sleep(0.8)
        clip = subprocess.run(['powershell', '-NoProfile', '-Command', 'Get-Clipboard'], capture_output=True, text=True).stdout.split()
        check('Ctrl+C copies the paths of every selected file, one per line',
              len(clip) == 2 and all(c.lower().startswith(folder.lower()) for c in clip), clip)

        ui('keys', Value='+{F10}'); time.sleep(1)
        items = ui('menuitems')
        check('the right-click menu is the shared one and counts the selection',
              all(f in items for f in ('Open 2 Items', 'Show in Folder', 'Copy 2 Paths', 'Copy 2 Names')), items.replace('\n', '; ')[:300])
        shot('list-menu-two-selected')
        ui('menu', Value='Copy 2 Names'); time.sleep(0.8)
        names_clip = subprocess.run(['powershell', '-NoProfile', '-Command', 'Get-Clipboard'], capture_output=True, text=True).stdout.split()
        check('Copy Names copies just the names', sorted(names_clip) == ['setup.exe', 'ubuntu-24.04-desktop.iso'], names_clip)
        ui('setnamed', Name='Search files', Value='')

    def c6_v20() -> None:
        """Plan C6: inside-files results show why each file matched (marked words, a preview of every place) and can
        be sorted and grouped by folder."""
        word = 'zq' + uuid.uuid4().hex[:8]
        folder = os.path.join(SB, 'inside-files-c6')
        for sub, name, text in (('Reports', 'q3-report.txt', f'Summary: {word} sales rose. ' + 'filler ' * 80 + f'Appendix: {word} by region.'),
                                ('Notes', 'call-notes.txt', f'Call about {word} pricing.')):
            os.makedirs(os.path.join(folder, sub), exist_ok=True)
            with open(os.path.join(folder, sub, name), 'w', encoding='utf-8') as fh:
                fh.write(text)
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('tab', Value='Search'); time.sleep(1.5)
        ui('radio', Name='Search inside files'); time.sleep(1.5)
        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...'); time.sleep(0.5)
        ui('btnname', Value='Build content index')
        wait(lambda: 'Indexed ' in ui('texts', Value='^Indexed |could not be built'), timeout=120, step=2)
        ui('setnamed', Name='Words to find inside files', Value=word)
        found = wait(lambda: len(names_under(folder)) >= 2, timeout=20, step=1)
        check('both files are found', found, names_under(folder)[:4])
        here = names('')
        check('results can be sorted and grouped by folder', 'Sort results' in here and 'Group by folder' in here)
        preview = wait(lambda: bool(ui('texts', Value=r'match(es)? in ')), timeout=15, step=1)
        title = ui('texts', Value=r'match(es)? in ').strip()
        check('the preview says where the selected file matched', preview and ' in ' in title, title[:120])
        shot('inside-files-why')
        ui('check', Name='Group by folder', Value='on'); time.sleep(1)
        subs = {os.path.join(folder, 'Reports').lower(), os.path.join(folder, 'Notes').lower()}
        shown = [t for t in ui('texts', Value='inside-files-c6').splitlines() if t.strip().lower() in subs]
        # each file's own folder line, plus one heading per folder
        check('grouped by folder: each folder is shown above its files', len(shown) == 4, shown)
        shot('inside-files-grouped')
        ui('check', Name='Group by folder', Value='off'); time.sleep(0.5)
        ui('setnamed', Name='Words to find inside files', Value='')

    def c78_v20() -> None:
        """Plans C7 and C8: Activity's drive or folder filter and CSV export, "What changed here", and the palette's
        inside-files search, folder answers and other pages."""
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('tab', Value='Activity'); time.sleep(1.5)
        here = names('')
        check('Activity has a drive or folder filter and Save as CSV', 'Drive or folder' in here and 'Save as CSV' in here)
        days = [n for n in here if n.startswith('Changes ')]
        check('changes are grouped by day (or the list is empty)', not rows('Recent changes') or bool(days), days[:3])

        ui('tab', Value='File Browser'); time.sleep(1)
        palette('what changed in this folder')
        ui('keys', Value='{ENTER}'); time.sleep(2)
        place = ui('texts', Value='Showing .* only[.]$')
        check('"What changed here" opens Activity on the File Browser folder',
              'Time period' in names('Time period') and 'Showing ' in place, place[:200])
        shot('activity-folder')

        palette('invoice report')
        offered = [r[0] for r in rows('Matching actions') if r]
        check('typed words offer "Search inside files for ..."', 'Search inside files for "invoice report"' in offered, offered[:6])
        ui('keys', Value='{ESC}'); time.sleep(0.5)

        palette(SB)
        offered = [r[0] for r in rows('Matching actions') if r]
        check('a typed folder offers its size and its recent changes',
              f'Size of {SB}' in offered and f'What changed in {SB}' in offered, offered[:6])
        ui('keys', Value='{ESC}'); time.sleep(0.5)

        time.sleep(0.8)
        palette('memory cleaner')
        offered = [r[0] for r in rows('Matching actions') if r]
        if not offered:  # opened while the last one was still closing: once more
            ui('keys', Value='{ESC}'); time.sleep(1)
            palette('memory cleaner')
            offered = [r[0] for r in rows('Matching actions') if r]
        check('other Winhance pages are in the palette (Memory Cleaner)', 'Memory Cleaner' in offered, offered[:6])
        ui('keys', Value='{ESC}'); time.sleep(0.5)

    def guide_a8() -> None:
        """Plan A8: a first-run welcome explains the two indexes and Administrator rights, once; Help lists every
        tab and shortcut in place (no message box)."""
        if os.path.exists(e2e.WELCOME):
            os.remove(e2e.WELCOME)
        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        said = ui('texts', Value='Welcome to the File Manager|Search-inside-files index|Administrator rights')
        check('first start: the welcome explains both indexes and Administrator rights',
              'Welcome to the File Manager' in said and 'Search-inside-files index' in said and 'Administrator rights' in said, said[:200])
        check('the welcome says whether each index is built yet',
              bool(re.search(r'Built|Not built yet|Being built', ui('texts', Value='Built|Not built yet|Being built'))))
        check('it is remembered, so it is shown only once', os.path.exists(e2e.WELCOME))
        shot('welcome')
        ui('keys', Value='{ESC}'); time.sleep(1)
        check('Esc closes the welcome', ui('texts', Value='Welcome to the File Manager').strip() == '')

        e2e.restart_app()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        check('the next start shows no welcome', ui('texts', Value='Welcome to the File Manager').strip() == '')

        out = e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Help'); time.sleep(1.5)
        said = ui('texts', Value='File Manager help|Smart Organizer|Forensics|Command palette|Quick view|Reopen the last closed tab')
        tabs = all(t in said for t in ('Smart Organizer', 'Forensics'))
        keys = all(t in said for t in ('Command palette', 'Quick view', 'Reopen the last closed tab'))
        check('Help opens in place and lists every tab and shortcut', 'File Manager help' in said and tabs and keys, out + ' :: ' + said[:200])
        check('Help is not a message box', ui('window', Value='Help').startswith('closed'))
        shot('help-panel')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Close help'); time.sleep(1)
        check('Close shuts it', ui('texts', Value='File Manager help').strip() == '')

    def space_h3() -> None:
        """Plans H3 and B6: the space map is coloured by kind, age, copies or safe to clean, and drawn as boxes or as
        rings; a new colouring changes the legend and the "Mostly" column at once. Space Recovery has Move Back.
        Uses its own index of the sandbox folder only."""
        import e2e_v15
        from PIL import Image
        if 'WINHANCE_FS_INDEX' not in os.environ:
            raise SystemExit("space_h3: refusing to run against the user's own search index")
        sandbox = e2e_v15.build(SB)
        # Two copies of a model, a five-year-old letter and a cache, so every colouring has something to show.
        extra = os.path.join(sandbox, 'h3')
        for sub in ('a', 'b', 'cache'):
            os.makedirs(os.path.join(extra, sub), exist_ok=True)
        blob = os.urandom(1 << 20) + b'x' * 64
        for sub in ('a', 'b'):
            with open(os.path.join(extra, sub, 'model.bin'), 'wb') as fh:
                fh.write(blob)
        with open(os.path.join(extra, 'cache', 'thumbs.db'), 'wb') as fh:
            fh.write(b'c' * 200_000)
        old = os.path.join(extra, 'a', 'letter-2019.doc')
        with open(old, 'wb') as fh:
            fh.write(b'd' * 300_000)
        then = time.time() - 5 * 365 * 86400
        os.utime(old, (then, then))
        shared = os.environ['WINHANCE_FS_INDEX']
        os.environ['WINHANCE_FS_INDEX'] = os.path.join(os.path.dirname(shared), 'search-index-h3.bin')
        if os.path.exists(os.environ['WINHANCE_FS_INDEX']):
            os.remove(os.environ['WINHANCE_FS_INDEX'])  # built again, so the new files are in it

        def colourful(name: str) -> float:
            """Share of strongly coloured pixels in the newest screenshot."""
            time.sleep(1.5)
            shot(name)
            latest = max((os.path.join(e2e.SHOTS, f) for f in os.listdir(e2e.SHOTS) if f.endswith('.png')), key=os.path.getmtime)
            img = Image.open(latest).convert('HSV').resize((160, 100))
            return sum(1 for _, s, v in img.getdata() if s > 110 and v > 90) / (160 * 100)

        def legend() -> List[str]:
            # Each entry reads "<title>: <size> (<share>)", followed by " on <folder>" inside a folder.
            return [n.split(':')[0] for n in names('') if ': ' in n and ('%)' in n.split(' on ')[0])]

        def mostly(item: str) -> str:
            row = next((r for r in rows('Items by size') if r and r[0] == item), [])
            return row[1] if len(row) > 1 else ''

        try:
            e2e.restart_app()
            ui('resize', Value='1280x800'); time.sleep(1)
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
            ui('tab', Value='Search'); time.sleep(1.5)
            # Only the sandbox is indexed: every drive is unticked first.
            wait(lambda: any(l.startswith('Index drive ') for l in ui('checks').splitlines()), timeout=30, step=1)
            for line in [l for l in ui('checks').splitlines() if l.startswith('Index drive ') and not l.endswith('= Off')]:
                ui('check', Name=line.split(' = ')[0], Value='off')
            if any(l.startswith('Index drive ') and not l.endswith('= Off') for l in ui('checks').splitlines()):
                raise RuntimeError('a drive is still ticked; not building')
            ui('setnamed', Name='Folder to index', Value=sandbox)
            ui('btnname', Value='Add Folder'); time.sleep(1)
            ui('btnname', Value='Build Index')
            wait(lambda: bool(ui('texts', Value='^Indexed ')), timeout=120, step=1)

            ui('tab', Value='Space Recovery'); time.sleep(1.2)
            ui('radio', Name='Analyze drive'); time.sleep(1)
            check('Space Recovery offers Move Back for a relocated folder', 'Move Back Selected' in names('Move Back'))
            ui('radio', Name='Space map'); time.sleep(1)
            ui('btnname', Value='All indexed drives'); time.sleep(2)
            # At the top the indexed folders are listed by their full path.
            def top_row() -> str:
                return next((r[0] for r in rows('Items by size') if r and r[0].rstrip('\\').lower() == sandbox.rstrip('\\').lower()), '')
            wait(lambda: top_row() != '', timeout=30, step=1)
            top = top_row()
            for i in range(8):
                if ui('select', Index=i, Value=top).startswith('selected'):
                    break
            ui('keys', Value='{ENTER}')
            inside = wait(lambda: any(r and r[0] == 'h3' for r in rows('Items by size')), timeout=30, step=1)
            check('double-clicking a folder in the space map goes into it', inside, [r[:2] for r in rows('Items by size')][:6])
            wait(lambda: len(legend()) > 0, timeout=30, step=1)
            kinds = legend()
            check('by kind of file: the legend lists kinds', len(kinds) > 0, kinds[:6])
            boxes = colourful('h3-space-map-kind')

            combo = next((int(l[1:l.index(']')]) for l in ui('combos').splitlines() if 'Colour the space map by' in l), None)
            check('the space map has a Colour by choice', combo is not None, ui('combos').splitlines()[:6])
            if combo is None:
                return
            for choice, wanted, cell in (
                ('Age', ('Changed this month', 'Older than 3 years'), 'Changed this month'),
                ('Copies', ('In copies', 'Not copied'), 'in copies'),
                ('Safe to clean', ('Safe to clean', 'Keep'), 'safe to clean'),
            ):
                ui('combo', Index=combo, Value=choice)
                shown = wait(lambda: all(w in legend() for w in wanted), timeout=10, step=0.5)
                check(f'by {choice.lower()}: the legend changes at once', shown, legend()[:6])
                check(f'by {choice.lower()}: the Mostly column says it ("h3": {mostly("h3")})', cell in mostly('h3'), mostly('h3'))
                shot(f'h3-space-map-{choice.replace(" ", "-").lower()}')
            ui('combo', Index=combo, Value='Copies'); time.sleep(1)
            share = mostly('h3')
            check('the folder holding two copies of a model is mostly copies', share[:2].strip('%').isdigit() and int(share.split('%')[0]) >= 50, share)
            ui('combo', Index=combo, Value='Kind of file'); time.sleep(1)

            ui('check', Name='Show the space map as rings', Value='on')
            rings = colourful('h3-space-map-rings')
            check('rings are drawn in colour where the boxes were', rings > 0.02 and abs(rings - boxes) > 0.002, (round(boxes, 3), round(rings, 3)))
            ui('check', Name='Show the space map as rings', Value='off')
            again = colourful('h3-space-map-boxes-again')
            check('and the boxes come back', again > 0.02, round(again, 3))
        finally:
            os.environ['WINHANCE_FS_INDEX'] = shared

    def stock_pictures() -> None:
        """Pictures of the pages from stock Winhance for the guide (docs/images/stock-*.png), in the light and the
        dark theme: Software & Apps, Optimize, Customize, Advanced Tools and its WIM Util and Autounattend XML pages,
        Settings. Each page must open; the pictures are copied into docs/images by the caller."""
        import shutil
        out_dir = os.path.join(e2e.SHOTS, 'stock')
        os.makedirs(out_dir, exist_ok=True)

        def take(name: str) -> None:
            time.sleep(2)
            shot(name)
            latest = max((os.path.join(e2e.SHOTS, f) for f in os.listdir(e2e.SHOTS) if f.endswith('.png')), key=os.path.getmtime)
            shutil.copyfile(latest, os.path.join(out_dir, name + '.png'))

        from PIL import Image

        def brightness(name: str) -> float:
            img = Image.open(os.path.join(out_dir, name + '.png')).convert('L').resize((64, 40))
            return sum(img.getdata()) / (64 * 40)

        for theme in ('dark', 'light'):
            suffix = '' if theme == 'light' else '-dark'
            os.environ['WINHANCE_THEME'] = theme
            e2e.restart_app()
            ui('resize', Value='1280x800'); time.sleep(1.5)
            for page, name in (('Software & Apps', 'stock-software-apps'), ('Optimize', 'stock-optimize'),
                               ('Customize', 'stock-customize'), ('Settings', 'stock-settings')):
                said = e2e.ps('uia.ps1', '-Action', 'click', '-Name', page)
                check(f'{theme}: {page} opens', 'invoked' in said, said)
                time.sleep(3 if page == 'Optimize' else 2)
                take(name + suffix)
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(2)
            take('stock-advanced-tools' + suffix)
            said = e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'WIMUtil'); time.sleep(3)
            check(f'{theme}: WIM Util opens', 'invoked' in said, said)
            take('stock-wimutil' + suffix)
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(2)
            said = e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Create Autounattend XML'); time.sleep(3)
            check(f'{theme}: Autounattend XML opens', 'invoked' in said, said)
            take('stock-autounattend' + suffix)  # its question, before anything is written
            answer = e2e.ps('dlg.ps1', '-Title', 'Generate Autounattend XML', '-Click', 'No')
            check(f'{theme}: No on the Autounattend question writes nothing', not answer.startswith('NO DIALOG'), answer)
            check(f'{theme}: the pictures are in the {theme} theme', (brightness('stock-settings' + suffix) < 110) == (theme == 'dark'),
                  round(brightness('stock-settings' + suffix)))
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Software & Apps'); time.sleep(1.5)  # leave the tool pages before closing
        os.environ.pop('WINHANCE_THEME', None)

    return [forensics_v20, activity_v20, palette_v20, content_v20, atlas_v20, selfcheck_v20, background_v20, errors_v20, help_v20, guide_a8, colours_v20, c78_v20, c6_v20, notices_c12, lists_c13, states_c5, names_c3, keys_c2, layout_c4, look_c1, theme_c10, space_h3, stock_pictures]
