"""One release command (plan E8).

    python scripts/release.py 2.4.0 --dry-run      # what would change, and the release page text; changes nothing
    python scripts/release.py 2.4.0                # sets the version, dates the CHANGELOG section, writes the notes
    python scripts/release.py 2.4.0 --publish      # after the version change is merged to main: the draft release
    python scripts/release.py 2.4.0 --check-draft  # only checks the draft's files and their SHA-256

Without --publish, the version is set in every place that holds it (the app and MCP server projects, the engine's
Cargo.toml and its Cargo.lock entry), the CHANGELOG section of the version (`## [Unreleased]` or `## [2.4.0]`) gets
today's date (--date to choose), and docs/release-notes/v<version>.md is started from that section when it does
not exist yet. Commit that, open a PR, merge it.

With --publish nothing in the working tree changes: main on GitHub must already have the version, the dated section
and the notes. Then `gh workflow run build-release.yml --ref main -f version=v<version> -f draft=true` starts the
release build, the run is followed to its end, and the draft release's files are checked: the files the release
needs are there, each has its .sha256, and every .sha256 matches the SHA-256 GitHub computed for its file.

This script never creates, moves or deletes a tag and never publishes a release: publishing the checked draft (which
creates the tag) is done by hand on GitHub after the release gate (tests/e2e/release_gate.py).

--root runs it on a copy of the repository (tests).
"""
import argparse
import datetime
import json
import os
import re
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPOSITORY = 'Ghenghis/Winhance-FS'
WORKFLOW = 'build-release.yml'
VERSION_RE = re.compile(r'^\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?$')

# Files the release must have (the release gate starts or checks each); every other package is reported only.
REQUIRED = ('Winhance-FS-Setup-{v}.exe', 'Winhance-x64-{v}.zip', 'Winhance-x64-Portable-{v}.zip',
            'Winhance-x64-FrameworkDependent-{v}.zip', 'Winhance-x86-Portable-{v}.zip', 'Winhance-ARM64-{v}.zip',
            'Winhance-ARM64-Portable-{v}.zip', 'Winhance-FS-MCP-x64-{v}.zip', 'Winhance-FS-MCP-ARM64-{v}.zip',
            'Winhance-WinGet-Manifest-{v}.zip')
OPTIONAL = tuple(f'Winhance-{a}-{k}{{v}}.zip' for a in ('x64', 'x86', 'ARM64') for k in ('FrameworkDependent-Portable-',)) + (
    'Winhance-x86-{v}.zip', 'Winhance-x86-FrameworkDependent-{v}.zip', 'Winhance-ARM64-FrameworkDependent-{v}.zip',
    'Winhance-x64-{v}.msix', 'Winhance-x86-{v}.msix', 'Winhance-arm64-{v}.msix', 'Winhance-{v}.msixbundle',
    'Winhance-MSIX-x64-{v}.zip', 'Winhance-MSIX-x86-{v}.zip', 'Winhance-MSIX-arm64-{v}.zip',
    'Winhance-x64-{v}.appx', 'Winhance-x86-{v}.appx', 'Winhance-{v}.appxbundle', 'Winhance-APPX-x64-{v}.zip',
    'Winhance-APPX-x86-{v}.zip', 'Winhance-MSI-x64-{v}.zip', 'Winhance-Squirrel-{v}.zip', 'Winhance-ClickOnce-{v}.zip')


class Failure(Exception):
    pass


# ---------------------------------------------------------------- files

def read(path):
    with open(path, encoding='utf-8-sig', newline='') as fh:
        return fh.read()


def write(path, text, bom):
    with open(path, 'w', encoding='utf-8-sig' if bom else 'utf-8', newline='') as fh:
        fh.write(text)


def has_bom(path):
    with open(path, 'rb') as fh:
        return fh.read(3) == b'\xef\xbb\xbf'


def numeric(version):
    return version.split('-')[0] + '.0'


def replace_once(text, pattern, value, what, path):
    new, n = re.subn(pattern, lambda m: m.group(1) + value + m.group(3), text, count=1, flags=re.M | re.S)
    if n == 0:
        raise Failure(f'{path}: {what} not found')
    return new


