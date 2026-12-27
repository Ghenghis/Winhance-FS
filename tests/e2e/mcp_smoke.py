"""Talks to Winhance-FS-MCP.exe over stdio exactly like an MCP client and checks every tool.

usage: python mcp_smoke.py [path-to-Winhance-FS-MCP.exe]
Works only in C:/Temp/fmtest/mcp-<process id> (runs do not disturb each other), a temporary index file (WINHANCE_FS_INDEX), a temporary drive catalog folder
(WINHANCE_FS_CATALOGS) and a temporary proposal queue (WINHANCE_FS_PROPOSALS); the user's real index, catalogs and
proposals are untouched.
"""
import atexit
import ctypes
import hashlib
import importlib.util
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ctypes.windll.kernel32.SetErrorMode(0x8003)  # a server that crashes ends with an error, not with a box on the screen
EXE = sys.argv[1] if len(sys.argv) > 1 else os.path.join(REPO, 'src', 'Winhance.Mcp', 'bin', 'Debug', 'net9.0-windows', 'Winhance-FS-MCP.exe')
SB = rf'C:\Temp\fmtest\mcp-{os.getpid()}'
atexit.register(shutil.rmtree, SB, ignore_errors=True)
PHOTO_2019 = time.mktime((2019, 7, 1, 12, 0, 0, 0, 0, -1))
PHOTO_2021 = time.mktime((2021, 5, 2, 12, 0, 0, 0, 0, -1))
results = []


def _version_from(path, pattern):
    with open(os.path.join(REPO, path), encoding='utf-8') as fh:
        return re.search(pattern, fh.read(), re.M).group(1)


# Expected versions come from the sources (or the release tag), never from a hard-coded number.
APP_VERSION = os.environ.get('WINHANCE_EXPECTED_VERSION') or _version_from(
    os.path.join('src', 'Winhance.Mcp', 'Winhance.Mcp.csproj'), r'<Version>([^<]+)</Version>')
ENGINE_VERSION = _version_from(os.path.join('src', 'Cargo.toml'), r'^version\s*=\s*"([^"]+)"')


def check(name, ok, detail=''):
    results.append(bool(ok))
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f'  [{str(detail)[:300]}]' if detail and not ok else ''), flush=True)


def fixture():
    shutil.rmtree(SB, ignore_errors=True)
    photo = random.Random(1).randbytes(3_000_000)
    files = {
        r'Pictures\beach.jpg': photo,
        r'Backup\Pictures\beach (copy).jpg': photo,
        r'Videos\holiday.mp4': random.Random(2).randbytes(5_000_000),
        r'Documents\Tax Return 2024.pdf': b'%PDF-1.4\n' + b'x' * 5000,
        r'Documents\thesis.docx': random.Random(3).randbytes(200_000),
        r'Documents\notes.txt': b'plain text ' * 100,
    }
    for rel, data in files.items():
        p = os.path.join(SB, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, 'wb') as fh:
            fh.write(data)
    with open(os.path.join(SB, r'Documents\Tax Return 2024.pdf:Zone.Identifier'), 'wb') as fh:
        fh.write(b'[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/tax.pdf\r\n')
    # 2.4 (plan H9): photos from two years, by modified time.
    os.utime(os.path.join(SB, r'Pictures\beach.jpg'), (PHOTO_2019, PHOTO_2019))
    os.utime(os.path.join(SB, r'Backup\Pictures\beach (copy).jpg'), (PHOTO_2021, PHOTO_2021))


def engine_dll():
    """The nexus_core.dll the catalog fixture uses: WINHANCE_NEXUS_CORE_DLL (the release workflow passes the one its
    Rust build made, since a single-file published exe has the engine inside it), else the one next to the exe, else
    the repository's own Rust build. The MCP server under test is always the exe given."""
    candidates = [os.environ.get('WINHANCE_NEXUS_CORE_DLL') or '',
                  os.path.join(os.path.dirname(EXE), 'nexus_core.dll'),
                  os.path.join(REPO, 'src', 'target', 'x86_64-pc-windows-msvc', 'release', 'nexus_core.dll'),
                  os.path.join(REPO, 'src', 'target', 'release', 'nexus_core.dll')]
    for dll in candidates:
        if dll and os.path.isfile(dll):
            return dll
    raise FileNotFoundError('nexus_core.dll for the catalog fixture not found; set WINHANCE_NEXUS_CORE_DLL')


