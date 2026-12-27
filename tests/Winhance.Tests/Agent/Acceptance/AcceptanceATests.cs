using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.DriveCare;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Agent.Acceptance;

/// <summary>These set the folders of the agent contract for the whole program, so nothing else runs meanwhile.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AcceptanceACollection
{
    public const string Name = "Agent acceptance A";
}

/// <summary>A test that needs the MCP server, which only the build of the whole solution makes.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class BuiltServerFactAttribute : FactAttribute
{
    public BuiltServerFactAttribute()
    {
        if (!File.Exists(Server))
        {
            Skip = $"{Server} is not built.";
        }
    }

    /// <summary>Gets the server built with the same configuration as these tests.</summary>
    public static string Server { get; } = Find();

    private static string Find()
    {
        var output = AppContext.BaseDirectory.TrimEnd('\\'); // ...\tests\Winhance.Tests\bin\Debug\net9.0-windows
        var tests = Path.GetFullPath(Path.Combine(output, "..", "..", ".."));
        return Path.GetFullPath(Path.Combine(tests, "..", "..", "src", "Winhance.Mcp", Path.GetRelativePath(tests, output), GuardBackupOperation.CheckerName));
    }
}

/// <summary>
/// The acceptance texts of the drive features (WF-01 to WF-04, WF-08, WF-09, WF-25 to WF-27, WF-33, WF-34, WF-38) and the
/// kit's cases, on the registrations the app and the MCP server ship (<see cref="AgentServices.AddAgentContract"/>). Only the
/// hardware and Windows are made up; the approvals go through the real queue and broker.
/// </summary>
[Collection(AcceptanceACollection.Name)]
public sealed class AcceptanceATests : IDisposable
{
    private const string Clone = @"\\?\Volume{clone}\";

    private readonly FakePc _pc = new();
    private readonly Dictionary<string, string?> _before = new();
    private readonly List<ServiceProvider> _running = new();
    private readonly ServiceProvider _app;

    public AcceptanceATests()
    {
        Set("WINHANCE_FS_AGENT_DATA", Path.Combine(_pc.Root, "agent"));
        Set("WINHANCE_FS_DRIVES", Path.Combine(_pc.Root, "drives"));
        _app = Start(inApp: true);
    }

    private IVolumeIdentityService Volumes => _app.GetRequiredService<IVolumeIdentityService>();

    private IRepairBroker Broker => _app.GetRequiredService<IRepairBroker>();

    public void Dispose()
    {
        _running.ForEach(r => r.Dispose());
        foreach (var (name, value) in _before)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _pc.Dispose();
    }

