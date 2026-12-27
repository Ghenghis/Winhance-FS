"""Scenes: the picture at the top, and finding things."""
import math
import random

from kit import *


def hero():
    s = Scene('hero', 'find', '', 'Winhance-FS', '', [], 'A city of data grows out of three drives. A search box finds one file, the drives swap letters, and the project is still found.', 16)
    rnd = random.Random(7)
    w, h = 1280, 680
    s.defs.append('<linearGradient id="tt" x1="0" y1="0" x2="1" y2=".25"><stop stop-color="$text"/><stop offset=".42" stop-color="$text"/><stop offset=".62" stop-color="$a"/><stop offset=".8" stop-color="$b"/><stop offset="1" stop-color="#f472b6"/></linearGradient>'
                  '<linearGradient id="sheen" x1="0" x2="1"><stop stop-color="#fff" stop-opacity="0"/><stop offset=".5" stop-color="#fff" stop-opacity=".75"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></linearGradient>'
                  '<clipPath id="word"><text x="60" y="212" font-size="104" font-weight="800" letter-spacing="-5">Winhance-FS</text></clipPath>'
                  '<linearGradient id="beam" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$a" stop-opacity="0"/><stop offset="1" stop-color="$a" stop-opacity=".5"/></linearGradient>')
    # floor grid, fading out
    grid = ''
    for i in range(-9, 10):
        a, b = iso(i * 52, -468), iso(i * 52, 468)
        e, f = iso(-468, i * 52), iso(468, i * 52)
        grid += f'M{n(a[0])} {n(a[1])}L{n(b[0])} {n(b[1])}M{n(e[0])} {n(e[1])}L{n(f[0])} {n(f[1])}'
    s.defs.append('<mask id="fm"><ellipse cx="0" cy="0" rx="560" ry="290" fill="url(#fade)"/></mask>')
    floor = f'<g mask="url(#fm)">{p(grid, "$a", 1, extra="stroke-opacity=" + chr(34) + ".34" + chr(34))}</g>'
    city = floor
    # streets of light under the blocks
    for i, (x0, y0, x1, y1, col) in enumerate([(-300, -26, 300, -26, '$a'), (26, -300, 26, 300, '$b'), (-300, 130, 300, 130, '#f472b6'), (-130, -300, -130, 300, '$a')]):
        a, b = iso(x0, y0), iso(x1, y1)
        city += s.flow(f'M{n(a[0])} {n(a[1])}L{n(b[0])} {n(b[1])}', col, 2.6 + i * .5, 14, 2.4, False, delay=i * .7)
    for i in range(3):
        city += s.a(f'<ellipse cx="0" cy="0" rx="70" ry="40" fill="none" stroke="$a" stroke-width="2.500"/>', ('0', 'transform:scale(.5);opacity:0'), ('12', 'opacity:.8'), ('100', 'transform:scale(6);opacity:0'), dur=6, delay=-i * 2, ease='ease-out', gone=True)
    cols = ['#38bdf8', '#818cf8', '#a78bfa', '#f472b6', '#34d399', '#fbbf24', '#fb7a4b', '#2dd4bf']
    blocks = []
    for gx in range(-4, 4):
        for gy in range(-4, 4):
            if (gx in (-1, 0) and gy in (-1, 0)) or abs(gx + .5) + abs(gy + .5) > 6:
                continue
            dist = math.hypot(gx + .5, gy + .5)
            hh = max(10, (5.2 - dist) * 26 * rnd.uniform(.45, 1.5))
            blocks.append((gx * 52 + 6, gy * 52 + 6, 40, 40, hh, cols[rnd.randrange(8)], dist))
    blocks.sort(key=lambda b: b[0] + b[1])
    core = False
    for x, y, bw, bd, hh, col, dist in blocks:
        if not core and x + y > -20:
            core = True
            tx, ty = iso(0, 0)
            city += s.a(f'<path d="M-52 0L-34 -420H34L52 0L0 30z" fill="url(#beam)"/>', ('0,100', 'opacity:.35'), ('50', 'opacity:.9'), dur=4)
            city += s.rise(-46, -46, 92, 92, 96, '$a', 1, 9)
        t0 = 2 + dist * 2
        city += s.rise(x, y, bw, bd, hh, col, n(t0) and round(t0, 1), round(t0 + 9, 1), 96)
    top = iso(0, 0, 96)
    cube = s.a(prism(-30, -30, 60, 60, 60, '$b', 0) + isotext(0, 0, 60, 'FS', 26, '#ffffff', 800), ('0,100', 'transform:translateY(0)'), ('50', 'transform:translateY(-20px)'), dur=5, ease='ease-in-out')
    city += s.a(at(0, top[1] - 6, cube), ('0,8', 'opacity:0'), ('13,96', 'opacity:1'), ('100', 'opacity:0'))
    # sparks that rise
    for i in range(26):
        x, y = rnd.uniform(-420, 420), rnd.uniform(-140, 190)
        city += s.a(c(x, y, rnd.uniform(1.3, 3.2), rnd.choice(['$a', '$b', '#f472b6'])), ('0', 'transform:translateY(40px);opacity:0'), ('20', 'opacity:.95'), ('100', f'transform:translateY(-{rnd.randint(150, 330)}px);opacity:0'), dur=round(rnd.uniform(4, 9), 1), delay=-round(rnd.uniform(0, 9), 1), gone=True, ease='linear')
    s.add(at(872, 402, city, 1.02))
    # words
    s.add('<text x="60" y="212" font-size="104" font-weight="800" letter-spacing="-5" fill="url(#tt)">Winhance-FS</text>')
    s.add('<g clip-path="url(#word)">' + s.a('<rect x="-240" y="110" width="200" height="140" fill="url(#sheen)" transform="skewX(-18)"/>', ('0,8', 'transform:translateX(0)'), ('38,100', 'transform:translateX(1150px)'), dur=7) + '</g>')
    s.add(t(66, 268, 'Find anything. Lose nothing.', 34, '$text', 600, spacing=-.8), t(66, 304, 'Your drives, files and projects, in milliseconds,', 20, '$soft'), t(66, 331, 'with every change shown first and one press to undo.', 20, '$soft'))
    # search box
    box = glass(60, 366, 452, 62, 18) + lens(92, 394, 10)
    s.add(box, s.type(122, 404, 'harbor.blend', 14, 26, 21))
    res = glass(60, 438, 452, 74, 18) + ficon(78, 451, 'blend', .98) + t(130, 471, 'harbor.blend', 18, '$text', 700)
    s.add(s.show(res + s.swap(t(130, 495, 'D:\\Harbor\\art', 15, '$soft', mono=True), t(130, 495, 'E:\\Harbor\\art', 15, '$soft', mono=True), 62) + s.swap(pill(494, 461, 'found at once', '$ok', 14, anchor='end'), pill(494, 461, 'still found', '$ok', 14, anchor='end'), 62), 28, 96, 'down'))
    s.add(s.show(pill(60, 528, 'Drive D: is now E:', '$warn', 14, dot=True), 54, 96, 'left'))
    x = 60
    for i, chip in enumerate(['Rust engine', 'Live index', 'Undo', '36 AI tools', 'Works offline']):
        cw = width(chip, 14.5, 600) + 30
        s.add(r(x, 588, cw, 34, 17, '$card', '$line') + t(x + cw / 2, 610, chip, 14.5, '$text', 600, 'middle'))
        x += cw + 9
    s.write(w=w, h=h, frame=False)


