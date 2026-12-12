using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>One line of the tray menu. A separator has no text and no command.</summary>
/// <param name="Id">The menu command ID (1 and up; 0 is "nothing chosen").</param>
/// <param name="IsDefault">Shown in bold (the main choice).</param>
public sealed record TrayMenuItem(int Id, string Text, bool Enabled, IRelayCommand? Command, bool IsDefault = false)
{
    public bool IsSeparator => Text.Length == 0;

    public static TrayMenuItem Separator(int id) => new(id, string.Empty, false, null);
}

/// <summary>
/// Plan G15: the tray companion. A notification-area icon that shows how full memory is (a bar in the icon and the
/// tooltip), the last thing an automatic feature did, and a menu: pause automatic work for an hour, resume, open
/// Winhance, exit. Pausing is two clicks: right-click the icon, then "Pause automatic work for an hour". The icon
/// never opens a window or shows a balloon by itself; it follows the "Show tray icon" setting on the Automatic page.
/// </summary>
public sealed partial class TrayCompanionViewModel
{
    public const int MenuMemory = 1;
    public const int MenuLastAction = 2;
    public const int MenuPause = 10;
    public const int MenuResume = 11;
    public const int MenuOpen = 20;
    public const int MenuExit = 21;

    /// <summary>The pause the menu offers.</summary>
    public static readonly TimeSpan PauseLength = AutomaticViewModel.PauseLength;

    /// <summary>The notification area cuts tooltips at 127 characters.</summary>
    public const int TooltipLimit = 127;

    private readonly IAutomaticFeatures _features;
    private readonly IBackgroundWork? _work;
    private readonly Func<(ulong Total, ulong Available)> _readMemory;
    private readonly Action _openApp;
    private readonly Action _exitApp;
    private readonly Func<DateTime> _utcNow;
    private (ulong Total, ulong Available) _memory;

    public TrayCompanionViewModel(
        IAutomaticFeatures features,
        Action openApp,
        Action exitApp,
        Func<(ulong Total, ulong Available)>? readMemory = null,
        Func<DateTime>? utcNow = null,
        IBackgroundWork? work = null)
    {
        _work = work;
        _features = features ?? throw new ArgumentNullException(nameof(features));
        _openApp = openApp ?? throw new ArgumentNullException(nameof(openApp));
        _exitApp = exitApp ?? throw new ArgumentNullException(nameof(exitApp));
        _readMemory = readMemory ?? ReadMemory;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _features.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        if (_work != null)
        {
            _work.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        }

        Refresh();
    }

    /// <summary>Raised when the setting, the pause or a last result changed (on any thread).</summary>
    public event EventHandler? Changed;

    /// <summary>The "Show tray icon" setting (on unless turned off on the Automatic page).</summary>
    public bool IsVisible => _features.IsOn(AutomaticFeatureIds.TrayIcon);

    /// <summary>Whether all background work is paused (timed or until resumed).</summary>
    public bool IsPaused => _features.PausedUntil != null || _work?.IsPausedByUser == true;

    /// <summary>Share of memory in use, 0 to 100.</summary>
    public int MemoryPercent => _memory.Total == 0 ? 0 : (int)Math.Round(100.0 * (_memory.Total - Math.Min(_memory.Available, _memory.Total)) / _memory.Total, MidpointRounding.AwayFromZero);

    /// <summary>"Memory: 62 % in use (9.9 of 16.0 GB)".</summary>
    public string MemoryText => _memory.Total == 0
        ? "Memory: not known"
        : string.Format(CultureInfo.CurrentCulture, "Memory: {0} % in use ({1:0.0} of {2:0.0} GB)", MemoryPercent, (_memory.Total - Math.Min(_memory.Available, _memory.Total)) / Gb, _memory.Total / Gb);

    /// <summary>What an automatic feature did last, with the feature's name and when; empty before any did anything.</summary>
    public string LastAction
    {
        get
        {
            var last = _features.All.Where(f => f.LastRun != null && !string.IsNullOrWhiteSpace(f.LastResult)).MaxBy(f => f.LastRun);
            return last == null
                ? string.Empty
                : $"{last.Name} ({AutomaticViewModel.Ago(last.LastRun, _utcNow())}): {last.LastResult}";
        }
    }

    /// <summary>The tooltip: memory, then whether automatic work is paused, then the last action; cut to fit.</summary>
    public string Tooltip
    {
        get
        {
            var lines = new List<string> { "Winhance. " + MemoryText };
            lines.Add(_features.PausedUntil is { } until
                ? string.Format(CultureInfo.CurrentCulture, "Automatic work paused until {0:t}", until.ToLocalTime())
                : IsPaused ? "Automatic work paused" : "Automatic work running");
            if (LastAction is { Length: > 0 } last)
            {
                lines.Add("Last: " + last);
            }

            var text = string.Join("\n", lines);
            return text.Length <= TooltipLimit ? text : text[..(TooltipLimit - 3)] + "...";
        }
    }

    /// <summary>The menu, built when it is opened (so it shows what is true then).</summary>
    public IReadOnlyList<TrayMenuItem> Menu
    {
        get
        {
            var last = LastAction;
            var items = new List<TrayMenuItem>
            {
                new(MenuMemory, MemoryText, false, null),
                new(MenuLastAction, last.Length == 0 ? "Last automatic action: none yet" : "Last: " + Cut(last, 90), false, null),
                TrayMenuItem.Separator(3),
                new(MenuPause, "Pause automatic work for an hour", true, PauseForAnHourCommand),
                new(MenuResume, IsPaused ? PauseLine() : "Resume automatic work", IsPaused, ResumeCommand),
                TrayMenuItem.Separator(12),
                new(MenuOpen, "Open Winhance", true, OpenCommand, IsDefault: true),
                new(MenuExit, "Exit Winhance", true, ExitCommand),
            };
            return items;
        }
    }

    /// <summary>Runs the menu line with <paramref name="id"/> (the icon calls this with what was clicked). False when
    /// the line does nothing (a heading, a separator, a line that is greyed out, or nothing chosen).</summary>
    public bool Invoke(int id)
    {
        var item = Menu.FirstOrDefault(i => i.Id == id);
        if (item is not { Enabled: true, Command: { } command } || !command.CanExecute(null))
        {
            return false;
        }

        command.Execute(null);
        return true;
    }

    /// <summary>Reads memory again; true when the icon or tooltip should be redrawn.</summary>
    public bool Refresh()
    {
        var before = MemoryPercent;
        try
        {
            _memory = _readMemory();
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            _memory = default;
        }

        return MemoryPercent != before;
    }

    [RelayCommand]
    private void PauseForAnHour() => _features.PauseFor(PauseLength);

    [RelayCommand]
    private void Resume() => _features.ResumeAll();

    [RelayCommand]
    private void Open() => _openApp();

    [RelayCommand]
    private void Exit() => _exitApp();

    private string PauseLine() => _features.PausedUntil is { } until
        ? string.Format(CultureInfo.CurrentCulture, "Resume automatic work (paused until {0:t})", until.ToLocalTime())
        : "Resume automatic work (paused)";

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";

    private const double Gb = 1024.0 * 1024 * 1024;

    private static (ulong Total, ulong Available) ReadMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (status.TotalPhys, status.AvailPhys) : default;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
}
