"""Checks what a release must have before it is built or published (after HermesProof's truth gates).

    python scripts/release_gates.py                    # CI: everything that can be told from the files
    python scripts/release_gates.py --version v2.4.0   # the release build: the version, its notes and its changelog entry too
    python scripts/release_gates.py --files <folder>   # after the build: writes SHA256SUMS.txt over the release files, having
                                                       # compared each with the .sha256 written where it was built

- Every action a workflow uses is pinned to a commit: a tag can be moved to other code, a commit cannot.
- The app, the MCP server and the search engine have one version, and it is the one that is released.
- No tracked file holds a key or token, and none that ships names a folder of the developer's PC.
- Every page, picture and heading the user guide links to is there.
Reads only (except SHA256SUMS.txt); exits 1 and says what is wrong.
"""
import argparse
import hashlib
import os
import re
import subprocess
import sys

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RELEASE_FILES = ('.zip', '.exe', '.msix', '.msixbundle', '.appx', '.appxbundle', '.nupkg', '.json')
SECRETS = {
    'a private key': r'-----BEGIN (?:RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY(?: BLOCK)?-----\s*[A-Za-z0-9+/]',
    'a GitHub token': r'\bgh[pousr]_[A-Za-z0-9]{36}\b|\bgithub_pat_[A-Za-z0-9_]{60,}',
    'a GitLab token': r'\bglpat-[A-Za-z0-9_-]{20}\b',
    'an AWS key': r'\bAKIA[0-9A-Z]{16}\b',
    'a Slack token': r'\bxox[abpr]-[A-Za-z0-9-]{20,}',
    'an AI provider key': r'\bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{32,}',
    'a Hugging Face token': r'\bhf_[A-Za-z0-9]{34}\b',
}
# Tests need text that looks like a key. They say so on the line.
MADE_UP = re.compile(r'(?i)made.?up|example|fake|not.a.real|0123456789|abcdef|1234567890|xxxx')


def tracked(*folders):
    out = subprocess.run(['git', 'ls-files', '-z', *folders], cwd=REPO, capture_output=True, text=True, encoding='utf-8', check=True).stdout
    return [f for f in out.split('\0') if f and os.path.isfile(os.path.join(REPO, f))]


def text_of(path):
    full = os.path.join(REPO, path)
    if os.path.getsize(full) > 4_000_000:
        return ''
    with open(full, 'rb') as fh:
        data = fh.read()
    return '' if b'\0' in data[:4096] else data.decode('utf-8', 'replace')


def actions_pinned():
    for path in tracked('.github/workflows'):
        for n, line in enumerate(text_of(path).splitlines(), 1):
            m = re.match(r'\s*-?\s*uses:\s*([^\s#]+)', line)
            if m and not m[1].startswith('./') and not re.search(r'@[0-9a-f]{40}$', m[1]):
                yield f'{path}:{n} uses {m[1]}, which can be moved to other code: pin it to a commit'


def versions(wanted):
    found = {}
    for path, pattern in (('src/Cargo.toml', r'(?m)^version = "([^"]+)"'),
                          *((p, rf'<{t}>([^<]+)</{t}>') for p in ('src/Winhance.WPF/Winhance.WPF.csproj', 'src/Winhance.Mcp/Winhance.Mcp.csproj')
                            for t in ('Version', 'FileVersion', 'AssemblyVersion', 'InformationalVersion'))):
        for v in re.findall(pattern, text_of(path))[:1]:
            found[f'{path} ({pattern[1:].split(">")[0] if pattern[0] == "<" else "version"})'] = re.sub(r'^(\d+\.\d+\.\d+)\.0$', r'\1', v)
    if len(found) < 6:
        yield f'only {len(found)} version numbers were found; this check no longer fits the project files'
    version = wanted.removeprefix('v') if wanted else found.get('src/Winhance.WPF/Winhance.WPF.csproj (Version)')
    for where, v in found.items():
        if v != version:
            yield f'{where} says {v}, not {version}'
    if wanted:
        if not re.fullmatch(r'v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?', wanted):
            yield f'{wanted} is not a version tag such as v2.4.0'
        if not re.search(rf'(?m)^## \[{re.escape(version)}\]', text_of('CHANGELOG.md')):
            yield f'CHANGELOG.md has no entry "## [{version}]"'
        notes = f'docs/release-notes/v{version}.md'
        if not os.path.exists(os.path.join(REPO, notes)):
            yield f'{notes} is missing: the release page shows it'


