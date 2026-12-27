"""Scenes: working with files, tidying up and getting space back."""
import math
import random

from kit import *


def browser():
    s = Scene('browser', 'tidy', 'File Browser', 'Two folders. One key between them.', 'A dual-pane browser with tabs, previews and drive bars. Nothing is ever overwritten in place, and Ctrl+Z takes back the last step.',
              [('F5 copies, F6 moves', 'Mark files on one side, press one key, and they are on the other side.'), ('Copies you can watch', 'Real progress, pause and cancel. A move deletes the source only after the check.'), ('Ctrl + Z', 'Undo the last copy, move, paste, rename, new folder or delete.')],
              'Three files fly from the left pane to the right, a transfer bar fills, and Undo brings them back.')
    s.add(win(22, 12, 698, 380, 'File Browser'), p('M371 56V392', '$line', 1))
    for i, (name, letter, frac) in enumerate([('Pictures', 'C:', .72), ('Trips', 'E:', .34)]):
        x = 40 + i * 349
        s.add(t(x, 86, name, 18, '$text', 700), t(x + 313, 86, letter, 15, '$soft', 600, 'end'), r(x, 98, 313, 6, 3, '$sunk'), s.grow(r(x, 98, 313 * frac, 6, 3, 'url(#g)'), 0, 5))
    files = [('jpg', 'dawn.jpg', '6.1 MB'), ('mp4', 'harbor.mp4', '412 MB'), ('jpg', 'quay.jpg', '5.4 MB'), ('doc', 'notes.docx', '84 KB'), ('mp3', 'waves.mp3', '9 MB')]
    for i, (k, name, size) in enumerate(files):
        y = 122 + i * 50
        mark = i < 3
        if mark:
            s.add(s.a(r(34, y - 5, 325, 46, 11, '$a', op='.20'), (f'0,{4 + i * 2}', 'opacity:0'), (f'{5 + i * 2},96', 'opacity:1'), ('100', 'opacity:0')))
        s.add(ficon(46, y, k, .74), t(86, y + 23, name, 16, '$text', 600), t(346, y + 23, size, 14, '$soft', anchor='end'))
    s.add(fold(396, 126, .56), t(444, y - 200 + 23, '2025', 16, '$text', 600))
    for i, (k, name, size) in enumerate(files[:3]):
        y = 172 + i * 50
        s.add(s.a(ficon(395, y, k, .74) + t(435, y + 23, name, 16, '$text', 600) + t(695, y + 23, size, 14, '$soft', anchor='end'), (f'0,{28 + i * 8}', 'opacity:0'), (f'{30 + i * 8},78', 'opacity:1'), (f'{81 + i}', 'opacity:0'), (f'{92 + i},97', 'opacity:0'), ('100', 'opacity:0'), gone=True))
        s.add(s.move(ficon(0, 0, k, .74), (18 + i * 8, 46, 122 + i * 50), (23 + i * 8, 215, 90 + i * 40, 1.25), (29 + i * 8, 395, y), vis=(17 + i * 8, 30 + i * 8), ease='linear'),
              s.move(ficon(0, 0, k, .74), (79 + i, 395, y), (84 + i, 215, 200 + i * 40, 1.1), (90 + i, 46, 122 + i * 50), vis=(78 + i, 91 + i), ease='linear'))
    bar = glass(170, 330, 402, 84, 18) + t(190, 360, 'Copying 3 files', 16, '$text', 600) + s.count(552, 360, ['12%', '34%', '58%', '81%', '100%'], 32, 56, 16, '$a', 700, 'end') + r(190, 374, 362, 9, 5, '$sunk') + s.grow(r(190, 374, 362, 9, 5, 'url(#g)'), 32, 56) + s.swap(t(190, 402, '4 seconds left', 13.5, '$soft'), t(190, 402, 'Checked, all three are complete', 13.5, '$ok', 600), 56)
    s.add(s.show(bar, 30, 76, 'up', gone=True), s.show(glass(170, 340, 402, 60, 18, '$ok') + check(202, 370, 12) + t(224, 376, 'Undone. Everything is as it was.', 16.5, '$text', 600), 88, 97, 'up'))
    s.add(at(0, 0, s.key(120, 446, 'F5', (17,), 74)), t(208, 475, 'copy', 16, '$soft'), s.key(286, 446, 'F6', (), 74), t(374, 475, 'move', 16, '$soft'), s.key(452, 446, 'Ctrl', (79,)), s.key(526, 446, 'Z', (79,)), t(592, 475, 'undo', 16, '$soft'))
    s.write()


