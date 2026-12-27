"""Scenes: the PC itself: environment, memory, automatic features, forensics, and the pages of stock Winhance."""
import math
import random

from kit import *


def environment():
    s = Scene('environment', 'system', 'Environment Doctor', '"Command not found." Found, and fixed.', 'It follows PATH the way Windows does, shows which copy of a program really runs, and repairs 45 kinds of problems.',
              [('Diagnose', 'Dead folders, duplicates, shadowed commands, wrong JAVA_HOME, open secrets.'), ('Preview and back up', 'You see every fix. A full backup is saved first.'), ('Repair, and prove it', 'Every value is read back. One mismatch rolls everything back.')],
              'The word python travels along the PATH folders, hits a dead end, and after the repair reaches Python 3.13.')
    s.add(glass(22, 12, 698, 70, 18, None) + t(46, 54, 'C:\\>', 19, '$ok', 600, mono=True), s.type(106, 54, 'python app.py', 2, 10, 19))
    s.add(s.show(pill(700, 32, 'not found', '$bad', 16, anchor='end'), 38, 74, 'pop', gone=True), s.show(pill(700, 32, 'Python 3.13 runs', '$ok', 16, anchor='end'), 86, 97, 'pop'))
    rows = [('C:\\Windows\\System32', 'fine', '$ok', None), ('...\\WindowsApps', 'Store shortcut hides Python', '$warn', 'moved down'), ('C:\\Python39', 'folder is gone', '$bad', 'removed'), ('C:\\Tools;;C:\\Tools', 'twice, and an empty entry', '$warn', 'cleaned'), ('C:\\Python313', 'the real one, never reached', '$soft', 'first')]
    s.add(p('M50 82V430', '$line', 4), s.flow('M50 82V312', '$bad', 2, 12, 4, False, vis=(12, 68)), s.flow('M50 82V430', '$ok', 1.6, 12, 4, False, vis=(78, 97)))
    for i, (path, bad, col, good) in enumerate(rows):
        y = 104 + i * 68
        q, f = 12 + i * 5, 72 + i * 2
        row = glass(84, y, 636, 56, 14) + p(f'M50 {y + 28}H84', '$line', 3) + t(136, y + 34, path, 16, '$text', 600, mono=True)
        s.add(row, c(50, y + 28, 8, '$card', stroke='$line', sw=3))
        icon = {'$ok': check, '$warn': alert, '$bad': cross}.get(col, lambda x, y, *_: c(x, y, 9, '$faint'))(110, y + 28, 11)
        lab = icon + t(702, y + 34, bad, 15, col, 600, 'end') + c(50, y + 28, 7, col)
        if good:
            s.add(s.show(lab, q, f, 'fade', 2, gone=True), s.show(check(110, y + 28, 11) + t(702, y + 34, good, 15, '$ok', 600, 'end') + c(50, y + 28, 7, '$ok'), f + 1, 97, 'fade', 2))
        else:
            s.add(s.show(lab, q, 97, 'fade', 2))
    s.add(at(22, 458, s.press(button(0, 0, 150, 'Fix selected'), 66)), s.show(t(192, 484, 'Backup saved. Reading every value back ...', 15.5, '$soft'), 68, 84, 'fade', gone=True), s.show(check(202, 478, 11) + t(222, 484, 'All 4 fixes confirmed. The backup can be restored any time.', 15.5, '$text', 600), 86, 97, 'fade'))
    s.add(s.cursor((0, 600, 520), (52, 600, 500), (64, 96, 478), (72, 110, 488), (90, 640, 520), (100, 600, 520), clicks=(66,), vis=(46, 82)))
    s.write()


def memory():
    s = Scene('memory', 'system', 'Memory Cleaner', 'Memory you can see, and give back.', 'The live memory map experts use RAMMap for, with one button that is safe at any time and a clear answer for every program.',
              [('See the map', 'In use, modified, standby, free, compressed. It moves with your PC.'), ('Quick Clean', 'Trims idle programs and empties old cache. It says how much came back.'), ('Safe to end?', 'Green, amber or red for each program and service, with the reason.')],
              'A ring of memory segments glides as cache is emptied; below, three programs get a green, an amber and a red answer.')
    cx, cy, rad = 170, 176, 116
    def arc(a0, a1, col):
        b0, b1 = math.radians(a0 - 90), math.radians(a1 - 90)
        big = 1 if a1 - a0 > 180 else 0
        return p(f'M{n(cx + rad * math.cos(b0))} {n(cy + rad * math.sin(b0))}A{rad} {rad} 0 {big} 1 {n(cx + rad * math.cos(b1))} {n(cy + rad * math.sin(b1))}', col, 30, extra='style="stroke-linecap:butt"')
    s.add(c(cx, cy, rad, 'none', stroke='$sunk', sw=34))
    parts = [(0, 150, '$a', 'Programs', '13.4 GB'), (152, 214, '$b', 'Modified', '5.4 GB'), (216, 316, '#f472b6', 'Standby cache', '9.1 GB'), (318, 358, '$ok', 'Free', '4.1 GB')]
    for i, (a0, a1, col, *_ ) in enumerate(parts):
        seg = arc(a0, a1, col)
        if i == 2:
            seg = s.a(seg, ('0,40', 'opacity:1'), ('50,96', 'opacity:.12'), ('100', 'opacity:1'), rest='opacity:.12')
        s.add(s.show(seg, i * 2, 98, 'fade'))
    s.add(s.a(arc(216, 316, '$ok'), ('0,42', 'opacity:0'), ('52,96', 'opacity:.9'), ('100', 'opacity:0')))
    s.add(s.a(p(f'M{cx} {cy - rad - 26}A{rad + 26} {rad + 26} 0 0 1 {cx + rad + 26} {cy}', '$a', 3), ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), origin='0% 100%', dur=5, ease='linear', gone=True))
    s.add(s.count(cx, cy + 6, ['4.1', '6.8', '9.7', '13.2'], 40, 54, 46, '$text', 700, 'middle'), t(cx, cy + 34, 'GB free of 32', 15, '$soft', 400, 'middle'))
    for i, (_, _, col, name, gb) in enumerate(parts):
        y = 40 + i * 48
        s.add(glass(344, y, 376, 40, 12), c(366, y + 20, 7, col), t(384, y + 26, name, 16, '$text', 600))
        s.add(s.swap(t(704, y + 26, gb, 16, '$soft', 600, 'end'), t(704, y + 26, {2: '0.6 GB', 3: '13.2 GB', 0: '12.8 GB'}.get(i, gb), 16, '$ok' if i == 3 else '$soft', 600, 'end'), 46))
    s.add(s.press(button(344, 240, 170, 'Quick Clean'), 36), s.show(pill(530, 246, '9.1 GB back', '$ok', 17), 54, 97, 'pop'))
    s.add(s.cursor((0, 640, 300), (24, 640, 300), (34, 430, 262), (42, 440, 270), (60, 660, 320), clicks=(36,), vis=(22, 58)))
    rows = [('Update helper', 'does nothing for hours, starts again when needed', 'Safe to end', '$ok'), ('Photo editor', 'not responding, may hold open work', 'Ask first', '$warn'), ('lsass.exe', 'signs you in; ending it stops Windows', 'Windows needs it', '$bad')]
    for i, (name, why, say, col) in enumerate(rows):
        y = 328 + i * 60
        s.add(s.show(glass(22, y, 698, 50, 14, col, '.07') + c(48, y + 25, 7, col) + t(68, y + 31, name, 16, '$text', 700) + t(204, y + 31, why, 15, '$soft') + pill(706, y + 11, say, col, 14, anchor='end'), 62 + i * 6, 97, 'left', dist=50))
    s.write()


