param([ValidateSet('state', 'wake')][string]$Action = 'state')
# state: prints the console display state: 0 off (power saving), 1 on, 2 dimmed.
# wake:  turns a display that is off back on (a 1-pixel mouse move there and back), then prints the state.
#
# Why: with the display off, WPF does not draw a window opened then (hardware rendering waits for the monitor to come
# back on, then repaints it within half a second). Screenshots of such a window are a white rectangle. Holding
# ES_DISPLAY_REQUIRED only keeps a display on; it does not turn on one that is already off, and neither does a mouse
# move of zero distance. See display.py.
Add-Type -ReferencedAssemblies System.Windows.Forms @"
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
public class WinhanceDisplayState : NativeWindow {
  [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int f);
  [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] struct MI { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct IN { public uint type; public MI mi; }
  [DllImport("user32.dll")] static extern uint SendInput(uint n, IN[] i, int size);
  public int State = -1;
  // GUID_CONSOLE_DISPLAY_STATE: Windows sends the current value as soon as a window registers for it.
  public static int Read() {
    var w = new WinhanceDisplayState();
    w.CreateHandle(new CreateParams());
    var g = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
    var reg = RegisterPowerSettingNotification(w.Handle, ref g, 0);
    var until = DateTime.Now.AddSeconds(2);
    while (w.State < 0 && DateTime.Now < until) { Application.DoEvents(); System.Threading.Thread.Sleep(20); }
    UnregisterPowerSettingNotification(reg);
    w.DestroyHandle();
    return w.State;
  }
  protected override void WndProc(ref Message m) {
    // WM_POWERBROADCAST / PBT_POWERSETTINGCHANGE; POWERBROADCAST_SETTING { GUID; DWORD length; DWORD data }
    if (m.Msg == 0x218 && (int)m.WParam == 0x8013) { State = Marshal.ReadInt32(m.LParam, 20); }
    base.WndProc(ref m);
  }
  static void Move(int dx) { var a = new IN[1]; a[0].type = 0; a[0].mi.dx = dx; a[0].mi.flags = 1; SendInput(1, a, Marshal.SizeOf(typeof(IN))); }
  public static void Wake() { Move(1); System.Threading.Thread.Sleep(30); Move(-1); }
}
"@
if ($Action -eq 'wake' -and [WinhanceDisplayState]::Read() -ne 1) {
  [WinhanceDisplayState]::Wake()
  $until = (Get-Date).AddSeconds(10)
  while ((Get-Date) -lt $until -and [WinhanceDisplayState]::Read() -ne 1) { Start-Sleep -Milliseconds 250 }
  Start-Sleep -Milliseconds 1500  # WPF repaints windows opened while the display was off once it is back on
  'woken'
}
"display " + [WinhanceDisplayState]::Read()
