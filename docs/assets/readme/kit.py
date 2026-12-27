"""The drawing kit of the README's animated scenes (scenes_*.py use it; build.py writes the files).

Plain SVG with CSS animations: no script, no font or file from elsewhere, because GitHub shows them as pictures. Every scene is one loop.
On the left it says what the feature is and which step is playing; on the right the mechanism runs. Without animation (a reader who asked
their system for less motion) a scene shows its finished state: parts that belong only to the way there are marked `gone`.

Colours are written as $name and filled in for the dark and the light picture.
"""
import os
import re
from functools import lru_cache

HERE = os.path.dirname(os.path.abspath(__file__))
W, H = 1280, 600
VX, VY, VW, VH = 510, 40, 730, 520  # where the mechanism is drawn; scenes use 0..VW, 0..VH

THEMES = {
    'dark': dict(bg='#090a0f', bg2='#0e1017', card='#151821', card2='#1b1f2b', sunk='#0c0e14', line='#262b39', edge='#ffffff', edgeo='.16', text='#f4f6fb', soft='#9aa3b8', faint='#5c6478',
                 ok='#34d399', warn='#fbbf24', bad='#fb7185', shade='#000000', shadeo='.55', ink='#0a0c12', dot='#ffffff', doto='.10', glow='.30', white='#ffffff', side='#000000'),
    'light': dict(bg='#ffffff', bg2='#f4f6fb', card='#ffffff', card2='#f3f5fa', sunk='#eef1f7', line='#d9deea', edge='#ffffff', edgeo='.9', text='#10131c', soft='#545d72', faint='#98a1b5',
                  ok='#0a8f5b', warn='#a86200', bad='#d0244f', shade='#2a3558', shadeo='.17', ink='#ffffff', dot='#1b2440', doto='.12', glow='.20', white='#ffffff', side='#1a2036'),
}
# area: (dark a, dark b, light a, light b) - the area colours of the app itself
AREAS = {
    'find': ('#38bdf8', '#818cf8', '#0277b5', '#4f46e5'),
    'tidy': ('#a78bfa', '#e879f9', '#6d3fe0', '#b21fc9'),
    'space': ('#fbbf24', '#fb7a4b', '#a86200', '#d2451e'),
    'system': ('#2dd4bf', '#38bdf8', '#0b7f73', '#0277b5'),
    'safe': ('#fb7185', '#c084fc', '#d0244f', '#8b3fd6'),
    'projects': ('#7c9cff', '#5eead4', '#3557d6', '#0b7f73'),
    'ai': ('#ff9466', '#f472b6', '#c2491a', '#c2287a'),
    'windows': ('#60a5fa', '#22d3ee', '#1f63cf', '#0b7a94'),
}
KINDS = {'doc': '#5b8def', 'pdf': '#f0616d', 'jpg': '#2fb6a3', 'png': '#2fb6a3', 'mp4': '#d06ae8', 'mp3': '#e8842f', 'zip': '#d6a021', 'code': '#6d7ff2', 'exe': '#64748b', 'blend': '#ea7f2c', 'xls': '#2f9e62',
         'txt': '#7b8794', 'iso': '#8a6fe8', 'gguf': '#e0569b', 'py': '#3f8fd2', 'cs': '#7c5fe0', 'json': '#c9962a', 'md': '#5f7fa8', '?': '#64748b'}
SANS = "'Segoe UI Variable Display','Segoe UI',system-ui,-apple-system,'SF Pro Display',Inter,'Helvetica Neue',Arial,sans-serif"
MONO = "'Cascadia Code','Cascadia Mono',Consolas,'SFMono-Regular',Menlo,monospace"


@lru_cache(None)
def _font(size, bold, mono):
    from PIL import ImageFont
    name = ('consolab.ttf' if bold else 'consola.ttf') if mono else ('seguisb.ttf' if bold else 'segoeui.ttf')
    return ImageFont.truetype(os.path.join(os.environ.get('WINDIR', r'C:\Windows'), 'Fonts', name), int(size * 10))


