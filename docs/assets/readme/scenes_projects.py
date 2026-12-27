"""Scenes: projects on many drives, approved repairs, AI assistants, the engine and the installation."""
import math
import random

from kit import *


def drives():
    s = Scene('drives', 'projects', 'Drive library', 'The letter changes. Your project is found.', 'Windows hands out drive letters as it likes. Winhance-FS knows each drive by what it is, so a project never gets lost.',
              [('Learn the drives', 'Each drive gets an identity from what is on it, not from its letter.'), ('Letters swap', 'Saved paths now point to the wrong place. The project does not.'), ('Clones, too', 'Two drives that look the same are told apart, or it says it cannot.')],
              'Two drives trade their letters. A saved path breaks, while a line of light keeps the project tied to its drive.')
    s.add(at(190, 310, ssd('', '', '$card2', 240, 170, 28)), at(550, 310, ssd('', '', '$card2', 240, 170, 28)), at(550, 280, prism(-50, -34, 100, 68, 22, '$b') + at(0, -24, prism(-50, -34, 100, 68, 14, '$b'))))
    s.add(s.show(at(550, 280, '<g opacity=".45">' + at(0, -92, prism(-50, -34, 100, 68, 22, '$b')) + '</g>'), 66, 97, 'down', dist=40))
    house = ''.join(prism(x, y, w, d, h, col) for x, y, w, d, h, col in [(-56, -40, 40, 36, 58, '$a'), (-10, -40, 50, 36, 34, '$b'), (-56, 2, 40, 34, 26, '#f472b6'), (-10, 2, 50, 34, 74, '$a')])
    s.add(at(190, 280, s.a(house, ('0,100', 'transform:none'), ('50', 'transform:translateY(-8px)'), dur=5, ease='ease-in-out')))
    s.add(s.flow('M190 186C190 120 260 96 330 70', '$ok', 1.6, 14, 3.4))
    s.add(glass(240, 14, 262, 62, 18, '$ok', '.08') + fold(258, 28, .56, '$a') + t(304, 42, 'Harbor', 18, '$text', 700), s.swap(t(304, 63, 'D:\\Harbor', 15, '$ok', 600, mono=True), t(304, 63, 'E:\\Harbor', 15, '$ok', 600, mono=True), 45), check(478, 45, 12))
    s.add(at(190, 310, isotext(0, 58, 28, 'Games SSD', 19)), at(550, 310, isotext(0, 58, 28, 'Backup', 19)))
    tag = lambda ch: f'<rect x="-34" y="-26" width="68" height="52" rx="16" fill="$shade" fill-opacity="$shadeo" filter="url(#blur)"/>' + r(-34, -26, 68, 52, 16, 'url(#g)') + t(0, 10, ch, 29, '$ink', 800, 'middle')
    s.add(s.move(tag('D:'), (0, 90, 210), (34, 90, 210), (39, 280, 130, 1.25), (44, 650, 210), (100, 650, 210), gone=False, vis=(0, 98)), s.move(tag('E:'), (0, 650, 210), (34, 650, 210), (39, 460, 300, 1.25), (44, 90, 210), (100, 90, 210), gone=False, vis=(0, 98)))
    s.add(s.show(pill(371, 100, 'Windows swapped the letters', '$warn', 16, anchor='middle'), 36, 60, 'pop', gone=True), s.show(pill(560, 92, 'A clone of Backup? It says so.', '$b', 16, anchor='middle'), 68, 97, 'pop'))
    s.add(glass(22, 440, 340, 64, 16), t(42, 467, 'A saved path', 14, '$soft'), t(42, 490, 'D:\\Harbor', 16, '$text', 600, mono=True), s.swap(check(334, 472, 12), cross(334, 472, 12), 46), s.show(t(312, 478, 'that is Backup now', 14.5, '$bad', 600, 'end'), 47, 97, 'fade'))
    s.add(glass(380, 440, 340, 64, 16), t(400, 467, 'Winhance-FS', 14, '$soft'), s.swap(t(400, 490, 'D:\\Harbor', 16, '$text', 600, mono=True), t(400, 490, 'E:\\Harbor', 16, '$text', 600, mono=True), 46), check(692, 472, 12), t(670, 478, 'the right folder', 14.5, '$ok', 600, 'end'))
    s.write()


def copies():
    s = Scene('copies', 'projects', 'Project copies', 'Three copies. One holds work you would lose.', 'Before you delete an old folder, every commit and file in it is looked for elsewhere. A GitHub address is not taken as proof.',
              [('Line up the copies', 'Git, Unity, Godot and Unreal projects, on all drives.'), ('Compare the history', 'Commits never pushed, stashes, changed files, submodules, worktrees.'), ('Say which to keep', 'And exactly what exists nowhere else.')],
              'Three branches of commits run side by side; two orange commits exist only in the middle one, which is then protected.')
    lanes = [('D:\\Harbor', 'works here', '$a', 100), ('E:\\Old\\Harbor', 'two years old', '$warn', 222), ('F:\\Backup\\Harbor', 'a copy', '$b', 344)]
    for i, (name, what, col, y) in enumerate(lanes):
        s.add(glass(22, y - 46, 698, 92, 18), fold(40, y - 20, .62, col), t(92, y - 3, name, 16, '$text', 700, mono=True), t(92, y + 20, what, 14, '$soft'))
        s.add(p(f'M262 {y}H{690 if i != 1 else 500}', '$line', 4), s.draw(f'M262 {y}H{690 if i != 1 else 500}', 2 + i * 3, 20 + i * 3, col, 4, glow=False))
        n_ = 8 if i != 1 else 5
        for j in range(n_):
            s.add(s.show(c(276 + j * 56, y, 11, '$card', stroke=col, sw=4), 4 + i * 3 + j * 2, 97, 'pop'))
    s.add(s.draw('M500 222C530 222 530 244 552 244H640', 30, 40, '$warn', 4))
    for j, x in enumerate((570, 634)):
        s.add(s.show(s.a(c(x, 244, 13, 'none', stroke='$warn', sw=3), ('0', 'transform:none;opacity:1'), ('100', 'transform:scale(2.6);opacity:0'), dur=1.8, delay=-j * .7, gone=True) + c(x, 244, 13, '$warn') + t(x, 249, '!', 15, '$ink', 800, 'middle'), 40 + j * 5, 97, 'pop'))
    s.add(s.show(t(604, 208, 'only here', 15, '$warn', 700, 'middle'), 46, 97, 'fade'))
    s.add(s.a(r(262, 44, 3, 346, 2, '$a') + r(222, 44, 40, 346, 0, 'url(#sweep)'), ('0,30', 'transform:translateX(0);opacity:0'), ('32', 'opacity:1'), ('60', 'opacity:1'), ('63,100', 'transform:translateX(450px);opacity:0'), gone=True, ease='linear'))
    s.defs.append('<linearGradient id="sweep" x1="0" x2="1"><stop stop-color="$a" stop-opacity="0"/><stop offset="1" stop-color="$a" stop-opacity=".4"/></linearGradient>')
    s.add(s.show(r(22, 176, 698, 92, 18, 'none', '$warn', 2.5), 66, 97, 'fade'))
    shield = '<path d="M0-24l22 8v16c0 15-10 25-22 29-12-4-22-14-22-29v-16z" fill="$warn"/><path d="M-9 1l7 7 12-14" fill="none" stroke="$ink" stroke-width="4" stroke-linecap="round" stroke-linejoin="round"/>'
    s.add(s.show(glass(22, 416, 698, 88, 20, '$warn', '.10') + at(64, 460, shield) + t(104, 454, 'Keep E:\\Old\\Harbor for now', 19, '$text', 700) + t(104, 480, '2 commits and 1 stash in it exist nowhere else. The other two copies are proven.', 15, '$soft'), 68, 97, 'up'))
    s.write()


