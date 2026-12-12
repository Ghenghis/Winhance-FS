"""Writes the winget manifest of a release (plan E2): the multi-file format (version, installer, default locale),
manifest schema 1.6.0, for the Setup installer of the release.

    python scripts/winget_manifest.py --version v2.4.0 --installer path\\to\\Winhance-FS-Setup-v2.4.0.exe --out <dir>

The installer URL is the release asset's download URL; its SHA-256 is computed from the file given, which must be
the file uploaded to the release (build-release.yml passes the Setup it built). Nothing is submitted anywhere:
tests/e2e/release_gate.py (step `winget`, also run by `s6`) checks the manifest against the release's files, and
`winget validate --manifest <dir>` checks it against the schema.
"""
import argparse
import hashlib
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
REPOSITORY = 'Ghenghis/Winhance-FS'
IDENTIFIER = 'Ghenghis.Winhance-FS'
MANIFEST_VERSION = '1.6.0'
# Inno Setup's uninstall key for the AppId in build-release.yml (installer-build): lets winget match the installed app.
PRODUCT_CODE = '{8F3C2A71-5B4E-4D2A-9C1E-6A7B3D9E2F14}_is1'


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest().upper()


def licence():
    """The licence named in LICENSE.txt (its 'License:' line), so the manifest says what the file says."""
    path = os.path.join(REPO, 'LICENSE.txt')
    if os.path.exists(path):
        for line in open(path, encoding='utf-8', errors='replace'):
            m = re.match(r'\s*License:\s*(.+)', line)
            if m:
                return m.group(1).strip()
    return 'See LICENSE.txt'


def quote(text):
    return "'" + text.replace("'", "''") + "'"


def manifests(version, installer):
    tag = version if version.startswith('v') else 'v' + version
    number = tag[1:]
    name = os.path.basename(installer)
    url = f'https://github.com/{REPOSITORY}/releases/download/{tag}/{name}'
    head = lambda kind: f'# yaml-language-server: $schema=https://aka.ms/winget-manifest.{kind}.{MANIFEST_VERSION}.schema.json\n\n'
    common = f'PackageIdentifier: {IDENTIFIER}\nPackageVersion: {number}\n'
    version_yaml = (head('version') + common + 'DefaultLocale: en-US\nManifestType: version\n'
                    f'ManifestVersion: {MANIFEST_VERSION}\n')
    installer_yaml = (head('installer') + common +
                      'MinimumOSVersion: 10.0.17763.0\n'
                      'InstallerType: inno\n'
                      'Scope: machine\n'
                      'InstallModes:\n- interactive\n- silent\n- silentWithProgress\n'
                      'UpgradeBehavior: install\n'
                      'ElevationRequirement: elevatesSelf\n'
                      f'ProductCode: {quote(PRODUCT_CODE)}\n'
                      'Installers:\n'
                      '- Architecture: x64\n'
                      f'  InstallerUrl: {url}\n'
                      f'  InstallerSha256: {sha256(installer)}\n'
                      f'ManifestType: installer\nManifestVersion: {MANIFEST_VERSION}\n')
    locale_yaml = (head('defaultLocale') + common +
                   'PackageLocale: en-US\n'
                   'Publisher: Ghenghis\n'
                   f'PublisherUrl: https://github.com/{REPOSITORY.split("/")[0]}\n'
                   f'PublisherSupportUrl: https://github.com/{REPOSITORY}/issues\n'
                   'PackageName: Winhance-FS\n'
                   f'PackageUrl: https://github.com/{REPOSITORY}\n'
                   f'License: {quote(licence())}\n'
                   f'LicenseUrl: https://github.com/{REPOSITORY}/blob/{tag}/LICENSE.txt\n'
                   'ShortDescription: Windows enhancement with a fast file manager, file search and space recovery.\n'
                   'Description: Winhance-FS tunes Windows and adds a File Manager with instant file-name search, search '
                   'inside files, Space Recovery, a Memory Cleaner and an Environment Doctor.\n'
                   'Tags:\n- file-manager\n- search\n- disk-space\n- optimization\n- windows\n'
                   f'ReleaseNotesUrl: https://github.com/{REPOSITORY}/releases/tag/{tag}\n'
                   f'ManifestType: defaultLocale\nManifestVersion: {MANIFEST_VERSION}\n')
    return {f'{IDENTIFIER}.yaml': version_yaml,
            f'{IDENTIFIER}.installer.yaml': installer_yaml,
            f'{IDENTIFIER}.locale.en-US.yaml': locale_yaml}


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--version', required=True, help='the release tag, e.g. v2.4.0')
    ap.add_argument('--installer', required=True, help='the Setup exe uploaded to the release')
    ap.add_argument('--out', required=True, help='folder for the three manifest files')
    a = ap.parse_args()
    if not os.path.isfile(a.installer):
        sys.exit(f'installer not found: {a.installer}')
    os.makedirs(a.out, exist_ok=True)
    for name, text in manifests(a.version, a.installer).items():
        with open(os.path.join(a.out, name), 'w', encoding='utf-8', newline='\n') as fh:
            fh.write(text)
        print(f'wrote {os.path.join(a.out, name)}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
