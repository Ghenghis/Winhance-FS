param([Parameter(Mandatory)][string]$Title, [string]$SetText = $null, [string]$Click = $null, [switch]$Read, [switch]$Close)
# Drive a top-level dialog window (by exact title) owned by Winhance via UI Automation.
#  -SetText  sets the file name (Windows' Save As / Open dialogs) or, in the app's own dialogs, the first edit box
#  -Click    presses the button of that name
#  -Read     lists the dialog's texts and edit boxes
#  -Close    closes the dialog if it is open (Cancel, else the window's Close); "NO DIALOG" when there is none
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$TS = [System.Windows.Automation.TreeScope]
Add-Type @"
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text;
public static class DlgWin {
  delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  // Visible top-level windows of the processes in pids whose title is exactly title.
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string l);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, StringBuilder l);
  [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  public static void SetText(IntPtr h, string text) { SendMessage(h, 0x000C, IntPtr.Zero, text); }
  public static string GetText(IntPtr h) { var sb = new StringBuilder(32768); SendMessage(h, 0x000D, (IntPtr)sb.Capacity, sb); return sb.ToString(); }
  // WM_COMMAND with the button's id (IDOK = 1 is Save / Open, IDCANCEL = 2), posted: the dialog acts on it after this returns.
  public static void Command(IntPtr dialog, int id, IntPtr button) { PostMessage(dialog, 0x0111, (IntPtr)id, button); }
  public static IntPtr[] Find(int[] pids, string title) {
    var found = new List<IntPtr>();
    var set = new HashSet<int>(pids);
    EnumWindows((h, l) => {
      if (!IsWindowVisible(h)) return true;
      uint pid; GetWindowThreadProcessId(h, out pid);
      if (!set.Contains((int)pid)) return true;
      var sb = new StringBuilder(512); GetWindowText(h, sb, sb.Capacity);
      if (sb.ToString() == title) found.Add(h);
      return true;
    }, IntPtr.Zero);
    return found.ToArray();
  }
}
"@
$pids = [int[]]@(Get-Process Winhance -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
if ($pids.Count -eq 0) { "NO DIALOG '$Title' (Winhance is not running)"; exit 1 }
# Windows' own file dialogs are found by their window handle: searching the whole desktop's automation tree for them
# took more than 90 s (2026-12-12), and the app's own dialogs are found the same way.
$dlg = $null
$tries = if ($Close) { 2 } else { 40 }
for ($i = 0; $i -lt $tries -and -not $dlg; $i++) {
  $h = [DlgWin]::Find($pids, $Title) | Select-Object -First 1
  if ($h) { $dlg = $AE::FromHandle($h) } else { Start-Sleep -Milliseconds 250 }
}
if (-not $dlg) { "NO DIALOG '$Title'"; exit 1 }
function All($t) { @($dlg.FindAll($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $t)))) }
function ById($id) { $dlg.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id))) }
function Press($b) {
  $ip = $null
  if ($b.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$ip)) { $ip.Invoke(); return $true }
  return $false
}
# Windows' Save As and Open dialogs have a "File name" box: FileNameControlHost in Save As, combo box 1148 in Open,
# and the folder picker (OpenFolderDialog) has its "Folder:" box as a plain Edit, id 1152, with no combo box around it.
# Their first edit box is the search box, which must never get the path (it searched the folder and hung, 2026-12-12).
$fileNameHost = ById 'FileNameControlHost'
if (-not $fileNameHost) { $fileNameHost = ById '1148' }
if (-not $fileNameHost) { $fileNameHost = ById '1152' }
$isFileDialog = $null -ne $fileNameHost

