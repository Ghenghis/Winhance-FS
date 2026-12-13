"""2.3.2 colour coding (docs/COLOURS.md), on the real app.

For each theme (dark, light) and colour coding (Stock, Dark, Color) the app is started with WINHANCE_THEME and
WINHANCE_COLORS (nothing is saved to the user's settings). Then each page and each File Manager tab is opened, and the
app's own audit (Ctrl+Alt+Shift+L, WINHANCE_LAYOUT_AUDIT) lists the colour of every navigation icon and side bar, every
tab icon and underline, and the header icon, read from the live window. They are compared with the catalog
(ColorCatalog.cs, read here so the two cannot drift), and no icon may read below 3:1. A screenshot of each is kept.
"""
import os
import re
import time

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
CATALOG = os.path.join(REPO, 'src', 'Winhance.WPF', 'Features', 'Common', 'Resources', 'Theme', 'ColorCatalog.cs')
THEME = os.path.join(REPO, 'src', 'Winhance.WPF', 'Features', 'Common', 'Resources', 'Theme', 'ThemeManager.cs')

NAV = {  # accessible name -> area
    'Software & Apps': 'SoftwareApps', 'Optimize': 'Optimize', 'Customize': 'Customize', 'File Manager': 'Find',
    'Automatic': 'Automatic', 'Advanced  Tools': 'SystemTools', 'Settings': 'Settings', 'More': 'Settings',
}
PAGES = ['Software & Apps', 'Optimize', 'Customize', 'Automatic', 'Settings', 'File Manager']
HEADERS = {'Software & Apps': 'PackageVariant', 'Optimize': 'RocketLaunch', 'Customize': 'Palette', 'File Manager': 'FolderMultiple'}
TABS = {  # tab (as the harness selects it) -> (accessible name, family)
    'File Browser': ('File Browser', 'Find'), 'Search': ('Search', 'Find'), 'Activity': ('Activity', 'Find'),
    'Batch Rename': ('Batch Rename', 'Organize'), 'Smart Organizer': ('Smart Organizer', 'Organize'),
    'Space Recovery': ('Space Recovery', 'Reclaim'), 'Environment': ('Environment', 'SystemTools'),
    'Duplicates': ('Duplicates', 'Reclaim'), 'Forensics': ('Forensics', 'Security'),
}


def catalog():
    """Area -> (bright on dark, bright on light, deep on dark, deep on light), as '#RRGGBB'."""
    src = open(CATALOG, encoding='utf-8').read()
    return {k: tuple('#' + v.upper() for v in vals)
            for k, *vals in re.findall(r'Hue\("(\w+)", 0x(\w+), 0x(\w+), 0x(\w+), 0x(\w+)\)', src)}


def text_colour(theme):
    src = open(THEME, encoding='utf-8').read()
    start = src.index('DarkThemeColors' if theme == 'dark' else 'LightThemeColors')
    r, g, b = re.search(r'"PrimaryTextColor", Color\.FromRgb\((\d+), (\d+), (\d+)\)', src[start:]).groups()
    return f'#{int(r):02X}{int(g):02X}{int(b):02X}'