def rename():
    s = Scene('rename', 'tidy', 'Batch Rename', 'A thousand names, tidy in one go.', 'Stack rules like building blocks and watch every new name before anything happens. Clashes are found first.',
              [('Stack the rules', 'Eight kinds: replace, add, remove, counter, case, extension, date, regex.'), ('Watch the names change', 'The preview follows every key you press.'), ('Rename, or take it back', 'One press for the whole batch, one press to undo it.')],
              'Three rules slide in one after another and four camera file names change step by step into one pattern.')
    rules = [('Replace', 'IMG_  >  harbor-', 5), ('Counter', '001, 002, 003 ...', 16), ('Case', 'extension in lower case', 26)]
    for i, (name, what, q) in enumerate(rules):
        y = 14 + i * 80
        s.add(s.show(glass(22, y, 262, 68, 15) + r(22, y, 6, 68, 3, 'url(#gv)') + t(46, y + 29, name, 17, '$text', 700) + t(46, y + 52, what, 14, '$soft', mono=False) + ''.join(c(262, y + 24 + j * 10, 2, '$faint') + c(254, y + 24 + j * 10, 2, '$faint') for j in range(3)), q, 97, 'right', 3, dist=60))
        s.add(s.flow(f'M284 {y + 34}C318 {y + 34} 312 128 340 128', '$a', 1.4, 18, 3, vis=(q + 2, 97)))
    names = [('IMG_4021.JPG', 'harbor-4021.JPG', 'harbor-001.JPG', 'harbor-001.jpg'), ('IMG_4022.JPG', 'harbor-4022.JPG', 'harbor-002.JPG', 'harbor-002.jpg'), ('IMG_4031.JPG', 'harbor-4031.JPG', 'harbor-003.JPG', 'harbor-003.jpg'), ('IMG_4040.JPG', 'harbor-4040.JPG', 'harbor-004.JPG', 'harbor-004.jpg'), ('IMG_4058.JPG', 'harbor-4058.JPG', 'harbor-005.JPG', 'harbor-005.jpg')]
    s.add(win(340, 14, 380, 350, 'Live preview', False))
    for i, stages in enumerate(names):
        y = 74 + i * 56
        s.add(ficon(358, y, 'jpg', .84), r(402, y - 2, 300, 42, 10, '$sunk'))
        for j, name in enumerate(stages):
            a0 = 0 if j == 0 else rules[j - 1][2] + 2 + i * .9
            a1 = rules[j][2] + 2 + i * .9 if j < 3 else 80 + i
            stops = ([] if j == 0 else [(f'0,{a0}', 'opacity:0;transform:translateY(20px)')]) + [(f'{"0," if j == 0 else ""}{a0 + 1.4}' if j else '0', 'opacity:1;transform:none'), (f'{a1}', 'opacity:1;transform:none'), (f'{a1 + 1.4},{"100" if j else "80"}', 'opacity:0;transform:translateY(-20px)')]
            if j == 0:
                stops += [(f'{82 + i},100', 'opacity:1;transform:none')]
            s.add(s.a(t(416, y + 25, name, 17, '$text' if j < 3 else '$a', 600, mono=True), *stops, gone=j < 3))
        s.add(s.a(check(682, y + 19, 10), (f'0,{52 + i * 1.6}', 'opacity:0;transform:scale(.3)'), (f'{54 + i * 1.6},78', 'opacity:1;transform:none'), ('80,100', 'opacity:0;transform:scale(.3)')))
    s.add(glass(22, 264, 262, 100, 15), s.count(42, 316, ['1', '148', '390', '702', '1,000'], 50, 62, 38, '$a'), t(42, 344, 'files renamed', 15, '$soft'))
    s.add(at(0, 0, glass(22, 392, 698, 92, 18)), s.press(button(42, 418, 150, 'Rename'), 49), s.press(button(206, 418, 170, 'Undo last batch', False), 79))
    s.add(s.show(alert(410, 438, 11) + t(430, 443, 'Two names clash? You see it here first.', 15, '$soft'), 4, 47, 'fade', gone=True), s.show(check(410, 438, 11) + t(430, 443, 'Done. 1,000 files, no clash.', 15.5, '$text', 600), 62, 78, 'fade', gone=True), s.show(check(410, 438, 11, '$a') + t(430, 443, 'All the old names are back.', 15.5, '$text', 600), 86, 97, 'fade'))
    s.add(s.cursor((0, 640, 300), (40, 640, 300), (48, 120, 440), (56, 150, 452), (72, 300, 460), (78, 292, 440), (90, 300, 446), (100, 640, 300), clicks=(49, 79)))
    s.write()


