using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.AgentApp.Board;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Evidence;
using Winhance.Tests.Agent.Repairs;
using Winhance.Tests.Agent.Toolchain;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Attack;

/// <summary>
/// Pass 2, speed and scale: what grew with months of use or with hundreds of projects. Nothing here measures time, which
/// depends on the PC; the tests count what is read, kept or shown.
/// </summary>
public sealed class AttackDTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "winhance-attack-d-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>An assistant that is closed ends its server at once. Its jobs stayed "running" for ever and were never cleared.</summary>
    [Fact]
    public void Jobs_Of_Closed_Programs_Are_Ended_And_Cleared_Although_Nobody_Asks_For_Them()
    {
        var files = new AgentJobFiles(_root);
        string Left(TimeSpan lease)
        {
            var job = new JobRecord("job-" + Guid.NewGuid().ToString("N"), "storage_plan", AgentFiles.Hash(Guid.NewGuid().ToString()), 1, DateTime.UtcNow.AddDays(-2)) { State = AgentJobState.Running, Lease = AwakeTime.Now() + lease, CheckpointRef = "step-7" };
            files.Write(job);
            files.Point(job.Key, job.Id);
            return job.Id;
        }

        var gone = Enumerable.Range(0, 230).Select(_ => Left(-TimeSpan.FromHours(2))).ToList();
        var beforeRestart = Left(TimeSpan.FromDays(3));
        var (alive, late) = (Left(TimeSpan.FromSeconds(10)), Left(-TimeSpan.FromMinutes(5)));

        using (var jobs = new AgentJobs(_root))
        {
            jobs.Start("anything", "x", (_, _) => Task.FromResult<object>(new { }));
        }

        var read = new AgentJobFiles(_root);
        read.All().Count(j => j.ReasonCode == "worker_lost").Should().Be(200, "ended jobs are kept, but not without limit");
        read.Read(beforeRestart)?.Active().Should().BeFalse("no worker lives through a restart of Windows");
        read.All().Where(j => j.Active()).Select(j => j.Id).Should().BeEquivalentTo(new[] { alive, late }, "a program that is only slow keeps its job");
        Directory.GetFiles(_root, "key-*.json").Length.Should().BeLessThan(210, "what points to a cleared job goes with it");
        read.All().First(j => gone.Contains(j.Id)).Should().Match<JobRecord>(j => j.State == AgentJobState.Failed && j.CheckpointRef == "step-7", "the same work asked for again goes on from there");
    }

    /// <summary>The app looks every five seconds, and proposals are kept for half a year.</summary>
    [Fact]
    public void The_Repair_Watch_Reads_The_Queue_Only_When_Something_Was_Added()
    {
        using var bench = new RepairsBench();
        var queue = new Mock<IRepairQueue>();
        queue.Setup(q => q.List()).Returns(() => bench.Queue.List());
        queue.Setup(q => q.SettledUtc).Returns(() => bench.Queue.SettledUtc);
        using var watch = new RepairWatchService(queue.Object, null, null);
        bench.Propose(bench.Plans.Save("patch_refs", "First", new[] { WordOperation.Step("a", "1", "2") }, p => p with { Principal = "claude" }));
        watch.Look().Should().ContainSingle();
        watch.Look().Should().BeEmpty();
        queue.Verify(q => q.List(), Times.Exactly(2), "a folder that changed just now may change again without its time showing it");

        Directory.SetLastWriteTimeUtc(bench.Queue.Folder, DateTime.UtcNow.AddMinutes(-1));
        for (var i = 0; i < 5; i++)
        {
            watch.Look().Should().BeEmpty();
        }

        queue.Verify(q => q.List(), Times.Exactly(3));
        bench.Propose(bench.Plans.Save("patch_refs", "Second", new[] { WordOperation.Step("a", "1", "2") }, p => p with { Principal = "claude" }));
        watch.Look().Should().ContainSingle().Which.Message.Should().Contain("Second");
    }

    /// <summary>An assistant that plans a copy of 200,000 files leaves 17 MB each time, also when nobody approves it.</summary>
    [Fact]
    public async Task Lists_Of_Copies_That_Never_Began_Are_Cleared_After_A_Week()
    {
        using var bench = new RepairsBench();
        RepairsBench.Write(Path.Combine(bench.DriveA, "src", "a.txt"), 10);
        var broker = bench.Broker();
        broker.Allow(RepairOperations.CopyVerified, true);
        var made = bench.Planner.PlanCopy(Path.Combine(bench.DriveA, "src"), Path.Combine(bench.DriveB, "copy"));
        (await bench.ApproveAndRun(broker, bench.Propose(made))).Run!.State.Should().Be(RepairRunState.Done);
        bench.Planner.PlanCopy(Path.Combine(bench.DriveA, "src"), Path.Combine(bench.DriveB, "never"));
        Directory.GetFiles(bench.Copies, "man-*.json").Should().HaveCount(2);

        RepairWatchService.Prune(bench.Data, DateTime.UtcNow.AddDays(6)).Should().Be(0);
        RepairWatchService.Prune(bench.Data, DateTime.UtcNow.AddDays(8)).Should().Be(1);
        broker.Details(made, 0)!.Lines.Should().Contain(l => l.StartsWith("a.txt"), "what was copied stays in the history");
    }

    /// <summary>A digest covers every step, so one before each of 20,000 steps took ten minutes.</summary>
    [Fact]
    public async Task A_Long_Plan_Is_Compared_With_Its_Approval_Once_And_Not_Before_Every_Step()
    {
        using var bench = new RepairsBench();
        var words = new WordOperation("repair_acl");
        var steps = Enumerable.Range(0, 60).Select(i => WordOperation.Step("w" + i, "a", "b")).ToList();
        steps.ForEach(s => words.Words[s.Target] = "a");
        var proposal = bench.Propose("repair_acl", steps.ToArray());
        var plans = new CountedPlans(bench.Plans);
        var broker = new RepairBroker(bench.Queue, plans, bench.Volumes, new[] { words }, bench.Seal, root: bench.Data, clock: () => bench.Now, user: () => "me", isOff: _ => false);
        var (approval, _) = broker.Approve(proposal.Id, proposal.PlanDigest);
        plans.Read = 0;
        (await broker.RunAsync(approval!)).Run!.State.Should().Be(RepairRunState.Done);
        words.Ran.Should().HaveCount(60);
        plans.Read.Should().BeLessThan(15, "the steps are gone through a few times, not once for every step");

        // The approval still holds for this plan only.
        broker.Rule(plans.Load(proposal.PlanId)! with { Title = "Another" }, approval).Decision.Should().Be(RepairDecision.Replan);
    }

    /// <summary>With 600 projects the lists were sorted for every question, and a lock was looked for in every project.</summary>
    [Fact]
    public void Hundreds_Of_Projects_Do_Not_Slow_Every_Question_Down()
    {
        using var pc = new EvidencePc();
        var game = pc.Game();
        for (var i = 0; i < 40; i++)
        {
            pc.Volumes.Pin(Directory.CreateDirectory(Path.Combine(pc.Root, "Other " + i)).FullName);
        }

        var now = pc.Volumes.Current();
        pc.Volumes.Current().Should().BeSameAs(now, "nothing changed");
        pc.Volumes.Rename(game.VolumeId, "My disk");
        pc.Volumes.Current().Volumes.Single().DisplayName.Should().Be("My disk");
        pc.Volumes.Unpin(now.Projects.First(p => p.Name == "Other 3").Id);
        pc.Volumes.Current().Projects.Should().HaveCount(40);
        pc.Attach("Media B");
        pc.Volumes.Current().Projects.Should().OnlyContain(p => pc.Volumes.Locate(p.Id)!.State == ProjectState.Offline);
        pc.Attach();

        pc.Write("Harbor Game", @".hermes3d_orchestrator\locks\1a.lockdir\metadata.json", $$"""{"lock_id":"1a","file":"Assets","owner":"codex","task_id":"T-1","expires_utc":"{{DateTime.UtcNow.AddHours(1):O}}"}""");
        var volumes = new Mock<IVolumeIdentityService>();
        volumes.Setup(v => v.Current()).Returns(() => pc.Volumes.Current());
        volumes.Setup(v => v.Locate(It.IsAny<string>())).Returns((string id) => pc.Volumes.Locate(id));
        new HermesBridge(volumes.Object, pc.Store).LockOn(Path.Combine(pc.Root, @"Harbor Game\Assets\Physics\Player.cs")).Should().Contain("codex");
        volumes.Verify(v => v.Locate(It.Is<string>(id => id != game.Id)), Times.Never(), "the path is in no other project");
    }

    /// <summary>Every check asks for the receipts several times; a project can have 20,000.</summary>
    [Fact]
    public void Receipts_Are_Listed_Again_Only_When_One_Was_Added()
    {
        using var pc = new EvidencePc();
        var game = pc.Game();
        EvidenceReceipt Receipt(string check) => new("rcp-" + Guid.NewGuid().ToString("N"), game.Id, check, EvidenceOutcome.Passed, Array.Empty<EvidenceInput>(), DateTime.UtcNow, DateTime.UtcNow);
        pc.Store.Record(Receipt("a"));
        var folder = Path.Combine(pc.Data("evidence"), game.Id);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddMinutes(-1));
        var seen = pc.Store.Of(game.Id);
        pc.Store.Of(game.Id).Should().BeSameAs(seen);

        // Another program writes one, then takes one away.
        new EvidenceStore(pc.Data("evidence")).Record(Receipt("b"));
        pc.Store.Of(game.Id).Select(r => r.CheckId).Should().BeEquivalentTo("a", "b");
        File.Delete(Path.Combine(folder, seen[0].Id + ".json"));
        pc.Store.Of(game.Id).Select(r => r.CheckId).Should().Equal("b");

        // One that a virus scanner holds is not forgotten.
        var (held, started) = (Receipt("c"), new EvidenceStore(pc.Data("evidence")));
        pc.Store.Record(held);
        using (new FileStream(Path.Combine(folder, held.Id + ".json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddMinutes(-2));
            started.Of(game.Id).Should().ContainSingle();
        }

        started.Of(game.Id).Should().HaveCount(2);
    }

    /// <summary>A plan can leave out millions of files; the page that starts at the last ones took seconds.</summary>
    [Fact]
    public void Omissions_That_Are_Passed_Over_Are_Not_Read()
    {
        var store = new StoragePlanStore(_root);
        var id = StoragePlanStore.NewId();
        using (var ledger = store.StartLedger(id))
        {
            for (var i = 0; i < 5; i++)
            {
                ledger.Write(new StorageOmission("f" + i, 1, 1, StorageClass.System, "belongs to Windows"));
            }

            ledger.Finish();
        }

        var file = Directory.GetFiles(_root).Single();
        File.WriteAllLines(file, File.ReadAllLines(file).Select((l, i) => i < 3 ? "not read" : l));
        store.Omissions(id, 3).Select(o => o.Path).Should().Equal("f3", "f4");
    }

    [Fact]
    public void The_Agent_Watch_Looks_Less_Often_When_A_Look_Takes_Long()
    {
        using var watch = new AgentWatchService(Mock.Of<IAgentBoard>(), null, null, folder: _root);
        watch.Next(TimeSpan.FromMilliseconds(3)).Should().Be(TimeSpan.FromMinutes(1));
        watch.Next(TimeSpan.FromMilliseconds(400)).Should().Be(TimeSpan.FromSeconds(400), "never more than a thousandth of the time");
    }

    /// <summary>What the pages build controls for. The page checker opens each page with such data as well.</summary>
    [Fact]
    public async Task Long_Lists_Show_Their_First_Rows_And_More_When_Asked()
    {
        using var bench = new RepairsBench();
        var words = new WordOperation("repair_acl") { Words = { ["colour"] = "red" } };
        var broker = bench.Broker(words);
        for (var i = 0; i < 12; i++)
        {
            await bench.ApproveAndRun(broker, bench.Propose("repair_acl", WordOperation.Step("colour", words.Words["colour"], "c" + i)));
        }

        bench.Propose("repair_acl", Enumerable.Range(0, 150).Select(_ => WordOperation.Step("colour", "c11", "red")).ToArray());
        var page = new RepairsViewModel(broker, bench.Queue, bench.Planner, bench.Models, bench.Volumes) { OnUi = a => a() };
        await page.RefreshCommand.ExecuteAsync(null);
        page.History.Should().HaveCount(10);
        page.History.MoreText.Should().Be("Show more (not shown: 2)");
        page.History.ShowMoreCommand.Execute(null);
        page.History.Should().HaveCount(12);
        page.History.HasMore.Should().BeFalse();
        await page.RefreshCommand.ExecuteAsync(null);
        page.History.Should().HaveCount(12, "reading again keeps what the user opened");

        var card = page.Waiting.Single();
        card.IsLong.Should().BeFalse();
        card.ShowAllCommand.Execute(null);
        card.Steps.Should().HaveCount(150);
        card.IsLong.Should().BeTrue("they scroll in a frame of their own, which makes only what is on screen");
    }

    [Fact]
    public async Task Results_That_Come_Into_View_Are_Compared_Then()
    {
        using var pc = new EvidencePc();
        var game = pc.Game();
        for (var i = 0; i < 35; i++)
        {
            pc.Store.Record(new EvidenceReceipt("rcp-" + Guid.NewGuid().ToString("N"), game.Id, "check-" + i, EvidenceOutcome.Passed, new[] { new EvidenceInput("commit", EvidencePc.Commit) }, DateTime.UtcNow, DateTime.UtcNow));
        }

        var page = new EvidenceViewModel(new EvidenceServices(pc.Volumes, pc.Jobs, pc.Store, pc.Checks, pc.Budget, pc.Handoffs, pc.Exchange, pc.Hermes, pc.Releases));
        await page.RefreshCommand.ExecuteAsync(null);
        page.Receipts.Should().HaveCount(30).And.OnlyContain(r => r.Decision == "Still holds");
        page.Receipts.ShowMoreCommand.Execute(null);
        await EvidencePc.Until(() => !page.IsBusy);
        page.Receipts.Should().HaveCount(35).And.OnlyContain(r => r.Decision == "Still holds");
    }

    [Fact]
    public async Task Choosing_A_Project_Shows_What_Was_Saved_For_It_And_Saves_Nothing()
    {
        using var lab = new ToolchainLab();
        lab.UnityGame("Input");
        var game = lab.Pin();
        Directory.CreateDirectory(lab.PathOf("second"));
        var second = lab.Volumes.Pin(lab.PathOf("second")).Id;
        lab.Setups.Save(lab.Setups.Of(game) with { ExportTarget = "Web" });
        lab.Setups.Save(lab.Setups.Of(second) with { ExportTarget = "Linux" });
        for (var i = 0; i < 12; i++)
        {
            lab.Feedback.Add(game, "Look at this: " + i, new[] { "camera" }, Array.Empty<string>());
        }

        var page = new ToolchainPageModel(lab.Volumes, lab.Checks(), lab.Feedback, lab.Setups);
        await page.LoadCommand.ExecuteAsync(null);
        foreach (var project in page.Projects.Concat(page.Projects).ToList())
        {
            page.Project = project;
            await page.LoadCommand.ExecuteAsync(null);
            page.ExportTarget.Should().Be(project.Id == game ? "Web" : "Linux");
            page.Feedback.Should().HaveCount(project.Id == game ? 10 : 0);
        }

        lab.Setups.Of(game).ExportTarget.Should().Be("Web");
        lab.Setups.Of(second).ExportTarget.Should().Be("Linux");
        page.ExportTarget = "Windows";
        lab.Setups.Of(page.Project!.Id).ExportTarget.Should().Be("Windows", "a choice of the user is saved");
    }

    /// <summary>Plans that count how often their steps are gone through.</summary>
    private sealed class CountedPlans(IRepairPlans plans) : IRepairPlans
    {
        public int Read { get; set; }

        public RepairPlan Save(string operation, string title, IReadOnlyList<RepairStep> steps, Func<RepairPlan, RepairPlan>? with = null) => plans.Save(operation, title, steps, with);

        public RepairPlan? Load(string planId) => plans.Load(planId) is { } plan ? plan with { Steps = new Steps(this, plan.Steps) } : null;

        private sealed class Steps(CountedPlans owner, IReadOnlyList<RepairStep> steps) : IReadOnlyList<RepairStep>
        {
            public int Count => steps.Count;

            public RepairStep this[int index] => steps[index];

            public IEnumerator<RepairStep> GetEnumerator()
            {
                owner.Read++;
                return steps.GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
