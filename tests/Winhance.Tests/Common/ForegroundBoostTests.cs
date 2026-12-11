using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>2.2 (plan Z11): Winhance's own background work is held while a game or heavy program is in front.</summary>
public sealed class ForegroundBoostTests : IDisposable
{
    private const int Own = 1000;
    private const int GamePid = 4242;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-fg-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSource _source = new();
    private DateTime _now = new(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);

    public ForegroundBoostTests()
    {
        Directory.CreateDirectory(_root);
        BackgroundStatusViewModel.AnimationsOn = () => true;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static ForegroundSample Window(
        string process = "notepad.exe",
        string? path = @"C:\Windows\notepad.exe",
        string? description = null,
        int state = 5,
        bool covers = false,
        bool caption = true,
        bool shell = false,
        int pid = GamePid) => new(pid, process, path, description, state, covers, caption, shell);

    private static ForegroundSample Game(string description = "Space Racer") => Window(
        "racer.exe", @"D:\SteamLibrary\steamapps\common\Space Racer\racer.exe", description, state: 3, covers: true, caption: false);

    // ---- detection ----

    [Fact]
    public void A_Full_Screen_Game_Presentation_Or_Borderless_Full_Screen_Window_Counts()
    {
        ForegroundWatchService.Classify(Window("game.exe", @"C:\Games\game.exe", "Big Game", state: 3, covers: true, caption: false), Own)
            .Should().Be(new ForegroundProgram("Big Game", "game.exe", GamePid, ForegroundReason.FullScreenGame));
        ForegroundWatchService.Classify(Window("POWERPNT.EXE", @"C:\Office\POWERPNT.EXE", state: 4), Own)!
            .Reason.Should().Be(ForegroundReason.Presentation);
        ForegroundWatchService.Classify(Window("video.exe", @"C:\Apps\video.exe", state: 2, covers: true, caption: false), Own)!
            .Reason.Should().Be(ForegroundReason.FullScreen, "a borderless window covering its screen");
        ForegroundWatchService.Classify(Window("player.exe", @"C:\Apps\player.exe", state: 2), Own)!
            .Reason.Should().Be(ForegroundReason.FullScreen, "Windows says a full-screen program is running");
        ForegroundWatchService.Classify(Window("player.exe", @"C:\Apps\player.exe", state: 5, covers: true, caption: false), Own)!
            .Name.Should().Be("player", "without a description the file name is used");
    }

    [Fact]
    public void A_Game_From_A_Game_Library_Counts_Even_In_A_Window()
    {
        var windowed = Window("racer.exe", @"D:\SteamLibrary\steamapps\common\Space Racer\racer.exe", "Space Racer");
        ForegroundWatchService.Classify(windowed, Own)!.Reason.Should().Be(ForegroundReason.GameLibrary);
        ForegroundWatchService.Classify(Window("game.exe", @"C:\XboxGames\Forza\Content\game.exe"), Own)!.Reason.Should().Be(ForegroundReason.GameLibrary);
        ForegroundWatchService.Classify(Window("EpicGamesLauncher.exe", @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe"), Own)
            .Should().BeNull("a launcher is not a game");
        ForegroundWatchService.Classify(Window("steam.exe", @"C:\Program Files (x86)\Steam\steam.exe"), Own).Should().BeNull();
    }

    [Fact]
    public void Ordinary_Windows_Winhance_Itself_The_Desktop_And_The_Lock_Screen_Do_Not_Count()
    {
        ForegroundWatchService.Classify(null, Own).Should().BeNull("nothing in front");
        ForegroundWatchService.Classify(Window(), Own).Should().BeNull("an ordinary window");
        ForegroundWatchService.Classify(Window(covers: true, caption: true), Own).Should().BeNull("a maximised window with a title bar");
        ForegroundWatchService.Classify(Window("Winhance.exe", @"C:\Winhance\Winhance.exe", state: 3, covers: true, caption: false, pid: Own), Own)
            .Should().BeNull("Winhance itself");
        ForegroundWatchService.Classify(Window("explorer.exe", @"C:\Windows\explorer.exe", covers: true, caption: false, shell: true), Own)
            .Should().BeNull("the desktop covers the screen");
        ForegroundWatchService.Classify(Window("LockApp.exe", @"C:\Windows\SystemApps\LockApp.exe", state: 2, covers: true, caption: false), Own)
            .Should().BeNull("the lock screen");
        ForegroundWatchService.Classify(Game() with { NotificationState = 1 }, Own)
            .Should().BeNull("the PC is locked or the screen saver runs: background work may run");
    }

    [Fact]
    public void Windows_Is_Asked_About_The_Window_In_Front_Without_Failing()
    {
        var sample = new SystemForegroundSource().Read();
        if (sample != null)
        {
            sample.ProcessId.Should().BePositive();
            sample.NotificationState.Should().BeInRange(0, 7);
        }
    }

    // ---- hysteresis ----

    [Fact]
    public void A_Game_Counts_After_Five_Seconds_And_Stops_Counting_Fifteen_Seconds_After_It_Left()
    {
        var h = new ForegroundHysteresis(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        var game = new ForegroundProgram("Space Racer", "racer.exe", GamePid, ForegroundReason.FullScreenGame);
        var t = _now;

        h.Update(t, game).Should().BeFalse();
        h.Update(t.AddSeconds(4), game).Should().BeFalse("not yet five seconds");
        h.Update(t.AddSeconds(5), game).Should().BeTrue();
        h.Current.Should().Be(game);

        h.Update(t.AddSeconds(10), null).Should().BeFalse("alt-tab away");
        h.Update(t.AddSeconds(20), null).Should().BeFalse();
        h.Update(t.AddSeconds(22), game).Should().BeFalse("back within 15 s: still held, no flap");
        h.Update(t.AddSeconds(30), null).Should().BeFalse();
        h.Update(t.AddSeconds(44), null).Should().BeFalse("14 s away");
        h.Update(t.AddSeconds(45), null).Should().BeTrue("15 s away");
        h.Current.Should().BeNull();
    }

    [Fact]
    public void A_Short_Blip_Does_Not_Count()
    {
        var h = new ForegroundHysteresis(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        var game = new ForegroundProgram("Video", "video.exe", 7, ForegroundReason.FullScreen);

        h.Update(_now, game);
        h.Update(_now.AddSeconds(3), null);
        h.Update(_now.AddSeconds(4), game).Should().BeFalse("the five seconds start again");
        h.Update(_now.AddSeconds(8), game).Should().BeFalse();
        h.Update(_now.AddSeconds(9), game).Should().BeTrue();
    }

    // ---- holding background work ----

    [Fact]
    public void Background_Work_Is_Held_While_A_Game_Is_In_Front_And_Carries_On_After()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work);
        var changes = 0;
        watch.Changed += (_, _) => changes++;
        using var job = work.Begin("Updating the inside-files index");

        _source.Sample = Game();
        Run(watch, 4);
        (work.IsPaused, watch.IsHeavyInFront).Should().Be((false, false), "not yet five seconds");
        Run(watch, 2);

        watch.IsHeavyInFront.Should().BeTrue();
        watch.Program!.Name.Should().Be("Space Racer");
        (work.IsPaused, work.IsPausedByUser, work.HeldFor).Should().Be((true, false, "Space Racer"));
        job.Paused.IsCancellationRequested.Should().BeTrue("a running job is told to stop");
        work.WaitWhilePausedAsync().IsCompleted.Should().BeFalse("new work waits");
        changes.Should().Be(1);

        _source.Sample = Window();
        Run(watch, 14);
        work.IsPaused.Should().BeTrue("held until it has been gone for 15 s");
        Run(watch, 2);
        (work.IsPaused, work.HeldFor, watch.IsHeavyInFront, watch.Program).Should().Be((false, null, false, null));
        work.WaitWhilePausedAsync().IsCompleted.Should().BeTrue();
        changes.Should().Be(2);
    }

    [Fact]
    public void A_Pause_The_User_Made_Is_Not_Undone_When_The_Game_Ends()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work);
        work.Pause();
        _source.Sample = Game();
        Run(watch, 6);
        (work.IsPaused, work.HeldFor).Should().Be((true, "Space Racer"));

        _source.Sample = Window();
        Run(watch, 16);

        (work.IsPaused, work.IsPausedByUser, work.HeldFor).Should().Be((true, true, null), "the user's pause stays");

        var other = new BackgroundWork();
        using var watch2 = NewWatch(other);
        _source.Sample = Game();
        Run(watch2, 6);
        other.Pause();
        _source.Sample = Window();
        Run(watch2, 16);
        (other.IsPaused, other.IsPausedByUser).Should().Be((true, true), "a pause made during the hold stays too");
    }

    [Fact]
    public void Resume_During_A_Hold_Holds_Again_When_Another_Game_Takes_Its_Place()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work);
        _source.Sample = Game();
        Run(watch, 6);
        work.Resume();
        Run(watch, 2);
        work.IsPaused.Should().BeFalse();