def paths():
    s = Scene('paths', 'projects', 'Path fixes', 'It moved. Everything still finds it.', 'After a move, settings, shortcuts, links and backups still name the old place. Here they are, each with its exact fix.',
              [('Find the old name', 'Recent lists, editor settings, shortcuts, links, scheduled tasks.'), ('Show now and after', 'Only exact mentions. Game 2 is never mistaken for Game.'), ('Reconnect', 'With undo. It also finds the backup that would hit the wrong drive tonight.')],
              'Wires from five programs lead to an old, empty spot; one by one they snap over to the new folder and light up.')
    old, new = (560, 118), (560, 366)
    s.add(r(old[0] - 78, old[1] - 60, 156, 120, 20, 'none', '$bad', 2, extra='stroke-dasharray="6 8" stroke-opacity=".8"'), t(old[0], old[1] + 2, 'D:\\Harbor', 16, '$bad', 600, 'middle', True), t(old[0], old[1] + 26, 'moved away', 14, '$soft', 400, 'middle'))
    s.add(s.a(c(*new, 92, '$ok', '.14'), ('0,100', 'transform:none'), ('50', 'transform:scale(1.15)'), dur=3), glass(new[0] - 90, new[1] - 66, 180, 132, 22, '$ok', '.10'), fold(new[0] - 34, new[1] - 48, 1.12, '$a'), t(new[0], new[1] + 32, 'E:\\Work\\Harbor', 15.5, '$text', 700, 'middle', True), t(new[0], new[1] + 53, 'here now', 13.5, '$ok', 600, 'middle'))
    apps_ = [('VS Code', 'recent folders'), ('Unity Hub', 'project list'), ('Desktop shortcut', 'Harbor.lnk'), ('Link', 'C:\\dev\\harbor'), ('Nightly backup', 'would write to D: tonight')]
    for i, (name, what) in enumerate(apps_):
        y = 14 + i * 100
        q = 44 + i * 9
        bad, good = f'M262 {y + 40}C380 {y + 40} 380 {old[1]} {old[0] - 78} {old[1]}', f'M262 {y + 40}C380 {y + 40} 360 {new[1]} {new[0] - 90} {new[1]}'
        s.add(s.a(p(bad, '$bad', 2.5, extra='stroke-dasharray="3 9"'), ('0', 'opacity:0'), (f'{4 + i * 3},{q}', 'opacity:.9'), (f'{q + 2},100', 'opacity:0'), gone=True))
        s.add(s.show(p(good, '$ok', 3, extra='stroke-opacity=".5"') + s.flow(good, '$ok', 1.4 + i * .15, 14, 3, False), q + 1, 97, 'fade', 2))
        s.add(glass(22, y, 240, 80, 16), t(74, y + 36, name, 17, '$text', 700), t(74, y + 59, what, 14, '$soft'))
        s.add(s.swap(cross(48, y + 40, 12) if i < 4 else alert(48, y + 40, 12), check(48, y + 40, 12), q))
        s.add(s.a(r(22, y, 240, 80, 16, 'none', '$ok', 2.5), (f'0,{q}', 'opacity:0'), (f'{q + 1.5}', 'opacity:1'), (f'{q + 12},100', 'opacity:0'), gone=True))
    s.add(s.show(pill(560, 464, 'All 5 found it again. Undo is ready.', '$ok', 16, anchor='middle'), 86, 97, 'up'))
    s.write()


