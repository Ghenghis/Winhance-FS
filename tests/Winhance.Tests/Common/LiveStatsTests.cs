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

        pulse.Look(S(310), false).State.Should().Be(PulseState.Busy);
        pulse.Look(S(330), false).State.Should().Be(PulseState.Stopped);
        pulse.Look(S(331), false).Remaining.Should().BeNull();
        pulse.Report(S(332), 0.41);
        pulse.Look(S(332), false).State.Should().Be(PulseState.Working);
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
            strip.Beat(S(70), false);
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
    public void AMissingReading_IsADash_NotAZero()
    {
        var stats = new LiveStatsViewModel(new Fixed());
        stats.Show(new SystemLoad(null, null, 1, 2, null, null, null, null, null, 0, 0));
        stats.Gpu.Value.Should().Be("–");
        stats.Cpu.Value.Should().Be("–");
        stats.Disk.Value.Should().Be("R –  W –");
    }

    private sealed class Fixed : ISystemLoadReader
    {
        public SystemLoad Read() => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
