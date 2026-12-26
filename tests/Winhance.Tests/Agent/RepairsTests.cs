using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.Agent.Repairs;

/// <summary>The review queue, the broker and the journal (agent contract WF-30, WF-36).</summary>
public sealed class RepairsTests : IDisposable
{
    private readonly RepairsBench _bench = new();

    public void Dispose() => _bench.Dispose();

    private static RepairStep Word(string word = "colour", string? path = null) => WordOperation.Step(word, "red", "blue", path);

    private static WordOperation Words(string name = "patch_refs", bool onByDefault = true) => new(name, onByDefault) { Words = { ["colour"] = "red", ["shape"] = "red", ["size"] = "red" } };

    [Fact]
    public void A_Request_Id_Gives_One_Proposal_And_Is_Refused_With_Other_Arguments()
    {
        var plan = _bench.Plans.Save("patch_refs", "One", new[] { Word() });
        var other = _bench.Plans.Save("patch_refs", "Two", new[] { Word() });

        var first = _bench.Queue.Propose("req-1", plan.Id, "patch_refs", "Claude").Proposal!;
        _bench.Queue.Propose("req-1", plan.Id, "patch_refs", "Claude").Proposal.Should().Be(first);
        _bench.Queue.Propose("req-2", plan.Id, "patch_refs", "Claude").Proposal!.Id.Should().Be(first.Id, "a plan is reviewed once");
        _bench.Queue.Propose("req-1", other.Id, "patch_refs", "Claude").ReasonCode.Should().Be("request_id_reused");
        _bench.Queue.Propose("req-1", other.Id, "patch_refs", "Codex").Proposal.Should().NotBeNull("request ids belong to a client");
        _bench.Queue.List().Should().HaveCount(2);
        first.ExpiresUtc.Should().Be(plan.ExpiresUtc);

        // What became of it is told to the same request, and the plan cannot be proposed again.
        _bench.Queue.Record(first.Id, RepairProposalState.Rejected, "Rejected.");
        _bench.Queue.Propose("req-1", plan.Id, "patch_refs", "Claude").Proposal!.State.Should().Be(RepairProposalState.Rejected);
        _bench.Queue.Propose("req-3", plan.Id, "patch_refs", "Claude").ReasonCode.Should().Be("plan_used");
    }

    [Fact]
    public void Only_A_Live_Plan_Of_A_Known_Operation_Is_Queued()
    {
        var plan = _bench.Plans.Save("patch_refs", "One", new[] { Word() }, p => p with { Principal = "Claude", Volumes = new Dictionary<string, int> { [_bench.Id("A")] = _bench.Generation("A") } });
        string? Reason(string planId, string operation, string who = "Claude") => _bench.Queue.Propose("r" + Guid.NewGuid().ToString("N"), planId, operation, who).ReasonCode;

        Reason(plan.Id, "run_shell").Should().Be("unknown_operation");
        Reason(plan.Id, "eject").Should().Be("operation_mismatch");
        Reason("plan-none", "patch_refs").Should().Be("plan_unavailable");
        Reason(plan.Id, "patch_refs", "Codex").Should().Be("other_principal");
        _bench.Queue.Propose("two words", plan.Id, "patch_refs", "Claude").ReasonCode.Should().Be("invalid_request_id");
        _bench.Off.Add("patch_refs");
        Reason(plan.Id, "patch_refs").Should().Be("operation_off");
        _bench.Off.Clear();
        _bench.Detach("A");
        Reason(plan.Id, "patch_refs").Should().Be("volume_changed");
        _bench.Attach("A", _bench.DriveA);
        Reason(plan.Id, "patch_refs").Should().Be("volume_changed", "it was away: anything may have happened to it");
        _bench.Queue.List().Should().BeEmpty();
        _bench.Now += RepairPlanStore.Lifetime;
        Reason(plan.Id, "patch_refs").Should().Be("plan_unavailable", "it expired");
    }

