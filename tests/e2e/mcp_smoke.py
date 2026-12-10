"""Talks to Winhance-FS-MCP.exe over stdio exactly like an MCP client and checks every tool.

usage: python mcp_smoke.py [path-to-Winhance-FS-MCP.exe]
Works only in C:/Temp/fmtest/mcp, a temporary index file (WINHANCE_FS_INDEX) and a temporary drive catalog folder
(WINHANCE_FS_CATALOGS); the user's real index and catalogs are untouched.
"""
import ctypes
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
EXE = sys.argv[1] if len(sys.argv) > 1 else os.path.join(REPO, 'src', 'Winhance.Mcp', 'bin', 'Debug', 'net9.0-windows', 'Winhance-FS-MCP.exe')
SB = r'C:\Temp\fmtest\mcp'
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
    """Calls the engine's drive-catalog API directly (the MCP server only reads catalogs; the app builds them)."""
    dll = ctypes.CDLL(engine_dll())
    fn = getattr(dll, name)
    fn.restype = ctypes.c_void_p
    fn.argtypes = [ctypes.c_char_p]
    dll.nexus_free_string.argtypes = [ctypes.c_void_p]
    if name == 'nexus_catalog_build':
        dll.nexus_catalog_begin()
    ptr = fn(json.dumps(request).encode())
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


def main():
    fixture()
    tmp = tempfile.mkdtemp(prefix='wfs-mcp-')
    catalogs = os.path.join(tmp, 'catalogs')
    env = dict(os.environ, WINHANCE_FS_INDEX=os.path.join(tmp, 'index.bin'), WINHANCE_FS_CATALOGS=catalogs)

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
                'deleted_files', 'recent_changes', 'search_file_contents', 'memory_status'}
    check(f'tools/list has all {len(expected)} tools', set(tools) == expected, sorted(tools))
    ro = [n for n, t in tools.items() if n != 'build_search_index' and not t.get('annotations', {}).get('readOnlyHint')]
    check('every tool except build_search_index is marked read-only', not ro, ro)
    check('no tool is marked destructive', not any(t.get('annotations', {}).get('destructiveHint') for t in tools.values()))
    check('search_files documents the query rules', 'ext:pdf' in tools['search_files']['description'])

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
    r = c.tool('search_files', query=r'regex:^beach.*\.jpg$ dm:today')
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
