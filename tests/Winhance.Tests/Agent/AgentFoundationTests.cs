using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent;

/// <summary>What every area of the agent contract builds on: jobs, receipts, plans, pages and the off switch.</summary>
public sealed class AgentFoundationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-agent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static async Task<AgentJobStatus> EndOf(AgentJobs jobs, string id)
    {
        for (var i = 0; i < 500; i++)
        {
            if (jobs.Status(id) is { EndedUtc: not null } ended)
            {
                return ended;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException();
    }

    [Fact]
    public async Task The_Same_Work_Runs_Once_And_One_Leaving_Does_Not_Stop_It()
    {
        var jobs = new AgentJobs();
        var runs = 0;
        var go = new TaskCompletionSource();
        async Task<object> Work(IAgentJobProgress progress, CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            progress.Report(3, 9, "files");
            await go.Task.WaitAsync(ct);
            return new { answer = 42 };
        }

        var first = jobs.Start("inventory", "a", Work);
        var second = jobs.Start("inventory", "a", Work);
        second.Joined.Should().BeTrue();
        second.JobId.Should().Be(first.JobId);
        jobs.Start("inventory", "b", Work).JobId.Should().NotBe(first.JobId);
        jobs.Unsubscribe(first.JobId, first.SubscriptionId).Should().Be((true, true));
        jobs.Unsubscribe(first.JobId, first.SubscriptionId).Should().BeNull("it already left");

        go.SetResult();
        var end = await EndOf(jobs, second.JobId);

        end.State.Should().Be(AgentJobState.Done);
        end.ResultJson.Should().Be("{\"answer\":42}");
        runs.Should().Be(2);
        jobs.Start("inventory", "a", Work).Joined.Should().BeFalse("a finished job is not joined");
    }

    [Fact]
    public async Task A_Job_Nobody_Waits_For_Is_Cancelled_And_A_Lost_Drive_Is_Named()
    {
        var jobs = new AgentJobs();
        var ticket = jobs.Start("scan", "x", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new object();
        });
        jobs.Unsubscribe(ticket.JobId, ticket.SubscriptionId).Should().Be((true, false));
        (await EndOf(jobs, ticket.JobId)).State.Should().Be(AgentJobState.Cancelled);

        var lost = jobs.Start("scan", "y", (_, _) => throw new DirectoryNotFoundException("gone"));
        var end = await EndOf(jobs, lost.JobId);
        end.State.Should().Be(AgentJobState.Failed);
        end.ReasonCode.Should().Be("source_removed");
        end.ResultJson.Should().BeNull();
    }

    [Theory]
    [InlineData(EvidenceOutcome.Passed, "h1", "reuse")]
    [InlineData(EvidenceOutcome.Passed, "h2", "rerun_affected")]
    [InlineData(EvidenceOutcome.Partial, "h1", "rerun_affected")]
    [InlineData(EvidenceOutcome.Failed, "h1", "rerun_affected")]
    public void A_Pass_Is_Reused_Only_While_Its_Inputs_Are_The_Same(EvidenceOutcome outcome, string now, string decision)
    {
        var store = new EvidenceStore(_root);
        var at = DateTime.UtcNow;
        store.Record(new EvidenceReceipt("rcp-1", "prj-a", "physics", outcome, new[] { new EvidenceInput("file:Player.cs", "h1") }, at, at));

        var look = store.Look("prj-a", "physics", new[] { new EvidenceInput("file:Player.cs", now), new EvidenceInput("file:README.md", "anything") });

        look.Decision.Should().Be(decision);
        look.InvalidatedBy.Should().Equal(now == "h1" ? Array.Empty<string>() : new[] { "file:Player.cs" });
        store.Look("prj-a", "physics", Array.Empty<EvidenceInput>()).InputsMissing.Should().Equal("file:Player.cs");
        store.Invoking(s => s.Record(new EvidenceReceipt("rcp-1", "prj-..\\x", "c", outcome, Array.Empty<EvidenceInput>(), at, at))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_Plan_That_Was_Touched_Or_Is_Old_Does_Not_Load()
    {
        var now = DateTime.UtcNow;
        var store = new RepairPlanStore(_root, () => now);
        var plan = store.Save("path_fix", "Fix 1 path", new[] { new RepairStep("set value", "settings.json", "D:\\", "F:\\") { Data = new Dictionary<string, string> { ["key"] = "root" } } },
            p => p with { Volumes = new Dictionary<string, int> { ["vol-a"] = 4 }, Notes = new[] { "Hub must be closed" } });
        store.Load(plan.Id).Should().BeEquivalentTo(plan);
        store.Load("plan-..\\..\\x").Should().BeNull();

        var file = Directory.GetFiles(_root).Single();
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text.Replace("settings.json", "other.json"));
        store.Load(plan.Id).Should().BeNull("its digest no longer fits");
        File.WriteAllText(file, text);
        now += RepairPlanStore.Lifetime;
        store.Load(plan.Id).Should().BeNull("it expired");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("all", true)]
    [InlineData("volume_list, usb_diagnose", true)]
    [InlineData("usb_diagnose_x", false)]
    public void A_Tool_Can_Be_Turned_Off_By_Name(string? list, bool off) => AgentSwitch.IsOff("usb_diagnose", list).Should().Be(off);

    [Fact]
    public async Task Pages_Are_Found_In_Order_And_Built_Only_When_Opened()
    {
        var log = new List<string>();
        var hub = new AgentHubViewModel(new IAgentPage[] { new FakePage("b", 20, log), new FakePage("a", 10, log) });
        hub.Pages.Select(p => p.Page.TitleKey).Should().Equal("a", "b");
        log.Should().BeEmpty();

        await hub.OpenCommand.ExecuteAsync(null);
        hub.Pages[0].IsSelected.Should().BeTrue();
        hub.Pages[1].IsSelected = true;
        hub.Current!.Page.TitleKey.Should().Be("b");
        hub.Pages[0].IsSelected.Should().BeFalse();
        await hub.OpenCommand.ExecuteAsync(null);
        hub.Current!.Page.TitleKey.Should().Be("b", "the tab comes back on its last page");
        log.Where(l => l.StartsWith("view", StringComparison.Ordinal)).Should().Equal("view a", "view b");
    }

    private sealed class FakePage(string key, int order, List<string> log) : IAgentPage
    {
        public string TitleKey => key;

        public int Order => order;

        public FrameworkElement CreateView()
        {
            log.Add("view " + key);
            return null!;
        }

        public Task ShownAsync()
        {
            log.Add("shown " + key);
            return Task.CompletedTask;
        }
    }
}