def access():
    s = Scene('access', 'projects', 'Access problems', 'Why can\'t I save this?', 'One sentence that names what is in the way, and the gentlest way out. No program is ended by force, no permission is touched for nothing.',
              [('Paste the path', 'A file that will not save, open, rename or move.'), ('Look at every layer', 'Open in a program, permission, full drive, BitLocker, broken link, cloud.'), ('Take the smallest step', 'Often just: save it there and close it.')],
              'A file floats behind five glass layers; a light passes through each and stops at the one that holds the file.')
    layers = [('Drive', 'there, 212 GB free', '$ok'), ('BitLocker', 'unlocked', '$ok'), ('Permission', 'you may write', '$ok'), ('In use', 'Blender has it open', '$bad'), ('File', 'dock.blend', '$a')]
    for i, (name, what, col) in enumerate(layers):
        x, y = 60 + i * 124, 34 + i * 18
        q = 14 + i * 8
        sk = f'<g transform="translate({x} {y}) skewY(-14)">'
        s.add(sk + f'<rect width="104" height="226" rx="16" fill="$card" fill-opacity=".9" stroke="$line" stroke-width="1.500"/><rect width="104" height="226" rx="16" fill="{col}" fill-opacity=".10"/>' + s.a(f'<rect width="104" height="226" rx="16" fill="{col}" fill-opacity=".22" stroke="{col}" stroke-width="2.500"/>', (f'0,{q}', 'opacity:0'), (f'{q + 2},97', 'opacity:1'), ('100', 'opacity:0')) + '</g>')
        s.add(s.show((check(x + 52, y + 50, 14) if col == '$ok' else cross(x + 52, y + 50, 14) if col == '$bad' else ficon(x + 28, y + 80, 'blend', 1.15)), q + 1, 97, 'pop'))
        s.add(t(x + 52, y + 246, name, 15, '$text', 700, 'middle'))
    s.add(s.a(p('M20 176L484 176', '$a', 5) + p('M20 176L484 176', '$a', 16, extra='stroke-opacity=".22"'), ('0,8', 'opacity:0;transform:scaleX(0)'), ('10', 'opacity:1;transform:scaleX(.02)'), ('40,58', 'opacity:1;transform:scaleX(1)'), ('62,100', 'opacity:0;transform:scaleX(1)'), origin='left', gone=True, ease='linear'))
    s.add(s.a(c(484, 176, 26, '$bad', '.5'), ('0,39', 'opacity:0;transform:scale(.2)'), ('41', 'opacity:1;transform:none'), ('48,100', 'opacity:0;transform:scale(3)'), gone=True))
    s.add(s.show(glass(22, 392, 698, 112, 20, '$bad', '.07') + cross(56, 426, 13) + t(82, 432, 'Blender has this file open.', 20, '$text', 700), 44, 97, 'up'))
    s.add(s.show(t(82, 464, 'Next step:  save it in Blender, then close it there.', 17, '$ok', 600), 62, 97, 'fade'), s.show(t(82, 488, 'Not needed:  changing permissions, ending programs, restarting', 14.5, '$faint'), 70, 97, 'fade'))
    s.write()


def verified():
    s = Scene('verified', 'projects', 'Copies that survive a pulled cable', 'Unplugged halfway? It goes on.', 'Copies to another drive are read back file by file. If the cable comes out, it waits, and continues only with the same two drives.',
              [('Copy', 'Every finished file is noted in a journal.'), ('Interrupted', 'Cable, crash or power cut: nothing half-done is taken for complete.'), ('Continue and prove', 'It goes on where it stopped, then compares every file.')],
              'Files travel along a cable; the plug is pulled, everything waits, the plug returns and the copy finishes with a check.')
    s.add(at(150, 210, ssd('Harbor', 'E:', '$a', 180, 130, 26)), s.a(at(590, 210, ssd('USB drive', '', '$b', 180, 130, 26)), ('0,36', 'transform:none'), ('42,56', 'transform:translate(34px,10px)'), ('60,100', 'transform:none')))
    cable = 'M262 214C330 214 330 300 400 300S440 214 478 214'
    s.add(s.a(p(cable, '$line', 9) + p(cable, '$faint', 5), ('0,36', 'opacity:1'), ('39,57', 'opacity:.25'), ('60,100', 'opacity:1')))
    s.add(s.flow(cable, '$a', 1.1, 12, 4, False, vis=(3, 35)), s.flow(cable, '$ok', 1.1, 12, 4, False, vis=(62, 84)))
    for i in range(7):
        q = 3 + i * 5 if i < 5 else 62 + (i - 5) * 6
        s.add(s.move(ficon(-19, -24, ['blend', 'png', 'cs', 'json', 'mp3', 'blend', 'png'][i], .7), (q, 230, 196), (q + 3, 330, 270), (q + 6, 430, 270), (q + 9, 530, 180), vis=(q, q + 9), ease='linear'))
    s.add(s.show(s.a(''.join(p(f'M{n(402 + 20 * math.cos(a))} {n(292 + 20 * math.sin(a))}L{n(402 + 36 * math.cos(a))} {n(292 + 36 * math.sin(a))}', '$warn', 4) for a in [k * .785 for k in range(8)]), ('0,100', 'transform:none'), ('50', 'transform:scale(1.25)'), dur=.8) + c(402, 292, 13, '$warn'), 37, 50, 'pop', 1.5, gone=True))
    s.add(s.show(pill(371, 26, 'Unplugged. It waits for exactly this drive.', '$warn', 17, anchor='middle'), 40, 58, 'down', gone=True), s.show(pill(371, 26, 'Same drive again. Going on at file 1,871.', '$ok', 17, anchor='middle'), 61, 82, 'down', gone=True))
    s.add(glass(22, 366, 698, 138, 20), t(46, 404, 'Harbor to USB drive', 18, '$text', 700), s.count(696, 404, ['4%', '19%', '35%', '48%', '62%'], 4, 35, 20, '$a', 700, 'end', 62))
    s.add(s.count(696, 404, ['', '71%', '84%', '93%', '100%'], 63, 82, 20, '$ok', 700, 'end'))
    s.add(r(46, 422, 650, 14, 7, '$sunk'), s.a(r(46, 422, 650, 14, 7, 'url(#g)'), ('0,3', 'transform:scaleX(0)'), ('35,62', 'transform:scaleX(.62)'), ('82,97', 'transform:scaleX(1)'), ('100', 'transform:scaleX(0)'), origin='left'))
    s.add(s.show(t(46, 470, 'Copying 3,017 files, 4 minutes left', 15.5, '$soft'), 3, 36, 'fade', gone=True), s.show(t(46, 470, 'Waiting. 1,870 files are complete and noted.', 15.5, '$warn', 600), 40, 60, 'fade', gone=True), s.show(t(46, 470, 'Copying, then reading everything back', 15.5, '$soft'), 62, 82, 'fade', gone=True), s.show(check(58, 465, 12) + t(80, 471, 'All 3,017 files read back and equal. The originals are still there.', 16, '$text', 600), 84, 97, 'fade'))
    s.write()