def no_secrets():
    for path in tracked():
        text = text_of(path)
        for what, pattern in SECRETS.items():
            for m in re.finditer(pattern, text):
                line = text.count('\n', 0, m.start())
                if not MADE_UP.search(text.splitlines()[line]):
                    yield f'{path}:{line + 1} holds what looks like {what}'


def no_private_folders():
    # The user name of whoever builds; in CI there is none to find.
    home = os.path.basename(os.path.expanduser('~'))
    pattern = re.compile(rf'(?i)[A-Z]:[\\/]{{1,2}}Users[\\/]{{1,2}}{re.escape(home)}[\\/]')
    for path in tracked('src', 'docs/guide', 'docs/index.html'):
        for m in pattern.finditer(text_of(path)):
            yield f'{path}: {m[0]} is a folder of this PC'
            break


def guide_links():
    """Every page, picture and heading the user guide links to is there (the guide ships with the app)."""
    pages = {f: text_of(f) for f in tracked('docs') if f.endswith('.html')}
    ids = {f: set(re.findall(r'\bid="([^"]+)"', t)) for f, t in pages.items()}
    for page, text in pages.items():
        for link in set(re.findall(r'\b(?:href|src|srcset)="([^"]+)"', text)):
            if re.match(r'(?i)[a-z][a-z0-9+.-]*:', link):
                continue
            path, _, anchor = link.partition('#')
            target = os.path.normpath(os.path.join(os.path.dirname(page), path)).replace('\\', '/') if path else page
            if not os.path.exists(os.path.join(REPO, target)):
                yield f'{page} links to {link}, which is not there'
            elif anchor and target in ids and anchor not in ids[target]:
                yield f'{page} links to {link}, but that page has no such heading'


def checksums(folder):
    files = sorted((os.path.join(d, f) for d, _, names in os.walk(folder) for f in names if f.endswith(RELEASE_FILES)), key=os.path.basename)
    if not files:
        yield f'{folder} holds no release files'
        return
    names, lines = set(), []
    for path in files:
        name, digest = os.path.basename(path), hashlib.sha256()
        if name in names:
            yield f'{name} is there twice'
        names.add(name)
        with open(path, 'rb') as fh:
            for block in iter(lambda: fh.read(1 << 20), b''):
                digest.update(block)
        lines.append(f'{digest.hexdigest()}  {name}')
        if name.endswith('.json'):
            continue  # the list of parts is made here, not in a build job
        if not os.path.exists(path + '.sha256'):
            yield f'{name} has no .sha256 from the job that built it'
        elif open(path + '.sha256', encoding='utf-8-sig').read().split()[0].lower() != digest.hexdigest():
            yield f'{name} is not the file that was built: its SHA-256 differs'
    with open(os.path.join(folder, 'SHA256SUMS.txt'), 'w', encoding='utf-8', newline='\n') as fh:
        fh.write('\n'.join(lines) + '\n')
    print(f'SHA256SUMS.txt: {len(lines)} files')


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--version', default='')
    ap.add_argument('--files')
    a = ap.parse_args()
    gates = {'the release files': checksums(a.files)} if a.files else {
        'actions are pinned': actions_pinned(), 'one version': versions(a.version), 'no keys or tokens': no_secrets(), 'no private folders': no_private_folders(), 'the guide leads somewhere': guide_links()}
    bad = 0
    for name, problems in gates.items():
        problems = list(problems)
        print(f"{'FAIL' if problems else 'PASS'}  {name}")
        for p in problems:
            print('      ' + p)
        bad += len(problems)
    return 1 if bad else 0


if __name__ == '__main__':
    sys.exit(main())