def width(s, size, weight=400, mono=False):
    return _font(size, weight >= 600, mono).getlength(s) / 10 * (1.07 if mono else 1.0)


def wrap(s, size, w, weight=400):
    lines, line = [], ''
    for word in s.split():
        if line and width(line + ' ' + word, size, weight) > w:
            lines.append(line)
            line = word
        else:
            line = (line + ' ' + word).strip()
    return lines + [line]


def esc(s):
    return s.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')


def n(v):
    return f'{v:.2f}'.rstrip('0').rstrip('.')


# ---------------------------------------------------------------- shapes

def t(x, y, s, size=16, fill='$text', weight=400, anchor='start', mono=False, spacing=0, extra=''):
    return (f'<text x="{n(x)}" y="{n(y)}" font-size="{size}" fill="{fill}"' + (f' font-weight="{weight}"' if weight != 400 else '') + (f' text-anchor="{anchor}"' if anchor != 'start' else '')
            + (' class="m"' if mono else '') + (f' letter-spacing="{spacing}"' if spacing else '') + f' {extra}>{esc(s)}</text>')


def r(x, y, w, h, rx=12, fill='$card', stroke='none', sw=1, op=None, extra=''):
    return f'<rect x="{n(x)}" y="{n(y)}" width="{n(w)}" height="{n(h)}" rx="{rx}" fill="{fill}"' + (f' stroke="{stroke}" stroke-width="{sw}"' if stroke != 'none' else '') + (f' fill-opacity="{op}"' if op is not None else '') + f' {extra}/>'


def c(x, y, rad, fill='$a', op=None, stroke='none', sw=2):
    return f'<circle cx="{n(x)}" cy="{n(y)}" r="{n(rad)}" fill="{fill}"' + (f' fill-opacity="{op}"' if op is not None else '') + (f' stroke="{stroke}" stroke-width="{sw}"' if stroke != 'none' else '') + '/>'


def p(d, stroke='$line', sw=2, fill='none', extra=''):
    return f'<path d="{d}" fill="{fill}" stroke="{stroke}" stroke-width="{sw}" stroke-linecap="round" stroke-linejoin="round" {extra}/>'


def at(x, y, svg, s=1):
    return f'<g transform="translate({n(x)} {n(y)})' + (f' scale({n(s)})' if s != 1 else '') + f'">{svg}</g>'


def glass(x, y, w, h, rx=16, tint=None, op='.10'):
    """A panel that floats: soft shadow, a lit upper edge, optional tint."""
    return (f'<rect x="{n(x)}" y="{n(y + h * .06)}" width="{n(w)}" height="{n(h)}" rx="{rx}" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>' + r(x, y, w, h, rx, '$card')
            + (r(x, y, w, h, rx, tint, op=op) if tint else '') + f'<rect x="{n(x + .5)}" y="{n(y + .5)}" width="{n(w - 1)}" height="{n(h - 1)}" rx="{rx}" fill="none" stroke="$line"/>'
            + f'<rect x="{n(x + .5)}" y="{n(y + .5)}" width="{n(w - 1)}" height="{n(h - 1)}" rx="{rx}" fill="none" stroke="url(#edge)"/>')


def win(x, y, w, h, title, icon=True):
    """An app window."""
    out = glass(x, y, w, h, 16)
    out += (r(x + 18, y + 15, 14, 14, 4, 'url(#g)') if icon else '') + t(x + (42 if icon else 20), y + 27, title, 14.5, '$soft', 600)
    out += p(f'M{x + w - 84} {y + 22}h11M{x + w - 56} {y + 17}h10v10h-10zM{x + w - 28} {y + 17}l10 10m0-10l-10 10', '$faint', 1.4)
    return out + p(f'M{x} {y + 44}h{w}', '$line', 1)


def pill(x, y, s, colour='$a', size=15, solid=False, anchor='start', dot=False):
    w = width(s, size, 600) + 24 + (14 if dot else 0)
    x = x - w if anchor == 'end' else x - w / 2 if anchor == 'middle' else x
    h = size + 14
    return r(x, y, w, h, h / 2, colour, op=None if solid else '.16') + (c(x + 15, y + h / 2, 4, colour) if dot else '') + t(x + 12 + (14 if dot else 0), y + h / 2 + size * .35, s, size, '$ink' if solid else colour, 600)


