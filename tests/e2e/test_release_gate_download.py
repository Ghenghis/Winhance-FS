"""Unit tests for the release gate's download step (release_gate.fetch_assets). Nothing is downloaded: a stand-in
fetch writes the files into a temporary folder.

  python -m unittest tests/e2e/test_release_gate_download.py
"""
import hashlib
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import release_gate  # noqa: E402

PAYLOAD = b'release payload'
OTHER = b'an older build'


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


class FetchAssetsTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.dir = self._tmp.name
        self.fetched = []

    def tearDown(self):
        self._tmp.cleanup()

    def write(self, name, data):
        with open(os.path.join(self.dir, name), 'wb') as fh:
            fh.write(data)

    def fetch_with(self, files):
        """A fetch that serves `files` (name -> bytes); a name missing from it fails like a dropped download."""
        def fetch(name):
            self.fetched.append(name)
            if name not in files:
                return False
            self.write(name, files[name])
            return True
        return fetch

    def run_gate(self, files):
        names = ['Setup.exe', 'Setup.exe.sha256']
        return release_gate.fetch_assets(self.dir, names, self.fetch_with(files), attempts=3, pause=lambda attempt: None)

    def test_a_checksum_that_never_downloads_fails_even_with_an_older_copy_here(self):
        # A previous run left a checksum and a matching payload; this run cannot download the checksum.
        self.write('Setup.exe', OTHER)
        self.write('Setup.exe.sha256', f'{sha(OTHER)}  Setup.exe\n'.encode())

        failed = self.run_gate({'Setup.exe': PAYLOAD})

        self.assertIn('Setup.exe.sha256', failed)
        self.assertEqual(self.fetched.count('Setup.exe.sha256'), 3, 'every attempt is made')
        self.assertFalse(os.path.exists(os.path.join(self.dir, 'Setup.exe.sha256')),
                         'the stale checksum is removed so nothing is checked against it')
        self.assertIn('Setup.exe', self.fetched, 'the cached payload is not reused without a refreshed checksum')

    def test_a_cached_payload_is_kept_when_it_matches_the_checksum_refreshed_now(self):
        self.write('Setup.exe', PAYLOAD)

        failed = self.run_gate({'Setup.exe.sha256': f'{sha(PAYLOAD)}  Setup.exe\n'.encode()})

        self.assertEqual(failed, [])
        self.assertEqual(self.fetched, ['Setup.exe.sha256'])

    def test_a_cached_payload_that_does_not_match_is_downloaded_again(self):
        self.write('Setup.exe', OTHER)

        failed = self.run_gate({'Setup.exe.sha256': f'{sha(PAYLOAD)}  Setup.exe\n'.encode(), 'Setup.exe': PAYLOAD})

        self.assertEqual(failed, [])
        self.assertEqual(self.fetched, ['Setup.exe.sha256', 'Setup.exe'])

    def test_a_payload_that_keeps_mismatching_fails(self):
        failed = self.run_gate({'Setup.exe.sha256': f'{sha(PAYLOAD)}  Setup.exe\n'.encode(), 'Setup.exe': OTHER})

        self.assertEqual(failed, ['Setup.exe'])
        self.assertEqual(self.fetched.count('Setup.exe'), 3)


if __name__ == '__main__':
    unittest.main()