    [Theory]
    [InlineData("CASE-27", "Refused")]
    [InlineData("CASE-28", "Replan")]
    [InlineData("CASE-29", "PendingUser")]
    [InlineData("CASE-30", "EligibleForBroker")]
    [InlineData("CASE-31", "NoChange")]
    [InlineData("CASE-32", "Refused")]
    public async Task The_Action_Cases_Of_The_Kit(string id, string expected)
    {
        var words = Words(id == "CASE-29" ? "request_close" : "repair_acl", onByDefault: id != "CASE-31");
        var broker = _bench.Broker(words);
        RepairOutcome outcome;
        switch (id)
        {
            case "CASE-27": // a verb that is not on the list, though a file in the queue says it is proposed
                var shell = _bench.Plans.Save("run_shell", "Run a command", new[] { Word() });
                var forged = new RepairProposal("prop-" + AgentFiles.Hash(shell.Id), shell.Id, "run_shell", "Run", RepairPlanStore.Digest(shell), _bench.Now, shell.ExpiresUtc);
                AgentFiles.Write(Path.Combine(_bench.Queue.Folder, forged.Id + ".json"), forged);
                outcome = await _bench.ApproveAndRun(broker, forged);
                break;
            case "CASE-28": // approved, and then the drive went away and came back
                var stale = _bench.Propose("repair_acl", Word());
                var approval = broker.Approve(stale.Id, stale.PlanDigest).Approval!;
                _bench.Detach("A");
                _ = _bench.Volumes.Current();
                _bench.Attach("A", _bench.DriveA);
                outcome = await broker.RunAsync(approval);
                break;
            case "CASE-29":
                _bench.Propose("request_close", Word());
                outcome = new RepairOutcome(broker.Rule(broker.Waiting().Single().Plan!, null), null);
                break;
            case "CASE-32":
                var once = _bench.Propose("repair_acl", Word());
                var used = broker.Approve(once.Id, once.PlanDigest).Approval!;
                (await broker.RunAsync(used)).Ruling.MayRun.Should().BeTrue();
                words.Words["colour"] = "red"; // so that only the approval stands in the way
                words.Ran.Clear();
                (await broker.RunAsync(used with { Id = "yes-other" })).Ruling.Decision.Should().Be(RepairDecision.Refused, "nobody but the broker makes approvals");
                outcome = await broker.RunAsync(used);
                _bench.Queue.Record(once.Id, RepairProposalState.Waiting, "forged"); // back in the queue
                broker.Waiting().Single().Ruling.Decision.Should().Be(RepairDecision.Refused, "a plan runs once");
                broker.Approve(once.Id, once.PlanDigest).Approval.Should().BeNull();
                break;
            default: // 30: everything holds. 31: the user does not allow this kind
                outcome = await _bench.ApproveAndRun(broker, _bench.Propose("repair_acl", Word()));
                break;
        }

        outcome.Ruling.Decision.ToString().Should().Be(expected, outcome.Ruling.Reason);
        words.Ran.Should().HaveCount(expected == "EligibleForBroker" ? 1 : 0);
        words.Words["colour"].Should().Be(expected == "EligibleForBroker" ? "blue" : "red");
        if (expected != "EligibleForBroker" && id != "CASE-32")
        {
            Directory.Exists(_bench.RunsFolder).Should().BeFalse("nothing was run");
        }
    }