def organizer():
    s = Scene('organizer', 'tidy', 'Smart Organizer and folder rules', 'Chaos in. Order out.', 'Sorts a crowded folder by type, date, project, size or subject. New downloads can be sorted for you, after a trial run you accept.',
              [('Analyze', 'Every category, file count and destination, before anything moves.'), ('Organize', 'Files go to their folders. A name clash gets a number, never an overwrite.'), ('Undo', 'Every file goes back, and the folders it made are removed.')],
              'A whirl of files of all kinds sorts itself into five folders.')
    rnd = random.Random(4)
    cats = [('Pictures', ['jpg', 'png'], '#2fb6a3'), ('Documents', ['doc', 'pdf', 'xls'], '#5b8def'), ('Videos', ['mp4'], '#d06ae8'), ('Archives', ['zip'], '#d6a021'), ('Installers', ['exe', 'iso'], '#64748b')]
    files = []
    for i in range(34):
        ci = [0, 0, 1, 1, 1, 2, 3, 4][i % 8]
        files.append((rnd.choice(cats[ci][1]), ci))
    for i, (name, ks, col) in enumerate(cats):
        x = 22 + i * 142
        count = sum(1 for f in files if f[1] == i)
        s.add(s.show(glass(x, 356, 130, 132, 18) + fold(x + 32, 376, 1.12, col) + t(x + 65, 456, name, 15, '$text', 600, 'middle') + s.count(x + 65, 476, ['0', str(count * 9), str(count * 21), str(count * 37)], 38, 60, 14, '$soft', 600, 'middle', 88), 20 + i * 2, 88, 'up', 3))
    s.add(c(371, 176, 158, 'none', stroke='$a', sw=1.5).replace('/>', ' stroke-opacity=".35" stroke-dasharray="4 10"/>'), c(371, 176, 96, 'none', stroke='$b', sw=1.5).replace('/>', ' stroke-opacity=".35" stroke-dasharray="4 10"/>'))
    s.add(s.a(f'<path d="M371 176L371 18A158 158 0 0 1 500 86z" fill="$a" fill-opacity=".20"/>', ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), origin='0% 100%', dur=4, ease='linear', gone=True))
    order = sorted(range(34), key=lambda i: files[i][1] * 100 + i)
    for j, i in enumerate(order):
        k, ci = files[i]
        ang, rad = i * 2.399, 24 + 24 * i ** .5
        x, y = 371 + math.cos(ang) * rad * 1.75 - 14, 176 + math.sin(ang) * rad * .92 - 18
        q = 36 + j * .72
        s.add(s.move(ficon(0, 0, k, .74), (0, x, y), (12, x + rnd.uniform(-14, 14), y + rnd.uniform(-12, 12)), (24, x, y), (q, x, y), (q + 7, 22 + ci * 142 + 48, 382, .55), vis=(0, q + 7.4)))
        s.add(s.move(ficon(0, 0, k, .74), (86 + j * .12, 22 + ci * 142 + 48, 382, .5), (93 + j * .12, x, y), (100, x, y), vis=(86 + j * .12, 100)))
    s.add(s.show(pill(371, 6, '1,258 files in Downloads', '$text', 16, anchor='middle'), 1, 34, 'down', gone=True), s.show(glass(231, 128, 280, 88, 20, '$ok') + check(266, 172, 14) + t(294, 167, 'Everything in its place', 17, '$text', 700) + t(294, 190, 'Undo is ready', 15, '$soft'), 68, 84, 'pop'))
    s.write()


