using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>2.0.0 Memory Cleaner page logic, with the engine mocked.</summary>
public sealed class MemoryCleanerViewModelTests
{
    private const ulong MB = 1024 * 1024;

    public MemoryCleanerViewModelTests()
    {
        // Sizes and counts below are written with "." and "," as this culture formats them.
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-US");
    }

    private static MemorySnapshot Snap(ulong availableMb, ulong freeMb = 100) =>
        new(DateTime.Now, 16384 * MB, availableMb * MB, 8000 * MB, 20000 * MB, 1000 * MB, 300 * MB, 200 * MB, 500 * MB, 300, 4000, 150000,
            new MemoryLists(0, freeMb * MB, 200 * MB, 0, new ulong[] { 0, 100 * MB, 200 * MB, 300 * MB, 400 * MB, 500 * MB, 600 * MB, 700 * MB }));

    private static ProcessEntry P(int id, string name, ulong mb, bool hung = false, bool critical = false, string? window = null, int session = 1) =>
        new(id, 1, name, $@"C:\Apps\{name}", null, session, mb * MB, mb * MB, 0, TimeSpan.Zero, null, 3, 50, window ?? (hung ? "Frozen" : null), hung, false, critical, false, Array.Empty<string>())
        {
            CreateTime = 1000 + id,
            CpuMeasured = true,
        };

    private static (MemoryCleanerViewModel Vm, Mock<IMemoryCleanerService> Service, List<string> Asked) Create(bool answer = true, string? settings = null)
    {
        var service = new Mock<IMemoryCleanerService>();
        service.SetupGet(s => s.IsElevated).Returns(true);
        service.Setup(s => s.GetSnapshot()).Returns(Snap(8000));
        var asked = new List<string>();
        var vm = new MemoryCleanerViewModel(service.Object, settings)
        {
            Confirm = (title, message) =>
            {
                asked.Add(message);
                return answer;
            },
        };
        return (vm, service, asked);
    }

    [Fact]
    public async Task Cleaning_Shows_What_Was_Freed_And_Every_Step()
    {
        var (vm, service, _) = Create();
        var before = Snap(4000, 100);
        var after = Snap(5024, 3000);
        service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryCleanResult(before, after, new[]
            {
                new MemoryOperationResult(MemoryOperation.TrimWorkingSets, true, null, TimeSpan.FromMilliseconds(400)),
                new MemoryOperationResult(MemoryOperation.CombinePages, true, null, TimeSpan.FromMilliseconds(20), 1975),
                new MemoryOperationResult(MemoryOperation.FlushRegistryCache, false, "access denied", TimeSpan.Zero),
            }));
        vm.Now = () => new DateTime(2026, 11, 30, 9, 25, 0);

        await vm.DeepCleanCommand.ExecuteAsync(null);

        service.Verify(s => s.CleanAsync(It.Is<IReadOnlyCollection<MemoryOperation>>(o => o.Count == 7), It.IsAny<CancellationToken>()));
        vm.LastResult.Should().Be("Deep clean at 09:25: 1.0 GB more available, 2.8 GB emptied; now 4.9 GB available. 1 operation(s) failed (see below).");
        vm.LastSteps.Select(s => s.Text).Should().Equal("✓ Trim all working sets (400 ms)", "✓ Combine identical pages (20 ms, 1,975 pages combined)", "✗ Flush the registry cache: access denied");
        vm.Snapshot.Should().BeSameAs(after);

        await vm.QuickCleanCommand.ExecuteAsync(null);
        service.Verify(s => s.CleanAsync(It.Is<IReadOnlyCollection<MemoryOperation>>(o => o.SequenceEqual(MemoryCleanerViewModel.QuickOperations)), It.IsAny<CancellationToken>()));

        foreach (var op in vm.Operations)
        {
            op.IsChecked = false;
        }