def catalog_call(name, request):
    """Calls the engine's drive-catalog API directly (the MCP server only reads catalogs; the app builds them).
    A str request is passed as it is (nexus_index_load takes a path)."""
    dll = ctypes.CDLL(engine_dll())
    fn = getattr(dll, name)
    fn.restype = ctypes.c_void_p
    fn.argtypes = [ctypes.c_char_p]
    dll.nexus_free_string.argtypes = [ctypes.c_void_p]
    if name == 'nexus_catalog_build':
        dll.nexus_catalog_begin()
    ptr = fn((request if isinstance(request, str) else json.dumps(request)).encode())
    try:
        return json.loads(ctypes.string_at(ptr).decode())
    finally:
        dll.nexus_free_string(ptr)


class Client:
    def __init__(self, env):
        self.p = subprocess.Popen([EXE], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
        self.next_id = 1

    def send(self, msg):
        self.p.stdin.write((json.dumps(msg) + '\n').encode())
        self.p.stdin.flush()

    def request(self, method, params=None):
        rid = self.next_id
        self.next_id += 1
        self.send({'jsonrpc': '2.0', 'id': rid, 'method': method, 'params': params or {}})
        while True:
            line = self.p.stdout.readline()
            if not line:
                raise RuntimeError('server closed: ' + self.p.stderr.read().decode(errors='replace')[:500])
            msg = json.loads(line)
            if msg.get('id') == rid:
                return msg

    def tool(self, name, **args):
        r = self.request('tools/call', {'name': name, 'arguments': args})
        if 'error' in r:
            return {'rpcError': r['error']}
        text = r['result']['content'][0]['text']
        try:
            return json.loads(text)
        except json.JSONDecodeError:
            return {'text': text, 'isError': r['result'].get('isError')}


def agent_areas():
    """The areas of the agent contract: every tests/e2e/mcp_agent/*.py, with TOOLS (its tool names) and
    run(client, env, check, folder) (its checks; folder is a temporary one of its own, not created yet)."""
    folder = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'mcp_agent')
    areas = []
    for name in sorted(os.listdir(folder)) if os.path.isdir(folder) else []:
        if name.endswith('.py'):
            spec = importlib.util.spec_from_file_location('mcp_agent_' + name[:-3], os.path.join(folder, name))
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            areas.append(module)
    return areas


