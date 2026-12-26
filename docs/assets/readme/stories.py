"""Draws the animated pictures of the README: one short story per feature (the problem, what Winhance-FS does, the result).

    python docs/assets/readme/stories.py        # writes <name>-dark.svg and <name>-light.svg beside this file

Plain SVG with CSS animations: no script, no font or file from elsewhere (GitHub shows them as pictures). What a picture shows without
animation is its last scene, which is also what readers see who asked their system for less motion.
"""
import os

HERE = os.path.dirname(os.path.abspath(__file__))
THEMES = {
    'dark': dict(bg='#0b101b', bg2='#111a2b', panel='#151f33', line='#2b3a57', text='#eaf0fb', soft='#9fb0cb', ok='#34d399', warn='#fbbf24', bad='#fb7185',
                 a='#22d3ee', b='#a78bfa', c='#f472b6', glow='.38', ink='#0b101b'),
    'light': dict(bg='#f8faff', bg2='#eef3fc', panel='#ffffff', line='#cfd9ea', text='#131a29', soft='#4d5d78', ok='#0f8f5f', warn='#a35c00', bad='#c81e4a',
                  a='#0891b2', b='#7c3aed', c='#db2777', glow='.20', ink='#ffffff'),
}
SANS = "'Segoe UI Variable Text','Segoe UI',system-ui,-apple-system,'Helvetica Neue',Arial,sans-serif"
MONO = "'Cascadia Mono',Consolas,'SFMono-Regular',Menlo,monospace"


def kf(name, *stops):
    """@keyframes from (percent or 'a,b', css) pairs."""
    return f'@keyframes {name}{{' + ''.join(','.join(f'{p}%' for p in str(at).split(',')) + '{' + css + '}' for at, css in stops) + '}'


def on(name, start, end, soft=2):
    """Visible from start to end percent."""
    stops = [(f'0,{max(start - soft, 0)}', 'opacity:0')] if start > 0 else []
    stops += [(f'{start},{end}', 'opacity:1')]
    if end < 100:
        stops += [(f'{min(end + soft, 100)},100', 'opacity:0')]
    return kf(name, *stops)


def esc(t):
    return t.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')


def text(x, y, t, size=14, fill='{text}', cls='', weight=400, anchor='start', mono=False):
    return f'<text x="{x}" y="{y}" font-size="{size}" fill="{fill}" font-weight="{weight}" text-anchor="{anchor}"' + (' font-family="' + MONO.replace('"', '') + '"' if mono else '') + (f' class="{cls}"' if cls else '') + f'>{esc(t)}</text>'


def box(x, y, w, h, r=12, fill='{panel}', stroke='{line}', cls='', extra=''):
    return f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="{r}" fill="{fill}" stroke="{stroke}"' + (f' class="{cls}"' if cls else '') + f' {extra}/>'


def tick(x, y, r=9, fill='{ok}', cls=''):
    return f'<g class="{cls}" ><circle cx="{x}" cy="{y}" r="{r}" fill="{fill}"/><path d="M{x - r * .45} {y}l{r * .32} {r * .36} {r * .58}-{r * .72}" fill="none" stroke="{{ink}}" stroke-width="{r * .24:.2f}" stroke-linecap="round" stroke-linejoin="round"/></g>'


def folder(x, y, s=1.0, fill='url(#g)'):
    return f'<path transform="translate({x} {y}) scale({s})" d="M0 5a4 4 0 0 1 4-4h9l4 4h15a4 4 0 0 1 4 4v15a4 4 0 0 1-4 4H4a4 4 0 0 1-4-4z" fill="{fill}"/>'


def page(x, y, s=1.0, fill='{panel}', stroke='{a}'):
    return f'<path transform="translate({x} {y}) scale({s})" d="M0 4a4 4 0 0 1 4-4h14l10 10v22a4 4 0 0 1-4 4H4a4 4 0 0 1-4-4zM18 0v10h10" fill="{fill}" stroke="{stroke}" stroke-width="2" stroke-linejoin="round"/>'


def shield(x, y, s=1.0, fill='{warn}'):
    return f'<path transform="translate({x} {y}) scale({s})" d="M10 0l10 4v7c0 7-4.500 11-10 13C4.500 22 0 18 0 11V4z" fill="{fill}"/>'


def pointer(cls):
    return f'<g class="{cls}"><path d="M0 0l0 19 5-4 3.500 8 3.500-1.600-3.500-7.800 6.500-.6z" fill="{{text}}" stroke="{{bg}}" stroke-width="1.500" stroke-linejoin="round"/></g>'


def drive(x, y, w, name, cls=''):
    return (f'<g class="{cls}">' + box(x, y, w, 78, 14) + f'<rect x="{x + 16}" y="{y + 52}" width="{w - 32}" height="8" rx="4" fill="{{line}}"/><rect x="{x + 16}" y="{y + 52}" width="{(w - 32) * .62:.0f}" height="8" rx="4" fill="url(#g)" opacity=".85"/>'
            + f'<circle cx="{x + 22}" cy="{y + 25}" r="5" fill="{{ok}}" class="led"/>' + text(x + 36, y + 30, name, 15, weight=600) + '</g>')


def picture(name, w, h, body, css, title, say, seconds=10, head=True):
    """One picture in both themes."""
    for theme, c in THEMES.items():
        top = (text(28, 42, title, 21, weight=700) + text(28, 66, say, 14, '{soft}')) if head else ''
        svg = f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {w} {h}" width="{w}" height="{h}" role="img" aria-labelledby="t d" font-family="{SANS}">