def search():
    s = Scene('search', 'find', 'Search', 'Every file, while you type.', 'Windows walks through folders one by one. Winhance-FS reads the drive\'s own table of files, so whole drives answer at once.',
              [('Read the table', 'The Rust engine reads the NTFS file table: 6 million files in about 6 seconds.'), ('Type', 'Words, wildcards, sizes, dates, regular expressions. Best match first.'), ('It stays right', 'The change journal keeps the index live. New files show up within seconds.')],
              'Rows stream from a drive into the search engine, a query is typed, results appear, and a new file joins them by itself.')
    s.add(at(117, 336, ssd('NTFS', '', '$a', 128, 92, 24)))
    s.add(s.flow('M212 336C250 336 214 134 246 134', '$a', 1.5, 16, 3))
    # the table that is read
    rows = ''
    for i in range(26):
        y, col = i * 22, ['$a', '$b', '$ok', '$warn'][i % 4]
        rows += c(18, y + 9, 4, col) + r(32, y + 4, 40 + (i * 37) % 60, 9, 4, '$soft', op='.55') + r(146, y + 4, 26, 9, 4, '$soft', op='.28')
    s.defs.append('<clipPath id="tb"><rect x="0" y="44" width="190" height="176"/></clipPath>')
    s.add(at(22, 20, glass(0, 0, 190, 222, 16) + t(18, 28, 'File table', 15, '$text', 600) + pill(176, 8, 'live', '$ok', 12, anchor='end', dot=True) + f'<g clip-path="url(#tb)">' + s.a(rows, ('0', 'transform:translateY(50px)'), ('100', 'transform:translateY(-346px)'), dur=5, ease='linear') + '</g>'))
    s.add(at(22, 418, glass(0, 0, 190, 86, 16) + s.count(18, 46, ['0', '412,906', '1,730,554', '3,218,470', '4,655,012', '5,841,339', '6,000,000'], 3, 26, 28) + t(18, 72, 'files in about 6 seconds', 14, '$soft')))
    s.add(glass(246, 20, 474, 64, 18), r(246, 20, 474, 64, 18, 'none', 'url(#g)', 2), lens(280, 48, 10), s.type(310, 59, 'harbor size:>10mb dm:7d', 32, 48, 20))
    data = [('blend', 'harbor-dock.blend', 'E:\\Harbor\\art', '148 MB'), ('mp4', 'harbor-trailer.mp4', 'D:\\Video\\2026', '96 MB'), ('jpg', 'harbor-sunset.jpg', 'C:\\Users\\You\\Pictures', '18 MB'), ('zip', 'harbor-backup.zip', 'F:\\Backup  (not connected)', '61 MB')]
    for i, (k, name, where, size) in enumerate(data):
        y = 100 + i * 78
        row = glass(246, y, 474, 68, 14) + ficon(262, y + 11, k, .95) + t(314, y + 30, name[6:], 0) + t(314, y + 31, 'harbor', 17, '$a', 700) + t(314 + width('harbor', 17, 700), y + 31, name[6:], 17, '$text', 600) + t(314, y + 53, where, 13.5, '$soft', mono=True) + t(702, y + 40, size, 15, '$soft', 600, 'end')
        s.add(s.show(row, 40 + i * 2.6, 97, 'up'))
    new = glass(246, 412, 474, 68, 14, '$ok', '.12') + ficon(262, 423, 'png', .95) + t(314, 443, 'harbor', 17, '$a', 700) + t(314 + width('harbor', 17, 700), 443, '-new-crane.png', 17, '$text', 600) + t(314, 465, 'Saved a moment ago', 14, '$ok', 600) + pill(702, 432, 'new', '$ok', 14, anchor='end')
    s.add(s.show(new, 72, 97, 'left', dist=60), s.move(ficon(0, 0, 'png', .7), (66, 100, 296), (73, 262, 426, .9), vis=(65, 74)))
    s.write()


