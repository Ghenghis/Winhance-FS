"""Scale test for the search engine (2.0, plan B9).

Builds a sandbox of N file names and M mixed documents (made once, reused), then measures what a user waits for
and what it costs: name-index build time, content-index build time, search times, index sizes on disk and the
memory the engine holds. Drives nexus_core.dll directly (ctypes), the same calls the app makes.

    python tests/perf/scale.py                       # 1,000,000 names, 100,000 documents
    python tests/perf/scale.py --names 100000 --docs 10000 --out results.md

Results go to tests/perf/results/<date>-scale.md (and stdout). The sandbox stays in %TEMP%\\winhance-scale for
the next run; --clean removes it.
"""
import argparse
import ctypes
import datetime
import io
import json
import os
import platform
import random
import shutil
import statistics
import subprocess
import sys
import time
import zipfile
from ctypes import wintypes

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
WORDS = ('invoice receipt contract budget meeting holiday report summary pelican quartz harbour lantern meadow '
         'orchard granite velvet cobalt saffron tundra zephyr maple cedar willow ember falcon glacier horizon '
         'island jasmine kestrel lagoon marble nectar opal prairie quiver raven sierra timber umber violet walnut '
         'yarrow zenith anchor beacon canyon delta estuary fjord grove hollow inlet juniper knoll ledge mesa').split()


# ---------------------------------------------------------------- engine

def load_engine():
    for path in (os.path.join(REPO, 'src', 'target', 'release', 'nexus_core.dll'),):
        if os.path.exists(path):
            dll = ctypes.CDLL(path)
            break
    else:
        sys.exit('nexus_core.dll not found: cargo build --release --manifest-path src/Cargo.toml')
    for name in ('nexus_index_build', 'nexus_index_search', 'nexus_index_load', 'nexus_content_build',
                 'nexus_content_search', 'nexus_engine_version'):
        getattr(dll, name).restype = ctypes.c_void_p
    for name in ('nexus_index_build', 'nexus_index_search', 'nexus_index_load', 'nexus_content_build',
                 'nexus_content_search'):
        getattr(dll, name).argtypes = [ctypes.c_char_p]
    dll.nexus_free_string.argtypes = [ctypes.c_void_p]
    dll.nexus_index_unload.restype = None
    return dll


def call(dll, name, request=None):
    fn = getattr(dll, name)
    ptr = fn(json.dumps(request).encode('utf-8')) if request is not None else fn()
    try:
        return json.loads(ctypes.string_at(ptr).decode('utf-8'))
    finally:
        dll.nexus_free_string(ptr)


# ---------------------------------------------------------------- memory

class Counters(ctypes.Structure):
    _fields_ = [('cb', wintypes.DWORD), ('PageFaultCount', wintypes.DWORD), ('PeakWorkingSetSize', ctypes.c_size_t),
                ('WorkingSetSize', ctypes.c_size_t), ('QuotaPeakPagedPoolUsage', ctypes.c_size_t),
                ('QuotaPagedPoolUsage', ctypes.c_size_t), ('QuotaPeakNonPagedPoolUsage', ctypes.c_size_t),
                ('QuotaNonPagedPoolUsage', ctypes.c_size_t), ('PagefileUsage', ctypes.c_size_t),
                ('PeakPagefileUsage', ctypes.c_size_t)]


def memory():
    c = Counters()
    c.cb = ctypes.sizeof(c)
    k32 = ctypes.WinDLL('kernel32')
    k32.GetCurrentProcess.restype = wintypes.HANDLE
    k32.K32GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(Counters), wintypes.DWORD]
    k32.K32GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(c), c.cb)
    return {'private': c.PagefileUsage, 'peakPrivate': c.PeakPagefileUsage, 'workingSet': c.WorkingSetSize}


def mb(n):
    return f'{n / (1 << 20):,.0f} MB'


# ---------------------------------------------------------------- sandbox