<title id="t">{esc(title)}</title><desc id="d">{esc(say)}</desc>
<defs>
<linearGradient id="g" x1="0" x2="1"><stop offset="0" stop-color="{c['a']}"/><stop offset=".5" stop-color="{c['b']}"/><stop offset="1" stop-color="{c['c']}"/></linearGradient>
<linearGradient id="bg" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="{c['bg']}"/><stop offset="1" stop-color="{c['bg2']}"/></linearGradient>
<radialGradient id="ga"><stop offset="0" stop-color="{c['a']}" stop-opacity="{c['glow']}"/><stop offset="1" stop-color="{c['a']}" stop-opacity="0"/></radialGradient>
<radialGradient id="gc"><stop offset="0" stop-color="{c['c']}" stop-opacity="{c['glow']}"/><stop offset="1" stop-color="{c['c']}" stop-opacity="0"/></radialGradient>
<clipPath id="card"><rect width="{w}" height="{h}" rx="20"/></clipPath>
</defs>
<style>
*{{animation-duration:{seconds}s;animation-iteration-count:infinite;animation-timing-function:cubic-bezier(.4,0,.2,1)}}
.led{{animation:led 2s infinite}}@keyframes led{{50%{{opacity:.35}}}}
.ga{{animation:ga 16s infinite alternate;transform-box:fill-box}}@keyframes ga{{to{{transform:translate({w * .28:.0f}px,{h * .2:.0f}px)}}}}
.gc{{animation:gc 19s infinite alternate}}@keyframes gc{{to{{transform:translate(-{w * .3:.0f}px,-{h * .18:.0f}px)}}}}
{css}
@media (prefers-reduced-motion:reduce){{*{{animation:none!important}}.gone{{opacity:0}}}}
</style>
<g clip-path="url(#card)"><rect width="{w}" height="{h}" fill="url(#bg)"/>
<ellipse class="ga" cx="{w * .12:.0f}" cy="{h * .1:.0f}" rx="{w * .38:.0f}" ry="{h * .62:.0f}" fill="url(#ga)"/><ellipse class="gc" cx="{w * .95:.0f}" cy="{h:.0f}" rx="{w * .4:.0f}" ry="{h * .66:.0f}" fill="url(#gc)"/>
{top}{body}</g>
<rect x=".75" y=".75" width="{w - 1.5}" height="{h - 1.5}" rx="19.500" fill="none" stroke="{c['line']}" stroke-width="1.500"/>
</svg>
'''
        for key, value in c.items():
            svg = svg.replace('{' + key + '}', value)
        with open(os.path.join(HERE, f'{name}-{theme}.svg'), 'w', encoding='utf-8', newline='\n') as fh:
            fh.write(svg)


def button(x, y, w, label, cls='', main=True):
    return f'<g class="{cls}">' + box(x, y, w, 32, 9, 'url(#g)' if main else '{panel}', 'none' if main else '{line}') + text(x + w / 2, y + 21, label, 14, '#ffffff' if main else '{text}', weight=600, anchor='middle') + '</g>'


W, H = 580, 330


def drives():
    body = drive(28, 92, 240, 'Games SSD') + drive(312, 92, 240, 'Backup')
    body += folder(44, 184, .8) + text(80, 203, 'Harbor, your project', 13, '{soft}')
    letter = lambda cls, t: f'<g class="{cls}"><rect x="206" y="104" width="46" height="28" rx="8" fill="url(#g)"/>' + text(229, 124, t, 15, '#ffffff', weight=700, anchor='middle') + '</g>'
    body += letter('d', 'D:') + f'<g transform="translate(284 0)">{letter("e", "E:")}</g>'
    body += box(28, 226, 524, 36, 10) + text(44, 249, 'A saved path', 13, '{soft}') + text(150, 249, 'D:\\Harbor', 14, mono=True)
    body += f'<g class="old1">{tick(528, 244)}' + text(508, 249, 'right', 13, '{ok}', weight=600, anchor='end') + '</g>'
    body += f'<g class="old2"><circle cx="528" cy="244" r="9" fill="{{bad}}"/><path d="M524.500 240.500l7 7m0-7l-7 7" stroke="{{ink}}" stroke-width="2" stroke-linecap="round"/>' + text(508, 249, 'that is Backup now', 13, '{bad}', weight=600, anchor='end') + '</g>'
    body += box(28, 272, 524, 36, 10, stroke='{b}') + text(44, 295, 'Winhance-FS', 13, '{soft}') + text(150, 295, 'D:\\Harbor', 14, cls='old1', mono=True) + text(150, 295, 'E:\\Harbor', 14, cls='old2', mono=True) + tick(528, 290) + text(508, 295, 'always the right folder', 13, '{ok}', weight=600, anchor='end')
    css = '.d{transform:translateX(284px);animation-name:d}.e{transform:translateX(-284px);animation-name:e}.old1{opacity:0;animation-name:o1}.old2{animation-name:o2}'
    css += kf('d', ('0,30', 'transform:none'), ('36', 'transform:translate(142px,-26px) scale(1.08)'), ('42,90', 'transform:translateX(284px)'), ('100', 'transform:none'))
    css += kf('e', ('0,30', 'transform:none'), ('36', 'transform:translate(-142px,26px)'), ('42,90', 'transform:translateX(-284px)'), ('100', 'transform:none'))
    css += kf('o1', ('0,38', 'opacity:1'), ('42,92', 'opacity:0'), ('100', 'opacity:1')) + kf('o2', ('0,38', 'opacity:0'), ('42,92', 'opacity:1'), ('100', 'opacity:0'))
    picture('drives', W, H, body, css, 'The letter changes. Your project is found.', 'Drives are known by what they are, not by the letter Windows gives them today.')


def copies():
    names = [('D:\\Harbor', 'All of it is elsewhere too', '{ok}'), ('E:\\Old\\Harbor', '2 commits exist only here', '{warn}'), ('F:\\Backup\\Harbor', 'All of it is elsewhere too', '{ok}')]
    body, css = '', ''
    for i, (name, verdict, colour) in enumerate(names):
        x = 28 + i * 178
        body += box(x, 92, 166, 138, 14) + folder(x + 58, 112, 1.35, 'url(#g)' if i != 1 else '{warn}') + text(x + 83, 182, name, 13, anchor='middle', mono=True)
        body += f'<g class="v{i}">' + box(x, 92, 166, 138, 14, 'none', colour, extra='stroke-width="2"') + text(x + 83, 212, verdict, 12, colour, weight=600, anchor='middle') + (tick(x + 146, 112) if i != 1 else shield(x + 134, 101, 1.05)) + '</g>'
        at = 18 + i * 17
        css += f'.v{i}{{animation-name:v{i}}}' + kf(f'v{i}', (f'0,{at}', 'opacity:0'), (f'{at + 4},94', 'opacity:1'), ('100', 'opacity:0'))
    body += '<g class="beam"><rect x="-26" y="86" width="52" height="150" fill="url(#g)" opacity=".28"/><rect x="24" y="86" width="2.500" height="150" fill="{c}"/></g>'
    css += '.beam{opacity:0;animation-name:beam}' + kf('beam', ('0', 'transform:translateX(10px);opacity:0'), ('5', 'opacity:1'), ('58', 'transform:translateX(560px);opacity:1'), ('62,100', 'transform:translateX(570px);opacity:0'))
    body += '<g class="sum">' + box(28, 252, 524, 50, 12, stroke='{b}') + shield(46, 264, 1.1) + text(82, 283, 'Keep E:\\Old\\Harbor. It holds work that exists nowhere else.', 14.5, weight=600) + '</g>'
    css += '.sum{animation-name:sum}' + kf('sum', ('0,64', 'opacity:0;transform:translateY(14px)'), ('70,94', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    picture('copies', W, H, body, css, 'Three copies. One holds work you would lose.', 'Commits never pushed, stashes and loose files are found before you delete a folder.')


def repair():
    rows = ['Point VS Code to the new folder', 'Point the project\'s settings to the right drive', 'Read both back and compare']
    body, css = '', ''
    for i, row in enumerate(rows):
        y = 92 + i * 48
        body += box(28, y, 524, 40, 10) + f'<circle cx="52" cy="{y + 20}" r="11" fill="none" stroke="{{line}}" stroke-width="2"/>' + text(52, y + 25, str(i + 1), 13, '{soft}', anchor='middle') + text(76, y + 25, row, 14.5)
        on_, off = 30 + i * 8, 84 - i * 4
        body += tick(52, y + 20, 11, cls=f's{i}') + text(536, y + 25, 'checked', 13, '{ok}', f's{i}', 600, 'end') + text(536, y + 25, 'put back', 13, '{soft}', f'u{i} gone', 600, 'end')
        css += f'.s{i}{{animation-name:s{i}}}' + kf(f's{i}', (f'0,{on_}', 'opacity:0'), (f'{on_ + 2},{off}', 'opacity:1'), (f'{off + 2},100', 'opacity:0'))
        css += f'.u{i}{{opacity:0;animation-name:u{i}}}' + kf(f'u{i}', (f'0,{off}', 'opacity:0'), (f'{off + 2},97', 'opacity:1'), ('100', 'opacity:0'))
    body += button(28, 262, 150, 'Approve and run', 'go') + button(192, 262, 84, 'Undo', 'un', False)
    body += text(552, 283, 'Done and checked', 14, '{ok}', 'fin', 700, 'end') + pointer('ptr')
    css += '.go{transform-origin:103px 278px;animation-name:go}' + kf('go', ('0,22', 'transform:none'), ('24', 'transform:scale(.93)'), ('26,100', 'transform:none'))
    css += '.un{transform-origin:234px 278px;animation-name:un}' + kf('un', ('0,73', 'transform:none'), ('75', 'transform:scale(.9)'), ('77,100', 'transform:none'))
    css += '.fin{animation-name:fin}' + on('fin', 54, 73)
    css += '.ptr{transform:translate(250px,284px);animation-name:ptr}' + kf('ptr', ('0', 'transform:translate(420px,150px)'), ('20,30', 'transform:translate(120px,282px)'), ('52', 'transform:translate(330px,230px)'), ('71,80', 'transform:translate(240px,282px)'), ('100', 'transform:translate(420px,150px)'))
    picture('repair', W, H, body, css, 'See every step. Approve. Undo.', 'Nothing changes before you say so, each step is checked, and you can take it back.')


def access():
    body = box(28, 96, 150, 150, 14) + page(84, 116, 1.5) + text(103, 196, 'dock.blend', 14, weight=600, anchor='middle')
    body += '<g class="no gone">' + box(28, 96, 150, 150, 14, 'none', '{bad}', extra='stroke-width="2"') + text(103, 224, 'cannot be saved', 13, '{bad}', weight=600, anchor='middle') + '</g>'
    body += '<g class="yes">' + box(28, 96, 150, 150, 14, 'none', '{ok}', extra='stroke-width="2"') + text(103, 224, 'saved', 13, '{ok}', weight=600, anchor='middle') + tick(158, 116) + '</g>'
    body += '<g class="look gone"><circle cx="0" cy="0" r="17" fill="{a}" fill-opacity=".14" stroke="url(#g)" stroke-width="4"/><path d="M12 12l13 13" stroke="url(#g)" stroke-width="6" stroke-linecap="round"/></g>'
    lines = [('In the way', 'Blender has it open', '{text}'), ('Next step', 'Save it there, then close it', '{text}'), ('Not needed', 'Changing permissions, ending programs', '{soft}')]
    css = ''
    for i, (label, what, colour) in enumerate(lines):
        y = 96 + i * 52
        body += f'<g class="l{i}">' + box(204, y, 348, 44, 10, stroke='{b}' if i == 1 else '{line}') + text(220, y + 18, label, 11.5, '{soft}') + text(220, y + 35, what, 14.5, colour, weight=600 if i < 2 else 400) + ('<path d="M218 %d h262" stroke="{bad}" stroke-width="1.600"/>' % (y + 30) if i == 2 else '') + '</g>'
        at = 26 + i * 10
        css += f'.l{i}{{animation-name:l{i}}}' + kf(f'l{i}', (f'0,{at}', 'opacity:0;transform:translateX(24px)'), (f'{at + 4},94', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    body += text(28, 290, 'No program is ended by force, and no permission is changed for a file that is only in use.', 13, '{soft}')
    css += '.no{opacity:0;animation-name:no}' + on('no', 0, 64) + '.yes{animation-name:yes}' + kf('yes', ('0,66', 'opacity:0'), ('70,95', 'opacity:1'), ('100', 'opacity:0'))
    css += '.look{opacity:0;animation-name:look}' + kf('look', ('0', 'transform:translate(40px,80px);opacity:0'), ('6', 'transform:translate(80px,130px);opacity:1'), ('13', 'transform:translate(126px,150px)'), ('20', 'transform:translate(92px,160px);opacity:1'), ('26,100', 'transform:translate(210px,110px);opacity:0'))
    picture('access', W, H, body, css, 'Why can\'t I save this file?', 'One sentence that names the cause, and the gentlest way out.')


def agents():
    who = [('Claude', 'Collision at the crane', '{a}'), ('Codex', 'Paint the quay', '{c}'), ('Kilo', 'Water sounds', '{b}')]
    body, css = '', ''
    for i, (name, task, colour) in enumerate(who):
        y = 92 + i * 56
        body += box(28, y, 524, 48, 12) + f'<circle cx="54" cy="{y + 24}" r="14" fill="{colour}"/>' + text(54, y + 29, name[0], 14, '#ffffff', weight=700, anchor='middle') + text(78, y + 21, name, 14, weight=600) + text(78, y + 38, task, 12.5, '{soft}')
        wave = f'M250 {y + 24}h34l8-12 10 24 9-19 6 7h40l8-12 10 24 9-19 6 7h40l8-12 10 24 9-19 6 7h70'
        body += f'<path d="{wave}" fill="none" stroke="{{line}}" stroke-width="2"/><path d="{wave}" fill="none" stroke="{colour}" stroke-width="2.500" stroke-linecap="round" pathLength="100" class="w w{i}"/>'
    css += '.w{stroke-dasharray:26 100;stroke-dashoffset:20;animation:w 2.6s linear infinite}@keyframes w{from{stroke-dashoffset:26}to{stroke-dashoffset:-100}}'
    css += '.w1{animation:w 2.6s linear infinite,quiet 11s infinite}' + kf('quiet', ('0,24', 'opacity:1'), ('27,74', 'opacity:0'), ('78,100', 'opacity:1'))
    body += '<g class="still gone">' + box(28, 148, 524, 48, 12, 'none', '{warn}', extra='stroke-width="2"') + text(536, 177, 'silent', 13, '{warn}', weight=700, anchor='end') + '</g>'
    css += '.still{opacity:0;animation-name:still}' + on('still', 28, 74)
    body += '<g class="note">' + box(28, 266, 524, 48, 12, stroke='{warn}', extra='stroke-width="1.500"') + shield(44, 279, .95) + text(74, 295, 'Codex is silent and still holds Assets/Art', 14.5, weight=600) + button(404, 274, 136, 'Copy a message', 'msg') + '</g>'
    css += '.note{animation-name:note}' + kf('note', ('0,31', 'opacity:0;transform:translateY(24px)'), ('36,80', 'opacity:1;transform:none'), ('86,100', 'opacity:0;transform:translateY(24px)'))
    css += '.msg{transform-origin:472px 290px;animation-name:msg}' + kf('msg', ('0,58', 'transform:none'), ('60', 'transform:scale(.92)'), ('62,100', 'transform:none'))
    body += '<g class="fly gone"><rect x="-22" y="-13" width="44" height="26" rx="8" fill="url(#g)"/><path d="M-12-3h24M-12 4h15" stroke="#ffffff" stroke-width="2.500" stroke-linecap="round"/></g>'
    css += '.fly{opacity:0;animation-name:fly}' + kf('fly', ('0,61', 'transform:translate(472px,290px);opacity:0'), ('63', 'opacity:1'), ('73', 'transform:translate(54px,172px) scale(.6);opacity:1'), ('75,100', 'transform:translate(54px,172px) scale(.2);opacity:0'))
    picture('agents', W, H, body, css, 'Your coding agents, all projects, one page.', 'See who works on what. When one goes silent you are told, with a message ready.', 11)


def assistants():
    who = [('Claude', '{a}'), ('Codex', '{b}'), ('Cursor', '{c}'), ('VS Code', '{a}')]
    body, css = '', ''
    for i, (name, colour) in enumerate(who):
        y = 92 + i * 54
        path = f'M178 {y + 20}C270 {y + 20} 290 194 382 194'
        broken = i == 2
        body += f'<path d="{path}" fill="none" stroke="{{line}}" stroke-width="3" stroke-dasharray="5 6"/>'
        body += f'<path d="{path}" fill="none" stroke="{colour}" stroke-width="3.500" stroke-linecap="round" pathLength="100" class="c c{i}"/><path d="{path}" fill="none" stroke="#ffffff" stroke-width="3.500" stroke-linecap="round" pathLength="100" class="p p{i} gone"/>'
        at = 58 if broken else 6 + i * 6
        css += f'.c{i}{{animation-name:c{i}}}' + kf(f'c{i}', (f'0,{at}', 'stroke-dashoffset:100'), (f'{at + 9},95', 'stroke-dashoffset:0'), ('100', 'stroke-dashoffset:100'))
        css += f'.p{i}{{animation:p{i} 10s linear infinite}}' + kf(f'p{i}', (f'0,{at + 10}', 'stroke-dashoffset:8;opacity:0'), (f'{at + 11}', 'opacity:.9'), (f'{min(at + 30, 96)}', 'stroke-dashoffset:-100;opacity:.9'), (f'{min(at + 31, 97)},100', 'stroke-dashoffset:-100;opacity:0'))
        body += box(28, y, 150, 40, 11) + f'<circle cx="50" cy="{y + 20}" r="7" fill="{colour}"/>' + text(66, y + 25, name, 14.5, weight=600)
        if broken:
            body += '<g class="bad gone">' + box(28, y, 150, 40, 11, 'none', '{bad}', extra='stroke-width="2"') + '</g>' + tick(160, y + 20, 8, cls='good')
    css += '.c{stroke-dasharray:100;stroke-dashoffset:0}.p{stroke-dasharray:5 200;opacity:0}'
    css += '.bad{opacity:0;animation-name:bad}' + on('bad', 24, 58) + '.good{animation-name:good}' + kf('good', ('0,66', 'opacity:0'), ('69,95', 'opacity:1'), ('100', 'opacity:0'))
    body += box(382, 150, 170, 88, 16, stroke='{b}', extra='stroke-width="2"') + folder(450, 164, .95) + text(467, 216, 'Winhance-FS', 15.5, weight=700, anchor='middle')
    body += '<g class="tip gone">' + box(250, 262, 176, 50, 11, stroke='{bad}') + text(264, 283, 'Its server was moved', 13.5, weight=600) + text(264, 301, 'One press repairs it', 12.5, '{soft}') + '</g>' + button(438, 268, 114, 'Repair', 'rep')
    css += '.tip{opacity:0;animation-name:tip}' + on('tip', 28, 60) + '.rep{transform-origin:495px 284px;animation-name:rep}' + kf('rep', ('0,53', 'transform:none'), ('55', 'transform:scale(.92)'), ('57,100', 'transform:none'))
    body += pointer('ptr gone')
    css += '.ptr{opacity:0;animation-name:ptr}' + kf('ptr', ('0,34', 'transform:translate(560px,320px);opacity:0'), ('40', 'opacity:1'), ('52,60', 'transform:translate(492px,288px);opacity:1'), ('66,100', 'transform:translate(560px,320px);opacity:0'))
    picture('assistants', W, H, body, css, 'Connect your AI assistants with one press.', 'A connection that broke is found and repaired. Only its own entry changes, with undo.')


def storage():
    parts = [('Your work', 168, '{b}', 'kept: it exists only once'), ('Not known', 82, '{soft}', 'kept'), ('Can be built again', 142, '{a}', 'likely'), ('Exact copies', 132, '{ok}', 'verified')]
    body, css, x = '', '', 28
    body += box(28, 100, 524, 60, 14, 'none', '{line}', extra='stroke-dasharray="5 6"')
    for i, (name, w, colour, why) in enumerate(parts):
        inner = f'<rect x="{x + 2}" y="102" width="{w - 4}" height="56" rx="10" fill="{colour}" fill-opacity=".20" stroke="{colour}" stroke-width="2"/>' + text(x + w / 2, 128, name, 13, weight=600, anchor='middle') + text(x + w / 2, 146, why if len(why) < 9 or w > 160 else why, 11.5, '{soft}', anchor='middle')
        body += f'<g class="b{i}">{inner}</g>' + (shield(x + 10, 92, .8, '{b}') if i == 0 else '')
        at = 6 + i * 6
        if i < 2:
            css += f'.b{i}{{animation-name:b{i}}}' + kf(f'b{i}', (f'0,{at}', 'opacity:.15'), (f'{at + 4},100', 'opacity:1'))
        else:
            go = 46 + (i - 2) * 6
            dx, dy = 470 - (x + w / 2), 150
            css += f'.b{i}{{opacity:0;transform-box:fill-box;transform-origin:center;animation-name:b{i}}}' + kf(f'b{i}', (f'0,{at}', 'opacity:.15;transform:none'), (f'{at + 4},{go}', 'opacity:1;transform:none'), (f'{go + 4}', f'opacity:1;transform:translate({dx * .5:.0f}px,40px) scale(.7)'), (f'{go + 9},96', f'opacity:0;transform:translate({dx:.0f}px,{dy}px) scale(.1)'), ('100', 'opacity:0'))
        x += w
    body += '<path d="M446 236h48l-5 58a6 6 0 0 1-6 5h-26a6 6 0 0 1-6-5zM440 226h60v8h-60zM460 218h20v8h-20z" fill="{panel}" stroke="{soft}" stroke-width="2.500" stroke-linejoin="round" class="bin"/>'
    css += '.bin{transform-origin:470px 300px;animation-name:bin}' + kf('bin', ('0,52', 'transform:none'), ('56', 'transform:scale(1.10,.94)'), ('59', 'transform:none'), ('63', 'transform:scale(1.10,.94)'), ('66,100', 'transform:none'))
    body += '<g class="free">' + text(412, 136, 'free again', 14, '{ok}', weight=700, anchor='middle') + '</g>'
    css += '.free{animation-name:free}' + kf('free', ('0,64', 'opacity:0'), ('68,96', 'opacity:1'), ('100', 'opacity:0'))
    for i, line in enumerate(['Unknown is never thrown away: it is kept and listed.', 'Copies are compared in full before they count.', 'You tick, you approve, it goes to the Recycle Bin.']):
        body += tick(38, 208 + i * 32, 8) + text(56, 213 + i * 32, line, 14)
    picture('storage', W, H, body, css, 'Free space without losing anything.', 'Every file is protected, likely or verified, and each one says why.')


def copy():
    body = drive(28, 96, 200, 'Work SSD') + '<g class="usb">' + drive(352, 96, 200, 'USB drive')
    body += '<path d="M352 135h-34" stroke="{soft}" stroke-width="6" stroke-linecap="round"/><rect x="292" y="124" width="28" height="22" rx="5" fill="{soft}"/></g><rect x="228" y="122" width="22" height="26" rx="5" fill="{line}"/><path d="M250 135h42" stroke="{line}" stroke-width="3" stroke-dasharray="3 5"/>'
    css = '.usb{animation-name:usb}' + kf('usb', ('0,34', 'transform:none;opacity:1'), ('39,54', 'transform:translate(34px,14px) rotate(2deg);opacity:.45'), ('60,100', 'transform:none;opacity:1')) + '.usb{transform-origin:452px 135px}'
    for i in range(4):
        body += f'<g class="f f{i} gone"><rect x="-9" y="-11" width="18" height="22" rx="4" fill="url(#g)"/></g>'
    css += '.f{opacity:0}'
    for i in range(4):
        css += f'.f{i}{{animation-name:f{i}}}' + kf(f'f{i}', *[s for a in ((4 + i * 7,) if i < 4 else ()) for s in ((f'0,{a}', 'transform:translate(214px,135px);opacity:0'), (f'{a + 1}', 'opacity:1'), (f'{a + 6}', 'transform:translate(360px,135px);opacity:1'), (f'{a + 7},{60 + i * 6}', 'transform:translate(214px,135px);opacity:0'), (f'{61 + i * 6}', 'opacity:1'), (f'{66 + i * 6}', 'transform:translate(360px,135px);opacity:1'), (f'{67 + i * 6},100', 'transform:translate(360px,135px);opacity:0'))])
    body += '<rect x="28" y="206" width="524" height="14" rx="7" fill="{line}"/><rect x="28" y="206" width="524" height="14" rx="7" fill="url(#g)" class="bar"/>'
    css += '.bar{transform-origin:28px 0;animation-name:bar}' + kf('bar', ('0', 'transform:scaleX(0)'), ('35,58', 'transform:scaleX(.52)'), ('90,97', 'transform:none'), ('100', 'transform:scaleX(0)'))
    say = [('Copying', '{soft}', 0, 34), ('Unplugged. It waits at the same place.', '{warn}', 38, 55), ('The same drive is back. It goes on.', '{ok}', 60, 86), ('Every file read back and compared.', '{ok}', 90, 100)]
    for i, (t, colour, a, b) in enumerate(say):
        body += f'<g class="t{i}{"" if i == 3 else " gone"}">' + text(28, 250, t, 16, colour, weight=700) + '</g>'
        css += f'.t{i}{{{"" if i == 3 else "opacity:0;"}animation-name:t{i}}}' + on(f't{i}', a, b, 1)
    body += text(28, 284, 'Another drive under the same letter is refused. Nothing is overwritten.', 14, '{soft}') + text(28, 306, 'The originals stay where they are.', 14, '{soft}')
    picture('copy', W, H, body, css, 'Pull the plug. The copy goes on later.', 'Copies to another drive are checked file by file, and survive an unplugged cable.', 12)


def search():
    body = box(28, 92, 524, 46, 13, stroke='{b}', extra='stroke-width="2"') + '<circle cx="54" cy="113" r="8" fill="none" stroke="{soft}" stroke-width="2.500"/><path d="M60 119l7 7" stroke="{soft}" stroke-width="2.500" stroke-linecap="round"/>'
    body += '<clipPath id="ty"><rect x="78" y="94" height="42" width="260" class="ty"/></clipPath><g clip-path="url(#ty)">' + text(80, 121, 'harbor ext:blend size:>10mb', 16, mono=True) + '</g><rect x="80" y="104" width="2" height="22" fill="{c}" class="car"/>'
    css = '.ty{animation:ty 9s steps(27) infinite;transform-origin:78px 0}' + kf('ty', ('0', 'transform:scaleX(0)'), ('30,96', 'transform:none'), ('100', 'transform:scaleX(0)'))
    css += '.car{transform:translateX(258px);animation:car 9s steps(27) infinite}' + kf('car', ('0', 'transform:none'), ('30,96', 'transform:translateX(258px)'), ('100', 'transform:none'))
    rows = [('harbor-dock.blend', 'E:\\Harbor\\art', '148 MB'), ('harbor-crane.blend', 'E:\\Harbor\\art', '92 MB'), ('old-harbor.blend', 'F:\\Backup (not connected)', '61 MB')]
    for i, (n, where, size) in enumerate(rows):
        y = 150 + i * 46
        body += f'<g class="r{i}">' + box(28, y, 524, 40, 10) + page(44, y + 8, .68) + text(74, y + 25, n, 14, weight=600) + text(238, y + 25, where, 13, '{soft}', mono=True) + text(536, y + 25, size, 13, '{soft}', anchor='end') + '</g>'
        at = 10 + i * 7
        css += f'.r{i}{{animation-name:r{i}}}' + kf(f'r{i}', (f'0,{at}', 'opacity:0;transform:translateY(16px)'), (f'{at + 4},96', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    body += text(28, 313, 'Millions of files while you type. Also words inside files, and drives that are unplugged.', 12.5, '{soft}')
    picture('search', W, H, body, css, 'Find anything, on any drive, as you type.', 'The engine reads the drive\'s own file table instead of walking through folders.', 9)


def evidence():
    tests = ['Physics', 'Camera', 'Controls']
    body, css = '', ''
    for i, name in enumerate(tests):
        y = 146 + i * 50
        body += box(300, y, 252, 42, 11) + text(316, y + 27, name + ' test', 14.5, weight=600)
        if i:
            body += tick(532, y + 21) + text(514, y + 26, 'still holds', 13, '{ok}', weight=600, anchor='end')
        else:
            body += f'<g class="fresh gone">{tick(532, y + 21)}' + text(514, y + 26, 'still holds', 13, '{ok}', weight=600, anchor='end') + '</g><g class="stale">' + box(300, y, 252, 42, 11, 'none', '{warn}', extra='stroke-width="2"') + text(536, y + 26, 'run it again', 13, '{warn}', weight=700, anchor='end') + '</g>'
    for i, (name, colour) in enumerate((('README.md', '{a}'), ('Collider.cs', '{c}'))):
        y = 146 + i * 76
        body += box(28, y, 180, 58, 13) + page(46, y + 12, .92, stroke=colour) + text(84, y + 28, name, 14.5, weight=600) + text(84, y + 46, 'you edit it', 12.5, '{soft}') + f'<g class="e{i} gone">' + box(28, y, 180, 58, 13, 'none', colour, extra='stroke-width="2.500"') + '</g>'
    css += '.e0{opacity:0;animation-name:e0}' + on('e0', 8, 26) + '.e1{opacity:0;animation-name:e1}' + on('e1', 44, 62)
    body += '<path d="M208 251C254 251 254 167 298 167" fill="none" stroke="{line}" stroke-width="2" stroke-dasharray="4 6"/><path d="M208 251C254 251 254 167 298 167" fill="none" stroke="{warn}" stroke-width="3" pathLength="100" stroke-linecap="round" class="link"/>'
    css += '.link{stroke-dasharray:100;animation-name:link}' + kf('link', ('0,46', 'stroke-dashoffset:100'), ('56,94', 'stroke-dashoffset:0'), ('100', 'stroke-dashoffset:100'))
    css += '.fresh{opacity:0;animation-name:fresh}' + kf('fresh', ('0,54', 'opacity:1'), ('57,94', 'opacity:0'), ('100', 'opacity:1')) + '.stale{animation-name:stale}' + kf('stale', ('0,55', 'opacity:0'), ('58,94', 'opacity:1'), ('100', 'opacity:0'))
    body += '<g class="q0 gone">' + text(28, 116, 'README changed: no test depends on it.', 15, '{ok}', weight=600) + '</g><g class="q1">' + text(28, 116, 'Collider changed: one of three has to run.', 15, '{warn}', weight=600) + '</g>'
    css += '.q0{opacity:0;animation-name:q0}' + on('q0', 14, 42) + '.q1{animation-name:q1}' + kf('q1', ('0,56', 'opacity:0'), ('60,94', 'opacity:1'), ('100', 'opacity:0'))
    picture('evidence', W, H, body, css, 'Do not run the same test twice.', 'Each result knows which files it depended on, and tells you and your assistant.')


def ask():
    def bubble(cls, x, y, w, lines, mine):
        out = f'<g class="{cls}">' + box(x, y, w, 20 + 22 * len(lines), 14, 'url(#g)' if mine else '{panel}', 'none' if mine else '{line}')
        return out + ''.join(text(x + 16, y + 26 + 22 * i, line, 14.5, '#ffffff' if mine else '{text}', weight=600 if mine else 400) for i, line in enumerate(lines)) + '</g>'
    body = bubble('m0', 232, 88, 320, ['Where is Harbor now? Can the old copy go?'], True)
    body += '<g class="m1">' + box(28, 142, 330, 34, 17, 'none', '{b}', extra='stroke-dasharray="4 5"') + '<circle cx="48" cy="159" r="5" fill="{b}" class="led"/>' + text(62, 164, 'asks Winhance-FS: volume_list, project_inventory', 13, '{soft}') + '</g>'
    body += bubble('m2', 28, 188, 420, ['It is at E:\\Harbor. The drive has another letter today.', 'Keep the old copy: 2 commits exist only there.'], False)
    body += '<g class="m3">' + box(28, 264, 524, 46, 12, stroke='{ok}') + tick(52, 287, 9) + text(70, 292, 'It suggests a checked copy of it. You decide in the app.', 14.5, weight=600) + '</g>'
    css = ''
    for i, at in enumerate((4, 20, 38, 60)):
        css += f'.m{i}{{animation-name:m{i}}}' + kf(f'm{i}', (f'0,{at}', 'opacity:0;transform:translateY(16px)'), (f'{at + 5},95', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    picture('ask', W, H, body, css, 'Your assistant knows your drives.', 'It reads and suggests through 36 tools. It can never change a file by itself.', 11)


def atlas():
    kinds = [('Games', 210, '{b}', '412 GB'), ('Video', 118, '{c}', '231 GB'), ('Pictures', 82, '{a}', '160 GB'), ('Code', 62, '{ok}', '121 GB'), ('Other', 52, '{soft}', '102 GB')]
    body, css, x = '', '', 28
    body += '<clipPath id="bar"><rect x="28" y="92" width="524" height="44" rx="12" class="grow"/></clipPath><g clip-path="url(#bar)">'
    for name, w, colour, size in kinds:
        body += f'<rect x="{x}" y="92" width="{w - 3}" height="44" fill="{colour}"/>'
        x += w
    body += '<rect class="shine" x="-90" y="80" width="70" height="70" fill="#ffffff" opacity=".22" transform="skewX(-18)"/></g>'
    css += '.grow{transform-origin:28px 0;animation-name:grow}' + kf('grow', ('0', 'transform:scaleX(0)'), ('16,96', 'transform:none'), ('100', 'transform:scaleX(0)'))
    css += '.shine{animation-name:shine}' + kf('shine', ('0,20', 'transform:translateX(0) skewX(-18deg)'), ('42,100', 'transform:translateX(760px) skewX(-18deg)'))
    for i, (name, w, colour, size) in enumerate(kinds):
        x, y = 28 + (i % 5) * 106, 152
        body += f'<g class="k{i}"><rect x="{x}" y="{y}" width="12" height="12" rx="3" fill="{colour}"/>' + text(x + 18, y + 11, name, 13, weight=600) + text(x + 18, y + 28, size, 12, '{soft}') + '</g>'
        css += f'.k{i}{{animation-name:k{i}}}' + kf(f'k{i}', (f'0,{14 + i * 3}', 'opacity:0;transform:translateY(10px)'), (f'{18 + i * 3},96', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    boxes = [(28, 0, 236, 112, '{b}', 'Racing'), (268, 0, 130, 62, '{c}', 'Holiday.mp4'), (402, 0, 150, 62, '{a}', '2025'), (268, 66, 86, 46, '{ok}', 'src'), (358, 66, 108, 46, '{b}', 'Mods'), (470, 66, 82, 46, '{soft}', 'cache')]
    for i, (bx, by, bw, bh, colour, name) in enumerate(boxes):
        body += f'<g class="t{i}">' + box(bx, 200 + by, bw, bh, 8, colour, 'none', extra='fill-opacity=".30"') + text(bx + 12, 200 + by + 24, name, 13, weight=600) + '</g>'
        at = 34 + i * 4
        css += f'.t{i}{{transform-box:fill-box;transform-origin:center;animation-name:t{i}}}' + kf(f't{i}', (f'0,{at}', 'opacity:0;transform:scale(.6)'), (f'{at + 5},95', 'opacity:1;transform:none'), ('100', 'opacity:0;transform:scale(.6)'))
    picture('atlas', W, H, body, css, 'See where the space went. At once.', 'Every drive as one coloured bar, every folder as a map. No waiting for a scan.')


def undelete():
    rows = [('wedding.jpg', 'Recoverable', '{ok}'), ('thesis.docx', 'Recoverable', '{ok}'), ('clip.mp4', 'Overwritten', '{bad}')]
    body = drive(28, 92, 190, 'USB stick') + drive(362, 92, 190, 'Other drive')
    css = ''
    body += '<path d="M218 131H362" stroke="{line}" stroke-width="3" stroke-dasharray="4 6"/>'
    for i, (name, state, colour) in enumerate(rows):
        y = 184 + i * 36
        body += f'<g class="r{i}">' + box(28, y, 524, 31, 8) + page(42, y + 6, .55, stroke=colour) + text(68, y + 20, name, 14, weight=600) + text(536, y + 20, state, 13, colour, weight=600, anchor='end') + '</g>'
        at = 14 + i * 7
        css += f'.r{i}{{animation-name:r{i}}}' + kf(f'r{i}', (f'0,{at}', 'opacity:0'), (f'{at + 3},96', 'opacity:1'), ('100', 'opacity:0'))
    for i in range(2):
        body += f'<g class="f{i} gone">' + page(-13, -16, .92, stroke='{ok}') + '</g>'
        at = 46 + i * 12
        css += f'.f{i}{{opacity:0;animation-name:f{i}}}' + kf(f'f{i}', (f'0,{at}', 'transform:translate(210px,131px);opacity:0'), (f'{at + 2}', 'opacity:1'), (f'{at + 12}', 'transform:translate(372px,131px);opacity:1'), (f'{at + 14},100', 'transform:translate(372px,131px);opacity:0'))
    body += '<g class="look gone"><circle r="15" fill="{a}" fill-opacity=".14" stroke="url(#g)" stroke-width="4"/><path d="M11 11l11 11" stroke="url(#g)" stroke-width="5" stroke-linecap="round"/></g>'
    css += '.look{opacity:0;animation-name:look}' + kf('look', ('0', 'transform:translate(60px,120px);opacity:0'), ('5', 'opacity:1'), ('14', 'transform:translate(180px,130px)'), ('24', 'transform:translate(80px,142px);opacity:1'), ('34,100', 'transform:translate(130px,130px);opacity:0'))
    body += text(28, 310, 'Works best on hard drives, USB sticks and cards. An SSD soon erases what you delete, and it says so.', 11.6, '{soft}')
    picture('undelete', W, H, body, css, 'Deleted for good? Maybe not.', 'Files still listed in the drive\'s own table are copied to another drive.')


def environment():
    rows = [('python', 'Microsoft Store shortcut runs first', 'Python 3.13 runs'), ('java', 'JAVA_HOME names a folder that is gone', 'Points to JDK 21'), ('PATH', '4 folders twice, 2 do not exist', 'Cleaned')]
    body, css = '', ''
    for i, (name, bad, good) in enumerate(rows):
        y = 92 + i * 54
        body += box(28, y, 524, 46, 11) + text(46, y + 29, name, 15, weight=700, mono=True)
        body += f'<g class="x{i} gone">' + text(130, y + 28, bad, 14, '{bad}') + f'<circle cx="528" cy="{y + 23}" r="9" fill="{{bad}}"/><path d="M528 {y + 18}v6m0 3.500v.1" stroke="{{ink}}" stroke-width="2.400" stroke-linecap="round"/></g>'
        body += f'<g class="y{i}">' + text(130, y + 28, good, 14, '{ok}', weight=600) + tick(528, y + 23) + '</g>'
        at = 42 + i * 9
        css += f'.x{i}{{opacity:0;animation-name:x{i}}}' + kf(f'x{i}', (f'0,{at}', 'opacity:1'), (f'{at + 3},95', 'opacity:0'), ('100', 'opacity:1')) + f'.y{i}{{animation-name:y{i}}}' + kf(f'y{i}', (f'0,{at}', 'opacity:0'), (f'{at + 3},95', 'opacity:1'), ('100', 'opacity:0'))
    body += button(28, 268, 128, 'Fix selected', 'go') + text(176, 289, 'A backup is saved first. Any mismatch rolls everything back.', 13, '{soft}') + pointer('ptr gone')
    css += '.go{transform-origin:92px 284px;animation-name:go}' + kf('go', ('0,34', 'transform:none'), ('36', 'transform:scale(.93)'), ('38,100', 'transform:none'))
    css += '.ptr{opacity:0;animation-name:ptr}' + kf('ptr', ('0,8', 'transform:translate(330px,320px);opacity:0'), ('12', 'opacity:1'), ('32,42', 'transform:translate(104px,288px);opacity:1'), ('58,100', 'transform:translate(330px,330px);opacity:0'))
    picture('environment', W, H, body, css, '"Command not found", fixed.', 'The Environment Doctor finds 45 kinds of problems, and repairs them.')


def memory():
    parts = [('Programs', 226, '{b}'), ('Cache', 148, '{a}'), ('Idle', 96, '{c}')]
    body, css, x = box(28, 92, 524, 46, 12), '', 30
    for i, (name, w, colour) in enumerate(parts):
        body += f'<g class="p{i}"><rect x="{x}" y="94" width="{w - 2}" height="42" rx="9" fill="{colour}" fill-opacity=".85"/>' + text(x + w / 2, 120, name, 13, '#ffffff', weight=700, anchor='middle') + '</g>'
        x += w
    css += '.p1{transform-origin:256px 0;animation-name:p1}' + kf('p1', ('0,36', 'transform:none'), ('46,95', 'transform:scaleX(.72)'), ('100', 'transform:none'))
    css += '.p2{transform-origin:404px 0;opacity:0;animation-name:p2}' + kf('p2', ('0,36', 'opacity:1;transform:none'), ('44,95', 'opacity:0;transform:scaleX(0)'), ('100', 'opacity:1;transform:none'))
    css += '.p1{transform:scaleX(.72)}'
    body += '<g class="free">' + text(462, 120, 'free again', 14, '{ok}', weight=700, anchor='middle') + '</g>'
    css += '.free{animation-name:free}' + kf('free', ('0,45', 'opacity:0'), ('50,95', 'opacity:1'), ('100', 'opacity:0'))
    labels = [('Photo editor', 'not responding', 'Ask first', '{warn}'), ('Update helper', 'idle for hours', 'Safe to end', '{ok}'), ('lsass.exe', 'signs you in', 'Windows needs it', '{bad}')]
    for i, (name, what, verdict, colour) in enumerate(labels):
        y = 152 + i * 42
        body += f'<g class="l{i}">' + box(28, y, 524, 36, 9) + f'<circle cx="48" cy="{y + 18}" r="6" fill="{colour}"/>' + text(64, y + 23, name, 14, weight=600) + text(190, y + 23, what, 13, '{soft}') + text(536, y + 23, verdict, 13, colour, weight=700, anchor='end') + '</g>'
        at = 6 + i * 7
        css += f'.l{i}{{animation-name:l{i}}}' + kf(f'l{i}', (f'0,{at}', 'opacity:0;transform:translateX(-18px)'), (f'{at + 4},96', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    body += button(28, 284, 116, 'Quick clean', 'go') + text(162, 305, 'What Windows cannot run without is never ended.', 13, '{soft}')
    css += '.go{transform-origin:86px 300px;animation-name:go}' + kf('go', ('0,32', 'transform:none'), ('34', 'transform:scale(.92)'), ('36,100', 'transform:none'))
    picture('memory', W, H, body, css, 'Which program may I end?', 'Memory you can read, safe answers in colour, and leaks found by measuring.')


def rename():
    rows = [('IMG_4021.JPG', 'harbor-001.jpg'), ('IMG_4022.JPG', 'harbor-002.jpg'), ('photo (3).JPG', 'harbor-003.jpg'), ('DSC00017.JPG', 'harbor-004.jpg')]
    body, css = '', ''
    for i, (old, new) in enumerate(rows):
        y = 92 + i * 42
        body += box(28, y, 524, 36, 9) + page(42, y + 7, .62) + text(72, y + 23, old, 14, '{soft}', mono=True) + f'<path d="M262 {y + 18}h34m-8-7l8 7-8 7" fill="none" stroke="{{b}}" stroke-width="2.500" stroke-linecap="round" stroke-linejoin="round" class="a{i}"/>' + text(320, y + 23, new, 14.5, cls=f'n{i}', weight=700, mono=True) + tick(530, y + 18, 8, cls='done')
        at = 10 + i * 6
        css += f'.a{i},.n{i}{{animation-name:n{i}}}' + kf(f'n{i}', (f'0,{at}', 'opacity:0;transform:translateX(-26px)'), (f'{at + 5},95', 'opacity:1;transform:none'), ('100', 'opacity:0'))
    css += '.done{animation-name:done}' + kf('done', ('0,56', 'opacity:0'), ('60,92', 'opacity:1'), ('97,100', 'opacity:0'))
    body += button(28, 270, 110, 'Rename', 'go') + button(150, 270, 160, 'Undo last batch', '', False) + text(330, 291, 'Clashing names are found first.', 13, '{soft}')
    css += '.go{transform-origin:83px 286px;animation-name:go}' + kf('go', ('0,50', 'transform:none'), ('52', 'transform:scale(.92)'), ('54,100', 'transform:none'))
    picture('rename', W, H, body, css, 'A thousand files, one tidy pattern.', 'Eight kinds of rules, a live preview of every name, and undo for the whole batch.')


def flow():
    w, h = 1200, 300
    steps = [('Ask', '"Move Harbor to the new drive"', 'You or your assistant'), ('Look', 'Reads, changes nothing', 'Copies, paths, who uses it'), ('Plan', 'Every step written down', 'Before and after'), ('Approve', 'You press the button', 'Never the assistant'), ('Run', 'Each step checked first', 'Goes on after a power cut'), ('Undo', 'One press', 'Back as it was')]
    body, css = '', ''
    body += '<path d="M110 128H1090" stroke="{line}" stroke-width="4" stroke-linecap="round"/><path d="M110 127.500L1090 128.500" stroke="url(#g)" stroke-width="5" stroke-linecap="round" pathLength="100" class="run"/>'
    css += '.run{stroke-dasharray:100;animation-name:run}' + kf('run', ('0,4', 'stroke-dashoffset:100'), ('84,96', 'stroke-dashoffset:0'), ('100', 'stroke-dashoffset:100;opacity:0'))
    icons = ['<path d="M-13-9a5 5 0 0 1 5-5H8a5 5 0 0 1 5 5V2a5 5 0 0 1-5 5H-2l-7 7V7a4 4 0 0 1-4-4z"/>', '<circle r="9" cx="-3" cy="-3" fill="none" stroke-width="4" stroke="#ffffff"/><path d="M4 4l9 9" stroke="#ffffff" stroke-width="5" stroke-linecap="round"/>', '<path d="M-10-13H4l8 8v18h-22z"/><path d="M-5-2H7M-5 4H7" stroke="{b}" stroke-width="2.500"/>', '<path d="M-12 1l8 8 16-17" fill="none" stroke="#ffffff" stroke-width="5" stroke-linecap="round" stroke-linejoin="round"/>', '<path d="M-7-12L13 0-7 12z"/>', '<path d="M-3-12l-9 7 9 7v-5c8 0 11 3 12 9 4-9-2-14-12-14z"/>']
    for i, (name, line, small) in enumerate(steps):
        x = 110 + i * 196
        at = 4 + i * 16
        body += f'<g transform="translate({x} 128)"><circle r="34" fill="{{panel}}" stroke="{{line}}" stroke-width="3"/><g class="n{i}"><circle r="34" fill="url(#g)"/><circle r="34" fill="none" stroke="{{b}}" stroke-width="3" class="ring r{i} gone"/><g fill="#ffffff">{icons[i]}</g></g></g>'
        body += text(x, 194, name, 19, weight=700, anchor='middle') + text(x, 218, line, 13.2, anchor='middle') + text(x, 238, small, 12.5, '{soft}', anchor='middle')
        css += f'.n{i}{{animation-name:n{i}}}' + kf(f'n{i}', (f'0,{at}', 'opacity:0;transform:scale(.4)'), (f'{at + 3}', 'opacity:1;transform:scale(1.14)'), (f'{at + 5},96', 'opacity:1;transform:none'), ('100', 'opacity:0;transform:scale(.4)'))
        css += f'.r{i}{{animation-name:r{i}}}' + kf(f'r{i}', (f'0,{at + 2}', 'opacity:0;transform:none'), (f'{at + 3}', 'opacity:.9'), (f'{at + 11},100', 'opacity:0;transform:scale(1.8)'))
    css += '.ring{opacity:0}'
    body += text(600, 52, 'How a change happens', 24, weight=700, anchor='middle') + text(600, 276, 'An assistant can only propose. There is no button, tool or command for it to approve or run anything.', 14, '{soft}', anchor='middle')
    picture('flow', w, h, body, css, 'How a change happens', 'Ask, look, plan, you approve, each step is checked, undo.', 12, head=False)


def hero():
    w, h = 1200, 430
    body = '<text x="56" y="128" font-size="76" font-weight="800" letter-spacing="-2" fill="url(#shine)">Winhance-FS</text>'
    body += text(60, 176, 'Your files and projects, found and safe,', 26, weight=600) + text(60, 210, 'whatever letter the drive has today.', 26, weight=600)
    chips = ['Instant search', 'Preview and undo', 'Works offline', 'AI assistants can ask, never change']
    x = 60
    css = ''
    for i, chip in enumerate(chips):
        cw = 26 + len(chip) * 8.1
        if x + cw > 560:
            x = 60
        y = 244 if i < 3 else 290
        body += f'<g class="ch ch{i}">' + box(x, y, round(cw), 34, 17) + f'<circle cx="{x + 17}" cy="{y + 17}" r="4.500" fill="url(#g)"/>' + text(x + 28, y + 22, chip, 14.5, weight=600) + '</g>'
        css += f'.ch{i}{{animation-delay:{i * .5}s}}'
        x += round(cw) + 10
    css += '.ch{animation:chip 6s ease-in-out infinite}' + kf('chip', ('0,100', 'transform:none'), ('50', 'transform:translateY(-5px)'))
    body += text(60, 372, 'Windows 10 and 11  ·  fork of Winhance  ·  Rust engine, .NET 9 app, MCP server', 14.5, '{soft}')
    # the scene
    body += '<g transform="translate(650 56)">'
    body += '<path d="M118 190C118 120 250 150 250 78" fill="none" stroke="{line}" stroke-width="3"/><path d="M118 190C118 120 250 150 250 78" fill="none" stroke="url(#g)" stroke-width="4" stroke-linecap="round" pathLength="100" class="tie"/>'
    css += '.tie{stroke-dasharray:14 12;animation:tie 1.6s linear infinite}@keyframes tie{to{stroke-dashoffset:-26}}'
    body += '<g class="proj">' + box(130, 0, 240, 78, 18, stroke='{b}', extra='stroke-width="2"') + folder(150, 24, 1.05) + text(202, 35, 'Harbor', 18, weight=700) + '<g class="pa">' + text(202, 58, 'found at D:\\Harbor', 13.5, '{ok}', mono=True) + '</g><g class="pb">' + text(202, 58, 'found at E:\\Harbor', 13.5, '{ok}', mono=True) + '</g></g>'
    css += '.proj{animation:fl 7s ease-in-out infinite}' + kf('fl', ('50', 'transform:translateY(-7px)'))
    body += drive(8, 190, 220, 'Games SSD') + drive(272, 190, 220, 'Backup')
    letter = lambda cls, t: f'<g class="{cls}"><rect x="168" y="203" width="46" height="28" rx="8" fill="url(#g)"/>' + text(191, 223, t, 15, '#ffffff', weight=700, anchor='middle') + '</g>'
    body += letter('d', 'D:') + f'<g transform="translate(264 0)">{letter("e", "E:")}</g>'
    body += text(250, 306, 'Windows swaps the letters. Winhance-FS follows the drive.', 14.5, '{soft}', anchor='middle') + '</g>'
    css += '.d{transform:translateX(264px);animation-name:d}.e{transform:translateX(-264px);animation-name:e}.pa{opacity:0;animation-name:pa}.pb{animation-name:pb}'
    css += kf('d', ('0,34', 'transform:none'), ('41', 'transform:translate(132px,-34px) scale(1.1)'), ('48,88', 'transform:translateX(264px)'), ('94', 'transform:translate(132px,34px) scale(1.1)'), ('100', 'transform:none'))
    css += kf('e', ('0,34', 'transform:none'), ('41', 'transform:translate(-132px,34px) scale(1.1)'), ('48,88', 'transform:translateX(-264px)'), ('94', 'transform:translate(-132px,-34px) scale(1.1)'), ('100', 'transform:none'))
    css += kf('pa', ('0,44', 'opacity:1'), ('48,94', 'opacity:0'), ('98,100', 'opacity:1')) + kf('pb', ('0,44', 'opacity:0'), ('48,94', 'opacity:1'), ('98,100', 'opacity:0'))
    body = '<defs><linearGradient id="shine" x1="0" x2="1.600" gradientUnits="objectBoundingBox"><stop offset="0" stop-color="{a}"/><stop offset=".3" stop-color="{b}"/><stop offset=".6" stop-color="{c}"/><stop offset="1" stop-color="{a}"/><animateTransform attributeName="gradientTransform" type="translate" values="-.6 0;0 0;-.6 0" dur="9s" repeatCount="indefinite"/></linearGradient></defs>' + body
    picture('hero', w, h, body, css, 'Winhance-FS', 'Two drives swap their letters. The project Harbor is still found, because Winhance-FS knows the drive and not its letter.', 9, head=False)


if __name__ == '__main__':
    for draw in (hero, flow, drives, copies, repair, access, agents, assistants, storage, copy, search, evidence, ask, atlas, undelete, environment, memory, rename):
        draw()
    files = [f for f in sorted(os.listdir(HERE)) if f.endswith('.svg')]
    print(len(files), 'pictures,', sum(os.path.getsize(os.path.join(HERE, f)) for f in files) // 1024, 'KB')