def leaks():
    s = Scene('leaks', 'system', 'History, leaks and Autopilot', 'A leak is a straight line. It spots it.', 'Seven days of memory history, recorded silently. Growth that never falls is a leak; a busy browser is not.',
              [('Record', 'Every 30 seconds, a few milliseconds each, about 11 MB a week.'), ('Judge by measurement', 'Steady growth for 25 minutes or more is named, with the program.'), ('Act by your rules', 'Autopilot watches for a day first, logs all it does, and can undo.')],
              'Two curves run across a chart: one rises and falls, one climbs without end and is marked as a leak, and Autopilot trims it.')
    s.add(glass(22, 14, 698, 316, 20), t(46, 48, 'Memory, last 6 hours', 17, '$text', 700))
    for i in range(5):
        s.add(p(f'M46 {76 + i * 54}H696', '$line', 1))
    rnd = random.Random(12)
    y, pts = 220, []
    for i in range(44):
        y = 205 + 46 * math.sin(i * .62) + rnd.uniform(-20, 20)
        pts.append((46 + i * 14.9, y))
    d1 = 'M' + 'L'.join(f'{n(a)} {n(b)}' for a, b in pts)
    d2 = 'M46 284L430 124'
    s.defs.append('<linearGradient id="lk" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$bad" stop-opacity=".34"/><stop offset="1" stop-color="$bad" stop-opacity="0"/></linearGradient>')
    s.add(s.draw(d1, 2, 60, '$a', 2.6), s.draw(d2, 2, 42, '$bad', 4), s.show(f'<path d="{d2}V292H46z" fill="url(#lk)"/>', 42, 97, 'fade'))
    s.add(s.draw('M430 124L446 262L696 256', 70, 84, '$ok', 4))
    s.add(s.show(c(430, 124, 7, '$bad') + s.a(c(430, 124, 7, 'none', stroke='$bad', sw=3), ('0', 'transform:none;opacity:1'), ('100', 'transform:scale(4);opacity:0'), dur=1.6, gone=True) + pill(430, 80, 'Render helper grows 4 MB a minute', '$bad', 15, anchor='middle'), 42, 97, 'pop'))
    s.add(s.show(pill(696, 288, 'Browser goes up and down: normal', '$a', 14, anchor='end'), 50, 97, 'fade'))
    s.add(glass(22, 350, 698, 152, 20), t(46, 384, 'Autopilot rule', 15, '$soft', 600))
    flow_ = [('When', 'leaks 500 MB', '$bad'), ('And', 'no window in front', '$b'), ('Then', 'trim its memory', '$a'), ('Log', 'before and after', '$ok')]
    for i, (a_, b_, col) in enumerate(flow_):
        x = 46 + i * 166
        s.add(r(x, 402, 148, 76, 14, col, '$line', op='.10'), t(x + 16, 432, a_, 15, col, 700), t(x + 16, 456, b_, 14, '$text', 600))
        s.add(s.a(r(x, 402, 148, 76, 14, 'none', col, 2.5), (f'0,{62 + i * 6}', 'opacity:0'), (f'{64 + i * 6},97', 'opacity:1'), ('100', 'opacity:0')))
        if i < 3:
            s.add(p(f'M{x + 152} 440h10m-4-4l4 4-4 4', '$soft', 2))
    s.write()