def duplicates():
    s = Scene('duplicates', 'space', 'Duplicate Finder', 'Same file, twice? Proven, byte by byte.', 'Three filters, each finer than the last, so millions of files take little time and nothing is ever called a copy by mistake.',
              [('Same size', 'Files with a size of their own are out at once.'), ('Same start and end', 'A quick fingerprint sorts out most of the rest.'), ('Same everything', 'SHA-256 of the whole file, again right before a delete. One always stays.')],
              'Files fall through three sieves. Only true copies reach the bottom, where one of each set is kept.')
    rnd = random.Random(3)
    levels = [(70, 520, 'Size', '412,906 files', '$a'), (196, 380, 'Quick fingerprint', '9,130 left', '$b'), (322, 240, 'SHA-256', '1,204 true copies', '$ok')]
    for i, (y, w, name, left, col) in enumerate(levels):
        x = 250 - w / 2 + 20
        q = [4, 30, 58][i]
        s.add(f'<ellipse cx="270" cy="{y + 28}" rx="{w / 2}" ry="26" fill="{col}" fill-opacity=".12" stroke="{col}" stroke-width="2.500"/>', f'<ellipse cx="270" cy="{y + 28}" rx="{w / 2 - 16}" ry="18" fill="none" stroke="{col}" stroke-opacity=".5" stroke-width="1.500" stroke-dasharray="3 7"/>')
        s.add(s.a(f'<ellipse cx="270" cy="{y + 28}" rx="{w / 2}" ry="26" fill="none" stroke="{col}" stroke-width="6"/>', ('0', 'opacity:0;transform:none'), ('8', 'opacity:.8'), ('100', 'opacity:0;transform:scale(1.18)'), dur=2.6, delay=-i * .8, gone=True))
        s.add(s.show(glass(546, y - 6, 174, 68, 14) + t(562, y + 22, name, 16, '$text', 700) + t(562, y + 45, left, 14.5, col, 600), q, 97, 'left'))
    cols = ['jpg', 'doc', 'mp4', 'zip', 'pdf', 'blend', 'png', 'mp3']
    for i in range(40):
        k = rnd.choice(cols)
        x = rnd.uniform(50, 470)
        depth = 3 if i % 8 == 0 else 2 if i % 4 == 1 else 1
        q = i * 1.35
        pts = [(q, x, -40), (q + 6, x, 74)]
        if depth == 1:
            s.add(s.move(ficon(0, 0, k, .6), *pts, (q + 9, x + (60 if x > 260 else -60), 110, .3), vis=(q, q + 9), ease='linear'))
        else:
            x2 = 270 + (x - 270) * .66
            pts += [(q + 13, x2, 200)]
            if depth == 2:
                s.add(s.move(ficon(0, 0, k, .6), *pts, (q + 16, x2 + (60 if x > 260 else -60), 236, .3), vis=(q, q + 16), ease='linear'))
            else:
                x3 = 270 + (x - 270) * .36
                s.add(s.move(ficon(0, 0, k, .6), *pts, (q + 21, x3, 326), (q + 25, 246, 404, .5), vis=(q, q + 25), ease='linear'))
    s.add(glass(22, 412, 698, 92, 18))
    for i, (k, lab, keep) in enumerate([('mp4', 'Newest, kept', 1), ('mp4', 'Copy', 0), ('mp4', 'Copy', 0)]):
        x = 44 + i * 150
        s.add(s.show((ficon(x, 432, k, 1.02) + t(x + 50, 455, 'trip.mp4', 15.5, '$text', 600) + t(x + 50, 477, lab, 14, '$ok' if keep else '$bad', 600)), 62 + i * 3, 97 if keep else 86, 'up', gone=not keep))
    s.add(s.show(s.press(button(500, 438, 200, 'Recycle the copies'), 83), 70, 88, 'fade', gone=True), s.show(s.count(700, 474, ['0 GB', '7 GB', '16 GB', '24 GB back'], 87, 93, 30, '$ok', 700, 'end'), 86, 97, 'fade'))
    s.write()


