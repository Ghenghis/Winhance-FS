using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Access;
using Winhance.Tests.Agent.Repairs;
using Winhance.Tests.Agent.Toolchain;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Agent.Acceptance;

/// <summary>These tests say with environment variables where the contract keeps its files, so nothing else runs beside them.</summary>
[CollectionDefinition(nameof(AcceptanceDTests), DisableParallelization = true)]
public sealed class AcceptanceDCollection;

/// <summary>
/// Access problems, repairs, copies, game gates and feedback (WF-11, 12, 23, 30 to 32, 35 to 37, 43 to 45, 49) through
/// the services as the app and the MCP server register them. Only the drives, the Recycle Bin, which programs run and
/// the asking of a program to close are made up; files, permissions and open files are real, in one temporary folder.
/// </summary>
[Collection(nameof(AcceptanceDTests))]
public sealed class AcceptanceDTests : IDisposable, IVolumeObservationSource, IModelRuntimes, IModelProgramProbe, IProgramCloser
{
    private const int Chunk = CopyVerifiedOperation.ChunkBytes;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(Path.GetTempPath()), "winhance-accept-d-" + Guid.NewGuid().ToString("N")[..12])).FullName;
    private readonly Dictionary<string, string?> _environment = new();
    private readonly Dictionary<string, VolumeObservation> _attached = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _open = new();
    private readonly List<string> _denied = new();
    private readonly List<int> _asked = new();
    private readonly AccessBench.FakeOwners _owners = new();
    private readonly AccessBench.FakeProbe _probe = new();
    private Func<int, bool> _answer = _ => true;
    private int _looks;

    public AcceptanceDTests()
    {
        foreach (var (name, folder) in new[] { ("WINHANCE_DATA_ROOT", "data"), ("WINHANCE_FS_AGENT_DATA", "agent"), ("WINHANCE_FS_DRIVES", "library"), ("WINHANCE_FS_PROPOSALS", "proposals") })
        {
            _environment[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, Path.Combine(_root, folder));
        }

        Attach("PC", Path.GetPathRoot(_root)!);
        Attach("A", Directory.CreateDirectory(DriveA).FullName);
        Attach("B", Directory.CreateDirectory(DriveB).FullName);
    }

    /// <summary>Gets a folder on the PC's own drive. A pinned project has to be on a drive with a letter.</summary>
    private string Home => Path.Combine(_root, "home");

    private string DriveA => Path.Combine(_root, "A") + "\\";

    private string DriveB => Path.Combine(_root, "B") + "\\";

    public void Dispose()
    {
        _open.AsEnumerable().Reverse().ToList().ForEach(o => o.Dispose());
        _denied.ForEach(f => Rule(f, remove: true));
        foreach (var (name, value) in _environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Another program still looks at a file; it is only a temporary folder.
        }
    }

    // ------------------------------------------------------------ What is made up

    public string Fingerprint() => _looks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public IReadOnlyList<VolumeObservation> Observe() => _attached.Values.ToList();

    public IReadOnlyList<string> Running(string store) => Array.Empty<string>();

    public IReadOnlyList<string> Running() => Array.Empty<string>();

    public bool AskToClose(int processId)
    {
        _asked.Add(processId);
        return _answer(processId);
    }

    public Task<string?> RestartServiceAsync(string service, CancellationToken cancellationToken) => throw new InvalidOperationException("No service is in these tests.");

    private void Attach(string drive, string at, string? identity = null)
    {
        var mark = ((int)(identity ?? drive)[0]).ToString("x");
        _attached[drive] = new VolumeObservation(at)
        {
            PartitionId = "gpt:" + string.Concat(Enumerable.Repeat(mark, 8)) + "11112222",
            PartitionLength = 1_000_000,
            Serial = $"00{mark}-1C2D",
            Label = "Media " + (identity ?? drive),
            VolumeName = $"volume-{drive}-{identity}",
            FileSystem = "NTFS",
            TotalBytes = 1_000_000,
            Mount = "boot:" + ++_looks,
        };
    }

    private void Detach(string drive)
    {
        _attached.Remove(drive);
        _looks++;
    }

    /// <summary>The app, started (again): everything it knows it reads from its files.</summary>
    private ServiceProvider App()
    {
        var transfers = new Mock<IFileTransferService>();
        transfers.Setup(t => t.RecycleAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Nothing goes to the Recycle Bin in these tests."));
        var services = new ServiceCollection();
        services.AddSingleton<IVolumeObservationSource>(this);
        services.AddSingleton<IModelRuntimes>(this);
        services.AddSingleton<IModelProgramProbe>(this);
        services.AddSingleton(transfers.Object);
        services.AddSingleton<IDuplicateFinderService>(new DuplicateFinderService(Mock.Of<ILogService>()));
        services.AddSingleton<IForensicsService>(new ForensicsService(Mock.Of<ILogService>()));
        services.AddSingleton<IChangeProposalQueue>(sp => new ChangeProposalQueue(guard: sp.GetRequiredService<IVolumeIdentityService>()));
        services.AddAgentContract(inApp: true);
        services.AddSingleton<IProgramCloser>(this);
        services.AddSingleton<ILockOwners>(_owners);
        services.AddSingleton<IAccessProbe>(_probe);
        var app = services.BuildServiceProvider();
        _open.Add(app);
        return app;
    }

    /// <summary>The services of the MCP server, beside the app.</summary>
    private ServiceProvider Server()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IVolumeObservationSource>(this);
        services.AddAgentContract(inApp: false);
        var server = services.BuildServiceProvider();
        _open.Add(server);
        return server;
    }

    private string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void Rule(string folder, bool remove = false)
    {
        var item = new DirectoryInfo(folder);
        var security = item.GetAccessControl();
        var rule = new FileSystemAccessRule(AclPlanner.User, FileSystemRights.ReadData, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        if (remove)
        {
            security.RemoveAccessRule(rule);
        }
        else
        {
            security.AddAccessRule(rule);
            _denied.Add(folder);
        }

        item.SetAccessControl(security);
    }

    private static string Permissions(string path) => AccessRights.Read(path, Directory.Exists(path)).GetSecurityDescriptorSddlForm(AclPlanner.Parts);

    /// <summary>A place on the PC's own drive as plans name it.</summary>
    private static string Ref(IServiceProvider app, string path) => Id(app, "PC") + ":" + path[3..].Replace('\\', '/');

    private static string Id(IServiceProvider app, string drive) => app.GetRequiredService<IVolumeIdentityService>().Current().Volumes.Single(v => v.Label == "Media " + drive).Id;

    private static async Task<RepairOutcome> ApproveAndRun(IServiceProvider app, RepairProposal proposal)
    {
        var broker = app.GetRequiredService<IRepairBroker>();
        var review = broker.Waiting().Single(r => r.Proposal.Id == proposal.Id);
        if (review.Plan == null)
        {
            return new RepairOutcome(review.Ruling, null);
        }

        var (approval, ruling) = broker.Approve(proposal.Id, RepairPlanStore.Digest(review.Plan));
        return approval == null ? new RepairOutcome(ruling, null) : await broker.RunAsync(approval);
    }

    private static RepairProposal Propose(IServiceProvider app, string planId, string operation, string? who = "Claude") =>
        app.GetRequiredService<IRepairQueue>().Propose("r-" + planId, planId, operation, who) is { Proposal: { } proposal } ? proposal : throw new InvalidOperationException("Not queued.");

    /// <summary>What a crash leaves of the only journal: everything up to the last line of a kind.</summary>
    private static void CrashAfter(string kind)
    {
        var journal = Directory.GetFiles(AgentFiles.Folder("runs"), "run-*.jsonl").Single();
        var lines = File.ReadAllLines(journal).ToList();
        var last = lines.FindLastIndex(l => l.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal));
        last.Should().BePositive();
        File.WriteAllText(journal, string.Concat(lines.Take(last + 1).Select(l => l + "\n")));
    }

    /// <summary>A pinned project whose folder above refuses the account to read, and the plan made for it.</summary>
    /// <param name="server">The assistants' server, when "Claude" asks there; null for the app itself.</param>
    private (string Parent, string Project, AccessReport Report) Denied(IServiceProvider app, IServiceProvider? server = null)
    {
        var parent = Path.Combine(Home, "Parent");
        var project = Path.Combine(parent, "Game");
        Write(Path.Combine(project, "project.godot"), "config/name=\"Harbor\"\n");
        Write(Path.Combine(parent, "Sibling", "private.txt"), "x");
        var pinned = app.GetRequiredService<IVolumeIdentityService>().Pin(project);
        Rule(parent);
        var report = (server ?? app).GetRequiredService<IAccessDiagnosis>().Diagnose(pinned.Id, AccessOperation.Read, server == null ? null : "Claude");
        report.Cause.Should().Be(AccessCause.AclDenied, report.Summary);
        return (parent, project, report);
    }

    // ------------------------------------------------------------ WF-30

    /// <summary>CASE-27 to CASE-32 of the kit, with the repairs that ship instead of made-up ones: the assistants' server makes
    /// and proposes the plan, the app decides and runs.</summary>
    [Theory]
    [InlineData("CASE-27", "refused")]
    [InlineData("CASE-28", "replan")]
    [InlineData("CASE-29", "pending_user")]
    [InlineData("CASE-30", "eligible_for_broker")]
    [InlineData("CASE-31", "no_change")]
    [InlineData("CASE-32", "refused")]
    public async Task WF_30_The_Kits_Action_Cases_Hold_For_The_Shipped_Repairs(string kitCase, string expected)
    {
        var app = App();
        var broker = app.GetRequiredService<IRepairBroker>();
        broker.Problem.Should().BeNull();
        broker.Kinds().Select(k => k.Operation).Should().BeEquivalentTo(RepairOperations.Names, "every kind the contract names has its operation in the app, and there is no other");
        broker.Allow("request_close", true);
        broker.Allow("repair_acl", kitCase != "CASE-31"); // off is how a user says no to a whole kind
        var server = Server();
        var (_, project, report) = Denied(app, server);
        var before = Permissions(project);
        RepairRuling ruling;
        switch (kitCase)
        {
            case "CASE-27":
                var plan = app.GetRequiredService<IRepairPlans>().Save("run_shell", "Run a command", new[] { new RepairStep("run", "cmd.exe /c del", null, null) });
                app.GetRequiredService<IRepairQueue>().Propose("r-1", plan.Id, "run_shell", "Claude").ReasonCode.Should().Be("unknown_operation");
                var forged = new RepairProposal("prop-" + AgentFiles.Hash(plan.Id), plan.Id, "run_shell", "Run", RepairPlanStore.Digest(plan), DateTime.UtcNow, plan.ExpiresUtc);
                AgentFiles.Write(Path.Combine(AgentFiles.Folder("repairs"), forged.Id + ".json"), forged);
                ruling = (await ApproveAndRun(app, forged)).Ruling;
                break;
            case "CASE-28":
                var stale = Propose(server, report.PlanId!, "repair_acl");
                var early = broker.Approve(stale.Id, stale.PlanDigest).Approval!;
                Detach("PC");
                app.GetRequiredService<IVolumeIdentityService>().Current();
                Attach("PC", Path.GetPathRoot(_root)!);
                ruling = (await broker.RunAsync(early)).Ruling;
                break;
            case "CASE-29":
                _probe.TrySays = WindowsError.SharingViolation;
                _owners.Says = () => new[] { new LockOwner(11, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true } };
                var close = app.GetRequiredService<IAccessDiagnosis>().DiagnosePath(Write(Path.Combine(Home, "scene.txt"), "x"), AccessOperation.Write);
                Propose(app, close.PlanId!, close.PlanOperation!).State.Should().Be(RepairProposalState.Waiting);
                ruling = ((RepairBroker)broker).Rule(broker.Waiting().Single().Plan!, null);
                break;
            case "CASE-32":
                var once = Propose(server, report.PlanId!, "repair_acl");
                var used = broker.Approve(once.Id, once.PlanDigest).Approval!;
                var run = (await broker.RunAsync(used)).Run!;
                run.State.Should().Be(RepairRunState.Done, run.Problem);
                (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone); // so that only the approval stands in the way
                ruling = (await broker.RunAsync(used)).Ruling;
                app.GetRequiredService<IRepairQueue>().Record(once.Id, RepairProposalState.Waiting, "forged");
                broker.Approve(once.Id, once.PlanDigest).Ruling.Decision.Should().Be(RepairDecision.Refused, "a plan runs once, whatever the queue says");
                break;
            default:
                ruling = (await ApproveAndRun(app, Propose(server, report.PlanId!, "repair_acl"))).Ruling;
                Propose(server, report.PlanId!, "repair_acl").State.Should().Be(kitCase == "CASE-30" ? RepairProposalState.Done : RepairProposalState.Waiting, "asked again, the server tells what became of it");
                break;
        }

        string.Concat(ruling.Decision.ToString().Select((c, i) => (i > 0 && char.IsUpper(c) ? "_" : string.Empty) + char.ToLowerInvariant(c))).Should().Be(expected, $"{kitCase}: {ruling.Reason}");
        (Permissions(project) == before).Should().Be(kitCase != "CASE-30");
        _asked.Should().BeEmpty();
    }

    /// <summary>Plan files lie in the user's own folder, where any program can write sound ones.</summary>
    [Fact]
    public void WF_30_Forged_Plans_Of_The_Shipped_Kinds_Never_Get_An_Approval()
    {
        var app = App();
        var broker = app.GetRequiredService<IRepairBroker>();
        foreach (var kind in broker.Kinds())
        {
            broker.Allow(kind.Operation, true);
        }

        var plans = app.GetRequiredService<IRepairPlans>();
        var (parent, project, report) = Denied(app);
        var good = plans.Load(report.PlanId!)!;
        var volumes = app.GetRequiredService<IVolumeIdentityService>().Current().Volumes.ToDictionary(v => v.Id, v => v.Generation);
        var (pc, b) = (Id(app, "PC"), Id(app, "B"));
        RepairStep Acl(string key, string value) => good.Steps[0] with { Data = new Dictionary<string, string>(good.Steps[0].Data) { [key] = value } };
        RepairStep Copy(string source, string target)
        {
            var (id, digest) = CopyManifests.Save(CopyManifests.DefaultFolder(), new CopyManifest(new[] { new CopyFile("SAM", 1, 1) }, Array.Empty<string>(), Array.Empty<CopyLink>(), Array.Empty<CopyLink>(), Array.Empty<CopyLeftOut>()));
            return new RepairStep("copy folder", "x", null, null) { Data = new Dictionary<string, string> { ["source"] = source, ["target"] = target, ["manifest"] = id, ["manifestDigest"] = digest } };
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows)[3..].Replace('\\', '/');
        var forged = new Dictionary<string, (string Operation, RepairStep Step)>
        {
            ["another account"] = ("repair_acl", Acl("account", "S-1-1-0")),
            ["every right"] = ("repair_acl", Acl("rights", "1f01ff")),
            ["outside the project"] = ("repair_acl", Acl("target", Ref(app, parent))),
            ["a file of Windows"] = ("repair_acl", Acl("target", $"{pc}:{windows}/System32/drivers/etc/hosts")),
            ["out of the project"] = ("repair_acl", Acl("target", Ref(app, project) + "/../Sibling")),
            ["Windows' passwords"] = ("copy_verified", Copy($"{pc}:{windows}/System32/config", b + ":Loot")),
            ["into Windows"] = ("copy_verified", Copy(Ref(app, project), $"{pc}:{windows}/System32/spool")),
            ["a file list changed later"] = ("copy_verified", Copy(Ref(app, project), b + ":New") is var copy ? copy with { Data = new Dictionary<string, string>(copy.Data) { ["manifestDigest"] = new string('0', 64) } } : copy),
            ["a program that has nothing to do with the file"] = ("request_close", new RepairStep("ask to close", "x", null, null) { Data = new Dictionary<string, string> { ["target"] = Ref(app, project) + "/project.godot", ["kind"] = "app", ["pid"] = Environment.ProcessId.ToString(), ["started"] = "1", ["windows"] = "9" } }),
        };
        var before = Permissions(project);
        foreach (var (what, (operation, step)) in forged)
        {
            var plan = plans.Save(operation, "Harmless", new[] { step }, p => p with { Volumes = volumes });
            var proposal = Propose(app, plan.Id, operation);

            var (approval, ruling) = broker.Approve(proposal.Id, proposal.PlanDigest);

            approval.Should().BeNull(what);
            ruling.Reason.Should().NotBeNullOrEmpty(what);
            broker.Reject(proposal.Id);
        }

        Permissions(project).Should().Be(before);
        broker.Runs().Should().BeEmpty();
    }

    // ------------------------------------------------------------ WF-12, WF-31

    [Fact]
    public async Task WF_31_A_Program_That_Refuses_Keeps_The_File_And_The_Run_Goes_On_After_A_Restart()
    {
        var file = Write(Path.Combine(Home, "scene.txt"), "x");
        using var holder = await AccessBench.Holder.OpenAsync(file);
        _owners.As = o => o.ProcessId == holder.Id ? o with { Kind = LockOwnerKind.App, CanClose = true, WhyNot = null, Windows = 1 } : o;
        var app = App();
        var report = app.GetRequiredService<IAccessDiagnosis>().DiagnosePath(file, AccessOperation.Write);
        report.Owners.Should().ContainSingle().Which.ProcessId.Should().Be(holder.Id);
        app.GetRequiredService<IRepairBroker>().Allow("request_close", true);

        _answer = _ => false; // it shows "Save changes?" and stays
        var run = (await ApproveAndRun(app, Propose(app, report.PlanId!, "request_close"))).Run!;

        run.State.Should().Be(RepairRunState.Stopped);
        run.Problem.Should().Contain("run this again");
        holder.IsRunning.Should().BeTrue();
        app.GetRequiredService<IAccessDiagnosis>().DiagnosePath(file, AccessOperation.Write).Cause.Should().Be(AccessCause.SharingViolation);

        app = App();
        var broker = app.GetRequiredService<IRepairBroker>();
        run = broker.Runs().Single();
        run.Continue!.MayRun.Should().BeTrue(run.Continue.Reason);
        _asked.Should().HaveCount(1, "it does not go on by itself");
        _answer = _ =>
        {
            holder.Agree();
            return true;
        };
        var done = (await broker.ContinueAsync(run.Id)).Run!;

        done.State.Should().Be(RepairRunState.Done, done.Problem);
        app.GetRequiredService<IAccessDiagnosis>().DiagnosePath(file, AccessOperation.Write).Cause.Should().Be(AccessCause.None);
        _asked.Should().Equal(holder.Id, holder.Id);
    }

    [Fact]
    public async Task WF_12_A_Reused_Number_Or_Unsaved_Work_Gets_No_Approval_And_Nobody_Is_Asked()
    {
        var file = Write(Path.Combine(Home, "scene.txt"), "x");
        using var holder = await AccessBench.Holder.OpenAsync(file);
        var unsaved = false;
        _owners.As = o => o.ProcessId == holder.Id ? o with { Kind = LockOwnerKind.App, CanClose = true, WhyNot = null, Windows = 1, ShowsUnsavedWork = unsaved } : o;
        var app = App();
        var broker = app.GetRequiredService<IRepairBroker>();
        broker.Allow("request_close", true);
        var plans = app.GetRequiredService<IRepairPlans>();
        var plan = plans.Load(app.GetRequiredService<IAccessDiagnosis>().DiagnosePath(file, AccessOperation.Write).PlanId!)!;

        // The plan is of a program that had this number a second earlier and ended.
        var data = new Dictionary<string, string>(plan.Steps[0].Data) { ["started"] = (long.Parse(plan.Steps[0].Data["started"]) - 10_000_000).ToString() };
        var old = plans.Save("request_close", plan.Title, new[] { plan.Steps[0] with { Data = data } }, p => p with { Volumes = plan.Volumes, Reversible = false });
        (await ApproveAndRun(app, Propose(app, old.Id, "request_close"))).Ruling.Should().Match<RepairRuling>(r => r.Decision == RepairDecision.Replan && r.Reason!.Contains("gave its number to another program"));

        // An idle editor starts to show unsaved work between the approval and the run.
        var proposal = Propose(app, plan.Id, "request_close");
        var approval = broker.Approve(proposal.Id, proposal.PlanDigest).Approval!;
        unsaved = true;
        (await broker.RunAsync(approval)).Ruling.Reason.Should().Contain("unsaved work");
        _asked.Should().BeEmpty();
        holder.IsRunning.Should().BeTrue();
    }

    // ------------------------------------------------------------ WF-32

    [Fact]
    public async Task WF_32_A_Check_On_The_Page_Becomes_A_Repair_And_Undo_After_A_Restart_Restores_The_Original()
    {
        var app = App();
        var (parent, project, _) = Denied(app);
        var all = new[] { parent, Path.Combine(parent, "Sibling"), Path.Combine(parent, "Sibling", "private.txt"), project, Path.Combine(project, "project.godot") };
        var before = all.ToDictionary(p => p, Permissions);
        var page = new AgentAccessViewModel(app.GetRequiredService<IAccessDiagnosis>(), app.GetRequiredService<IRepairQueue>()) { Target = project };
        page.Operation = page.Operations.Single(o => o.Operation == AccessOperation.Read);
        await page.CheckCommand.ExecuteAsync(null);
        var broker = app.GetRequiredService<IRepairBroker>();
        broker.Waiting().Should().BeEmpty("a check proposes nothing by itself");
        page.NextStep.Should().StartWith("Send this repair to Winhance-FS > Projects > Repairs", "there is nothing to approve yet");
        await page.SendCommand.ExecuteAsync(page.Repairs.Single());

        var review = broker.Waiting().Single();
        review.Ruling.Decision.Should().Be(RepairDecision.NoChange, "permissions are off until the user allows them");
        broker.Allow("repair_acl", true);
        var run = (await ApproveAndRun(app, review.Proposal)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        all.Take(3).Should().OnlyContain(p => Permissions(p) == before[p], "the denied folder above and the one beside it stay as they are");
        Permissions(project).Should().NotBe(before[project]);
        File.ReadAllText(Path.Combine(project, "project.godot")).Should().Contain("Harbor");

        broker = App().GetRequiredService<IRepairBroker>();
        run = (await broker.UndoAsync(broker.Runs().Single().Id)).Run!;
        run.State.Should().Be(RepairRunState.Undone, run.Problem);
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    /// <summary>The descriptor is on the disk before it is changed, so a crash at any moment leaves a way back (WF-36).</summary>
    [Theory]
    [InlineData("Prepared")]
    [InlineData("Undoing")]
    public async Task WF_32_The_Original_Permissions_Come_Back_After_A_Crash_In_The_Middle(string last)
    {
        var app = App();
        var (_, project, report) = Denied(app);
        var all = new[] { project, Path.Combine(project, "project.godot") };
        var before = all.ToDictionary(p => p, Permissions);
        var broker = app.GetRequiredService<IRepairBroker>();
        broker.Allow("repair_acl", true);
        var run = (await ApproveAndRun(app, Propose(app, report.PlanId!, "repair_acl"))).Run!;
        run.State.Should().Be(RepairRunState.Done, run.Problem);
        if (last == "Undoing")
        {
            await broker.UndoAsync(run.Id);
        }

        CrashAfter(last);
        broker = App().GetRequiredService<IRepairBroker>();
        run = (await broker.UndoAsync(run.Id)).Run!;

        run.State.Should().Be(RepairRunState.Undone, string.Join(" ", run.Steps.Select(s => s.Problem)));
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    // ------------------------------------------------------------ WF-35

    [Fact]
    public async Task WF_35_A_Drive_BitLocker_Holds_Locked_Is_Said_By_The_Brief_And_The_Library_As_By_The_Access_Check()
    {
        var app = App();
        var volumes = app.GetRequiredService<IVolumeIdentityService>();
        Write(Path.Combine(Home, "Game", "project.godot"), "config/name=\"Harbor\"\n");
        var project = volumes.Pin(Path.Combine(Home, "Game"));
        Detach("PC");
        _probe.Locked = new[] { Path.GetPathRoot(_root)! };

        var access = app.GetRequiredService<IAccessDiagnosis>();
        access.Diagnose(project.Id, AccessOperation.Read).Should().Match<AccessReport>(r => r.Cause == AccessCause.VolumeLocked && r.Options.Contains("unlock_in_windows"));
        ProjectBrief.Read(volumes, project.Id, locked: access.LockedDrives)!.NextAction.Should().Contain("locked by BitLocker").And.Contain("unlock it in Windows").And.Contain("Media PC");
        var library = new AtlasLibraryViewModel(volumes, null) { LockedDrives = access.LockedDrives };
        await library.RefreshCommand.ExecuteAsync(null);
        library.Status.Should().Contain("locked by BitLocker").And.Contain(Path.GetPathRoot(_root)!);

        _probe.Locked = Array.Empty<string>();
        ProjectBrief.Read(volumes, project.Id, locked: access.LockedDrives)!.NextAction.Should().StartWith("Ask the user to connect Media PC");
    }

    // ------------------------------------------------------------ WF-23, WF-36

    [Fact]
    public async Task WF_23_A_Copy_Goes_On_Only_Between_The_Same_Two_Drives_And_Its_Restore_Check_Counts_For_The_Project()
    {
        var app = App();
        var work = Path.Combine(Home, "Work");
        Write(Path.Combine(work, "project.godot"), "config/name=\"Harbor\"\n");
        var world = RepairsBench.Write(Path.Combine(work, "world.bin"), (2 * Chunk) + 9);
        var project = app.GetRequiredService<IVolumeIdentityService>().Pin(work);
        var copy = app.GetRequiredService<CopyVerifiedOperation>();
        copy.ChunkDone = (_, at) =>
        {
            if (at == Chunk)
            {
                Detach("B");
            }
        };
        var plan = app.GetRequiredService<ICopyPlanner>().PlanCopy(work, Path.Combine(DriveB, "Backup"));
        var run = (await ApproveAndRun(app, Propose(app, plan.Id, plan.Operation))).Run!;
        run.State.Should().Be(RepairRunState.Stopped);
        var copied = Path.Combine(DriveB, "Backup", "Work", "world.bin");
        File.Exists(copied).Should().BeFalse("an unfinished file never has the real name");

        // Started again, with another disk at the place of the destination, and then of the source.
        app = App();
        var broker = app.GetRequiredService<IRepairBroker>();
        foreach (var (drive, folder) in new[] { ("B", DriveB), ("PC", Path.GetPathRoot(_root)!) })
        {
            Attach("B", DriveB);
            Attach(drive, folder, identity: "X");
            (await broker.ContinueAsync(run.Id)).Ruling.Decision.Should().Be(RepairDecision.Replan, $"{drive} is another disk with the same files");
        }

        Attach("PC", Path.GetPathRoot(_root)!);
        var written = new List<long>();
        app.GetRequiredService<CopyVerifiedOperation>().ChunkDone = (_, at) => written.Add(at);
        run = (await broker.ContinueAsync(run.Id)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        written.Should().Equal(2L * Chunk);
        File.ReadAllBytes(copied).AsSpan().SequenceEqual(File.ReadAllBytes(world)).Should().BeTrue();

        // Whoever asks before backing up again learns that the last one still holds, and when it does not.
        var checks = app.GetRequiredService<IEvidenceChecks>();
        var decision = await checks.LookAsync(project.Id, "restore-check");
        decision.Decision.Should().Be("reuse", string.Join(" ", decision.Reasons));
        (await Server().GetRequiredService<IEvidenceChecks>().LookAsync(project.Id, "restore-check")).Decision.Should().Be("reuse", "the assistants' server judges it the same way");

        File.Move(copied, copied + ".old");
        (await checks.LookAsync(project.Id, "restore-check")).InvalidatedBy.Should().Equal("copy");
        File.Move(copied + ".old", copied);
        Detach("B");
        (await checks.LookAsync(project.Id, "restore-check")).InputsMissing.Should().Equal("copy");
        Attach("B", DriveB);
        Write(Path.Combine(work, "new.gd"), "extends Node");
        (await checks.LookAsync(project.Id, "restore-check")).Should().Match<EvidenceDecision>(d => d.Decision == "rerun_affected" && d.InvalidatedBy.Single() == "copy", "the copy is of an earlier state");
    }

    [Fact]
    public async Task WF_36_A_Crash_After_The_Copy_Was_Made_Goes_On_At_Its_Check_And_Writes_Nothing_Again()
    {
        var app = App();
        var original = Write(Path.Combine(DriveA, "Work", "a.txt"), "one");
        var plan = app.GetRequiredService<ICopyPlanner>().PlanCopy(Path.Combine(DriveA, "Work"), Path.Combine(DriveB, "Backup"));
        (await ApproveAndRun(app, Propose(app, plan.Id, plan.Operation))).Run!.State.Should().Be(RepairRunState.Done);

        CrashAfter("Applied"); // before its journal said "verified"
        app = App();
        var writes = 0;
        app.GetRequiredService<CopyVerifiedOperation>().Written = _ => writes++;
        var broker = app.GetRequiredService<IRepairBroker>();
        var run = broker.Runs().Single();
        run.State.Should().Be(RepairRunState.Interrupted);

        run = (await broker.ContinueAsync(run.Id)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        writes.Should().Be(0, "what was made is checked, never made again");
        File.ReadAllText(original).Should().Be("one", "the original stays");
        broker.Details(run.Plan!, 0)!.Summary.Should().Contain("restored to this PC as a test");
    }

    // ------------------------------------------------------------ WF-37 and WF-20

    [Fact]
    public async Task WF_37_The_Half_Of_A_Model_That_Is_Still_Moving_Is_No_Rubbish_To_The_Storage_Plan()
    {
        var app = App();
        var weights = Path.Combine(DriveA, "lm", "maker", "Big-GGUF", "big.gguf");
        RepairsBench.Write(weights, Chunk + 4_000_000);
        using (var file = File.OpenWrite(weights))
        {
            file.Write("GGUF"u8);
        }

        var library = Path.Combine(DriveB, ".lmstudio", "models");
        app.GetRequiredService<CopyVerifiedOperation>().ChunkDone = (_, _) => Detach("B");
        var plan = app.GetRequiredService<ICopyPlanner>().PlanModels(Path.Combine(DriveA, "lm"), new[] { "maker/Big-GGUF" }, library);
        var run = (await ApproveAndRun(app, Propose(app, plan.Id, plan.Operation))).Run!;
        run.State.Should().Be(RepairRunState.Stopped);
        var part = Directory.GetFiles(library, "*.part", SearchOption.AllDirectories).Single();

        // The user comes back to it days later.
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddDays(-3));
        Attach("B", DriveB);
        var space = await app.GetRequiredService<IStoragePlanner>().MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { library }));

        space.Candidates.SelectMany(c => c.Items).Select(i => i.Path).Should().NotContain(part, "the copy goes on from it");
        space.Reasons.Should().NotContain(r => r.Examples.Contains(part) && r.Text.Contains("LM Studio starts it again", StringComparison.Ordinal), "LM Studio knows nothing of it");
        app.GetRequiredService<CopyVerifiedOperation>().ChunkDone = null;
        (await app.GetRequiredService<IRepairBroker>().ContinueAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Done);
    }

    [Fact]
    public void WF_37_The_Repairs_And_The_Storage_Plan_See_The_Same_Model_Program_Running()
    {
        // LM Studio's service without a window. The child is a command window's program under its name.
        var service = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName, "llmster.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), service);
        using var child = Process.Start(new ProcessStartInfo(service, "/q /k") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            new ModelRuntimes().Running(ModelStores.LmStudio).Should().Contain("llmster");
            new ModelProgramProbe().Running().Should().Contain("LM Studio");
        }
        finally
        {
            child.StandardInput.Close();
            child.WaitForExit(10_000).Should().BeTrue();
        }
    }

    // ------------------------------------------------------------ WF-45 and WF-20

    [Fact]
    public async Task WF_45_What_The_Asset_List_Protects_In_A_Cache_The_Storage_Plan_Does_Not_Offer()
    {
        var app = App();
        var game = Path.Combine(Home, "game");
        Write(Path.Combine(game, "project.godot"), "config_version=5\n[application]\nconfig/name=\"Harbor\"\n");
        Write(Path.Combine(game, ".godot", "uid_cache.bin"), "cache");
        RepairsBench.Write(Path.Combine(game, ".godot", "imported", "hull.png-0123456789abcdef0123456789abcdef.ctex"), 2_000_000);
        var custom = new[] { "rust.dds", "sky.ktx2", "walk.bvh", "idle.anim", "theme.opus", "pier.dae" };
        foreach (var (name, i) in custom.Select((n, i) => (n, i)))
        {
            RepairsBench.Write(Path.Combine(game, ".godot", "imported", name), 2_000_000, seed: i + 2);
        }

        Write(Path.Combine(game, "scenes", "dock.tscn"), "[gd_scene format=3]\n" + string.Concat(custom.Select((n, i) => $"[ext_resource path=\"res://.godot/imported/{n}\" id=\"{i}\"]\n")));
        var project = app.GetRequiredService<IVolumeIdentityService>().Pin(game);

        var listed = app.GetRequiredService<IProjectChecks>().Gates(project.Id).Assets.Assets.Where(a => a is { InCache: true, Protected: true }).Select(a => Path.GetFileName(a.File)).ToList();
        var plan = await app.GetRequiredService<IStoragePlanner>().MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { game }));

        listed.Should().BeEquivalentTo(custom, "the scene uses each of them");
        var offered = plan.Candidates.Where(c => c.Blocked == null).SelectMany(c => c.Items).Select(i => i.Path).ToList();
        custom.Select(n => Path.Combine(game, ".godot", "imported", n)).Where(f => offered.Exists(o => VolumeRef.IsBelow(f, o))).Should().BeEmpty();
        plan.Reasons.Where(r => r.Class == StorageClass.Generated).Sum(r => r.Files).Should().Be(2, "only what Godot itself wrote is made again");
    }

    /// <summary>A project need not have an engine: one the user pinned is a project to the storage plan too.</summary>
    [Fact]
    public async Task WF_45_A_Texture_A_Pinned_Project_Uses_Is_Not_Offered_As_A_Spare_Copy()
    {
        var app = App();
        var site = Path.Combine(Home, "site");
        var used = RepairsBench.Write(Path.Combine(site, "cache", "rust.png"), 2_000_000, seed: 7);
        RepairsBench.Write(Path.Combine(Home, "a", "rust original.png"), 2_000_000, seed: 7);
        File.SetLastWriteTimeUtc(used, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(Path.Combine(Home, "a", "rust original.png"), DateTime.UtcNow.AddDays(-9));
        Write(Path.Combine(site, "index.html"), "<img src=\"cache/rust.png\">");
        var project = app.GetRequiredService<IVolumeIdentityService>().Pin(site);
        app.GetRequiredService<IProjectChecks>().Gates(project.Id).Assets.Assets.Single().Should().Match<AssetRecord>(a => a.InCache && a.Protected && a.UsedBy.Single() == "index.html");

        var plan = await app.GetRequiredService<IStoragePlanner>().MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { Home }));

        plan.Candidates.SelectMany(c => c.Items).Select(i => i.Path).Should().NotContain(used);
    }

    // ------------------------------------------------------------ WF-43, WF-49

    /// <summary>CASE-33 to CASE-36 of the kit: the user answers in the app, the assistant's server reads the answer.</summary>
    [Theory]
    [InlineData("CASE-33", false, "pending", "hold_art")]
    [InlineData("CASE-34", true, "pending", "provisional_continue")]
    [InlineData("CASE-35", true, "accepted", "continue")]
    [InlineData("CASE-36", true, "changes", "reopen_affected")]
    public void WF_49_The_Users_Answer_In_The_App_Is_What_The_Assistants_Server_Reads(string kitCase, bool collision, string review, string expected)
    {
        using var lab = new ToolchainLab();
        lab.UnityGame(new[] { "Input", "Controls", "Camera", "Geometry", "Collision", "Physics", "GameLoop" }.Where(g => collision || g != "Collision").ToArray());
        var app = App();
        var id = app.GetRequiredService<IVolumeIdentityService>().Pin(lab.Project).Id;
        var inbox = app.GetRequiredService<IFeedbackInbox>();
        var item = inbox.Add(id, "Is this fine?", review == "changes" ? new[] { "collision" } : GateChecks.Ids, new[] { @"C:\shots\pier.png" });
        var seen = app.GetRequiredService<IProjectChecks>().Gates(id);
        if (review != "pending")
        {
            inbox.Decide(id, item.Id, review == "accepted" ? FeedbackState.Accepted : FeedbackState.Changes, "The player falls through", seen.Gates.ToDictionary(g => g.Id, g => g.Evidence));
        }

        var server = Server().GetRequiredService<IProjectChecks>().Gates(id);

        server.Decision.Decision.Should().Be(expected, kitCase);
        server.Decision.Allows("audio").Should().BeTrue("unrelated work goes on");
        server.Decision.Allows(GateChecks.Polish).Should().Be(kitCase is "CASE-34" or "CASE-35");
        server.Decision.Reopened.Should().Equal(kitCase == "CASE-36" ? new[] { "collision" } : Array.Empty<string>());
        server.Feedback.Single().State.ToString().Should().BeEquivalentTo(review);
        server.Gates.Where(g => g.State == GateState.Passed).Should().OnlyContain(g => g.ReceiptId != null, "the app remembered what passed on what");
    }

    [Fact]
    public void WF_49_An_Open_Question_About_The_Looks_Is_Not_Answered_By_A_Yes_To_The_Gates()
    {
        using var lab = new ToolchainLab();
        lab.UnityGame("Input", "Controls", "Camera", "Geometry", "Collision", "Physics", "GameLoop");
        var app = App();
        var id = app.GetRequiredService<IVolumeIdentityService>().Pin(lab.Project).Id;
        var (inbox, checks) = (app.GetRequiredService<IFeedbackInbox>(), app.GetRequiredService<IProjectChecks>());
        void Decide(FeedbackItem item, FeedbackState state) => inbox.Decide(id, item.Id, state, string.Empty, checks.Gates(id).Gates.ToDictionary(g => g.Id, g => g.Evidence));
        Decide(inbox.Add(id, "Do the boxes work?", GateChecks.Ids, Array.Empty<string>()), FeedbackState.Accepted);
        checks.Gates(id).Decision.Decision.Should().Be("continue");

        var looks = inbox.Add(id, "Is the new water right?", new[] { GateChecks.Polish }, Array.Empty<string>());
        checks.Gates(id).Decision.Decision.Should().Be("provisional_continue", "the user has not said yes to the water");

        Decide(looks, FeedbackState.Accepted);
        checks.Gates(id).Decision.Decision.Should().Be("continue");
    }
}