if ($Close) {
  if ($isFileDialog) { [DlgWin]::Command([IntPtr]$dlg.Current.NativeWindowHandle, 2, [IntPtr]::Zero); "closed '$Title' (Cancel)"; exit 0 }
  $cancel = All $CT::Button | Where-Object { $_.Current.Name -eq 'Cancel' } | Select-Object -First 1
  if ($cancel -and (Press $cancel)) { "closed '$Title' (Cancel)"; exit 0 }
  $wp = $null
  if ($dlg.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$wp)) { $wp.Close(); "closed '$Title'"; exit 0 }
  "COULD NOT CLOSE '$Title'"; exit 1
}
if ($Read) { foreach ($t in (All $CT::Text)) { "text: $($t.Current.Name)" }; foreach ($e in (All $CT::Edit)) { $v = $null; [void]$e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$v); "edit: $($v.Current.Value)" } }
# Windows' file dialogs: this UI Automation client sees their Win32 edit box and buttons as plain panes with no Value or
# Invoke pattern (2026-12-12), so they are driven by window messages: WM_SETTEXT on the file name box (the Edit inside
# file name box) and WM_COMMAND with the button's id. The breadcrumb toolbar also has automation id 1001.
function FileNameBox {
  if ($fileNameHost.Current.ClassName -eq 'Edit') { return $fileNameHost }
  return $fileNameHost.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ClassNameProperty, 'Edit')))
}
$dlgHwnd = [IntPtr]$dlg.Current.NativeWindowHandle
if ($isFileDialog -and $SetText) {
  $e = FileNameBox
  if (-not $e) { "NO FILE NAME BOX in '$Title'"; exit 1 }
  $h = [IntPtr]$e.Current.NativeWindowHandle
  [DlgWin]::SetText($h, $SetText)
  $now = [DlgWin]::GetText($h)
  if ($now -ne $SetText) { "TEXT NOT SET in '$Title': '$now'"; exit 1 }
  "set text '$SetText'"
  $typedLeaf = Split-Path -Leaf $SetText
  $SetText = $null
}
if ($isFileDialog -and $Click) {
  $id = if ($Click -eq 'Cancel') { 2 } else { 1 }
  $b = ById "$id"
  [DlgWin]::Command($dlgHwnd, $id, $(if ($b) { [IntPtr]$b.Current.NativeWindowHandle } else { [IntPtr]::Zero }))
  # Pressed when the dialog goes away; a dialog still open after 10 s is reported (and closed by the caller).
  # The folder picker (box 1152) first goes into a typed folder (its box then shows just the folder's name); the
  # second press chooses it.
  $again = $id -eq 1 -and $fileNameHost.Current.ClassName -eq 'Edit' -and $typedLeaf
  for ($i = 0; $i -lt 40 -and [DlgWin]::IsWindow($dlgHwnd); $i++) {
    Start-Sleep -Milliseconds 250
    if ($again -and $i -ge 2 -and [DlgWin]::GetText([IntPtr]$fileNameHost.Current.NativeWindowHandle) -eq $typedLeaf) {
      [DlgWin]::Command($dlgHwnd, $id, $(if ($b) { [IntPtr]$b.Current.NativeWindowHandle } else { [IntPtr]::Zero }))
      $again = $false
    }
  }
  if ([DlgWin]::IsWindow($dlgHwnd)) { "DIALOG '$Title' STILL OPEN after $Click"; exit 1 }
  "clicked '$Click'"
  exit 0
}
if ($SetText -ne $null -and $SetText -ne '') {
  $e = (All $CT::Edit)[0]
  if (-not $e) { "NO EDIT BOX in '$Title'"; exit 1 }
  $v = $null
  [void]$e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$v)
  try { $e.SetFocus() } catch {}
  $v.SetValue($SetText)
  # Read back: the whole value must be the new one (never half old, half new).
  $now = $v.Current.Value
  if ($now -ne $SetText) { "TEXT NOT SET in '$Title': '$now'"; exit 1 }
  "set text '$SetText'"
}
if ($Click) {
  $b = All $CT::Button | Where-Object { $_.Current.Name -eq $Click } | Select-Object -First 1
  if (-not $b) { "NO BUTTON '$Click'"; exit 1 }
  if (-not (Press $b)) { "BUTTON '$Click' CANNOT BE PRESSED"; exit 1 }
  "clicked '$Click'"
}
