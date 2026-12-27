using System.Globalization;
using FluentAssertions;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Winhance.Tests.Common;

public class LiveStatsTests(ITestOutputHelper output)
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Theory]
    [InlineData(0.0, DataRateUnit.Bytes, "0 B/s")]
    [InlineData(1536.0, DataRateUnit.Bytes, "1.50 KB/s")]
    [InlineData(1048575.0, DataRateUnit.Bytes, "1.00 MB/s")]
    [InlineData(5.0 * 1024 * 1024 * 1024 * 1024, DataRateUnit.Bytes, "5.00 TB/s")]
    [InlineData(12_500_000.0, DataRateUnit.Bits, "100 Mb/s")]
    [InlineData(52_428_800.0, DataRateUnit.Megabytes, "50.0 MB/s")]
    [InlineData(null, DataRateUnit.Bytes, "–")]
    [InlineData(double.NaN, DataRateUnit.Bits, "–")]
    public void Speeds_AreWrittenInTheChosenUnit(double? value, DataRateUnit unit, string text) =>
        DataRate.Format(value, unit, CultureInfo.InvariantCulture).Should().Be(text);

    [Fact]
    public void TimeLeft_ComesFromTheSpeedOfTheLastHalfMinute_AndIsLeftOutWhenUnknown()
    {
        var pulse = new WorkPulse(S(0));
        pulse.Look(S(1), true).Remaining.Should().BeNull("nothing was measured yet");
        for (var i = 0; i <= 10; i++)
        {
            pulse.Report(S(i), i / 100.0);
        }

        pulse.Look(S(10), true).Remaining!.Value.TotalSeconds.Should().BeApproximately(90, 1);
        // Ten times faster from here: the slow start is forgotten once it is out of the window.
        for (var i = 1; i <= 8; i++)
        {
            pulse.Report(S(40 + i), 0.1 + (i / 10.0));
        }

        pulse.Look(S(48), true).Remaining!.Value.TotalSeconds.Should().BeLessThan(6);
        pulse.Report(S(49), 0.05);
        pulse.Look(S(49), true).Remaining.Should().BeNull("the next step counts from the start again");
        pulse.Report(S(50), null);
        pulse.Look(S(50), true).Remaining.Should().BeNull();
    }

    [Fact]
    public void Silence_IsAHardPartWhileTheAppWorks_AndAStopWhenItDoesNothing()
    {
        var pulse = new WorkPulse(S(0));
        pulse.Report(S(0), 0.4);
        pulse.Look(S(9), false).State.Should().Be(PulseState.Working);
        for (var i = 10; i < 300; i++)
        {
            pulse.Look(S(i), true).State.Should().Be(PulseState.Busy);
        }

        pulse.Look(S(308), false).State.Should().Be(PulseState.Busy);
        pulse.Look(S(317), false).State.Should().Be(PulseState.Busy);
        pulse.Look(S(326), false).State.Should().Be(PulseState.Busy);
        pulse.Look(S(330), false).State.Should().Be(PulseState.Stopped);
        pulse.Look(S(900), false).State.Should().Be(PulseState.Busy, "nobody looked for minutes, so nothing is known about them");
        pulse.Look(S(910), false);
        pulse.Look(S(920), false);
        pulse.Look(S(930), false).State.Should().Be(PulseState.Stopped);
        pulse.Look(S(931), false).Remaining.Should().BeNull();
        pulse.Report(S(932), 0.41);
        pulse.Look(S(932), false).State.Should().Be(PulseState.Working);
    }

    [Fact]
    public void TheStrip_SaysHowFarHowLongAndWhenItStopped()
    {
        var work = new BackgroundWork();
        var time = S(0);
        var strip = new BackgroundStatusViewModel(work, a => a()) { Now = () => time };
        using (var job = work.Begin("Updating"))
        {
            for (var i = 0; i <= 10; i++)
            {
                time = S(i);
                job.Report(i / 100.0);
            }

            strip.Pulse.Should().Be("10 % · about 2 min left");
            strip.IsStopped.Should().BeFalse();
            strip.Beat(S(25), true);
            strip.Pulse.Should().Contain("still working");
            for (var i = 26; i <= 70; i++)
            {
                strip.Beat(S(i), false);
            }

            strip.IsStopped.Should().BeTrue();
            strip.IsSpinning.Should().BeFalse("nothing may move when the work does not");
            strip.Pulse.Should().StartWith("10 %").And.Contain("may have stopped");
            strip.Progress.Should().Be(10, "the bar never moves by itself");
        }

        strip.Pulse.Should().BeEmpty();
        strip.IsStopped.Should().BeFalse();
    }

    [Fact]
    public void ThisPc_GivesRealReadings_Cheaply()
    {
        using var reader = new SystemLoadReader();
        reader.Read();
        Thread.Sleep(300);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var load = reader.Read();
        output.WriteLine($"{watch.Elapsed.TotalMilliseconds:0.0} ms  {load}");
        load.CpuPercent.Should().BeInRange(0, 100);
        load.MemoryTotal.Should().BeGreaterThan(1L << 30);
        load.MemoryUsed.Should().BeInRange(1, load.MemoryTotal);
        if (load.GpuPercent != null)
        {
            load.GpuPercent.Should().BeInRange(0, 100);
        }
    }

    [Fact]
    public void WorkOfAStartedProgram_CountsAsOwnWork()
    {
        using var reader = new SystemLoadReader();
        using var helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -Command \"$e=(Get-Date).AddSeconds(20); while((Get-Date) -lt $e){}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Thread.Sleep(1000);
            reader.Read(true);
            Thread.Sleep(500);
            reader.Read(true).OwnCpuPercentOfOneCore.Should().BeGreaterThan(30);
        }
        finally
        {
            helper.Kill();
        }
    }

    [Fact]
    public void AnyPage_IsFollowedByItsOwnBusyTextAndPercentage()
    {
        var time = S(0);
        var work = new PageWorkViewModel { Now = () => time };
        var page = new Page();
        work.Follow(page);
        work.Follow(page);
        work.Beat(S(5), true);
        work.IsVisible.Should().BeFalse("it is not busy");

        page.Set(busy: true, "Reading", 0);
        work.Beat(S(1), true);
        work.IsVisible.Should().BeFalse("short work is not announced");
        work.Beat(S(3), true);
        (work.IsVisible, work.Title, work.IsIndeterminate).Should().Be((true, "Reading", true));
        for (var i = 1; i <= 10; i++)
        {
            time = S(i);
            page.Set(true, "Comparing", i * 5);
        }

        work.Beat(S(10), true);
        (work.Title, work.Progress, work.IsIndeterminate).Should().Be(("Comparing", 50.0, false));
        work.Pulse.Should().Be("50 % · about 10 s left");
        for (var i = 11; i <= 60; i++)
        {
            work.Beat(S(i), false);
        }

        (work.IsStopped, work.IsSpinning, work.Progress).Should().Be((true, false, 50.0));
        page.Set(false, "Done", 100);
        work.Beat(S(61), false);
        (work.IsVisible, work.IsStopped).Should().Be((false, false));
    }

    [Fact]
    public void AMissingReading_IsADash_NotAZero()
    {
        var stats = new LiveStatsViewModel(new Fixed());
        stats.Show(new SystemLoad(null, null, 1, 2, null, null, null, null, null, 0, 0));
        stats.Gpu.Value.Should().Be("–");
        stats.Cpu.Value.Should().Be("–");
        stats.Disk.Value.Should().Be("R –  W –");
    }

    private sealed class Page : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public bool IsBusy { get; private set; }

        public string StatusMessage { get; private set; } = string.Empty;

        public double Progress { get; private set; }

        public void Set(bool busy, string text, double progress)
        {
            (IsBusy, StatusMessage, Progress) = (busy, text, progress);
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    private sealed class Fixed : ISystemLoadReader
    {
        public SystemLoad Read(bool withHelpers) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