def recovery():
    s = Scene('recovery', 'space', 'Space Recovery', 'Move 100 GB of AI models. Break nothing.', 'Model folders move to another drive, and a link stays behind. LM Studio, Ollama and Hugging Face find them as before.',
              [('Find what is big', 'Temporary files, old installers, caches, crash dumps, AI model folders.'), ('Copy and check', 'Free space first, then the copy, then every file is verified.'), ('Leave a link', 'The old path still works. Move Back brings the folder home.')],
              'Model blocks travel over a bridge of light from a full drive to an empty one, and a glowing link stays behind.')
    s.add(at(170, 330, ssd('System', 'C:', '$card2', 230, 170, 26)), at(560, 330, ssd('Models', 'M:', '$card2', 230, 170, 26)))
    arc = 'M170 250C250 60 480 60 560 250'
    s.add(s.flow(arc, '$a', 1.5, 12, 4, vis=(26, 64)))
    mods = [('llama 70B', '#e0569b', 44, 40), ('qwen 32B', '#fb923c', 38, 20), ('flux', '#a78bfa', 32, 24)]
    # stacked on C, lifted from the top, landing on M
    z = 0
    stack = []
    for i, (name, col, h, gb) in enumerate(reversed(mods)):
        stack.append((name, col, h, z))
        z += h
    z = 0
    land = []
    for name, col, h, gb in mods:
        land.append(z)
        z += h
    ghosts = ''.join(at(170, 304 - z0, prism(-58, -44, 116, 88, h, col)) for name, col, h, z0 in stack)
    s.add(s.a('<g opacity=".22">' + ghosts + '</g>', ('0,27', 'opacity:0'), ('30,62', 'opacity:1'), ('66,100', 'opacity:0'), gone=True))
    for i, (name, col, h, gb) in enumerate(mods):   # landed, lowest first
        s.add(s.a(at(560, 304 - land[i], prism(-58, -44, 116, 88, h, col) + isotext(0, 0, h, name, 17, '#ffffff')), (f'0,{37.6 + i * 11}', 'opacity:0'), (f'{37.8 + i * 11},97', 'opacity:1'), ('100', 'opacity:0'), ease='step-end'))
    for i, (name, col, h, z0) in enumerate(stack):  # still on C, lowest first
        k = len(stack) - 1 - i                       # the top one goes first
        q = 28 + k * 11
        blk = prism(-58, -44, 116, 88, h, col) + isotext(0, 0, h, name, 17, '#ffffff')
        s.add(s.move(blk, (0, 170, 304 - z0), (q, 170, 304 - z0), (q + 1.5, 178, 270 - z0), (q + 4, 280, 120), (q + 6, 450, 120), (q + 9, 552, 270 - land[k]), (q + 10, 560, 304 - land[k]), vis=(0, q + 11), ease='linear'))
    link = p('M170 306C250 420 480 420 560 306', '$a', 3, extra='stroke-dasharray="2 10"') + s.flow('M170 306C250 420 480 420 560 306', '$a', 2.4, 10, 3, False)
    s.add(s.show(link + r(255, 394, 220, 29, 15, '$bg') + pill(365, 394, 'link: the old path still works', '$a', 15, anchor='middle'), 68, 97, 'fade'))
    s.add(at(22, 436, glass(0, 0, 340, 74, 16) + t(18, 30, 'C: used', 14.5, '$soft') + s.count(322, 31, ['94%', '86%', '77%', '61%'], 62, 70, 19, '$ok', 700, 'end') + r(18, 44, 304, 12, 6, '$sunk') + s.a(r(18, 44, 286, 12, 6, 'url(#g)'), ('0,62', 'transform:none'), ('70,97', 'transform:scaleX(.65)'), ('100', 'transform:none'), origin='left', rest='transform:scaleX(.65)')))
    s.add(at(380, 436, glass(0, 0, 340, 74, 16) + s.swap(t(18, 43, 'Checking every file ...', 16, '$soft'), check(32, 37, 12) + t(54, 43, 'All copies are complete', 16.5, '$text', 600), 60)))
    s.write()