def docx(text):
    out = io.BytesIO()
    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('[Content_Types].xml', '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                   '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
        z.writestr('word/document.xml', '<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
                   f'<w:body><w:p><w:r><w:t>{text}</w:t></w:r></w:p></w:body></w:document>')
    return out.getvalue()


def make_sandbox(root, names, docs):
    marker = os.path.join(root, f'made-{names}-{docs}.txt')
    if os.path.exists(marker):
        return 0.0
    if os.path.exists(root):
        shutil.rmtree(root, ignore_errors=True)
    started = time.perf_counter()
    rnd = random.Random(20261206)
    # Names: empty files, 1,000 per folder, 3 levels, real-looking names and extensions.
    exts = ['jpg', 'png', 'pdf', 'txt', 'dll', 'exe', 'mp3', 'mp4', 'zip', 'json', 'xml', 'log', 'cs', 'py', 'js']
    folder = None
    for i in range(names):
        if i % 1000 == 0:
            folder = os.path.join(root, 'names', f'area{i // 100000:02d}', f'group{(i // 10000) % 10}', f'set{(i // 1000) % 10}')
            os.makedirs(folder, exist_ok=True)
        name = f'{rnd.choice(WORDS)}_{rnd.choice(WORDS)}_{i:07d}.{exts[i % len(exts)]}'
        open(os.path.join(folder, name), 'wb').close()
        if i and i % 100000 == 0:
            print(f'  names: {i:,}', flush=True)
    # Documents: about 1-4 KB of words each; text, markdown, html, csv, json, rtf and docx.
    kinds = ['txt', 'md', 'html', 'csv', 'json', 'rtf', 'docx', 'txt', 'md', 'txt']
    for i in range(docs):
        if i % 1000 == 0:
            folder = os.path.join(root, 'docs', f'box{i // 10000:02d}', f'shelf{(i // 1000) % 10}')
            os.makedirs(folder, exist_ok=True)
        text = ' '.join(rnd.choice(WORDS) for _ in range(rnd.randint(150, 600))) + f' doc{i:06d}'
        kind = kinds[i % len(kinds)]
        path = os.path.join(folder, f'doc_{i:06d}.{kind}')
        if kind == 'docx':
            data = docx(text)
        elif kind == 'html':
            data = f'<html><body><p>{text}</p></body></html>'.encode()
        elif kind == 'rtf':
            data = ('{\\rtf1\\ansi ' + text + '}').encode()
        elif kind == 'json':
            data = json.dumps({'id': i, 'text': text}).encode()
        elif kind == 'csv':
            data = ('id,text\n' + '\n'.join(f'{n},{w}' for n, w in enumerate(text.split()))).encode()
        else:
            data = text.encode()
        with open(path, 'wb') as f:
            f.write(data)
        if i and i % 20000 == 0:
            print(f'  documents: {i:,}', flush=True)
    with open(marker, 'w') as f:
        f.write('ok')
    return time.perf_counter() - started


def timed_search(dll, name, request, runs=7):
    times = []
    answer = None
    for _ in range(runs):
        t = time.perf_counter()
        answer = call(dll, name, request)
        times.append((time.perf_counter() - t) * 1000)
    return statistics.median(times), answer


def folder_bytes(path):
    return sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(path) for f in fs)


