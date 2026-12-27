"""Writes THIRD-PARTY-NOTICES.md: the licences of everything Winhance-FS ships that it did not write (plan E7).

    python scripts/third_party_notices.py                 # writes THIRD-PARTY-NOTICES.md at the repository root
    python scripts/third_party_notices.py --out <file>    # somewhere else (the release build puts it in each zip)
    python scripts/third_party_notices.py --check         # exit 1 when the file at the root is out of date
    python scripts/third_party_notices.py --sbom <file> --version 2.4.0   # also the list of parts as CycloneDX 1.5 JSON

Rust: the crates compiled into nexus_core.dll for Windows with its default features, from `cargo metadata` (normal
dependencies only: build scripts, dev-dependencies and tests do not ship). Each crate's own licence files are
quoted; identical texts are printed once.
NuGet: the packages of the app and the MCP server, from `dotnet list package --include-transitive` (restore first),
with the licence from each package's .nuspec in the NuGet cache. Analyzer packages (build-time only) are left out.
Models: what the app downloads only when the user asks (plan D11), listed by hand in MODELS below; they are not in
the zip, but their licence applies once downloaded.

Needs cargo and dotnet on PATH; reads the cargo registry and the NuGet cache, writes nothing else.
"""
import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
SHIPPED_PROJECTS = ('src/Winhance.WPF/Winhance.WPF.csproj', 'src/Winhance.Mcp/Winhance.Mcp.csproj')
TARGET = 'x86_64-pc-windows-msvc'  # the three Windows targets have the same dependency graph
BUILD_ONLY = re.compile(r'(?i)(\.analyzers$|^microsoft\.codeanalysis\.|^stylecop\.|^roslynator\.|^meziantou\.analyzer$|'
                        r'^microsoft\.net\.illink\.tasks$|^microsoft\.sourcelink\.)')
# Plan D11: downloaded only after the user agrees (Search > Inside files > Get Model); pinned in SemanticSearchService.
MODELS = [
    {'name': 'all-MiniLM-L6-v2', 'by': 'sentence-transformers', 'revision': 'e4ce9877abf3edfe10b0d82785e83bdcb973e22e',
     'files': 'model.safetensors, vocab.txt (87 MB)', 'license': 'Apache-2.0',
     'url': 'https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2',
     'use': 'search by meaning (optional, off by default)'},
]
LICENSE_FILE = re.compile(r'(?i)^(licen[cs]e|copying|notice|unlicense)([-_.].*)?$')


def run(args, cwd=REPO):
    r = subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding='utf-8', errors='replace')
    if r.returncode != 0:
        sys.exit(f"{' '.join(args)} failed:\n{r.stderr.strip()[-2000:]}")
    return r.stdout


# ---------------------------------------------------------------- Rust

def rust_crates():
    meta = json.loads(run(['cargo', 'metadata', '--format-version', '1', '--manifest-path', 'src/Cargo.toml',
                           '--filter-platform', TARGET, '--locked']))
    packages = {p['id']: p for p in meta['packages']}
    nodes = {n['id']: n for n in meta['resolve']['nodes']}
    roots = [i for i in meta['workspace_members'] if packages[i]['name'] == 'nexus_core']
    seen, todo = set(), list(roots)
    while todo:
        node = nodes[todo.pop()]
        for dep in node['deps']:
            if any(k['kind'] is None for k in dep['dep_kinds']) and dep['pkg'] not in seen:
                seen.add(dep['pkg'])
                todo.append(dep['pkg'])
    crates = []
    for pid in seen:
        p = packages[pid]
        if p['source'] is None:  # our own workspace crates
            continue
        folder = os.path.dirname(p['manifest_path'])
        texts = []
        for name in sorted(os.listdir(folder)):
            path = os.path.join(folder, name)
            if LICENSE_FILE.match(name) and os.path.isfile(path):
                with open(path, encoding='utf-8', errors='replace') as fh:
                    texts.append((name, fh.read().strip()))
        if p.get('license_file') and not texts:
            path = os.path.join(folder, p['license_file'])
            if os.path.isfile(path):
                with open(path, encoding='utf-8', errors='replace') as fh:
                    texts.append((os.path.basename(path), fh.read().strip()))
        crates.append({'name': p['name'], 'version': p['version'], 'license': p.get('license') or p.get('license_file') or 'unknown',
                       'url': p.get('repository') or p.get('homepage') or f"https://crates.io/crates/{p['name']}",
                       'authors': ', '.join(p.get('authors') or []), 'texts': texts})
    return sorted(crates, key=lambda c: (c['name'].lower(), c['version']))