def ficon(x, y, kind='doc', s=1.0, label=None):
    """A file, coloured by kind."""
    col = KINDS.get(kind, '#64748b')
    lab = label if label is not None else ('' if kind == '?' else kind.upper())
    return at(x, y, f'<path d="M0 7a7 7 0 0 1 7-7h17l14 14v27a7 7 0 0 1-7 7H7a7 7 0 0 1-7-7z" fill="{col}"/><path d="M24 0l14 14H29a5 5 0 0 1-5-5z" fill="#fff" fill-opacity=".45"/>'
              + (t(19, 37, lab, 11 if len(lab) < 5 else 9, '#fff', 700, 'middle') if lab else p('M12 28h14M12 35h9', '#fff', 2.4)), s)


def fold(x, y, s=1.0, col='$a'):
    return at(x, y, f'<path d="M0 8a7 7 0 0 1 7-7h13l7 7h26a7 7 0 0 1 7 7v26a7 7 0 0 1-7 7H7a7 7 0 0 1-7-7z" fill="{col}" fill-opacity=".62"/><path d="M0 20a6 6 0 0 1 6-6h48a6 6 0 0 1 6 6v21a7 7 0 0 1-7 7H7a7 7 0 0 1-7-7z" fill="{col}"/><path d="M4 15.500h52" stroke="#fff" stroke-opacity=".4" stroke-width="1.500" stroke-linecap="round"/>', s)


def check(x, y, rad=11, col='$ok'):
    return c(x, y, rad, col) + p(f'M{n(x - rad * .44)} {n(y + rad * .04)}l{n(rad * .32)} {n(rad * .34)}l{n(rad * .56)} {n(-rad * .68)}', '$ink', n(rad * .22))


def cross(x, y, rad=11, col='$bad'):
    k = rad * .34
    return c(x, y, rad, col) + p(f'M{n(x - k)} {n(y - k)}l{n(2 * k)} {n(2 * k)}m0 {n(-2 * k)}l{n(-2 * k)} {n(2 * k)}', '$ink', n(rad * .22))


def alert(x, y, rad=11, col='$warn'):
    return c(x, y, rad, col) + p(f'M{n(x)} {n(y - rad * .45)}v{n(rad * .5)}M{n(x)} {n(y + rad * .45)}v.1', '$ink', n(rad * .24))


def lens(x, y, rad=9, col='$a', sw=3):
    return p(f'M{n(x + rad * .72)} {n(y + rad * .72)}l{n(rad * .75)} {n(rad * .75)}', col, sw) + c(x, y, rad, 'none', stroke=col, sw=sw)


def button(x, y, w, s, main=True, h=40):
    return r(x, y, w, h, 11, 'url(#g)' if main else '$card2', 'none' if main else '$line') + (r(x + 1, y + 1, w - 2, h / 2, 10, '#fff', op='.14') if main else '') + t(x + w / 2, y + h / 2 + 5.5, s, 15.5, '$ink' if main else '$text', 600, 'middle')


# ---------------------------------------------------------------- isometric

def iso(x, y, z=0):
    return (x - y) * .866, (x + y) * .5 - z


def poly(points, fill, op=None, extra=''):
    return f'<path d="M{"L".join(f"{n(px)} {n(py)}" for px, py in points)}z" fill="{fill}" stroke="{fill}" stroke-width="2" stroke-linejoin="round"' + (f' opacity="{op}"' if op is not None else '') + f' {extra}/>'