def version_edits(root, version, source=None):
    """(path, old text, new text) for every file that holds the version; `source(rel)` reads a file (default: from
    `root`)."""
    source = source or (lambda rel: read(os.path.join(root, rel)))
    edits = []
    num = numeric(version)
    for rel, tags in (('src/Winhance.WPF/Winhance.WPF.csproj', ('Version', 'FileVersion', 'AssemblyVersion', 'InformationalVersion')),
                      ('src/Winhance.Mcp/Winhance.Mcp.csproj', ('Version', 'FileVersion', 'AssemblyVersion', 'InformationalVersion'))):
        old = source(rel)
        new = old
        for tag in tags:
            pattern = rf'(<{tag}>)([^<]*)(</{tag}>)'
            if tag == 'InformationalVersion' and not re.search(pattern, new):
                continue  # optional in a project
            new = replace_once(new, pattern, num if tag in ('FileVersion', 'AssemblyVersion') else version, f'<{tag}>', rel)
        edits.append((rel, old, new))
    rel = 'src/Cargo.toml'
    old = source(rel)
    edits.append((rel, old, replace_once(old, r'(\[workspace\.package\][^\[]*?^version = ")([^"]*)(")', version, '[workspace.package] version', rel)))
    # Cargo.lock: the entry of every workspace crate that takes the workspace version (cargo --locked refuses a stale one).
    members = re.search(r'^members\s*=\s*\[([^\]]*)\]', old, flags=re.M)
    crates = []
    for member in re.findall(r'"([^"]+)"', members.group(1) if members else ''):
        manifest = source(f'src/{member}/Cargo.toml')
        name = re.search(r'^name\s*=\s*"([^"]+)"', manifest, flags=re.M)
        if name and re.search(r'^version\.workspace\s*=\s*true', manifest, flags=re.M):
            crates.append(name.group(1))
    rel = 'src/Cargo.lock'
    old = source(rel)
    new = old
    for crate in crates or ['nexus_core']:
        new = replace_once(new, rf'(^name = "{re.escape(crate)}"\r?\nversion = ")([^"]*)(")', version, f'the {crate} entry', rel)
    edits.append((rel, old, new))
    return edits


def changelog_section(text, version):
    """(start, end, heading) of the CHANGELOG section of `version`, or of `## [Unreleased]`; None when neither."""
    heads = list(re.finditer(r'^## \[([^\]]+)\][^\r\n]*', text, flags=re.M))
    for i, m in enumerate(heads):
        if m.group(1) in (version, 'Unreleased'):
            end = heads[i + 1].start() if i + 1 < len(heads) else len(text)
            return m.start(), end, m.group(0)
    return None


def changelog_edit(root, version, date):
    rel = 'CHANGELOG.md'
    old = read(os.path.join(root, rel))
    found = changelog_section(old, version)
    if not found:
        raise Failure(f'{rel} has no "## [{version}]" or "## [Unreleased]" section: write what changed first')
    start, _, heading = found
    dated = f'## [{version}] - {date}'
    if re.fullmatch(rf'## \[{re.escape(version)}\] - \d{{4}}-\d{{2}}-\d{{2}}', heading.strip()):
        dated = heading.strip()  # already dated: kept
    return rel, old, old[:start] + dated + old[start + len(heading):]


def section_body(changelog, version):
    found = changelog_section(changelog, version)
    if not found:
        return ''
    start, end, heading = found
    body = changelog[start + len(heading):end]
    return re.sub(r'\n-{3,}\s*$', '', body.replace('\r\n', '\n')).strip()


def notes_skeleton(version, changelog):
    body = section_body(changelog, version)
    body = re.sub(r'^### ', '### ', body, flags=re.M)
    return (f'## Winhance-FS {version}: <one line: what this release is about>\n\n'
            f'{body or "<What changed, for the people who use it.>"}\n\n'
            '### How it was checked\n'
            '<Fill in after the release gate: downloads and SHA-256, install, repair, uninstall, upgrade, portable copies,\n'
            'MCP smoke test, UI sweeps, resilience cases, soak.>\n')


# ---------------------------------------------------------------- the release page (as build-release.yml writes it)

def expected_files(tag):
    return [n.format(v=tag) for n in REQUIRED], [n.format(v=tag) for n in OPTIONAL]


def release_page(tag, notes):
    required, optional = expected_files(tag)
    lines = [notes.rstrip(), '', '---', '', '### Which file should I download?', '',
             f'- **Most people:** `Winhance-FS-Setup-{tag}.exe` (installer with Start Menu entry and uninstaller)',
             f'- **No install:** `Winhance-x64-Portable-{tag}.zip` (self-contained, unzip and run `Winhance.exe`)',
             '- **Already have the .NET 9 Desktop Runtime:** a `FrameworkDependent` zip (smaller)',
             '- **32-bit / ARM devices:** the `x86` / `ARM64` zips',
             f'- **AI assistants (Claude, VS Code, Windsurf, Cursor):** `Winhance-FS-MCP-x64-{tag}.zip`, a read-only MCP server (one exe, see its README)',
             '', 'Windows 10 or 11. Winhance-FS asks for administrator rights when it starts.', '',
             '### Files in this release', '']
    lines += [f'- `{n}`' for n in sorted(required + optional)]
    lines += ['', '', '### The files are not code-signed', '',
              'Windows SmartScreen may say "Windows protected your PC" the first time you run one. Check the download first:',
              'in PowerShell, `Get-FileHash .\\<file> -Algorithm SHA256` must print the same value as the file\'s `.sha256` file',
              'and the list below. Then choose **More info**, then **Run anyway**.', '',
              '### Checksums (SHA256)', '', '```', '<one line per file, written by the release build>', '```']
    return '\n'.join(lines) + '\n'