def drive_checks(c, env):
    """Agent contract WF-01 to WF-04, WF-08: drives by identity. Reads this PC's drives; the library folder is a
    temporary one the server must not write to."""
    r = c.tool('volume_list', requestId='smoke-1', scope='all', limit=1)
    data = r.get('data', {})
    check('volume_list answers in the contract envelope', r.get('schemaVersion') == 1 and r.get('requestId') == 'smoke-1' and r.get('status') == 'ok'
          and r.get('snapshot', {}).get('generation', 0) >= 1 and {'volumes', 'conflicts', 'health', 'capabilities'} <= set(data), r)
    seen = list(data.get('volumes', []))
    cursor = r.get('nextCursor')
    while cursor:
        page = c.tool('volume_list', requestId='smoke-2', scope='all', limit=1, cursor=cursor)
        seen += page['data']['volumes']
        cursor = page.get('nextCursor')
    system = os.environ['SystemDrive'] + '\\'
    here = next((v for v in seen if v.get('root') == system), {})
    check('volume_list pages through every drive once', len(seen) == data.get('total') and len({v['volumeId'] for v in seen}) == len(seen), seen)
    check('volume_list finds the Windows drive', here.get('status') == 'online', seen)
    check('volume_list: nothing listed when nothing changed',
          c.tool('volume_list', requestId='smoke-3', scope='all', since=r['deltaToken'])['data']['volumes'] == [])
    check('volume_list: a cursor of other drives is refused',
          c.tool('volume_list', requestId='smoke-4', scope='all', cursor='bm9wZTox').get('reasonCode') == 'stale_cursor')
    check('volume_list never returns hardware serials or volume names', 'Volume{' not in json.dumps(seen) and 'serial' not in json.dumps(seen).lower(), seen)
    r = c.tool('usb_diagnose', requestId='smoke-5', volumeId=here.get('volumeId', ''))
    check('usb_diagnose answers for a connected drive', r.get('data', {}).get('recommendation') or r.get('reasonCode') == 'disk_unknown', r)
    check('usb_diagnose: an unknown drive is a typed error', c.tool('usb_diagnose', requestId='smoke-6', volumeId='vol-none').get('reasonCode') == 'unknown_volume')
    check('project_brief: an unknown project is a typed error', c.tool('project_brief', requestId='smoke-7', projectId='prj-none', detail='summary').get('reasonCode') == 'unknown_project')
    check('a bad request id is refused', c.tool('volume_list', requestId='two words', scope='all').get('reasonCode') == 'invalid_request_id')

    # A project as the app pins it: first on this drive, then on a drive that is away while this one has its letter.
    folder = os.path.join(SB, 'Documents')
    library = env['WINHANCE_FS_DRIVES']
    check('the server writes nothing to the drive library', not os.path.exists(library), library)
    if here.get('match') != 'unique':
        print('SKIP  project_brief on the real drive: this PC\'s Windows drive reports no unique identity', flush=True)
        return
    marker = hashlib.sha256('\n'.join(['Folder', '', '', '', '']).encode()).hexdigest()[:20]
    away = 'vol-' + 'a' * 20

    def pin(volume_id, stamp):
        os.makedirs(library, exist_ok=True)
        file = os.path.join(library, 'library.json')
        volume = {'match': 'Unique', 'lastSeenUtc': '2026-01-01T00:00:00Z', 'generation': 3}
        project = {'id': 'prj-smoke', 'name': 'Smoke', 'volumeId': volume_id, 'relativePath': folder[3:], 'engine': 'Folder', 'marker': marker}
        text = json.dumps({'version': 1, 'generation': 3, 'projects': [project],
                           'volumes': [{'id': away, 'label': 'Media A', 'lastRoot': system, 'pastRoots': system[:2], **volume}]})
        with open(file, 'w', encoding='utf-8') as fh:
            fh.write(text)
        os.utime(file, (stamp, stamp))
        return file, text

    pin(here['volumeId'], time.time() + 5)
    r = c.tool('project_brief', requestId='smoke-8', projectId='prj-smoke', detail='summary')
    check('project_brief gives the path of a project whose drive is here', r.get('status') == 'ok' and r['data'].get('path', '').lower() == folder.lower(), r)
    check('project_brief is at most 2048 bytes', len(json.dumps(r).encode()) <= 2048, len(json.dumps(r)))
    file, text = pin(away, time.time() + 10)
    r = c.tool('project_brief', requestId='smoke-9', projectId='prj-smoke', detail='summary')
    check('project_brief gives no path when another drive has the letter',
          r.get('status') == 'offline' and 'path' not in r['data'] and 'Media A' in ' '.join(r['data']['blockers']), r)
    r = c.tool('propose_recycle', paths=[os.path.join(folder, 'notes.txt')], reason='smoke')
    check('a change to that project under its old letter is refused', 'Smoke' in json.dumps(r) and not r.get('proposalId'), r)
    with open(file, encoding='utf-8') as fh:
        check('the server left the library as it was', fh.read() == text)
    # The user unpins it: the same file may be proposed again.
    with open(file, 'w', encoding='utf-8') as fh:
        json.dump({'version': 1, 'generation': 4, 'projects': [], 'volumes': []}, fh)
    os.utime(file, (time.time() + 15,) * 2)
    r = c.tool('project_brief', requestId='smoke-10', projectId='prj-smoke', detail='summary')
    check('an unpinned project is gone', r.get('reasonCode') == 'unknown_project', r)


def snapshot(root):
    """Every item below root with its size and modified time (folders: just there)."""
    out = {}
    for folder, dirs, files in os.walk(root):
        for d in dirs:
            out[os.path.join(folder, d)] = 'dir'
        for f in files:
            st = os.stat(os.path.join(folder, f))
            out[os.path.join(folder, f)] = (st.st_size, st.st_mtime_ns)
    return out


