using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.WPF.Features.Common.Services;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Access;

/// <summary>
/// Asking programs to close (WF-31) and repairing permissions (WF-32). The programs are children the tests start, without a
/// window; the services are made up; the permissions are those of temporary folders.
/// </summary>
public sealed class AccessRepairTests : AccessBench
{
    private readonly FakeCloser _closer = new();

    private RequestCloseOperation Close => new(Volumes, Owners, _closer, TimeSpan.FromMilliseconds(400));

    private RepairAclOperation Permission => new(Volumes);

    [Fact]
    public async Task A_Program_That_Will_Not_Close_Keeps_The_File_And_The_Step_Can_Be_Run_Again()
    {
        var file = NewFile();
        using var holder = await Holder.OpenAsync(file);
        Owners.As = o => o.ProcessId == holder.Id ? o with { CanClose = true, WhyNot = null } : o; // it has no window, so Windows says no

        var report = Service.Diagnose(Ref(file), AccessOperation.Write);
        report.Owners.Should().ContainSingle().Which.Program.Should().Be("powershell.exe");
        report.Options.Should().Contain("request_close");
        var plan = Plans.Load(report.PlanId!)!;
        plan.Operation.Should().Be("request_close");
        plan.Reversible.Should().BeFalse();
        plan.Volumes.Should().Equal(new Dictionary<string, int> { [Volume.Id] = Volume.Generation });
        Service.Diagnose(Ref(file), AccessOperation.Write).PlanId.Should().Be(plan.Id, "the same problem has the same plan");
        var step = plan.Steps.Single();
        Close.Check(plan, step).Should().BeNull();

        // Asked, and it says no.
        var refused = await Close.RunAsync(plan, step, default);
        refused.Ok.Should().BeFalse();
        refused.Problem.Should().Contain("still open").And.Contain("run this again");
        _closer.Asked.Should().Equal(holder.Id);
        holder.IsRunning.Should().BeTrue("nothing is forced");
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.SharingViolation);