# ---------------------------------------------------------------- GitHub

def run(args, root, check=True, capture=True):
    r = subprocess.run(args, cwd=root, capture_output=capture, text=True, encoding='utf-8', errors='replace')
    if check and r.returncode != 0:
        raise Failure(f"{' '.join(args)} failed: {(r.stderr or r.stdout or '').strip()[-800:]}")
    return r.stdout if capture else ''


def on_main(root, rel):
    return run(['git', 'show', f'origin/main:{rel}'], root)


def check_main(root, version, tag):
    """main on GitHub has the version everywhere, the dated CHANGELOG section and the notes."""
    run(['git', 'fetch', '--quiet', 'origin', 'main'], root)
    problems = []
    for rel, old, new in version_edits(root, version, lambda rel: on_main(root, rel)):
        if old != new:
            problems.append(f'{rel} does not have version {version} on main')
    log = on_main(root, 'CHANGELOG.md')
    if not re.search(rf'^## \[{re.escape(version)}\] - \d{{4}}-\d{{2}}-\d{{2}}', log, flags=re.M):
        problems.append(f'CHANGELOG.md on main has no dated "## [{version}] - <date>" section')
    try:
        on_main(root, f'docs/release-notes/{tag}.md')
    except Failure:
        problems.append(f'docs/release-notes/{tag}.md is not on main')
    return problems


def releases(root):
    return json.loads(run(['gh', 'api', f'repos/{REPOSITORY}/releases?per_page=50'], root))


def draft_of(root, tag):
    found = [r for r in releases(root) if r.get('tag_name') == tag]
    return found[0] if found else None


def check_draft(root, tag):
    """The draft's files: the required ones are there, each has a .sha256, and every .sha256 matches GitHub's own
    SHA-256 of its file. Returns the list of problems (empty: all good)."""
    rel = draft_of(root, tag)
    if not rel:
        return [f'no release {tag} on GitHub']
    if not rel.get('draft'):
        print(f'release {tag} is published (not a draft): its files are checked, nothing is changed')
    assets = {a['name']: a for a in rel.get('assets', [])}
    required, optional = expected_files(tag)
    problems = [f'missing: {n}' for n in required if n not in assets]
    problems += [f'missing: {n}.sha256' for n in required if n in assets and n + '.sha256' not in assets]
    checked = 0
    for name, asset in sorted(assets.items()):
        if not name.endswith('.sha256'):
            continue
        target = assets.get(name[:-len('.sha256')])
        if not target:
            problems.append(f'{name} has no file beside it')
            continue
        text = run(['gh', 'api', '-H', 'Accept: application/octet-stream', f'repos/{REPOSITORY}/releases/assets/{asset["id"]}'], root)
        written = (text.split() or [''])[0].upper()
        digest = (target.get('digest') or '').lower()
        if not digest.startswith('sha256:'):
            problems.append(f'{target["name"]}: GitHub gives no SHA-256 for it (download it and run the release gate)')
            continue
        if written != digest[len('sha256:'):].upper():
            problems.append(f'{target["name"]}: .sha256 says {written}, GitHub computed {digest[7:].upper()}')
        checked += 1
    present = [n for n in optional if n in assets]
    print(f'draft {tag}: {len(assets)} files; {checked} SHA-256 checked; '
          f'{len(required) - sum(1 for n in required if n not in assets)}/{len(required)} required files; '
          f'{len(present)}/{len(optional)} other packages')
    for n in optional:
        if n not in assets:
            print(f'  (not in this release: {n})')
    return problems