def prism(x, y, w, d, h, col='$card2', z=0, top=None):
    """A block standing at x, y on the isometric floor: top lit, two shaded sides."""
    tp = [iso(x, y, z + h), iso(x + w, y, z + h), iso(x + w, y + d, z + h), iso(x, y + d, z + h)]
    lf = [iso(x, y + d, z + h), iso(x + w, y + d, z + h), iso(x + w, y + d, z), iso(x, y + d, z)]
    rt = [iso(x + w, y, z + h), iso(x + w, y + d, z + h), iso(x + w, y + d, z), iso(x + w, y, z)]
    out = ''
    if h:
        out += poly(lf, col) + poly(lf, '$side', '.28') + poly(rt, col) + poly(rt, '$side', '.48')
    return out + poly(tp, top or col) + f'<path d="M{"L".join(f"{n(a)} {n(b)}" for a, b in (tp[3], tp[0], tp[1]))}" fill="none" stroke="#fff" stroke-opacity=".28" stroke-width="1.200"/>'


def isotext(x, y, z, s, size, fill='$text', weight=700, anchor='middle'):
    px, py = iso(x, y, z)
    return f'<g transform="matrix(.866 .5 -.866 .5 {n(px)} {n(py)})">' + t(0, size * .35, s, size, fill, weight, anchor) + '</g>'


def ssd(name='', letter='', col='$card2', w=170, d=112, h=20):
    """A drive lying on the floor; its middle is at 0, 0."""
    x, y = -w / 2, -d / 2
    out = '<g>' + f'<ellipse cx="0" cy="{n(h * .7 + 8)}" rx="{n((w + d) * .43)}" ry="{n((w + d) * .22)}" fill="$shade" fill-opacity="$shadeo" filter="url(#sh)"/>' + prism(x, y, w, d, h, col)
    out += prism(x + 14, y + 12, w - 28, d - 24, 0, '$card', h)
    lx, ly = iso(x + w - 22, y + d - 3, h - 9)
    out += f'<circle class="led" cx="{n(lx)}" cy="{n(ly)}" r="3" fill="$ok"/>'
    if name:
        out += isotext(0, 12 if letter else 0, h, name, 17)
    if letter:
        out += isotext(0, -16, h, letter, 30, '$a', 800)
    return out + '</g>'


# ---------------------------------------------------------------- the scene

