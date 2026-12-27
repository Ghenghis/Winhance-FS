using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.FileManager;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Agent.Storage;

/// <summary>The storage plan page, on the real planner and a temporary folder.</summary>
public sealed class StoragePageTests : IDisposable
{
    private readonly StorageSandbox _box = new();
    private readonly List<string> _opened = new();
    private readonly StorageViewModel _page;
    private readonly ChangeProposalQueue _queue;

    public StoragePageTests()
    {
        _queue = new ChangeProposalQueue(Path.Combine(_box.Root, "queue"));
        var forensics = new Mock<IForensicsService>();
        forensics.Setup(f => f.ListRecycleBinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<RecycleBinItem>());
        _page = new StorageViewModel(_box.Planner, new StorageCleanup(_queue, _box.Duplicates, forensics.Object, _box.Volumes, _box.Meter, _box.Store), _box.Volumes)
        {
            PickFolder = () => _box.Place,
            OpenProposal = _opened.Add,
        };
    }

    public void Dispose() => _box.Dispose();

    [Fact]
    public async Task Four_Numbers_Stay_Apart_And_A_Tick_Becomes_A_Proposal_Not_A_Deletion()
    {
        _box.Write("Films/film.mp4", 3 << 20, seed: 1);
        var copy = _box.Write("Downloads/film.mp4", 3 << 20, seed: 1);
        _box.Text("app/Cargo.toml", "[package]");
        _box.Write("app/target/app.exe", 2 << 20);
        _box.Text("notes.db", "a database");

        await _page.ShowAsync();
        _page.Places.Should().Contain(p => p.Name == $"Media ({Path.GetPathRoot(_box.Root)})");
        _page.ChooseFolderCommand.Execute(null);
        _page.Place!.Roots.Should().Equal(_box.Place);
        await _page.MakeCommand.ExecuteAsync(null);

        string Value(string title) => _page.Numbers.Single(n => n.Title == title).Value;
        var size = FileItemViewModel.FormatBytes(3 << 20);
        _page.Numbers.Select(n => n.Title).Should().Equal("Verified", "Likely", "Selected", "Measured");
        (Value("Verified"), Value("Likely"), Value("Selected"), Value("Measured")).Should().Be((size, FileItemViewModel.FormatBytes(2 << 20), FileItemViewModel.FormatBytes(0), "Nothing yet"));
        _page.ProtectedReasons.Should().Contain(r => r.Class == "Protected" && r.Reason == "a database" && r.Examples.EndsWith("notes.db"));
        _page.OtherReasons.Should().HaveCount(2);
        _page.ProposeCommand.CanExecute(null).Should().BeFalse("nothing is ticked");

        _page.Candidates.Single(c => c.Candidate.IsVerified).IsTicked = true;
        Value("Selected").Should().Be(size);
        await _page.ProposeCommand.ExecuteAsync(null);

        _opened.Should().ContainSingle().Which.Should().Be(_queue.List().Single().Id);
        File.Exists(copy).Should().BeTrue();
        _page.Numbers[3].Meaning.Should().Contain("waits for your approval");
        _queue.Save(_queue.List().Single() with { State = ProposalState.Rejected });
        await _page.MeasureCommand.ExecuteAsync(null);
        _page.Numbers[3].Meaning.Should().Contain("Nothing was removed");
    }

    [Fact]
    public async Task The_Exported_Plan_Holds_Everything_It_Leaves_Out()
    {
        _box.Text("app/package.json", "{}");
        _box.Write("app/node_modules/a/index.js", 5000);
        _box.Text("app/main.js", "run()");
        _box.Write("photo.raw", 5000);
        _page.ChooseFolderCommand.Execute(null);
        _page.Goal = _page.Goals.Single(g => g.Goal == StorageGoal.Backup);
        await _page.MakeCommand.ExecuteAsync(null);
        _page.Numbers.Select(n => n.Title).Should().Equal("Verified", "Likely", "Protected", "Room needed");
        var file = Path.Combine(_box.Root, "export.json");
        _page.PickFile = _ => file;

        await _page.ExportCommand.ExecuteAsync(null);

        using var json = JsonDocument.Parse(File.ReadAllText(file));
        var plan = json.RootElement.GetProperty("plan");
        (plan.GetProperty("includedFiles").GetInt64(), plan.GetProperty("omittedFiles").GetInt64()).Should().Be((3L, 1L));
        json.RootElement.GetProperty("omissions").EnumerateArray().Single().GetProperty("path").GetString().Should().EndWith("node_modules");
        _page.Status.Should().Contain(file);

        _page.ExportModelsCommand.CanExecute(null).Should().BeFalse("there are no models here");
    }

    [Fact]
    public async Task A_Stopped_Or_Failed_Plan_Says_So_And_Shows_Nothing()
    {
        _box.Write("a.bin", 5000);
        _page.ChooseFolderCommand.Execute(null);
        _box.OnMeasure = _ => _page.MakeCancelCommand.Execute(null);
        await _page.MakeCommand.ExecuteAsync(null);
        (_page.HasPlan, _page.IsBusy, _page.Status).Should().Be((false, false, "Stopped. No plan was made."));

        _box.OnMeasure = _ => _box.SwapDrive();
        await _page.MakeCommand.ExecuteAsync(null);
        _page.HasPlan.Should().BeFalse();
        _page.Status.Should().Contain("removed or changed");
    }

    [Fact]
    public void The_App_Finds_The_Page_And_Its_Services()
    {
        using var host = TestAppHost.Build();

        host.Services.GetServices<IAgentPage>().Should().ContainSingle(p => p is StoragePage);
        host.Services.GetRequiredService<IStoragePlanner>().Should().NotBeNull();
    }
}
