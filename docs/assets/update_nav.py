"""Refresh the shared blocks (top bar, guide menu, previous/next links, footer) of every HTML page in docs/.

The pages are plain HTML. Each page marks the shared blocks with comments:
    <!--#topbar--> ... <!--/topbar-->      every page
    <!--#sidebar--> ... <!--/sidebar-->    guide pages
    <!--#pager--> ... <!--/pager-->        guide pages
    <!--#footer--> ... <!--/footer-->      every page
This script rewrites what is between the markers from the lists below, so a new page or a renamed one is
changed in one place. It also gives readers in dark mode the dark screenshot (images/NAME-dark.png) wherever
one exists. Run it after adding or renaming a page or a screenshot:  python docs/assets/update_nav.py
"""
import os
import re
import sys

DOCS = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REPO_URL = 'https://github.com/Ghenghis/Winhance-FS'

# (group, path relative to docs/, title in the menu, dot colour)
GUIDE = [
    ('Start', 'guide/getting-started.html', 'Getting started', '#06b6d4'),
    ('File Manager', 'guide/file-browser.html', 'File Browser', '#4C8DF6'),
    ('File Manager', 'guide/search.html', 'Search by name', '#8E7CF8'),
    ('File Manager', 'guide/inside-files.html', 'Search inside files', '#C77DFF'),
    ('File Manager', 'guide/activity.html', 'Activity', '#2BB3C0'),
    ('File Manager', 'guide/rename-organize.html', 'Batch Rename and Smart Organizer', '#3FB950'),
    ('File Manager', 'guide/space-recovery.html', 'Space Recovery and Drive Atlas', '#F2A93B'),
    ('File Manager', 'guide/environment.html', 'Environment Doctor', '#D4C24A'),
    ('File Manager', 'guide/duplicates.html', 'Duplicates', '#F778BA'),
    ('File Manager', 'guide/forensics.html', 'Forensics and deleted files', '#E5534B'),
    ('File Manager', 'guide/projects.html', 'Projects, repairs and assistants', '#8b5cf6'),
    ('Windows tools from Winhance', 'guide/software-apps.html', 'Software &amp; Apps', '#0ea5e9'),
    ('Windows tools from Winhance', 'guide/optimize.html', 'Optimize', '#22c55e'),
    ('Windows tools from Winhance', 'guide/customize.html', 'Customize', '#a855f7'),
    ('Windows tools from Winhance', 'guide/settings.html', 'Settings', '#64748b'),
    ('Windows tools from Winhance', 'guide/advanced-tools.html', 'WIM Util and answer files', '#f97316'),
    ('Advanced Tools', 'guide/memory-cleaner.html', 'Memory Cleaner', '#ec4899'),
    ('Reference', 'guide/mcp.html', 'MCP server for AI assistants', '#8b5cf6'),
    ('Reference', 'guide/performance.html', 'Performance and memory', '#22c55e'),
    ('Reference', 'guide/privacy.html', 'Privacy', '#6E7C8C'),
    ('Reference', 'guide/troubleshooting.html', 'Troubleshooting', '#B08968'),
]

# (path, label, which pages mark it as current)
TOP = [
    ('index.html', 'Home', lambda p: p == 'index.html'),
    ('tour.html', 'Interactive tour', lambda p: p == 'tour.html'),
    ('landing.html', "What's new in 2.0", lambda p: p == 'landing.html'),
    ('guide/getting-started.html', 'User guide',
     lambda p: p.startswith('guide/') and p not in ('guide/mcp.html', 'guide/troubleshooting.html')),
    ('guide/mcp.html', 'MCP server', lambda p: p == 'guide/mcp.html'),
    ('guide/troubleshooting.html', 'Troubleshooting', lambda p: p == 'guide/troubleshooting.html'),
]

LOGO = ('<svg width="30" height="30" viewBox="0 0 32 32" aria-hidden="true" focusable="false"><defs><linearGradient id="lg" x1="0" y1="0" '
        'x2="1" y2="1"><stop offset="0" stop-color="#06b6d4"/><stop offset=".55" stop-color="#8b5cf6"/>'
        '<stop offset="1" stop-color="#ec4899"/></linearGradient></defs><rect x="1" y="1" width="30" height="30" '
        'rx="8" fill="url(#lg)"/><path d="M7 11.5c0-1.1.9-2 2-2h4.2l2 2H23c1.1 0 2 .9 2 2V21c0 1.1-.9 2-2 2H9c-1.1 '
        '0-2-.9-2-2z" fill="#fff" opacity=".95"/><rect x="10" y="15" width="4" height="5" rx="1" fill="#4C8DF6"/>'
        '<rect x="14.5" y="13.5" width="4" height="6.5" rx="1" fill="#F2A93B"/><rect x="19" y="16.5" width="3.5" '
        'height="3.5" rx="1" fill="#E5534B"/></svg>')


def rel(frm, to):
    """Relative link from page `frm` to page `to` (both relative to docs/)."""
    return os.path.relpath(to, os.path.dirname(frm) or '.').replace('\\', '/')


def topbar(page):
    links = []
    for path, label, cur in TOP:
        current = ' aria-current="page"' if cur(page) else ''
        keep = ' class="keep"' if path == 'guide/getting-started.html' else ''
        links.append(f'<a href="{rel(page, path)}"{keep}{current}>{label}</a>')
    links.append(f'<a href="{REPO_URL}">GitHub</a>')
    links.append(f'<a class="cta" href="{REPO_URL}/releases">Download</a>')
    return ('<a class="skip" href="#main">Skip to the content</a>\n'
            '<header class="topbar"><div class="topbar-inner">'
            f'<a class="brand" href="{rel(page, "index.html")}">{LOGO}<span>Winhance-FS</span><span class="ver">2.4</span></a>'
            f'<nav class="topnav" aria-label="Main">{"".join(links)}</nav></div></header>')