        await vm.CleanSelectedCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Be("Tick at least one operation.");
    }

    [Fact]
    public void The_Memory_Bar_Adds_Up_And_Compression_Off_Says_So()
    {
        var (vm, _, _) = Create();
        vm.Snapshot = Snap(3800, 1000) with { Compressed = 0 }; // available = 2800 MB standby + 1000 MB free
        vm.BarShares.Sum().Should().BeApproximately(1.0, 1e-9);
        vm.BarShares.Should().Equal(12384.0 / 16384, 200.0 / 16384, 2800.0 / 16384, 1000.0 / 16384); // in use without modified, modified, standby, free
        vm.CompressedText.Should().Be("off");
        vm.TotalText.Should().Be("16.0 GB");
        vm.InUseText.Should().Be("12.3 GB (77%)");
    }

    [Fact]
    public async Task Auto_Clean_Runs_Below_The_Threshold_At_Most_Every_Five_Minutes_And_Is_Remembered()
    {
        var file = Path.Combine(Path.GetTempPath(), "wfs-memory-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (vm, service, _) = Create(settings: file);
            service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MemoryCleanResult(Snap(1000), Snap(3000), Array.Empty<MemoryOperationResult>()));
            var now = new DateTime(2026, 11, 30, 10, 0, 0);
            vm.Now = () => now;
            vm.Snapshot = Snap(1000); // 6% available

            (await vm.AutoCleanIfNeededAsync()).Should().BeFalse("auto-clean is off");
            vm.IsAutoClean = true;
            vm.AutoThreshold = 10;
            (await vm.AutoCleanIfNeededAsync()).Should().BeTrue();
            vm.AutoStatus.Should().StartWith("Last auto-clean at 10:00");

            vm.Snapshot = Snap(1000);
            now = now.AddMinutes(2);
            (await vm.AutoCleanIfNeededAsync()).Should().BeFalse("the last one was 2 minutes ago");
            now = now.AddMinutes(4);
            (await vm.AutoCleanIfNeededAsync()).Should().BeTrue();
            vm.Snapshot = Snap(4000); // 24%
            now = now.AddMinutes(10);
            (await vm.AutoCleanIfNeededAsync()).Should().BeFalse("enough memory is available");
            service.Verify(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

            var reloaded = new MemoryCleanerViewModel(service.Object, file);
            reloaded.IsAutoClean.Should().BeTrue();
            reloaded.AutoThreshold.Should().Be(10);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Ending_Processes_Asks_First_Skips_Critical_Ones_And_Reports()
    {
        var (vm, service, asked) = Create();
        var list = new[] { P(10, "frozen.exe", 400, hung: true), P(11, "csrss.exe", 5, critical: true), P(12, "big.exe", 900) };
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(list);
        service.Setup(s => s.EndProcessAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, bool _, long _, CancellationToken _) => new ProcessActionResult(true, "ended", 400 * MB));

        await vm.RefreshProcessesAsync();
        vm.Processes.Select(p => p.Name).Should().Equal("big.exe", "frozen.exe", "csrss.exe"); // most memory first
        vm.ProcessSummary.Should().Contain("1 not responding");

        vm.SelectedProcesses.AddRange(vm.Processes);
        await vm.EndSelectedTreeCommand.ExecuteAsync(null);
        asked.Should().ContainSingle().Which.Should().Contain("End 2 process(es) and their child processes").And.Contain("frozen.exe (10)").And.NotContain("csrss");
        service.Verify(s => s.EndProcessAsync(10, true, 1010, It.IsAny<CancellationToken>())); // with its start time
        service.Verify(s => s.EndProcessAsync(12, true, 1012, It.IsAny<CancellationToken>()));
        service.Verify(s => s.EndProcessAsync(11, It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        vm.StatusMessage.Should().StartWith("Ended 2 of 2 process(es), 800 MB released. 1 skipped (Windows needs them)");

        vm.SelectedProcesses.Clear();
        vm.SelectedProcesses.Add(vm.Processes.Single(p => p.Name == "csrss.exe"));
        await vm.EndSelectedCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Contain("cannot be ended");
        asked.Should().HaveCount(1, "nothing to ask: it is refused");
    }

    [Fact]
    public async Task Declining_Ends_Nothing()
    {
        var (vm, service, asked) = Create(answer: false);
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "frozen.exe", 400, hung: true) });
        await vm.RefreshProcessesAsync();
        await vm.EndAllNotRespondingCommand.ExecuteAsync(null);
        asked.Should().ContainSingle();
        service.Verify(s => s.EndProcessAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Filters_Find_Hung_Background_And_Windowed_Processes()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            P(10, "frozen.exe", 400, hung: true), P(12, "helper.exe", 50), P(13, "editor.exe", 90, window: "notes.txt"), P(14, "svchost.exe", 30, session: 0),
        });
        await vm.RefreshProcessesAsync();
        vm.ProcessFilter = "Not responding";
        vm.Processes.Select(p => p.Id).Should().Equal(10);
        vm.ProcessFilter = "Background (no window)";
        vm.Processes.Select(p => p.Id).Should().Equal(12);
        vm.ProcessFilter = "Apps with a window";
        vm.Processes.Select(p => p.Id).Should().Equal(10, 13);
        vm.ProcessFilter = "All processes";
        vm.ProcessSearch = "notes";
        vm.Processes.Select(p => p.Id).Should().Equal(13);
        vm.ProcessSearch = "14";
        vm.Processes.Select(p => p.Id).Should().Equal(14);
    }

    [Fact]
    public async Task Trimming_Many_Processes_Adds_Up_What_Moved_Out()
    {
        var (vm, service, _) = Create();
        // Trim All Background acts on this Windows session only (CI runs tests as a service, in session 0).
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { P(12, "a.exe", 300, session: session), P(13, "b.exe", 200, session: session), P(14, "c.exe", 100, window: "C", session: session), P(15, "other.exe", 400, session: session + 1) });
        service.Setup(s => s.TrimProcess(It.IsAny<int>(), It.IsAny<long>())).Returns((int id, long _) => new ProcessActionResult(true, "ok", (ulong)(id * 10) * MB));
        await vm.RefreshProcessesAsync();
        await vm.TrimAllBackgroundCommand.ExecuteAsync(null);
        service.Verify(s => s.TrimProcess(12, 1012));
        service.Verify(s => s.TrimProcess(13, 1013));
        service.Verify(s => s.TrimProcess(14, It.IsAny<long>()), Times.Never, "it has a window");
        service.Verify(s => s.TrimProcess(15, It.IsAny<long>()), Times.Never, "another user's session");
        vm.StatusMessage.Should().Be("Trimmed 2 of 2 process(es): 250 MB moved out of RAM.");
    }

    [Fact]
    public async Task Services_Can_Be_Filtered_And_Force_Stopped_After_Asking()
    {
        var (vm, service, asked) = Create();
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceEntry("Stuck", "Stuck Service", ServiceState.StartPending, "Manual", 0, false, 0, false, null) { Stuck = true },
            new ServiceEntry("Run", "Running Service", ServiceState.Running, "Automatic", 50, true, 20 * MB, true, "Does things"),
            new ServiceEntry("Off", "Stopped Service", ServiceState.Stopped, "Disabled", 0, false, 0, false, null),
        });
        service.Setup(s => s.StopServiceAsync("Stuck", true, It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "Force-stopped Stuck"));

        await vm.RefreshServicesCommand.ExecuteAsync(null);
        vm.Services.Select(s => s.Name).Should().Equal("Run");
        vm.ServiceSummary.Should().Be("1 of 3 services; 1 running; 1 stuck");
        vm.Services[0].ProcessText.Should().Be("50 (shared)");
        vm.ServiceFilter = "Starting or stopping";
        vm.Services.Single().StateText.Should().Be("Starting (stuck)");

        vm.SelectedServices.Add(vm.Services.Single());
        await vm.ForceStopSelectedServicesCommand.ExecuteAsync(null);
        asked.Single().Should().Contain("Force stop 1 service(s)").And.Contain("ends the process");
        service.Verify(s => s.StopServiceAsync("Stuck", true, It.IsAny<CancellationToken>()));
        vm.StatusMessage.Should().Be("Force stop: 1 of 1 done.");
    }

    [Fact]
    public async Task Suggestions_Are_Found_And_Applied()
    {
        var (vm, service, asked) = Create();
        var processes = new[] { P(10, "frozen.exe", 400, hung: true), P(20, "w.exe", 80), P(21, "w.exe", 80) };
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(processes);
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.EndNotResponding, "End frozen.exe (not responding)", "x", 400 * MB, new[] { 10 }) { ProcessCreateTimes = new[] { 1010L } },
            new MemorySuggestion(SuggestionKind.TrimGroup, "Trim all 2 copies of w.exe", "y", 160 * MB, new[] { 20, 21 }) { ProcessCreateTimes = new[] { 1020L, 1021L } },
        });
        service.Setup(s => s.EndProcessAsync(10, false, 1010, It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "Ended frozen.exe; 400 MB released", 400 * MB));
        service.Setup(s => s.TrimProcess(It.IsAny<int>(), It.IsAny<long>())).Returns(new ProcessActionResult(true, "ok", 70 * MB));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        vm.SuggestionSummary.Should().Be("2 suggestion(s), about 560 MB in all.");
        vm.Suggestions.Select(s => s.ActionText).Should().Equal("End", "Trim");

        await vm.ApplyAllSuggestionsCommand.ExecuteAsync(null);
        asked.Single().Should().Contain("End frozen.exe (not responding)").And.NotContain("Trim all");
        vm.Suggestions.Should().OnlyContain(s => s.Done);
        vm.Suggestions[0].Result.Should().Be("Ended frozen.exe; 400 MB released");
        vm.Suggestions[1].Result.Should().Be("Trimmed 2 process(es): 140 MB moved out of RAM");
    }

    [Fact]
    public async Task A_Partly_Failed_Trim_Is_Retried_Only_For_What_Was_Left()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(20, "w.exe", 80), P(21, "w.exe", 80) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.TrimGroup, "Trim all 2 copies of w.exe", "y", 160 * MB, new[] { 20, 21 }) { ProcessCreateTimes = new[] { 1020L, 1021L } },
        });
        service.Setup(s => s.TrimProcess(20, 1020)).Returns(new ProcessActionResult(true, "ok", 70 * MB));
        service.SetupSequence(s => s.TrimProcess(21, 1021))
            .Returns(new ProcessActionResult(false, "access denied"))
            .Returns(new ProcessActionResult(true, "ok", 60 * MB));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[0]);
        vm.Suggestions[0].Done.Should().BeFalse("one process is left");
        vm.Suggestions[0].Result.Should().Be("Trimmed 1 of 2 process(es): 70 MB moved out of RAM; try again for the rest");

        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[0]);
        vm.Suggestions[0].Done.Should().BeTrue();
        vm.Suggestions[0].Result.Should().Be("Trimmed 2 process(es): 130 MB moved out of RAM");
        service.Verify(s => s.TrimProcess(20, 1020), Times.Once, "what was trimmed is not trimmed again");
    }

    [Fact]
    public async Task A_Failed_Read_Leaves_Both_Lists_As_They_Were()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "a.exe", 100) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("service manager unavailable"));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Be("Could not look: service manager unavailable");
        vm.ProcessFilter = "All processes";
        vm.Processes.Should().BeEmpty("the process list is replaced only when both reads succeed");
        service.Verify(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>()), Times.Never);
    }

    [Fact]
    public async Task A_Rebuilt_List_Asks_The_View_To_Keep_The_Selection()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { P(10, "a.exe", 100), P(11, "b.exe", 200) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceEntry("Svc", "A Service", ServiceState.Running, "Manual", 50, false, 0, true, null) });
        await vm.RefreshProcessesAsync();
        await vm.RefreshServicesAsync();

        IReadOnlySet<(int Id, long Created)>? processes = null;
        IReadOnlySet<string>? services = null;
        vm.ProcessSelectionRestore += keys => processes = keys;
        vm.ServiceSelectionRestore += names => services = names;
        vm.SelectedProcesses.Add(vm.Processes.Single(p => p.Id == 10));
        vm.SelectedServices.Add(vm.Services.Single());

        await vm.RefreshProcessesAsync(); // as the refresh after ending another process does
        await vm.RefreshServicesAsync();
        processes.Should().BeEquivalentTo(new[] { (10, 1010L) }, "the same process: ID and start time");
        services.Should().BeEquivalentTo(new[] { "Svc" });
    }

    [Fact]
    public async Task A_Section_Filled_By_The_Scan_Is_Not_Read_Again()
    {
        var (vm, service, _) = Create();
        var gate = new TaskCompletionSource<IReadOnlyList<ProcessEntry>>();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).Returns(gate.Task);
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(Array.Empty<MemorySuggestion>());

        var scan = vm.FindWhatToCleanCommand.ExecuteAsync(null);
        vm.IsProcessesSection = true; // opened during the scan
        gate.SetResult(new[] { P(10, "a.exe", 100) });
        await scan;
        await Task.Delay(50);
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once, "the scan already read the processes");
        vm.Processes.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Section_Left_Empty_Loads_When_The_Page_Comes_Back()
    {
        var (vm, service, _) = Create();
        var gate = new TaskCompletionSource<MemoryCleanResult>();
        service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>())).Returns(gate.Task);
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "a.exe", 100) });

        var clean = vm.DeepCleanCommand.ExecuteAsync(null);
        vm.IsProcessesSection = true; // deferred: the clean runs
        vm.IsActive = true;
        vm.IsActive = false; // page left: the deferred load is dropped
        gate.SetResult(new MemoryCleanResult(Snap(4000), Snap(4000), Array.Empty<MemoryOperationResult>()));
        await clean;
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);

        vm.IsActive = true; // back on the page
        await Task.Delay(50);
        vm.IsActive = false; // stop the page timer
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once);
        vm.Processes.Should().ContainSingle();
    }

    [Fact]
    public async Task The_Busy_Flag_Is_Held_While_A_Confirmation_Is_Open()
    {
        var (vm, service, _) = Create();
        var busyWhileAsked = new List<bool>();
        var competing = new List<Task<MemoryCleanResult?>>();
        var answer = false;
        vm.Confirm = (_, _) =>
        {
            busyWhileAsked.Add(vm.IsBusy);
            // A clean started while the dialog is open (auto-clean, a click) must be turned away by the busy flag.
            competing.Add(vm.CleanAsync(MemoryCleanerViewModel.QuickOperations, "Quick clean"));
            return answer;
        };
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "frozen.exe", 400, hung: true) });
        service.Setup(s => s.EndProcessAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "ended"));
        await vm.RefreshProcessesAsync();

        await vm.EndAllNotRespondingCommand.ExecuteAsync(null);
        vm.IsBusy.Should().BeFalse("No releases it");

        answer = true;
        await vm.EndAllNotRespondingCommand.ExecuteAsync(null);
        await vm.RestartExplorerCommand.ExecuteAsync(null);
        busyWhileAsked.Should().OnlyContain(b => b, "every confirmation is asked with the busy flag held");
        busyWhileAsked.Should().HaveCount(3);
        (await Task.WhenAll(competing)).Should().OnlyContain(r => r == null);
        service.Verify(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()), Times.Never, "no clean ran while a confirmation was open");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Apply_All_Tells_Retryable_Failures_From_Ones_That_Need_A_New_Scan()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(20, "w.exe", 80), P(21, "w.exe", 80), P(30, "x.exe", 300) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.TrimGroup, "Trim all 2 copies of w.exe", "y", 160 * MB, new[] { 20, 21 }) { ProcessCreateTimes = new[] { 1020L, 0L } },
            new MemorySuggestion(SuggestionKind.TrimIdle, "Trim x.exe", "z", 300 * MB, new[] { 30 }) { ProcessCreateTimes = new[] { 1030L } },
        });
        service.Setup(s => s.TrimProcess(20, 1020)).Returns(new ProcessActionResult(true, "ok", 70 * MB));
        service.Setup(s => s.TrimProcess(30, 1030)).Returns(new ProcessActionResult(false, "access denied"));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        await vm.ApplyAllSuggestionsCommand.ExecuteAsync(null);
        vm.Suggestions[0].NeedsRescan.Should().BeTrue("its only untrimmed process has no recorded identity");
        vm.Suggestions[1].NeedsRescan.Should().BeFalse("its process can be tried again");
        vm.StatusMessage.Should().Contain("(1 failed; they can be tried again)").And.Contain("(1 need Find What to Clean again)");

        await vm.ApplyAllSuggestionsCommand.ExecuteAsync(null); // only the retryable one runs again
        service.Verify(s => s.TrimProcess(20, 1020), Times.Once);
        service.Verify(s => s.TrimProcess(30, 1030), Times.Exactly(2));
    }

    [Fact]
    public async Task A_Group_Member_Without_An_Identity_Keeps_The_Suggestion_Open()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(20, "w.exe", 80), P(21, "w.exe", 80) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.TrimGroup, "Trim all 2 copies of w.exe", "y", 160 * MB, new[] { 20, 21 }) { ProcessCreateTimes = new[] { 1020L, 0L } },
        });
        service.Setup(s => s.TrimProcess(20, 1020)).Returns(new ProcessActionResult(true, "ok", 70 * MB));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        await vm.ApplyAllSuggestionsCommand.ExecuteAsync(null);
        vm.Suggestions[0].Done.Should().BeFalse();
        vm.Suggestions[0].Result.Should().Be("Trimmed 1 of 2 process(es): 70 MB moved out of RAM; 1 could not be checked and were left alone (Find What to Clean again)");
        service.Verify(s => s.TrimProcess(21, It.IsAny<long>()), Times.Never);
    }

    [Fact]
    public async Task A_Stuck_Service_Suggestion_Stops_It_Only_If_It_Is_Still_Stuck()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ProcessEntry>());
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.ForceStopService, "Force stop Stuck Service (stuck stopping)", "z", 50 * MB, new[] { 300 }, "Stuck"),
        });
        service.Setup(s => s.ForceStopIfStuckAsync("Stuck", It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(false, "Stuck is no longer stuck (Running); nothing was sent to it"));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[0]);
        service.Verify(s => s.ForceStopIfStuckAsync("Stuck", It.IsAny<CancellationToken>()));
        service.Verify(s => s.StopServiceAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never, "a suggestion never sends an unconditional stop");
        vm.Suggestions[0].Done.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_During_Another_Operation_Does_Not_Take_Its_Busy_Flag()
    {
        var (vm, service, _) = Create();
        var gate = new TaskCompletionSource<MemoryCleanResult>();
        service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>())).Returns(gate.Task);
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "a.exe", 100) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());

        var clean = vm.DeepCleanCommand.ExecuteAsync(null);
        await vm.RefreshProcessesCommand.ExecuteAsync(null);
        await vm.RefreshServicesCommand.ExecuteAsync(null);
        vm.IsBusy.Should().BeTrue("the clean still runs");
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.GetServicesAsync(It.IsAny<CancellationToken>()), Times.Never);

        gate.SetResult(new MemoryCleanResult(Snap(4000), Snap(4000), Array.Empty<MemoryOperationResult>()));
        await clean;
        await vm.RefreshProcessesCommand.ExecuteAsync(null);
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once, "idle again: Refresh works");
    }

    [Fact]
    public async Task A_Section_Opened_While_Busy_Loads_Once_Even_When_The_Load_Fails()
    {
        var (vm, service, _) = Create();
        var gate = new TaskCompletionSource<MemoryCleanResult>();
        service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>())).Returns(gate.Task);
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no list"));

        var clean = vm.DeepCleanCommand.ExecuteAsync(null);
        vm.IsProcessesSection = true; // opened while the clean runs: waits for it
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);

        gate.SetResult(new MemoryCleanResult(Snap(4000), Snap(4000), Array.Empty<MemoryOperationResult>()));
        await clean;
        await Task.Delay(50);
        service.Verify(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once, "loaded once; the failure is not retried in a loop");
        vm.StatusMessage.Should().Be("Could not read processes: no list");
    }

    [Fact]
    public async Task A_Failed_Suggestion_Can_Be_Tried_Again()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "frozen.exe", 400, hung: true) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>()))
            .Returns(new[] { new MemorySuggestion(SuggestionKind.EndNotResponding, "End frozen.exe (not responding)", "x", 400 * MB, new[] { 10 }) { ProcessCreateTimes = new[] { 1010L } } });
        service.SetupSequence(s => s.EndProcessAsync(10, false, 1010, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the process list could not be read"))
            .ReturnsAsync(new ProcessActionResult(true, "Ended frozen.exe"));

        await vm.FindWhatToCleanCommand.ExecuteAsync(null);
        await vm.ApplyAllSuggestionsCommand.ExecuteAsync(null);
        vm.Suggestions[0].Done.Should().BeFalse();
        vm.Suggestions[0].Result.Should().Be("Failed: the process list could not be read");
        vm.StatusMessage.Should().Contain("1 failed; they can be tried again");

        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[0]);
        vm.Suggestions[0].Done.Should().BeTrue();
    }

    [Fact]
    public async Task A_Stale_Suggestion_Acts_Only_On_The_Process_It_Was_Made_For()
    {
        var (vm, service, _) = Create();
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { P(10, "frozen.exe", 400, hung: true) });
        service.Setup(s => s.GetServicesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceEntry>());
        service.Setup(s => s.Suggest(It.IsAny<MemorySnapshot>(), It.IsAny<IReadOnlyList<ProcessEntry>>(), It.IsAny<IReadOnlyList<ServiceEntry>>())).Returns(new[]
        {
            new MemorySuggestion(SuggestionKind.EndNotResponding, "End frozen.exe (not responding)", "x", 400 * MB, new[] { 10 }) { ProcessCreateTimes = new[] { 1010L } },
            new MemorySuggestion(SuggestionKind.EndNotResponding, "End old.exe (not responding)", "x", 1 * MB, new[] { 30 }),
            new MemorySuggestion(SuggestionKind.TrimGroup, "Trim all 2 copies of w.exe", "y", 2 * MB, new[] { 20, 21 }),
        });
        service.Setup(s => s.EndProcessAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessActionResult(false, "That process ID now belongs to another program; it was left alone"));
        await vm.FindWhatToCleanCommand.ExecuteAsync(null);

        // The list is refreshed: process ID 10 now belongs to another program, started later.
        var reused = P(10, "editor.exe", 50) with { CreateTime = 9999 };
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { reused });
        await vm.RefreshProcessesAsync();

        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[0]);
        service.Verify(s => s.EndProcessAsync(10, false, 1010L, It.IsAny<CancellationToken>()), Times.Once(),
            "the start time recorded with the suggestion is passed, never the refreshed one");
        service.Verify(s => s.EndProcessAsync(10, It.IsAny<bool>(), 9999L, It.IsAny<CancellationToken>()), Times.Never());

        // Suggestions without a recorded identity are refused, not run with no check.
        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[1]);
        await vm.ApplySuggestionCommand.ExecuteAsync(vm.Suggestions[2]);
        service.Verify(s => s.EndProcessAsync(30, It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never());
        service.Verify(s => s.TrimProcess(It.IsAny<int>(), It.IsAny<long>()), Times.Never());
        vm.Suggestions[1].Done.Should().BeFalse();
        vm.Suggestions[1].Result.Should().Contain("Find What to Clean again");
        vm.Suggestions[2].Result.Should().Contain("Find What to Clean again");
    }

    [Fact]
    public async Task A_Second_Clean_Never_Overlaps_A_Running_One()
    {
        var (vm, service, _) = Create();
        var gate = new TaskCompletionSource<MemoryCleanResult>();
        service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>())).Returns(gate.Task);

        var first = vm.DeepCleanCommand.ExecuteAsync(null);
        vm.IsBusy.Should().BeTrue();
        (await vm.CleanAsync(MemoryCleanerViewModel.QuickOperations, "Quick clean")).Should().BeNull();
        vm.StatusMessage.Should().StartWith("Deep clean: running");

        gate.SetResult(new MemoryCleanResult(Snap(4000), Snap(3000), Array.Empty<MemoryOperationResult>()));
        await first;
        vm.IsBusy.Should().BeFalse();
        service.Verify(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()), Times.Once);
        vm.LastResult.Should().Contain("available memory went down by 1000 MB (other programs took memory meanwhile)");
    }

    [Fact]
    public async Task The_Auto_Clean_Cooldown_Survives_A_Restart_And_Odd_Settings_Are_Ignored()
    {
        var file = Path.Combine(Path.GetTempPath(), "wfs-memory-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (vm, service, _) = Create(settings: file);
            service.Setup(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MemoryCleanResult(Snap(1000), Snap(3000), Array.Empty<MemoryOperationResult>()));
            var now = new DateTime(2026, 11, 30, 10, 0, 0);
            vm.Now = () => now;
            vm.IsAutoClean = true;
            (await vm.AutoCleanIfNeededAsync(Snap(1000))).Should().BeTrue();

            var restarted = new MemoryCleanerViewModel(service.Object, file) { Now = () => now.AddMinutes(1) };
            (await restarted.AutoCleanIfNeededAsync(Snap(1000))).Should().BeFalse("the last automatic clean was a minute ago, before the restart");
            restarted.Now = () => now.AddMinutes(6);
            (await restarted.AutoCleanIfNeededAsync(Snap(1000))).Should().BeTrue();
            restarted.Now = () => now.AddMinutes(12); // past the cooldown, so only the zero total can stop it
            (await restarted.AutoCleanIfNeededAsync(Snap(1000) with { TotalPhysical = 0 })).Should().BeFalse("an unreadable sample never starts a clean");
            service.Verify(s => s.CleanAsync(It.IsAny<IReadOnlyCollection<MemoryOperation>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

            File.WriteAllText(file, "{\"autoClean\": true, \"autoThreshold\": \"15\"}"); // a threshold of the wrong type
            var odd = new MemoryCleanerViewModel(service.Object, file);
            odd.IsAutoClean.Should().BeTrue();
            odd.AutoThreshold.Should().Be(15, "the default stays");

            File.WriteAllText(file, "[1, 2, 3]");
            new MemoryCleanerViewModel(service.Object, file).IsAutoClean.Should().BeFalse();
        }
        finally
        {
            File.Delete(file);
        }
    }

    // ---------------- History and leaks (G3, G4) ----------------

    private static ProcessHistory Grow(string name, int id, double startMb, double perMinuteMb, int minutes) =>
        new(new HistoryProcess(name, id, 9000 + id), Enumerable.Range(0, (minutes * 2) + 1)
            .Select(i => new ProcessPoint(new DateTime(2026, 12, 5, 9, 0, 0).AddSeconds(i * 30), (ulong)((startMb + (perMinuteMb * i / 2.0)) * MB), 0, 0, 100, 10, 0))
            .ToList());

    [Fact]
    public async Task History_Lists_Leaks_First_Draws_A_Chart_And_Warns_On_The_Overview()
    {
        var (vm0, service, _) = Create();
        var history = new Mock<IMemoryHistoryService>();
        var range = new MemoryHistoryRange(DateTime.Now.AddHours(-6), DateTime.Now, Array.Empty<SystemPoint>(),
            new[] { Grow("big.exe", 1, 900, 0, 60), Grow("leaky.exe", 2, 100, 1, 60) });
        var leak = new LeakSuspect(LeakKind.Memory, range.Processes[1].Process, "leaky.exe (2) keeps growing", "grew", 60 * MB, 60 * MB, TimeSpan.FromHours(1), 0.98, DateTime.Now.AddHours(-1));
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(range);
        history.Setup(h => h.FindLeaks(range)).Returns(new[] { leak });
        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(true, DateTime.Today, DateTime.Now, 100, 2 * 1024 * 1024, false, null));
        history.SetupGet(h => h.Interval).Returns(TimeSpan.FromSeconds(30));
        var vm = new MemoryCleanerViewModel(service.Object, null) { History = history.Object, Confirm = (_, _) => true };

        await vm.RefreshHistoryAsync();
        vm.HistoryRows.Select(r => r.Name).Should().Equal("leaky.exe", "big.exe"); // leaks first
        vm.HistoryRows[0].Status.Should().Be("Looks like a memory leak");
        vm.HistoryRows[0].GrowthText.Should().Be("+60 MB/h");
        vm.HistoryRows[1].GrowthText.Should().Be("steady");
        vm.SelectedHistory.Should().BeSameAs(vm.HistoryRows[0]);
        vm.ChartPoints.Should().HaveCount(121);
        vm.ChartScale.Should().StartWith("100 MB to 160 MB");
        vm.LeakNotice.Should().Contain("leaky.exe (2) keeps growing");
        vm.HistoryStatus.Should().StartWith("Recording every 30 seconds in the background");
    }

    [Fact]
    public void The_History_Switch_Is_Remembered_And_Off_Means_Not_Recording()
    {
        var file = Path.Combine(Path.GetTempPath(), "wfs-memory-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (_, service, _) = Create();
            var history = new Mock<IMemoryHistoryService>();
            history.SetupGet(h => h.Interval).Returns(TimeSpan.FromSeconds(30));
            history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(false, null, null, 0, 0, false, null));
            var vm = new MemoryCleanerViewModel(service.Object, file) { History = history.Object };
            vm.IsHistoryEnabled.Should().BeTrue("on by default");
            vm.IsHistoryEnabled = false;

            var again = new MemoryCleanerViewModel(service.Object, file) { History = history.Object };
            again.IsHistoryEnabled.Should().BeFalse();
            again.StartBackground();
            history.Verify(h => h.Start(), Times.Never, "switched off");

            again.IsHistoryEnabled = true;
            history.Verify(h => h.Start(), Times.Once, "switched on while the app runs: it starts at once");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_Week_Long_Chart_Is_Thinned_Without_Losing_Its_Peak()
    {
        var start = new DateTime(2026, 12, 1);
        var series = Enumerable.Range(0, 20160).Select(i => (start.AddSeconds(i * 30), i == 12345 ? 5000.0 : 100.0 + (i % 7))).ToList();
        var (line, low, high) = MemoryCleanerViewModel.Polyline(series);
        line.Count.Should().BeLessThanOrEqualTo(600);
        high.Should().Be(5000, "the single peak survives thinning");
        low.Should().BeGreaterThanOrEqualTo(100);
        line.Should().OnlyContain(p => p.X >= 0 && p.X <= 1000 && p.Y >= 0 && p.Y <= 200);
    }
}