def storageplan():
    s = Scene('storageplan', 'space', 'Storage plan', 'Four numbers that never overlap.', 'What can go for certain, what probably can, what must stay, and what is not known. Each with the reason next to it.',
              [('Look at every file', 'Hard links, sparse and cloud files count for the room they really take.'), ('Sort by proof', 'Verified means compared in full. Likely says what it depends on.'), ('You tick, then approve', 'It goes to Repairs as a plan, and from there to the Recycle Bin.')],
              'Particles from a drive flow into four glowing tanks: verified, likely, protected and unknown.')
    s.add(at(371, 84, ssd('Projects', 'E:', '$a', 170, 116, 22), .95))
    tanks = [('Verified', '61 GB', 'exact copies', '$ok', 118), ('Likely', '38 GB', 'can be built again', '$warn', 84), ('Protected', '204 GB', 'only copy of your work', '$bad', 148), ('Unknown', '12 GB', 'kept and listed', '$soft', 38)]
    for i, (name, gb, why, col, fill) in enumerate(tanks):
        x = 22 + i * 178
        s.defs.append(f'<clipPath id="tk{i}"><rect x="{x}" y="214" width="164" height="196" rx="18"/></clipPath>')
        mid = x + 82
        s.add(s.flow(f'M371 128C371 190 {mid} 150 {mid} 214', col, 1.6 + i * .2, 12, 3, vis=(2 + i * 4, 66)))
        wave = f'M{x - 164} 12q20.500 -12 41 0t41 0t41 0t41 0t41 0t41 0t41 0t41 0V240H{x - 164}z'
        liquid = s.a(f'<path d="{wave}" fill="{col}" fill-opacity=".85"/>', ('0', 'transform:translateX(0)'), ('100', 'transform:translateX(82px)'), dur=3 + i * .4, ease='linear') + s.a(f'<path d="{wave}" fill="{col}" fill-opacity=".35"/>', ('0', 'transform:translate(82px,-7px)'), ('100', 'transform:translate(0,-7px)'), dur=4 + i * .5, ease='linear')
        s.add(glass(x, 214, 164, 196, 18), f'<g clip-path="url(#tk{i})">' + s.a(liquid, (f'0,{4 + i * 4}', 'transform:translateY(420px)'), (f'{60 + i * 2},97', f'transform:translateY({410 - fill}px)'), ('100', 'transform:translateY(420px)'), rest=f'transform:translateY({410 - fill}px)') + '</g>', r(x, 214, 164, 196, 18, 'none', '$line', 1.5))
        s.add(t(mid, 440, name, 18, '$text', 700, 'middle'), t(mid, 462, why, 13.5, '$soft', 400, 'middle'))
        s.add(s.show(t(mid, 246, gb, 25, '$text', 700, 'middle'), 40 + i * 5, 97, 'pop'))
    s.add(s.show(r(22, 482, 698, 30, 15, '$ok', op='.14') + check(42, 497, 9) + t(60, 502, '61 GB ticked for you. The rest is your decision, with the reason written beside it.', 14.5, '$text', 600), 74, 97, 'up'))
    s.write()


