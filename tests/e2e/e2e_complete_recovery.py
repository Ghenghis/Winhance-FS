"""Plan D5 and D6 (Forensics > Deleted files): deleted photos on a FAT32 memory card, and photos found by their type.

Never touches a real drive: the sweep writes a small FAT32 card IMAGE into the sandbox (a deleted "Beach day.jpg" in a
DCIM folder, and a JPEG in free clusters with no folder entry at all), opens it with "Open Disk Image...", and checks
that Find Deleted Files lists the photo with its folder and that Find By File Type finds the other one. Both are
recovered into the sandbox and compared byte for byte with what was written. The image is only read (checked too).
"""
import hashlib
import os
import random
import shutil
import struct
import time

BPS = 512
CLUSTERS = 4096
RESERVED = 32
FAT_SECTORS = ((CLUSTERS + 2) * 4 + BPS - 1) // BPS
HEAP = (RESERVED + 2 * FAT_SECTORS) * BPS
OPEN_TITLE = 'Open a disk image of a memory card or USB stick (FAT32 or exFAT)'
SAVE_TITLE = 'Save the recovered files in this folder (on another drive)'


def jpeg(coded: int, seed: int) -> bytes:
    """A JPEG: markers, coded data (0xFF bytes stuffed) and the end marker."""
    rnd = random.Random(seed)
    j = bytearray(b'\xff\xd8\xff\xe0\x00\x10JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00')
    j += b'\xff\xda\x00\x08\x01\x01\x00\x00\x3f\x00'
    for _ in range(coded):
        b = rnd.randrange(256)
        j.append(b)
        if b == 0xFF:
            j.append(0)
    return bytes(j + b'\xff\xd9')


def cluster_at(c: int) -> int:
    return HEAP + (c - 2) * BPS


def entries(long: str, short: bytes, attr: int, first: int, size: int, deleted: bool) -> bytes:
    """The long-name piece(s) and the short entry of a file or folder."""
    ck = 0
    for b in short:
        ck = (((ck & 1) << 7) + (ck >> 1) + b) & 0xFF
    units = [ord(ch) for ch in long]
    n = (len(units) + 12) // 13
    slots = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30]
    out = bytearray()
    for k in range(n, 0, -1):
        e = bytearray(32)
        e[0] = 0xE5 if deleted else (k | (0x40 if k == n else 0))
        e[11] = 0x0F
        e[13] = ck
        for j, o in enumerate(slots):
            i = (k - 1) * 13 + j
            u = units[i] if i < len(units) else (0 if i == len(units) else 0xFFFF)
            e[o:o + 2] = struct.pack('<H', u)
        out += e
    s = bytearray(32)
    s[:11] = short
    if deleted:
        s[0] = 0xE5
    s[11] = attr
    s[20:22] = struct.pack('<H', first >> 16)
    s[26:28] = struct.pack('<H', first & 0xFFFF)
    s[28:32] = struct.pack('<I', size)
    s[24:26] = struct.pack('<H', ((2024 - 1980) << 9) | (5 << 5) | 17)
    return bytes(out + s)


def card_image():
    """A FAT32 card: DCIM\\Beach day.jpg deleted (its chain zeroed), and a JPEG in free clusters with no entry."""
    total = RESERVED + 2 * FAT_SECTORS + CLUSTERS
    img = bytearray(total * BPS)
    img[:3] = b'\xeb\x58\x90'
    img[3:11] = b'MSWIN4.1'
    struct.pack_into('<HBHB', img, 11, BPS, 1, RESERVED, 2)
    img[21] = 0xF8
    struct.pack_into('<III', img, 32, total, FAT_SECTORS, 0)
    struct.pack_into('<I', img, 44, 2)
    img[82:90] = b'FAT32   '
    img[510:512] = b'\x55\xaa'

    def fat(c, v):
        for copy in range(2):
            struct.pack_into('<I', img, RESERVED * BPS + copy * FAT_SECTORS * BPS + c * 4, v)

    fat(0, 0x0FFFFFF8)
    fat(1, 0x0FFFFFFF)
    fat(2, 0x0FFFFFFF)  # root folder
    fat(3, 0x0FFFFFFF)  # DCIM
    dcim = cluster_at(3)
    img[dcim:dcim + 32] = b'.          \x10' + bytes(20)
    img[dcim + 32:dcim + 64] = b'..         \x10' + bytes(20)
    root = cluster_at(2)
    d = entries('DCIM', b'DCIM       ', 0x10, 3, 0, False)
    img[root:root + len(d)] = d
    photo = jpeg(6000, 11)
    img[cluster_at(4):cluster_at(4) + len(photo)] = photo
    e = entries('Beach day.jpg', b'BEACHD~1JPG', 0x20, 4, len(photo), True)
    img[dcim + 64:dcim + 64 + len(e)] = e
    wiped = jpeg(2500, 12)
    img[cluster_at(300):cluster_at(300) + len(wiped)] = wiped
    return bytes(img), photo, wiped