        // The same step again: now its user agrees.
        Plans.Load(plan.Id).Should().NotBeNull();
        Close.Check(plan, step).Should().BeNull();
        _closer.Answer = _ => holder.Agree();
        var patient = new RequestCloseOperation(Volumes, Owners, _closer, TimeSpan.FromSeconds(30));
        (await patient.RunAsync(plan, step, default)).Ok.Should().BeTrue();
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.None);

        // And once more: the file is free, so nobody is asked.
        (await Close.RunAsync(plan, step, default)).Ok.Should().BeTrue();
        _closer.Asked.Should().HaveCount(2);
        (await Close.UndoAsync(plan, step, RepairStepResult.Done, default)).Ok.Should().BeFalse("a closed program is not started again");
    }

    [Fact]
    public async Task A_Reused_Process_Number_Fails_Revalidation()
    {
        var file = NewFile();
        using var holder = await Holder.OpenAsync(file);
        Owners.As = o => o with { CanClose = true, WhyNot = null };
        var plan = Plans.Load(Service.Diagnose(Ref(file), AccessOperation.Write).PlanId!)!;
        Owners.StartOf(holder.Id).Should().Be(plan.Steps[0].Data["started"].Length > 0 ? long.Parse(plan.Steps[0].Data["started"]) : 0);

        // The plan was made for a program that started a moment earlier and had the same number.
        var data = new Dictionary<string, string>(plan.Steps[0].Data) { ["started"] = (long.Parse(plan.Steps[0].Data["started"]) - 10_000_000).ToString() };
        var step = plan.Steps[0] with { Data = data };

        Close.Check(plan, step).Should().Contain("gave its number to another program");
        (await Close.RunAsync(plan, step, default)).Ok.Should().BeFalse();
        _closer.Asked.Should().BeEmpty();
        holder.IsRunning.Should().BeTrue();
        new WindowsProgramCloser().AskToClose(holder.Id).Should().BeFalse("it has no window to ask");
        holder.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_Program_With_Unsaved_Work_Is_Not_Even_Asked()
    {
        var editor = new LockOwner(Environment.ProcessId, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true, SameUser = true, SameSession = true };
        Owners.Says = () => new[] { editor };
        Probe.TrySays = WindowsError.SharingViolation;
        var plan = Plans.Load(Service.Diagnose(Ref(NewFile()), AccessOperation.Write).PlanId!)!;
        Close.Check(plan, plan.Steps[0]).Should().BeNull();

        editor = editor with { ShowsUnsavedWork = true };
        Service.Diagnose(Ref(NewFile()), AccessOperation.Write).NextStep.Should().Contain("Save it there");
        Close.Check(plan, plan.Steps[0]).Should().Contain("unsaved work");
        (await Close.RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeFalse();
        _closer.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData("*notes.txt - Notepad", true)]
    [InlineData("● scene.gd - Game - Visual Studio Code", true)]
    [InlineData("Scene.unity - Game - Unity 2022.3* <DX11>", true)]
    [InlineData("poster.psd @ 100% (RGB/8) *", true)]
    [InlineData("notes.txt - Notepad", false)]
    [InlineData("5*3 - Calculator", false)]
    [InlineData("", false)]
    public void Unsaved_Work_Is_Seen_In_The_Title(string title, bool unsaved) => LockOwners.ShowsUnsaved(title).Should().Be(unsaved);

    [Fact]
    public async Task A_Service_Has_Its_Own_Plan_And_May_Refuse()
    {
        var app = new LockOwner(11, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true };
        var service = new LockOwner(12, 6, "Search") { Kind = LockOwnerKind.Service, Service = "FakeSearch", CanRestart = true };
        Owners.Says = () => new[] { app, service };
        Probe.TrySays = WindowsError.SharingViolation;
        var report = Service.Diagnose(Ref(NewFile()), AccessOperation.Write);
        report.PlanId.Should().NotBe(report.ServicePlanId);
        Plans.Load(report.PlanId!)!.Steps.Should().ContainSingle().Which.Verb.Should().Be("ask to close");
        var plan = Plans.Load(report.ServicePlanId!)!;
        plan.Steps.Should().ContainSingle().Which.Verb.Should().Be("restart service");

        _closer.ServiceSays = "The service refused to stop. It was left running.";
        (await Close.RunAsync(plan, plan.Steps[0], default)).Problem.Should().Be(_closer.ServiceSays);
        _closer.ServiceSays = null;
        _closer.Answer = _ => Owners.Says = () => new[] { app };
        (await Close.RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeTrue();
        _closer.Restarted.Should().Equal("FakeSearch", "FakeSearch");
        _closer.Asked.Should().BeEmpty("a service plan never closes a program");
    }

    [Fact]
    public void A_Window_That_Says_No_To_Closing_Stays()
    {
        var asked = 0;
        using var window = new MessageWindow("Winhance access test", (int message, IntPtr _, IntPtr _, out IntPtr result) =>
        {
            result = IntPtr.Zero;
            if (message != 0x0010)
            {
                return false;
            }

            asked++;
            return true; // "Save changes?" Cancel
        });

        WindowsProgramCloser.Ask(window.Handle).Should().BeTrue();
        asked.Should().Be(0, "it is asked, not waited for");
        while (PeekMessage(out var message, window.Handle, 0, 0, 1))
        {
            DispatchMessage(ref message);
        }

        asked.Should().Be(1);
        IsWindow(window.Handle).Should().BeTrue();
    }

    [Fact]
    public async Task A_Program_Holding_A_File_Deep_In_A_Big_Folder_Is_Found_And_Found_Again_Before_It_Is_Asked()
    {
        for (var i = 0; i < 520; i++)
        {
            NewFile($@"Game\{i}.txt");
        }

        var game = Path.Combine(Work, "Game");
        var file = NewFile(@"Game\Assets\scene.txt");
        using var holder = await Holder.OpenAsync(file);
        Owners.As = o => o.ProcessId == holder.Id ? o with { CanClose = true, WhyNot = null } : o;

        var report = Service.Diagnose(Ref(game), AccessOperation.Rename);
        report.Cause.Should().Be(AccessCause.SharingViolation, "Windows does not rename the folder while the file is open");
        report.Owners.Should().ContainSingle(o => o.ProcessId == holder.Id).Which.Files.Should().BeSubsetOf(new[] { file }, "on a busy PC there may be no time to find out which file it is");
        var plan = Plans.Load(report.PlanId!)!;
        Close.Check(plan, plan.Steps[0]).Should().BeNull();
        (await Close.RunAsync(plan, plan.Steps[0], default)).Problem.Should().Contain("still open");
        _closer.Asked.Should().Equal(holder.Id);

        _closer.Answer = _ => holder.Agree();
        var patient = new RequestCloseOperation(Volumes, Owners, _closer, TimeSpan.FromSeconds(30));
        (await patient.RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeTrue();
        Service.Diagnose(Ref(game), AccessOperation.Rename).Should().Match<AccessReport>(r => r.Cause == AccessCause.None && r.IsCertain);
    }

    [Fact]
    public async Task The_Plan_Says_That_All_Windows_Of_The_Program_Are_Asked_To_Close_And_Never_More_Than_It_Showed()
    {
        var editor = new LockOwner(11, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true, Windows = 3 };
        Owners.Says = () => new[] { editor };
        Probe.TrySays = WindowsError.SharingViolation;

        var report = Service.Diagnose(Ref(NewFile()), AccessOperation.Write);
        var plan = Plans.Load(report.PlanId!)!;

        plan.Title.Should().Be("Ask Editor (all 3 windows) to close, to free scene.txt").And.Be(report.PlanTitle);
        plan.Steps.Single().Target.Should().Be("Editor (process 11, all 3 windows)");
        plan.Notes.Should().Contain(n => n.StartsWith("All windows of the program are asked to close"));
        new AccessOwnerRow(editor).CanDo.Should().Contain("all its 3 windows");
        Close.Check(plan, plan.Steps[0]).Should().BeNull();

        editor = editor with { Windows = 4 };
        Close.Check(plan, plan.Steps[0]).Should().Contain("4 windows open now");
        (await Close.RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeFalse();
        _closer.Asked.Should().BeEmpty("the user approved three windows");
        Service.Diagnose(Ref(NewFile()), AccessOperation.Write).PlanTitle.Should().Contain("all 4 windows");
    }

    [Fact]
    public async Task A_Plan_For_Another_Attachment_Of_The_Drive_Does_Not_Run()
    {
        var file = NewFile();
        Owners.Says = () => new[] { new LockOwner(11, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true } };
        Probe.TrySays = WindowsError.SharingViolation;
        var plan = Plans.Load(Service.Diagnose(Ref(file), AccessOperation.Write).PlanId!)!;
        Drives.Set();
        Close.Check(plan, plan.Steps[0]).Should().Contain("not connected");
        Drives.Set(Media(Path.GetPathRoot(Root)!));
        Close.Check(plan, plan.Steps[0]).Should().Contain("attached again");
        (await Close.RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeFalse();
        _closer.Asked.Should().BeEmpty();
    }

    [Fact]
    public void Repairs_Are_Only_In_The_App_And_Off_Until_The_User_Turns_Them_On()
    {
        List<IRepairOperation> Operations(bool inApp)
        {
            var services = new ServiceCollection().AddSingleton<IVolumeIdentityService>(Volumes);
            new AccessModule().Register(services, inApp);
            new AccessRepairsModule().Register(services, inApp);
            using var provider = services.BuildServiceProvider();
            return provider.GetServices<IRepairOperation>().ToList();
        }

        Operations(inApp: false).Should().BeEmpty("the MCP server has no way to run one");
        Operations(inApp: true).Select(o => o.Name).Should().Equal("request_close", "repair_acl");
        Operations(inApp: true).Should().OnlyContain(o => !o.OnByDefault && o.Title.Length > 0);
    }

    // --- Permissions ---

    /// <summary>A pinned project in a folder that refuses the account to read, beside another folder.</summary>
    private (string Parent, string Project, string Sibling, RepairPlan Plan) DeniedProject()
    {
        var parent = Path.Combine(Work, "Parent");
        var project = Path.Combine(parent, "Game");
        var sibling = Path.Combine(parent, "Sibling");
        NewFile(@"Parent\Game\readme.txt");
        NewFile(@"Parent\Game\.git\config", "[remote \"origin\"]\n\turl = https://example.com/game.git\n");
        NewFile(@"Parent\Game\Assets\scene.txt");
        NewFile(@"Parent\Sibling\private.txt");
        var pinned = Volumes.Pin(project);
        Rule(parent, Me, FileSystemRights.ReadData, AccessControlType.Deny);
        CanRead(Path.Combine(project, "readme.txt")).Should().BeFalse();
        Volumes.Locate(pinned.Id)!.State.Should().Be(ProjectState.Changed, "what it is recognised by cannot be read");

        var report = Service.Diagnose(pinned.Id, AccessOperation.Read);
        report.Cause.Should().Be(AccessCause.AclDenied);
        report.RequiredRights.Should().Equal("list the folder");
        report.Options.Should().StartWith("repair_acl");
        report.PlanOperation.Should().Be("repair_acl");
        return (parent, project, sibling, Plans.Load(report.PlanId!)!);
    }

    [Fact]
    public async Task A_Repair_Changes_Only_Its_Folder_And_Undo_Puts_The_Original_Permissions_Back()
    {
        var (parent, project, sibling, plan) = DeniedProject();
        var step = plan.Steps.Single();
        step.Before.Should().NotContain("list the folder");
        step.After.Should().Contain("list the folder");
        var outside = new[] { parent, sibling, Path.Combine(sibling, "private.txt") };
        var inside = new[] { project, Path.Combine(project, "readme.txt"), Path.Combine(project, "Assets"), Path.Combine(project, "Assets", "scene.txt") };
        var before = outside.Concat(inside).ToDictionary(p => p, Permissions);
        Permission.Check(plan, step).Should().BeNull();

        var done = await Permission.RunAsync(plan, step, default);

        done.Problem.Should().BeNull();
        done.Ok.Should().BeTrue();
        done.Undo["before"].Should().Be(before[project], "the original is kept word for word");
        done.Undo["leftAlone"].Should().Be("0");
        CanRead(Path.Combine(project, "Assets", "scene.txt")).Should().BeTrue();
        outside.Should().OnlyContain(p => Permissions(p) == before[p], "the denied folder above and the one beside it stay as they are");
        CanRead(Path.Combine(sibling, "private.txt")).Should().BeFalse();
        Permission.Check(plan, step).Should().Contain("changed since", "a plan is good for one change");

        // A file made meanwhile loses the right again too.
        File.WriteAllText(Path.Combine(project, "Assets", "new.txt"), "x");
        (await Permission.UndoAsync(plan, step, done, default)).Problem.Should().BeNull();
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
        Permissions(Path.Combine(project, "Assets", "new.txt")).Should().Be(before[Path.Combine(project, "Assets", "scene.txt")]);
    }

    [Fact]
    public async Task Undo_Works_After_The_Drive_Was_Unplugged_And_Plugged_In_Again()
    {
        var (parent, project, _, plan) = DeniedProject();
        var step = plan.Steps.Single();
        var before = new[] { parent, project, Path.Combine(project, "Assets", "scene.txt") }.ToDictionary(p => p, Permissions);
        var done = await Permission.RunAsync(plan, step, default);
        done.Problem.Should().BeNull();
        var repaired = Permissions(project);

        Drives.Set();
        (await Permission.UndoAsync(plan, step, done, default)).Problem.Should().Contain("not connected");
        Drives.Set(Other(Path.GetPathRoot(Root)!));
        (await Permission.UndoAsync(plan, step, done, default)).Problem.Should().Contain("not connected", "another drive has its letter");
        Permissions(project).Should().Be(repaired);

        Drives.Set(Media(Path.GetPathRoot(Root)!));
        Volume.Generation.Should().BeGreaterThan(plan.Volumes[Volume.Id]);
        Permission.Check(plan, step).Should().Contain("attached again", "a plan only runs on the attachment it was made for");
        (await Permission.UndoAsync(plan, step, done, default)).Problem.Should().BeNull();
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    [Fact]
    public async Task Undo_Refuses_While_The_Drive_Cannot_Be_Told_From_Its_Copy()
    {
        var (_, project, _, plan) = DeniedProject();
        var done = await Permission.RunAsync(plan, plan.Steps[0], default);
        var repaired = Permissions(project);

        var root = Path.GetPathRoot(Root)!;
        Drives.Set(Media(root), Media(@"Q:\") with { VolumeName = @"\\?\Volume{copy}\" });

        (await Permission.UndoAsync(plan, plan.Steps[0], done, default)).Problem.Should().Contain("same identity");
        Permissions(project).Should().Be(repaired);
    }

    [Fact]
    public async Task Only_The_Refused_Rights_Are_Taken_Out_Of_The_Accounts_Own_Refusal()
    {
        NewFile(@"Game\scene.txt");
        var project = Path.Combine(Work, "Game");
        Volumes.Pin(project);
        Rule(project, Me, FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.ExecuteFile, AccessControlType.Deny);
        var before = Permissions(project);

        // Saving a new file: the folder it goes into is what is repaired.
        var report = Service.Diagnose(Ref(Path.Combine(project, "new.txt")), AccessOperation.Write);
        report.Cause.Should().Be(AccessCause.AclDenied);
        var plan = Plans.Load(report.PlanId!)!;
        var done = await Permission.RunAsync(plan, plan.Steps[0], default);

        done.Problem.Should().BeNull();
        File.WriteAllText(Path.Combine(project, "new.txt"), "x");
        var rules = new DirectoryInfo(project).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        rules.Should().HaveCount(2).And.OnlyContain(r => r.IdentityReference == Me);
        rules.Single(r => r.AccessControlType == AccessControlType.Deny).FileSystemRights.Should().Be(FileSystemRights.ExecuteFile, "what the plan is not about stays refused");
        ((uint)rules.Single(r => r.AccessControlType == AccessControlType.Allow).FileSystemRights).Should().Be(AccessRights.WriteFile);
        (await Permission.UndoAsync(plan, plan.Steps[0], done, default)).Ok.Should().BeTrue();
        Permissions(project).Should().Be(before);
    }

    [Fact]
    public void A_Folder_That_Cannot_Be_Listed_Counts_As_Left_Alone()
    {
        var file = NewFile(@"Game\scene.txt");
        var project = Path.Combine(Work, "Game");
        Volumes.Pin(project);
        Rule(project, Me, FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.AppendData, AccessControlType.Deny);
        var before = new[] { project, file }.ToDictionary(p => p, Permissions);
        var change = AclPlanner.Plan(Volumes, project, AccessOperation.Write).Change!;

        var (left, problem) = WithoutBackupRights(() => AclTree.Replace(project, true, change.Before, change.After, default));

        problem.Should().BeNull();
        left.Should().Be(1, "what is in it could not be changed, and that is said");
        Permissions(project).Should().NotBe(before[project]);
        Permissions(file).Should().Be(before[file]);
        WithoutBackupRights(() => AclTree.Replace(project, true, change.After, change.Before, default, folderLast: true)).Problem.Should().BeNull();
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    [Fact]
    public async Task The_Right_To_Rename_A_Folder_Does_Not_Reach_Into_It()
    {
        var file = NewFile(@"Game\scene.txt");
        var project = Path.Combine(Work, "Game");
        Volumes.Pin(project);
        Rule(Work, Me, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny, inside: false);
        Rule(project, Me, FileSystemRights.Delete, AccessControlType.Deny);
        var before = new[] { Work, project, file }.ToDictionary(p => p, Permissions);
        var report = Service.Diagnose(Ref(project), AccessOperation.Rename);
        report.Cause.Should().Be(AccessCause.AclDenied);
        var plan = Plans.Load(report.PlanId!)!;

        var done = await Permission.RunAsync(plan, plan.Steps[0], default);

        done.Problem.Should().BeNull();
        Service.Diagnose(Ref(project), AccessOperation.Rename).Cause.Should().Be(AccessCause.None);
        Permissions(file).Should().Be(before[file], "the files in it are still refused");
        Permissions(Work).Should().Be(before[Work]);
        (await Permission.UndoAsync(plan, plan.Steps[0], done, default)).Problem.Should().BeNull();
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    [Fact]
    public async Task What_Has_Permissions_Or_Names_Of_Its_Own_Is_Left_Alone()
    {
        var (_, project, sibling, plan) = DeniedProject();
        var own = Path.Combine(project, "Private");
        var target = Path.Combine(sibling, "private.txt");
        CreateHardLink(Path.Combine(project, "linked.txt"), target, IntPtr.Zero).Should().BeTrue();
        Junction(Path.Combine(project, "junction"), sibling);
        NewFile(@"Parent\Game\Private\key.txt");
        var folder = new DirectoryInfo(own);
        var security = folder.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        folder.SetAccessControl(security);
        var untouched = new[] { own, Path.Combine(own, "key.txt"), sibling, target }.ToDictionary(p => p, Permissions);

        var done = await Permission.RunAsync(plan, plan.Steps[0], default);

        done.Problem.Should().BeNull();
        done.Undo["leftAlone"].Should().Be("3", "the protected folder, the file with a second name and the junction");
        untouched.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
        CanRead(Path.Combine(project, "readme.txt")).Should().BeTrue();
        (await Permission.UndoAsync(plan, plan.Steps[0], done, default)).Ok.Should().BeTrue();
        untouched.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
    }

    [Fact]
    public async Task A_Plan_For_More_Than_The_Account_Or_Outside_The_Project_Is_Refused()
    {
        var (parent, project, sibling, plan) = DeniedProject();
        var before = new[] { parent, project, sibling }.ToDictionary(p => p, Permissions);
        RepairStep With(string key, string value) => plan.Steps[0] with { Data = new Dictionary<string, string>(plan.Steps[0].Data) { [key] = value } };
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var bad = new[]
        {
            With("account", "S-1-1-0"), // Everyone
            With("account", "S-1-5-32-545"), // Users
            With("rights", "1f01ff"), // full control
            With("operation", "write"), // the rights of another operation
            With("operation", "7"),
            With("target", Ref(parent)),
            With("target", Ref(sibling)),
            With("target", Ref(windows)),
            With("target", Volume.Id + ":../x"),
            With("target", "vol-other:x"),
            With("before", before[project].Replace("D:", "D:P")),
            plan.Steps[0] with { Data = new Dictionary<string, string>() },
        };

        foreach (var step in bad)
        {
            Permission.Check(plan, step).Should().NotBeNullOrEmpty();
            (await Permission.RunAsync(plan, step, default)).Ok.Should().BeFalse();
        }

        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);
        Permission.Check(plan, plan.Steps[0]).Should().BeNull("the plan itself is still good");
    }

    [Fact]
    public void System_Folders_Other_Owners_And_Rules_For_Everyone_Are_Not_Repaired()
    {
        // Pinned, so that the rules themselves decide. Pinning only reads.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Path.GetPathRoot(windows) == Volume.Root)
        {
            Volumes.Pin(windows);
            AclPlanner.Plan(Volumes, Path.Combine(windows, "System32"), AccessOperation.Write).Problem.Should().Contain("part of Windows");
            var shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
            Volumes.Pin(shared);
            AclPlanner.Plan(Volumes, shared, AccessOperation.Write).Problem.Should().Contain("another account");
        }

        NewFile(@"Game\scene.txt");
        var project = Path.Combine(Work, "Game");
        var pinned = Volumes.Pin(project);
        Rule(project, new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadData, AccessControlType.Deny);
        var before = Permissions(project);
        var report = Service.Diagnose(pinned.Id, AccessOperation.Read);
        report.Cause.Should().Be(AccessCause.AclDenied);
        report.PlanId.Should().BeNull();
        report.Notes.Should().Contain(n => n.Contains("group of accounts"));
        report.Options.Should().NotContain("repair_acl");
        Permissions(project).Should().Be(before);
    }

    [Fact]
    public async Task Undo_Refuses_When_The_Permissions_Changed_And_A_Stopped_Repair_Puts_Everything_Back()
    {
        var (_, project, _, plan) = DeniedProject();
        var paths = new[] { project, Path.Combine(project, "readme.txt"), Path.Combine(project, "Assets"), Path.Combine(project, "Assets", "scene.txt") };
        var before = paths.ToDictionary(p => p, Permissions);
        var change = AclPlanner.Plan(Volumes, project, AccessOperation.Read).Change!;
        FluentActions.Invoking(() => AclTree.Replace(project, true, change.Before, change.After, new CancellationToken(true))).Should().Throw<OperationCanceledException>();
        before.Should().OnlyContain(p => Permissions(p.Key) == p.Value);

        var done = await Permission.RunAsync(plan, plan.Steps[0], default);
        var forged = done with { Undo = new Dictionary<string, string>(done.Undo) { ["before"] = done.Undo["before"] + "(A;OICI;FA;;;WD)" } };
        (await Permission.UndoAsync(plan, plan.Steps[0], forged, default)).Problem.Should().Contain("do not belong to this change");

        Rule(project, Me, FileSystemRights.Delete, AccessControlType.Allow);
        var changed = Permissions(project);
        (await Permission.UndoAsync(plan, plan.Steps[0], done, default)).Problem.Should().Contain("changed since");
        Permissions(project).Should().Be(changed);
    }

    private static void Junction(string link, string target)
    {
        using var make = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        make.WaitForExit();
        Directory.Exists(link).Should().BeTrue();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr security);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out System.Windows.Interop.MSG message, IntPtr window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref System.Windows.Interop.MSG message);

    private sealed class FakeCloser : IProgramCloser
    {
        public List<int> Asked { get; } = new();

        public List<string> Restarted { get; } = new();

        public Action<int> Answer { get; set; } = _ => { };

        public string? ServiceSays { get; set; }

        public bool AskToClose(int processId)
        {
            Asked.Add(processId);
            Answer(processId);
            return true;
        }

        public Task<string?> RestartServiceAsync(string service, CancellationToken cancellationToken)
        {
            Restarted.Add(service);
            Answer(0);
            return Task.FromResult(ServiceSays);
        }
    }
}