def drivecare():
    s = Scene('drivecare', 'projects', 'Drive care', 'Your drives, before they fail.', 'Health, real speed, which USB socket is the fast one, and an eject that knows who is still using the drive.',
              [('Listen', 'What Windows logged against each disk. A drive with errors is left in peace.'), ('Measure', 'Speed from files already there, never by writing. Sockets get names.'), ('Eject for certain', 'It says who holds the drive, and never pulls it from under them.')],
              'A heartbeat line runs over a drive, a speed gauge swings up, and an eject waits for a program to close.')
    beat = 'M0 60h60l12-14 14 28 16-62 18 88 14-46 12 6h70l12-14 14 28 16-62 18 88 14-46 12 6h70'
    s.defs.append('<clipPath id="hb"><rect x="22" y="14" width="340" height="250" rx="20"/></clipPath>')
    s.add(glass(22, 14, 340, 250, 20), t(44, 48, 'Games SSD', 18, '$text', 700), pill(344, 28, 'healthy', '$ok', 14, anchor='end', dot=True), '<g clip-path="url(#hb)">' + at(0, 70, s.a(p(beat, '$ok', 3.5) + p(beat, '$ok', 11, extra='stroke-opacity=".18"') + at(338, 0, p(beat, '$ok', 3.5)), ('0', 'transform:translateX(0)'), ('100', 'transform:translateX(-168px)'), dur=2.4, ease='linear')) + '</g>')
    for i, (a_, b_) in enumerate([('Temperature', '41 C'), ('Wear', '3%'), ('Errors, last day', 'none')]):
        s.add(t(44, 196 + i * 25, a_, 15, '$soft'), t(340, 196 + i * 25, b_, 15, '$text', 600, 'end'))
    cx, cy, rad = 548, 176, 112
    def arc(a0, a1, col, sw):
        b0, b1 = math.radians(a0), math.radians(a1)
        return p(f'M{n(cx + rad * math.cos(b0))} {n(cy + rad * math.sin(b0))}A{rad} {rad} 0 {1 if a1 - a0 > 180 else 0} 1 {n(cx + rad * math.cos(b1))} {n(cy + rad * math.sin(b1))}', col, sw)
    s.add(glass(380, 14, 340, 250, 20), arc(180, 360, '$sunk', 20), s.a(arc(180, 330, 'url(#g)', 20).replace('/>', ' pathLength="100" stroke-dasharray="100 300"/>'), ('0,34', 'stroke-dashoffset:100;opacity:0'), ('35', 'opacity:1'), ('50,97', 'stroke-dashoffset:0;opacity:1'), ('100', 'opacity:0')))
    s.add(s.a(p(f'M{cx} {cy}L{cx - 84} {cy}', '$text', 5), ('0,34', 'transform:rotate(0deg)'), ('50,97', 'transform:rotate(150deg)'), ('100', 'transform:rotate(0deg)'), origin='100% 50%', rest='transform:rotate(150deg)'), c(cx, cy, 11, '$text'))
    s.add(s.count(cx, 226, ['0', '980', '2,140', '3,260'], 34, 50, 28, '$text', 700, 'middle'), t(cx, 249, 'MB per second, really', 14, '$soft', 400, 'middle'))
    s.add(t(22, 300, 'USB sockets', 16, '$text', 700))
    for i, (name, sp, good) in enumerate([('Front left', '480 Mbit/s', 0), ('Front right', '5 Gbit/s', 1), ('Back, blue', '10 Gbit/s', 2)]):
        x = 22 + i * 237
        s.add(glass(x, 314, 224, 74, 16), r(x + 16, 337, 46, 28, 6, 'none', '$soft', 2.5) + r(x + 24, 344, 30, 9, 2, ['$bad', '$warn', '$ok'][good]), t(x + 76, 346, name, 16, '$text', 600), t(x + 76, 368, sp, 14, ['$bad', '$warn', '$ok'][good], 600))
    s.add(s.a(r(496, 314, 224, 74, 16, 'none', '$ok', 2.5), ('0,54', 'opacity:0'), ('57,97', 'opacity:1'), ('100', 'opacity:0')))
    s.add(glass(22, 412, 698, 92, 20), s.show(alert(58, 458, 14) + t(86, 453, 'Not yet: Blender still has 1 file open on this drive', 17, '$text', 700) + t(86, 477, 'Close it there. Nothing is cut off.', 14.5, '$soft'), 66, 82, 'fade', gone=True), s.show(t(46, 464, 'Eject waits until nobody uses the drive.', 16.5, '$soft'), 3, 63, 'fade', gone=True), s.show(check(58, 458, 14) + t(86, 464, 'Safe to unplug now', 18, '$text', 700), 85, 97, 'fade'), s.press(button(566, 438, 130, 'Eject', False), 65, 84))
    s.write()


def repairs():
    s = Scene('repairs', 'projects', 'Repairs', 'See it. Approve it. Take it back.', 'The one place where changes happen. An assistant can suggest, but only you can press the button.',
              [('Every step, before', 'What is there now, what will be there after, and whether it can be undone.'), ('Checked as it runs', 'Each step looks again first. Something changed meanwhile? It stops.'), ('Undo', 'Step by step, back to how it was. A journal survives a power cut.')],
              'Three steps are approved with one click and light up one after another; then Undo rolls them back in reverse.')
    s.add(win(22, 12, 698, 492, 'Repairs'))
    steps = [('VS Code settings', 'D:\\Harbor', 'E:\\Harbor'), ('Unity recent list', 'D:\\Harbor', 'E:\\Harbor'), ('Nightly backup', 'writes to D:', 'waits for the right drive')]
    s.add(p('M66 118V352', '$line', 4), s.a(p('M66 118V352', '$ok', 4), ('0,34', 'transform:scaleY(0)'), ('58,70', 'transform:scaleY(1)'), ('90,100', 'transform:scaleY(0)'), origin='top', gone=True))
    for i, (name, now, then) in enumerate(steps):
        y = 74 + i * 116
        d0, u0 = 36 + i * 8, 86 - i * 6
        s.add(r(100, y, 598, 98, 16, '$card2'), t(122, y + 32, name, 17.5, '$text', 700))
        s.add(r(122, y + 48, 236, 36, 9, '$bad', op='.13'), t(136, y + 72, now, 15, '$bad', 600, mono=len(now) < 12), p(f'M370 {y + 66}h26m-7-6l7 6-7 6', '$soft', 2.5), r(410, y + 48, 270, 36, 9, '$ok', op='.13'), t(424, y + 72, then, 15, '$ok', 600, mono=len(then) < 12))
        s.add(c(66, y + 49, 17, '$card', stroke='$line', sw=3), t(66, y + 55, str(i + 1), 16, '$soft', 700, 'middle'))
        s.add(s.a(check(66, y + 49, 17) + pill(684, y + 14, 'checked', '$ok', 13, anchor='end'), (f'0,{d0}', 'opacity:0'), (f'{d0 + 1.5},{u0}', 'opacity:1'), (f'{u0 + 1.5},100', 'opacity:0'), gone=True))
        s.add(s.a(r(100, y, 598, 98, 16, 'none', '$ok', 2.5), (f'0,{d0 - 3}', 'opacity:0'), (f'{d0}', 'opacity:1'), (f'{d0 + 8},100', 'opacity:0'), gone=True))
        s.add(s.show(pill(684, y + 14, 'as before', '$a', 13, anchor='end'), u0 + 2, 97, 'fade'))
    s.add(s.press(button(100, 438, 176, 'Approve and run', h=46), 33), s.press(button(290, 438, 110, 'Undo', False, 46), 71))
    s.add(s.show(check(432, 461, 12) + t(454, 467, 'Done, all three read back', 16, '$text', 600), 56, 70, 'fade', gone=True), s.show(t(424, 467, 'Everything is as it was.', 16, '$text', 600), 90, 97, 'fade'))
    s.add(s.cursor((0, 620, 480), (20, 620, 480), (31, 200, 460), (40, 210, 470), (62, 420, 480), (69, 340, 462), (80, 350, 470), (100, 620, 480), clicks=(33, 71)))
    s.write()