# ---------------------------------------------------------------- NuGet

def nuget_cache():
    out = run(['dotnet', 'nuget', 'locals', 'global-packages', '--list'])
    m = re.search(r'global-packages:\s*(.+)', out)
    return m.group(1).strip() if m else os.path.join(os.path.expanduser('~'), '.nuget', 'packages')


def nuspec_info(cache, pid, version):
    folder = os.path.join(cache, pid.lower(), version.lower())
    nuspec = os.path.join(folder, pid.lower() + '.nuspec')
    info = {'license': 'see project page', 'url': f'https://www.nuget.org/packages/{pid}/{version}', 'copyright': '', 'authors': ''}
    if not os.path.exists(nuspec):
        return info
    root = ET.parse(nuspec).getroot()
    meta = next((c for c in root if c.tag.endswith('metadata')), None)
    if meta is None:
        return info
    get = {c.tag.split('}')[-1]: c for c in meta}
    lic = get.get('license')
    if lic is not None and lic.get('type') == 'expression':
        info['license'] = lic.text.strip()
    elif lic is not None and lic.get('type') == 'file':
        info['license'] = f'see {lic.text.strip()} in the package'
    elif get.get('licenseUrl') is not None and get['licenseUrl'].text:
        info['license'] = get['licenseUrl'].text.strip()
    for key in ('projectUrl', 'copyright', 'authors'):
        if get.get(key) is not None and get[key].text:
            info['url' if key == 'projectUrl' else key] = get[key].text.strip()
    return info


def nuget_packages():
    found = {}
    for project in SHIPPED_PROJECTS:
        listing = json.loads(run(['dotnet', 'list', project, 'package', '--include-transitive', '--format', 'json']))
        for proj in listing.get('projects', []):
            for fw in proj.get('frameworks', []):
                for p in fw.get('topLevelPackages', []) + fw.get('transitivePackages', []):
                    if not BUILD_ONLY.search(p['id']):
                        found[(p['id'], p['resolvedVersion'])] = True
    cache = nuget_cache()
    out = []
    for pid, version in sorted(found, key=lambda k: (k[0].lower(), k[1])):
        out.append(dict(name=pid, version=version, **nuspec_info(cache, pid, version)))
    return out


# ---------------------------------------------------------------- the file

def render(crates, packages):
    lines = ['# Third-party notices', '',
             'Winhance-FS includes software written by others. Each piece is listed here with its licence. This file is',
             'generated by `scripts/third_party_notices.py`; do not edit it by hand.', '',
             f'- Search engine (nexus_core.dll, Rust): {len(crates)} crates',
             f'- App and MCP server (.NET): {len(packages)} NuGet packages',
             f'- Models downloaded only when the user asks: {len(MODELS)}', '',
             "Winhance-FS's own licence is in LICENSE.txt.", '',
             '## .NET packages', '', '| Package | Version | Licence | Project |', '|---|---|---|---|']
    for p in packages:
        lines.append(f"| {p['name']} | {p['version']} | {p['license']} | {p['url']} |")
    lines += ['', '## Models downloaded on request', '',
              'Not shipped in the zip: the app downloads a model only when the user clicks and agrees, from the pinned',
              'revision below, and checks each file against its SHA-256. The Apache-2.0 text is printed with the Rust',
              'crates below.', '', '| Model | By | Files | Licence | Revision | Source | Used for |', '|---|---|---|---|---|---|---|']
    for m in MODELS:
        lines.append(f"| {m['name']} | {m['by']} | {m['files']} | {m['license']} | {m['revision'][:8]} | {m['url']} | {m['use']} |")
    lines += ['', '## Rust crates (search engine)', '', '| Crate | Version | Licence | Project |', '|---|---|---|---|']
    for c in crates:
        lines.append(f"| {c['name']} | {c['version']} | {c['license']} | {c['url']} |")
    lines += ['', '## Licence texts of the Rust crates', '',
              'As shipped in each crate. A text that several crates share is printed once, with the crates it covers.', '']
    by_text = {}
    for c in crates:
        for name, text in c['texts']:
            key = hashlib.sha256(re.sub(r'\s+', ' ', text).encode()).hexdigest()
            entry = by_text.setdefault(key, {'text': text, 'crates': []})
            entry['crates'].append(f"{c['name']} {c['version']} ({name})")
    for entry in sorted(by_text.values(), key=lambda e: e['crates'][0].lower()):
        lines += ['### ' + ', '.join(entry['crates']), '', '```text', entry['text'].replace('```', "'''"), '```', '']
    missing = [f"{c['name']} {c['version']} ({c['license']})" for c in crates if not c['texts']]
    if missing:
        lines += ['### Crates without a licence file in their package', '',
                  'Their licence is the SPDX expression in the table above; the standard text of that licence applies.', '']
        lines += [f'- {m}' for m in missing] + ['']
    return '\n'.join(lines).rstrip() + '\n'


