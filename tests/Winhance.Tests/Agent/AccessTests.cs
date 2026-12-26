using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Access;

/// <summary>Why a file operation fails and who holds the file (agent contract WF-11, WF-12, WF-35), and the page that shows it.</summary>
public sealed class AccessDiagnosisTests : AccessBench
{
    private static string Everything(AccessReport report) => JsonSerializer.Serialize(report, AgentFiles.Results);

    [Theory]
    [InlineData(AccessOperation.Read)]
    [InlineData(AccessOperation.Write)]
    [InlineData(AccessOperation.Rename)]
    [InlineData(AccessOperation.Move)]
    public void A_Sharing_Violation_Suggests_Looking_At_The_Owner_And_Never_Taking_Ownership(AccessOperation operation)
    {
        var file = NewFile();
        using var open = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var report = Service.Diagnose(Ref(file), operation);

        report.Cause.Should().Be(AccessCause.SharingViolation);
        report.Options.Should().StartWith("inspect_lock_owner").And.NotContain("repair_acl");
        report.RequiredRights.Should().BeEmpty("a lock says nothing about permissions");
        report.Owners.Should().ContainSingle().Which.Should().Match<LockOwner>(o => o.ProcessId == Environment.ProcessId && !o.CanClose && o.SameSession && o.SameUser == true);
        report.Owners[0].StartedUtc.Should().BeCloseTo(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.FromMilliseconds(1));
        Everything(report).ToLowerInvariant().Should().NotContain("ownership").And.NotContain("take own");
        report.PlanId.Should().BeNull("the test's own process is not asked to close");
    }

    [Fact]
    public void A_File_Shared_With_Some_Programs_Only_Is_In_Use()
    {
        var file = NewFile();
        Service.Diagnose(Ref(file), AccessOperation.Read).Cause.Should().Be(AccessCause.None);
        using var open = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Service.Diagnose(Ref(file), AccessOperation.Read).Cause.Should().Be(AccessCause.SharingViolation, "most programs do not let others write while they read");
    }

    [Theory]
    [InlineData(19, AccessCause.ReadOnly, "use_another_drive")]
    [InlineData(112, AccessCause.LowSpace, "free_space")]
    [InlineData(1295, AccessCause.Quota, "free_space")]
    [InlineData(6002, AccessCause.EncryptedFile, "open_as_owner")]
    [InlineData(1260, AccessCause.PolicyBlock, "check_windows_security")]
    [InlineData(225, AccessCause.PolicyBlock, "check_windows_security")]
    [InlineData(362, AccessCause.CloudPlaceholder, "download_first")]
    [InlineData(1117, AccessCause.DamagedStorage, "check_drive_health")]
    [InlineData(1167, AccessCause.OfflineVolume, "connect_drive")]
    [InlineData(1921, AccessCause.BrokenLink, "fix_link")]
    [InlineData(206, AccessCause.PathTooLong, "shorten_path")]
    [InlineData(WindowsError.BitLockerLocked, AccessCause.VolumeLocked, "unlock_in_windows")]
    [InlineData(31, AccessCause.Unknown, "retry")]
    public void Each_Answer_Of_Windows_Has_Its_Own_Cause_And_Remedy(int error, AccessCause cause, string option)
    {
        Probe.TrySays = error;
        var report = Service.Diagnose(Ref(NewFile()), AccessOperation.Write);
        report.Cause.Should().Be(cause);
        report.Options.Should().Contain(option);
        report.Summary.Should().NotBeEmpty();
        report.NextStep.Should().NotBeEmpty();
        AgentAccessViewModel.CauseName(cause).Should().NotBeEmpty();
        report.PlanId.Should().BeNull();
    }