def publish(root, version, tag, dry):
    problems = check_main(root, version, tag)
    if problems:
        raise Failure('main is not ready for the release build:\n  ' + '\n  '.join(problems))
    existing = draft_of(root, tag)
    if existing and not existing.get('draft'):
        raise Failure(f'release {tag} is already published: a new release needs a new version')
    command = ['gh', 'workflow', 'run', WORKFLOW, '--repo', REPOSITORY, '--ref', 'main', '-f', f'version={tag}', '-f', 'draft=true']
    if dry:
        print('would run: ' + ' '.join(command))
        return []
    started = datetime.datetime.now(datetime.timezone.utc)
    run(command, root)
    print(f'started {WORKFLOW} for {tag} (draft); waiting for the run to appear...')
    run_id = None
    for _ in range(30):
        time.sleep(5)
        listing = json.loads(run(['gh', 'run', 'list', '--repo', REPOSITORY, '--workflow', WORKFLOW, '--event', 'workflow_dispatch',
                                  '--limit', '5', '--json', 'databaseId,createdAt'], root))
        fresh = [r for r in listing if datetime.datetime.fromisoformat(r['createdAt'].replace('Z', '+00:00')) >= started - datetime.timedelta(seconds=30)]
        if fresh:
            run_id = fresh[0]['databaseId']
            break
    if not run_id:
        raise Failure('the release build did not start (gh run list shows no new run)')
    print(f'following run {run_id} (https://github.com/{REPOSITORY}/actions/runs/{run_id})')
    watched = subprocess.run(['gh', 'run', 'watch', str(run_id), '--repo', REPOSITORY, '--exit-status', '--interval', '60'], cwd=root)
    if watched.returncode != 0:
        print(f'the release build did not finish cleanly (exit {watched.returncode}); the draft is checked anyway')
    return check_draft(root, tag)


# ---------------------------------------------------------------- main

def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('version', help='e.g. 2.4.0 (a leading v is allowed)')
    ap.add_argument('--dry-run', action='store_true', help='print what would change and the release page; change nothing')
    ap.add_argument('--publish', action='store_true', help='start the draft release build from main and check its files')
    ap.add_argument('--check-draft', action='store_true', help='only check the draft release\'s files and SHA-256')
    ap.add_argument('--date', default=datetime.date.today().isoformat(), help='the CHANGELOG date (default today)')
    ap.add_argument('--root', default=os.path.dirname(HERE), help='the repository (default: this one)')
    a = ap.parse_args()
    version = a.version[1:] if a.version.startswith('v') else a.version
    if not VERSION_RE.match(version):
        print(f'not a version: {a.version} (expected like 2.4.0 or 2.4.0-rc1)')
        return 2
    if not re.fullmatch(r'\d{4}-\d{2}-\d{2}', a.date):
        print(f'not a date: {a.date} (expected YYYY-MM-DD)')
        return 2
    tag = 'v' + version
    root = os.path.abspath(a.root)
    try:
        if a.check_draft:
            problems = check_draft(root, tag)
        elif a.publish:
            problems = publish(root, version, tag, a.dry_run)
        else:
            problems = prepare(root, version, tag, a.date, a.dry_run)
    except Failure as e:
        print(f'STOPPED: {e}')
        return 1
    for p in problems:
        print(f'PROBLEM: {p}')
    return 1 if problems else 0


def prepare(root, version, tag, date, dry):
    edits = version_edits(root, version) + [changelog_edit(root, version, date)]
    notes_rel = f'docs/release-notes/{tag}.md'
    notes_path = os.path.join(root, notes_rel)
    changelog = edits[-1][2]
    notes = read(notes_path) if os.path.exists(notes_path) else notes_skeleton(version, changelog)
    for rel, old, new in edits:
        if old == new:
            print(f'unchanged: {rel}')
            continue
        changed = [(o, n) for o, n in zip(old.splitlines(), new.splitlines()) if o != n]
        print(f"{'would change' if dry else 'changed'}: {rel}")
        for o, n in changed[:6]:
            print(f'    - {o.strip()}\n    + {n.strip()}')
        if not dry:
            write(os.path.join(root, rel), new, has_bom(os.path.join(root, rel)))
    if os.path.exists(notes_path):
        print(f'kept: {notes_rel} (already written)')
    elif dry:
        print(f'would write: {notes_rel} (started from the CHANGELOG section)')
    else:
        os.makedirs(os.path.dirname(notes_path), exist_ok=True)
        with open(notes_path, 'w', encoding='utf-8', newline='\n') as fh:
            fh.write(notes)
        print(f'wrote: {notes_rel} (started from the CHANGELOG section: finish it)')
    print('\n================ release page text ================\n')
    print(release_page(tag, notes))
    print('================\n')
    if dry:
        print('Dry run: nothing was changed.')
    else:
        print(f'Next: finish {notes_rel}, commit, open a PR and merge it; then run\n'
              f'  python scripts/release.py {version} --publish')
    return []


if __name__ == '__main__':
    sys.exit(main())