def inside():
    s = Scene('inside', 'find', 'Search inside files', 'Remember a word? That is enough.', 'It reads what is in your documents, even the text in a photo or a scanned page. All on this PC; nothing is uploaded.',
              [('Read', 'Word, Excel, PDF, mail, code, notes, zip archives: over 100 kinds of files.'), ('See the text in pictures', 'Windows\' own text recognition reads photos and scans.'), ('Show the place', 'Each result shows the sentence with your words marked.')],
              'A light scans a photo of a receipt, the words lift off into an index, and a search shows the sentence they are in.')
    s.defs.append('<linearGradient id="scan" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$a" stop-opacity="0"/><stop offset="1" stop-color="$a" stop-opacity=".55"/></linearGradient><clipPath id="ph"><rect x="250" y="18" width="226" height="294" rx="16"/></clipPath>')
    # documents behind
    for i, (k, x, y, rot) in enumerate([('doc', 60, 40, -9), ('pdf', 150, 96, 6), ('xls', 56, 150, 5), ('txt', 146, 206, -6), ('zip', 62, 256, -3)]):
        s.add(s.a(f'<g transform="rotate({rot} {x + 24} {y + 30})">{ficon(x, y, k, 1.35)}</g>', ('0,100', 'transform:none'), ('50', 'transform:translateY(-9px)'), dur=5 + i, delay=-i, ease='ease-in-out'))
    s.add(s.flow('M200 165H250', '$a', 1.2, 26, 3), s.flow('M476 165H500', '$a', .9, 40, 3))
    # photo of a receipt
    photo = glass(250, 18, 226, 294, 16) + r(250, 18, 226, 294, 16, '$b', op='.22') + f'<g transform="rotate(-4 363 165)">' + r(284, 44, 158, 242, 5, '#fdfcf7') + t(363, 76, 'HARBOR TOOLS', 15, '#2b2f3a', 700, 'middle')
    for i, (a_, b_) in enumerate([('Drill set', '89.00'), ('Battery 18V', '54.50'), ('Warranty', '3 years'), ('Order', 'HT-20418')]):
        photo += t(300, 112 + i * 34, a_, 14, '#2b2f3a', 600) + t(426, 112 + i * 34, b_, 14, '#2b2f3a', 600, 'end') + p(f'M300 {122 + i * 34}H426', '#c9c5b8', 1)
    photo += p('M306 262v14m6-14v14m8-14v14m4-14v14m9-14v14m5-14v14m8-14v14m5-14v14m9-14v14m6-14v14m10-14v14m4-14v14m9-14v14m6-14v14m10-14v14', '#2b2f3a', 2.6) + '</g>'
    s.add(photo)
    s.add('<g clip-path="url(#ph)">' + s.a(r(250, -62, 226, 80, 0, 'url(#scan)') + r(250, 16, 226, 3, 1, '$a'), ('0,33', 'transform:translateY(0);opacity:0'), ('34', 'opacity:1'), ('45', 'transform:translateY(300px)'), ('56', 'transform:translateY(20px)'), ('62,100', 'transform:translateY(300px);opacity:0'), gone=True) + '</g>')
    # words that lift off into the index
    words = [('Drill set', 290, 98), ('Warranty', 286, 166), ('3 years', 380, 160), ('HT-20418', 368, 196), ('Battery 18V', 286, 132)]
    spots = [(520, 66), (610, 104), (524, 142), (596, 180), (520, 218)]
    s.add(glass(500, 18, 220, 294, 16), t(520, 48, 'Index', 15, '$soft', 600))
    for i, ((wd, x, y), (tx, ty)) in enumerate(zip(words, spots)):
        s.add(s.move(pill(0, 0, wd, '$a', 14), (39 + i * 3, x, y, .8), (47 + i * 3, tx if tx + width(wd, 14, 600) + 24 < 712 else 712 - width(wd, 14, 600) - 24, ty), (97, tx if tx + width(wd, 14, 600) + 24 < 712 else 712 - width(wd, 14, 600) - 24, ty), vis=(38 + i * 3, 98), gone=False))
    s.add(t(520, 290, 'Exact phrases: about 0.1 s', 13.5, '$soft'))
    # query and answer
    s.add(glass(22, 346, 698, 58, 18), r(22, 346, 698, 58, 18, 'none', 'url(#g)', 2), lens(54, 371, 9), s.type(82, 382, 'warranty drill', 62, 71, 19))
    ans = glass(22, 416, 698, 88, 16) + ficon(40, 435, 'jpg', 1.05) + t(98, 448, 'IMG_2214.jpg', 17, '$text', 700) + t(702, 448, 'Pictures\\2026', 14, '$soft', 400, 'end', mono=True)
    a0 = 98
    for word, hit in [('Harbor Tools, ', 0), ('Drill', 1), (' set 89.00, Battery 18V, ', 0), ('Warranty', 1), (' 3 years', 0)]:
        ww = width(word, 16, 600 if hit else 400)
        ans += (r(a0 - 3, 463, ww + 6, 24, 6, '$a', op='.24') if hit else '') + t(a0, 481, word, 16, '$a' if hit else '$soft', 600 if hit else 400, extra='xml:space="preserve"')
        a0 += ww
    s.add(s.show(ans, 74, 97, 'up'))
    s.write()


