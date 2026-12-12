param(
  [Parameter(Mandatory)][string]$Action,
  [int]$Index = 0,
  [string]$Value = '',
  [string]$Name = '',
  [switch]$Add,
  # Work in another top-level window of the app named $Window (e.g. an assistant proposal) instead of the main one.
  [string]$Window = ''
)
# UI Automation driver for Winhance File Manager smoke tests (sandbox folders only).
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
$AE = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$TS = [System.Windows.Automation.TreeScope]
$p = Get-Process Winhance -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
# 'whenpress' looks the window up itself (the app may still be starting).
$root = if ($p) { $AE::FromHandle($p.MainWindowHandle) } elseif ($Action -ne 'whenpress') { "NO WINDOW"; exit 1 }
if ($Window -and $p) {
  $wc = New-Object System.Windows.Automation.AndCondition(
    (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Window)),
    (New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)))
  $w = $AE::RootElement.FindFirst($TS::Children, $wc)
  # A window owned by the main one (Owner = main) is listed under it, not under the desktop.
  if (-not $w) { $w = $root.FindFirst($TS::Children, $wc) }
  if (-not $w) { "NO WINDOW '$Window'"; exit 1 }
  $root = $w
}

function All($scope, $type) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)
  return @($scope.FindAll($TS::Descendants, $c))
}
function RowText($item) {
  $texts = All $item $CT::Text
  return ($texts | ForEach-Object { $_.Current.Name }) -join ' | '
}
function Lists { return All $root $CT::DataGrid }
function Rows($l) { return @(All $l $CT::DataItem) + @(All $l $CT::ListItem) }
function Pat($el, $pattern) { $o = $null; if ($el.TryGetCurrentPattern($pattern, [ref]$o)) { return $o }; return $null }