def automatic():
    s = Scene('automatic', 'system', 'The Automatic page', 'It works while you play. And steps aside.', 'Drive health, tidy downloads, copies, safety nets and more, on one page with a switch for each. A game in front pauses them.',
              [('Quiet helpers', 'No windows, no questions. Only a notice when something matters.'), ('A game comes first', 'Winhance\'s background work waits, and goes on 15 seconds after.'), ('You hold the switches', 'What each one did and when, one pause for all, undo where it acts.')],
              'Helpers circle around a core like planets; when a game starts they stop and dim, and afterwards they go on.')
    cx, cy = 371, 222
    for rx, ry in ((292, 168), (212, 114), (126, 62)):
        s.add(f'<ellipse cx="{cx}" cy="{cy}" rx="{rx}" ry="{ry}" fill="none" stroke="$a" stroke-opacity=".26" stroke-width="1.500" stroke-dasharray="3 9"/>')
    items = [('Space watch', 292, 168, 0, '$warn'), ('Health watch', 292, 168, 72, '$ok'), ('Offline drives', 292, 168, 144, '$a'), ('Downloads tidy', 292, 168, 216, '#a78bfa'), ('Weekly report', 292, 168, 288, '$b'),
             ('Tripwire', 212, 114, 40, '$bad'), ('Live index', 212, 114, 160, '$a'), ('Duplicate watch', 212, 114, 280, '$warn')]
    core = s.a(c(cx, cy, 52, 'url(#g)', '.25'), ('0,100', 'transform:none'), ('50', 'transform:scale(1.22)'), dur=3, ease='ease-in-out') + c(cx, cy, 42, 'url(#g)') + t(cx, cy + 9, 'FS', 27, '$ink', 800, 'middle')
    s.add(core)
    for i, (name, rx, ry, start, col) in enumerate(items):
        w = width(name, 15, 600) + 40
        chip = r(-w / 2, -18, w, 36, 18, '$card', '$line') + c(-w / 2 + 18, 0, 5, col) + t(-w / 2 + 30, 5.5, name, 15, '$text', 600)
        stops = []
        turn = 100 if rx > 250 else -120
        for q in range(0, 101, 4):
            prog = min(q, 34) / 100 + max(0, q - 66) / 100   # stands still while a game is in front
            ang = math.radians(start + turn * prog / .68 * (.72 if rx > 250 else 1))
            stops.append((q, f'transform:translate({n(cx + rx * math.cos(ang))}px,{n(cy + ry * math.sin(ang))}px)'))
        end = stops[-1][1]
        # seamless: it fades out and in at the ends of the loop
        s.add(s.a(s.a(s.a(chip, ('0', 'opacity:0'), ('4,34', 'opacity:1'), ('38,64', 'opacity:.28'), ('68,96', 'opacity:1'), ('100', 'opacity:0')), *stops, ease='linear', rest=end), ('0,100', 'transform:none')))
    s.defs.append('<linearGradient id="gmg" x1="0" y1="0" x2="1" y2="1"><stop stop-color="#1b1f4a"/><stop offset=".6" stop-color="#8a3f94"/><stop offset="1" stop-color="#ff8a5c"/></linearGradient>')
    game = f'<rect x="201" y="112" width="340" height="212" rx="18" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/><rect x="201" y="112" width="340" height="212" rx="18" fill="url(#gmg)"/><circle cx="371" cy="222" r="36" fill="#ffd9a0"/><path d="M201 254l70-44 60 40 60-52 80 56 70-30v82a18 18 0 0 1-18 18H219a18 18 0 0 1-18-18z" fill="#24163f"/>' + t(371, 300, 'A game is in front', 17, '#ffffff', 700, 'middle')
    s.add(s.show(game, 34, 64, 'big', gone=True))
    s.add(s.show(glass(22, 432, 698, 72, 18) + check(54, 468, 12) + t(78, 474, 'All running quietly in the background.', 16.5, '$text', 600), 2, 32, 'fade', gone=True))
    s.add(s.show(glass(22, 432, 698, 72, 18, '$b') + r(42, 454, 7, 28, 3, '$b') + r(55, 454, 7, 28, 3, '$b') + t(80, 474, 'Paused by itself. Your game gets the whole PC.', 16.5, '$text', 600), 36, 64, 'fade', gone=True))
    sw = lambda x, on, name: r(x, 456, 44, 24, 12, 'url(#g)' if on else '$sunk', '$line') + c(x + (32 if on else 12), 468, 8.5, '#ffffff') + t(x + 54, 473, name, 15, '$text', 600)
    s.add(s.show(glass(22, 432, 698, 72, 18) + sw(42, 1, 'Health watch') + sw(212, 1, 'Space watch') + sw(376, 0, 'Downloads tidy') + pill(706, 453, 'Pause all', '$a', 15, anchor='end'), 68, 97, 'fade'))
    s.write()


def streams():
    s = Scene('streams', 'safe', 'Forensics: hidden streams and disguises', 'It looks beneath the file.', 'NTFS files can carry data that Explorer never shows. A picture can really be a program. This tab sees both.',
              [('Hidden streams', 'Where a download came from, data nobody expected, programs in hiding.'), ('True nature', 'The first bytes and the randomness tell a disguised or encrypted file.'), ('Tripwire', '20 files scrambled within a minute raise one notice that names the program.')],
              'An iceberg: above the water a harmless picture, below it a hidden program that a light beam reveals.')
    s.defs.append('<linearGradient id="sea" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$b" stop-opacity=".34"/><stop offset="1" stop-color="$b" stop-opacity=".03"/></linearGradient><linearGradient id="ice" x1="0" y1="0" x2="1" y2="1"><stop stop-color="#ffffff" stop-opacity=".95"/><stop offset="1" stop-color="$b" stop-opacity=".55"/></linearGradient>'
                  '<clipPath id="se"><rect x="22" y="12" width="698" height="330" rx="20"/></clipPath><linearGradient id="bm" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$a" stop-opacity=".6"/><stop offset="1" stop-color="$a" stop-opacity="0"/></linearGradient>')
    wave = 'M-160 8q20 -10 40 0t40 0' + 't40 0' * 22 + 'V260H-160z'
    berg = '<path d="M250 140l34-62 42-26 44 14 32 40 18 34z" fill="url(#ice)"/><path d="M326 52l-14 44 30 44m28-74l-28 30 24 44" fill="none" stroke="$b" stroke-opacity=".5" stroke-width="2"/><path d="M206 146h262l-26 74-60 66-52 38-50-50-52-60z" fill="$b" fill-opacity=".26" stroke="$b" stroke-opacity=".5" stroke-width="1.500"/>'
    s.add(glass(22, 12, 698, 330, 20), '<g clip-path="url(#se)">' + s.a(berg, ('0,100', 'transform:none'), ('50', 'transform:translateY(7px)'), dur=6, ease='ease-in-out') + at(0, 138, s.a(f'<path d="{wave}" fill="url(#sea)"/>', ('0', 'transform:none'), ('100', 'transform:translateX(-80px)'), dur=5, ease='linear') + s.a(f'<path d="{wave}" fill="url(#sea)"/>', ('0', 'transform:translate(-80px,6px)'), ('100', 'transform:translate(0,6px)'), dur=7, ease='linear'))
          + s.a('<path d="M336 10L230 360H442z" fill="url(#bm)"/>', ('0,6', 'opacity:0;transform:rotate(16deg)'), ('12', 'opacity:1;transform:rotate(16deg)'), ('24', 'transform:rotate(-14deg)'), ('32,60', 'opacity:.8;transform:rotate(0deg)'), ('68,100', 'opacity:0;transform:rotate(0deg)'), origin='50% 0%', gone=True) + '</g>')
    s.add(ficon(312, 84, 'jpg', .95), t(468, 92, 'holiday.jpg', 18, '$text', 700), t(468, 115, 'What Explorer shows', 14.5, '$soft'))
    s.add(s.show(ficon(312, 196, 'exe', 1.1) + s.a(r(300, 184, 66, 72, 14, 'none', '$bad', 2.5), ('0,100', 'opacity:1'), ('50', 'opacity:.3'), dur=1.4) + t(468, 216, 'holiday.jpg:setup.exe', 17, '$bad', 700) + t(468, 239, 'A program inside a stream', 14.5, '$soft'), 20, 97, 'fade'))
    s.add(s.show(t(52, 218, 'Zone.Identifier', 16, '$warn', 700) + t(52, 240, 'came from the web', 14.5, '$soft') + p('M206 220C240 226 250 236 262 240', '$warn', 1.5), 27, 97, 'fade'))
    rnd = random.Random(5)
    def bars(x, k, col):
        out = ''
        for i in range(30):
            hh = (4 + 14 * abs(math.sin(i * .8)) if k == 0 else rnd.uniform(16, 38))
            out += s.a(r(x + i * 6.6, 442 - hh, 4, hh, 2, col), ('0,100', 'transform:none'), ('50', f'transform:scaleY({n(rnd.uniform(.55, .9))})'), origin='bottom', dur=n(rnd.uniform(1.2, 2.6)))
        return out
    s.add(s.show(glass(22, 358, 340, 146, 18) + t(42, 388, 'report.docx', 16, '$text', 700) + pill(346, 370, 'ordinary', '$ok', 14, anchor='end') + bars(42, 0, '$ok') + t(42, 482, 'Randomness 4.6 of 8, header fits', 14, '$soft'), 34, 97, 'up'))
    s.add(s.show(glass(380, 358, 340, 146, 18, '$bad', '.08') + t(400, 388, 'budget.docx', 16, '$text', 700) + pill(704, 370, 'likely encrypted', '$bad', 14, anchor='end') + bars(400, 1, '$bad') + t(400, 482, 'Randomness 7.99 of 8, no valid header', 14, '$soft'), 42, 97, 'up'))
    s.add(s.show(glass(150, 268, 442, 66, 18, '$bad', '.16') + alert(182, 301, 14, '$bad') + t(208, 296, '24 files were scrambled in 40 seconds', 16.5, '$text', 700) + t(208, 318, 'by unknown.exe. Look now?', 14.5, '$soft'), 70, 97, 'big'))
    s.write()