def spacewatch():
    s = Scene('spacewatch', 'space', 'Space watch', '"Full in 12 days." Before it happens.', 'Free space is measured every 30 minutes. You hear about it while there is still time, and which folder is growing.',
              [('Measure', 'Thirty days of free space for every drive, read quietly in the background.'), ('Look ahead', 'The trend shows the day a drive fills up. One big copy does not fool it.'), ('Name the cause', 'A folder that grew 5 GB in a day is named, with the files that did it.')],
              'A curve of free space draws itself, a dotted line continues it to the day the drive is full, and the growing folder is named.')
    s.add(glass(22, 14, 698, 344, 20), t(46, 48, 'Free space on C:', 17, '$text', 700))
    for i in range(4):
        s.add(p(f'M60 {90 + i * 72}H700', '$line', 1), t(52, 95 + i * 72, ['300', '200', '100', '0'][i], 12.5, '$faint', 400, 'end'))
    pts = [(60, 110), (95, 114), (130, 108), (165, 122), (200, 128), (235, 124), (270, 142), (305, 150), (340, 162), (375, 160), (410, 182), (445, 198), (470, 208)]
    d = 'M' + 'L'.join(f'{a} {b}' for a, b in pts)
    s.defs.append('<linearGradient id="ar" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$a" stop-opacity=".42"/><stop offset="1" stop-color="$a" stop-opacity="0"/></linearGradient><clipPath id="ac"><rect x="60" y="80" width="410" height="230"/></clipPath>')
    s.add('<g clip-path="url(#ac)">' + s.a(f'<path d="{d}V306H60z" fill="url(#ar)"/>', ('0,2', 'transform:translateX(-412px)'), ('30,97', 'transform:none'), ('100', 'opacity:0')) + '</g>', s.draw(d, 2, 30, '$a', 4))
    s.add(s.show(c(470, 208, 7, '$a') + s.a(c(470, 208, 7, 'none', stroke='$a', sw=3), ('0', 'transform:none;opacity:1'), ('100', 'transform:scale(3.4);opacity:0'), dur=1.8, gone=True) + pill(470, 164, 'today', '$a', 14, anchor='middle'), 29, 97, 'pop'))
    s.add(s.show(''.join(c(470 + i * 18.5, 208 + i * 9.8, 2.8, '$bad') for i in range(1, 11)), 38, 97, 'fade'), s.show(p('M664 80V306', '$bad', 2, extra='stroke-dasharray="5 6"') + alert(664, 306, 13, '$bad') + pill(700, 92, 'full in 12 days', '$bad', 16, True, 'end'), 46, 97, 'down'))
    s.add(t(60, 336, '30 days ago', 13, '$faint'), t(700, 336, 'in 12 days', 13, '$bad', 600, 'end'))
    for i, (name, gb, w, hot) in enumerate([('AppData\\Render cache', '+ 5.8 GB today', 250, 1), ('Downloads', '+ 0.6 GB', 60, 0), ('Pictures', '+ 0.1 GB', 18, 0)]):
        y = 378 + i * 46
        s.add(s.show(glass(22, y, 698, 40, 12, '$bad' if hot else None) + fold(38, y + 9, .46, '$bad' if hot else '$a') + t(80, y + 26, name, 15.5, '$text', 600) + r(330, y + 15, 250, 10, 5, '$sunk') + s.grow(r(330, y + 15, w, 10, 5, '$bad' if hot else '$a'), 68 + i * 3, 76 + i * 3) + t(702, y + 26, gb, 15, '$bad' if hot else '$soft', 600, 'end'), 64 + i * 3, 97, 'up'))
    s.write()


ALL = [browser, rename, organizer, duplicates, recovery, storageplan, spacewatch]