def sidebar(page):
    out = ['<nav class="sidebar" aria-label="User guide"><details open><summary>Guide menu</summary>']
    group = None
    for g, path, title, colour in GUIDE:
        if g != group:
            if group is not None:
                out.append('</ul></div>')
            out.append(f'<div class="group"><p class="group-title">{g}</p><ul>')
            group = g
        current = ' aria-current="page"' if path == page else ''
        out.append(f'<li><a href="{rel(page, path)}"{current}><span class="dot" style="background:{colour}"></span>{title}</a></li>')
    out.append('</ul></div></details></nav>')
    return ''.join(out)


def pager(page):
    paths = [p for _, p, _, _ in GUIDE]
    if page not in paths:
        return ''
    i = paths.index(page)
    parts = ['<nav class="pager" aria-label="Previous and next page">']
    if i > 0:
        parts.append(f'<a class="prev" href="{rel(page, paths[i - 1])}"><span class="dir">Previous</span>{GUIDE[i - 1][2]}</a>')
    if i < len(paths) - 1:
        parts.append(f'<a class="next" href="{rel(page, paths[i + 1])}"><span class="dir">Next</span>{GUIDE[i + 1][2]}</a>')
    parts.append('</nav>')
    return ''.join(parts)


def footer(page):
    def li(path, label):
        return f'<li><a href="{rel(page, path)}">{label}</a></li>'
    fm = ''.join(li(p, t) for g, p, t, _ in GUIDE if g in ('Start', 'File Manager'))
    win = ''.join(li(p, t) for g, p, t, _ in GUIDE if g == 'Windows tools from Winhance')
    ref = ''.join(li(p, t) for g, p, t, _ in GUIDE if g in ('Advanced Tools', 'Reference'))
    return ('<footer class="footer"><div class="wrap"><div class="cols">'
            f'<div><h2>Guide</h2><ul>{fm}</ul></div>'
            f'<div><h2>Windows tools</h2><ul>{win}</ul></div>'
            f'<div><h2>More</h2><ul>{ref}{li("tour.html", "Interactive tour")}{li("landing.html", "What is new in 2.0")}</ul></div>'
            '<div><h2>Project</h2><ul>'
            f'<li><a href="{REPO_URL}/releases">Releases and downloads</a></li>'
            f'<li><a href="{REPO_URL}/blob/main/CHANGELOG.md">Changelog</a></li>'
            f'<li><a href="{REPO_URL}/blob/main/docs/FINAL_RELEASE_PLAN.md">Release plan</a></li>'
            f'<li><a href="{REPO_URL}/blob/main/docs/DESTRUCTIVE_ACTIONS.md">Actions that delete or end something</a></li>'
            f'<li><a href="{REPO_URL}/issues">Report a problem</a></li>'
            '</ul></div></div>'
            '<p class="fine">Winhance-FS is a fork of <a href="https://github.com/memstechtips/Winhance">Winhance</a> by '
            'memstechtips and keeps its licence, CC BY-NC-SA 4.0. These pages use no web fonts, scripts from other sites or trackers, '
            'and work offline.</p></div></footer>')


BLOCKS = {'topbar': topbar, 'sidebar': sidebar, 'pager': pager, 'footer': footer}

PICTURE = re.compile(r'<picture><source srcset="[^"]+" media="\(prefers-color-scheme: dark\)">(<img [^>]+>)</picture>')
IMG = re.compile(r'<img src="([^"]+)\.png"[^>]*>')


def dark_pictures(html, page):
    """Readers in dark mode get NAME-dark.png wherever docs/images has one; others get NAME.png. The moving pictures are NAME-light.svg and NAME-dark.svg."""
    html = PICTURE.sub(lambda m: m.group(1), html)
    base = os.path.dirname(os.path.join(DOCS, page))

    def wrap(m):
        dark = m.group(1) + '-dark.png'
        if not os.path.exists(os.path.normpath(os.path.join(base, dark))):
            return m.group(0)
        return f'<picture><source srcset="{dark}" media="(prefers-color-scheme: dark)">{m.group(0)}</picture>'
    html = IMG.sub(wrap, html)
    return re.sub(r'<img src="([^"]*)-light\.svg"[^>]*>',
                  lambda m: f'<picture><source srcset="{m.group(1)}-dark.svg" media="(prefers-color-scheme: dark)">{m.group(0)}</picture>', html)


def stamp(path):
    page = os.path.relpath(path, DOCS).replace('\\', '/')
    with open(path, encoding='utf-8') as fh:
        html = fh.read()
    new = html
    for name, make in BLOCKS.items():
        pattern = re.compile(r'(<!--#' + name + r'-->).*?(<!--/' + name + r'-->)', re.S)
        new = pattern.sub(lambda m: m.group(1) + make(page) + m.group(2), new)
    new = dark_pictures(new, page)
    if new != html:
        with open(path, 'w', encoding='utf-8', newline='\n') as fh:
            fh.write(new)
        return True
    return False


if __name__ == '__main__':
    pages = [os.path.join(DOCS, 'index.html'), os.path.join(DOCS, 'landing.html'), os.path.join(DOCS, 'tour.html')]
    pages += [os.path.join(DOCS, p) for _, p, _, _ in GUIDE]
    changed = [p for p in pages if os.path.exists(p) and stamp(p)]
    missing = [p for p in pages if not os.path.exists(p)]
    print(f'{len(changed)} page(s) updated' + (f'; missing: {", ".join(missing)}' if missing else ''))
    sys.exit(1 if missing else 0)
