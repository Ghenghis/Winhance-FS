# Winhance File Manager end-to-end sweep

Drives the real, built app through Windows UI Automation and checks every result on disk.

```powershell
dotnet build Winhance.sln
python tests/e2e/e2e.py sweep3      # any name other than "sweep1" also runs the extended checks
```

- Uses a throwaway sandbox at `C:\Temp\fmtest` (recreated on every run).
- Never clicks anything on the system-tweak pages (Software & Apps, Optimize, Customize, Settings); they are
  only opened and screenshotted. Space Recovery's **Clean Selected** is answered **No**.
- Screenshots and `results.txt` go to `%TEMP%\winhance-e2e\<sweep-name>`.
- Keep hands off the app while it runs; the sweep takes about 10 minutes.
- The display is kept on for the run and turned back on first if it is off (`display.py`). With the display off,
  WPF does not draw a window opened then, so its screenshots are white until the display comes back on (WPF then
  repaints it within half a second). Nobody sees that on a monitor that is off, so it is not an app fault.
  `shot.ps1` also turns the display on and captures again when a picture is one flat colour, and says `BLANK` (a
  failed check) if it still is.

## Input discipline

Field values are always replaced whole (UI Automation `ValuePattern.SetValue`), read back where it matters, and
then acted on. When a check fails, first confirm the field contents and focus the harness actually used — most
apparent UI failures during development were automation timing or input issues, not app defects.

| Helper | Purpose |
|--------|---------|
| `uia.ps1` | Click / focus a named element |
| `uia2.ps1` | Edits, buttons, grid rows, selection, combo boxes, keys, context menus, mouse-only tabs |
| `dlg.ps1` | Drive a WPF dialog by title |
| `msgbox.ps1` | Read or answer a Win32 message box |
| `shot.ps1` | Screenshot the Winhance window |
| `display.ps1` / `display.py` | Read the display state; turn the display on if it is off (power saving) |

## Pages of the Projects tab, without a window

`dotnet run --project tests/Winhance.PageCheck -- <folder for the pictures> [part of a page's name]` opens every page
of the Projects tab with the app's own services on a made-up PC, empty and busy, in both themes, wide and narrow, and
with texts a third longer. It reports broken bindings, cut-off, overlapping or hard-to-read text and controls that a
keyboard or a screen reader cannot use, and saves a picture of each. Nothing appears on the screen, and nothing of the
user's is read or written.
