using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Xunit;
using static Winhance.Tests.Agent.Evidence.EvidencePc;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>
/// WF-06 and WF-28: jobs shared by several programs. Each <see cref="AgentJobs"/> stands for a program of its own; they
/// share nothing but the folder. tests/e2e/mcp_agent/evidence.py does the same with real server processes.
/// </summary>
public sealed class EvidenceJobsTests : IDisposable
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(1.5);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "winhance-jobs-test-" + Guid.NewGuid().ToString("N"));
    private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _runs;

    public void Dispose()
    {
        _go.TrySetResult();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // Still being read; it is a temporary folder.
        }
    }

    private AgentJobs Program(Func<TimeSpan>? awake = null) => new(_folder, Lease, null, awake);

    /// <summary>A clock for a program that can be made to hang: whatever it wants to do then fails.</summary>
    private static Func<TimeSpan> Unless(Func<bool> hangs, Func<TimeSpan>? clock = null) => () => hangs() ? throw new IOException("It hangs.") : (clock ?? AwakeTime.Now)();

    private async Task<object> Work(IAgentJobProgress progress, CancellationToken cancel)
    {
        Interlocked.Increment(ref _runs);
        progress.Report(3, 9, "files");
        await _go.Task.WaitAsync(cancel);
        return new { files = 9 };
    }

    [Fact]
    public async Task Two_Agents_That_Ask_For_The_Same_Inventory_Start_Exactly_One_Worker()
    {
        var programs = Enumerable.Range(0, 4).Select(_ => Program()).ToList();
        using var start = new ManualResetEventSlim();
        var asking = Enumerable.Range(0, 16).Select(i => Task.Factory.StartNew(
            () =>
            {
                start.Wait();
                return programs[i % 4].Start("project_inventory", "vol-a:Game|gen 4", Work);
            },
            TaskCreationOptions.LongRunning)).ToList();
        start.Set();
        var tickets = await Task.WhenAll(asking);

        tickets.Select(t => t.JobId).Distinct().Should().ContainSingle();
        tickets.Count(t => !t.Joined).Should().Be(1);
        programs[0].Start("project_inventory", "vol-a:Game|gen 5", Work).Joined.Should().BeFalse("another generation is other work");
        programs[3].Status(tickets[0].JobId)!.Subscribers.Should().Be(16);

        _go.SetResult();
        foreach (var program in programs)
        {
            var end = await EndOf(program, tickets[0].JobId);
            end.State.Should().Be(AgentJobState.Done);
            end.ResultJson.Should().Be("{\"files\":9}", "every program reads the one result");
        }

        _runs.Should().Be(2, "one for each generation");
        programs.ForEach(p => p.Dispose());
    }

    [Fact]
    public async Task Cancelling_One_Client_Leaves_The_Other_Running_And_The_Last_One_Stops_It()
    {
        using var a = Program();
        using var b = Program();
        var first = a.Start("scan", "x", Work);
        var second = b.Start("scan", "x", Work);
        await Until(() => b.Status(first.JobId)!.Completed == 3); // the other program sees the progress

        b.Unsubscribe(first.JobId, "sub-" + Guid.NewGuid().ToString("N")).Should().BeNull("only one's own place can be left");
        b.Unsubscribe(first.JobId, first.SubscriptionId).Should().Be((true, true));
        b.Status(first.JobId)!.State.Should().Be(AgentJobState.Running);

        b.Unsubscribe(second.JobId, second.SubscriptionId).Should().Be((true, false));
        b.Start("scan", "x", Work).Joined.Should().BeFalse("a job that is being stopped is not joined");
        (await EndOf(b, first.JobId)).State.Should().Be(AgentJobState.Cancelled, "the worker runs in the other program and still stops");
    }

    [Fact]
    public async Task A_Stale_Worker_Cannot_Publish_And_The_Waiting_Program_Takes_The_Work_Over()
    {
        // The first program hangs, so it does not renew its lease, and its work ignores cancellation.
        var hangs = false;
        var hung = new TaskCompletionSource();
        var published = 0;
        using var a = Program(Unless(() => hangs));
        using var b = Program();
        string? checkpoint = null;
        var first = a.Start("hash", "models", async (progress, _) =>
        {
            ((IAgentJobCheckpoints)progress).Save("file-7");
            await hung.Task;
            return new { from = "stale" };
        }, () => Interlocked.Increment(ref published));
        await Until(() => b.Status(first.JobId)!.CheckpointRef == "file-7");
        hangs = true;

        var second = b.Start("hash", "models", async (progress, cancel) =>
        {
            checkpoint = ((IAgentJobCheckpoints)progress).Last;
            await _go.Task.WaitAsync(cancel);
            return new { from = "fresh" };
        }, () => Interlocked.Add(ref published, 10));
        second.JobId.Should().Be(first.JobId);
        await Until(() => b.Find(first.JobId)!.Attempt == 2);
        checkpoint.Should().Be("file-7", "the next worker goes on where the last one was");

        hangs = false;
        hung.SetResult(); // the stale worker is back and finishes now, with the wrong attempt number
        await Task.Delay(300);
        b.Status(first.JobId)!.State.Should().Be(AgentJobState.Running);
        a.Find(first.JobId)!.Status.ResultJson.Should().BeNull();
        published.Should().Be(0);

        _go.SetResult();
        (await EndOf(b, first.JobId)).ResultJson.Should().Be("{\"from\":\"fresh\"}");
        published.Should().Be(10);
    }

    [Fact]
    public async Task A_Program_That_Closes_Hands_Its_Job_On_And_A_Dead_One_Is_Said_To_Be_Lost()
    {
        var a = Program();
        using var b = Program();
        var first = a.Start("scan", "x", Work);
        b.Start("scan", "x", Work).JobId.Should().Be(first.JobId);
        await Until(() => _runs == 1);
        a.Dispose();
        await Until(() => _runs == 2);
        b.Find(first.JobId)!.Should().Match<AgentJobView>(j => j.Attempt == 2 && j.Status.EndedUtc == null);
        b.Status(first.JobId)!.Subscribers.Should().Be(1, "the closed program does not wait any more");

        // Nobody else waits for this one, and its program dies without a word.
        var died = false;
        using var dead = Program(Unless(() => died));
        var lost = dead.Start("scan", "y", Work);
        died = true;
        await Until(() => b.Status(lost.JobId)!.State == AgentJobState.Failed);
        b.Status(lost.JobId)!.ReasonCode.Should().Be("worker_lost");
        var again = b.Start("scan", "y", Work);
        again.Joined.Should().BeFalse();
        again.JobId.Should().NotBe(lost.JobId, "what was reported as lost stays lost");
    }

    [Fact]
    public async Task A_Job_Goes_On_After_The_PC_Slept()
    {
        // An hour passes on the clock on the wall; both programs stood still, as did the time Windows was awake.
        var slept = TimeSpan.Zero;
        using var a = new AgentJobs(_folder, Lease, () => DateTime.UtcNow + slept);
        using var b = new AgentJobs(_folder, Lease, () => DateTime.UtcNow + slept);
        var first = a.Start("hash", "models", Work);
        b.Start("hash", "models", Work);
        await Until(() => _runs == 1);
        slept = TimeSpan.FromHours(1);

        b.Status(first.JobId)!.Should().Match<AgentJobStatus>(s => s.EndedUtc == null && s.Subscribers == 2);
        b.Start("hash", "models", Work).Should().Match<AgentJobTicket>(t => t.Joined && t.JobId == first.JobId);
        _go.SetResult();
        (await EndOf(b, first.JobId)).State.Should().Be(AgentJobState.Done);
        _runs.Should().Be(1);
    }

    [Fact]
    public async Task One_Look_At_A_Late_Lease_Does_Not_End_A_Job_And_A_Lost_One_Is_Continued()
    {
        // The worker's program is held up for an hour that counts, and another one looks before it can renew its lease.
        var (held, passed) = (false, TimeSpan.Zero);
        TimeSpan Clock() => AwakeTime.Now() + passed;
        using var a = Program(Unless(() => held, Clock));
        using var b = Program(Clock);
        async Task<object> Hash(IAgentJobProgress progress, CancellationToken cancel)
        {
            var last = ((IAgentJobCheckpoints)progress).Last;
            ((IAgentJobCheckpoints)progress).Save("file-7");
            await _go.Task.WaitAsync(cancel);
            return new { from = last };
        }

        var first = a.Start("hash", "models", Hash);
        await Until(() => b.Status(first.JobId)!.CheckpointRef == "file-7");
        held = true;
        passed = TimeSpan.FromHours(1);
        b.Status(first.JobId)!.EndedUtc.Should().BeNull("its program may be about to renew the lease");
        held = false;
        await Task.Delay(Lease * 1.5);
        b.Find(first.JobId)!.Should().Match<AgentJobView>(j => j.Status.EndedUtc == null && j.Attempt == 1 && j.Status.Subscribers == 1);

        // Now it never comes back.
        held = true;
        await Until(() => b.Status(first.JobId)!.State == AgentJobState.Failed);
        b.Status(first.JobId)!.ReasonCode.Should().Be("worker_lost");
        var again = b.Start("hash", "models", Hash);
        again.JobId.Should().NotBe(first.JobId, "what was reported as lost stays lost");
        _go.SetResult();
        (await EndOf(b, again.JobId)).ResultJson.Should().Be("{\"from\":\"file-7\"}", "the work goes on where it was");
        var anew = b.Start("hash", "models", (progress, _) => Task.FromResult<object>(new { from = ((IAgentJobCheckpoints)progress).Last ?? "the start" }));
        (await EndOf(b, anew.JobId)).ResultJson.Should().Be("{\"from\":\"the start\"}", "work that was done is not continued");
    }

    [Fact]
    public void A_Job_From_Before_Windows_Was_Restarted_Is_Lost_At_Once()
    {
        var (gone, passed) = (false, TimeSpan.FromHours(5));
        using var before = Program(Unless(() => gone, () => AwakeTime.Now() + passed));
        var left = before.Start("scan", "x", Work);
        var other = before.Start("scan", "y", Work);
        gone = true;
        passed = TimeSpan.Zero; // the clock starts again with Windows

        using var after = Program();
        after.Status(left.JobId)!.Should().Match<AgentJobStatus>(s => s.State == AgentJobState.Failed && s.ReasonCode == "worker_lost" && s.Subscribers == 0);
        var again = after.Start("scan", "y", Work);
        again.Joined.Should().BeFalse();
        after.Find(other.JobId)!.Should().Match<AgentJobView>(j => j.Status.JobId == again.JobId && j.Attempt == 2 && j.Status.Subscribers == 1, "it was not reported as lost yet, so it goes on");
    }

    [Fact]
    public async Task The_User_Can_Stop_A_Job_Of_Another_Program_And_The_List_Shows_All()
    {
        using var server = Program();
        using var app = Program();
        var ticket = server.Start("scan", "x", Work);
        app.Jobs().Should().ContainSingle(j => j.Status.JobId == ticket.JobId && j.Status.Kind == "scan");

        app.Stop(ticket.JobId).Should().BeTrue();
        (await EndOf(app, ticket.JobId)).ReasonCode.Should().Be("stopped_by_user");
        app.Stop(ticket.JobId).Should().BeFalse("it has ended");
        app.Stop("job-..\\..\\x").Should().BeFalse();
        File.ReadAllText(Path.Combine(_folder, ticket.JobId + ".json")).Should().NotContain("\"x\"", "keys may name folders, so only their hash is kept");
    }

    [Theory]
    [InlineData(10, 100, 0, "high")]
    [InlineData(5, 100, 0, "medium")]
    [InlineData(2, 100, 0, "low")]
    [InlineData(10, 100, 180, "low")]
    public void The_Time_Left_Says_How_Sure_It_Is(int samples, int step, int wobble, string confidence)
    {
        var at = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        var list = Enumerable.Range(0, samples).Select(i => new JobSample(at.AddSeconds(i), (i * step) + (i % 2 * wobble))).ToList();
        var pace = AgentJobs.Pace(list, 10_000, list[^1].Utc)!;

        pace.Confidence.Should().Be(confidence);
        pace.SecondsLeft.Should().BeApproximately((10_000 - list[^1].Completed) / pace.PerSecond, 0.01);
        AgentJobs.Pace(list, 0, list[^1].Utc)!.SecondsLeft.Should().BeNull("the total is not known");
        AgentJobs.Pace(list, 10_000, list[^1].Utc.AddMinutes(5))!.PerSecond.Should().BeLessThan(pace.PerSecond / 2, "it stands still");
        AgentJobs.Pace(list.Take(1).ToList(), 10_000, at).Should().BeNull();
    }
}