    [Fact]
    public void Access_Denied_Is_Taken_Apart()
    {
        var file = NewFile();
        File.SetAttributes(file, FileAttributes.ReadOnly);
        Service.Diagnose(Ref(file), AccessOperation.Write).Should().Match<AccessReport>(r => r.Cause == AccessCause.ReadOnly && r.Options.Contains("clear_read_only"));
        Service.Diagnose(Ref(file), AccessOperation.Rename).Cause.Should().Be(AccessCause.None, "a read-only file can be renamed");
        File.SetAttributes(file, FileAttributes.Normal);

        Probe.TrySays = WindowsError.AccessDenied;
        Service.Diagnose(Ref(file), AccessOperation.Write).Should().Match<AccessReport>(r => r.Cause == AccessCause.PolicyBlock && !r.IsCertain, "the permissions allow it, so it is something else");
        Probe.ControlledFolder = true;
        Service.Diagnose(Ref(file), AccessOperation.Write).Options.Should().Equal("allow_app_in_windows_security");
        Service.Diagnose(Ref(file), AccessOperation.Read).Options.Should().NotContain("allow_app_in_windows_security", "Controlled folder access only stops changes");
        Probe.GrantedSays = AccessRights.ReadFile;
        var denied = Service.Diagnose(Ref(file), AccessOperation.Write);
        denied.Cause.Should().Be(AccessCause.AclDenied);
        denied.RequiredRights.Should().Equal("write the file");
        denied.Notes.Should().Contain(n => n.Contains("project you pinned"), "only pinned projects are repaired");

        Probe.ItemSays = path => path == file ? new ItemFacts(0) { Attributes = FileAttributes.Encrypted } : null;
        Probe.GrantedSays = 0x1F01FF;
        Service.Diagnose(Ref(file), AccessOperation.Read).Cause.Should().Be(AccessCause.EncryptedFile);
    }

    [Fact]
    public void Programs_Without_Administrator_Rights_Count_When_Winhance_Has_Them()
    {
        Probe.GrantedSays = AccessRights.ReadFile;
        Probe.MayDoMoreSays = false;
        Service.Diagnose(Ref(NewFile()), AccessOperation.Write).Cause.Should().Be(AccessCause.None, "what this program can do, the account's others can do too");
        Probe.MayDoMoreSays = true;
        var report = Service.Diagnose(Ref(NewFile()), AccessOperation.Write);
        report.Cause.Should().Be(AccessCause.AclDenied, "the file opens here, but the account's ordinary programs may not write");
        report.Notes.Should().Contain(n => n.Contains("started normally"));
    }

    [Fact]
    public void A_Missing_Path_Names_Where_It_Stops_And_A_New_File_Asks_Its_Folder()
    {
        var gone = Path.Combine(Work, "Assets", "Old", "scene.txt");
        Directory.CreateDirectory(Path.Combine(Work, "Assets"));

        var report = Service.Diagnose(Ref(gone), AccessOperation.Read);
        report.Cause.Should().Be(AccessCause.MissingPath);
        report.Summary.Should().StartWith("Old is not in ").And.Contain("Assets");
        Service.Diagnose(Ref(gone), AccessOperation.Write).Cause.Should().Be(AccessCause.MissingPath, "its folder is missing too");

        var fresh = Service.Diagnose(Ref(Path.Combine(Work, "Assets", "new.txt")), AccessOperation.Write);
        fresh.Cause.Should().Be(AccessCause.None);
        fresh.Summary.Should().Contain("does not exist yet");
        Directory.GetFileSystemEntries(Path.Combine(Work, "Assets")).Should().BeEmpty("looking makes nothing");
    }

    [Fact]
    public void A_Link_To_A_Place_That_Is_Gone_Is_A_Broken_Link()
    {
        var link = Path.Combine(Work, "Library");
        Probe.ItemSays = path => path == link ? new ItemFacts(0) { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint, LinkTarget = @"X:\Cache" } : null;
        Probe.FollowSays = WindowsError.PathNotFound;
        var report = Service.Diagnose(Ref(Path.Combine(link, "a.txt")), AccessOperation.Read);
        report.Cause.Should().Be(AccessCause.BrokenLink);
        report.Summary.Should().Contain(@"X:\Cache");
    }