switch ($Action) {
  'edits' { $i = 0; foreach ($e in (All $root $CT::Edit)) { $v = Pat $e ([System.Windows.Automation.ValuePattern]::Pattern); "[$i] $($v.Current.Value)"; $i++ } }
  'setedit' {
    $e = (All $root $CT::Edit)[$Index]
    try { $e.SetFocus() } catch {}
    (Pat $e ([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Value); "edit[$Index] = $Value"
  }
  'setnamed' {
    # Set the text of the edit box whose accessible name is $Name
    $e = All $root $CT::Edit | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
    if (-not $e) { "NOT FOUND edit '$Name'"; exit 1 }
    try { $e.SetFocus() } catch {}
    (Pat $e ([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Value); "edit '$Name' = $Value"
  }
  'buttons' { $i = 0; foreach ($b in (All $root $CT::Button)) { "[$i] name='$($b.Current.Name)' help='$($b.Current.HelpText)'"; $i++ } }
  'btnhelp' {
    # Invoke the Nth button whose tooltip (HelpText) equals $Value
    $bs = @(All $root $CT::Button | Where-Object { $_.Current.HelpText -eq $Value })
    if ($bs.Count -le $Index) { "NOT FOUND button help='$Value' #$Index"; exit 1 }
    try { $bs[$Index].SetFocus() } catch {}
    (Pat $bs[$Index] ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "invoked '$Value' #$Index"
  }
  'whenpress' {
    # Waits (up to 60 s, polling every 100 ms) for a text matching $Value, then at once invokes the button named
    # $Name, in one process: for work that is only on screen for a few seconds. Prints the text it saw.
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until) {
      # The main window may replace the loading window meanwhile: look it up each time.
      $w = Get-Process Winhance -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
      if (-not $w) { Start-Sleep -Milliseconds 100; continue }
      try { $root = $AE::FromHandle($w.MainWindowHandle) } catch { Start-Sleep -Milliseconds 100; continue }
      $seen = @(All $root $CT::Text | Where-Object { $_.Current.Name -match $Value })
      if ($seen.Count -gt 0) {
        $b = @(All $root $CT::Button | Where-Object { $_.Current.Name -eq $Name }) | Select-Object -First 1
        $text = $seen[0].Current.Name  # read before pressing: the press changes it
        if ($b) { (Pat $b ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "pressed '$Name' after: $text"; exit 0 }
      }
      Start-Sleep -Milliseconds 100
    }
    "NOT SEEN '$Value'"; exit 1
  }
  'expand' {
    # Open the expander (or anything that expands) whose accessible name is $Name; $Value 'off' closes it.
    $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Name)
    $x = @($root.FindAll($TS::Descendants, $c)) | Where-Object { Pat $_ ([System.Windows.Automation.ExpandCollapsePattern]::Pattern) } | Select-Object -First 1
    if (-not $x) { "NOT FOUND expander '$Name'"; exit 1 }
    $ec = Pat $x ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($Value -eq 'off') { $ec.Collapse() } else { $ec.Expand() }
    "expander '$Name' = $($ec.Current.ExpandCollapseState)"
  }
  'invokename' {
    # Press the button named $Value without focusing it, so the window in front stays in front.
    $b = All $root $CT::Button | Where-Object { $_.Current.Name -eq $Value -and -not $_.Current.IsOffscreen } | Select-Object -First 1
    if (-not $b) { "NOT FOUND button '$Value'"; exit 1 }
    (Pat $b ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "invoked '$Value' (not focused)"
  }
  'btnname' {
    $bs = @(All $root $CT::Button | Where-Object { $_.Current.Name -eq $Value })
    # Prefer buttons that are on screen (a collapsed template, e.g. a finished transfer's conflict choices, can still be listed)
    $shown = @($bs | Where-Object { -not $_.Current.IsOffscreen })
    if ($shown.Count -gt $Index) { $bs = $shown }
    if ($bs.Count -le $Index) { "NOT FOUND button '$Value' #$Index"; exit 1 }
    try { $bs[$Index].SetFocus() } catch {}
    (Pat $bs[$Index] ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "invoked '$Value' #$Index"
  }
  'tab' {
    $t = @(All $root $CT::RadioButton) + @(All $root $CT::TabItem) + @(All $root $CT::Button) | Where-Object { $_.Current.Name -eq $Value } | Select-Object -First 1
    if (-not $t) { "NOT FOUND tab '$Value'"; exit 1 }
    $sp = Pat $t ([System.Windows.Automation.SelectionItemPattern]::Pattern)
    if ($sp) { $sp.Select() } else { $ip = Pat $t ([System.Windows.Automation.InvokePattern]::Pattern); if ($ip) { $ip.Invoke() } else { (Pat $t ([System.Windows.Automation.TogglePattern]::Pattern)).Toggle() } }
    "selected tab '$Value'"
  }
  'rows' {
    $l = (Lists)[$Index]
    foreach ($it in (Rows $l)) { RowText $it }
  }
  'listrows' {
    # Rows, in order, of the list whose accessible name is $Name: one 'cell | cell | ...' line per row
    $l = @(All $root $CT::List) + @(All $root $CT::DataGrid) | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
    if (-not $l) { "NOT FOUND list '$Name'"; exit 1 }
    foreach ($it in (Rows $l)) { RowText $it }
  }
  'listall' {
    # Every row of the list named $Name, also those a virtualizing list has not drawn (scrolled into view one by one
    # through the ItemContainer pattern): 'name of the item :: cell | cell' per row, at most 500
    $l = @(All $root $CT::List) + @(All $root $CT::DataGrid) | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
    if (-not $l) { "NOT FOUND list '$Name'"; exit 1 }
    $icp = Pat $l ([System.Windows.Automation.ItemContainerPattern]::Pattern)
    if (-not $icp) { foreach ($it in (Rows $l)) { "$($it.Current.Name) :: $(RowText $it)" }; exit 0 }
    $it = $icp.FindItemByProperty($null, $null, $null); $n = 0
    while ($it -and $n -lt 500) {
      $vp = Pat $it ([System.Windows.Automation.VirtualizedItemPattern]::Pattern)
      if ($vp) { try { $vp.Realize() } catch {} }
      "$($it.Current.Name) :: $(RowText $it)"
      $it = $icp.FindItemByProperty($it, $null, $null); $n++
    }
  }
  'select' {
    # Select row(s) in list $Index whose first text cell equals $Value; -Add keeps existing selection
    $l = (Lists)[$Index]
    $hit = $null
    foreach ($it in (Rows $l)) { if ((RowText $it).Split('|')[0].Trim() -eq $Value) { $hit = $it; break } }
    if (-not $hit) { "NOT FOUND row '$Value' in list $Index"; exit 1 }
    $sp = Pat $hit ([System.Windows.Automation.SelectionItemPattern]::Pattern)
    if ($Add) { $sp.AddToSelection() } else { $sp.Select() }
    $hit.SetFocus()
    "selected '$Value' in list $Index"
  }
  'keys' {
    $h = $p.MainWindowHandle
    Add-Type @"
using System; using System.Runtime.InteropServices;
public static class F { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); }
"@
    [F]::SetForegroundWindow($h) | Out-Null; Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait($Value); "sent keys $Value"
  }
  'menu' {
    # Invoke a context-menu item by name (menus are top-level popups, search from desktop)
    $desk = $AE::RootElement
    $c = New-Object System.Windows.Automation.AndCondition(
      (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::MenuItem)),
      (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Value)),
      (New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)))
    $mi = $desk.FindFirst($TS::Descendants, $c)
    if (-not $mi) { "NOT FOUND menu item '$Value'"; exit 1 }
    (Pat $mi ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "invoked menu '$Value'"
  }
  'menuitems' {
    $desk = $AE::RootElement
    $c = New-Object System.Windows.Automation.AndCondition(
      (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::MenuItem)),
      (New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)))
    foreach ($m in $desk.FindAll($TS::Descendants, $c)) { "$($m.Current.Name) [enabled=$($m.Current.IsEnabled)]" }
  }
  'clicktext' {
    # Real left-click at the centre of the first Text element named $Value (for mouse-only controls)
    $t = All $root $CT::Text | Where-Object { $_.Current.Name -eq $Value } | Select-Object -First 1
    if (-not $t) { "NOT FOUND text '$Value'"; exit 1 }
    $r = $t.Current.BoundingRectangle
    Add-Type @"
using System; using System.Runtime.InteropServices;
public static class M {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
"@
    [M]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Start-Sleep -Milliseconds 200
    $x = [int]($r.X + $r.Width / 2); $y = [int]($r.Y + $r.Height / 2)
    [M]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 80
    [M]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero); [M]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    "clicked text '$Value' at $x,$y"
  }
  'combo' {
    # Select item $Value in the Nth ComboBox (expands it so WPF realizes the items)
    $cb = (All $root $CT::ComboBox)[$Index]
    if (-not $cb) { "NO COMBO #$Index"; exit 1 }
    $ec = Pat $cb ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $ec.Expand(); Start-Sleep -Milliseconds 300
    $item = All $cb $CT::ListItem | Where-Object { $_.Current.Name -eq $Value } | Select-Object -First 1
    if (-not $item) { $names = (All $cb $CT::ListItem | % { $_.Current.Name }) -join ','; $ec.Collapse(); "NO ITEM '$Value' in combo #$Index ($names)"; exit 1 }
    (Pat $item ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    try { $ec.Collapse() } catch {}
    "combo #$Index = $Value"
  }
  'combos' {
    # A WPF ComboBox that cannot be typed in has no Value pattern: its picked item is read from the Selection pattern.
    $i = 0
    foreach ($c in (All $root $CT::ComboBox)) {
      $v = Pat $c ([System.Windows.Automation.ValuePattern]::Pattern)
      $text = if ($v) { $v.Current.Value } else { '' }
      if (-not $text) {
        $s = Pat $c ([System.Windows.Automation.SelectionPattern]::Pattern)
        if ($s) { $text = (@($s.Current.GetSelection()) | ForEach-Object { $_.Current.Name }) -join ', ' }
      }
      "[$i] $($c.Current.Name) = $text"; $i++
    }
  }
  'check' {
    # Set the checkbox whose accessible name is $Name to $Value ('on' or 'off')
    $c = All $root $CT::CheckBox | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
    if (-not $c) { "NOT FOUND checkbox '$Name'"; exit 1 }
    $tp = Pat $c ([System.Windows.Automation.TogglePattern]::Pattern)
    $want = if ($Value -eq 'on') { 'On' } else { 'Off' }
    $n = 0; while ($tp.Current.ToggleState.ToString() -ne $want -and $n -lt 3) { $tp.Toggle(); $n++ }
    "checkbox '$Name' = $($tp.Current.ToggleState)"
  }
  'radio' {
    # Select the radio button whose accessible name is $Name
    $r = All $root $CT::RadioButton | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
    if (-not $r) { "NOT FOUND radio '$Name'"; exit 1 }
    (Pat $r ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select(); "radio '$Name' selected"
  }
  'checks' { foreach ($c in (All $root $CT::CheckBox)) { $tp = Pat $c ([System.Windows.Automation.TogglePattern]::Pattern); "$($c.Current.Name) = $(if($tp){$tp.Current.ToggleState})" } }
  'texts' { foreach ($t in (All $root $CT::Text)) { $n = $t.Current.Name; if ($n -match $Value) { $n } } }
  # Help texts of texts matching $Value: a labelled text keeps its changing content there (e.g. live index updates)
  'helptexts' { foreach ($t in (All $root $CT::Text)) { $h = $t.Current.HelpText; if ($h -and $h -match $Value) { $h } } }
  'header' {
    # Click the list column header whose name starts with $Value (on screen only); headers sort their list
    $h = All $root $CT::HeaderItem | Where-Object { $_.Current.Name -like "$Value*" -and -not $_.Current.IsOffscreen } | Select-Object -First 1
    if (-not $h) { "NOT FOUND header '$Value'"; exit 1 }
    (Pat $h ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); "clicked header '$($h.Current.Name)'"
  }
  'headers' { foreach ($h in (All $root $CT::HeaderItem)) { if (-not $h.Current.IsOffscreen -and $h.Current.Name) { $h.Current.Name } } }
  'names' {
    # Names of all elements (any control type) whose accessible name starts with $Value, e.g. 'Tab '
    foreach ($e in $root.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) { $n = $e.Current.Name; if ($n -and $n.StartsWith($Value)) { $n } }
  }
  'window' {
    # Is a top-level window of the app named $Value open and visible? (e.g. the quick-search pop-up)
    $c = New-Object System.Windows.Automation.AndCondition(
      (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Value)),
      (New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)))
    $w = $AE::RootElement.FindFirst($TS::Children, $c)
    # A window owned by the main one (Owner = main) is listed under it, not under the desktop.
    if (-not $w) { $w = $root.FindFirst($TS::Children, $c) }
    if ($w -and -not $w.Current.IsOffscreen) { "open '$Value'" } else { "closed '$Value'" }
  }
  'slide' {
    # Motion check: select the radio button named $Name, then sample the top edge of the element named $Value. A
    # section that slides in starts lower and settles.
    $rb = $root.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Name)))
    if (-not $rb) { "NOT FOUND $Name"; break }
    # Search only the section's own part of the window (the radio's grandparent), find the element once, then
    # sample its position: a whole-window search takes longer than the slide in a full sweep.
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $scope = $walker.GetParent($walker.GetParent($rb)); if (-not $scope) { $scope = $root }
    (Pat $rb ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    $cond = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Value)
    $samples = @(); $sw = [Diagnostics.Stopwatch]::StartNew(); $e = $null
    while ($sw.ElapsedMilliseconds -lt 900) {
      if (-not $e) { $e = $scope.FindFirst($TS::Descendants, $cond) }
      $top = if ($e) { try { [math]::Round($e.Current.BoundingRectangle.Top, 1) } catch { 'none' } } else { 'none' }
      $samples += "$top@$($sw.ElapsedMilliseconds)"
    }
    $samples -join ' '
  }
  'rowdrop' {
    # Motion check: invoke the button named $Name, then sample the top edge of row $Index of the list named $Value.
    # A row that arrives with its list starts lower, waits its turn, and settles.
    $bs = @(All $root $CT::Button | Where-Object { $_.Current.Name -eq $Name -and -not $_.Current.IsOffscreen })
    if ($bs.Count -eq 0) { "NOT FOUND button $Name"; break }
    $btn = $bs[0]
    $l = @(All $root $CT::List) + @(All $root $CT::DataGrid) | Where-Object { $_.Current.Name -eq $Value } | Select-Object -First 1
    if (-not $l) { "NOT FOUND list '$Value'"; break }
    $rowCond = New-Object System.Windows.Automation.OrCondition(
      (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::DataItem)),
      (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::ListItem)))
    # The row's first cell is measured: it moves with the row.
    $textCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)
    (Pat $btn ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
    $samples = @(); $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 1200) {
      $top = 'none'
      try {
        $found = $l.FindAll($TS::Children, $rowCond)
        if ($found.Count -gt $Index) { $cell = $found[$Index].FindFirst($TS::Descendants, $textCond); if ($cell) { $r = $cell.Current.BoundingRectangle; if (-not $r.IsEmpty) { $top = [math]::Round($r.Top, 1) } } }
      } catch { $top = 'none' }
      $samples += "$top@$($sw.ElapsedMilliseconds)"
    }
    $samples -join ' '
  }
  'growth' {
    # Motion check: invoke the button named $Name, then sum the widths of elements whose name matches $Value soon
    # after and again once motion is over. A bar that grows in is narrower at first.
    $btn = $root.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Name)))
    if (-not $btn) { "NOT FOUND $Name"; break }
    (Pat $btn ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
    # $Value names the container (matched as a regex); its child elements are summed. The app rebuilds the
    # container, so it is looked up again when it is gone or has nothing in it; otherwise the one found is measured
    # again (a whole-window search took about 300 ms a sample on a busy PC, longer than the 280 ms the bar grows).
    $script:box = $null
    function FindBox() {
      # A list can go away while it is looked at (the app rebuilds it): that one is skipped.
      foreach ($e in $root.FindAll($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::List)))) {
        try { if ($e.Current.Name -match $Value) { return $e } } catch {} }
      return $null
    }
    function SumWidths($b) {
      $sum = 0.0
      foreach ($e in $b.FindAll($TS::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
        $r = $e.Current.BoundingRectangle; if (-not $r.IsEmpty) { $sum += $r.Width } }
      return $sum
    }
    function Width() {
      $sum = 0.0
      if ($script:box) { try { if ($script:box.Current.Name -match $Value) { $sum = SumWidths $script:box } } catch { $sum = 0.0 } }
      if ($sum -le 0) {
        $script:box = try { FindBox } catch { $null }
        if (-not $script:box) { return 0 }
        try { $sum = SumWidths $script:box } catch { $sum = 0.0; $script:box = $null }
      }
      return [math]::Round($sum)
    }
    $samples = @()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 2500) { $samples += "$(Width)@$($sw.ElapsedMilliseconds)"; Start-Sleep -Milliseconds 20 }
    $samples -join ' '
  }
  'unnamed' {
    # Plan C3: controls a screen reader cannot name. On-screen interactive controls with no name, and list rows
    # whose name is a .NET type name (a row without AutomationProperties.Name reads out its class).
    $types = @($CT::Button, $CT::CheckBox, $CT::ComboBox, $CT::Edit, $CT::RadioButton, $CT::Slider, $CT::Hyperlink,
               $CT::MenuItem, $CT::TabItem, $CT::List, $CT::DataGrid, $CT::Tree, $CT::ListItem, $CT::DataItem, $CT::TreeItem)
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    foreach ($e in $root.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $c = $e.Current
      if ($c.IsOffscreen -or ($types -notcontains $c.ControlType) -or $c.ClassName -eq 'RepeatButton') { continue }  # scroll bar parts
      $bad = (-not $c.Name) -or ($c.Name -cmatch '^(Winhance|System|MahApps)\.[A-Z][\w`+]*(\.[\w`+]+)+$')  # a type name, not a file such as Winhance.exe
      if (-not $bad) { continue }
      # Context: the nearest ancestor with a name
      $p2 = $walker.GetParent($e); $ctx = ''
      while ($p2 -and -not $ctx) { $ctx = $p2.Current.Name; $p2 = $walker.GetParent($p2) }
      "$($c.ControlType.ProgrammaticName -replace 'ControlType.','') | name='$($c.Name)' | id='$($c.AutomationId)' | class='$($c.ClassName)' | in='$ctx'"
    }
    # Plan C9: text whose language-file key is missing shows as [Key] or [NO KEY]
    foreach ($e in $root.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $c = $e.Current
      if (-not $c.IsOffscreen -and $c.Name -match '^\[(\w+|NO KEY)\]$|\[(FM|MemoryCleaner)_\w+\]') { "MissingText | name='$($c.Name)' | class='$($c.ClassName)'" }
    }
  }
  'unfocusable' {
    # Plan C2: on-screen, enabled controls the keyboard can never reach (list rows are reached with the arrow keys)
    $types = @($CT::Button, $CT::CheckBox, $CT::ComboBox, $CT::Edit, $CT::RadioButton, $CT::Slider, $CT::Hyperlink, $CT::TabItem)
    foreach ($e in $root.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $c = $e.Current
      if ($c.IsOffscreen -or -not $c.IsEnabled -or ($types -notcontains $c.ControlType) -or $c.ClassName -eq 'RepeatButton') { continue }
      if (-not $c.IsKeyboardFocusable) { "$($c.ControlType.ProgrammaticName -replace 'ControlType.','') | name='$($c.Name)' | id='$($c.AutomationId)' | class='$($c.ClassName)'" }
    }
  }
  'focused' {
    $f = $AE::FocusedElement
    if (-not $f -or $f.Current.ProcessId -ne $p.Id) { "OUTSIDE" } else { "$($f.Current.ControlType.ProgrammaticName -replace 'ControlType.','') | $($f.Current.Name)" }
  }
  'resize' {
    # Restore the window and size it to $Value ('1280x720'), top-left of the primary screen (plan C4)
    Add-Type @"
using System; using System.Runtime.InteropServices;
public static class RS { [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int w, int hh, uint f); }
"@
    if ($Value -eq 'max') { [RS]::ShowWindow($p.MainWindowHandle, 3) | Out-Null; Start-Sleep -Milliseconds 500; $r = $root.Current.BoundingRectangle; "window $([int]$r.Width)x$([int]$r.Height)"; break }
    $wh = $Value.Split('x'); [RS]::ShowWindow($p.MainWindowHandle, 9) | Out-Null; Start-Sleep -Milliseconds 300
    [RS]::SetWindowPos($p.MainWindowHandle, [IntPtr]::Zero, 0, 0, [int]$wh[0], [int]$wh[1], 0x0040) | Out-Null
    $r = $root.Current.BoundingRectangle; "window $([int]$r.Width)x$([int]$r.Height)"
  }
  'tabwalk' {
    # Press Tab $Index times; print each focused element (type | name). 'OUTSIDE' when focus leaves the window.
    Add-Type @"
using System; using System.Runtime.InteropServices;
public static class TW { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); }
"@
    [TW]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Start-Sleep -Milliseconds 300
    for ($i = 0; $i -lt $Index; $i++) {
      [System.Windows.Forms.SendKeys]::SendWait('{TAB}'); Start-Sleep -Milliseconds 120
      $f = $AE::FocusedElement
      if (-not $f -or $f.Current.ProcessId -ne $p.Id) { "OUTSIDE"; continue }
      "$($f.Current.ControlType.ProgrammaticName -replace 'ControlType.','') | $($f.Current.Name)"
    }
  }
  'expand' {
    # Expand the expander (or any element with Expand/Collapse) whose accessible name is $Name (plan G8: the optimizer)
    $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Name)
    $e = @($root.FindAll($TS::Descendants, $c)) | Where-Object { Pat $_ ([System.Windows.Automation.ExpandCollapsePattern]::Pattern) } | Select-Object -First 1
    if (-not $e) { "NOT FOUND expander '$Name'"; exit 1 }
    (Pat $e ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)).Expand(); "expanded '$Name'"
  }
  default { "unknown action $Action"; exit 9 }
}