def atlas():
    s = Scene('atlas', 'space', 'Space map and Drive Atlas', 'See what fills your drive.', 'Every folder is a block. Its size is the space it takes, its colour the kind of file. It reads the index, so there is no waiting for a scan.',
              [('Whole drives at once', 'Every drive as one coloured bar, in about a tenth of a second.'), ('Step inside', 'Open a block and it splits into what it really holds, down to one file.'), ('Clean from the map', 'Colour by kind, age, copies or safe to clean. Recycle Bin, with undo.')],
              'A drive bar splits into kinds of files, blocks of a storage city rise, one is opened, and old files are sent to the Recycle Bin.', 14)
    kinds = [('Games', 412, '#a78bfa'), ('Video', 231, '#f472b6'), ('Pictures', 160, '#2fb6a3'), ('Code', 121, '#60a5fa'), ('AI models', 102, '#fb923c')]
    total = sum(k[1] for k in kinds)
    s.defs.append('<clipPath id="barc"><rect x="0" y="0" width="698" height="34" rx="12"/></clipPath>')
    x, bar, leg = 0, '', ''
    for i, (k, v, col) in enumerate(kinds):
        bw = 698 * v / total
        bar += s.grow(r(x, 0, bw - 3, 34, 3, col), 2 + i * 2.2, 7 + i * 2.2)
        leg += s.show(c(i * 140 + 6, 58, 5, col) + t(i * 140 + 18, 63, k, 14.5, '$text', 600) + t(i * 140 + 18, 82, f'{v} GB', 13.5, '$soft'), 5 + i * 2.2, 97, 'fade')
        x += bw
    s.add(at(22, 14, r(0, 0, 698, 34, 12, '$sunk') + f'<g clip-path="url(#barc)">{bar}</g>' + leg))
    blocks = [(-170, -150, 150, 130, 104, '#a78bfa', 'Racing'), (-10, -150, 96, 130, 72, '#8b6cf0', 'Mods'), (96, -150, 84, 60, 60, '#60a5fa', 'src'), (96, -80, 84, 60, 40, '#60a5fa', 'cache'),
              (-170, -10, 84, 160, 88, '#f472b6', '2025'), (-76, -10, 100, 76, 112, '#f472b6', 'Video'), (-76, 76, 100, 74, 36, '#2fb6a3', 'Raw'), (34, -10, 146, 76, 70, '#fb923c', 'Models'), (34, 76, 70, 74, 46, '#2fb6a3', 'Trips'), (114, 76, 66, 74, 26, '#34d399', 'Docs')]
    blocks.sort(key=lambda b: b[0] + b[1] + (b[2] + b[3]) / 2)
    city = f'<ellipse cx="0" cy="26" rx="320" ry="170" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>' + prism(-186, -166, 382, 332, 0, '$card', -2)
    for i, (bx, by, bw, bd, bh, col, name) in enumerate(blocks):
        blk = s.rise(bx, by, bw, bd, bh, col, 14 + i * 1.5, 23 + i * 1.5, 97, name, 15)
        if name == 'cache':
            blk = s.a(blk, ('0,82', 'transform:none;opacity:1'), ('90,98', 'transform:translateY(-120px);opacity:0'), ('100', 'opacity:0'))
        city += blk
    s.add(at(330, 346, city, .9))
    top = iso(-95, -85, 150)
    s.add(s.show(glass(12, 122, 176, 66, 14) + t(28, 149, 'Racing', 16, '$text', 700) + t(28, 172, '184 GB, 45% of games', 13.5, '$soft'), 42, 66, 'right', gone=True))
    s.add(s.show(glass(536, 132, 184, 158, 16) + t(554, 160, 'Colour by', 14, '$soft', 600) + ''.join(c(560, 184 + i * 26, 6, col) + t(576, 189 + i * 26, q, 15, '$text', 600 if i == 3 else 400) for i, (q, col) in enumerate([('Kind', '#a78bfa'), ('Age', '#60a5fa'), ('Copies', '#f472b6'), ('Safe to clean', '$ok')])), 66, 97, 'left'))
    s.add(s.show(glass(536, 420, 184, 84, 16, '$ok') + s.count(554, 458, ['0 GB', '9 GB', '21 GB', '38 GB'], 84, 91, 28, '$ok') + t(554, 484, 'back, with undo', 14.5, '$soft'), 82, 97, 'up'))
    s.write()