def proposals_section(c, queue):
    """Plan D8: the propose_ tools check requests and write proposals; they never change a file. The app's decision
    (written into the proposal file) is what proposal_status reports; here the decision is written by hand."""
    before = snapshot(SB)
    user_queue = os.path.join(os.environ['LOCALAPPDATA'], 'Winhance', 'proposals')
    user_before = sorted(os.listdir(user_queue)) if os.path.isdir(user_queue) else []
    notes = os.path.join(SB, r'Documents\notes.txt')
    thesis = os.path.join(SB, r'Documents\thesis.docx')
    backup = os.path.join(SB, 'Backup')

    r = c.tool('propose_moves', paths=[notes, os.path.join(SB, 'Pictures'), os.path.join(SB, 'Backup'), os.path.join(SB, 'nope.txt')],
               destinationFolder=backup, reason='Keep the notes with the backup')
    reasons = {os.path.basename(x['path']): x['reason'] for x in r.get('refused', [])}
    check('propose_moves queues the valid move and says nothing was changed',
          r.get('status') == 'pending' and r.get('proposed') == 1 and r['items'][0]['to'] == os.path.join(backup, 'notes.txt')
          and 'Nothing was changed' in r.get('note', ''), r)
    check('propose_moves reports a name conflict, a folder into itself and a missing item',
          reasons.get('Pictures', '').startswith('name conflict') and 'into itself' in reasons.get('Backup', '')
          and reasons.get('nope.txt') == 'it does not exist', reasons)
    move_id = r.get('proposalId')

    r = c.tool('propose_renames', paths=[thesis, notes], newNames=['Thesis final.docx', 'bad:name.txt'], reason='Clearer names')
    check('propose_renames queues the valid rename and refuses an invalid name',
          r.get('proposed') == 1 and r['items'][0]['to'].endswith('Thesis final.docx')
          and 'not a valid name' in r.get('refused', [{}])[0].get('reason', ''), r)
    r = c.tool('propose_renames', paths=[thesis], newNames=['a', 'b'], reason='x')
    check('propose_renames wants one new name per path', 'one new name per path' in r.get('error', ''), r)

    windows = os.environ.get('SystemRoot', r'C:\Windows')
    r = c.tool('propose_recycle', paths=[os.path.join(SB, r'Videos\holiday.mp4'), windows, 'C:\\'], reason='Free space')
    check('propose_recycle queues the video and refuses Windows and a whole drive',
          r.get('proposed') == 1 and len(r.get('refused', [])) == 2
          and all(x['reason'].startswith('protected') for x in r['refused']), r)
    recycle_id = r.get('proposalId')
    r = c.tool('propose_recycle', paths=[windows], reason='nothing valid')
    check('a request with nothing valid writes no proposal', 'Nothing to propose' in r.get('error', '') and 'proposalId' not in r, r)

    check('no propose_ tool changed, moved or deleted a file', snapshot(SB) == before)
    files = sorted(f for f in os.listdir(queue) if f.endswith('.json')) if os.path.isdir(queue) else []
    check('three proposals were written to the WINHANCE_FS_PROPOSALS queue only',
          len(files) == 3 and (sorted(os.listdir(user_queue)) if os.path.isdir(user_queue) else []) == user_before, files)

    r = c.tool('proposal_status', id=move_id)
    check('proposal_status: a new proposal is pending with its items',
          r.get('status') == 'pending' and r.get('kind') == 'move' and len(r.get('changes', [])) == 1 and r.get('refused'), r)
    r = c.tool('proposal_status')
    check('proposal_status without an id lists the proposals', len(r.get('proposals', [])) == 3, r)
    r = c.tool('proposal_status', id='..\\..\\secret')
    check('proposal_status refuses an id that is not one', 'No proposal' in r.get('error', ''), r)

    # The app writes the decision into the proposal file; proposal_status reports it. Expired is reported by time.
    path = os.path.join(queue, recycle_id + '.json')
    with open(path, encoding='utf-8-sig') as fh:
        data = json.load(fh)
    data['state'] = 'Rejected'
    data['summary'] = 'Rejected; nothing was changed.'
    with open(path, 'w', encoding='utf-8') as fh:
        json.dump(data, fh)
    r = c.tool('proposal_status', id=recycle_id)
    check('proposal_status reports a rejected proposal', r.get('status') == 'rejected' and 'nothing was changed' in (r.get('summary') or ''), r)
    path = os.path.join(queue, move_id + '.json')
    with open(path, encoding='utf-8-sig') as fh:
        data = json.load(fh)
    data['expiresUtc'] = '2020-01-01T00:00:00Z'
    with open(path, 'w', encoding='utf-8') as fh:
        json.dump(data, fh)
    r = c.tool('proposal_status', id=move_id)
    check('proposal_status reports a proposal past its time as expired', r.get('status') == 'expired', r)
    check('the files are still unchanged after every proposal tool', snapshot(SB) == before)