def evidence():
    s = Scene('evidence', 'projects', 'Evidence, tools and builds', 'Changed one file? Run one test.', 'It knows what each result depends on. So nothing is run twice for no reason, and nothing out of date is trusted.',
              [('Remember results', 'Each test, build and check with the files it depends on.'), ('One file changes', 'Only what depends on it goes out of date. The rest still holds.'), ('Ready to release?', 'What is missing before you may call it done, exports included.')],
              'A web of files and tests: one file pulses, the change spreads along its lines, and just one of four tests turns amber.')
    files = [('README.md', 'md', 50), ('Crane.cs', 'cs', 150), ('Collider.cs', 'cs', 250), ('Water.cs', 'cs', 350)]
    tests = [('Camera', 60), ('Collision', 165), ('Physics', 270), ('Sound', 375)]
    links = [(1, 0), (1, 1), (2, 1), (3, 2), (3, 3), (1, 3)]
    for f, q in links:
        s.add(p(f'M238 {files[f][2]}C370 {files[f][2]} 370 {tests[q][1]} 480 {tests[q][1]}', '$soft', 2, extra='stroke-opacity=".55"'))
    hot = 'M238 250C370 250 370 165 480 165'
    s.add(s.flow(hot, '$warn', 1.1, 18, 4, False, vis=(40, 66)), s.flow(hot, '$ok', 1.3, 18, 4, False, vis=(72, 97)))
    for i, (name, k, y) in enumerate(files):
        s.add(glass(22, y - 34, 216, 68, 16), ficon(38, y - 23, k, .94), t(88, y + 6, name, 16.5, '$text', 600))
        if i in (0, 2):
            q = 10 if i == 0 else 36
            s.add(s.a(r(22, y - 34, 216, 68, 16, 'none', '$warn', 3), (f'0,{q}', 'opacity:0;transform:scale(1.15)'), (f'{q + 2},{q + 26}', 'opacity:1;transform:none'), (f'{q + 30},100', 'opacity:0'), gone=True), s.show(pill(232, y - 50, 'edited', '$warn', 14, True, anchor='end'), q, q + 26, 'pop', gone=True))
    for i, (name, y) in enumerate(tests):
        s.add(glass(480, y - 40, 240, 80, 16), t(540, y - 3, name + ' test', 17, '$text', 700))
        good = check(510, y, 14) + t(540, y + 20, 'still holds', 14.5, '$ok', 600)
        if i == 1:
            s.add(s.a(good, ('0,46', 'opacity:1'), ('48,70', 'opacity:0'), ('72,100', 'opacity:1')))
            s.add(s.show(alert(510, y, 14) + t(540, y + 20, 'out of date', 14.5, '$warn', 600), 47, 58, 'fade', 2, gone=True), s.show(s.a(p(f'M510 {y - 13}a13 13 0 1 1 -13 13', '$a', 4), ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), dur=.9, ease='linear') + t(540, y + 20, 'running, 9 seconds', 14.5, '$a', 600), 59, 69, 'fade', 2, gone=True))
            s.add(s.a(r(480, y - 40, 240, 80, 16, 'none', '$warn', 3), ('0,46', 'opacity:0'), ('48,68', 'opacity:1'), ('71,100', 'opacity:0'), gone=True))
        else:
            s.add(good)
    s.add(s.show(pill(360, 22, 'README edited: nothing to run', '$ok', 14, anchor='middle'), 14, 34, 'fade', gone=True))
    s.add(glass(22, 432, 698, 72, 20), t(46, 474, 'Release', 17, '$text', 700))
    for i, name in enumerate(['Tests', 'Export', 'Disk space', 'Way back']):
        s.add(s.show(check(150 + i * 142, 468, 11) + t(168 + i * 142, 474, name, 16, '$text', 600), 74 + i * 5, 97, 'pop'), s.a(c(150 + i * 142, 468, 10, 'none', stroke='$line', sw=3), ('0,100', 'opacity:1')))
    s.write()


