"""Makes the moving screen tours of the README from the screenshots in docs/images. Run it again after the screenshots were retaken.

    python docs/assets/readme/tours.py        # writes tour-projects-<look>.webp and tour-files-<look>.webp beside this file (needs Pillow)
"""
import os
import sys
from concurrent.futures import ProcessPoolExecutor

from PIL import Image, ImageDraw, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
IMAGES = os.path.join(HERE, '..', '..', 'images')
W, H, TOP = 1100, 700, 84
LOOKS = {'dark': dict(a=(11, 16, 27), b=(26, 32, 58), text=(234, 240, 251), soft=(159, 176, 203), line=(43, 58, 87)),
         'light': dict(a=(248, 250, 255), b=(226, 234, 250), text=(19, 26, 41), soft=(77, 93, 120), line=(196, 208, 228))}
BRAND = [(34, 211, 238), (167, 139, 250), (244, 114, 182)]
TOURS = {
    'projects': [('projects-assistants', 'Connect your AI assistants', 'One press. A broken connection is found and repaired.'),
                 ('projects-drives', 'Drives by what they are', 'The letter may change, the drive is still known.'),
                 ('projects-copies', 'Which copy holds work you would lose?', 'Commits, stashes and files that exist only once.'),
                 ('projects-paths', 'What still names the old folder', 'Now and after, with one press to fix it.'),
                 ('projects-access', 'Why will this file not save?', 'The cause in one sentence, and the next step.'),
                 ('projects-drive-care', 'Health, sockets, letters', 'What Windows logged, and what to try.'),
                 ('projects-storage', 'What can go, what is protected', 'Every row says why.'),
                 ('projects-repairs', 'Every step before it happens', 'You approve. Each step is checked. Undo.'),
                 ('projects-agents', 'Who works on what', 'All your coding agents and projects on one page.'),
                 ('projects-evidence', 'Which results still hold', 'Run only the tests that have to run again.')],
    'files': [('search', 'Search whole drives as you type', 'Millions of names, answered in milliseconds.'),
              ('inside-files', 'Search inside files', 'Documents, PDFs, and pictures with OCR on this PC.'),
              ('drive-atlas', 'Drive Atlas', 'Every drive as one bar, coloured by kind of file.'),
              ('space-map', 'Space map', 'See what fills a folder, and go into it.'),
              ('activity', 'Activity', 'What changed on your drives, and when.'),
              ('env-problems', 'Environment Doctor', 'PATH and variables: found, explained, repaired.'),
              ('memory-overview', 'Memory Cleaner', 'Where the memory is, live.'),
              ('memory-history', 'History and leaks', 'Leaks found by measuring, not by guessing.'),
              ('command-palette', 'Command palette', 'Ctrl+K reaches everything.')],
}


def font(size, bold):
    return ImageFont.truetype(os.path.join(os.environ.get('WINDIR', r'C:\Windows'), 'Fonts', 'segoeuib.ttf' if bold else 'segoeui.ttf'), size)


def blend(colours, t):
    at = min(int(t * (len(colours) - 1)), len(colours) - 2)
    f = t * (len(colours) - 1) - at
    return tuple(round(x + (y - x) * f) for x, y in zip(colours[at], colours[at + 1]))


def slide(name, look):
    """The screenshot as a window with round corners and a thin edge."""
    path = os.path.join(IMAGES, name + ('-dark' if look == 'dark' else '') + '.png')
    shot = Image.open(path).convert('RGB')
    width = W - 80
    shot = shot.resize((width, round(shot.height * width / shot.width)), Image.LANCZOS)
    room = H - TOP - 34
    if shot.height > room:
        shot = shot.crop((0, 0, width, room))
    mask = Image.new('L', (shot.width * 3, shot.height * 3))
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, mask.width - 1, mask.height - 1), 42, fill=255)
    mask = mask.resize(shot.size, Image.LANCZOS)
    ImageDraw.Draw(shot).rounded_rectangle((0, 0, shot.width - 1, shot.height - 1), 14, outline=LOOKS[look]['line'], width=2)
    return shot, mask


def ground(look):
    c = LOOKS[look]
    small = Image.new('RGB', (32, 32))
    small.putdata([tuple(round(p + (q - p) * (x + y) / 62) for p, q in zip(c['a'], c['b'])) for y in range(32) for x in range(32)])
    return small.resize((W, H), Image.BICUBIC)


def draw(tour, look):
    steps, c, back = TOURS[tour], LOOKS[look], ground(look)
    shots = [slide(name, look) for name, _, _ in steps]
    frames, times = [], []

    def scene(at, moved, ms):
        """moved: 0 the slide stands, up to 1 the next one stands."""
        frame = back.copy()
        soft = moved * moved * (3 - 2 * moved)
        for index, part in ((at, -soft), ((at + 1) % len(steps), 1 - soft)):
            if moved == 0 and index != at:
                continue
            shot, mask = shots[index]
            seen = max(0, 1 - abs(part) * 1.7)
            frame.paste(shot, (40 + round(part * 260), TOP + max(0, (H - TOP - 34 - shot.height) // 3)), mask.point(lambda v, k=seen: round(v * k)))
        pen = ImageDraw.Draw(frame)
        shown = at if moved < .5 else (at + 1) % len(steps)
        pen.text((40, 14), steps[shown][1], font=font(27, True), fill=c['text'])
        pen.text((40, 48), steps[shown][2], font=font(17, False), fill=c['soft'])
        width = 26
        for i in range(len(steps)):
            x = W - 40 - (len(steps) - i) * (width + 6)
            pen.rounded_rectangle((x, 38, x + width, 43), 2, fill=blend(BRAND, i / (len(steps) - 1)) if i <= shown else c['line'])
        frames.append(frame)
        times.append(ms)

    for at in range(len(steps)):
        scene(at, 0, 2600)
        for part in range(1, 8):
            scene(at, part / 8, 45)
    out = os.path.join(HERE, f'tour-{tour}-{look}.webp')
    frames[0].save(out, save_all=True, append_images=frames[1:], duration=times, loop=0, quality=74, method=4)
    return f'{os.path.basename(out)} {os.path.getsize(out) // 1024} KB, {len(frames)} frames'


if __name__ == '__main__':
    jobs = [(tour, look) for tour in TOURS for look in LOOKS]
    with ProcessPoolExecutor(4) as pool:
        for line in pool.map(draw, *zip(*jobs)):
            print(line)
    sys.exit(0)