    [Theory]
    [InlineData("drive")]
    [InlineData("switch")]
    [InlineData("pc")]
    [InlineData("user")]
    [InlineData("time")]
    public async Task Everything_Is_Asked_Again_Before_Every_Step(string change)
    {
        var words = Words();
        var broker = _bench.Broker(words);
        words.During = _ =>
        {
            switch (change)
            {
                case "drive":
                    _bench.Attach("A", _bench.DriveA, identity: "X"); // another disk under the same letter
                    break;
                case "switch":
                    broker.Allow("patch_refs", false);
                    break;
                case "pc":
                    _bench.Off.Add("patch_refs");
                    break;
                case "user":
                    _bench.User = "somebody else";
                    break;
                default:
                    _bench.Now += RepairPlanStore.Lifetime;
                    break;
            }
        };

        var outcome = await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word(), Word("shape")));

        words.Ran.Should().Equal("colour");
        outcome.Run!.State.Should().Be(RepairRunState.Stopped);
        outcome.Run.Problem.Should().NotBeNullOrEmpty();
        outcome.Run.Steps.Select(s => s.State).Should().Equal(RepairStepState.Verified, RepairStepState.Waiting);
        _bench.Queue.List().Single().State.Should().Be(RepairProposalState.Partial);
    }

    [Fact]
    public void A_Step_Touches_Only_Plain_Paths_On_The_Plans_Drives()
    {
        // Only drive A is in this plan. The drive Windows runs from cannot be swapped, so it need not be.
        var home = _bench.Root;
        _bench.Attach("R", @"R:\");
        string? Problem(string path)
        {
            var plan = _bench.Plans.Save("patch_refs", "One", new[] { Word(path: path) }, p => p with { Volumes = new Dictionary<string, int> { [_bench.Id("A")] = 1 } });
            return _bench.Broker(Words()).Waiting().Concat(new[] { Review(plan) }).Last().StepProblems[0];
        }

        RepairReview Review(RepairPlan plan)
        {
            var proposal = _bench.Propose(plan);
            return _bench.Broker(Words()).Waiting().Single(r => r.Proposal.Id == proposal.Id);
        }

        Problem(Path.Combine(home, "settings.json")).Should().BeNull();
        Problem("$.root").Should().BeNull("it is not a path");
        foreach (var bad in new[] { home + @"\..\other.json", home + @"\a.json:hidden", @"\\server\share\a.json", @"\\?\C:\a.json", @"Q:\a.json", @"R:\a.json", VolumeRef.Of(_bench.Id("B"), "a.json") })
        {
            Problem(bad).Should().NotBeNull(bad);
        }
    }

    [Fact]
    public async Task A_Plan_Changed_After_The_User_Saw_It_Does_Not_Run()
    {
        var words = Words();
        var broker = _bench.Broker(words);
        var proposal = _bench.Propose("patch_refs", Word());
        var approval = broker.Approve(proposal.Id, proposal.PlanDigest).Approval!;

        // Another program writes a different plan into the file, with a digest that fits it.
        var file = Path.Combine(_bench.Data, "plans", proposal.PlanId + ".json");
        var plan = _bench.Plans.Load(proposal.PlanId)! with { Steps = new[] { WordOperation.Step("colour", "red", "black") } };
        AgentFiles.Write(file, new PlanFile(plan, RepairPlanStore.Digest(plan)));
        _bench.Plans.Load(proposal.PlanId).Should().NotBeNull("the file itself is sound");

        (await broker.RunAsync(approval)).Ruling.Decision.Should().Be(RepairDecision.Replan);
        broker.Waiting().Single().Plan.Should().BeNull("the page does not show a plan that is not the proposed one");
        broker.Approve(proposal.Id, RepairPlanStore.Digest(plan)).Approval.Should().BeNull();
        words.Ran.Should().BeEmpty();
    }

    [Fact]
    public void A_Client_Can_Propose_Its_Own_Plan_However_It_Writes_Its_Name()
    {
        var broker = _bench.Broker(Words());
        foreach (var name in new[] { " Claude\u0007 Code\t", new string('x', 99) + " and more", new string('y', 99) + "\U0001F600" })
        {
            var plan = _bench.Plans.Save("patch_refs", "One", new[] { Word() }, p => p with { Principal = name });

            var (proposal, _, problem) = _bench.Queue.Propose("r-" + plan.Id, plan.Id, "patch_refs", name);

            proposal.Should().NotBeNull(problem);
            broker.Approve(proposal!.Id, proposal.PlanDigest).Approval.Should().NotBeNull();
            ClientName.Clean(proposal.Principal).Should().Be(proposal.Principal).And.NotBeNull();
        }

        ClientName.Of("Claude Code", "claude-code").Should().Be("Claude Code", "the title is the name for people");
        ClientName.Of(" \u0007", "claude-code").Should().Be("claude-code");
        ClientName.Of(null, " ").Should().BeNull();
    }

    [Fact]
    public void A_Plan_Proposed_In_Another_Clients_Name_Is_Refused()
    {
        var broker = _bench.Broker(Words());
        var plan = _bench.Plans.Save("patch_refs", "One", new[] { Word() }, p => p with { Principal = "Claude" });
        var proposal = _bench.Propose(plan);
        broker.Approve(proposal.Id, proposal.PlanDigest).Approval.Should().NotBeNull();

        AgentFiles.Write(Path.Combine(_bench.Queue.Folder, proposal.Id + ".json"), proposal with { Principal = "Codex" });
        broker.Approve(proposal.Id, proposal.PlanDigest).Ruling.Decision.Should().Be(RepairDecision.Refused);
    }

    [Fact]
    public async Task The_Journal_Has_Each_Step_On_The_Disk_Before_It_Is_Made_And_After()
    {
        var words = Words();
        var seen = new List<string>();
        words.During = _ => seen.Add(string.Join(",", LineLog.Read(Directory.GetFiles(_bench.RunsFolder, "run-*.jsonl").Single())!.Select(l => (string)JsonNode.Parse(l[65..])!["kind"]!)));

        var outcome = await _bench.ApproveAndRun(_bench.Broker(words), _bench.Propose("patch_refs", Word(), Word("shape")));

        seen.Should().Equal("Begin,Prepared", "Begin,Prepared,Applied,Verified,Prepared");
        outcome.Run!.State.Should().Be(RepairRunState.Done);
        outcome.Run.Continue.Should().BeNull();
        _bench.Queue.List().Single().Summary.Should().Be("Done and checked: 2 of 2 steps.");
    }

    [Fact]
    public async Task A_Crash_After_The_Check_Goes_On_At_The_Check_And_Removes_Nothing_Twice()
    {
        var original = RepairsBench.Write(Path.Combine(_bench.DriveA, "model.bin"), 100);
        var copy = Path.Combine(_bench.DriveB, "model.bin");
        var moving = new MovingOperation();
        await _bench.ApproveAndRun(_bench.Broker(moving), _bench.Propose("guard_backup", new RepairStep("move file", "model.bin", original, copy)));
        (moving.Removals, moving.Checks).Should().Be((1, 1));

        // The app dies before the journal says "verified". Started again, it shows the run and does nothing by itself.
        _bench.CrashAfter("Applied");
        var again = _bench.Broker(moving);
        var run = again.Runs().Single();
        run.State.Should().Be(RepairRunState.Interrupted);
        run.Continue!.MayRun.Should().BeTrue();
        (moving.Removals, moving.Checks).Should().Be((1, 1), "only the user goes on");
        File.WriteAllText(original, "a new file with the old name");

        var outcome = await again.ContinueAsync(run.Id);

        outcome.Run!.State.Should().Be(RepairRunState.Done);
        (moving.Removals, moving.Checks).Should().Be((1, 2), "the check is made again, the removal is not");
        File.Exists(original).Should().BeTrue();

        // The same after the check itself was written: nothing at all is left to do.
        _bench.CrashAfter("Verified");
        (await _bench.Broker(moving).ContinueAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Done);
        (moving.Removals, moving.Checks).Should().Be((1, 2));
    }

    [Fact]
    public async Task A_Crash_Inside_A_Step_Is_Not_Guessed_At()
    {
        var words = Words();
        await _bench.ApproveAndRun(_bench.Broker(words), _bench.Propose("patch_refs", Word(), Word("shape")));
        _bench.CrashAfter("Prepared"); // the word was set; the journal does not know

        var broker = _bench.Broker(words);
        var outcome = await broker.ContinueAsync(broker.Runs().Single().Id);

        outcome.Ruling.Decision.Should().Be(RepairDecision.Replan);
        words.Ran.Should().Equal("colour", "shape");
        broker.Runs().Single().Steps[1].State.Should().Be(RepairStepState.Prepared);

        words.Words["shape"] = "red"; // as if the step had not got that far
        (await broker.ContinueAsync(broker.Runs().Single().Id)).Run!.State.Should().Be(RepairRunState.Done);
        words.Ran.Should().Equal("colour", "shape", "shape");
    }

    [Fact]
    public async Task Undo_Looks_First_And_Says_What_It_Could_Not_Restore()
    {
        var words = Words();
        var broker = _bench.Broker(words);
        var run = (await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word(), Word("shape"), Word("size")))).Run!;
        words.Words["shape"] = "green"; // somebody changed it since

        broker.Allow("patch_refs", false); // turning the kind off does not take undo away
        var undone = (await broker.UndoAsync(run.Id)).Run!;

        undone.State.Should().Be(RepairRunState.PartlyUndone);
        undone.Steps.Select(s => s.State).Should().Equal(RepairStepState.Compensated, RepairStepState.Kept, RepairStepState.Compensated);
        undone.Steps[1].Problem.Should().Contain("changed since");
        words.Words.Should().Contain("colour", "red").And.Contain("shape", "green").And.Contain("size", "red");

        words.Words["shape"] = "blue"; // put right by hand: undo can finish
        (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        broker.Runs().Single().Undo.Should().BeNull();
        _bench.Queue.List().Single().State.Should().Be(RepairProposalState.Undone);
    }

    [Fact]
    public async Task Undo_Waits_For_The_Drive_And_Its_Letter()
    {
        var words = Words();
        var broker = _bench.Broker(words);
        var run = (await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word()))).Run!;

        _bench.Detach("A");
        (await broker.UndoAsync(run.Id)).Ruling.Reason.Should().Contain("not connected");
        _bench.Attach("A", Path.Combine(_bench.Root, "moved") + "\\");
        (await broker.UndoAsync(run.Id)).Ruling.Reason.Should().Contain("letter");
        words.Words["colour"].Should().Be("blue");
        _bench.Attach("A", _bench.DriveA);
        (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
    }

    [Fact]
    public async Task A_Repair_That_Changes_The_Letter_Itself_Can_Be_Undone()
    {
        var words = Words();
        words.During = _ => _bench.Attach("A", Path.Combine(_bench.Root, "moved") + "\\");
        var broker = _bench.Broker(words);
        var run = (await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word()))).Run!;

        run.State.Should().Be(RepairRunState.Done);
        (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);

        // A drive that went away before the end is still looked for where it was.
        words.During = _ => _bench.Detach("A");
        run = (await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word(), Word("shape")))).Run!;
        run.State.Should().Be(RepairRunState.Stopped);
        _bench.Attach("A", _bench.DriveA);
        (await broker.UndoAsync(run.Id)).Ruling.Reason.Should().Contain("moved");
    }

    [Fact]
    public async Task A_Record_Winhance_Did_Not_Write_Is_Not_Acted_On()
    {
        var words = Words(onByDefault: false);
        var broker = _bench.Broker(words);
        broker.Allow("patch_refs", true);
        var run = (await _bench.ApproveAndRun(broker, _bench.Propose("patch_refs", Word()))).Run!;
        run.State.Should().Be(RepairRunState.Done);

        // Another program edits what undo would put back.
        var file = Directory.GetFiles(_bench.RunsFolder, "run-*.jsonl").Single();
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text.Replace("\"was\":\"red\"", "\"was\":\"mine\"", StringComparison.Ordinal));
        broker.Runs().Single().Should().Match<RepairRun>(r => r.State == RepairRunState.Unverified && r.Plan == null && r.Undo == null && r.Continue == null);
        (await broker.UndoAsync(run.Id)).Ruling.Decision.Should().Be(RepairDecision.Refused);
        words.Words["colour"].Should().Be("blue");

        // A line cut in half by a power cut is only a line that was not written.
        File.WriteAllText(file, text + "1234567890 {\"kind\":\"En");
        broker.Runs().Single().State.Should().Be(RepairRunState.Done);

        // Nor can another program allow a kind of repair.
        var kinds = Path.Combine(_bench.RunsFolder, "kinds.json");
        broker.Allow("patch_refs", false);
        File.WriteAllText(kinds, File.ReadAllText(kinds).Replace("false", "true", StringComparison.Ordinal));
        broker.Kinds().Single(k => k.Operation == "patch_refs").IsOn.Should().BeFalse();
        broker.Allow("patch_refs", true);
        _bench.Broker(words).Kinds().Single(k => k.Operation == "patch_refs").IsOn.Should().BeTrue("the app's own choice is kept");
        _bench.Seal = new RepairSeal(new byte[] { 9 });
        _bench.Broker(words).Kinds().Single(k => k.Operation == "patch_refs").IsOn.Should().BeFalse("it was chosen on another PC");
    }

    [Fact]
    public void The_Key_Is_Only_Trusted_When_Administrators_Alone_Can_Open_It()
    {
        var file = Path.Combine(_bench.Root, "key", "repair.key");
        var portable = new RepairSeal(file, adminOnly: false);
        var seal = portable.Of("text");
        new RepairSeal(file, adminOnly: false).Fits("text", seal).Should().BeTrue();
        new RepairSeal(file, adminOnly: false).Fits("texts", seal).Should().BeFalse();

        // The same file is an ordinary one: as an administrators' key it is refused, and replaced when there is a right to.
        new RepairSeal(file, adminOnly: true).Fits("text", seal).Should().BeFalse();
        var admin = new RepairSeal(file, adminOnly: true);
        if (admin.Problem == null)
        {
            var own = admin.Of("text");
            own.Should().NotBe(seal);
            RepairSeal.IsAdminOnly(new FileInfo(file).GetAccessControl()).Should().BeTrue();
            new RepairSeal(file, adminOnly: true).Fits("text", own).Should().BeTrue();
        }
    }

    [Fact]
    public void The_Mcp_Server_Can_Propose_And_Nothing_Else()
    {
        var services = new ServiceCollection().AddAgentContract(inApp: false);
        services.Should().Contain(s => s.ServiceType == typeof(IRepairQueue));
        services.Should().NotContain(s => s.ServiceType == typeof(IRepairBroker) || s.ServiceType == typeof(IRepairOperation) || s.ServiceType == typeof(CopyVerifiedOperation));
        new ServiceCollection().AddAgentContract(inApp: true).Should().Contain(s => s.ServiceType == typeof(IRepairBroker)).And.Contain(s => s.ServiceType == typeof(IRepairOperation));
    }

    [Fact]
    public void One_Attachment_Has_One_Number_In_Every_Program()
    {
        // The app and the MCP server count attachments apart; a plan of one must still hold in the other.
        var drives = new Source { Now = Seen("7:HarddiskVolume5") };
        VolumeIdentityService New(bool app) => new(drives, new VolumeIdentityStore(Path.Combine(_bench.Root, "shared")), remember: app);
        int Number(VolumeIdentityService s) => s.Current().Volumes.Single().Generation;
        var app = New(true);
        Number(app).Should().Be(1);
        var server = New(false);
        Number(server).Should().Be(1);
        Number(New(true)).Should().Be(1, "starting the app again does not unplug a drive");

        drives.Now = Seen("7:HarddiskVolume9"); // unplugged and plugged in again between two looks
        Number(app).Should().Be(2);
        Number(server).Should().Be(2);
        Number(New(false)).Should().Be(2);

        static VolumeObservation Seen(string mount) => new(@"Q:\") { PartitionId = "gpt:abcdef0123", Serial = "A1B2-C3D4", PartitionLength = 5, Mount = mount };
    }

    [Fact]
    public void An_Assistants_Repair_Is_Announced_Once()
    {
        var plan = _bench.Plans.Save("patch_refs", "Fix 2 paths", new[] { Word() }, p => p with { Principal = "Claude" });
        using var watch = new RepairWatchService(_bench.Queue, null, null);
        _bench.Propose("patch_refs", Word());
        watch.Look().Should().BeEmpty("the user's own plans are on the page already");
        _bench.Propose(plan);
        watch.Look().Single().Message.Should().Contain("Fix 2 paths").And.Contain("Repairs");
        watch.Look().Should().BeEmpty();
    }

    [Fact]
    public void Old_Files_Go_And_The_Switches_Stay()
    {
        var broker = _bench.Broker(Words());
        broker.Allow("patch_refs", false);
        _bench.Propose("patch_refs", Word());
        RepairWatchService.Prune(_bench.Data, DateTime.UtcNow).Should().Be(0);
        RepairWatchService.Prune(_bench.Data, DateTime.UtcNow + RepairWatchService.Keep + TimeSpan.FromDays(1)).Should().Be(3, "a plan, a proposal and a request");
        broker.Kinds().Single(k => k.Operation == "patch_refs").IsOn.Should().BeFalse();
    }

    private sealed record PlanFile(RepairPlan Plan, string Digest);

    private sealed class Source : IVolumeObservationSource
    {
        public VolumeObservation Now { get; set; } = new(@"Q:\");

        public string Fingerprint() => Now.Mount!;

        public IReadOnlyList<VolumeObservation> Observe() => new[] { Now };
    }
}