def quick():
    s = Scene('quick', 'find', 'Quick search and command palette', 'Two keys. Anything opens.', 'Search every file from any program, and run every action of the app by typing a few letters of its name.',
              [('Ctrl + Alt + Space, anywhere', 'A search box opens above whatever you are doing. Enter opens the file.'), ('Ctrl + K, in the app', 'Type part of an action, a tab, a folder or a path. Initials work too.'), ('It learns with you', 'Actions you use come first, and each one shows its shortcut.')],
              'Three keys are pressed and a search box opens above a game. Then Ctrl and K open the command palette.')
    s.defs.append('<linearGradient id="sky" x1="0" y1="0" x2="0" y2="1"><stop stop-color="#1b1f4a"/><stop offset=".6" stop-color="#7a3d8f"/><stop offset="1" stop-color="#ff8a5c"/></linearGradient><clipPath id="gm"><rect x="22" y="16" width="698" height="390" rx="18"/></clipPath>')
    game = f'<g clip-path="url(#gm)"><rect x="22" y="16" width="698" height="390" fill="url(#sky)"/><circle cx="371" cy="250" r="62" fill="#ffd9a0"/><path d="M22 270l90-60 80 50 110-90 120 100 90-60 100 64 108-50v182H22z" fill="#2a1d4d"/><path d="M22 406L300 262h142L720 406z" fill="#171330"/>' + s.a(p('M371 262v10m0 14v16m0 18v24m0 24v34', '#ffd9a0', 4), ('0', 'transform:translateY(-14px)'), ('100', 'transform:translateY(14px)'), dur=.7, ease='linear') + '</g>'
    app = win(22, 16, 698, 390, 'Winhance-FS') + ''.join(r(42, 78 + i * 40, 128, 26, 8, '$a' if i == 1 else '$card2', op='.25' if i == 1 else None) for i in range(7)) + ''.join(r(190, 78 + i * 46, 510, 34, 10, '$card2') for i in range(7))
    s.add(r(22, 40, 698, 390, 18, '$shade', op='$shadeo', extra='filter="url(#sh)"'), s.swap(game, app, 48))
    def panel(y0, items, title):
        out = ''
        for i, (ic, name, sub, key) in enumerate(items):
            y = y0 + i * 54
            out += (r(142, y, 458, 48, 12, '$a', op='.17') if i == 0 else '') + ic(156, y + 6) + t(206, y + 22, name, 16, '$text', 600) + t(206, y + 40, sub, 13, '$soft') + (r(590 - width(key, 13, 600) - 18, y + 12, width(key, 13, 600) + 18, 25, 7, '$card2', '$line') + t(581 - width(key, 13, 600) / 1, y + 29, key, 13, '$soft', 600) if key else '')
        return out
    f1 = [(lambda x, y: ficon(x, y, 'doc', .72), 'Invoice March.docx', 'Documents\\2026', 'Enter'), (lambda x, y: ficon(x, y, 'pdf', .72), 'invoice-0318.pdf', 'Downloads', ''), (lambda x, y: fold(x, y + 3, .62), 'Invoices', 'D:\\Office', '')]
    dot = lambda ch: (lambda x, y: r(x, y, 36, 36, 10, 'url(#g)') + t(x + 18, y + 24, ch, 17, '$ink', 700, 'middle'))
    f2 = [(dot('N'), 'New Folder', 'File Browser', 'Ctrl+Shift+N'), (dot('D'), 'Find Duplicates', 'Duplicates', ''), (dot('E'), 'Check PATH', 'Environment Doctor', '')]
    head = glass(126, 78, 490, 250, 20) + p('M126 140H616', '$line', 1) + lens(158, 106, 9)
    s.add(s.show(head + s.type(188, 117, 'invoice', 13, 20, 20) + s.show(panel(150, f1, ''), 20, 97, 'fade', 2), 9, 46, 'pop', 2.5, gone=True))
    s.add(s.show(head + s.type(188, 117, 'nf', 60, 63, 20) + s.show(panel(150, f2, ''), 63, 97, 'fade', 2), 57, 97, 'pop', 2.5))
    ks = s.key(150, 446, 'Ctrl', (8, 56)) + t(256, 476, '+', 20, '$soft', 600, 'middle')
    s.add(at(0, 0, s.key(196, 440, 'Ctrl', (7, 55))), t(272, 470, '+', 20, '$faint', 600, 'middle'))
    s.add(s.swap(s.key(290, 440, 'Alt', (7,)) + t(365, 470, '+', 20, '$faint', 600, 'middle') + s.key(384, 440, 'Space', (7,), 150), s.key(290, 440, 'K', (55,)) + t(368, 470, 'every action, tab and folder', 16, '$soft'), 49))
    s.write()