def main():
    fixture()
    tmp = os.path.realpath(tempfile.mkdtemp(prefix='wfs-mcp-'))  # its long name: the answers have long names, and some PCs give C:\Users\JOHNSM~1 here
    catalogs = os.path.join(tmp, 'catalogs')
    proposals = os.path.join(tmp, 'proposals')
    env = dict(os.environ, WINHANCE_FS_INDEX=os.path.join(tmp, 'index.bin'), WINHANCE_FS_CATALOGS=catalogs, WINHANCE_FS_DRIVES=os.path.join(tmp, 'drives'), WINHANCE_FS_AGENT_DATA=os.path.join(tmp, 'agent'),
               WINHANCE_FS_PROPOSALS=proposals)

    if os.environ.get('WINHANCE_EXPECTED_VERSION'):
        check(f'src/Cargo.toml version {ENGINE_VERSION} matches the release {APP_VERSION}', ENGINE_VERSION == APP_VERSION)
    out = subprocess.run([EXE, '--version'], capture_output=True, text=True, timeout=30).stdout
    check(f'--version prints the version {APP_VERSION}', f'Winhance-FS MCP Server {APP_VERSION}' in out, out)
    out = subprocess.run([EXE, '--help'], capture_output=True, text=True, timeout=30).stdout
    check('--help shows a ready-to-paste client config', '"mcpServers"' in out and 'winhance-fs' in out and 'claude mcp add' in out, out[:200])

    c = Client(env)
    init = c.request('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'smoke', 'version': '1'}})
    info = init.get('result', {}).get('serverInfo', {})
    check(f'initialize: server identifies as winhance-fs {APP_VERSION}', info.get('name') == 'winhance-fs' and info.get('version') == APP_VERSION, init)
    check('initialize: server sends usage instructions', 'read-only' in init['result'].get('instructions', ''))
    c.send({'jsonrpc': '2.0', 'method': 'notifications/initialized'})

    tools = {t['name']: t for t in c.request('tools/list')['result']['tools']}
    expected = {'search_files', 'largest_files', 'search_index_status', 'build_search_index', 'find_duplicates',
                'hidden_streams', 'check_file_contents', 'previous_versions', 'recycle_bin', 'folder_sizes',
                'deleted_files', 'recent_changes', 'search_file_contents', 'memory_status',
                'file_kinds', 'largest_of_kind', 'photos_by_year',
                'propose_moves', 'propose_renames', 'propose_recycle', 'proposal_status',
                'volume_list', 'project_brief', 'usb_diagnose'}
    areas = agent_areas()
    for area in areas:
        expected |= set(area.TOOLS)
    check(f'tools/list has all {len(expected)} tools', set(tools) == expected, sorted(tools))
    writers = {'build_search_index', 'propose_moves', 'propose_renames', 'propose_recycle', 'propose_repair', 'job_unsubscribe'}
    ro = [n for n, t in tools.items() if n not in writers and not t.get('annotations', {}).get('readOnlyHint')]
    check('every tool except build_search_index and the propose_ tools is marked read-only', not ro, ro)
    check('no tool is marked destructive', not any(t.get('annotations', {}).get('destructiveHint') for t in tools.values()))
    check('search_files documents the query rules', 'ext:pdf' in tools['search_files']['description'])

    drive_checks(c, env)
    for area in areas:
        area.run(c, env, check, os.path.join(tmp, area.__name__))

    r = c.tool('search_files', query='beach')
    check('search before any index explains how to build one', 'No search index' in r.get('error', '') and 'Build Index' in r.get('hint', ''), r)

    # 2.1: a drive catalog answers even before the main index exists (the drive is a folder here, so "not connected").
    stick = os.path.join(tmp, 'stick')
    os.makedirs(stick)
    with open(os.path.join(stick, 'offline-only-holiday.jpg'), 'wb') as fh:
        fh.write(b'x' * 100)
    built = catalog_call('nexus_catalog_build', {'root': stick, 'folder': catalogs, 'serial': '5EED-0001', 'label': 'Smoke'})
    r = c.tool('search_files', query='offline-only-holiday')
    found = r.get('results', [])
    check("search_files finds a catalogued drive's file before any main index exists",
          built.get('ok') and len(found) == 1 and found[0].get('drive') == 'Smoke' and found[0].get('notConnected') is True, r)
    catalog_call('nexus_catalog_forget', {'folder': catalogs, 'serial': '5EED-0001'})

    r = c.tool('build_search_index', roots=[SB])
    check('build_search_index indexes the folder', r.get('files') == 6 and r.get('folders') == 5, r)
    check('index written to the WINHANCE_FS_INDEX path only', os.path.exists(env['WINHANCE_FS_INDEX']))

    r = c.tool('search_files', query='beach')
    names = [os.path.basename(x['path']) for x in r.get('results', [])]
    check("search_files 'beach' finds both pictures, best match first", names == ['beach.jpg', 'beach (copy).jpg'], r)
    check('results carry size and date', r['results'][0].get('size') == '2.86 MB' and r['results'][0].get('modified'), r['results'][0])
    r = c.tool('search_files', query='tax 2024 ext:pdf')
    check('search_files with words and ext:', r.get('totalMatches') == 1, r)
    r = c.tool('search_files', query='', sort='modified', limit=3)
    check("empty query sorted by 'modified' lists the newest items", r.get('shown') == 3 and r.get('totalMatches') == 11, r)
    r = c.tool('search_files', query='')
    check('empty query by relevance is refused with a hint', 'error' in r, r)

    r = c.tool('largest_files', count=2)
    names = [os.path.basename(x['path']) for x in r.get('files', [])]
    check('largest_files: the 5 MB video first', names[:1] == ['holiday.mp4'] and len(names) == 2, r)
    r = c.tool('largest_files', folder=os.path.join(SB, 'Documents'), count=5)
    names = [os.path.basename(x['path']) for x in r.get('files', [])]
    check('largest_files in one folder stays in that folder', names == ['thesis.docx', 'Tax Return 2024.pdf', 'notes.txt'], r)
    r = c.tool('largest_files', extensions='jpg', count=5)
    check('largest_files by type', r.get('filesMatched') == 2, r)
    r = c.tool('largest_files', folder=r'C:\Windows')
    check('largest_files outside the index says so', 'not in the search index' in r.get('error', ''), r)

    # 1.6.0: size/date/regex filters and folder sizes from the index.
    r = c.tool('search_files', query='size:>4mb')
    check('search_files size:>4mb finds the video and its folder (by total size)',
          [os.path.basename(x['path']) for x in r.get('results', [])] == ['Videos', 'holiday.mp4'] and r['results'][0].get('bytes') == 5_000_000, r)
    # The two pictures carry 2019 and 2021 dates (photos_by_year below); the rest were written today.
    r = c.tool('search_files', query=r'regex:^beach.*\.jpg$ dm:2019..2021')
    check('search_files regex: and dm:2019..2021', r.get('totalMatches') == 2, r)
    r = c.tool('search_files', query=r'regex:^(holiday|thesis) dm:today')
    check('search_files regex: and dm:today', r.get('totalMatches') == 2, r)
    r = c.tool('search_files', query='regex:([')
    check('a bad regex gives a clear error', 'Regular expression' in r.get('error', ''), r)
    r = c.tool('folder_sizes', folder=SB)
    items = [os.path.basename(x['path']) for x in r.get('items', [])]
    check('folder_sizes lists what is inside, largest first', items[:1] == ['Videos'] and len(items) == 4 and r.get('files') == 6, r)
    check('folder_sizes totals add up', r.get('totalBytes') == 3_000_000 * 2 + 5_000_000 + 5009 + 200_000 + 1100, r)
    r = c.tool('folder_sizes', folder=SB, largest=True, count=10)
    check('folder_sizes largest=true includes nested folders', 'Pictures' in [os.path.basename(x['path']) for x in r.get('items', [])] and len(r.get('items', [])) == 5, r)
    r = c.tool('folder_sizes', folder=r'C:\Windows')
    check('folder_sizes outside the index says so', 'not a folder in the search index' in r.get('error', ''), r)

    # 2.4 (plan H9): catalog questions: what kinds of file, largest of a kind, photos by year.
    r = c.tool('file_kinds', folder=SB)
    place = (r.get('places') or [{}])[0]
    kinds = {k['kind']: k for k in place.get('kinds', [])}
    check('file_kinds: pictures, video and documents with their sizes, largest first',
          list(kinds)[:2] == ['pictures', 'video'] and kinds['pictures']['files'] == 2 and kinds['pictures']['bytes'] == 6_000_000
          and kinds['video']['files'] == 1 and kinds['documents']['files'] == 3 and place.get('files') == 6, r)
    check('file_kinds lists the file types with their largest file',
          place.get('topTypes', [{}])[0].get('extension') == '.jpg' and place['topTypes'][0]['largestFile'].endswith('.jpg'), r)
    r = c.tool('file_kinds')
    check('file_kinds without a folder covers each indexed place', len(r.get('places', [])) == 1, r)
    r = c.tool('file_kinds', folder=r'C:\Windows')
    check('file_kinds outside the index says so', 'not a folder in the search index' in r.get('error', ''), r)
    r = c.tool('largest_of_kind', kind='video')
    check('largest_of_kind video: the video', [os.path.basename(x['path']) for x in r.get('files', [])] == ['holiday.mp4']
          and r.get('filesOfKind') == 1, r)
    r = c.tool('largest_of_kind', kind='photos', folder=os.path.join(SB, 'Backup'))
    check('largest_of_kind in one folder stays in that folder',
          [os.path.basename(x['path']) for x in r.get('files', [])] == ['beach (copy).jpg'], r)
    r = c.tool('largest_of_kind', kind='documents', count=2)
    check('largest_of_kind documents, largest first', [os.path.basename(x['path']) for x in r.get('files', [])] == ['thesis.docx', 'Tax Return 2024.pdf'], r)
    r = c.tool('largest_of_kind', kind='spaceships')
    check('largest_of_kind names the kinds it knows', 'Kind not understood' in r.get('error', '') and 'pictures' in r.get('hint', ''), r)
    r = c.tool('largest_of_kind', kind='video', folder=r'C:\Windows')
    check('largest_of_kind outside the index says so', 'not in the search index' in r.get('error', ''), r)
    r = c.tool('photos_by_year')
    check('photos_by_year counts the pictures per year, newest first',
          [(y['year'], y['files']) for y in r.get('years', [])] == [(2021, 1), (2019, 1)] and r.get('files') == 2
          and r.get('dateUsed') == 'modified time', r)
    r = c.tool('photos_by_year', year=2019)
    check("photos_by_year 2019 lists that year's photo and its folder",
          [os.path.basename(x['path']) for x in r.get('photos', [])] == ['beach.jpg'] and r.get('files') == 1
          and r.get('mainFolders', [{}])[0].get('folder', '').endswith('Pictures'), r)
    r = c.tool('photos_by_year', year=2005)
    check('photos_by_year for a year without photos says which years have some', r.get('files') == 0 and '2019' in (r.get('note') or ''), r)
    r = c.tool('photos_by_year', year=1800)
    check('photos_by_year refuses a year that is not one', 'Not a year' in r.get('error', ''), r)
    r = c.tool('search_files', query='kind:video')
    check("search_files understands kind:", r.get('totalMatches') == 1, r)

    # 2.4 (plan H8): a catalog exported in the app (here through the engine, from the temporary index) is searched
    # read-only with catalogFile; nothing is imported into the catalog folder.
    export = os.path.join(tmp, 'exports', 'pictures.wfscatalog')
    loaded = catalog_call('nexus_index_load', env['WINHANCE_FS_INDEX'])
    done = catalog_call('nexus_index_export_catalog', {'path': os.path.join(SB, 'Pictures'), 'file': export, 'label': 'Smoke export'})
    catalogs_before = sorted(os.listdir(catalogs)) if os.path.isdir(catalogs) else []
    r = c.tool('search_files', query='beach', catalogFile=export)
    found = r.get('results', [])
    check('search_files opens an exported catalog file read-only',
          loaded.get('ok') and done.get('ok') and r.get('catalog', {}).get('drive') == 'Smoke export' and len(found) == 1
          and found[0].get('notConnected') is True and found[0].get('bytes') == 3_000_000, [done, r])
    check('opening an exported catalog writes nothing to the catalog folder',
          (sorted(os.listdir(catalogs)) if os.path.isdir(catalogs) else []) == catalogs_before, catalogs_before)
    r = c.tool('search_files', query='', sort='size', catalogFile=export)
    check('an exported catalog answers size order with an empty query', r.get('totalMatches') == 1, r)
    r = c.tool('search_files', query='beach', catalogFile=os.path.join(tmp, 'no-such.wfscatalog'))
    check('a missing catalog file is named in the error', 'Catalog file not found' in r.get('error', ''), r)

    r = c.tool('search_index_status')
    check('search_index_status reports the root and counts', r.get('files') == 6 and r['roots'][0]['path'] == SB and r.get('engine') == ENGINE_VERSION, r)

    r = c.tool('find_duplicates', folders=[SB])
    check('find_duplicates finds the copied picture', r.get('duplicateSets') == 1 and r.get('wastedSpace') == '2.86 MB', r)
    check('find_duplicates lists both copies', len(r['sets'][0]['files']) == 2 if r.get('sets') else False, r)

    r = c.tool('hidden_streams', path=SB)
    check('hidden_streams finds the download marker with its site', r.get('downloadMarkers') == 1 and 'example.com' in json.dumps(r), r)

    r = c.tool('check_file_contents', path=os.path.join(SB, 'Documents'))
    check('check_file_contents flags the random .docx as likely encrypted',
          r.get('suspicious') == 1 and r['files'][0]['verdict'] == 'likely encrypted' and r['files'][0]['path'].endswith('thesis.docx'), r)

    r = c.tool('previous_versions', path=os.path.join(SB, r'Documents\notes.txt'))
    check('previous_versions answers (snapshots or none)', 'versions' in r or 'error' in r, r)
    r = c.tool('recycle_bin', limit=3)
    check('recycle_bin answers with totals', 'total' in r and 'items' in r, r)
    # 2.0.0: deleted files from a drive's file table (needs Administrator rights; says so otherwise).
    r = c.tool('deleted_files', drive='C:\\', filter='no-file-is-called-' + uuid.uuid4().hex, limit=3)
    # Only the engine's own permission error is accepted (not the hint, which every failed scan carries).
    check('deleted_files reads the file table or explains the rights it needs',
          ('files' in r and r.get('recordsRead', 0) > 1000)
          or ('files' not in r and 'needs Administrator rights' in r.get('error', '')), r)
    r = c.tool('recent_changes', period='week', limit=5)
    check('recent_changes answers (changes, or a note on how to record them)', 'changes' in r and 'total' in r, r)
    r = c.tool('recent_changes', kinds='exploded')
    check('recent_changes names the kinds it knows', 'created, modified' in r.get('hint', ''), r)
    r = c.tool('search_file_contents', query='invoice', limit=5)
    check('search_file_contents answers (files, or how to build the index in the app)',
          ('files' in r and 'total' in r) or 'Inside files' in r.get('hint', ''), r)
    r = c.tool('search_file_contents', query='x', kinds='spreadsheet')
    check('search_file_contents names the kinds it knows', 'office, pdf' in r.get('hint', ''), r)
    r = c.tool('memory_status', top=5)
    check('memory_status reports memory, the top programs and suggestions',
          r.get('memory', {}).get('total', '').endswith('GB') and len(r.get('topByMemory', [])) == 5 and 'suggestions' in r
          and 'leakSuspects' in r and 'history' in r,
          str(r)[:300])
    check('memory_status is read-only', tools['memory_status'].get('annotations', {}).get('readOnlyHint') is True, tools['memory_status'])
    r = c.tool('deleted_files', drive=r'C:\Users')
    check('deleted_files wants a drive, not a folder', 'drive such as' in r.get('error', ''), r)
    r = c.tool('hidden_streams', path=r'C:\no\such\folder')
    check('bad paths give a clear error', r.get('error', '').startswith('Not found'), r)

    proposals_section(c, proposals)

    # 1.6.0: build_search_index must not silently narrow the shared index.
    narrower = os.path.join(SB, 'Documents')
    r = c.tool('build_search_index', roots=[narrower])
    check('narrowing the index is refused without replace=true', 'would remove' in r.get('error', '') and 'replace=true' in r.get('hint', ''), r)
    r = c.tool('search_index_status')
    check('refused build leaves the index unchanged', r.get('files') == 6, r)
    r = c.tool('build_search_index', roots=[narrower], replace=True)
    check('replace=true narrows the index on purpose', r.get('files') == 3, r)

    c.p.stdin.close()
    c.p.wait(timeout=20)
    check('server exits cleanly when the client disconnects', c.p.returncode == 0, c.p.returncode)
    check('index file is not the shared app index', not env['WINHANCE_FS_INDEX'].lower().startswith(os.path.join(os.environ['LOCALAPPDATA'], 'winhance-fs').lower()))
    shutil.rmtree(tmp, ignore_errors=True)
    shutil.rmtree(SB, ignore_errors=True)
    print(f'\n== mcp: {sum(results)}/{len(results)} passed')
    return 0 if all(results) else 1


if __name__ == '__main__':
    t = time.time()
    code = main()
    print(f'{time.time() - t:.1f}s')
    sys.exit(code)