        _source.Sample = Game("Another Game"); // straight from one game to the next
        Run(watch, 2);

        work.HeldFor.Should().Be("Another Game", "the Resume was for the first game only");
    }

    [Fact]
    public void Resume_During_A_Hold_Ends_It_Until_That_Game_Leaves()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work);
        _source.Sample = Game();
        Run(watch, 6);
        work.IsPaused.Should().BeTrue();

        work.Resume();
        Run(watch, 30);
        (work.IsPaused, watch.IsHeavyInFront, watch.IsHolding).Should().Be((false, true, false), "the user chose to let work run");

        _source.Sample = Window();
        Run(watch, 16);
        _source.Sample = Game("Another Game");
        Run(watch, 6);
        work.HeldFor.Should().Be("Another Game", "the next game is held again");
    }

    [Fact]
    public void The_Switch_Turns_The_Hold_Off_And_On_And_Is_Remembered()
    {
        var file = Path.Combine(_root, "foreground-boost.json");
        var work = new BackgroundWork();
        using var watch = NewWatch(work, file);
        watch.HoldsBackgroundWork.Should().BeTrue("on by default");
        _source.Sample = Game();
        Run(watch, 6);
        work.IsPaused.Should().BeTrue();

        watch.SetHoldsBackgroundWork(false).Should().BeTrue("saved");
        (work.IsPaused, watch.IsHeavyInFront).Should().Be((false, true), "released at once; the state is still known (Autopilot)");
        Run(watch, 10);
        work.IsPaused.Should().BeFalse("not held while the switch is off");

        using (var restarted = NewWatch(new BackgroundWork(), file))
        {
            restarted.HoldsBackgroundWork.Should().BeFalse("remembered after a restart");
        }

        watch.SetHoldsBackgroundWork(true).Should().BeTrue();
        work.HeldFor.Should().Be("Space Racer", "held at once when switched on with a game in front");
    }

    [Fact]
    public void A_Switch_That_Cannot_Be_Saved_Says_So_And_Still_Applies()
    {
        var blocker = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocker, "x");
        var work = new BackgroundWork();
        using var watch = NewWatch(work, Path.Combine(blocker, "foreground-boost.json"));
        _source.Sample = Game();
        Run(watch, 6);

        watch.SetHoldsBackgroundWork(false).Should().BeFalse("the folder cannot be made");
        (watch.HoldsBackgroundWork, work.IsPaused).Should().Be((false, false));
    }

    [Fact]
    public void A_Source_That_Fails_Counts_As_Nothing_In_Front()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work);
        _source.Sample = Game();
        Run(watch, 6);
        _source.Fail = true;
        Run(watch, 16);
        (work.IsPaused, watch.IsHeavyInFront).Should().Be((false, false));
    }

    [Fact]
    public async Task The_Environment_Switch_Turns_The_Watch_Off()
    {
        var work = new BackgroundWork();
        Environment.SetEnvironmentVariable("WINHANCE_FOREGROUND_BOOST", "0");
        try
        {
            ForegroundWatchService.Enabled.Should().BeFalse();
            using var watch = new ForegroundWatchService(work, null, Path.Combine(_root, "fb.json"), _source,
                new ForegroundBoostTimings(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, TimeSpan.Zero), null, Own);
            _source.Sample = Game();
            await watch.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            _source.Reads.Should().Be(0, "nothing is looked at");
            work.IsPaused.Should().BeFalse();
            await watch.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_FOREGROUND_BOOST", null);
        }

        ForegroundWatchService.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task The_Running_Watch_Holds_And_Stop_Releases()
    {
        var work = new BackgroundWork();
        using var watch = new ForegroundWatchService(work, null, Path.Combine(_root, "fb.json"), _source,
            new ForegroundBoostTimings(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, TimeSpan.FromHours(1)), null, Own);
        _source.Sample = Game();
        await watch.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200 && work.HeldFor == null; i++)
        {
            await Task.Delay(10);
        }

        work.HeldFor.Should().Be("Space Racer");
        await watch.StopAsync(CancellationToken.None);
        work.IsPaused.Should().BeFalse("work is not left held when the app closes the watch");
    }

    // ---- the work list and the status strip ----

    [Fact]
    public async Task A_Hold_Pauses_Like_Pause_And_Release_Resumes_Unless_The_User_Paused()
    {
        var work = new BackgroundWork();
        var changes = 0;
        work.Changed += (_, _) => changes++;

        work.Hold("Game A");
        (work.IsPaused, work.IsPausedByUser, work.HeldFor).Should().Be((true, false, "Game A"));
        var wait = work.WaitWhilePausedAsync();
        work.Hold("Game B");
        work.HeldFor.Should().Be("Game B");
        changes.Should().Be(2, "a new reason is shown");
        work.Release();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        work.Pause();
        work.Hold("Game A");
        work.Release();
        (work.IsPaused, work.IsPausedByUser).Should().Be((true, true));
        work.Hold("Game A");
        work.Resume();
        (work.IsPaused, work.HeldFor).Should().Be((false, null), "Resume ends both");
    }

    [Fact]
    public void The_Strip_Says_Work_Is_Held_For_The_Game_And_Resume_Ends_The_Hold()
    {
        var work = new BackgroundWork();
        var vm = new BackgroundStatusViewModel(work, a => a());

        work.Hold("Space Racer");
        (vm.IsVisible, vm.IsPaused, vm.Title, vm.PauseLabel).Should().Be((true, true, "Background work held while Space Racer is in front", "Resume"));
        vm.Detail.Should().Contain("Space Racer");
        vm.PauseHint.Should().Contain("not held again until Space Racer leaves the front");

        work.Pause();
        vm.Title.Should().Be("Background work paused", "the user's own pause is what the strip shows");
        work.Resume();
        work.Hold("Space Racer");

        vm.TogglePauseCommand.Execute(null);
        (work.IsPaused, vm.IsVisible).Should().Be((false, false));
    }

    [Fact]
    public void The_Settings_Page_Switch_Shows_And_Changes_The_Boost()
    {
        var work = new BackgroundWork();
        using var watch = NewWatch(work, Path.Combine(_root, "settings-page.json"));
        var loc = new Mock<ILocalizationService>();
        loc.Setup(l => l.GetString(It.IsAny<string>())).Returns((string k) => k);
        loc.SetupGet(l => l.CurrentLanguage).Returns("en");
        var settings = new WinhanceSettingsViewModel(loc.Object, Mock.Of<IWindowManagementService>(), Mock.Of<IConfigurationService>(),
            Mock.Of<IUserPreferencesService>(), Mock.Of<IDialogService>(), foregroundBoost: watch);

        (settings.HasForegroundBoost, settings.HoldWhileGameInFront, settings.ForegroundBoostNotSaved).Should().Be((true, true, false));
        settings.HoldWhileGameInFront = false;
        (watch.HoldsBackgroundWork, settings.ForegroundBoostNotSaved).Should().Be((false, false));
        File.Exists(Path.Combine(_root, "settings-page.json")).Should().BeTrue("the choice is saved");
    }

    private ForegroundWatchService NewWatch(BackgroundWork work, string? file = null) =>
        new(work, null, file ?? Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json"), _source,
            ForegroundBoostTimings.Default, () => _now, Own);

    /// <summary>Polls once a second for <paramref name="seconds"/> seconds.</summary>
    private void Run(ForegroundWatchService watch, int seconds)
    {
        watch.Step();
        for (var i = 0; i < seconds; i++)
        {
            _now = _now.AddSeconds(1);
            watch.Step();
        }
    }

    private sealed class FakeSource : IForegroundSource
    {
        public ForegroundSample? Sample { get; set; }

        public bool Fail { get; set; }

        public int Reads { get; private set; }

        public ForegroundSample? Read()
        {
            Reads++;
            return Fail ? throw new InvalidOperationException("no access") : Sample;
        }
    }
}