def activity():
    s = Scene('activity', 'find', 'Activity', 'What changed? Look at the film.', 'Every file made, changed, renamed, moved or deleted, newest first. Even what happened while the app was closed.',
              [('It comes from the drive', 'NTFS keeps a change journal. Reading it costs next to nothing.'), ('Only what matters', 'Your files, not the noise of Windows. By hour, day, folder or kind.'), ('Go there', 'Open the file, its folder, or see its old name and place.')],
              'A river of events runs from the drive; noise is filtered out and four events land on a timeline of the day.')
    rnd = random.Random(8)
    s.add(at(110, 96, ssd('Drive', '', '$a', 116, 84, 22)))
    river = 'M190 96C300 20 380 170 500 96S660 40 760 96'
    s.add(p(river, '$a', 46, extra='stroke-opacity=".10"'), s.flow(river, '$a', 2.4, 10, 3), s.flow(river, '$b', 3.1, 7, 3, False, delay=1))
    for i in range(16):
        noise = i % 4 != 0
        col = '$faint' if noise else ['$ok', '$a', '$warn', '$bad'][i // 4]
        q = i * 5.6
        s.add(s.move(c(0, 0, 6 if noise else 11, col), (q, 180, 96), (q + 4, 290, 62), (q + 8, 385, 100), (q + 11, 440, 116) if not noise else (q + 11, 430, 210, .3), vis=(q, q + 11), ease='linear'))
    s.add(s.show(glass(396, 40, 88, 112, 18, '$b', '.18') + p('M416 74h48l-18 22v24l-12 8v-32z', '$b', 3) , 1, 97, 'pop'))
    s.add(p('M66 210V500', '$line', 4), s.flow('M66 210V500', '$a', 2.2, 14, 4, False))
    rows = [('jpg', 'harbor-sunset.jpg', 'new, in Pictures', '15:31', '$ok', 'New'), ('doc', 'Offer final.docx', 'was Offer v3.docx', '13:05', '$a', 'Renamed'), ('blend', 'crane.blend', 'from Desktop to E:\\Harbor', '10:47', '$warn', 'Moved'), ('zip', 'old-build.zip', 'can still be recovered', '09:12', '$bad', 'Deleted')]
    for i, (k, name, what, when, col, say) in enumerate(rows):
        y = 190 + i * 80
        q = 8 + i * 20
        s.add(s.show(glass(96, y, 624, 68, 16) + ficon(114, y + 11, k, .95) + t(168, y + 31, name, 17.5, '$text', 700) + t(168, y + 53, what, 14.5, '$soft') + pill(704, y + 19, say, col, 15, anchor='end') + t(560, y + 40, when, 16, '$soft', 600, 'end', True), q, 97, 'left', dist=70), s.show(c(66, y + 34, 10, col) + s.a(c(66, y + 34, 10, 'none', stroke=col, sw=2.5), ('0', 'transform:none;opacity:1'), ('100', 'transform:scale(2.6);opacity:0'), dur=2, gone=True), q, 97, 'pop'))
    s.write()


def meaning():
    s = Scene('meaning', 'find', 'Search by meaning', 'It knows what you mean.', 'You type "rental contract" and find "tenancy agreement". A small language model on your PC knows they are close. Off until you want it.',
              [('Words become places', 'Each text gets a point in a space of meanings.'), ('Your question, too', 'What lies near it is what you meant, whatever words were used.'), ('On your PC only', 'An 87 MB model, fetched only after you agree. No cloud.')],
              'A galaxy of words; a question lands in it, rings spread out, and lines connect it to texts with the same meaning.')
    rnd = random.Random(31)
    groups = [(190, 150, '$a', ['tenancy agreement', 'lease 2024', 'landlord letter']), (560, 130, '$ok', ['pancake recipe', 'shopping list', 'dinner ideas']), (560, 360, '$warn', ['engine torque', 'service manual', 'oil change']), (190, 372, '#f472b6', ['wedding speech', 'guest list', 'seating plan'])]
    field = ''
    for i in range(120):
        gx, gy, col, _ = groups[i % 4]
        a_, d = rnd.uniform(0, 6.28), abs(rnd.gauss(0, 1)) * 74
        field += c(gx + d * math.cos(a_) * 1.35, gy + d * math.sin(a_) * .8, rnd.uniform(1.4, 4), col, n(rnd.uniform(.35, .95)))
    s.add(s.a(field, ('0,100', 'transform:rotate(-2deg)'), ('50', 'transform:rotate(2.5deg) scale(1.03)'), dur=12, ease='ease-in-out'))
    spots = [(-98, -58), (62, -14), (-104, 40)]
    for gx, gy, col, words in groups:
        for (dx, dy), wd in zip(spots, words):
            s.add(at(gx + dx, gy + dy, r(-5, -19, width(wd, 15, 600) + 38, 38, 12, '$card', '$line') + c(14, 0, 5, col) + t(27, 5, wd, 15, '$text', 600)))
    s.add(s.move(pill(0, 0, 'rental contract', '$a', 19, True), (38, 270, 440), (50, 296, 228), (100, 296, 228), vis=(36, 98), gone=False))
    for i in range(3):
        s.add(s.a(f'<ellipse cx="372" cy="245" rx="70" ry="42" fill="none" stroke="$a" stroke-width="2.500"/>', (f'0,{50 + i * 4}', 'opacity:0;transform:none'), (f'{51 + i * 4}', 'opacity:1'), (f'{70 + i * 4},100', 'opacity:0;transform:scale(5)'), gone=True, ease='ease-out'))
    for i, (dx, dy) in enumerate(spots):
        d = f'M320 234L{190 + dx + 70} {150 + dy + 16}'
        s.add(s.draw(d, 58 + i * 4, 64 + i * 4, '$a', 3.5))
        s.add(s.show(at(190 + dx, 150 + dy, r(-5, -19, width(groups[0][3][i], 15, 600) + 38, 38, 12, 'none', '$a', 3)), 63 + i * 4, 97, 'fade'))
    s.add(s.show(glass(22, 452, 698, 56, 18) + check(52, 480, 12) + t(74, 486, 'tenancy agreement.pdf', 17, '$text', 700) + t(268, 486, 'found, though it never says "rental contract"', 15.5, '$soft'), 76, 97, 'up'), s.show(t(46, 486, '87 MB model, works offline, checked before use', 15.5, '$soft'), 2, 72, 'fade', gone=True))
    s.write()


def offline():
    s = Scene('offline', 'find', 'Drives in the drawer', 'Unplugged. Still searchable.', 'USB sticks, cards and external disks are catalogued by themselves. Later you search them all, without plugging one in.',
              [('Plug in once', 'The catalog is made silently in the background.'), ('Put it away', 'The drive can go in the drawer. Its list of files stays here.'), ('Search as always', 'The result says which drive to fetch, and when it was last seen.')],
              'A drive leaves the shelf and turns into a hologram; a search finds a file on it and says which drive to fetch.')
    for i, (name, col, x) in enumerate([('Holiday 2019', '#f472b6', 130), ('Archive', '#a78bfa', 371), ('Camera card', '#2dd4bf', 612)]):
        q = 34 + i * 4
        body = ssd(name, '', col, 150, 104, 22)
        holo = ''.join(f'<path d="M{"L".join(f"{n(a)} {n(b)}" for a, b in pts)}z" fill="{col}" fill-opacity=".10" stroke="{col}" stroke-width="2" stroke-dasharray="5 5"/>' for pts in ([iso(-75, -52, 22), iso(75, -52, 22), iso(75, 52, 22), iso(-75, 52, 22)], [iso(-75, 52, 22), iso(75, 52, 22), iso(75, 52), iso(-75, 52)], [iso(75, -52, 22), iso(75, 52, 22), iso(75, 52), iso(75, -52)])) + isotext(0, 0, 22, name, 17, col)
        s.add(s.a(at(x, 128, body), (f'0,{q}', 'opacity:1;transform:none'), (f'{q + 6},97', 'opacity:0;transform:translateY(-90px)'), ('100', 'opacity:0'), gone=True), s.show(at(x, 128, s.a(holo, ('0,100', 'transform:none'), ('50', 'transform:translateY(-7px)'), dur=4, delay=-i, ease='ease-in-out')), q + 3, 98, 'fade'))
        s.add(s.flow(f'M{x} 200C{x} 260 371 240 371 296', col, 1.3 + i * .2, 14, 3, vis=(3 + i * 3, 34)))
        if i == 0:
            s.add(s.a(f'<ellipse cx="{x}" cy="136" rx="124" ry="68" fill="none" stroke="$ok" stroke-width="3"/>', ('0,80', 'opacity:0;transform:scale(.8)'), ('84,97', 'opacity:1;transform:none'), ('100', 'opacity:0')))
    s.add(glass(221, 296, 300, 52, 16), fold(238, 308, .52), s.swap(t(282, 328, 'Cataloguing 3 drives', 16, '$text', 600), t(282, 328, '3 drives, none connected', 16, '$text', 600), 40))
    s.add(glass(22, 366, 698, 56, 18), r(22, 366, 698, 56, 18, 'none', 'url(#g)', 2), lens(54, 391, 9), s.type(82, 401, 'beach ext:mp4', 62, 72, 19))
    s.add(s.show(glass(22, 434, 698, 72, 16) + ficon(40, 447, 'mp4', .98) + t(94, 466, 'beach-day.mp4', 17.5, '$text', 700) + t(94, 489, 'on Holiday 2019, not connected, last seen 12 August', 15, '$soft') + pill(704, 455, 'fetch this drive', '$ok', 15, anchor='end'), 75, 97, 'up'))
    s.write()


ALL = [hero, search, inside, meaning, quick, activity, offline, atlas]