class Scene:
    def __init__(self, name, area, eyebrow, title, say, steps, alt, seconds=13):
        self.name, self.area, self.eyebrow, self.title, self.say, self.steps, self.alt, self.seconds = name, area, eyebrow, title, say, steps, alt, seconds
        self.body, self.css, self.defs, self.k = [], [], [], 0

    def add(self, *svg):
        self.body += svg
        return self

    def kf(self, stops):
        return ''.join(','.join(f'{n(float(q))}%' for q in str(a).split(',')) + '{' + css + '}' for a, css in stops)

    # Everything that moves goes through here: one class, one @keyframes.
    def a(self, svg, *stops, gone=False, origin='center', ease=None, rest='', dur=None, delay=None, spin=False):
        self.k += 1
        k = f'x{self.k}'
        rule = f'.{k}{{animation-name:{k}' + (f';animation-duration:{dur}s' if dur else '') + (f';animation-delay:{delay}s' if delay is not None else '') + (f';animation-timing-function:{ease}' if ease else '') + (f';{rest}' if rest else '')
        if any('scale' in s or 'rotate' in s for _, s in stops):
            rule += f';transform-box:fill-box;transform-origin:{origin}'
        self.css.append(rule + '}' + f'@keyframes {k}{{{self.kf(stops)}}}')
        return f'<g class="{k}{" gone" if gone else ""}">{svg}</g>'

    def show(self, svg, t0, t1=97, fx='up', d=3.5, gone=False, dist=16):
        """In at t0, out at t1 (percent of the loop)."""
        off = {'up': f'translateY({dist}px)', 'down': f'translateY(-{dist}px)', 'left': f'translateX({dist}px)', 'right': f'translateX(-{dist}px)', 'pop': 'scale(.7)', 'fade': 'none', 'big': 'scale(1.35)'}[fx]
        inn = f'opacity:0;transform:{off}'
        stops = [(f'0,{n(t0)}' if t0 > 0 else '0', inn), (f'{n(min(t0 + d, t1))},{n(t1)}', 'opacity:1;transform:none')]
        stops += [(f'{n(min(t1 + 2.5, 100))},100' if t1 + 2.5 < 100 else '100', 'opacity:0;transform:none')]
        return self.a(svg, *stops, gone=gone)

    def swap(self, before, after, at_, t1=97):
        """One thing becomes another."""
        return self.a(before, (f'0,{at_}', 'opacity:1'), (f'{at_ + 1.5},{t1}', 'opacity:0'), ('100', 'opacity:1'), gone=True) + self.a(after, (f'0,{at_}', 'opacity:0'), (f'{at_ + 1.5},{t1}', 'opacity:1'), ('100', 'opacity:0'))

    def move(self, svg, *pts, gone=True, vis=None, ease=None):
        """pts: (percent, x, y[, scale]). vis: (from, to) when it can be seen at all."""
        t0, t1 = vis or (0, 100)
        times = sorted({q[0] for q in pts} | ({0, t0, min(t0 + 1.5, 100), max(t1 - 1.5, 0), t1, 100} if vis else {0, 100}))
        stops = []
        for q in times:
            lo = max([k for k in pts if k[0] <= q], key=lambda k: k[0], default=pts[0])
            hi = min([k for k in pts if k[0] >= q], key=lambda k: k[0], default=pts[-1])
            f = 0 if hi[0] == lo[0] else (q - lo[0]) / (hi[0] - lo[0])
            g = f * f * (3 - 2 * f)
            v = [a + (b - a) * g for a, b in zip((lo + (1,))[1:4], (hi + (1,))[1:4])]
            css = f'transform:translate({n(v[0])}px,{n(v[1])}px)' + (f' scale({n(v[2])})' if abs(v[2] - 1) > .001 or any(len(k) > 3 for k in pts) else '')
            if vis:
                css += ';opacity:' + ('1' if t0 + 1.4 <= q <= t1 - 1.4 or (t0 == 0 and q <= t1 - 1.4) or (t1 == 100 and q >= t0 + 1.4) else '0')
            stops.append((n(q), css))
        last = pts[-1]
        self.k += 1
        k = f'x{self.k}'
        self.css.append(f'.{k}{{animation-name:{k};transform:translate({n(last[1])}px,{n(last[2])}px)' + (f' scale({last[3]})' if len(last) > 3 else '') + (f';animation-timing-function:{ease}' if ease else '') + f'}}@keyframes {k}{{{self.kf(stops)}}}')
        return f'<g class="{k}{" gone" if gone else ""}">{svg}</g>'

    def grow(self, svg, t0, t1, frm=0, axis='X', origin='left', end=97, hold=True):
        return self.a(svg, (f'0,{t0}' if t0 else '0', f'transform:scale{axis}({frm})'), (f'{t1},{end}', f'transform:scale{axis}(1)'), ('100', f'transform:scale{axis}({frm})'), origin=origin)

    def draw(self, d, t0, t1, stroke='$a', sw=3, end=97, glow=True):
        """A line that draws itself."""
        line = f'<path d="{d}" fill="none" stroke="{stroke}" stroke-width="{sw}" stroke-linecap="round" stroke-linejoin="round" pathLength="100" stroke-dasharray="100 200"/>'
        inner = (f'<path d="{d}" fill="none" stroke="{stroke}" stroke-width="{sw * 3}" stroke-linecap="round" stroke-linejoin="round" stroke-opacity=".16" pathLength="100" stroke-dasharray="100 200"/>' if glow else '') + line
        return self.a(inner, (f'0,{t0}' if t0 else '0', 'stroke-dashoffset:101;opacity:0'), (n(t0 + .4), 'opacity:1'), (f'{t1},{end}', 'stroke-dashoffset:0;opacity:1'), ('100', 'stroke-dashoffset:0;opacity:0'))

    def flow(self, d, col='$a', dur=2.2, dash=9, sw=3, base=True, vis=None, delay=0):
        """Light that runs along a line without end."""
        out = p(d, '$line', sw) if base else ''
        lit = ''.join(f'<path class="fl" d="{d}" fill="none" stroke="{col}" stroke-width="{w}" stroke-opacity="{o}" stroke-linecap="round" pathLength="100" stroke-dasharray="{dash} {100 - dash}" style="animation-duration:{dur}s;animation-delay:-{delay}s"/>' for w, o in ((sw * 3.4, .22), (sw, 1)))
        return out + (self.a(lit, (f'0,{vis[0]}', 'opacity:0'), (f'{vis[0] + 2},{vis[1]}', 'opacity:1'), (f'{vis[1] + 2},100', 'opacity:0'), gone=True) if vis else lit)

    def type(self, x, y, s, t0, t1, size=20, fill='$text', weight=600, end=97):
        """Typed letter by letter, with a caret."""
        cw, out = size * .59, ''
        for i, ch in enumerate(s):
            if ch != ' ':
                q = t0 + (t1 - t0) * i / len(s)
                out += self.a(t(x + i * cw, y, ch, size, fill, weight, mono=True), (f'0,{n(q)}', 'opacity:0'), (f'{n(q + .1)},{end}', 'opacity:1'), ('100', 'opacity:0'))
        steps = [(n(t0 + (t1 - t0) * i / 8), f'transform:translateX({n(len(s) * cw * i / 8)}px)') for i in range(9)]
        return out + self.a(r(x + 2, y - size * .82, 2.5, size * 1.08, 1, '$a', extra='class="caret"'), ('0', 'transform:translateX(0)'), *steps, ('100', f'transform:translateX({n(len(s) * cw)}px)'), ease='linear', rest=f'transform:translateX({n(len(s) * cw)}px)')

    def count(self, x, y, values, t0, t1, size=40, fill='$text', weight=700, anchor='start', end=97):
        """A number that runs up (or down) to its last value."""
        out, m = '', len(values)
        for i, v in enumerate(values):
            a0, a1 = t0 + (t1 - t0) * i / m, t0 + (t1 - t0) * (i + 1) / m
            stops = [] if i == 0 else [(f'0,{n(a0)}', 'opacity:0')]
            stops += [(f'{"0," if i == 0 else ""}{n(a0 + .05)}', 'opacity:1')]
            stops += [(f'{n(a1)}', 'opacity:1'), (f'{n(a1 + .05)},100', 'opacity:0')] if i < m - 1 else [(f'{end}', 'opacity:1'), (f'{n(end + .1)},100', 'opacity:0')]
            out += self.a(t(x, y, v, size, fill, weight, anchor, spacing=-size * .02), *stops, gone=i < m - 1, ease='step-end')
        return out

    def press(self, svg, *when):
        stops = [('0', 'transform:none')]
        for q in when:
            stops += [(n(q - 1), 'transform:none'), (n(q), 'transform:scale(.94)'), (n(q + 1.5), 'transform:none')]
        return self.a(svg, *stops, ('100', 'transform:none'))

    def cursor(self, *pts, clicks=(), vis=(3, 97)):
        """A mouse pointer; clicks make a ring."""
        arrow = '<path d="M0 0v21l5.500-4.600 3.800 8.600 4-1.800-3.800-8.400 7.200-.7z" fill="$text" stroke="$bg" stroke-width="1.800" stroke-linejoin="round"/>'
        rings = ''.join(self.a(c(1, 1, 17, 'none', stroke='$a', sw=3), (f'0,{n(q)}', 'opacity:0;transform:scale(.2)'), (n(q + .3), 'opacity:1;transform:scale(.3)'), (n(q + 4), 'opacity:0;transform:scale(1.5)'), ('100', 'opacity:0'), gone=True) for q in clicks)
        return self.move(rings + arrow, *pts, vis=vis)

    def key(self, x, y, s, when=(), w=None):
        """A key cap that is pressed."""
        w = w or max(52, width(s, 17, 600) + 30)
        cap = r(x, y, w, 46, 11, '$card2', '$line') + r(x + 4, y + 2, w - 8, 37, 9, '$card', '$line') + t(x + w / 2, y + 27, s, 17, '$text', 600, 'middle')
        lit = r(x + 4, y + 2, w - 8, 37, 9, 'url(#g)') + t(x + w / 2, y + 27, s, 17, '$ink', 700, 'middle')
        stops, on = [('0', 'transform:none')], [('0', 'opacity:0')]
        for q in when:
            stops += [(n(q - .8), 'transform:none'), (f'{n(q)},{n(q + 2)}', 'transform:translateY(5px)'), (n(q + 3.2), 'transform:none')]
            on += [(n(q - .8), 'opacity:0'), (f'{n(q)},{n(q + 2)}', 'opacity:1'), (n(q + 3.4), 'opacity:0')]
        return r(x, y + 5, w, 48, 11, '$shade', op='.35') + self.a(cap + self.a(lit, *on, ('100', 'opacity:0'), gone=True), *stops, ('100', 'transform:none'))

    def rise(self, x, y, w, d, h, col, t0, t1, end=97, label='', size=14):
        """A block that grows out of the floor."""
        self.k += 1
        cid = f'c{self.k}'
        pts = [iso(x, y + d), iso(x + w, y + d), iso(x + w, y)]
        self.defs.append(f'<clipPath id="{cid}"><path d="M{n(pts[0][0] - 2)} -900L{n(pts[0][0] - 2)} {n(pts[0][1])}L{n(pts[1][0])} {n(pts[1][1] + 1.5)}L{n(pts[2][0] + 2)} {n(pts[2][1])}L{n(pts[2][0] + 2)} -900z"/></clipPath>')
        block = prism(x, y, w, d, h, col) + (isotext(x + w / 2, y + d / 2, h, label, size, '#ffffff') if label else '')
        return f'<g clip-path="url(#{cid})">' + self.a(block, (f'0,{t0}' if t0 else '0', f'transform:translateY({n(h + 4)}px)'), (f'{t1},{end}', 'transform:none'), ('100', f'transform:translateY({n(h + 4)}px)'), ease='cubic-bezier(.2,.9,.25,1)') + '</g>'

    # ------------------------------------------------------------ out

    def left(self):
        out = c(62, 79, 5, 'url(#g)') + c(62, 79, 11, '$a', '.18') + t(82, 85, self.eyebrow, 16, '$a', 600)
        y = 85
        for line in wrap(self.title, 37, 410, 700):
            y += 45
            out += t(56, y, line, 37, '$text', 700, spacing=-.9)
        y += 9
        for line in wrap(self.say, 17, 400):
            y += 25
            out += t(56, y, line, 17, '$soft')
        count = len(self.steps)
        y0, gap = max(y + 40, 560 - count * 76), 76
        assert y0 + count * gap <= 582, (self.name, 'the text on the left is too long', y0)
        for i, (head, line) in enumerate(self.steps):
            top, a0, a1 = y0 + i * gap, 96 * i / count, 96 * (i + 1) / count
            rows = wrap(line, 15, 372)
            assert len(rows) <= 2, (self.name, line)
            words = t(78, top + 15, head, 17, '$text', 600) + ''.join(t(78, top + 36 + 19 * j, row, 15, '$soft') for j, row in enumerate(rows))
            stops = ([('0', 'opacity:1')] if i == 0 else [(f'0,{n(a0 - 1)}', 'opacity:.52')]) + [(f'{n(a0 + 1)},{n(a1 - 1)}', 'opacity:1')] + [(f'{n(a1 + 1)},100', 'opacity:.52')]
            out += self.a(words, *stops)
            out += r(56, top, 4, 58, 2, '$line') + self.a(r(56, top, 4, 58, 2, 'url(#gv)'), (f'0,{n(a0)}' if i else '0', 'transform:scaleY(0)'), (f'{n(a1)},98', 'transform:scaleY(1)'), ('100', 'transform:scaleY(0)'), origin='top', ease='linear')
        return out

    def svg(self, theme, w=W, h=H, frame=True):
        cols = dict(THEMES[theme])
        da, db, la, lb = AREAS[self.area]
        cols['a'], cols['b'] = (da, db) if theme == 'dark' else (la, lb)
        inner = (self.left() + at(VX, VY, ''.join(self.body))) if frame else ''.join(self.body)
        cx, cy = (VX + VW * .5, h * .52) if frame else (w * .5, h * .55)
        out = f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {w} {h}" width="{w}" height="{h}" role="img" aria-labelledby="t d" font-family="{SANS}">