def ask():
    s = Scene('ask', 'ai', 'MCP server for AI assistants', 'Your assistant finally knows your PC.', 'A small server with 36 tools for Claude, Codex, Cursor, VS Code and others. It looks things up, makes no network connection and changes nothing.',
              [('You ask', 'In your own words, in the assistant you already use.'), ('It looks', 'Files, projects, drives, memory, duplicates: answers with facts.'), ('It proposes, you decide', 'A plan waits in the app. There is no tool to approve it.')],
              'A chat question travels as light into a glowing tool core, tools light up around it, and a proposal lands in the app for approval.')
    s.add(win(22, 12, 330, 492, 'Your assistant', False))
    s.add(s.show(r(82, 74, 250, 70, 18, 'url(#g)') + t(100, 103, 'Where is Harbor now, and', 15.5, '$ink', 600) + t(100, 125, 'can the old copy go?', 15.5, '$ink', 600), 2, 97, 'up'))
    s.add(s.show(''.join(s.a(c(54 + i * 17, 180, 5, '$soft'), ('0,60,100', 'transform:none'), ('30', 'transform:translateY(-8px)'), dur=1.1, delay=-1 + i * .18) for i in range(3)), 10, 42, 'fade', gone=True))
    ans = r(40, 164, 292, 196, 18, '$card2') + t(58, 194, 'E:\\Work\\Harbor', 16, '$a', 700, mono=True) + t(58, 217, 'on "Games SSD", which was D:', 14.5, '$soft') + t(58, 250, 'The old copy: not yet.', 16, '$text', 700) + t(58, 273, '2 commits exist only there.', 14.5, '$warn', 600) + t(58, 306, 'I can plan it: save them first,', 14.5, '$soft') + t(58, 326, 'then recycle the folder.', 14.5, '$soft')
    s.add(s.show(ans, 44, 97, 'up'))
    s.add(s.show(r(82, 376, 250, 42, 16, 'url(#g)') + t(100, 403, 'Yes, make the plan', 15.5, '$ink', 600), 62, 97, 'up'), r(40, 446, 294, 40, 14, '$sunk', '$line'), t(58, 471, 'Ask anything ...', 14.5, '$faint'))
    cx, cy = 546, 190
    s.add(s.flow(f'M352 110C420 110 430 {cy} {cx - 46} {cy}', '$a', 1.2, 16, 4, vis=(6, 40)), s.flow(f'M{cx - 46} {cy + 6}C430 {cy + 6} 420 260 352 260', '$b', 1.2, 16, 4, vis=(38, 60)))
    tools = ['search', 'projects', 'drives', 'copies', 'memory', 'space', 'paths', 'access', 'versions', 'streams']
    for i, name in enumerate(tools):
        a_ = math.radians(i * 36 - 90)
        x, y = cx + 142 * math.cos(a_), cy + 138 * math.sin(a_)
        hit = {1: 14, 2: 20, 3: 26, 0: 32}.get(i)
        s.add(p(f'M{n(cx + 48 * math.cos(a_))} {n(cy + 48 * math.sin(a_))}L{n(x)} {n(y)}', '$line', 2))
        w = width(name, 14.5, 600) + 26
        s.add(r(x - w / 2, y - 16, w, 32, 16, '$card', '$line') + t(x, y + 5, name, 14.5, '$soft', 600, 'middle'))
        if hit:
            s.add(s.a(p(f'M{n(cx + 48 * math.cos(a_))} {n(cy + 48 * math.sin(a_))}L{n(x - (x - cx) * .1)} {n(y - (y - cy) * .1)}', '$a', 4) + r(x - w / 2, y - 16, w, 32, 16, 'url(#g)') + t(x, y + 5, name, 14.5, '$ink', 700, 'middle'), (f'0,{hit}', 'opacity:0'), (f'{hit + 1},{hit + 9}', 'opacity:1'), (f'{hit + 13},100', 'opacity:0'), gone=True))
    for i in range(2):
        s.add(s.a(c(cx, cy, 48, 'none', stroke='$a', sw=2.5), ('0', 'opacity:.9;transform:none'), ('100', 'opacity:0;transform:scale(2.5)'), dur=3, delay=-i * 1.5, ease='ease-out', gone=True))
    s.add(c(cx, cy, 60, '$a', '.16'), c(cx, cy, 46, 'url(#g)'), t(cx, cy - 1, '36', 27, '$ink', 800, 'middle'), t(cx, cy + 18, 'tools', 14, '$ink', 600, 'middle'))
    s.add(s.flow('M332 398C360 398 356 440 376 440', '$a', 1, 24, 4, vis=(66, 80)))
    s.add(s.show(glass(376, 380, 344, 124, 20) + t(398, 411, 'Winhance-FS', 14, '$soft', 600) + t(398, 436, 'A plan with 2 steps waits for you', 16.5, '$text', 700) + button(398, 452, 120, 'Approve', h=38) + button(528, 452, 100, 'Not now', False, 38) + t(642, 476, 'only you', 14, '$a', 600), 70, 97, 'up'))
    s.write()


def assistants():
    s = Scene('assistants', 'ai', 'Assistants', 'Connect them all. One press each.', 'Winhance-FS writes only its own entry into the assistant\'s settings, keeps a copy, and repairs a connection that broke.',
              [('See who is connected', 'Claude, Codex, Cursor, Windsurf, VS Code, LM Studio, Kilo Code.'), ('Repair', 'Server moved, older version, another drive letter: named and fixed.'), ('Undo', 'The settings are put back exactly. Other entries are never shown.')],
              'Eight assistants around a glowing hub; one line is broken and red, a click repairs it and light flows through all of them.')
    cx, cy = 371, 226
    who = [('Claude Desktop', '$a'), ('Claude Code', '$a'), ('Codex', '$ok'), ('Cursor', '#60a5fa'), ('Windsurf', '$ok'), ('VS Code', '#38bdf8'), ('LM Studio', '#a78bfa'), ('Kilo Code', '$warn')]
    for i, (name, col) in enumerate(who):
        a_ = math.radians(i * 45 - 90)
        x, y = cx + 270 * math.cos(a_), cy + 176 * math.sin(a_)
        d = f'M{n(cx + 56 * math.cos(a_))} {n(cy + 56 * math.sin(a_))}L{n(x)} {n(y)}'
        if i == 3:
            s.add(s.a(p(d, '$bad', 3, extra='stroke-dasharray="4 9"'), ('0,54', 'opacity:1'), ('57,97', 'opacity:0'), ('100', 'opacity:1'), gone=True), s.show(p(d, '$line', 3) + s.flow(d, '$ok', 1.2, 22, 4, False), 57, 97, 'fade', 2))
        else:
            s.add(s.flow(d, col, 1.8 + i * .17, 20, 3))
        w = width(name, 16, 700) + 70
        s.add(at(x, y, glass(-w / 2, -25, w, 50, 16) + r(-w / 2 + 11, -15, 30, 30, 9, col) + t(-w / 2 + 26, 6.500, name[0], 17, '$ink', 800, 'middle') + t(-w / 2 + 52, 5.500, name, 16, '$text', 700)))
        if i == 3:
            s.add(s.a(at(x, y, r(-w / 2, -25, w, 50, 16, 'none', '$bad', 3)), ('0,54', 'opacity:1'), ('57,97', 'opacity:0'), ('100', 'opacity:1'), gone=True), s.show(at(x, y, r(-w / 2, -25, w, 50, 16, 'none', '$ok', 3)), 57, 97, 'fade', 2))
    for i in range(3):
        s.add(s.a(c(cx, cy, 54, 'none', stroke='$a', sw=2), ('0', 'opacity:.8;transform:none'), ('100', 'opacity:0;transform:scale(3.4)'), dur=5, delay=-i * 1.66, ease='ease-out', gone=True))
    s.add(c(cx, cy, 68, '$a', '.16'), c(cx, cy, 54, 'url(#g)'), t(cx, cy + 11, 'FS', 33, '$ink', 800, 'middle'))
    s.add(glass(22, 440, 698, 64, 18), s.show(cross(54, 472, 12) + t(76, 478, 'Cursor: the server was moved to another folder', 16.5, '$text', 600), 34, 55, 'fade', gone=True), s.show(check(54, 472, 12) + t(76, 478, 'Repaired. Only the Winhance-FS entry changed.', 16.5, '$text', 600), 58, 97, 'fade'), s.show(t(46, 478, '7 of 8 are connected', 16.5, '$soft'), 2, 32, 'fade', gone=True), s.press(button(584, 452, 120, 'Repair'), 52))
    s.add(s.cursor((0, 500, 380), (34, 500, 380), (50, 640, 470), (60, 646, 480), (80, 560, 400), clicks=(52,), vis=(33, 72)))
    s.write()