def install(e2e):
    ui, check, shot, wait, SB = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.SB
    folder = os.path.join(SB, 'complete-recovery')
    image = os.path.join(folder, 'sd-card.img')
    out = os.path.join(folder, 'recovered')
    state = {}

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def texts(pattern):
        return ui('texts', Value=pattern).strip()

    def recovered(prefix):
        return [f for f in os.listdir(out) if f.startswith(prefix)] if os.path.isdir(out) else []

    def open_image() -> bool:
        ui('tab', Value='Forensics'); time.sleep(1.5)
        ui('radio', Name='Deleted files'); time.sleep(1)
        ui('btnname', Value='Open Disk Image...')
        said = e2e.ps('dlg.ps1', '-Title', OPEN_TITLE, '-SetText', image, '-Click', 'Open')
        opened = wait(lambda: texts(r'^Opened sd-card\.img') != '', timeout=20, step=0.5)
        check('Open Disk Image opens a card image and chooses it as the drive (D5)', opened, said.strip()[:160])
        return opened

    def recover_selected(prefix) -> bool:
        ui('btnname', Value='Recover To...')
        said = e2e.ps('dlg.ps1', '-Title', SAVE_TITLE, '-SetText', out, '-Click', 'Select Folder')
        done = wait(lambda: recovered(prefix) != [], timeout=30, step=0.5)
        check(f'Recover To... saves {prefix}... into the chosen folder', done, said.strip()[:160])
        return done

    def same(path, data) -> bool:
        with open(path, 'rb') as fh:
            return hashlib.sha256(fh.read()).digest() == hashlib.sha256(data).digest()

    def deleted_on_card_cr() -> None:
        shutil.rmtree(folder, ignore_errors=True)
        os.makedirs(out)
        img, photo, wiped = card_image()
        with open(image, 'wb') as fh:
            fh.write(img)
        state.update(img=img, photo=photo, wiped=wiped)
        if not open_image():
            return
        ui('setnamed', Name='Deleted file name contains', Value='')
        ui('btnname', Value='Find Deleted Files')
        listed = wait(lambda: any('Beach day.jpg' in n for n in names('Beach day')), timeout=60, step=1)
        msg = texts(r'deleted file|No deleted files|Could not read')
        check('Find Deleted Files lists the photo deleted from the card, with its long name (D5)', listed, msg[:200])
        where = texts(r'DCIM')
        check('the photo shows the folder it was in', 'DCIM' in where, where[:160])
        shot('cr-deleted-on-card')
        if not listed:
            return
        ui('clicktext', Value='Beach day.jpg'); time.sleep(0.5)
        if recover_selected('Beach day'):
            path = os.path.join(out, recovered('Beach day')[0])
            check('the recovered photo is byte-identical to the one deleted', same(path, photo), path)

    def found_by_type_cr() -> None:
        if 'img' not in state or not os.path.isfile(image):
            check('the card image from the previous section is there', False, image)
            return
        if texts(r'^Opened sd-card\.img') == '' and not open_image():
            return
        ui('btnname', Value='Find By File Type')
        finished = wait(lambda: texts(r'found by type|No photos, documents or videos|Could not search') != '', timeout=120, step=1)
        msg = texts(r'found by type|No photos|Could not search')
        found = [n for n in names('found_') if n.endswith('.jpg') or '.jpg,' in n]
        check('Find By File Type finds the photo whose entry is gone (D6)', finished and len(found) >= 1, msg[:200])
        wiped_name = 'found_%010X.jpg' % cluster_at(300)
        shown = any(wiped_name in n for n in found)
        check('it is listed by where it was found, with its kind', shown, found[:4])
        shot('cr-found-by-type')
        if not shown:
            return
        ui('clicktext', Value=wiped_name); time.sleep(0.5)
        if recover_selected('found_'):
            path = os.path.join(out, wiped_name)
            check('the file found by type is recovered byte-identical', os.path.isfile(path) and same(path, state['wiped']), path)
        with open(image, 'rb') as fh:
            check('the card image was only read, never written', fh.read() == state['img'], image)

    return [deleted_on_card_cr, found_by_type_cr]
