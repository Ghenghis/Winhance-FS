using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>2.3 (plan Z17): switches, last results and the timed pause of the automatic features.</summary>
public sealed class AutomaticFeaturesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-automatic-" + Guid.NewGuid().ToString("N")[..10]);
    private DateTime _now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    public AutomaticFeaturesTests() => Directory.CreateDirectory(_dir);

    private string File => Path.Combine(_dir, "automatic-features.json");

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

    private AutomaticFeatures Make(IBackgroundWork? work = null) => new(work, null, File, () => _now);

    [Fact]
    public void Every_Feature_Is_Listed_Once_And_On_Until_Turned_Off()
    {
        using var f = Make();
        f.All.Select(a => a.Id).Should().OnlyHaveUniqueItems().And.HaveCount(15);
        f.All.Should().OnlyContain(a => a.IsOn && a.LastResult == null && a.LastRun == null);
        f.IsOn("not-a-feature").Should().BeTrue();
    }

    [Fact]
    public void A_Switch_Is_Remembered_Across_Starts()
    {
        using (var f = Make())
        {
            f.SetOn(AutomaticFeatureIds.SpaceWatch, false);
            f.IsOn(AutomaticFeatureIds.SpaceWatch).Should().BeFalse();
        }

        using var again = Make();
        again.IsOn(AutomaticFeatureIds.SpaceWatch).Should().BeFalse();
        again.IsOn(AutomaticFeatureIds.Tripwire).Should().BeTrue();
        again.SetOn(AutomaticFeatureIds.SpaceWatch, true);
        using var third = Make();
        third.IsOn(AutomaticFeatureIds.SpaceWatch).Should().BeTrue();
    }

    [Fact]
    public void Last_Results_Are_Saved_Late_But_Not_Lost()
    {
        using (var f = Make())
        {
            f.Report(AutomaticFeatureIds.HealthWatch, "  2 disks healthy  ");
            System.IO.File.Exists(File).Should().BeFalse("results are saved at most every few minutes, not at once");
        } // closing saves them

        using var again = Make();
        var row = again.All.Single(a => a.Id == AutomaticFeatureIds.HealthWatch);
        row.LastResult.Should().Be("2 disks healthy");
        row.LastRun.Should().Be(_now);
    }

    [Fact]
    public void A_Damaged_File_Starts_With_Everything_On()
    {
        System.IO.File.WriteAllText(File, "{ not json");
        using var f = Make();
        f.All.Should().OnlyContain(a => a.IsOn);
    }

    [Fact]
    public void A_Bound_Switch_Reads_And_Writes_The_Features_Own_Setting()
    {
        var own = true;
        using var f = Make();
        f.Bind(AutomaticFeatureIds.ForegroundBoost, () => own, on => own = on);
        f.SetOn(AutomaticFeatureIds.ForegroundBoost, false);
        own.Should().BeFalse();
        own = true;
        f.IsOn(AutomaticFeatureIds.ForegroundBoost).Should().BeTrue("the feature's own setting is the truth");
        System.IO.File.Exists(File).Should().BeFalse("nothing of a bound switch is stored here");
    }

    [Fact]
    public void Watchers_Hear_Each_Change_And_Changed_Is_Raised()
    {
        var heard = new List<bool>();
        var changed = 0;
        using var f = Make();
        f.Watch(AutomaticFeatureIds.MemoryHistory, heard.Add);
        f.Changed += (_, _) => changed++;
        f.SetOn(AutomaticFeatureIds.MemoryHistory, false);
        f.SetOn(AutomaticFeatureIds.MemoryHistory, false); // no change: nothing heard
        f.SetOn(AutomaticFeatureIds.MemoryHistory, true);
        heard.Should().Equal(false, true);
        changed.Should().Be(2);
    }

    [Fact]
    public void Pause_For_An_Hour_Pauses_All_Work_And_Resumes_By_Itself()
    {
        var work = new BackgroundWork();
        using var f = Make(work);
        f.PauseFor(TimeSpan.FromHours(1));
        work.IsPausedByUser.Should().BeTrue();
        f.PausedUntil.Should().Be(_now.AddHours(1));

        _now = _now.AddMinutes(59);
        f.ResumeIfDue();
        work.IsPaused.Should().BeTrue();

        _now = _now.AddMinutes(2);
        f.ResumeIfDue();
        work.IsPaused.Should().BeFalse();
        f.PausedUntil.Should().BeNull();
    }

    [Fact]
    public void Resume_On_The_Strip_Ends_A_Timed_Pause_And_Pause_Until_Resumed_Has_No_End()
    {
        var work = new BackgroundWork();
        using var f = Make(work);
        f.PauseFor(TimeSpan.FromHours(1));
        work.Resume();
        f.PausedUntil.Should().BeNull();

        f.PauseFor(TimeSpan.FromHours(1));
        f.PauseUntilResumed();
        f.PausedUntil.Should().BeNull();
        work.IsPausedByUser.Should().BeTrue();
        _now = _now.AddHours(2);
        f.ResumeIfDue();
        work.IsPausedByUser.Should().BeTrue("a pause with no end waits for Resume");
        f.ResumeAll();
        work.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task A_Feature_That_Is_Off_Skips_Its_Runs()
    {
        using var f = Make();
        f.SetOn(AutomaticFeatureIds.SpaceWatch, false);
        var reads = 0;
        var timings = new SpaceWatchTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(20));
        using var watch = new SpaceWatchService(null, null, null, timings, null, Path.Combine(_dir, "space.json"),
            () =>
            {
                Interlocked.Increment(ref reads);
                return Array.Empty<DriveReading>();
            },
            features: f);
        await watch.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        Volatile.Read(ref reads).Should().Be(0);

        f.SetOn(AutomaticFeatureIds.SpaceWatch, true);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref reads) == 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        await watch.StopAsync(CancellationToken.None);
        Volatile.Read(ref reads).Should().BeGreaterThan(0, "turned on again, it runs by itself");
    }

    [Fact]
    public void Summaries_Say_What_Each_Feature_Found_In_A_Line()
    {
        AutomaticFeatureReporter.Duplicates(0).Should().Be("No new download is a copy of a file you have");
        AutomaticFeatureReporter.Duplicates(3).Should().Be("3 downloads you already have are listed");
        AutomaticFeatureReporter.Tripwire(true, 4, 0).Should().Be("Watching 4 folder(s); no alerts");
        AutomaticFeatureReporter.Tripwire(false, 4, 1).Should().Be("Not watching");
        AutomaticFeatureReporter.History(new MemoryHistoryStatus(true, _now.AddDays(-7), _now, 10, 11 * 1024 * 1024, false, null))
            .Should().Be("Recording every 30 s; 7 day(s) kept, 11 MB");
        AutomaticFeatureReporter.Deleted(new RecentlyDeletedList(_now, Array.Empty<RecentlyDeletedFile>()) { Problems = new[] { "E: busy" } })
            .Should().Be("0 files deleted in the last 7 days listed; 1 drive(s) could not be read");
        SpaceWatchService.Summary(new SpaceWatchReport(
            new[]
            {
                new DriveTrend(@"C:\", 100, 10, -5, 2.4, SpaceTrendState.Filling, 0, TimeSpan.FromDays(2)),
                new DriveTrend(@"D:\", 100, 50, 0, null, SpaceTrendState.Steady, 0, TimeSpan.FromDays(2)),
            },
            Array.Empty<FolderGrowth>(),
            true,
            _now)).Should().Be("C: full in about 2 days, D: steady");
    }

    [Fact]
    public void The_Reporter_Writes_A_Line_When_A_Feature_Announces_A_Change()
    {
        using var f = Make();
        var tripwire = new FakeTripwire();
        using var reporter = new AutomaticFeatureReporter(f).Follow(tripwire: tripwire);
        f.All.Single(a => a.Id == AutomaticFeatureIds.Tripwire).LastResult.Should().Be("Not watching");
        tripwire.IsWatching = true;
        tripwire.Raise();
        f.All.Single(a => a.Id == AutomaticFeatureIds.Tripwire).LastResult.Should().Be("Watching 2 folder(s); no alerts");
        reporter.Dispose();
        tripwire.IsWatching = false;
        tripwire.Raise();
        f.All.Single(a => a.Id == AutomaticFeatureIds.Tripwire).LastResult.Should().Be("Watching 2 folder(s); no alerts", "it stopped following");
    }

    [Fact]
    public void The_Page_Lists_Every_Feature_And_Its_Switch_Changes_The_Feature()
    {
        using var f = Make();
        f.Report(AutomaticFeatureIds.SpaceWatch, "C: steady");
        var vm = new AutomaticViewModel(f, new BackgroundWork(), dispatch: a => a(), utcNow: () => _now.AddMinutes(5));
        vm.Features.Should().HaveCount(15);
        var space = vm.Features.Single(r => r.Id == AutomaticFeatureIds.SpaceWatch);
        space.LastResult.Should().Be("C: steady");
        space.LastRun.Should().Be("5 min ago");
        space.IsOn = false;
        f.IsOn(AutomaticFeatureIds.SpaceWatch).Should().BeFalse();
        vm.PauseState.Should().StartWith("Running");
        vm.PauseForAnHourCommand.Execute(null);
        vm.IsPaused.Should().BeTrue();
        vm.PauseState.Should().StartWith("Paused until");
        vm.ResumeCommand.Execute(null);
        vm.IsPaused.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, "just now")]
    [InlineData(30, "30 min ago")]
    [InlineData(180, "3 h ago")]
    public void Ages_Read_Naturally(int minutes, string expected)
    {
        AutomaticViewModel.Ago(_now.AddMinutes(-minutes), _now).Should().Be(expected);
        AutomaticViewModel.Ago(null, _now).Should().Be("not run yet");
    }

    private sealed class FakeTripwire : IRansomwareTripwire
    {
        public event EventHandler? Changed;

        public IReadOnlyList<string> Folders { get; } = new[] { @"C:\A", @"C:\B" };

        public bool IsWatching { get; set; }

        public IReadOnlyList<TripwireIncident> GetIncidents() => Array.Empty<TripwireIncident>();

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

        public Task<TripwireEndResult> EndProgramAsync(int incidentId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string? CannotEnd(int incidentId) => null;

        public void Dismiss(int incidentId) => throw new NotSupportedException();
    }
}