def undelete():
    s = Scene('undelete', 'safe', 'Deleted files', 'Deleted for good? Not always.', 'A deleted file is only forgotten, not erased, until something else takes its place. Winhance-FS reads what the drive still remembers.',
              [('Read the traces', 'Entries of deleted files on NTFS, FAT32 and exFAT, newest first.'), ('Say the truth', 'Recoverable, partly or overwritten. SSDs erase quickly, and it tells you.'), ('Copy it out', 'Always to another drive, locked while it copies when it can be.')],
              'A spinning disk is scanned by a light beam; deleted pieces light up and assemble into a photo on another drive.')
    cx, cy = 200, 214
    disk = c(cx, cy, 186, '$card2', stroke='$line', sw=2)
    for rad in (170, 146, 122, 98, 74):
        disk += c(cx, cy, rad, 'none', stroke='$line', sw=1.5)
    def seg(rad, a0, a1, col, sw=18):
        b0, b1 = math.radians(a0), math.radians(a1)
        return p(f'M{n(cx + rad * math.cos(b0))} {n(cy + rad * math.sin(b0))}A{rad} {rad} 0 0 1 {n(cx + rad * math.cos(b1))} {n(cy + rad * math.sin(b1))}', col, sw, extra='style="stroke-linecap:butt"')
    rnd = random.Random(9)
    for rad in (158, 134, 110, 86):
        a0 = rnd.uniform(0, 30)
        while a0 < 350:
            a1 = a0 + rnd.uniform(10, 34)
            disk += f'<g opacity=".30">{seg(rad, a0, min(a1, 358), "$soft")}</g>'
            a0 = a1 + rnd.uniform(4, 26)
    for i, (rad, a0, a1) in enumerate([(158, 20, 44), (134, 96, 124), (110, 200, 236), (158, 250, 272), (86, 310, 352), (134, 330, 350)]):
        disk += s.a(seg(rad, a0, a1, '$a'), (f'0,{6 + i * 4}', 'opacity:0'), (f'{8 + i * 4},97', 'opacity:1'), ('100', 'opacity:0'))
    disk += c(cx, cy, 52, 'url(#g)') + c(cx, cy, 17, '$bg')
    s.add(f'<ellipse cx="{cx}" cy="{cy + 22}" rx="182" ry="180" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>', s.a(disk, ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), dur=16, ease='linear'))
    s.add(s.a(f'<path d="M{cx} {cy}L{cx + 186} {cy}A186 186 0 0 0 {cx + 161} {cy - 93}z" fill="$a" fill-opacity=".30"/><path d="M{cx} {cy}H{cx + 186}" stroke="$a" stroke-width="3"/>', ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(-360deg)'), origin='0% 100%', dur=3.4, ease='linear', gone=True))
    rows = [('jpg', 'wedding.jpg', 'Recoverable', '$ok'), ('doc', 'thesis.docx', 'Partly', '$warn'), ('mp4', 'clip.mp4', 'Overwritten', '$bad')]
    for i, (k, name, say, col) in enumerate(rows):
        y = 22 + i * 62
        s.add(s.show(glass(420, y, 300, 52, 14) + ficon(434, y + 8, k, .76) + t(474, y + 32, name, 16, '$text', 600) + pill(708, y + 12, say, col, 14, anchor='end'), 30 + i * 7, 97, 'left', dist=50))
    # the photo comes together from tiles
    s.defs.append('<linearGradient id="dusk" x1="0" y1="0" x2="0" y2="1"><stop stop-color="#5b8def"/><stop offset=".55" stop-color="#f6a6c1"/><stop offset="1" stop-color="#ffd59a"/></linearGradient>')
    pic = '<rect width="240" height="150" fill="url(#dusk)"/><circle cx="176" cy="66" r="22" fill="#fff4d6"/><path d="M0 128l60-44 46 30 50-46 84 56v26H0z" fill="#3a2f63"/><path d="M104 128c-14-16-32-2-20 12l20 18 20-18c12-14-6-28-20-12z" fill="#fb7185"/>'
    s.add(glass(420, 232, 300, 236, 18), t(440, 262, 'Copied to another drive', 15, '$soft', 600))
    for i in range(24):
        x, y = (i % 6) * 40, (i // 6) * 37.5
        s.defs.append(f'<clipPath id="q{i}"><rect x="{n(x)}" y="{n(y)}" width="40.500" height="38"/></clipPath>')
        ang = rnd.uniform(0, 6.28)
        q = 58 + (i * 7 % 24) * .8
        s.add(s.a(at(450, 280, f'<g clip-path="url(#q{i})">{pic}</g>'), (f'0,{n(q)}', f'opacity:0;transform:translate({n(-250 + 130 * math.cos(ang) - x)}px,{n(-70 + 120 * math.sin(ang) - y)}px)'), (n(q + 2), 'opacity:1'), (f'{n(q + 11)},97', 'opacity:1;transform:none'), ('100', 'opacity:0;transform:none')))
    s.add(s.show(check(462, 450, 10) + t(480, 455, 'wedding.jpg is back', 15, '$ok', 600), 90, 97, 'fade'))
    s.add(at(22, 430, glass(0, 0, 370, 74, 16) + s.count(20, 47, ['0', '1,206', '8,930', '21,417'], 4, 30, 30) + t(136, 45, 'deleted entries read', 15.5, '$soft')))
    s.write()


def versions():
    s = Scene('versions', 'safe', 'Previous versions and Recycle Bin', 'Go back to Tuesday.', 'Windows quietly keeps earlier copies of files in its snapshots. Here they are, one card per version that really differs.',
              [('Travel back', 'All versions of a file or folder, compared with the one you have now.'), ('Take one', 'Restore a copy beside the original, or replace it after a question.'), ('Search the Recycle Bin', 'Every drive in one list, back to where each file was.')],
              'Cards of a document fly past like a time tunnel until the right version glows and lands in front.')
    vers = [('Now', 'half of the text is gone', '$bad'), ('Today 09:12', '2 pages', '$warn'), ('Wednesday', '9 pages', '$soft'), ('Tuesday', '14 pages, complete', '$ok'), ('Last week', '11 pages', '$soft')]
    def card(i):
        name, what, col = vers[i]
        rows = [2, 3, 6, 9, 7][i]
        return glass(-150, -112, 300, 224, 18) + r(-150, -112, 300, 46, 18, col, op='.18') + t(-130, -82, name, 17, '$text', 700) + ''.join(r(-130, -50 + j * 15, 250 - (j * 53) % 90, 7, 3, '$soft', op='.5') for j in range(rows)) + t(-130, 98, what, 15, col, 600)
    order = [4, 3, 2, 1, 0]
    for i in order:
        stops = []
        for q, cur in ((0, 0), (16, 0), (20, 1), (28, 1), (32, 2), (40, 2), (44, 3), (100, 3)):
            depth = i - cur
            if depth < 0:
                css = 'transform:translate(371px,330px) scale(1.5);opacity:0'
            else:
                css = f'transform:translate({371}px,{n(216 - depth * 40)}px) scale({n(1.14 - depth * .15)});opacity:{n(max(0, 1 - depth * .22))}'
            stops.append((q, css))
        i0 = i - 3
        rest = 'opacity:0' if i0 < 0 else f'transform:translate(371px,{n(216 - i0 * 40)}px) scale({n(1.14 - i0 * .15)})'
        s.add(s.a(card(i), *[(q, css.replace('scale', 'scale')) for q, css in stops], rest=rest + ';transform-box:view-box;transform-origin:0 0'))
    s.add(s.a(r(196, 84, 350, 262, 24, 'none', '$ok', 3), ('0,46', 'opacity:0;transform:scale(1.2)'), ('50,97', 'opacity:1;transform:none'), ('100', 'opacity:0')))
    s.add(p('M60 392H680', '$line', 4))
    for i, x in enumerate((620, 500, 380, 240, 120)):
        s.add(c(x, 392, 7, '$card', stroke='$line', sw=3), t(x, 422, ['now', '09:12', 'Wed', 'Tue', 'last week'][i], 14, '$soft', 600, 'middle'))
    s.add(s.move(c(0, 0, 16, '$a', '.28') + c(0, 0, 9, 'url(#g)'), (0, 620, 392), (16, 620, 392), (20, 500, 392), (28, 500, 392), (32, 380, 392), (40, 380, 392), (44, 240, 392), (100, 240, 392), gone=False))
    s.add(s.press(button(196, 450, 170, 'Restore a copy'), 55), button(380, 450, 166, 'Replace current', False), s.show(pill(371, 20, 'thesis (Tuesday).docx saved beside the original', '$ok', 16, anchor='middle'), 57, 97, 'down'))
    bin_ = glass(110, 62, 522, 318, 20) + t(134, 98, 'Recycle Bin, every drive', 18, '$text', 700) + r(424, 78, 184, 34, 11, '$sunk', '$line') + lens(443, 93, 6, '$soft', 2) + t(460, 100, 'photo', 15, '$text')
    for i, (k, name, where) in enumerate([('jpg', 'photo-lake.jpg', 'C:\\Pictures'), ('png', 'photo-map.png', 'E:\\Trips'), ('zip', 'photos-2019.zip', 'D:\\Old')]):
        y = 126 + i * 80
        bin_ += r(130, y, 482, 68, 14, '$card2') + ficon(146, y + 12, k, .94) + t(198, y + 31, name, 16.5, '$text', 600) + t(198, y + 53, where, 14, '$soft', mono=True)
        bin_ += s.swap(pill(598, y + 19, 'deleted', '$bad', 14, anchor='end'), pill(598, y + 19, 'back in its place', '$ok', 14, anchor='end'), 80 + i * 4)
        bin_ += s.a(r(130, y, 482, 68, 14, 'none', '$ok', 2), (f'0,{80 + i * 4}', 'opacity:0'), (f'{81 + i * 4},97', 'opacity:1'), ('100', 'opacity:0'))
    s.add(s.show(bin_, 66, 97, 'big'))
    s.add(s.cursor((0, 640, 480), (46, 640, 480), (53, 280, 472), (60, 290, 480), (80, 640, 500), clicks=(55,), vis=(44, 65)))
    s.write()


def apps():
    s = Scene('apps', 'windows', 'Software & Apps', 'Throw out what Windows brought along.', 'Remove the apps you never asked for and keep them away. Install 168 good programs in one go with WinGet.',
              [('Tick and remove', 'For every account, and new accounts do not get them either.'), ('They stay away', 'A hidden task checks at each sign-in, in case an update brings one back.'), ('Install in one go', 'Browsers, players, tools: tick them, press once, have a coffee.')],
              'App tiles shake and dissolve into particles, then new programs drop into the empty places one by one.')
    rnd = random.Random(21)
    old = [('News', '#e8842f'), ('Solitaire', '#2f9e62'), ('Weather', '#5b8def'), ('Maps', '#2fb6a3'), ('Xbox Bar', '#4c9a2a'), ('Tips', '#8a6fe8'), ('Clipchamp', '#d06ae8'), ('Feedback', '#64748b'), ('People', '#c9962a'), ('Mixed Reality', '#3f8fd2')]
    new = ['Firefox', 'VLC', '7-Zip', 'VS Code', 'Git', 'Notepad++', 'OBS', 'GIMP', 'Audacity', 'Blender']
    nc = ['#fb7a4b', '#fbbf24', '#94a3b8', '#38bdf8', '#f0616d', '#34d399', '#818cf8', '#c084fc', '#60a5fa', '#fb923c']
    def tile(x, y, name, col, good=False):
        return glass(x, y, 128, 128, 20) + r(x + 38, y + 20, 52, 52, 15, col) + r(x + 38, y + 20, 52, 26, 15, '#ffffff', op='.18') + t(x + 64, y + 55, name[0], 25, '#ffffff', 700, 'middle') + t(x + 64, y + 100, name, 14.5, '$text', 600, 'middle')
    for i in range(10):
        x, y = 22 + (i % 5) * 142.5, 14 + (i // 5) * 146
        q = 20 + i * 2.1
        s.add(r(x, y, 128, 128, 20, 'none', '$line', 1.5, extra='stroke-dasharray="4 7"'))
        s.add(s.a(tile(x, y, *old[i]) + s.a(c(x + 110, y + 18, 11, '$a') + p(f'M{x + 105} {y + 18}l4 4 7-8', '$ink', 2.6), (f'0,{3 + i * 1.1}', 'opacity:0'), (f'{4 + i * 1.1},{q + 3}', 'opacity:1'), (f'{q + 4},100', 'opacity:0')),
                  ('0', 'opacity:0;transform:scale(.8)'), ('3', 'opacity:1;transform:none'), (n(q - 2), 'transform:none'), (n(q - 1.2), 'transform:rotate(-4deg)'), (n(q - .4), 'transform:rotate(4deg)'), (n(q), 'opacity:1;transform:none'), (f'{n(q + 4)},100', 'opacity:0;transform:scale(.55)'), gone=True))
        bits = ''
        for j in range(9):
            a = rnd.uniform(0, 6.28)
            bits += s.a(r(x + 58, y + 52, 9, 9, 2.5, old[i][1]), (f'0,{n(q)}', 'opacity:0;transform:none'), (n(q + .6), 'opacity:1'), (f'{n(q + 8)},100', f'opacity:0;transform:translate({n(95 * math.cos(a))}px,{n(95 * math.sin(a) - 20)}px) rotate(200deg)'), gone=True, ease='ease-out')
        s.add(bits)
        s.add(s.show(tile(x, y, new[i], nc[i]) + check(x + 110, y + 18, 10), 66 + i * 1.7, 97, 'down', 3, dist=70))
    guard = c(371, 151, 74, '$a', '.16') + p('M371 92l50 18v38c0 34-22 56-50 66-28-10-50-32-50-66v-38z', 'none', 0, 'url(#g)') + p('M348 152l17 17 31-36', '$ink', 8)
    s.add(''.join(s.a(c(371, 151, 74, 'none', stroke='$a', sw=2.5), (f'0,{47 + j * 4}', 'opacity:0;transform:none'), (n(48 + j * 4), 'opacity:.9'), (f'{61 + j},100', 'opacity:0;transform:scale(3.6)'), gone=True, ease='ease-out') for j in range(3)), s.show(guard, 46, 63, 'big', gone=True))
    for j, (ox, oy) in enumerate([(-300, -40), (300, 30), (-260, 90)]):
        s.add(s.move(tile(-64, -64, *old[j]), (48 + j * 3, 371 + ox, 151 + oy, .5), (53 + j * 3, 371 + ox * .36, 151 + oy * .5, .5), (56 + j * 3, 371 + ox * .8, 151 + oy * 1.2, .1), vis=(48 + j * 3, 56 + j * 3)))
    s.add(glass(22, 316, 698, 76, 18), s.show(t(46, 361, 'Removing 10 apps, for every account', 17, '$text', 600), 18, 46, 'fade', gone=True), s.show(check(56, 354, 12) + t(78, 360, 'They stay away, even after a Windows update', 17, '$text', 600), 48, 63, 'fade', gone=True), s.show(t(46, 361, 'Installing 10 of 168 programs with WinGet', 17, '$text', 600), 65, 97, 'fade'))
    s.add(r(450, 350, 250, 10, 5, '$sunk'), s.a(r(450, 350, 250, 10, 5, 'url(#g)'), ('0,18', 'transform:scaleX(0)'), ('44,62', 'transform:scaleX(1)'), ('62.100', 'transform:scaleX(0)'), ('86,97', 'transform:scaleX(1)'), ('100', 'transform:scaleX(0)'), origin='left'))
    for i, (num, what) in enumerate([('168', 'programs to choose from'), ('1', 'press for all of them'), ('All', 'accounts on this PC')]):
        s.add(glass(22 + i * 237, 412, 224, 92, 18), t(44 + i * 237, 456, num, 33, '$a', 700), t(44 + i * 237, 484, what, 14.5, '$soft'))
    s.write()


def customize():
    s = Scene('customize', 'windows', 'Optimize and Customize', 'Windows, the way you want it.', '300 settings that Windows hides or scatters, in plain words, each with a suggested value and applied at once.',
              [('228 to optimize', 'Privacy, power, games, updates, notifications, sound.'), ('72 to customize', 'Theme, taskbar, Start menu, File Explorer.'), ('Reasons included', 'What it changes, what is suggested, and a restore point at first start.')],
              'Switches flip one after another and a small Windows desktop changes with each: adverts go, the taskbar tidies, light turns dark.')
    s.defs.append('<linearGradient id="wl" x1="0" y1="0" x2="1" y2="1"><stop stop-color="#cfe3ff"/><stop offset="1" stop-color="#8fb8ff"/></linearGradient><linearGradient id="wd" x1="0" y1="0" x2="1" y2="1"><stop stop-color="#101a3c"/><stop offset="1" stop-color="#3a1f66"/></linearGradient><clipPath id="dk"><rect x="306" y="14" width="414" height="300" rx="20"/></clipPath>')
    def desk(dark):
        bg, bar, tx = ('url(#wd)', '#12131c', '#e8ecf8') if dark else ('url(#wl)', '#f4f7ff', '#26304a')
        petals = ''.join(f'<ellipse cx="513" cy="150" rx="34" ry="92" fill="{"#7c9cff" if dark else "#3b82f6"}" fill-opacity=".38" transform="rotate({k * 36} 513 150)"/>' for k in range(5))
        return f'<rect x="306" y="14" width="414" height="300" fill="{bg}"/>' + petals + r(306, 278, 414, 36, 0, bar, op='.92') + ''.join(r(466 + k * 24, 287, 18, 18, 5, col) for k, col in enumerate(['#38bdf8', '#fbbf24', '#34d399', '#f472b6'])) + t(708, 301, '10:24', 12.5, tx, 600, 'end')
    s.add(f'<rect x="306" y="34" width="414" height="300" rx="20" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>', '<g clip-path="url(#dk)">' + desk(False))
    s.add(s.a('<g>' + desk(True) + '</g>', ('0,64', 'clip-path:circle(0px at 100% 0%)'), ('74,97', 'clip-path:circle(640px at 100% 0%)'), ('100', 'clip-path:circle(0px at 100% 0%)'), rest='clip-path:circle(640px at 100% 0%)'))
    s.add(s.a(r(324, 32, 176, 78, 12, '#ffffff', op='.95') + t(338, 58, 'Try this great offer!', 14, '#26304a', 700) + t(338, 80, 'Suggested for you', 12.5, '#5a6785') + r(338, 88, 60, 13, 6, '#e8842f'), ('0,16', 'opacity:1;transform:none'), ('20,97', 'opacity:0;transform:translateX(-200px)'), ('100', 'opacity:0'), gone=True))
    s.add(s.a(r(316, 284, 138, 24, 8, '#c8d3ea') + t(326, 300, 'Widgets, news, ads', 12.5, '#26304a', 600), ('0,32', 'opacity:1;transform:none'), ('36,97', 'opacity:0;transform:translateY(40px)'), ('100', 'opacity:0'), gone=True))
    s.add(s.show(r(332, 60, 238, 128, 12, '#ffffff', op='.96') + t(346, 84, 'report', 14, '#26304a', 600) + s.show(t(346 + width('report', 14, 600), 84, '.docx', 14, '#1f63cf', 700), 50, 97, 'fade') + t(346, 110, 'photo', 14, '#26304a', 600) + s.show(t(346 + width('photo', 14, 600), 110, '.jpg', 14, '#1f63cf', 700), 51, 97, 'fade') + t(346, 136, 'setup', 14, '#26304a', 600) + s.show(t(346 + width('setup', 14, 600), 136, '.exe', 14, '#d0244f', 700), 52, 97, 'fade') + t(346, 170, 'File Explorer', 12.5, '#5a6785'), 40, 62, 'pop', gone=True), '</g>')
    s.add(r(306, 14, 414, 300, 20, 'none', '$line', 1.5))
    rows = [('No adverts and tips', 15), ('A clean taskbar', 31), ('Show file endings', 48), ('Dark mode', 63)]
    for i, (name, q) in enumerate(rows):
        y = 14 + i * 76
        on = ('0,%s' % q, 'opacity:0')
        s.add(glass(22, y, 262, 64, 16), t(42, y + 38, name, 16, '$text', 600), r(220, y + 19, 48, 26, 13, '$sunk', '$line'), s.a(r(220, y + 19, 48, 26, 13, 'url(#g)'), on, (f'{q + 1.5},97', 'opacity:1'), ('100', 'opacity:0')),
              s.a(c(233, y + 32, 9, '#ffffff'), (f'0,{q}', 'transform:none'), (f'{q + 1.5},97', 'transform:translateX(22px)'), ('100', 'transform:none'), rest='transform:translateX(22px)'))
        s.add(s.a(r(22, y, 262, 64, 16, 'none', '$a', 2), (f'0,{q - 1}', 'opacity:0'), (f'{q}', 'opacity:1'), (f'{q + 8},100', 'opacity:0'), gone=True))
    groups = [('Privacy', 38), ('Power', 64), ('Gaming', 41), ('Updates', 30), ('Sound', 14), ('Taskbar', 26), ('Start', 18), ('Explorer', 32)]
    for i, (name, _) in enumerate(groups):
        x, y = 22 + (i % 4) * 177, 348 + (i // 4) * 80
        s.add(glass(x, y, 166, 66, 16), c(x + 32, y + 33, 15, 'url(#g)', '.9'), p(['M%d %dl6 -3v-7l-6-3-6 3v7z', 'M%d %dl-3-7h7l-3-8', 'M%d %dh8m-14 0h4m2-6v5', 'M%d %da7 7 0 1 1 6-9', 'M%d %dv-13l8 3', 'M%d %dm-8 0h16', 'M%d %dv-12m-6 6h12', 'M%d %dh-8v-12h6l3 3h5v9z'][i] % (x + 32, y + 40), '$ink', 2.4), t(x + 58, y + 38.5, name, 16, '$text', 600))
        s.add(s.a(r(x, y, 166, 66, 16, 'url(#g)', op='.22'), (f'0,{4 + i * 11}', 'opacity:0'), (f'{6 + i * 11}', 'opacity:1'), (f'{16 + i * 11 if i < 7 else 98},100', 'opacity:0'), gone=True))
    s.write()


def iso_build():
    s = Scene('isobuild', 'windows', 'WIM Util and answer files', 'Your own Windows installer.', 'Put your settings and your PC\'s drivers into the Windows ISO. Setup gets its answers from your file and finishes the way you like it.',
              [('Take a Windows ISO', 'Unpacked for you; make the image smaller or faster to install.'), ('Add what is yours', 'An answer file from your Winhance choices, and this PC\'s drivers.'), ('One new ISO', 'Boots on old and new PCs, and is ready for a USB stick.')],
              'Layers for Windows, settings, app choices and drivers float down onto each other and turn into a shining disc.')
    layers = [('Windows 11', '#60a5fa', 4), ('Your settings', '#a78bfa', 18), ('Your app choices', '#f472b6', 29), ('Drivers of this PC', '#34d399', 40)]
    s.add(f'<ellipse cx="240" cy="390" rx="250" ry="110" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>')
    for i, (name, col, q) in enumerate(layers):
        z = i * 46
        slab = prism(-105, -105, 210, 210, 24, col) + isotext(0, 0, 24, name, 21, '#ffffff')
        s.add(s.a(at(240, 366 - z, slab), (f'0,{q}', 'opacity:0;transform:translateY(-190px)'), (f'{q + 6}', 'opacity:1;transform:translateY(8px)'), (f'{q + 8},60', 'opacity:1;transform:none'), (f'{66},97', f'opacity:1;transform:translateY({z - i * 25}px)'), ('100', 'opacity:0'), rest=f'transform:translateY({z - i * 25}px)'))
        s.add(s.show(glass(470, 24 + i * 62, 250, 50, 14) + r(484, 24 + i * 62 + 14, 22, 22, 6, col) + t(520, 24 + i * 62 + 31, name, 16, '$text', 600) + check(696, 49 + i * 62, 10), q + 6, 97, 'left', dist=50))
    ring = ''.join(s.a(f'<ellipse cx="240" cy="330" rx="180" ry="96" fill="none" stroke="{col}" stroke-width="3"/>', (f'0,{62 + j * 4}', 'opacity:0;transform:scale(.4)'), (f'{66 + j * 4}', 'opacity:1'), (f'{80 + j * 4},100', 'opacity:0;transform:scale(1.7)'), gone=True) for j, col in enumerate(['$a', '$b', '#f472b6']))
    s.add(ring)
    disc = c(0, 0, 92, 'url(#g)') + c(0, 0, 92, 'none', stroke='#ffffff', sw=1.5).replace('/>', ' stroke-opacity=".5"/>') + ''.join(c(0, 0, q, 'none', stroke='#ffffff', sw=1).replace('/>', ' stroke-opacity=".25"/>') for q in (80, 68, 56, 44)) + '<path d="M0 0L-30 -88A92 92 0 0 1 14 -91z" fill="#fff" fill-opacity=".38"/><path d="M0 0L30 88A92 92 0 0 1 -14 91z" fill="#fff" fill-opacity=".28"/>' + c(0, 0, 26, '$card') + c(0, 0, 9, '$bg')
    s.add(s.show(at(595, 378, s.a(disc, ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), dur=5, ease='linear')), 70, 97, 'big', 5), s.show(s.flow('M352 378H498', '$a', 1.2, 24, 4), 66, 97, 'fade'))
    s.add(s.show(t(595, 502, 'My-Windows-11.iso', 17, '$text', 700, 'middle'), 76, 97, 'up'))
    s.write()


def themes():
    s = Scene('themes', 'windows', 'Colours and themes', 'Eight colour schemes. Light or dark.', 'Every area has its own colour, so you always know where you are. All text was measured for easy reading in both themes.',
              [('Pick a scheme', 'Classic, Pink, Teal, Violet, Amber, Blue, Green or Neon.'), ('The whole app follows', 'Buttons, switches, bars and tabs change at once.'), ('Always readable', 'Text at 4.5 to 1 contrast or better, checked by tests.')],
              'A Winhance-FS window changes through eight colour schemes and from dark to light.', 16)
    sch = [('Classic', '#fbbf24', '#f472b6'), ('Pink', '#f472b6', '#c084fc'), ('Teal', '#2dd4bf', '#38bdf8'), ('Violet', '#a78bfa', '#818cf8'), ('Amber', '#fb923c', '#fbbf24'), ('Blue', '#60a5fa', '#22d3ee'), ('Green', '#34d399', '#a3e635'), ('Neon', '#22d3ee', '#f0f')]
    def app(dark, a, b, gid):
        bg, card, tx, so, ln = ('#12141c', '#1c202c', '#eef1f8', '#8f99ae', '#2a3040') if dark else ('#fbfcff', '#eef1f8', '#151a26', '#5a6478', '#dde2ee')
        s.defs.append(f'<linearGradient id="{gid}" x1="0" x2="1"><stop stop-color="{a}"/><stop offset="1" stop-color="{b}"/></linearGradient>')
        g = f'url(#{gid})'
        out = r(0, 0, 698, 372, 20, bg) + p('M168 0V372', ln, 1)
        for i, nm in enumerate(['Files', 'Search', 'Space', 'Projects', 'Memory', 'Settings']):
            y = 26 + i * 48
            out += (r(14, y, 140, 38, 11, a, op='.20') + r(14, y + 9, 4, 20, 2, g) if i == 1 else '') + c(38, y + 19, 7, a if i == 1 else so, None if i == 1 else '.6') + t(56, y + 24.500, nm, 15.5, tx if i == 1 else so, 600)
        out += r(192, 26, 482, 50, 14, card, ln) + lens(220, 49, 8, a) + t(244, 57, 'Search everything', 16, so) + r(566, 33, 100, 36, 11, g) + t(616, 56.500, 'Search', 15, '#10131c', 700, 'middle')
        for i in range(3):
            y = 92 + i * 56
            out += r(192, y, 482, 46, 12, card) + r(206, y + 9, 28, 28, 8, a, op='.35') + r(250, y + 13, 150 - i * 26, 8, 4, tx, op='.75') + r(250, y + 27, 90 + i * 20, 6, 3, so, op='.7') + r(622, y + 12, 40, 22, 11, g if i < 2 else ln) + c(650 if i < 2 else 633, y + 23, 8, '#ffffff')
        out += r(192, 272, 482, 74, 14, card) + t(210, 300, 'Building the index', 15, tx, 600) + t(656, 300, '72%', 15, a if dark else tx, 700, 'end') + r(210, 316, 446, 11, 6, ln) + r(210, 316, 321, 11, 6, g)
        return out
    s.defs.append('<clipPath id="ap"><rect width="698" height="372" rx="20"/></clipPath>')
    frame = r(0, 24, 698, 372, 20, '$shade', op='$shadeo', extra='filter="url(#sh)"')
    layers = ''
    for i, (name, a, b) in enumerate(sch):
        q = i * 12
        dark = i % 2 == 0 or i == 7
        lay = app(dark, a, b, f'sc{i}')
        if i == 0:
            layers += s.a(lay, ('0,100', 'opacity:1'))
        else:
            sx = 60 + i * 83
            layers += s.a(lay, (f'0,{q}', f'opacity:1;clip-path:circle(0px at {sx}px 400px)'), (f'{q + 5},98', f'opacity:1;clip-path:circle(860px at {sx}px 400px)'), ('100', f'clip-path:circle(860px at {sx}px 400px);opacity:0'), rest=f'clip-path:circle(860px at {sx}px 400px)' if i == 7 else 'opacity:0')
    s.add(at(22, 12, frame + f'<g clip-path="url(#ap)">{layers}</g>' + r(0, 0, 698, 372, 20, 'none', '$line', 1.5)))
    for i, (name, a, b) in enumerate(sch):
        x = 66 + i * 87
        s.defs.append(f'<linearGradient id="sw{i}" x1="0" y1="0" x2="1" y2="1"><stop stop-color="{a}"/><stop offset="1" stop-color="{b}"/></linearGradient>')
        s.add(c(x, 436, 21, f'url(#sw{i})'), t(x, 482, name, 14, '$soft', 600, 'middle'))
        s.add(s.a(c(x, 436, 28, 'none', stroke=a, sw=3), *([('0,11', 'opacity:1'), ('13,100', 'opacity:0')] if i == 0 else [(f'0,{i * 12 - 1}', 'opacity:0'), (f'{i * 12},{i * 12 + 11}', 'opacity:1')] + ([(f'{i * 12 + 12.9},100', 'opacity:0')] if i < 7 else [('97,100', 'opacity:0')])), gone=i < 7))
    s.write()


iso_build.__name__ = 'isobuild'
ALL = [environment, memory, leaks, automatic, streams, undelete, versions, apps, customize, iso_build, themes]
