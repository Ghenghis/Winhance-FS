"""Plan D11 (Inside files): search by meaning is off by default and its model is never downloaded without asking.

The Inside files panel has a "Search by meaning" switch, off for a new user (and disabled while the model is not on
the PC), and a "Get Model..." button. Clicking it asks first, in a message box that names the model, its size,
licence and source; answering No downloads nothing. The sweep never says Yes: no model is downloaded by a check.
The app under test looks for models in the sweep's own folder (WINHANCE_MODELS_DIR, see e2e.py), and the cm mode
begins with the switch as a new user has it.
"""
import os
import subprocess
import time


def install(e2e):
    ui, check, shot, wait, ps, W = e2e.ui, e2e.check, e2e.shot, e2e.wait, e2e.ps, e2e.W

    def open_inside_files():
        ui('tab', Value='Search'); time.sleep(1.5)
        ui('radio', Name='Search inside files'); time.sleep(1.5)

    def switch_state():
        return next((l.strip() for l in ui('checks').splitlines() if l.startswith('Search by meaning = ')), '')

    def model_files():
        folder = os.environ.get('WINHANCE_MODELS_DIR', '')
        found = []
        for root, _, files in os.walk(folder):
            found += [os.path.join(root, f) for f in files]
        return found

    def meaning_cm() -> None:
        open_inside_files()
        state = switch_state()
        check('the Inside files panel has a Search by meaning switch, off by default (D11)',
              state.endswith('= Off'), state or ui('checks')[:300])
        before = model_files()
        check('no model is on the PC before the user asks for one', not before, before[:3])

        # The button opens a modal question, so it is pressed from another process (as the clean-up check does).
        subprocess.Popen(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', f'{W}/uia2.ps1',
                          '-Action', 'btnname', '-Value', 'Get Model...'])
        time.sleep(2.5)
        msg = ps('msgbox.ps1', '-Title', 'Download model')
        check('Get Model asks first, naming the model, its size, licence and source',
              all(part in msg for part in ('all-MiniLM-L6-v2', 'MB', 'Apache-2.0', 'huggingface.co')), msg[:300])
        shot('cm-ask-first')
        ps('msgbox.ps1', '-Title', 'Download model', '-Button', 'No'); time.sleep(1)
        said = wait(lambda: 'Nothing was downloaded' in ui('texts', Value='Nothing was downloaded'), timeout=10, step=0.5)
        check('answering No downloads nothing', said and not model_files(), model_files()[:3])
        state = switch_state()
        check('the switch is still off after No', state.endswith('= Off'), state)
        shot('cm-after-no')

    return [meaning_cm]