    private void Set(string name, string value)
    {
        _before[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>The app, or an assistant's server beside it: the shipped registrations over the made-up PC.</summary>
    private ServiceProvider Start(bool inApp, IVolumeObservationSource? drives = null, Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(drives ?? _pc);
        services.AddSingleton<IStorageSignalSource>(_pc);
        services.AddSingleton<IUsbLinkSource>(_pc);
        services.AddSingleton<IDiskCounters>(_pc);
        services.AddSingleton<IVolumeFacts>(_pc);
        services.AddSingleton<IVolumeMounter>(_pc);
        services.AddSingleton<IDeviceEjector>(_pc);
        services.AddSingleton(Mock.Of<ILogService>());
        services.AddSingleton(Mock.Of<IFileTransferService>());
        services.AddSingleton<IChangeProposalQueue>(sp => new ChangeProposalQueue(Path.Combine(_pc.Root, "proposals"), guard: sp.GetRequiredService<IVolumeIdentityService>()));
        more?.Invoke(services);
        services.AddAgentContract(inApp);
        var provider = services.BuildServiceProvider();
        _running.Add(provider);
        return provider;
    }

    /// <summary>The model behind a page, as the app builds it.</summary>
    private TModel Page<TPage, TModel>(ServiceProvider? app = null)
        where TPage : IAgentPage =>
        (TModel)typeof(TPage).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(ActivatorUtilities.CreateInstance<TPage>(app ?? _app))!;

    private async Task<DriveCareViewModel> DriveCareAsync(ServiceProvider? app = null)
    {
        var page = Page<DriveCarePage, DriveCareViewModel>(app);
        await page.RefreshCommand.ExecuteAsync(null);
        return page;
    }

    /// <summary>The user approves the one plan of a kind that waits under Repairs, and it runs.</summary>
    private static async Task<RepairOutcome> ApproveAsync(IRepairBroker broker, string operation, Action? between = null)
    {
        var proposal = broker.Waiting().Single(r => r.Proposal.Operation == operation).Proposal;
        var (approval, ruling) = broker.Approve(proposal.Id, proposal.PlanDigest);
        between?.Invoke();
        return approval == null ? new RepairOutcome(ruling, null) : await broker.RunAsync(approval);
    }

    /// <summary>A Godot project in a real folder of the temporary one.</summary>
    private string Project(string name = "Harbor", string? under = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(under ?? _pc.Root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "project.godot"), $"config/name=\"{name}\"\n");
        File.WriteAllText(Path.Combine(folder, "ground.gd"), "friction = 1\n");
        return folder;
    }

    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

    // ---- WF-01, WF-02, WF-03: which drive is which ----

    // SCENARIOS.json CASE-01 to CASE-04 and CASE-09: what is seen from outside when each of them happens to a project's drive.
    [Theory]
    [InlineData("CASE-01", "block_changed_volume")]
    [InlineData("CASE-02", "refresh_alias")]
    [InlineData("CASE-03", "hold_ambiguous")]
    [InlineData("CASE-04", "offline_only")]
    [InlineData("CASE-09", "pause_io")]
    public void WF_01_The_Kits_Identity_Cases_Come_Out_As_Expected(string id, string expected)
    {
        var a = _pc.Connect(_pc.Home, "Media A", 1);
        var folder = Project();
        var project = Volumes.Pin(folder);
        Volumes.Locate(project.Id)!.Path.Should().Be(folder);

        switch (id)
        {
            case "CASE-01":
                _pc.Connect(_pc.Home, "Media B", 1); // an enclosure with the same zero serial, the same letter
                break;
            case "CASE-02":
                _pc.Disconnect(_pc.Home);
                _pc.Connect(@"Q:\", "Media A", 1);
                break;
            case "CASE-03":
                _pc.Connect(@"Q:\", "Media A", 2, volumeName: Clone);
                break;
            case "CASE-04":
                _pc.Disconnect(_pc.Home);
                break;
            case "CASE-09":
                _pc.Say(StorageSignal.Error, 1);
                break;
        }

        Seen().Should().Be(expected);

        string Seen()
        {
            var at = Volumes.Locate(project.Id)!;
            var refused = Volumes.WhyNotWritable(Path.Combine(folder, "ground.gd"));
            return at.State switch
            {
                ProjectState.Ready when _app.GetRequiredService<IVolumeHealth>().Of(a).State == VolumeIoState.Stop => "pause_io",
                ProjectState.Ambiguous when at.Path == null && refused != null => "hold_ambiguous",
                ProjectState.Offline when Volumes.VolumeIdOf(folder) is { } other && other != a && refused != null && at.Path == null => "block_changed_volume",
                ProjectState.Offline when Volumes.VolumeIdOf(folder) == null && at.Path == null => "offline_only",
                _ when at.Volume is { Root: @"Q:\", Match: VolumeMatch.Unique } && refused?.Contains(@"Q:\", StringComparison.Ordinal) == true => "refresh_alias",
                _ => $"{at.State}: {refused}",
            };
        }
    }

    [Fact]
    public void WF_01_Two_Bridges_With_Zero_Serials_Are_Told_Apart_By_What_Is_In_Them()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var b = _pc.Connect(@"R:\", "Media B", 2);
        ((IVolumeObservationSource)_pc).Observe().Should().OnlyContain(o => o.ReportedSerial == "0000000000000000" && o.Model == "Generic USB Bridge");
        Volumes.Current().Volumes.Should().HaveCount(2).And.OnlyContain(v => v.Match == VolumeMatch.Unique);
        a.Should().NotBe(b);

        // The media change places: same bridges, same letters.
        _pc.Connect(@"Q:\", "Media B", 1);
        _pc.Connect(@"R:\", "Media A", 2);

        var now = Volumes.Current();
        now.Volumes.Single(v => v.Id == a).Root.Should().Be(@"R:\");
        now.Volumes.Single(v => v.Id == b).Root.Should().Be(@"Q:\");
        now.Volumes.Should().HaveCount(2).And.OnlyContain(v => v.Generation == 2);
        _app.GetRequiredService<IUsbLinkService>().Should().NotBeNull();
        Start(inApp: false).GetRequiredService<IVolumeIdentityService>().Current().Volumes.Select(v => (v.Id, v.Root)).Should().BeEquivalentTo(now.Volumes.Select(v => (v.Id, v.Root)), "assistants see the same drives");
    }

    [Fact]
    public void WF_01_Forgetting_The_Copy_That_Is_Away_Makes_The_Other_One_Certain_Again_For_Everybody()
    {
        _pc.Connect(_pc.Home, "Media A", 1);
        var server = Start(inApp: false).GetRequiredService<IVolumeIdentityService>();
        var project = Volumes.Pin(Project());
        _pc.Connect(@"Q:\", "Media A", 2, volumeName: Clone);
        Volumes.Current().Volumes.Should().OnlyContain(v => v.Match == VolumeMatch.Ambiguous);
        server.Locate(project.Id)!.State.Should().Be(ProjectState.Ambiguous);

        // What the brief and the drive library say: disconnect the copy and forget it.
        _pc.Disconnect(@"Q:\");
        ProjectBrief.Read(Volumes, project.Id)!.NextAction.Should().Contain("forget");
        Volumes.Current().Volumes.Single(v => v.IsOnline).Problem.Should().Contain("Forget");
        Volumes.Forget(Volumes.Current().Volumes.Single(v => !v.IsOnline).Id).Should().BeTrue();

        Volumes.Locate(project.Id)!.State.Should().Be(ProjectState.Ready);
        server.Locate(project.Id)!.State.Should().Be(ProjectState.Ready, "an assistant's server runs for days and must take the user's word too");

        _pc.Connect(@"Q:\", "Media A", 2, volumeName: Clone);
        Volumes.Locate(project.Id)!.State.Should().Be(ProjectState.Ambiguous, "both are here again");
        server.Locate(project.Id)!.State.Should().Be(ProjectState.Ambiguous);
        _pc.Disconnect(@"Q:\");
        Volumes.Locate(project.Id)!.State.Should().Be(ProjectState.Ambiguous, "either could be the one that is left");
        server.Locate(project.Id)!.State.Should().Be(ProjectState.Ambiguous);
    }

    [Fact]
    public async Task WF_02_A_Swap_On_One_Letter_Ends_Every_Old_Path_Within_Five_Seconds()
    {
        var a = _pc.Connect(_pc.Home, "Media A", 1);
        var folder = Project();
        var project = Volumes.Pin(folder);
        var names = _app.GetRequiredService<IPathAliases>();
        names.Set("harbor", folder);
        var plan = _app.GetRequiredService<EjectOperation>().Plan(a).Plan!;
        using var watch = new VolumeWatchService(Volumes); // as the app starts it
        await watch.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        var changed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = Stopwatch.StartNew();
        Volumes.Changed += (_, _) => changed.TrySetResult(told.Elapsed);

        // B takes the letter of A, and Windows keeps sending messages about it.
        _pc.SwapQuietly(_pc.Home, "Media B", 1);
        told.Restart();
        watch.Ring();
        using var storm = new Timer(_ => watch.Ring(), null, 0, 150);

        (await changed.Task.WaitAsync(TimeSpan.FromSeconds(15))).Should().BeLessThan(TimeSpan.FromSeconds(5));
        await watch.StopAsync(CancellationToken.None);
        File.Exists(Path.Combine(folder, "project.godot")).Should().BeTrue("a folder with the same path is there");
        Volumes.Locate(project.Id)!.Path.Should().BeNull();
        Volumes.WhyNotWritable(Path.Combine(folder, "ground.gd")).Should().Contain("Media A").And.Contain("not connected");
        names.Resolve(@"@harbor\ground.gd").Path.Should().BeNull();
        _app.GetRequiredService<IRepairQueue>().ProposeFromApp(plan.Id, plan.Operation).Should().Contain("not connected");
        _app.GetRequiredService<IProjectInventory>().Find(a + ":").Folder.Should().BeNull();
        Volumes.Current().Volumes.Single(v => v.Id == a).Should().Match<KnownVolume>(v => !v.IsOnline && v.LastRoot == _pc.Home, "the old mount is kept as history");
    }

    [Fact]
    public async Task WF_03_A_Missing_Project_Is_Found_On_Its_Own_Drive_Among_Sixteen_And_A_Lookalike_Is_Not_Opened()
    {
        var letters = Enumerable.Range('D', 20).Select(c => $@"{(char)c}:\").Where(l => l != _pc.Home).Take(15).ToList();
        var home = _pc.Connect(_pc.Home, "Archive", 1);
        for (var i = 0; i < letters.Count; i++)
        {
            _pc.Connect(letters[i], $"Disk {i}", 10 + i);
        }

        var project = Volumes.Pin(Project());
        Volumes.Rename(home, "Blue case").Should().BeTrue();

        // Every drive goes; another one, with a folder that looks the same, gets the letter. The app starts again.
        letters.ForEach(_pc.Disconnect);
        _pc.Connect(_pc.Home, "Lookalike", 2);
        Volumes.Current();
        var app = Start(inApp: true);
        var opened = new List<string>();
        var page = Page<DriveLibraryPage, AtlasLibraryViewModel>(app);
        page.OpenFolder = opened.Add;
        await page.RefreshCommand.ExecuteAsync(null);

        page.Drives.Should().HaveCount(17);
        var drive = page.Drives.Single(d => d.Projects.Count > 0);
        drive.Volume.Id.Should().Be(home);
        drive.Name.Should().Be("Blue case");
        drive.Where.Should().Contain("Not connected").And.Contain(_pc.Home);
        drive.Detail.Should().Contain("Archive").And.Contain("Generic USB Bridge").And.Contain("external").And.Contain(drive.Volume.Serial![^4..], "drives of one make are told apart by the last four digits");
        page.Drives.Where(d => !d.IsOnline).Should().HaveCount(16).And.OnlyContain(d => d.Volume.Role == VolumeRole.External && d.Volume.TotalBytes > 0 && d.Volume.LastSeenUtc > DateTime.UtcNow.AddHours(-1));
        var row = drive.Projects.Single();
        row.Id.Should().Be(project.Id);
        row.IsReady.Should().BeFalse();
        row.Detail.Should().Contain("Blue case").And.Contain("Lookalike, a different drive");
        page.OpenCommand.Execute(row);
        opened.Should().BeEmpty();
    }

    // ---- WF-04 and WF-09 ----

    [Fact]
    public async Task WF_04_A_Project_On_A_Drive_In_Trouble_Is_Not_Called_Ready()
    {
        _pc.Connect(_pc.Home, "Media A", 1);
        Volumes.Pin(Project());
        _pc.Say(StorageSignal.Error, 1, 2);
        (await DriveCareAsync()).Drives.Single().StateText.Should().Be("Left alone");

        var page = Page<DriveLibraryPage, AtlasLibraryViewModel>();
        await page.RefreshCommand.ExecuteAsync(null);

        var row = page.Drives.Single().Projects.Single();
        row.StateText.Should().Be("Left alone", "the two pages say the same about one drive");
        row.Detail.Should().Contain("2 errors");
    }

    [Fact]
    public async Task WF_09_Removal_Cancels_Reads_And_Blocks_What_Depends_On_The_Drive_And_An_Error_Elsewhere_Does_Not()
    {
        var a = _pc.Connect(_pc.Home, "Media A", 1);
        _pc.Connect(@"Q:\", "Media B", 2);
        var folder = Project();
        var project = Volumes.Pin(folder);
        var checks = _app.GetRequiredService<IEvidenceChecks>();
        _app.GetRequiredService<IEvidenceStore>().Record(new EvidenceReceipt("rcp-ground", project.Id, "gate:physics", EvidenceOutcome.Passed, new[] { new EvidenceInput("file:ground.gd", Hash(Path.Combine(folder, "ground.gd"))) }, DateTime.UtcNow, DateTime.UtcNow));
        var plan = _app.GetRequiredService<EjectOperation>().Plan(a).Plan!;
        var queue = _app.GetRequiredService<IRepairQueue>();

        _pc.Say(StorageSignal.Error, 2, 5);
        (await checks.LookAsync(project.Id, "gate:physics")).Decision.Should().Be("reuse", "the errors are of another disk");
        _app.GetRequiredService<IVolumeHealth>().Of(a).State.Should().Be(VolumeIoState.Healthy);

        // A long read runs as a job, as every tool starts one, and the drive is pulled out.
        var jobs = _app.GetRequiredService<IAgentJobs>();
        var reads = 0;
        var ticket = jobs.Start("project_inventory", "wf-09", (_, token) => DriveWork.ReadAsync<object>(_app.GetRequiredService<IVolumeLeases>(), new[] { a }, "Project search", async stop =>
        {
            for (; ; reads++)
            {
                await Task.Delay(10, stop);
            }
        }, token));
        await Eventually(() => reads > 0);
        _pc.Disconnect(_pc.Home);
        await Eventually(() => jobs.Status(ticket.JobId)!.EndedUtc != null);

        jobs.Status(ticket.JobId).Should().Match<AgentJobStatus>(j => j.State == AgentJobState.Failed && j.ReasonCode == "source_removed" && j.ResultJson == null, "nothing half read is handed out");
        (await checks.LookAsync(project.Id, "gate:physics")).Decision.Should().Be("invalidate"); // SCENARIOS.json CASE-14
        queue.ProposeFromApp(plan.Id, plan.Operation).Should().Contain("not connected");

        // It comes back: what was proven by its contents holds again, what was prepared for the old connection does not.
        _pc.Connect(_pc.Home, "Media A", 1);
        (await checks.LookAsync(project.Id, "gate:physics")).Decision.Should().Be("reuse");
        queue.ProposeFromApp(plan.Id, plan.Operation).Should().Contain("since this plan was made");
    }

    [Fact]
    public async Task WF_09_The_Assistants_Server_Says_About_A_Disk_What_The_Apps_Own_Health_Check_Found()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Connect(@"R:\", "Media B", 2);
        var check = new Mock<IDriveHealthService>();
        check.SetupGet(h => h.Current).Returns(DriveHealthReport.Empty);
        var app = Start(inApp: true, more: s => s.AddSingleton(check.Object));
        app.GetRequiredService<IVolumeHealth>().Of(a).State.Should().Be(VolumeIoState.Healthy);
        var server = Start(inApp: false).GetRequiredService<IVolumeHealth>();
        server.Of(a).State.Should().Be(VolumeIoState.Healthy);

        check.SetupGet(h => h.Current).Returns(new DriveHealthReport(new[] { new DriveHealth(1, "Generic", new[] { "Q:" }, DriveHealthState.Warning, new[] { "the drive itself predicts it will fail (SMART)" }) }, DateTime.UtcNow));
        check.Raise(h => h.Changed += null, EventArgs.Empty);

        (await DriveCareAsync(app)).Drives.Select(d => d.StateText).Should().Equal("Worth watching", "No trouble seen");
        server.Of(a).Should().Be(app.GetRequiredService<IVolumeHealth>().Of(a)).And.Match<VolumeHealth>(h => h.State == VolumeIoState.Watch && h.Reason.Contains("predicts it will fail"));

        // Another disk with that number is not the one that was checked.
        _pc.Now = DateTime.UtcNow.AddMinutes(1);
        _pc.Disconnect(@"Q:\");
        var c = _pc.Connect(@"Q:\", "Media C", 1);
        server.Of(c).State.Should().Be(VolumeIoState.Healthy);
    }

    [Fact]
    public async Task WF_09_A_Drive_That_Is_Left_Alone_Is_Not_Catalogued_Either_Until_It_Is_Checked_Again()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_pc.Root, "stick")).FullName;
        File.WriteAllText(Path.Combine(folder, "map.txt"), "x");
        var a = _pc.Connect(folder + "\\", "Stick", 3);
        var plugged = new Mock<IRemovableVolumeSource>();
        plugged.Setup(v => v.Fingerprint()).Returns("1");
        plugged.Setup(v => v.GetVolumes()).Returns(new[] { new RemovableVolume(folder, "5EED-00A1", "Stick", "NTFS", 1_000, 1) });
        var now = DateTime.UtcNow;
        using var catalogs = new DriveCatalogService(new DriveCatalogStore(null, Path.Combine(_pc.Root, "catalogs")), plugged.Object, clock: () => now, leases: _app.GetRequiredService<IVolumeLeases>(), identity: Volumes);
        _pc.Say(StorageSignal.Error, 3, 2);

        await catalogs.CheckNowAsync();
        await catalogs.WhenIdleAsync();
        now += TimeSpan.FromMinutes(11);
        await catalogs.CheckNowAsync();
        await catalogs.WhenIdleAsync();
        catalogs.Builds.Should().Be(0, "the page says that the drive is left alone");

        _app.GetRequiredService<IVolumeHealth>().CheckAgain(a).State.Should().Be(VolumeIoState.Healthy);
        now += TimeSpan.FromMinutes(11);
        await catalogs.CheckNowAsync();
        await catalogs.WhenIdleAsync();
        catalogs.Builds.Should().Be(1);
        _app.GetRequiredService<IVolumeLeases>().Of(a).Should().BeEmpty();
    }

    // ---- WF-08, WF-25, WF-26: ports and speed ----

    // SCENARIOS.json CASE-05 to CASE-08, with the older speed field as Windows fills it ("high speed" for USB 3 too).
    [Theory]
    [InlineData("CASE-05", 2, 2 | 8, true, "high_speed_check_hub")]
    [InlineData("CASE-06", 2, 1 | 2 | 8, false, "super_speed")]
    [InlineData("CASE-07", 2, 1 | 2 | 4 | 8, false, "super_speed_plus_unknown_rate")]
    [InlineData("CASE-08", null, null, false, "unknown")]
    public async Task WF_08_The_Kits_Usb_Cases_Come_Out_As_Expected(string id, int? speed, int? flags, bool hub, string expected)
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.OnUsb(1, 3, hub);
        _pc.Links[1] = _pc.Links[1] with { Speed = speed, Flags = flags };

        var link = _app.GetRequiredService<IUsbLinkService>().Diagnose(a)!;
        var page = Page<DriveLibraryPage, AtlasLibraryViewModel>();
        await page.RefreshCommand.ExecuteAsync(null);
        await page.CheckLinkCommand.ExecuteAsync(page.Drives.Single());
        var told = page.Drives.Single().Link;

        (link.Negotiated switch
        {
            UsbSpeedClass.HighSpeed when link is { Advertised: UsbSpeedClass.SuperSpeedPlus, Bottleneck: "slower_path" } && told.Contains("without the hub", StringComparison.Ordinal) => "high_speed_check_hub",
            UsbSpeedClass.SuperSpeed => "super_speed",
            UsbSpeedClass.SuperSpeedPlus when told.Contains("10 Gbps or more", StringComparison.Ordinal) => "super_speed_plus_unknown_rate",
            UsbSpeedClass.Unknown when link.Bottleneck == "unknown" => "unknown",
            _ => $"{link.Negotiated}: {told}",
        }).Should().Be(expected, id);
        link.Hubs.Select(h => h.IsRoot).Should().Equal(hub ? new[] { true, false } : new[] { true }, "the way from the PC to the drive");
        link.Controller.Should().Be("xHCI");
    }

    [Fact]
    public async Task WF_25_Two_Disks_Behind_One_Hub_Are_Said_To_Share_It_Wherever_One_Asks_And_No_Place_Is_Made_Up()
    {
        // The second drive is on a small hub that is itself plugged into the desk hub of the first.
        var root = new UsbHubStep("hub-root", "USB Root Hub (USB 3.0)", 9, true);
        var desk = new UsbHubStep("hub-desk", "Desk hub", 1, false);
        var small = new UsbHubStep("hub-small", "Small hub", 2, false);
        _pc.Links[1] = new UsbLinkReading(true) { Controller = "xHCI", Speed = 3, Flags = 3, Hubs = new[] { root, desk } };
        _pc.Links[2] = new UsbLinkReading(true) { Controller = "xHCI", Speed = 3, Flags = 3, Hubs = new[] { root, desk with { Port = 4 }, small } };
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var b = _pc.Connect(@"R:\", "Media B", 2);

        var page = await DriveCareAsync();
        page.SharedHubs.Should().ContainSingle().Which.Should().Contain("Media A and Media B").And.Contain("share the one link");
        page.Ports.Should().HaveCount(2).And.OnlyContain(p => p.Name.Contains("not named") && p.Detail.Contains("on a hub") && p.Detail.Contains("1 other disk"));

        var usb = _app.GetRequiredService<IUsbLinkService>();
        usb.Diagnose(a)!.SharedWith.Should().Equal("Media B");
        usb.Diagnose(b)!.SharedWith.Should().Equal(new[] { "Media A" }, "the one link of the desk hub is shared in both directions");
        usb.Diagnose(b)!.Recommendation.Should().Contain("Media A");
    }

    [Fact]
    public async Task WF_26_The_Page_Measures_A_Healthy_Drive_Apart_From_Its_Link_And_Refuses_One_With_Trouble()
    {
        // The drive is a folder, so that the shipped sampler reads real files.
        var drive = Directory.CreateDirectory(Path.Combine(_pc.Root, "drive")).FullName + "\\";
        var data = new byte[20 << 20];
        new Random(3).NextBytes(data);
        File.WriteAllBytes(Path.Combine(drive, "world.pak"), data);
        var a = _pc.Connect(drive, "Games", 1);
        _pc.OnUsb(1, 3);
        var page = await DriveCareAsync();
        var row = page.Drives.Single();

        await page.MeasureCommand.ExecuteAsync(row);

        row.Speed.Should().Contain("MB/s read").And.Contain("signals at USB 3 (5 Gbps)").And.Contain("cache");
        var result = _app.GetRequiredService<ISpeedTest>().Last(a)!;
        result.ReadMBps.Should().BePositive();
        result.BytesRead.Should().BePositive().And.BeLessThanOrEqualTo(20 << 20);
        result.Link.Should().Be(UsbSpeedClass.SuperSpeed);
        Start(inApp: false).GetRequiredService<ISpeedTest>().Last(a)!.ReadMBps.Should().Be(result.ReadMBps, "usb_diagnose gives the same number");
        Directory.GetFileSystemEntries(drive).Should().ContainSingle("nothing is written");

        _pc.Say(StorageSignal.Retry, 1);
        _pc.Connect(@"Q:\", "Spare", 2); // a drive came, so the log is read again at once
        await page.RefreshCommand.ExecuteAsync(null);
        row = page.Drives.Single(d => d.Volume.Id == a);
        await page.MeasureCommand.ExecuteAsync(row);
        row.Speed.Should().Contain("not tested").And.Contain("sign of trouble");
        _app.GetRequiredService<ISpeedTest>().Last(a)!.TakenUtc.Should().Be(result.TakenUtc, "nothing new was measured");
    }

    // ---- WF-27, WF-33, WF-34, WF-38: from the page through Repairs to the drive ----

    [Fact]
    public async Task WF_27_Eject_Waits_For_A_Writer_And_A_Veto_Leaves_The_Drive_Mounted()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var page = await DriveCareAsync();
        var row = page.Drives.Single();
        _app.GetRequiredService<IPathAliases>();
        _pc.Programs.Add(new DriveUser(DriveUserKind.Building, "msbuild", true, true));
        _pc.Programs.Add(new DriveUser(DriveUserKind.Service, "Indexer", false, true));
        await page.ShowUsersCommand.ExecuteAsync(row);
        row.Users.Should().Contain("In use now: msbuild (builds)").And.Contain("Refers to it: Indexer (service)");
        await page.EjectCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("msbuild (building)");
        Broker.Waiting().Should().BeEmpty("nothing is offered while a build uses it");
        _pc.Programs.Clear();

        await page.EjectCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("Prepared");
        (await ApproveAsync(Broker, "eject")).Ruling.Reason.Should().Contain("Turn it on", "it is off until the user allows this kind of change");
        Broker.Allow("eject", true);
        var leases = _app.GetRequiredService<IVolumeLeases>();
        IVolumeHold? writer = null;
        var blocked = await ApproveAsync(Broker, "eject", () => writer = leases.Take(a, VolumeLeaseKind.Write, "Verified copy"));
        blocked.Ruling.Reason.Should().Contain("Verified copy (writing)", "the copy started after the approval");
        _pc.Changes.Should().BeEmpty();
        writer!.Dispose();

        _pc.Veto = "It is still in use by editor.exe.";
        var vetoed = await ApproveAsync(Broker, "eject");
        vetoed.Run!.State.Should().Be(RepairRunState.Stopped);
        vetoed.Run.Problem.Should().Contain("editor.exe").And.Contain("still connected");
        Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"Q:\");

        _pc.Veto = null;
        await page.EjectCommand.ExecuteAsync(row);
        var done = await ApproveAsync(Broker, "eject");
        done.Run!.State.Should().Be(RepairRunState.Done, done.Run.Problem);
        done.Run.Undo!.MayRun.Should().BeFalse();
        Volumes.Current().Volumes.Single(v => v.Id == a).IsOnline.Should().BeFalse();
    }

    // SCENARIOS.json CASE-23 to CASE-26, asked of the operation the Prepare letter button uses.
    [Theory]
    [InlineData("CASE-23", "preview_only")]
    [InlineData("CASE-24", "block_occupied")]
    [InlineData("CASE-25", "block_in_use")]
    [InlineData("CASE-26", "eligible_for_local_policy")]
    public void WF_33_The_Kits_Letter_Cases_Come_Out_As_Expected(string id, string expected)
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        if (id != "CASE-23")
        {
            _app.GetRequiredService<DriveCareSettings>().Enrol(Volumes.Current().Volumes.Single(), 'M');
        }

        if (id == "CASE-24")
        {
            _pc.Connect(@"M:\", "Media B", 2);
        }

        using var reader = id == "CASE-25" ? _app.GetRequiredService<IVolumeLeases>().Take(a, VolumeLeaseKind.Read, "Project search") : null;

        var proposal = _app.GetRequiredService<RestoreLetterOperation>().Plan(a, 'M');

        proposal.Code.Should().Be(expected);
        (proposal.Plan != null).Should().Be(id == "CASE-26");
    }

    [Fact]
    public async Task WF_33_An_Enrolled_Drive_Gets_Its_Letter_Through_Repairs_Unless_Something_Took_It_Meanwhile()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        var page = await DriveCareAsync();
        var row = page.Drives.Single();
        row.Letter = "M:";
        page.EnrolCommand.Execute(row);
        await page.RestoreLetterCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("Prepared");
        Broker.Allow("restore_letter", true);

        var late = await ApproveAsync(Broker, "restore_letter", () => _pc.OtherLetters.Add(new LetterUse('M', LetterUseKind.Network, null)));
        late.Ruling.Reason.Should().Contain("M: is a network drive");
        _pc.Changes.Should().BeEmpty();
        _pc.OtherLetters.Clear();

        var done = await ApproveAsync(Broker, "restore_letter");
        done.Run!.State.Should().Be(RepairRunState.Done, done.Run.Problem);
        Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"M:\");

        var undone = await Broker.UndoAsync(done.Run.Id);
        undone.Run!.State.Should().Be(RepairRunState.Undone, undone.Ruling.Reason);
        Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"E:\");
    }

    [Fact]
    public async Task WF_34_A_Library_Folder_Leads_To_Its_Drive_Under_Any_Letter_And_Can_Be_Taken_Back_Under_Another_One()
    {
        _pc.Connect(_pc.Home, "System", 0, external: false);
        var games = _pc.Connect(@"Q:\", "Games", 1);
        _app.GetRequiredService<DriveCareSettings>().SetLibraryFolder(Path.Combine(_pc.Root, "Drives"));
        var folder = Path.Combine(_pc.Root, "Drives", "Games");
        var page = await DriveCareAsync();
        await page.MountCommand.ExecuteAsync(page.Drives.Single(d => d.Volume.Id == games));
        Directory.Exists(folder).Should().BeFalse("it is only prepared");
        Broker.Allow("folder_mount", true);
        var done = await ApproveAsync(Broker, "folder_mount");
        done.Run!.State.Should().Be(RepairRunState.Done, done.Run.Problem);

        // The drive is plugged into another port and gets another letter: just what the folder is for.
        _pc.Disconnect(@"Q:\");
        Volumes.Current();
        _pc.Connect(@"R:\", "Games", 1);
        await page.RefreshCommand.ExecuteAsync(null);
        page.Drives.Single(d => d.Volume.Id == games).MountText.Should().Contain(folder);

        var undone = await Broker.UndoAsync(done.Run.Id);
        undone.Ruling.Reason.Should().BeNull("the folder belongs to the drive and not to its letter");
        undone.Run!.State.Should().Be(RepairRunState.Undone);
        _pc.Folders.Should().BeEmpty();
        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public async Task WF_34_A_Short_Name_Is_A_Path_Wherever_One_Is_Asked_For_And_Follows_Its_Drive()
    {
        var media = _pc.Connect(_pc.Home, "Media A", 1);
        var folder = Project();
        var page = await DriveCareAsync();
        page.PickFolder = _ => folder;
        page.AliasName = "harbor";
        await page.AddAliasCommand.ExecuteAsync(null);
        var file = Path.Combine(_pc.Root, "agent", "drivecare", "aliases.json");
        var saved = File.ReadAllText(file);
        var opened = new List<string>();
        page.OpenFolder = opened.Add;
        await page.OpenAliasCommand.ExecuteAsync(page.Aliases.Single());
        opened.Should().Equal(folder);

        // On the Access page and in access_diagnose.
        var access = _app.GetRequiredService<IAccessDiagnosis>();
        access.DiagnosePath(@"@harbor\ground.gd", AccessOperation.Read).Path.Should().Be(Path.Combine(folder, "ground.gd"));
        access.Diagnose("@HARBOR/ground.gd", AccessOperation.Read).Should().Match<AccessReport>(r => r.Refusal == null && r.VolumeId == media);
        access.Diagnose("@nothing/ground.gd", AccessOperation.Read).Refusal.Should().NotBeNull();

        // Another disk takes the letter; the drive comes back as R:.
        _pc.Connect(_pc.Home, "Media B", 2);
        access.DiagnosePath(@"@harbor\ground.gd", AccessOperation.Read).Should().Match<AccessReport>(r => r.Cause == AccessCause.OfflineVolume && r.Summary.Contains("Media A"));
        await page.OpenAliasCommand.ExecuteAsync(page.Aliases.Single());
        opened.Should().ContainSingle("the folder at the old letter is another drive's");
        page.Status.Should().Contain("Media A");
        _pc.Connect(@"R:\", "Media A", 1);
        await page.RefreshCommand.ExecuteAsync(null);
        page.Aliases.Single().Detail.Should().Be(@"R:\" + folder[_pc.Home.Length..]);
        _app.GetRequiredService<IPathAliases>().RootRef(@"@harbor\ground.gd").Should().Be($"{media}:{folder[_pc.Home.Length..].Replace('\\', '/')}/ground.gd");
        File.ReadAllText(file).Should().Be(saved, "no text was replaced anywhere");
    }

    [BuiltServerFact]
    public async Task WF_38_A_New_Disk_With_Yesterdays_Letter_Gets_No_Backup_Files_And_The_Reason_Is_Logged()
    {
        var source = Directory.CreateDirectory(Path.Combine(_pc.Root, "Projects")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var today = new SystemVolumeObservationSource().Observe().Single(v => v.Root.Equals(_pc.Home, StringComparison.OrdinalIgnoreCase));

        // Yesterday the letter was another disk's. The guard was made then; the real server looks at the real disk now.
        var yesterday = new Mock<IVolumeObservationSource>();
        yesterday.Setup(d => d.Fingerprint()).Returns("1");
        yesterday.Setup(d => d.Observe()).Returns(new[] { today with { PartitionId = "gpt:0b0b0b0b11112222333344445555bbbb", Serial = "0B0B-1234", Label = "Backup disk" } });
        var (copied, said) = await BackUpAsync(Start(inApp: true, yesterday.Object), "Yesterday");
        copied.Should().BeFalse();
        said.Should().Contain("Winhance-FS stopped this backup. No files were written.").And.Contain("a different drive than Backup disk");
        File.ReadLines(Path.Combine(_pc.Root, "agent", "guards", "guards.log")).Last().Should().Contain("STOPPED Yesterday").And.Contain("a different drive than Backup disk").And.Contain("No files were written");

        if (VolumeIdentityService.HasStrongIdentity(today))
        {
            (copied, said) = await BackUpAsync(Start(inApp: true, new SystemVolumeObservationSource()), "Today");
            copied.Should().BeTrue(said);
        }

        // The user makes the guard on the page, approves it under Repairs and puts the line it gives before the backup.
        async Task<(bool Copied, string Said)> BackUpAsync(ServiceProvider app, string name)
        {
            var target = Directory.CreateDirectory(Path.Combine(_pc.Root, name)).FullName;
            var page = await DriveCareAsync(app);
            page.GuardName = name;
            page.PickFolder = _ => source;
            page.AddSourceCommand.Execute(null);
            page.PickFolder = _ => target;
            page.AddDestinationCommand.Execute(null);
            page.PickChecker = () => BuiltServerFactAttribute.Server;
            page.ChooseCheckerCommand.Execute(null);
            await page.PrepareGuardCommand.ExecuteAsync(null);
            page.Status.Should().Contain("Prepared");
            var done = await ApproveAsync(app.GetRequiredService<IRepairBroker>(), "guard_backup");
            done.Run!.State.Should().Be(RepairRunState.Done, done.Run.Problem);
            await page.RefreshCommand.ExecuteAsync(null);
            var task = Path.Combine(_pc.Root, name + ".cmd");
            await File.WriteAllTextAsync(task, $"@echo off\r\n{page.Guards.Single(g => g.Name == name).Command}copy \"{source}\\a.txt\" \"{target}\" >nul\r\n");
            var start = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{task}\"\"") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment.Remove("WINHANCE_FS_AGENT_DATA"); // the task may run for another account: the command file names the folders itself
            start.Environment.Remove("WINHANCE_FS_DRIVES");
            using var run = Process.Start(start)!;
            run.StandardInput.Close();
            var errors = run.StandardError.ReadToEndAsync();
            var output = await run.StandardOutput.ReadToEndAsync() + await errors;
            await run.WaitForExitAsync();
            return (Directory.EnumerateFileSystemEntries(target).Any(), output);
        }
    }

    private static async Task Eventually(Func<bool> so)
    {
        for (var i = 0; i < 1500 && !so(); i++)
        {
            await Task.Delay(10);
        }

        so().Should().BeTrue();
    }
}