def agents():
    s = Scene('agents', 'ai', 'Agents', 'All your coding agents. One radar.', 'For projects run with HermesProof: who works on what, who holds which files, and who has gone silent.',
              [('Everyone at a glance', 'All pinned projects at once, with tasks and file locks.'), ('Trouble comes first', 'Silent while holding files, expired locks, waiting for work done long ago.'), ('A message is ready', 'Copy it and send it. Winhance-FS only reads, it never takes over.')],
              'A radar sweeps over agents; one blinks red and silent, and a message for it unfolds.')
    cx, cy, rad = 232, 236, 212
    for q in (1, .7, .4):
        s.add(c(cx, cy, rad * q, '$a', '.045', '$a', 1.5).replace('stroke-width', 'stroke-opacity=".4" stroke-width'))
    s.add(p(f'M{cx - rad} {cy}h{2 * rad}M{cx} {cy - rad}v{2 * rad}', '$a', 1, extra='stroke-opacity=".28"'))
    s.add(s.a(f'<path d="M{cx} {cy}L{cx + rad} {cy}A{rad} {rad} 0 0 0 {n(cx + rad * math.cos(-1.05))} {n(cy + rad * math.sin(-1.05))}z" fill="$a" fill-opacity=".22"/><path d="M{cx} {cy}h{rad}" stroke="$a" stroke-width="3"/>', ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), origin='0% 100%', dur=4, ease='linear', gone=True))
    who = [('Claude', 'crane collision', -70, 138, '$ok'), ('Codex', 'paints the quay', 28, 150, '$ok'), ('Kilo', 'water sounds', 118, 118, '$bad'), ('Claude 2', 'release notes', 200, 158, '$ok'), ('Gemini', 'camera tests', 258, 92, '$ok')]
    for i, (name, task, ang, d, col) in enumerate(who):
        x, y = cx + d * math.cos(math.radians(ang)), cy + d * math.sin(math.radians(ang))
        dot = s.a(c(x, y, 9, 'none', stroke=col, sw=2.5), ('0', 'opacity:1;transform:none'), ('100', 'opacity:0;transform:scale(3.4)'), dur=1.5 if col == '$bad' else 2.8, delay=-i * .4, gone=True)
        if col == '$bad':
            s.add(s.swap(c(x, y, 9, '$ok'), c(x, y, 11, '$bad') + dot, 34))
        else:
            s.add(dot, c(x, y, 9, col))
        w = width(name, 15, 700) + 22
        s.add(r(x - w / 2, y + 15, w, 27, 9, '$card', '$line'), t(x, y + 34, name, 15, '$text', 700, 'middle'))
    for i, (name, task, ang, d, col) in enumerate(who):
        y = 24 + i * 54
        s.add(glass(470, y, 250, 46, 13), c(490, y + 23, 6, '$ok'), t(506, y + 28, name, 15.5, '$text', 700), t(706, y + 28, task, 14, '$soft', 400, 'end'))
        if i == 2:
            s.add(s.show(r(470, y, 250, 46, 13, '$card') + r(470, y, 250, 46, 13, '$bad', op='.17', extra='stroke="$bad" stroke-width="2"') + c(490, y + 23, 6, '$bad') + t(506, y + 28, name, 15.5, '$text', 700) + t(706, y + 28, 'silent for 42 min', 14, '$bad', 600, 'end'), 34, 97, 'fade', 2))
    s.add(s.show(glass(470, 306, 250, 200, 18) + t(488, 336, 'Ready to copy', 14, '$soft', 600) + t(488, 366, '"Kilo, you still hold', 15.5, '$text') + t(488, 388, 'Assets/Audio. Are you', 15.5, '$text') + t(488, 410, 'going on, or may Codex', 15.5, '$text') + t(488, 432, 'have it?"', 15.5, '$text') + s.press(button(488, 450, 214, 'Copy the message'), 84), 64, 97, 'up'))
    s.add(s.show(pill(232, 474, 'holds a folder others need', '$bad', 15, anchor='middle'), 42, 97, 'pop'))
    s.write()


