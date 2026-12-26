using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>WF-05, WF-07 and WF-41: results that hold, pages of one moment, and one reading limit.</summary>
public sealed class EvidenceTests : IDisposable
{
    private readonly EvidencePc _pc = new();

    public void Dispose() => _pc.Dispose();

    [Fact]
    public async Task A_Readme_Edit_Keeps_The_Physics_Test_And_A_Collider_Edit_Expires_It()
    {
        var game = _pc.Game();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs", "folder:Assets/Physics", "tool:unity");

        _pc.Write("Harbor Game", "README.md", "Something else entirely");
        var kept = await _pc.Checks.LookAsync(game.Id, "physics-tests");
        kept.Decision.Should().Be("reuse");
        kept.Reasons.Should().ContainSingle().Which.Should().StartWith("It passed, and nothing");

        _pc.Write("Harbor Game", @"Assets\Physics\Collider.cs", "class Collider { float radius = 2; }");
        var expired = await _pc.Checks.LookAsync(game.Id, "physics-tests");
        expired.Decision.Should().Be("rerun_affected");
        expired.InvalidatedBy.Should().Equal("file:Assets/Physics/Collider.cs", "folder:Assets/Physics");
        expired.Reasons.Should().Equal("Changed since: Assets/Physics/Collider.cs, Assets/Physics.");

        // The old contents are back, but a new collider is there: the folder tells.
        _pc.Write("Harbor Game", @"Assets\Physics\Collider.cs", "class Collider { float radius = 1; }");
        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).Decision.Should().Be("reuse");
        _pc.Write("Harbor Game", @"Assets\Physics\BoxCollider.cs", "class BoxCollider { }");
        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).InvalidatedBy.Should().Equal("folder:Assets/Physics");
        File.Delete(Path.Combine(_pc.Root, "Harbor Game", @"Assets\Physics\BoxCollider.cs"));

        // Another engine, and then an engine nobody can tell the version of.
        _pc.Tools.Unity = "6000.0.2f1";
        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).InvalidatedBy.Should().Equal("tool:unity");
        _pc.Tools.Unity = null;
        var unsure = await _pc.Checks.LookAsync(game.Id, "physics-tests");
        unsure.Decision.Should().Be("rerun_affected");
        unsure.InputsMissing.Should().Equal("tool:unity");
    }

    /// <summary>The kit's cases CASE-10 to CASE-14, on a real store.</summary>
    [Theory]
    [InlineData("CASE-10", true, true, false, false, "reuse")]
    [InlineData("CASE-11", true, false, false, false, "rerun_affected")]
    [InlineData("CASE-12", false, true, false, false, "rerun_affected")]
    [InlineData("CASE-13", true, true, true, false, "join")]
    [InlineData("CASE-14", true, true, false, true, "invalidate")]
    public async Task The_Kits_Cases_Are_Decided_As_Written(string name, bool complete, bool keyMatch, bool inFlight, bool sourceRemoved, string expected)
    {
        var game = _pc.Game();
        var then = await _pc.Inputs(game, "file:Assets/Physics/Collider.cs");
        var at = DateTime.UtcNow;
        _pc.Store.Record(new EvidenceReceipt("rcp-1", game.Id, "physics", complete ? EvidenceOutcome.Passed : EvidenceOutcome.Partial, then, at, at));
        var go = new TaskCompletionSource();
        string? job = null;
        if (inFlight)
        {
            job = _pc.Jobs.Start("check:physics", "k", async (_, cancel) =>
            {
                await go.Task.WaitAsync(cancel);
                return new object();
            }).JobId;
            _pc.Store.Begin(game.Id, "physics", then, job);
        }

        if (!keyMatch)
        {
            _pc.Write("Harbor Game", @"Assets\Physics\Collider.cs", "other");
        }

        if (sourceRemoved)
        {
            _pc.Attach("Media B");
        }

        var look = await _pc.Checks.LookAsync(game.Id, "physics");

        look.Decision.Should().Be(expected, name);
        look.JobId.Should().Be(job);
        look.Reasons.Should().NotBeEmpty();
        go.SetResult();
        if (sourceRemoved)
        {
            _pc.Attach();
            (await _pc.Checks.LookAsync(game.Id, "physics")).Decision.Should().Be("reuse", "the same contents came back with the drive");
        }
    }

    [Fact]
    public async Task Receipts_Of_Other_Areas_Are_Read_As_They_Were_Written()
    {
        var game = _pc.Game();
        var full = (await _pc.Inputs(game, "file:README.md")).Single().Fingerprint;
        var at = DateTime.UtcNow;
        async Task<EvidenceDecision> Look(params EvidenceInput[] inputs)
        {
            _pc.Store.Record(new EvidenceReceipt("rcp-1", game.Id, "gate:collision", EvidenceOutcome.Passed, inputs, at, at));
            return await _pc.Checks.LookAsync(game.Id, "gate:collision");
        }

        (await Look(new("result", "abc"), new("file:README.md", full[..20]), new("file:Never.cs", "gone"))).Decision.Should().Be("reuse", "a short hash, and a file that was not there then either");
        var other = await Look(new EvidenceInput("file:README.md", "ends-0123456789abcdef0123"));
        other.InvalidatedBy.Should().BeEmpty("another kind of hash does not say that the file changed");
        other.InputsMissing.Should().Equal("file:README.md");
    }

    [Fact]
    public async Task What_Was_Measured_On_A_Drive_Ends_When_It_Is_Attached_Again()
    {
        var game = _pc.Game();
        await _pc.Passes(game, "load-time", "file:README.md", "volume");
        (await _pc.Checks.LookAsync(game.Id, "load-time")).Decision.Should().Be("reuse");

        _pc.Drives.Set();
        _pc.Volumes.Current();
        _pc.Attach();

        (await _pc.Checks.LookAsync(game.Id, "load-time")).InvalidatedBy.Should().Equal("volume");
    }

    [Fact]
    public async Task The_Same_Check_Runs_Once_For_Two_Programs_And_A_Failure_Is_Not_Hidden()
    {
        var game = _pc.Game();
        using var otherJobs = new AgentJobs(_pc.Data("jobs"));
        var other = new EvidenceChecks(new EvidenceStore(_pc.Data("evidence"), otherJobs, _pc.Volumes), _pc.Volumes, otherJobs, _pc.Budget);
        var inputs = await _pc.Inputs(game, "file:Assets/Physics/Collider.cs");
        var (runs, go) = (0, new TaskCompletionSource());
        async Task<EvidenceResult> Work(IAgentJobProgress progress, CancellationToken cancel)
        {
            Interlocked.Increment(ref runs);
            await go.Task.WaitAsync(cancel);
            return new EvidenceResult(EvidenceOutcome.Failed, "2 of 40 failed") { LocalRefs = new[] { @"C:\logs\run.log" } };
        }

        var first = _pc.Checks.Run(game.Id, "gate:collision", inputs, Work);
        var second = other.Run(game.Id, "gate:collision", inputs, Work);
        second.Decision.Decision.Should().Be("join");
        second.Ticket!.JobId.Should().Be(first.Ticket!.JobId);
        (await other.LookAsync(game.Id, "gate:collision")).Should().Match<EvidenceDecision>(d => d.Decision == "join" && d.JobId == first.Ticket.JobId);
        go.SetResult();
        var end = await EvidencePc.EndOf(otherJobs, first.Ticket.JobId);

        runs.Should().Be(1);
        end.ResultJson.Should().Contain("2 of 40 failed").And.NotContain("run.log", "local files are not told to assistants");
        _pc.Store.Of(game.Id).Should().ContainSingle(r => r.Outcome == EvidenceOutcome.Failed && r.LocalRefs.Count == 1);
        var look = await _pc.Checks.LookAsync(game.Id, "gate:collision");
        look.Decision.Should().Be("rerun_affected");
        look.Reasons.Should().Equal("It failed, and nothing it depends on has changed since.");
        for (var i = 0; i < EvidenceStore.KeepPerCheck + 5; i++)
        {
            _pc.Store.Record(new EvidenceReceipt("rcp-x" + i, game.Id, "gate:collision", EvidenceOutcome.Passed, inputs, DateTime.UtcNow, DateTime.UtcNow));
        }

        _pc.Store.Of(game.Id).Should().HaveCount(EvidenceStore.KeepPerCheck);
    }

    [Theory]
    [InlineData("file:../outside.txt")]
    [InlineData("file:Assets/../../outside.txt")]
    [InlineData("file:C:/Windows/win.ini")]
    [InlineData("file:/Windows/win.ini")]
    [InlineData("file:README.md:hidden")]
    [InlineData("file:link/secret.txt")]
    [InlineData("folder:link")]
    public async Task An_Input_Never_Leaves_The_Project(string name)
    {
        var game = _pc.Game();
        File.WriteAllText(Path.Combine(_pc.Root, "outside.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_pc.Root, "elsewhere"));
        File.WriteAllText(Path.Combine(_pc.Root, "elsewhere", "secret.txt"), "x");
        var link = _pc.Link("Harbor Game", "link", "elsewhere");
        try
        {
            File.Exists(Path.Combine(link, "secret.txt")).Should().BeTrue("the link is there");
            EvidenceChecks.Inside(Path.Combine(_pc.Root, "Harbor Game"), name).Should().BeNull();
            (await _pc.Inputs(game, name, "file:README.md")).Select(i => i.Name).Should().Equal("file:README.md");
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task Code_That_Comes_In_Through_A_Link_Is_Never_Taken_As_Unchanged()
    {
        var game = _pc.Game();
        _pc.Write("elsewhere", "Wall.cs", "class Wall { }");
        await _pc.Passes(game, "physics-tests", "folder:Assets/Physics");
        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).Decision.Should().Be("reuse");
        var link = _pc.Link("Harbor Game", @"Assets\Physics\Shared", "elsewhere");
        try
        {
            var look = await _pc.Checks.LookAsync(game.Id, "physics-tests");
            look.Decision.Should().Be("rerun_affected", "what is behind the link can change without a sign");
            look.InputsMissing.Should().Equal("folder:Assets/Physics");
            look.Reasons.Should().Equal("Cannot be told now: Assets/Physics.");
            (await _pc.Inputs(game, "folder:Assets", "folder:Assets/Physics", "file:Assets/Physics/Player.cs")).Select(i => i.Name).Should().Equal("file:Assets/Physics/Player.cs");
        }
        finally
        {
            Directory.Delete(link);
        }

        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).Decision.Should().Be("reuse", "the link is gone and the rest is what it was");
    }

    [Fact]
    public async Task Each_Receipt_Is_Read_Once_However_Many_Checks_There_Are()
    {
        var game = _pc.Game();
        foreach (var check in new[] { "physics-tests", "input-tests", "gate:collision" })
        {
            await _pc.Passes(game, check, "file:Assets/Physics/Collider.cs");
            await _pc.Passes(game, check + "-again", "file:README.md");
        }

        _pc.Store.Of(game.Id).Should().HaveCount(6);
        var files = Directory.GetFiles(Path.Combine(_pc.Data("evidence"), game.Id), "rcp-*.json");
        var held = files.Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
        try
        {
            // Nobody can open a receipt now, so what is known of them was not read again.
            (await _pc.Handoffs.BuildAsync(game.Id))!.Evidence.Should().HaveCount(6).And.OnlyContain(e => e.Decision == "reuse");
            (await _pc.Releases.BuildAsync(game.Id))!.Tests.Should().HaveCount(6).And.OnlyContain(t => t.Decision == "reuse");
        }
        finally
        {
            held.ForEach(f => f.Dispose());
        }

        // Another program writes one, writes one again and removes one.
        var known = _pc.Store.Of(game.Id);
        var other = new EvidenceStore(_pc.Data("evidence"));
        other.Record(known[0] with { Id = "rcp-new", CheckId = "new" });
        other.Record(known[0] with { Outcome = EvidenceOutcome.Failed, Summary = "3 failed" });
        File.Delete(Path.Combine(_pc.Data("evidence"), game.Id, known[1].Id + ".json"));
        var now = _pc.Store.Of(game.Id);
        now.Should().HaveCount(6);
        now.Single(r => r.Id == known[0].Id).Summary.Should().Be("3 failed");
        now.Should().Contain(r => r.CheckId == "new").And.NotContain(r => r.Id == known[1].Id);

        // And this one twice within a moment, equally long.
        _pc.Store.Record(known[0] with { Summary = "one" });
        _pc.Store.Of(game.Id);
        _pc.Store.Record(known[0] with { Summary = "two" });
        _pc.Store.Of(game.Id).Single(r => r.Id == known[0].Id).Summary.Should().Be("two");
    }

    [Fact]
    public void The_Second_Page_Is_Of_The_Same_Moment_And_A_Wrong_Cursor_Is_A_Typed_Error()
    {
        var now = DateTime.UtcNow;
        var pager = new ResultPager(_pc.Data("pages"), () => now);
        var files = Enumerable.Range(0, 130).Select(i => "file" + i).ToList();
        object Data() => new { total = files.Count, files, plan = new { steps = files.Take(3) }, note = "x" };

        var first = pager.First("inventory|a", Data(), 50);
        files.Insert(0, "new");
        files.Remove("file60");
        var second = new ResultPager(_pc.Data("pages"), () => now).Next("inventory|a", first.NextCursor!, 50);
        var third = pager.Next("inventory|a", second.NextCursor!, 50);

        string[] Of(ResultPage page) => page.Data!["files"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray();
        Of(first).Concat(Of(second)).Concat(Of(third)).Should().Equal(Enumerable.Range(0, 130).Select(i => "file" + i), "the list of the first page, though the disk changed and another program answered");
        third.NextCursor.Should().BeNull();
        first.Data!["page"]!["totals"]!["files"]!.GetValue<int>().Should().Be(130);
        first.Data["page"]!["truncatedBy"]!.GetValue<string>().Should().Be("limit");
        first.Data["plan"]!["steps"]!.AsArray().Should().HaveCount(3);
        second.Data!["plan"]!["steps"]!.AsArray().Should().BeEmpty("those rows were on the first page");
        second.Data["note"]!.GetValue<string>().Should().Be("x");

        pager.Next("inventory|b", first.NextCursor!).Problem.Should().Be("foreign_cursor");
        pager.Next("inventory|a", "bm9wZTox").Problem.Should().Be("invalid_cursor");
        pager.Next("inventory|a", "not base64!").IsRefused.Should().BeTrue();
        pager.First("inventory|a", Data(), 50, since: first.DeltaToken).Problem.Should().BeNull("it changed");
        var same = pager.First("inventory|a", Data(), 50, since: pager.First("inventory|a", Data()).DeltaToken);
        same.Problem.Should().Be("unchanged");
        Of(same).Should().BeEmpty();

        now += ResultPager.Keep + TimeSpan.FromMinutes(1);
        pager.Next("inventory|a", first.NextCursor!).Problem.Should().Be("stale_cursor");

        var wide = pager.First("wide", new { rows = Enumerable.Range(0, 100).Select(i => new string('w', 2000)) }, 100);
        wide.Data!["page"]!["truncatedBy"]!.GetValue<string>().Should().Be("size");
        wide.Data.ToJsonString().Length.Should().BeLessThanOrEqualTo(ResultPager.MaxChars);
        wide.NextCursor.Should().NotBeNull();
    }

    [Fact]
    public async Task Two_Clients_On_One_Hub_Stay_Below_The_Limit_Yield_To_Someone_Waiting_And_Resume_Fairly()
    {
        const int limit = 40;
        var building = new Mock<IBuildActivity>();
        SharedReadBudget Client() => new(_pc.Data("hub"), path => new ReadRoute(path.StartsWith("E:", StringComparison.Ordinal) ? "usb:hub1" : "usb:hub2", limit), building.Object, null, null);
        var read = new int[2];
        using var stop = new CancellationTokenSource();
        var clients = Enumerable.Range(0, 2).Select(i => Task.Run(async () =>
        {
            var budget = Client(); // each in a program of its own
            try
            {
                while (true)
                {
                    await budget.WaitAsync(@"E:\models\" + i, SharedReadBudget.Turn, ReadPriority.Background, stop.Token);
                    Interlocked.Increment(ref read[i]);
                }
            }
            catch (OperationCanceledException)
            {
                // The end of the test.
            }
        })).ToArray();

        async Task<(int A, int B, double Seconds)> During(Func<Task> what)
        {
            var (a, b, clock) = (Volatile.Read(ref read[0]), Volatile.Read(ref read[1]), System.Diagnostics.Stopwatch.StartNew());
            await what();
            return (Volatile.Read(ref read[0]) - a, Volatile.Read(ref read[1]) - b, clock.Elapsed.TotalSeconds);
        }

        void BelowAndFair((int A, int B, double Seconds) part)
        {
            (part.A + part.B).Should().BeLessThanOrEqualTo((int)(part.Seconds * limit) + 3, "both together stay below the limit");
            part.A.Should().BeGreaterThan(2);
            part.B.Should().BeGreaterThan(2);
            ((double)part.A / part.B).Should().BeInRange(0.5, 2, "they take turns");
        }

        BelowAndFair(await During(() => Task.Delay(1000)));

        // Someone waits for an answer from the same hub: the background holds back. It may go on once nobody asked for a
        // while, and on a busy PC this test itself can be kept from asking that long: such time is the background's.
        var free = TimeSpan.Zero;
        var waited = await During(async () =>
        {
            var app = Client();
            for (var i = 0; i < 12; i++)
            {
                var asked = System.Diagnostics.Stopwatch.StartNew();
                await app.WaitAsync(@"E:\doc", SharedReadBudget.Turn, ReadPriority.Interactive);
                free += asked.Elapsed > SharedReadBudget.Yield ? asked.Elapsed - SharedReadBudget.Yield : TimeSpan.Zero;
            }
        });
        (waited.A + waited.B).Should().BeLessThanOrEqualTo(4 + (int)(free.TotalSeconds * limit), "only the turns taken before count, and those nobody else wanted");

        // A build: the background pauses, and both go on afterwards.
        building.Setup(b => b.IsBuilding()).Returns(true);
        await Task.Delay(700);
        var paused = await During(() => Task.Delay(600));
        (paused.A + paused.B).Should().Be(0);
        Client().BackgroundPause.Should().Be("build");
        building.Setup(b => b.IsBuilding()).Returns(false);
        await Task.Delay(700);
        BelowAndFair(await During(() => Task.Delay(1000)));

        stop.Cancel();
        await Task.WhenAll(clients);
    }

    [Fact]
    public async Task Drives_On_One_Controller_Share_Its_Limit_And_The_User_Sets_It()
    {
        var usb = new Mock<IUsbLinkService>();
        usb.Setup(u => u.Diagnose(It.IsAny<string>())).Returns(new UsbDiagnosis("controller-1", Array.Empty<UsbHubStep>(), UsbSpeedClass.HighSpeed, UsbSpeedClass.SuperSpeed, "slower_path", string.Empty, Array.Empty<string>()));
        VolumeObservation Drive(string at, string id) => new(at) { PartitionId = "gpt:" + id, PartitionLength = 5, Serial = "1111-" + id, VolumeName = id, IsExternal = true };
        _pc.Drives.Set(Drive(@"Q:\", "AAAA"), Drive(@"R:\", "BBBB"));
        var budget = new SharedReadBudget(_pc.Volumes, usb.Object, null, _pc.Data("shared"));

        budget.Limits.Should().Be(new ReadingLimits());
        budget.Limits = new ReadingLimits(External: 5);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(budget.WaitAsync(@"Q:\a", 2 * SharedReadBudget.Turn, ReadPriority.Background), budget.WaitAsync(@"R:\b", 2 * SharedReadBudget.Turn, ReadPriority.Background));

        clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(500), "four turns of one 5 MB a second limit");
        Directory.GetFiles(_pc.Data("shared"), "turn-*.bin").Should().ContainSingle();
        new SharedReadBudget(_pc.Volumes, usb.Object, null, _pc.Data("shared")).Limits.External.Should().Be(5, "every program reads the same setting");
        SharedReadBudget.Automatic(true, UsbSpeedClass.HighSpeed).Should().BeLessThan(SharedReadBudget.Automatic(true, UsbSpeedClass.SuperSpeed));
    }

    [Fact]
    public void A_Build_Is_A_Compiler_That_Uses_The_Processor()
    {
        var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        var seen = new List<BuildProcess> { new(1, "VBCSCompiler", TimeSpan.FromMinutes(5), now.AddHours(-1)), new(2, "notepad", TimeSpan.Zero, now) };
        var activity = new BuildActivity(() => seen.ToList(), () => now);
        bool After(double seconds, params BuildProcess[] running)
        {
            now = now.AddSeconds(seconds);
            seen.Clear();
            seen.AddRange(running);
            return activity.IsBuilding();
        }

        var start = now.AddHours(-1);
        activity.IsBuilding().Should().BeFalse("nothing is known yet");
        After(3, new BuildProcess(1, "VBCSCompiler", TimeSpan.FromMinutes(5), start)).Should().BeFalse("it only stays in memory");
        After(3, new BuildProcess(1, "VBCSCompiler", TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2), start)).Should().BeTrue();
        After(3, new BuildProcess(9, "chrome", TimeSpan.FromHours(1), start)).Should().BeFalse("other programs do not count");
        After(3, new BuildProcess(3, "rustc", TimeSpan.FromSeconds(2), now.AddSeconds(2))).Should().BeTrue("it started since the last look");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void App_And_Server_Share_One_Set_Of_Services(bool inApp)
    {
        var services = new ServiceCollection();
        services.AddAgentContract(inApp);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IAgentJobs>().Should().BeSameAs(provider.GetRequiredService<IAgentJobBoard>());
        provider.GetRequiredService<IEvidenceStore>().Should().BeOfType<EvidenceStore>();
        provider.GetRequiredService<IEvidenceChecks>().Should().NotBeNull();
        provider.GetRequiredService<IReleaseBundles>().Should().NotBeNull();
        (provider.GetService<IHandoffExchange>() != null).Should().Be(inApp, "only the app writes and reads handoff files");
    }
}
