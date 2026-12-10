"""Keep the display on for a UI run, and turn it back on first if it is off.

With the display off (the power plan's "turn off the display" timeout, reached while nobody is at the PC), WPF does
not draw a window opened then: hardware rendering waits for the monitor to come back on and then repaints it within
half a second. Until then the window is a white rectangle in screenshots, although the app runs normally and UI
Automation finds every control. Nobody sees this on a monitor that is off, so it is not an app fault; it made the
release gate's stock and selfcheck screenshots white when they ran after the long S6 step (2026-12-06, 2026-12-09).

ES_DISPLAY_REQUIRED only keeps a display on: it does not turn on one that is already off (checked: the state stays
0). So keep_display_on() also wakes it, with a 1-pixel mouse move there and back (a zero-distance move does not wake
it). Nothing is changed for good: the request ends with this process.
"""
import os
import subprocess
import sys

ES_CONTINUOUS, ES_SYSTEM_REQUIRED, ES_DISPLAY_REQUIRED = 0x80000000, 0x00000001, 0x00000002
HERE = os.path.dirname(os.path.abspath(__file__))


def _display(action):
    r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(HERE, 'display.ps1'),
                        '-Action', action], capture_output=True, text=True, timeout=60)
    return (r.stdout + r.stderr).strip()


def state():
    """'display 1' when on, 'display 0' when off, 'display 2' when dimmed."""
    return _display('state')


def keep_display_on():
    """Hold the display on until this process ends; if it is off now, turn it on and let windows repaint."""
    if sys.platform != 'win32':
        return ''
    import ctypes
    ctypes.windll.kernel32.SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED)
    out = _display('wake')
    if 'woken' in out:
        print('The display was off (power saving): turned it back on for the screenshots.', flush=True)
    return out