def sbom(crates, packages, version):
    """The same list for programs that look for known problems in parts (a software bill of materials, CycloneDX 1.5)."""
    def licence(text):
        return [{'license': {'id': text}} if re.fullmatch(r'(MIT|Apache-2\.0|BSD-[23]-Clause|ISC|Zlib|Unlicense|MPL-2\.0|MS-PL)', text)
                else {'expression': text} if re.fullmatch(r'[A-Za-z0-9.+()-]+( (OR|AND|WITH) [A-Za-z0-9.+()-]+)+', text)
                else {'license': {'name': text}}]

    def part(p, kind):
        return {'type': 'library', 'bom-ref': f"pkg:{kind}/{p['name']}@{p['version']}", 'name': p['name'], 'version': p['version'],
                'purl': f"pkg:{kind}/{p['name']}@{p['version']}", 'licenses': licence(p['license']),
                'externalReferences': [{'type': 'website', 'url': p['url']}]}
    return {
        'bomFormat': 'CycloneDX', 'specVersion': '1.5', 'version': 1,
        'metadata': {'component': {'type': 'application', 'bom-ref': 'winhance-fs', 'name': 'Winhance-FS', 'version': version,
                                   'purl': f'pkg:github/Ghenghis/Winhance-FS@v{version}'},
                     'tools': {'components': [{'type': 'application', 'name': 'scripts/third_party_notices.py'}]}},
        'components': [part(p, 'nuget') for p in packages] + [part(c, 'cargo') for c in crates]
        + [{'type': 'machine-learning-model', 'bom-ref': f"model:{m['name']}", 'name': m['name'], 'version': m['revision'], 'licenses': licence(m['license']),
            'description': 'Not in the download: ' + m['use'], 'externalReferences': [{'type': 'distribution', 'url': m['url']}]} for m in MODELS],
    }


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--out', default=os.path.join(REPO, 'THIRD-PARTY-NOTICES.md'))
    ap.add_argument('--check', action='store_true', help='exit 1 when the file is out of date (writes nothing)')
    ap.add_argument('--sbom', help='also write the list of parts as CycloneDX JSON to this file')
    ap.add_argument('--version', default='0.0.0')
    a = ap.parse_args()
    crates, packages = rust_crates(), nuget_packages()
    text = render(crates, packages)
    if a.sbom:
        os.makedirs(os.path.dirname(os.path.abspath(a.sbom)), exist_ok=True)
        with open(a.sbom, 'w', encoding='utf-8', newline='\n') as fh:
            json.dump(sbom(crates, packages, a.version.removeprefix('v')), fh, indent=1, ensure_ascii=False)
        print(f'wrote {a.sbom}: {len(crates) + len(packages)} parts')
    if a.check:
        current = open(a.out, encoding='utf-8').read() if os.path.exists(a.out) else ''
        if current != text:
            print(f'{a.out} is out of date: run python scripts/third_party_notices.py')
            return 1
        print(f'{a.out} is up to date')
        return 0
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    with open(a.out, 'w', encoding='utf-8', newline='\n') as fh:
        fh.write(text)
    print(f'wrote {a.out}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
