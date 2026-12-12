"""2.3 Automatic page (Z17): every automatic feature on one page, with its switch, last result and one pause.

The background features are off during a sweep (see e2e.py) and the page's switches are kept in the sweep's own file
(WINHANCE_AUTOMATIC_FILE), so nothing here changes the user's settings. Only a switch kept on this page is toggled
(the weekly report's); switches that belong to another page (Foreground boost, Deleted-file safety net, Memory history)
and "Run now" (it would clear the user's own old Winhance logs) are left alone.
"""
import re
import time

FEATURES = 15


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def texts(pattern):
        out = ui('texts', Value=pattern).strip()
        return out if re.search(pattern, out) else ''

    def switches():
        return [l for l in ui('checks').splitlines() if l.startswith('On: ')]

    def state(name):
        line = next((l for l in switches() if l.startswith(f'On: {name} = ')), '')
        return line.split(' = ')[-1] if line else ''

    def open_page():
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Automatic')
        return wait(lambda: len(switches()) >= FEATURES, timeout=20, step=0.5)

    def automatic_v23() -> None:
        shown = open_page()
        check(f'the Automatic page lists all {FEATURES} automatic features, each with a switch (Z17)', shown, switches()[:4])
        said = texts(r'^Running\.')
        check('the page says background work is running by itself', said != '', texts(r'Running|Paused|Held')[:120])
        results = [l for l in ui('names', Value='Last result: ').splitlines() if l.strip()]
        check('each feature shows its last result', len(results) >= FEATURES, len(results))
        shot('v23-automatic')

    def switch_v23() -> None:
        open_page()
        before = state('Weekly report')
        check('Weekly report switch is on to begin with', before == 'On', before)
        ui('check', Name='On: Weekly report', Value='off')
        off = wait(lambda: state('Weekly report') == 'Off', timeout=10, step=0.5)
        check('Weekly report can be turned off on the page', off, state('Weekly report'))
        ui('check', Name='On: Weekly report', Value='on')
        on = wait(lambda: state('Weekly report') == 'On', timeout=10, step=0.5)
        check('and on again', on, state('Weekly report'))

    def pause_v23() -> None:
        open_page()
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Pause for an hour')
        paused = wait(lambda: texts(r'^Paused until') != '', timeout=10, step=0.5)
        check('Pause for an hour pauses all background work, with the time it resumes (G15)', paused, texts(r'Paused|Running')[:120])
        strip = wait(lambda: texts(r'Background work paused') != '', timeout=10, step=0.5)
        check('the strip under the page says background work is paused', strip, texts(r'Background work')[:120])
        shot('v23-paused')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Resume')
        running = wait(lambda: texts(r'^Running\.') != '', timeout=10, step=0.5)
        check('Resume starts it again at once', running, texts(r'Paused|Running')[:120])

    return [automatic_v23, switch_v23, pause_v23]
