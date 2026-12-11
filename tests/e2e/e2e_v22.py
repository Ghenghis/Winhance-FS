"""2.2 automatic features (Z10-Z14): each one's place in the app is there and readable.

The background parts are covered by unit tests and are off during a sweep (see e2e.py). This mode only checks what a
user sees, and changes nothing: no rule, switch or startup item is touched, so the user's own settings stay as they are.
"""
import time


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def texts(pattern):
        return ui('texts', Value=pattern).strip()

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def open_memory_cleaner():
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools'); time.sleep(1.5)
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner'); time.sleep(3)

    def autopilot_v22() -> None:
        open_memory_cleaner()
        ui('radio', Name='Autopilot section'); time.sleep(1.5)
        shown = wait(lambda: 'Autopilot rules' in names('Autopilot rules'), timeout=20, step=1)
        check('Memory Cleaner has the Autopilot section with its rules (Z10)', shown, names('Autopilot')[:6])
        said = texts(r'watch|Watch')
        check('the rules say they watch first (nothing acts by default)', said != '', said.replace('\n', ' | ')[:200])
        shot('v22-autopilot')

    def startup_v22() -> None:
        open_memory_cleaner()
        ui('radio', Name='Startup section'); time.sleep(1.5)
        shown = wait(lambda: 'Startup items' in names('Startup items'), timeout=30, step=1)
        check('Memory Cleaner has the Startup section listing startup items (Z12)', shown, names('Startup')[:6])
        shot('v22-startup')

    def foreground_v22() -> None:
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Settings'); time.sleep(2.5)
        shown = wait(lambda: texts(r'Hold background work while a game is in front') != '', timeout=20, step=1)
        check('Winhance Settings has "Hold background work while a game is in front" (Z11), left as it is', shown)
        shot('v22-foreground-boost')

    def tripwire_v22() -> None:
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        out = ui('tab', Value='Forensics'); time.sleep(1.5)
        check('Forensics tab selectable', 'selected' in out, out)
        ui('radio', Name='Ransomware tripwire'); time.sleep(1.5)
        shown = wait(lambda: texts(r'Ransomware tripwire|Tripwire') != '', timeout=20, step=1)
        check('Forensics has the Ransomware tripwire section (Z13)', shown, texts(r'Tripwire')[:120])
        shot('v22-tripwire')

    def weekly_report_v22() -> None:
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'File Manager'); time.sleep(2.5)
        ui('clicktext', Value='Space Recovery'); time.sleep(1.2)
        ui('radio', Name='Weekly report'); time.sleep(1.5)
        shown = wait(lambda: 'Build now' in names('Build now') or texts(r'^Build now$') != '', timeout=20, step=1)
        check('Space Recovery has the Weekly report with Build now (Z14)', shown, names('Weekly')[:6])
        shot('v22-weekly-report')

    return [autopilot_v22, startup_v22, foreground_v22, tripwire_v22, weekly_report_v22]
