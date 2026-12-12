"""Plan D1 and D2 (Inside files): more formats and the OCR language picker.

D2: old Office files (.doc, .xls, .ppt), an Outlook .msg, an .eml, a .zip and an .mp3 are indexed and found by their
words. The old Office and Outlook samples are the engine's own fixtures (written by Windows' compound-file code).
D1: the Inside files panel has an "OCR language" picker listing Windows' default and the installed OCR languages;
picking one says the next build reads pictures again in it. The sweep keeps its own content index and settings
(WINHANCE_CONTENT_INDEX, see e2e.py): nothing here changes the user's own.
"""
import os
import re
import shutil
import struct
import time
import uuid
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
FIXTURES = os.path.join(HERE, '..', '..', 'src', 'nexus_core', 'tests', 'fixtures', 'd2')


def mp3(title: str, artist: str) -> bytes:
    """An MP3 with an ID3v2.3 tag (title and artist) and one empty audio frame."""
    def frame(fid: str, text: str) -> bytes:
        body = b'\x03' + text.encode('utf-8')
        return fid.encode('ascii') + struct.pack('>I', len(body)) + b'\0\0' + body
    frames = frame('TIT2', title) + frame('TPE1', artist)
    n = len(frames)
    size = bytes([(n >> 21) & 0x7F, (n >> 14) & 0x7F, (n >> 7) & 0x7F, n & 0x7F])
    return b'ID3\x03\x00\x00' + size + frames + b'\xff\xfb\x90\x00' + bytes(400)


def install(e2e):
    ui, check, shot, wait, SB = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.SB

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def names_under(folder):
        f = folder.lower().rstrip('\\') + '\\'
        return [n for n in names(folder[:2]) if n.lower().startswith(f)]

    def open_inside_files():
        ui('tab', Value='Search'); time.sleep(1.5)
        ui('radio', Name='Search inside files'); time.sleep(1.5)

    def combo_index(name):
        for line in ui('combos').splitlines():
            m = re.match(r'\[(\d+)\] (.*?) = ', line)
            if m and m.group(2) == name:
                return int(m.group(1))
        return -1

    def formats_cf() -> None:
        word = 'zq' + uuid.uuid4().hex[:8]
        folder = os.path.join(SB, 'complete-formats')
        shutil.rmtree(folder, ignore_errors=True)
        os.makedirs(folder)
        for ext in ('doc', 'xls', 'ppt', 'msg'):
            shutil.copy(os.path.join(FIXTURES, 'windows-written.' + ext), os.path.join(folder, 'sample.' + ext))
        with open(os.path.join(folder, 'invite.eml'), 'w', encoding='utf-8', newline='') as fh:
            fh.write('From: =?UTF-8?B?w4lsb2RpZQ==?= <elodie@example.org>\r\nSubject: =?ISO-8859-1?Q?Caf=E9_meeting?=\r\n'
                     'Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n'
                     f'Bring the {word} slides.\r\n')
        with zipfile.ZipFile(os.path.join(folder, 'backup.zip'), 'w') as z:
            z.writestr('holiday/kangaroo-island.jpg', 'not read')
        with open(os.path.join(folder, 'song.mp3'), 'wb') as fh:
            fh.write(mp3('Nocturne in Teal', 'Ada Quartet'))

        open_inside_files()
        ui('setnamed', Name='Folder to add', Value=folder)
        ui('btnname', Value='Add Folder...'); time.sleep(0.5)
        ui('btnname', Value='Build content index')
        done = wait(lambda: 'Indexed ' in ui('texts', Value='^Indexed |could not be built'), timeout=120, step=2)
        msg = ui('texts', Value='^Indexed |could not be built')
        check('Build Index reads old Office, mail, zip and music files', done and 'could not be read' not in msg, msg[:240])

        for words, file, what in (
                ('quarterly ledger', 'sample.doc', 'a Word 97-2003 .doc'),
                ('zephyr turbine', 'sample.xls', 'an Excel 97-2003 .xls'),
                ('pelican roadmap', 'sample.ppt', 'a PowerPoint 97-2003 .ppt'),
                ('engine gears', 'sample.msg', 'an Outlook .msg'),
                (word, 'invite.eml', 'an .eml (quoted-printable body)'),
                ('café meeting', 'invite.eml', 'an .eml subject (encoded words)'),
                ('kangaroo', 'backup.zip', 'a name inside a .zip'),
                ('teal quartet', 'song.mp3', 'the tags of an .mp3')):
            ui('setnamed', Name='Words to find inside files', Value=words)
            found = wait(lambda: any(n.endswith(file) for n in names_under(folder)), timeout=20, step=1)
            check(f'{what} is found by its words (D2)', found, names_under(folder)[:5])
        shot('cf-formats')
        ui('setnamed', Name='Words to find inside files', Value='')

    def ocr_language_cf() -> None:
        open_inside_files()
        at = combo_index('OCR language')
        check('the Inside files panel has an OCR language picker (D1)', at >= 0, ui('combos')[:300])
        if at < 0:
            return
        current = next((l for l in ui('combos').splitlines() if l.startswith(f'[{at}] ')), '')
        check('Windows default is picked to begin with', 'Windows default' in current, current)
        langs = e2e_v20_ocr_languages()
        if not langs:
            print('SKIP  OCR language choice: no OCR language is installed in Windows', flush=True)
            return
        # The picker's items, as the combo action lists them when asked for one that is not there.
        listed = ui('combo', Index=at, Value='?')
        items = re.search(r'\((.*)\)\s*$', listed)
        items = items.group(1).split(',') if items else []
        check('the picker lists Windows default and every installed OCR language',
              any(i.startswith('Windows default') for i in items) and all(any(i.endswith(f'({l})') for i in items) for l in langs),
              items)
        label = next((i for i in items if i.endswith(f'({langs[0]})') and not i.startswith('Windows default')), langs[0])
        out = ui('combo', Index=at, Value=label)
        said = wait(lambda: 'Click Build Index to read pictures' in ui('texts', Value='OCR language:'), timeout=10, step=0.5)
        check('picking an installed OCR language says the next build reads pictures in it', said, out)
        shot('cf-ocr-language')
        # Back to Windows' default, so the sweep's settings end as they began.
        default = next((i for i in items if i.startswith('Windows default')), '')
        if default:
            ui('combo', Index=at, Value=default)

    def e2e_v20_ocr_languages():
        import subprocess
        ps = ("[Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime] | Out-Null; "
              "[Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | % { $_.LanguageTag }")
        try:
            r = subprocess.run(['powershell', '-NoProfile', '-Command', ps], capture_output=True, text=True, timeout=60)
            return [l.strip() for l in r.stdout.splitlines() if l.strip()]
        except (OSError, subprocess.SubprocessError):
            return []

    return [formats_cf, ocr_language_cf]