def expected(area, theme, coding, hues):
    if coding == 'stock':
        return text_colour(theme)
    bright_dark, bright_light, deep_dark, deep_light = hues[area]
    if coding == 'color':
        return bright_dark if theme == 'dark' else bright_light
    return deep_dark if theme == 'dark' else deep_light


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait
    audit = os.path.join(os.environ.get('TEMP', '.'), 'winhance-e2e', 'colours-audit.txt')

    def read_audit():
        time.sleep(1.2)
        if os.path.exists(audit):
            os.remove(audit)
        ui('keys', Value='^%+l')
        wait(lambda: os.path.exists(audit), 6, 0.25)
        return open(audit, encoding='utf-8-sig').read().splitlines() if os.path.exists(audit) else []

    def rows(lines, kind):
        out = {}
        for line in lines:
            parts = [p.strip() for p in line.split(' | ')]
            if parts[0] == kind and len(parts) >= 5:
                out[parts[1]] = (parts[2].replace('icon ', ''), parts[3].replace('mark ', ''), parts[4] == 'selected')
        return out

    def headers(lines):
        return {p[1]: p[2].replace('icon ', '') for p in (l.split(' | ') for l in lines) if p[0] == 'Header' and len(p) >= 3}

    def colours_232() -> None:
        hues = catalog()
        check('the catalog lists the ten areas', len(hues) == 10, sorted(hues))
        os.environ['WINHANCE_LAYOUT_AUDIT'] = audit
        try:
            for theme in ('dark', 'light'):
                for coding in ('stock', 'dark', 'color'):
                    combo = f'{theme} theme, {coding.capitalize()}'
                    os.environ['WINHANCE_THEME'] = theme
                    os.environ['WINHANCE_COLORS'] = coding
                    e2e.restart_app()
                    ui('resize', Value='1280x800'); time.sleep(1)
                    wrong, low, marks = [], [], set()
                    for page in PAGES:
                        e2e.ps('uia.ps1', '-Action', 'click', '-Name', page); time.sleep(2.5)
                        lines = read_audit()
                        nav = rows(lines, 'Nav')
                        if len(nav) < 7:
                            wrong.append(f'{page}: only {len(nav)} navigation buttons in the audit')
                        for name, (icon, mark, selected) in nav.items():
                            area = NAV.get(name)
                            if area and icon != expected(area, theme, coding, hues):
                                wrong.append(f'{page}: {name} icon {icon}, want {expected(area, theme, coding, hues)}')
                            if coding != 'stock' and area and mark != expected(area, theme, coding, hues):
                                wrong.append(f'{page}: {name} side bar {mark}')
                            marks.add(mark)
                        chosen = [n for n, (_, _, s) in nav.items() if s]
                        if chosen != [page]:
                            wrong.append(f'{page}: selected in the bar: {chosen}')
                        if page in HEADERS:
                            got = headers(lines).get(HEADERS[page])
                            want = expected(NAV[page], theme, coding, hues)
                            if got != want:
                                wrong.append(f'{page}: header icon {got}, want {want}')
                        low += [f'{page}: {l}' for l in lines if l.startswith('LowContrastIcon')]
                        shot(f'colours-{theme}-{coding}-{page.replace(" & ", "-").replace(" ", "-").lower()}')

                    for tab, (name, family) in TABS.items():
                        ui('tab', Value=tab); time.sleep(1.5)
                        lines = read_audit()
                        tabs = rows(lines, 'Tab')
                        if len(tabs) < len(TABS):
                            wrong.append(f'{tab}: only {len(tabs)} tabs in the audit')
                        for tname, (icon, mark, selected) in tabs.items():
                            fam = next((f for n, f in TABS.values() if n == tname), None)
                            if fam and icon != expected(fam, theme, coding, hues):
                                wrong.append(f'{tab}: {tname} tab icon {icon}, want {expected(fam, theme, coding, hues)}')
                            if fam and coding != 'stock' and mark != expected(fam, theme, coding, hues):
                                wrong.append(f'{tab}: {tname} underline {mark}')
                        chosen = [n for n, (_, _, s) in tabs.items() if s]
                        if chosen != [name]:
                            wrong.append(f'{tab}: selected tab {chosen}')
                        got = headers(lines).get('FolderMultiple')
                        if got != expected(family, theme, coding, hues):
                            wrong.append(f'{tab}: header icon {got}, want {expected(family, theme, coding, hues)}')
                        low += [f'{tab}: {l}' for l in lines if l.startswith('LowContrastIcon')]
                        shot(f'colours-{theme}-{coding}-tab-{tab.replace(" ", "-").lower()}')

                    check(f'{combo}: every area icon, side bar, tab and header has its catalog colour', not wrong, wrong[:6])
                    if coding == 'stock':
                        check(f'{combo}: Stock marks the selection with one colour (the scheme accent)', len(marks) == 1, sorted(marks))
                    check(f'{combo}: no icon reads below 3:1', not low, low[:6])
        finally:
            for key in ('WINHANCE_THEME', 'WINHANCE_COLORS', 'WINHANCE_LAYOUT_AUDIT'):
                os.environ.pop(key, None)
            ui('resize', Value='max')

    def colours_settings_232() -> None:
        """The Colour coding picker on the Settings page: three cards; picking one recolours the app at once."""
        os.environ['WINHANCE_LAYOUT_AUDIT'] = audit
        os.environ['WINHANCE_COLORS'] = 'color'  # the start value; the picker's choice is saved, so it is put back
        hues = catalog()
        try:
            e2e.restart_app()
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings'); time.sleep(2.5)
            present = set(ui('names', Value='').splitlines())  # 'names' matches by prefix: compare whole names here
            cards = [n for n in ('Stock', 'Dark', 'Color') if n in present]
            check('Settings shows the three colour coding cards', cards == ['Stock', 'Dark', 'Color'], cards)
            before = rows(read_audit(), 'Nav').get('Optimize', ('', '', False))[0]
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Dark'); time.sleep(1.5)
            after = rows(read_audit(), 'Nav').get('Optimize', ('', '', False))[0]
            theme = 'dark' if before == hues['Optimize'][0] else 'light'
            check('picking Dark recolours the left bar at once, with no restart',
                  after == expected('Optimize', theme, 'dark', hues) and after != before, (before, after))
            shot('colours-settings-picker')
            e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Color'); time.sleep(1.5)
            back = rows(read_audit(), 'Nav').get('Optimize', ('', '', False))[0]
            check('picking Color puts the bright colours back', back == expected('Optimize', theme, 'color', hues), (before, back))
        finally:
            os.environ.pop('WINHANCE_COLORS', None)
            os.environ.pop('WINHANCE_LAYOUT_AUDIT', None)

    return [colours_232, colours_settings_232]
