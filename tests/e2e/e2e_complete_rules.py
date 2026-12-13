"""Folder rules, folder compare and sync, similar pictures (plan D9, D10; mode cw).

Run with `python tests/e2e/e2e.py cw`. Works only inside the sandbox (C:/Temp/fmtest/rules, .../sync and
.../similar). The rules and the list of syncs are the sweep's own (WINHANCE_FOLDER_RULES_FILE and
WINHANCE_FOLDER_SYNC_FILE in e2e.py) and rules never act in the background during a sweep (WINHANCE_FOLDER_RULES=0):
accepting a dry run acts at once, which is what is checked. Replaced sync files go to the Recycle Bin and come back
with Undo, so every round trip is verified on disk.
"""
import os
import re
import shutil
import subprocess
import time

HOUR = 3600

# One picture drawn with System.Drawing and saved at three sizes and two JPEG qualities, plus two unrelated ones.
PICTURES_PS = r'''
param([string]$Out)
Add-Type -AssemblyName System.Drawing
$codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
function Save($bmp, $path, $q) {
  $p = New-Object System.Drawing.Imaging.EncoderParameters 1
  $p.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$q)
  New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
  $bmp.Save($path, $codec, $p)
}
function Scene($w, $h) {
  $b = New-Object System.Drawing.Bitmap $w, $h
  $g = [System.Drawing.Graphics]::FromImage($b)
  $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'
  $sky = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point 0, $h), [System.Drawing.Color]::RoyalBlue, [System.Drawing.Color]::Wheat)
  $g.FillRectangle($sky, 0, 0, $w, $h)
  $g.FillEllipse([System.Drawing.Brushes]::Gold, [int]($w * 0.65), [int]($h * 0.1), [int]($w * 0.2), [int]($w * 0.2))
  $pts = @((New-Object System.Drawing.Point 0, $h), (New-Object System.Drawing.Point 0, ([int]($h * 0.6))), (New-Object System.Drawing.Point ([int]($w * 0.3)), ([int]($h * 0.35))), (New-Object System.Drawing.Point ([int]($w * 0.55)), ([int]($h * 0.65))), (New-Object System.Drawing.Point ([int]($w * 0.8)), ([int]($h * 0.45))), (New-Object System.Drawing.Point $w, ([int]($h * 0.7))), (New-Object System.Drawing.Point $w, $h))
  $g.FillPolygon([System.Drawing.Brushes]::ForestGreen, $pts)
  $g.FillRectangle([System.Drawing.Brushes]::SaddleBrown, [int]($w * 0.12), [int]($h * 0.62), [int]($w * 0.12), [int]($h * 0.2))
  $g.Dispose(); return $b
}
$big = Scene 1200 800
foreach ($s in @(@('big', 1200, 800), @('medium', 600, 400), @('small', 300, 200))) {
  $sized = New-Object System.Drawing.Bitmap $big, $s[1], $s[2]
  foreach ($q in 92, 45) { Save $sized (Join-Path $Out "copies\$($s[0])-q$q.jpg") $q }
  $sized.Dispose()
}
$a = New-Object System.Drawing.Bitmap 1200, 800
$g = [System.Drawing.Graphics]::FromImage($a); $g.Clear([System.Drawing.Color]::White)
for ($x = 0; $x -lt 8; $x += 2) { $g.FillRectangle([System.Drawing.Brushes]::Black, $x * 150, 0, 150, 800) }
$g.FillEllipse([System.Drawing.Brushes]::Crimson, 60, 500, 360, 240); $g.Dispose()
Save $a (Join-Path $Out 'other\stripes.jpg') 92
$r = New-Object System.Drawing.Bitmap 1200, 800
$g = [System.Drawing.Graphics]::FromImage($r); $g.Clear([System.Drawing.Color]::Black)
for ($i = 5; $i -gt 0; $i--) { $br = if ($i % 2) { [System.Drawing.Brushes]::Orange } else { [System.Drawing.Brushes]::Teal }; $g.FillEllipse($br, 420 - $i * 66, 480 - $i * 66, $i * 132, $i * 132) }
$g.FillRectangle([System.Drawing.Brushes]::Navy, 840, 40, 300, 240); $g.Dispose()
Save $r (Join-Path $Out 'other\rings.jpg') 92
'pictures made'
'''


