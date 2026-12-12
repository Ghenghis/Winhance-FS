using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// Plan G15: the tray companion's menu and what each line does, with the real automatic-features switchboard (its
/// file in a temporary folder). The notification-area icon itself is not clicked here (UI checks cannot click the
/// tray reliably); what the icon does with a click is <see cref="TrayCompanionViewModel.Invoke"/>.
/// </summary>
public sealed class TrayCompanionTests : IDisposable
{
    private const ulong GB = 1024UL * 1024 * 1024;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-tray-" + Guid.NewGuid().ToString("N")[..10]);
    private DateTime _now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
    private (ulong Total, ulong Available) _memory = (16 * GB, 6 * GB);
    private int _opened;
    private int _exited;

    public TrayCompanionTests()
    {
        Directory.CreateDirectory(_dir);
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-US");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private AutomaticFeatures Features(BackgroundWork? work = null) => new(work, null, Path.Combine(_dir, "automatic-features.json"), () => _now);

    private TrayCompanionViewModel Tray(IAutomaticFeatures features, BackgroundWork? work = null) =>
        new(features, () => _opened++, () => _exited++, () => _memory, () => _now, work);

    [Fact]
    public void Automatic_Work_Is_Paused_For_An_Hour_In_Two_Clicks()
    {
        using var features = Features();
        var tray = Tray(features);

        // Click 1 opens the menu (left or right click on the icon); click 2 is its "Pause" line.
        var pause = tray.Menu.Where(i => i.Enabled && i.Command != null).First();
        pause.Id.Should().Be(TrayCompanionViewModel.MenuPause, "pausing is the first thing the menu offers");
        pause.Text.Should().Be("Pause automatic work for an hour");

        tray.Invoke(pause.Id).Should().BeTrue();

        features.PausedUntil.Should().Be(_now.AddHours(1));
        tray.IsPaused.Should().BeTrue();
        tray.Tooltip.Should().Contain("Automatic work paused until");
    }

    [Fact]
    public void Resume_Is_Offered_Only_While_Paused_And_Ends_The_Pause()
    {
        using var features = Features();
        var tray = Tray(features);
        tray.Menu.Single(i => i.Id == TrayCompanionViewModel.MenuResume).Enabled.Should().BeFalse();
        tray.Invoke(TrayCompanionViewModel.MenuResume).Should().BeFalse("nothing is paused");

        features.PauseFor(TimeSpan.FromHours(1));
        var resume = tray.Menu.Single(i => i.Id == TrayCompanionViewModel.MenuResume);
        resume.Enabled.Should().BeTrue();
        resume.Text.Should().StartWith("Resume automatic work (paused until");
        tray.Invoke(TrayCompanionViewModel.MenuResume).Should().BeTrue();

        features.PausedUntil.Should().BeNull();
        tray.IsPaused.Should().BeFalse();
    }

    [Fact]
    public void A_Pause_Until_Resumed_From_The_Page_Shows_In_The_Tray_And_Resumes_From_It()
    {
        var work = new BackgroundWork();
        using var features = Features(work);
        var tray = Tray(features, work);

        features.PauseUntilResumed();

        tray.IsPaused.Should().BeTrue();
        tray.Invoke(TrayCompanionViewModel.MenuResume).Should().BeTrue();
        work.IsPausedByUser.Should().BeFalse();
    }

    [Fact]
    public void Open_And_Exit_Do_Only_What_They_Say()
    {
        using var features = Features();
        var tray = Tray(features);

        tray.Invoke(TrayCompanionViewModel.MenuOpen).Should().BeTrue();
        _opened.Should().Be(1);
        _exited.Should().Be(0);
        tray.Invoke(TrayCompanionViewModel.MenuExit).Should().BeTrue();
        _exited.Should().Be(1);
        tray.Menu.Single(i => i.IsDefault).Id.Should().Be(TrayCompanionViewModel.MenuOpen);

        // The heading lines and separators do nothing.
        tray.Invoke(TrayCompanionViewModel.MenuMemory).Should().BeFalse();
        tray.Invoke(TrayCompanionViewModel.MenuLastAction).Should().BeFalse();
        tray.Invoke(0).Should().BeFalse("the menu was closed without a choice");
        features.PausedUntil.Should().BeNull();
        _opened.Should().Be(1);
    }

    [Fact]
    public void The_Icon_Shows_Memory_In_Use_And_The_Last_Automatic_Action()
    {
        using var features = Features();
        var tray = Tray(features);

        tray.MemoryPercent.Should().Be(63);
        tray.MemoryText.Should().Be("Memory: 63 % in use (10.0 of 16.0 GB)");
        tray.LastAction.Should().BeEmpty();
        tray.Menu.Single(i => i.Id == TrayCompanionViewModel.MenuLastAction).Text.Should().Be("Last automatic action: none yet");

        features.Report(AutomaticFeatureIds.SpaceWatch, "C: has 40 days left");
        _now = _now.AddMinutes(10);
        features.Report(AutomaticFeatureIds.Autopilot, "Trimmed chrome.exe: 300 MB moved out of RAM");
        _now = _now.AddMinutes(5);

        tray.LastAction.Should().Be("Memory Autopilot (5 min ago): Trimmed chrome.exe: 300 MB moved out of RAM");
        tray.Tooltip.Length.Should().BeLessThanOrEqualTo(TrayCompanionViewModel.TooltipLimit);
        tray.Tooltip.Should().StartWith("Winhance. Memory: 63 % in use");

        _memory = (16 * GB, 1 * GB);
        tray.Refresh().Should().BeTrue("the bar changed");
        tray.MemoryPercent.Should().Be(94);
        tray.Refresh().Should().BeFalse("nothing changed since");
    }

    [Fact]
    public void The_Icon_Follows_The_Show_Tray_Icon_Setting_On_The_Automatic_Page()
    {
        using var features = Features();
        var tray = Tray(features);
        var page = new AutomaticViewModel(features, dispatch: a => a());
        var changed = 0;
        tray.Changed += (_, _) => changed++;

        tray.IsVisible.Should().BeTrue("the icon is on unless turned off");
        page.ShowTrayIcon.Should().BeTrue();

        page.ShowTrayIcon = false;

        tray.IsVisible.Should().BeFalse();
        changed.Should().BeGreaterThan(0, "the icon is told to hide");
        using var again = Features();
        again.IsOn(AutomaticFeatureIds.TrayIcon).Should().BeFalse("the setting is remembered");
        again.All.Should().NotContain(f => f.Id == AutomaticFeatureIds.TrayIcon, "it is a setting, not an automatic feature");
        new AutomaticViewModel(again, dispatch: a => a()).ShowTrayIcon.Should().BeFalse();
    }

    [Fact]
    public void The_Memory_Bar_Fills_From_The_Bottom_And_Turns_Red_When_Memory_Is_Short()
    {
        const int size = 16;
        var half = TrayIconPainter.Pixels(50, paused: false, size);
        var full = TrayIconPainter.Pixels(95, paused: false, size);
        var paused = TrayIconPainter.Pixels(95, paused: true, size);
        int At(int[] p, int x, int y) => p[(y * size) + x];
        const int green = unchecked((int)0xFF22C55E);
        const int red = unchecked((int)0xFFEF4444);
        const int grey = unchecked((int)0xFF94A3B8);

        At(half, size / 2, size - 2).Should().Be(green);
        At(half, size / 2, 2).Should().NotBe(green, "the top half is empty at 50 %");
        At(full, size / 2, size - 2).Should().Be(red);
        At(paused, size / 2, size - 2).Should().Be(grey);
        At(half, 0, 0).Should().Be(0, "outside the bar is transparent");
    }
}