    [Fact]
    public void Space_Quota_And_The_Cloud_Are_Seen_Without_Writing_Or_Downloading()
    {
        var file = NewFile();
        var drive = new DriveFacts(0) { HasPermissions = true, Total = 1L << 40, Free = 1L << 39, FreeForUser = 1L << 39 };
        Probe.DriveSays = _ => drive;
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.None);
        drive = drive with { Free = 1000, FreeForUser = 1000 };
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.LowSpace);
        Service.Diagnose(Ref(file), AccessOperation.Read).Cause.Should().Be(AccessCause.None, "reading needs no space");
        drive = drive with { Free = 1L << 39 };
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.Quota, "others still have room");
        drive = drive with { FreeForUser = 1L << 39, IsReadOnly = true };
        Service.Diagnose(Ref(file), AccessOperation.Write).Cause.Should().Be(AccessCause.ReadOnly);

        Probe.ItemSays = path => path == file ? new ItemFacts(0) { Attributes = (FileAttributes)0x400000 } : null;
        Probe.TrySays = 31;
        Service.Diagnose(Ref(file), AccessOperation.Read).Cause.Should().Be(AccessCause.CloudPlaceholder, "it was not even opened");
        File.ReadAllText(file).Should().Be("x");
    }

    [Fact]
    public void A_Path_Too_Long_For_Many_Programs_Is_Said()
    {
        var folder = Path.Combine(Work, new string('a', 120), new string('b', 120));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "scene.txt");
        File.WriteAllText(file, "x");
        Service.Diagnose(Ref(file), AccessOperation.Write).Should().Match<AccessReport>(r => r.Cause == AccessCause.PathTooLong && !r.IsCertain);
        Service.Diagnose(Ref(Path.Combine(Work, new string('c', 256))), AccessOperation.Write).Should().Match<AccessReport>(r => r.Cause == AccessCause.PathTooLong && r.IsCertain);
    }

    [Fact]
    public async Task A_Folder_Is_Held_By_A_File_Open_In_It_Or_A_Program_Working_In_It()
    {
        var file = NewFile(@"Game\Assets\scene.txt");
        NewFile(@"Game\readme.txt");
        var folder = Path.Combine(Work, "Game");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var report = Service.Diagnose(Ref(folder), AccessOperation.Rename);
            report.Cause.Should().Be(AccessCause.SharingViolation);
            report.Owners.Should().ContainSingle().Which.Files.Should().Equal(file);
            Service.Diagnose(Ref(folder), AccessOperation.Write).Cause.Should().Be(AccessCause.None, "a new file can still go in");
        }

        using var terminal = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause") { WorkingDirectory = Path.Combine(folder, "Assets"), RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true, UseShellExecute = false })!;
        await terminal.StandardOutput.ReadAsync(new char[1]);
        var held = Service.Diagnose(Ref(folder), AccessOperation.Rename);
        terminal.StandardInput.WriteLine();
        await terminal.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        held.Cause.Should().Be(AccessCause.SharingViolation);
        held.Owners.Should().BeEmpty("the Restart Manager only knows files");
        held.Notes.Should().Contain(n => n.Contains("current folder"));
        Service.Diagnose(Ref(folder), AccessOperation.Rename).Cause.Should().Be(AccessCause.None);
    }

    [Fact]
    public void A_Folder_That_Was_Not_Looked_At_In_Full_Is_Never_Called_Free()
    {
        NewFile(@"Game\readme.txt");
        var folder = Path.Combine(Work, "Game");
        Service.Diagnose(Ref(folder), AccessOperation.Rename).Should().Match<AccessReport>(r => r.Cause == AccessCause.None && r.IsCertain && r.Notes.Count == 0);

        void Unsure(AccessReport report, string note)
        {
            report.Cause.Should().Be(AccessCause.None);
            report.IsCertain.Should().BeFalse();
            report.Summary.Should().Contain("not everything could be looked at");
            report.Notes.Should().ContainSingle().Which.Should().Contain(note);
        }

        // No time left, a folder that does not let itself be listed, and no answer from Windows.
        var hurried = new AccessDiagnosisService(Volumes, Plans, Probe, Owners) { Patience = TimeSpan.Zero };
        Unsure(hurried.Diagnose(Ref(folder), AccessOperation.Rename), "Only the first");

        var closed = Directory.CreateDirectory(Path.Combine(folder, "Closed")).FullName;
        Rule(closed, Me, FileSystemRights.ReadData, AccessControlType.Deny);
        Unsure(WithoutBackupRights(() => Service.Diagnose(Ref(folder), AccessOperation.Rename)), "does not let itself be listed");
        Directory.Delete(closed);

        Owners.Knows = false;
        Unsure(Service.Diagnose(Ref(folder), AccessOperation.Rename), "Windows did not say");
    }

    [Fact]
    public void An_Offline_Drive_And_An_Old_Letter_Are_Told_From_A_Missing_File()
    {
        var file = NewFile(@"Game\scene.txt");
        var folder = Path.GetDirectoryName(file)!;
        var project = Volumes.Pin(folder);
        var target = Ref(file);

        // Another drive takes the letter; the project's drive is at Q: (which has no files here), then nowhere.
        Drives.Set(Other(Path.GetPathRoot(Root)!), Media(@"Q:\"));
        File.Move(file, file + ".moved");
        Service.DiagnosePath(file, AccessOperation.Read).Should().Match<AccessReport>(r => r.Cause == AccessCause.OfflineVolume && r.Summary.Contains(@"Q:\") && r.PlanId == null);

        Drives.Set(Other(Path.GetPathRoot(Root)!));
        foreach (var report in new[] { Service.Diagnose(target, AccessOperation.Read), Service.Diagnose(project.Id, AccessOperation.Write), Service.DiagnosePath(target, AccessOperation.Read) })
        {
            report.Cause.Should().Be(AccessCause.OfflineVolume);
            report.Path.Should().BeNull("the old path may be another drive's");
            report.Summary.Should().Contain("Media A");
        }
    }

    [Theory]
    [InlineData("111111-222222-333333-444444-555555-666666-777777-888888")]
    [InlineData(@"C:\secret-9f3a\file.txt")]
    [InlineData("vol-a:../secret-9f3a")]
    [InlineData("vol-a:secret-9f3a.txt:stream")]
    [InlineData(@"vol-a:\\?\secret-9f3a")]
    [InlineData("vol-a:secret-9f3a/NUL")]
    [InlineData("secret 9f3a:x")]
    [InlineData("")]
    [InlineData(null)]
    public void A_Target_That_Is_Not_One_Is_Refused_And_Never_Repeated(string? target)
    {
        var report = Service.Diagnose(target!, AccessOperation.Read);
        report.Refusal.Should().Be("invalid_target");
        Everything(report).Should().NotContain("9f3a").And.NotContain("111111");
        Service.Diagnose("vol-none:a.txt", AccessOperation.Read).Refusal.Should().Be("unknown_volume");
        Service.Diagnose("prj-none", AccessOperation.Read).Refusal.Should().Be("unknown_project");
    }

    [Fact]
    public void A_Locked_Drive_Points_To_Windows_And_No_Secret_Goes_Anywhere()
    {
        // Seen at its letter: certain. Behind an id whose drive is away: whether it is this one shows once it is unlocked.
        Probe.DriveSays = root => root == @"Q:\" ? new DriveFacts(WindowsError.BitLockerLocked) : null;
        var here = Service.DiagnosePath(@"Q:\Game\scene.txt", AccessOperation.Read);
        Drives.Set(Media(@"Q:\"));
        var id = Volume.Id;
        Drives.Set();
        Probe.Locked = new[] { @"Q:\" };
        var maybe = Service.Diagnose(id + ":Game/scene.txt", AccessOperation.Read);
        Probe.Locked = new[] { @"R:\" };
        var elsewhere = Service.Diagnose(id + ":Game/scene.txt", AccessOperation.Read);

        here.Should().Match<AccessReport>(r => r.Cause == AccessCause.VolumeLocked && r.IsCertain);
        maybe.Should().Match<AccessReport>(r => r.Cause == AccessCause.VolumeLocked && !r.IsCertain);
        elsewhere.Should().Match<AccessReport>(r => r.Cause == AccessCause.OfflineVolume && r.Notes.Any(n => n.Contains(@"R:\")));
        foreach (var report in new[] { here, maybe, elsewhere })
        {
            report.Options.Should().Contain("unlock_in_windows");
            report.PlanId.Should().BeNull("Winhance does not unlock anything");
        }

        // Nothing of this area can even ask Windows for a key, a password or an unlock.
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Winhance.sln")))
        {
            repo = repo.Parent!;
        }

        var sources = new[] { "Winhance.Core", "Winhance.Infrastructure", "Winhance.Mcp", "Winhance.WPF" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(repo.FullName, "src", p), "*Access*", SearchOption.AllDirectories))
            .Where(f => (f.Contains("Agent", StringComparison.Ordinal) || f.Contains(@"\Access\", StringComparison.Ordinal)) && Path.GetExtension(f) is ".cs" or ".xaml" && !f.Contains(@"\obj\", StringComparison.Ordinal))
            .ToList();
        sources.Should().HaveCountGreaterThan(8);
        foreach (var source in sources)
        {
            File.ReadAllText(source).Should().NotContainAny("Win32_EncryptableVolume", "KeyProtector", "RecoveryPassword", "RecoveryKey", "manage-bde", "UnlockWith", "PasswordBox");
        }
    }

    [Fact]
    public async Task The_Page_Says_What_Is_Wrong_Who_Holds_It_And_Tells_When_It_Is_Free()
    {
        var file = NewFile();
        var page = new AgentAccessViewModel(Service, Queue) { PickFile = () => file, LookEvery = TimeSpan.FromMilliseconds(20) };
        page.CheckCommand.CanExecute(null).Should().BeFalse("there is nothing to check yet");
        Owners.As = o => o with { CanClose = true, WhyNot = null };
        var open = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await page.ChooseFileCommand.ExecuteAsync(null);
        page.Cause.Should().Be("In use by a program");
        page.Summary.Should().StartWith("scene.txt is in use by ").And.NotContain("\n");
        page.Owners.Should().ContainSingle().Which.CanDo.Should().Contain("stay open");
        var repair = page.Repairs.Should().ContainSingle().Which;
        repair.Text.Should().Contain("until you approve it");
        Queue.List().Should().BeEmpty("looking asks for nothing");
        await page.SendCommand.ExecuteAsync(repair);
        repair.IsSent.Should().BeTrue();
        page.Status.Should().StartWith("Sent to Repairs");
        await page.SendCommand.ExecuteAsync(repair);
        Queue.List().Should().ContainSingle().Which.Should().Match<RepairProposal>(p => p.PlanId == repair.PlanId && p.Operation == "request_close" && p.Principal == null);
        page.CanWait.Should().BeTrue();
        page.CanUnlock.Should().BeFalse();

        var wait = page.WaitCommand.ExecuteAsync(null);
        page.IsWaiting.Should().BeTrue();
        await Task.Delay(100);
        wait.IsCompleted.Should().BeFalse();
        open.Dispose();
        await wait.WaitAsync(TimeSpan.FromSeconds(20));
        page.IsWaiting.Should().BeFalse();
        page.Status.Should().Be("It is free now. Try again.");
        page.HasOwners.Should().BeFalse();

        page.Target = "123456-pasted-by-mistake";
        await page.CheckCommand.ExecuteAsync(null);
        page.HasReport.Should().BeFalse();
        page.Status.Should().NotContain("123456");
    }

    [Fact]
    public async Task Waiting_Can_Be_Stopped_And_A_Locked_Drive_Opens_Windows_Own_Page()
    {
        var opened = 0;
        var page = new AgentAccessViewModel(Service, Queue) { Target = NewFile(), LookEvery = TimeSpan.FromSeconds(30), OpenUnlockPage = () => opened++ };
        using (new FileStream(page.Target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await page.CheckCommand.ExecuteAsync(null);
            var wait = page.WaitCommand.ExecuteAsync(null);
            page.StopWaitingCommand.Execute(null);
            await wait.WaitAsync(TimeSpan.FromSeconds(20));
            page.IsWaiting.Should().BeFalse();
            page.Status.Should().Be("Stopped waiting.");
        }

        Probe.DriveSays = root => new DriveFacts(WindowsError.BitLockerLocked);
        await page.CheckCommand.ExecuteAsync(null);
        page.CanUnlock.Should().BeTrue();
        opened.Should().Be(0, "only the user opens it");
        page.UnlockCommand.Execute(null);
        opened.Should().Be(1);
    }

    [Fact]
    public void A_Cancelled_Look_Stops()
    {
        NewFile(@"Game\a.txt");
        Service.Invoking(s => s.Diagnose(Ref(Path.Combine(Work, "Game")), AccessOperation.Rename, cancellationToken: new CancellationToken(true))).Should().Throw<OperationCanceledException>();
    }
}