<title id="t">{esc(self.title)}</title><desc id="d">{esc(self.alt)}</desc>
<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop stop-color="$a"/><stop offset="1" stop-color="$b"/></linearGradient><linearGradient id="gv" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$a"/><stop offset="1" stop-color="$b"/></linearGradient>
<linearGradient id="edge" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$edge" stop-opacity="$edgeo"/><stop offset=".4" stop-color="$edge" stop-opacity="0"/></linearGradient>
<linearGradient id="bg" x1="0" y1="0" x2="0" y2="1"><stop stop-color="$bg2"/><stop offset="1" stop-color="$bg"/></linearGradient>
<radialGradient id="lamp"><stop stop-color="$a" stop-opacity="$glow"/><stop offset=".55" stop-color="$b" stop-opacity=".07"/><stop offset="1" stop-color="$b" stop-opacity="0"/></radialGradient>
<radialGradient id="fade"><stop stop-color="#fff"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></radialGradient>
<pattern id="dots" width="26" height="26" patternUnits="userSpaceOnUse"><circle cx="2" cy="2" r="1.200" fill="$dot" fill-opacity="$doto"/></pattern>
<mask id="mask"><ellipse cx="{n(cx)}" cy="{n(cy)}" rx="{n(w * .42)}" ry="{n(h * .62)}" fill="url(#fade)"/></mask>
<filter id="sh" x="-30%" y="-30%" width="160%" height="170%"><feGaussianBlur stdDeviation="15"/></filter><filter id="blur" x="-60%" y="-60%" width="220%" height="220%"><feGaussianBlur stdDeviation="9"/></filter>
<clipPath id="card"><rect width="{w}" height="{h}" rx="28"/></clipPath>{''.join(self.defs)}</defs>
<style>*{{animation:0s cubic-bezier(.4,0,.2,1) infinite}}[class^=x]{{animation-duration:{self.seconds}s}}.m{{font-family:{MONO}}}
.led{{animation:led 2.4s infinite}}@keyframes led{{50%{{opacity:.25}}}}.caret{{animation:led 1s steps(2) infinite}}.fl{{animation-name:fl;animation-timing-function:linear}}@keyframes fl{{from{{stroke-dashoffset:100}}to{{stroke-dashoffset:0}}}}
.lamp{{animation:lamp 9s ease-in-out infinite alternate;transform-box:fill-box;transform-origin:center}}@keyframes lamp{{from{{transform:scale(.92)}}to{{transform:scale(1.1)}}}}
{''.join(self.css)}
@media (prefers-reduced-motion:reduce){{*{{animation:none!important}}.gone{{opacity:0}}}}</style>
<g clip-path="url(#card)"><rect width="{w}" height="{h}" fill="url(#bg)"/><rect width="{w}" height="{h}" fill="url(#dots)" mask="url(#mask)"/><ellipse class="lamp" cx="{n(cx)}" cy="{n(cy)}" rx="{n(w * .36)}" ry="{n(h * .52)}" fill="url(#lamp)"/>
{inner}</g><rect x=".5" y=".5" width="{w - 1}" height="{h - 1}" rx="27.500" fill="none" stroke="$line"/></svg>
'''
        return re.sub(r'\$([a-z][a-z0-9]*)', lambda m: cols[m.group(1)], out)

    def write(self, **kw):
        css, k = list(self.css), self.k
        for theme in THEMES:
            self.css, self.k = list(css), k  # the left side adds its own rules each time
            with open(os.path.join(HERE, f'{self.name}-{theme}.svg'), 'w', encoding='utf-8', newline='\n') as fh:
                fh.write(self.svg(theme, **kw))
