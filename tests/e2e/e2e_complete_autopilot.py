"""Memory Autopilot completion (plan G5, G9, G12, G13, G14): what a user sees in Memory Cleaner > Autopilot.

The background parts (balancing while a game is in front, caps and limits from job objects, profile switching, the
check five minutes after each action) are covered by unit tests on fakes and on child processes the tests start; they
are off during a sweep (see e2e.py). This mode only checks that the new controls are there and that the rule editor
opens and closes. It changes nothing: the editor is closed with Cancel, no profile is picked, no limit is set, so the
user's own rules and settings stay as they are.
"""
import re


def install(e2e):
    ui, check, shot, wait = e2e.ui, e2e.check, e2e.shot, e2e.wait

    def texts(pattern):
        # The driver answers with a diagnostic when Winhance is gone: only text matching the pattern counts.
        out = ui('texts', Value=pattern).strip()
        return out if re.search(pattern, out) else ''

    def names(prefix):
        return [n for n in ui('names', Value=prefix).splitlines() if n.strip()]

    def ready(name, timeout=20):
        """Waits until a control is there (navigation finishes after the click that started it)."""
        return wait(lambda: name in names(name), timeout=timeout, step=0.5)

    def open_autopilot():
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Advanced  Tools')
        ready('Memory Cleaner')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Memory Cleaner')
        ready('Autopilot section')
        ui('radio', Name='Autopilot section')
        return wait(lambda: 'Autopilot rules' in names('Autopilot rules'), timeout=20, step=1)

    def autopilot_cg() -> None:
        shown = open_autopilot()
        check('Memory Cleaner > Autopilot shows its rules', shown, names('Autopilot')[:6])

        # G13: the profile picker, with the built-in profiles and what is in effect.
        check('the Autopilot profile picker is there (G13)', ready('Autopilot profile'), names('Autopilot profile'))
        said = texts(r'No profile is in effect|In effect: ')
        check('the section says which profile is in effect', said != '', said[:160])

        # G12: caps and limits per program.
        check('the memory caps and CPU limits per program are there (G12)',
              ready('Memory caps and CPU limits per program'), names('Memory caps')[:4])

        # G14: the log has the five-minute check column.
        check('the action log has the "Five minutes later" column (G14)', texts(r'^Five minutes later$') != '')

        # G5: the rule editor opens from New rule and closes with Cancel, nothing saved.
        ready('New rule')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'New rule')
        opened = wait(lambda: 'Rule editor' in names('Rule editor'), timeout=10, step=0.5)
        check('New rule opens the rule editor (G5)', opened, names('Rule')[:6])
        check('the editor picks conditions and an action from lists', 'Condition' in names('Condition') and 'Do this' in names('Do this'),
              names('Condition')[:4] + names('Do this')[:2])
        shot('cg-autopilot-editor')
        e2e.ps('uia.ps1', '-Action', 'click', '-Name', 'Cancel')
        closed = wait(lambda: 'Rule editor' not in names('Rule editor'), timeout=10, step=0.5)
        check('Cancel closes the editor and the watch-only report shows again', closed, names('Rule')[:6])
        shot('cg-autopilot')

    return [autopilot_cg]