# ---------------------------------------------------------------- run

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--names', type=int, default=1_000_000)
    ap.add_argument('--docs', type=int, default=100_000)
    ap.add_argument('--root', default=os.path.join(os.environ.get('TEMP', '.'), 'winhance-scale'))
    ap.add_argument('--out')
    ap.add_argument('--clean', action='store_true')
    a = ap.parse_args()
    if a.clean:
        shutil.rmtree(a.root, ignore_errors=True)
        return

    print(f'sandbox {a.root}: {a.names:,} names, {a.docs:,} documents', flush=True)
    made = make_sandbox(a.root, a.names, a.docs)
    if made:
        print(f'  made in {made:,.0f} s', flush=True)
    work = os.path.join(a.root, 'work')
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)

    dll = load_engine()
    base = memory()
    rows = []

    # Name index: a folder tree is walked (a whole NTFS drive would be read from its drive table instead).
    index_file = os.path.join(work, 'search-index.bin')
    t = time.perf_counter()
    info = call(dll, 'nexus_index_build', {'roots': [a.root], 'save_to': index_file})
    build_s = time.perf_counter() - t
    assert info.get('ok', True) is not False, info
    after = memory()
    entries = info.get('entries') or info.get('Entries')
    rows.append(('Name index: build (folder walk)', f'{build_s:,.1f} s for {entries:,} items'))
    rows.append(('Name index: file on disk', mb(os.path.getsize(index_file))))
    rows.append(('Name index: memory held', mb(after['private'] - base['private'])))
    for query in ('pelican', 'quartz_harbour', 'ext:pdf lantern', '*.mp4', 'doc_04', 'zzzz-no-match'):
        ms, ans = timed_search(dll, 'nexus_index_search', {'query': query, 'limit': 200})
        rows.append((f'Name search "{query}"', f'{ms:,.1f} ms ({ans.get("total", 0):,} found)'))
    t = time.perf_counter()
    dll.nexus_index_unload()
    ptr = dll.nexus_index_load(index_file.encode('utf-8'))  # takes the path itself, not JSON
    reloaded = json.loads(ctypes.string_at(ptr).decode('utf-8'))
    dll.nexus_free_string(ptr)
    rows.append(('Name index: load from disk', f'{time.perf_counter() - t:,.2f} s'))
    assert reloaded.get('ok', True) is not False, reloaded

    # Content index.
    cfile = os.path.join(work, 'content-index.bin')
    before = memory()
    t = time.perf_counter()
    build = call(dll, 'nexus_content_build', {'indexFile': cfile, 'folders': [os.path.join(a.root, 'docs')], 'ocr': False})
    cbuild_s = time.perf_counter() - t
    assert build.get('ok', True) is not False, build
    after = memory()
    rows.append(('Content index: build', f'{cbuild_s:,.1f} s for {build.get("files", 0):,} documents '
                 f'({folder_bytes(os.path.join(a.root, "docs")) / (1 << 20):,.0f} MB of files)'))
    rows.append(('Content index: file on disk', mb(os.path.getsize(cfile))))
    rows.append(('Content index: peak memory during build', mb(after['peakPrivate'] - base['private'])))
    t = time.perf_counter()
    again = call(dll, 'nexus_content_build', {'indexFile': cfile, 'folders': [os.path.join(a.root, 'docs')], 'ocr': False})
    rows.append(('Content index: update with nothing changed', f'{time.perf_counter() - t:,.1f} s (read {again.get("read", 0):,})'))
    for query in ('pelican', 'invoice receipt', '"granite velvet"', 'doc012345', 'zzzz-no-match'):
        ms, ans = timed_search(dll, 'nexus_content_search', {'indexFile': cfile, 'query': query, 'limit': 50})
        rows.append((f'Inside-files search {query}', f'{ms:,.1f} ms ({ans.get("total", 0):,} found)'))
    rows.append(('Process memory at the end (both indexes loaded)', mb(memory()['private'])))

    cpu = subprocess.run(['powershell', '-NoProfile', '-Command', '(Get-CimInstance Win32_Processor).Name'],
                         capture_output=True, text=True).stdout.strip()
    ram = subprocess.run(['powershell', '-NoProfile', '-Command',
                          '[math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory/1GB)'],
                         capture_output=True, text=True).stdout.strip()
    head = (f'# Scale test {datetime.date.today():%Y-%m-%d}\n\n'
            f'{a.names:,} file names and {a.docs:,} documents on {cpu}, {ram} GB RAM, SSD, '
            f'Windows {platform.version()}. Searches are the median of 7 runs, warm.\n\n'
            '| Measure | Result |\n|---------|--------|\n')
    text = head + ''.join(f'| {k} | {v} |\n' for k, v in rows)
    print(text)
    out = a.out or os.path.join(HERE, 'results', f'{datetime.date.today():%Y-%m-%d}-scale.md')
    os.makedirs(os.path.dirname(out), exist_ok=True)
    with open(out, 'w', encoding='utf-8') as f:
        f.write(text)
    print(f'written {out}')


if __name__ == '__main__':
    main()