def install(e2e):
    ui, check, shot, wait, SB = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.SB

    def texts(pattern):
        out = ui('texts', Value=pattern).strip()
        return out if re.search(pattern, out) else ''

    def names(pattern):
        return [n for n in ui('names', Value='').splitlines() if re.search(pattern, n)]

    def fresh(path):
        shutil.rmtree(path, ignore_errors=True)
        os.makedirs(path, exist_ok=True)
        return path

    # Every file of one age gets the very same write time: the "same" files on both sides of the sync must be the same
    # by size and date, as a real copy is (each its own time.time() made them differ by a millisecond: "different").
    base = time.time()

    def put(path, text, age=HOUR):
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, 'w', encoding='utf-8') as fh:
            fh.write(text)
        when = base - age
        os.utime(path, (when, when))

    def to_organizer():
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(1.5)
        ui('clicktext', Value='Smart Organizer'); time.sleep(1.2)

    def folder_rules_cw() -> None:
        root = fresh(os.path.join(SB, 'rules'))
        downloads = os.path.join(root, 'Downloads')
        target = os.path.join(root, 'Documents', 'PDF')
        put(os.path.join(downloads, 'invoice.pdf'), '%PDF-1.4 invoice')
        put(os.path.join(downloads, 'manual.pdf'), '%PDF-1.4 manual')
        put(os.path.join(downloads, 'notes.txt'), 'not a pdf')
        to_organizer()
        out = ui('expand', Name='Folder rules')
        check('Smart Organizer has the Folder rules panel (D9)', 'Expanded' in out, out)
        ui('setnamed', Name='Folder the rule watches', Value=downloads)
        ui('setnamed', Name='File types or kinds', Value='pdf')
        ui('setnamed', Name='Folder files go to', Value=target)
        ui('btnname', Value='Add rule (dry run)')
        said = wait(lambda: texts(r'in a dry run: it would move 2 file') != '', timeout=20, step=0.5)
        check('a new rule starts as a dry run that says what it would move', said, texts(r'dry run')[:160])
        check('the dry run moves nothing', os.path.exists(os.path.join(downloads, 'invoice.pdf')) and not os.path.exists(target))
        listed = names(r'^(invoice|manual)\.pdf$')
        check('the dry run lists each file it would move', len(set(listed)) >= 2, listed)
        shot('cw-folder-rules-dry-run')

        ui('btnname', Value='Accept and turn on')
        moved = wait(lambda: os.path.exists(os.path.join(target, 'invoice.pdf')) and os.path.exists(os.path.join(target, 'manual.pdf')), timeout=20, step=0.5)
        check('accepting moves the PDFs to Documents\\PDF', moved, os.listdir(target) if os.path.isdir(target) else 'no target')
        check('files that do not match stay', os.path.exists(os.path.join(downloads, 'notes.txt')))
        check('each move is in the log with Undo', len(names(r'^Undo what was done to (invoice|manual)\.pdf$')) >= 2)
        shot('cw-folder-rules-on')

        ui('btnname', Value='Undo all')
        back = wait(lambda: os.path.exists(os.path.join(downloads, 'invoice.pdf')) and os.path.exists(os.path.join(downloads, 'manual.pdf')), timeout=20, step=0.5)
        check('Undo all puts every file back', back, os.listdir(downloads))
        ui('btnname', Value='Remove'); time.sleep(1)
        ui('expand', Name='Folder rules', Value='off')

    def folder_sync_cw() -> None:
        root = fresh(os.path.join(SB, 'sync'))
        left, right = os.path.join(root, 'left'), os.path.join(root, 'right')
        put(os.path.join(left, 'only-left.txt'), 'L only')
        put(os.path.join(left, 'sub', 'deep.txt'), 'deep')
        put(os.path.join(right, 'only-right.txt'), 'R only')
        put(os.path.join(left, 'same.txt'), 'same')
        put(os.path.join(right, 'same.txt'), 'same')
        put(os.path.join(left, 'changed.txt'), 'the left version')
        put(os.path.join(right, 'changed.txt'), 'old')
        to_organizer()
        out = ui('expand', Name='Compare and sync folders')
        check('Smart Organizer has Compare and sync folders (D9)', 'Expanded' in out, out)
        ui('setnamed', Name='Left folder', Value=left)
        ui('setnamed', Name='Right folder', Value=right)
        ui('btnname', Value='Compare')
        said = wait(lambda: texts(r'2 only left · 1 only right · 1 different · 1 same') != '', timeout=30, step=0.5)
        check('the two folders are compared side by side: only left, only right, different, same', said, texts(r'only left')[:120])
        shot('cw-folder-compare')

        ui('btnname', Value='Preview sync')
        preview = wait(lambda: texts(r'Sync would copy 2 file\(s\) and replace 1') != '', timeout=10, step=0.5)
        check('the preview says what the sync would copy and replace, and changes nothing', preview and not os.path.exists(os.path.join(right, 'only-left.txt')), texts(r'Sync would')[:160])
        ui('btnname', Value='Sync this list')
        synced = wait(lambda: texts(r'^Synced: 3 file') != '', timeout=30, step=0.5)
        on_disk = os.path.exists(os.path.join(right, 'sub', 'deep.txt')) and open(os.path.join(right, 'changed.txt'), encoding='utf-8').read() == 'the left version'
        check('the sync copies and replaces exactly the previewed files; files only on the right stay', synced and on_disk and os.path.exists(os.path.join(right, 'only-right.txt')), texts(r'Synced')[:120])
        shot('cw-folder-sync')

        undo = names(r'^Undo the sync of ')
        if undo:
            ui('btnname', Value=undo[0])
        undone = wait(lambda: texts(r'^Sync undone') != '', timeout=30, step=0.5)
        restored = os.path.exists(os.path.join(right, 'changed.txt')) and open(os.path.join(right, 'changed.txt'), encoding='utf-8').read() == 'old'
        check('Undo removes the copies and brings the replaced file back from the Recycle Bin', undone and restored and not os.path.exists(os.path.join(right, 'only-left.txt')), texts(r'undone|stayed')[:160])
        ui('expand', Name='Compare and sync folders', Value='off')

    def similar_pictures_cw() -> None:
        root = fresh(os.path.join(SB, 'similar'))
        script = os.path.join(os.environ.get('TEMP', '.'), 'winhance-e2e', 'make-pictures.ps1')
        os.makedirs(os.path.dirname(script), exist_ok=True)
        with open(script, 'w', encoding='utf-8') as fh:
            fh.write(PICTURES_PS)
        made = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', script, '-Out', root],
                              capture_output=True, text=True, timeout=120, creationflags=0x08000000)
        check('test pictures made (one picture at 3 sizes x 2 qualities, 2 unrelated)', 'pictures made' in made.stdout, (made.stdout + made.stderr)[-200:])
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(1.5)
        ui('clicktext', Value='Duplicates'); time.sleep(1.2)
        ui('check', Name='Similar pictures', Value='on'); time.sleep(0.5)
        ui('setnamed', Name='Folder to add', Value=root)
        ui('btnname', Value='Add')
        ui('btnname', Value='Find Duplicates')
        # A set's header is its list group's name (the group's header text is not a Text element of its own).
        grouped = wait(lambda: names(r'^Set 1: 6 similar pictures, largest 1200 × 800') != [], timeout=60, step=1)
        check('the six copies form one set of similar pictures, the largest first (D10)', grouped, names(r'^Set \d|similar pictures|Compared')[:4])
        check('the unrelated pictures are in no set', grouped and names(r'^Set 2:') == [], names(r'^Set \d')[:4])
        ui('btnname', Value='Mark the Others'); time.sleep(0.5)
        check('Keep the largest picture marks the five smaller copies', texts(r'^5 marked') != '', texts(r'marked')[:80])
        shot('cw-similar-pictures')
        ui('btnname', Value='Clear Marks')
        ui('check', Name='Similar pictures', Value='off')

    return [folder_rules_cw, folder_sync_cw, similar_pictures_cw]