def engine():
    s = Scene('engine', 'find', '', 'How it works inside', '', [], 'Drives feed the Rust engine, the engine feeds the app and the MCP server, proposals wait for your approval, and only then a change runs back to the drives, with a journal.', 12)
    w, h = 1280, 640
    s.add(t(64, 82, 'Under the hood', 40, '$text', 700, spacing=-1), t(64, 114, 'Reading is fast and constant. Writing goes only one way: through you.', 18, '$soft'))
    s.add(at(170, 300, ssd('NTFS', 'C:', '$card2', 170, 120, 24)), at(170, 480, ssd('USB, exFAT', 'E:', '$card2', 170, 120, 24)))
    s.add(s.flow('M284 300C340 300 350 360 412 360', '$a', 1.1, 14, 4), s.flow('M284 480C340 480 350 420 412 420', '$b', 1.4, 14, 4, delay=.6))
    s.add(t(300, 272, 'file table,', 14.5, '$soft'), t(300, 290, 'change journal', 14.5, '$soft'))
    s.add(s.a(c(500, 390, 122, '$a', '.12'), ('0,100', 'transform:none'), ('50', 'transform:scale(1.16)'), dur=3, ease='ease-in-out'))
    gear = lambda x, y, rad, k, col: ''.join(f'<rect x="{x - rad * .13:.1f}" y="{y - rad * 1.18:.1f}" width="{rad * .26:.1f}" height="{rad * .4:.1f}" rx="3" fill="{col}" transform="rotate({i * 360 / k:.1f} {x} {y})"/>' for i in range(k)) + c(x, y, rad, 'none', stroke=col, sw=rad * .16)
    s.add(s.a(gear(500, 390, 92, 18, '$a'), ('0', 'transform:rotate(0deg)'), ('100', 'transform:rotate(360deg)'), dur=18, ease='linear'), c(500, 390, 70, '$card', stroke='$line', sw=1.5), t(500, 386, 'Rust', 25, '$a', 800, 'middle'), t(500, 410, 'engine', 17, '$soft', 600, 'middle'))
    s.add(t(500, 536, '6 million files in about 6 s', 15.5, '$text', 600, 'middle'), t(500, 558, 'names, contents, history', 14.5, '$soft', 400, 'middle'))
    s.add(s.flow('M598 350C650 350 650 250 704 250', '$a', 1.2, 14, 4), s.flow('M598 430C650 430 650 500 704 500', '$b', 1.3, 14, 4))
    def card(x, y, head, sub, col, bw=236, bh=108):
        return glass(x, y, bw, bh, 18) + r(x + 18, y + 20, 34, 34, 10, col) + t(x + 64, y + 43, head, 18, '$text', 700) + ''.join(t(x + 20, y + 78 + 19 * i, q, 14.5, '$soft') for i, q in enumerate(wrap(sub, 14.5, bw - 36)))
    s.add(card(704, 192, 'The app', '.NET 9, everything on screen', '$a'), card(704, 446, 'MCP server', 'One exe, no network, for AI', '#fb7a4b'))
    s.add(s.flow('M822 446C822 420 822 420 822 412', '#fb7a4b', 1, 30, 3), glass(724, 344, 196, 66, 16, '$warn', '.10'), t(822, 373, 'Proposal', 16.5, '$warn', 700, 'middle'), t(822, 394, 'nothing has changed yet', 14, '$soft', 400, 'middle'))
    s.add(s.flow('M920 377H1000', '$warn', 1, 30, 4), s.flow('M940 246C980 246 980 330 1010 340', '$a', 1.2, 20, 3))
    s.add(s.a(c(1086, 376, 92, '$ok', '.14'), ('0,100', 'transform:none'), ('50', 'transform:scale(1.14)'), dur=2.4, ease='ease-in-out'), c(1086, 376, 78, '$card', stroke='$ok', sw=3), p('M1052 362l22 22 44-48', '$ok', 9), t(1086, 424, 'You', 21, '$text', 800, 'middle'), t(1086, 492, 'the only one who can approve', 14.5, '$soft', 400, 'middle'))
    s.add(s.flow('M1086 298C1086 150 900 150 700 150S260 150 176 216', '$ok', 2.6, 10, 4), r(536, 134, 250, 32, 16, '$card', '$ok'), t(661, 155, 'checked, run, read back, undo', 14.5, '$ok', 600, 'middle'))
    s.write(w=w, h=h, frame=False)


def install():
    s = Scene('install', 'windows', '', 'Ready in a minute', '', [], 'Three cards: download the setup, run it, build the index. Each lights up in turn.', 12)
    w, h = 1280, 420
    s.add(t(64, 80, 'Ready in three steps', 40, '$text', 700, spacing=-1))
    for i, (head, a_, b_) in enumerate([('Download', 'Winhance-FS-Setup.exe', 'one file, .NET included'), ('Run it', 'Windows 10 or 11, 64-bit', 'asks for administrator rights'), ('Build the index', 'File Manager, Search', 'then every file is a few letters away')]):
        x = 64 + i * 392
        q = 4 + i * 31
        s.add(glass(x, 116, 368, 250, 24), t(x + 28, 304, head, 23, '$text', 700), t(x + 28, 329, a_, 15.5, '$a', 600), t(x + 28, 351, b_, 14.5, '$soft'))
        s.add(t(x + 338, 160, str(i + 1), 32, '$faint', 800, 'end'), s.a(r(x, 116, 368, 250, 24, 'none', 'url(#g)', 3) + t(x + 338, 160, str(i + 1), 32, '$a', 800, 'end'), (f'0,{q}', 'opacity:0'), (f'{q + 3},{q + 27}', 'opacity:1'), (f'{q + 31},100', 'opacity:0')))
        if i < 2:
            s.add(p(f'M{x + 374} 241h12m-5-5l5 5-5 5', '$soft', 2.5))
    s.add(p('M176 232v20a10 10 0 0 0 10 10h100a10 10 0 0 0 10-10v-20', '$a', 7), s.a(p('M236 150v66m-26-26l26 26 26-26', '$text', 7), ('0', 'transform:translateY(-22px);opacity:0'), ('40,70', 'transform:none;opacity:1'), ('100', 'transform:translateY(18px);opacity:0'), dur=1.8, rest='opacity:1'))
    s.add(r(524, 150, 212, 108, 14, '$card2', '$line'), t(544, 182, 'Installing', 15.5, '$text', 600), r(544, 198, 172, 10, 5, '$sunk'), s.a(r(544, 198, 172, 10, 5, 'url(#g)'), ('0,36', 'transform:scaleX(0)'), ('54,97', 'transform:scaleX(1)'), ('100', 'transform:scaleX(0)'), origin='left'), s.show(check(556, 235, 10) + t(574, 240, 'Done', 15.5, '$ok', 600), 55, 97, 'pop'))
    s.add(r(912, 150, 220, 40, 13, '$sunk', '$line'), lens(934, 169, 7), s.type(954, 176, 'harbor', 68, 76, 17))
    for i in range(3):
        s.add(s.show(ficon(916, 202 + i * 25, ['blend', 'jpg', 'mp4'][i], .42) + r(944, 206 + i * 25, 150 - i * 30, 9, 4, '$soft', op='.6'), 78 + i * 3, 97, 'up'))
    s.write(w=w, h=h, frame=False)


ALL = [drives, copies, paths, access, verified, drivecare, repairs, evidence, ask, assistants, agents, engine, install]
