using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Agent contract WF-01 to WF-04, WF-08: drives by identity. The "drives" are made-up readings; two enclosures always
/// report the same all-zero serial. Paths under Q: and R: do not exist on a test PC; real folders are used by
/// mounting a reading at the test PC's own drive letter.
/// </summary>
public sealed class VolumeIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-volumes-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDrives _drives = new();
    private DateTime _now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private static VolumeObservation A(string at) => Drive(at, "gpt:aaaaaaaa11112222333344445555aaaa", "A1B2-C3D4", "Media A");

    private static VolumeObservation B(string at) => Drive(at, "gpt:bbbbbbbb11112222333344445555bbbb", "0B0B-1234", "Media B");

    private static VolumeObservation Drive(string at, string? partition, string? serial, string label) => new(at)
    {
        PartitionId = partition,
        PartitionLength = 1_000_000,
        Serial = serial,
        Label = label,
        VolumeName = $@"\\?\Volume{{{partition}{at[0]}}}\",
        Model = "Generic USB Bridge",
        ReportedSerial = "0000000000000000",
        FileSystem = "NTFS",
        TotalBytes = 999_999,
        IsExternal = true,
        DiskNumber = at[0],
    };

    private string Home => Path.GetPathRoot(_root)!;

    private string Library => Path.Combine(_root, "library");

    private VolumeIdentityService NewService(bool remember = true) => new(_drives, new VolumeIdentityStore(Library), remember: remember, clock: () => _now);

    public VolumeIdentityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Project(string name = "Game", string origin = "https://example.com/game.git")
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(folder, ".git", "config"), $"[core]\n\tbare = false\n[remote \"origin\"]\n\turl = {origin}\n");
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(folder, ".git", "refs", "heads", "main"), "0123456789abcdef0123456789abcdef01234567\n");
        return folder;
    }

    [Fact]
    public void Two_Enclosures_With_The_Same_Zero_Serial_Stay_Two_Drives()
    {
        _drives.Set(A(@"Q:\"), B(@"R:\"));

        var now = NewService().Current();

        now.Volumes.Should().HaveCount(2).And.OnlyContain(v => v.Match == VolumeMatch.Unique);
        now.Volumes.Select(v => v.Id).Should().OnlyHaveUniqueItems();
        VolumeIdentityService.IsReal("0000000000000000").Should().BeFalse();
    }

    [Fact]
    public void The_First_Slice_A_Project_Stays_With_Its_Drive_When_Another_Takes_The_Letter()
    {
        var folder = Project();
        _drives.Set(A(Home));
        var service = NewService();
        var pinned = service.Pin(folder);
        service.Locate(pinned.Id)!.State.Should().Be(ProjectState.Ready);
        service.WhyNotWritable(folder).Should().BeNull();
        var first = service.Current().Volumes.Single();

        // A goes away and B takes its letter. A folder with the same path is there, but it is not the project.
        _drives.Set(B(Home));
        var away = service.Locate(pinned.Id)!;
        away.State.Should().Be(ProjectState.Offline);
        away.Path.Should().BeNull();
        away.Problem.Should().Contain("Media A").And.Contain("Media B");
        service.WhyNotWritable(Path.Combine(folder, "scene.txt")).Should().Contain("Game");
        service.WhyNotWritable(Path.Combine(_root, "other.txt")).Should().BeNull("the new drive itself can be used");
        var brief = ProjectBrief.Read(service, pinned.Id)!;
        brief.NextAction.Should().Contain("connect Media A");

        // A comes back under another letter: the same drive, one attachment later; no letter was changed.
        _drives.Set(B(Home), A(@"Q:\"));
        var back = service.Current().Volumes.Single(v => v.Id == first.Id);
        back.Root.Should().Be(@"Q:\");
        back.Generation.Should().Be(first.Generation + 1);
        back.Match.Should().Be(VolumeMatch.Unique);
        service.Locate(pinned.Id)!.State.Should().Be(ProjectState.Missing, "the made-up Q: has no files");
        service.WhyNotWritable(folder).Should().Contain(@"Q:\", "the old path is still another drive");

        // B leaves and A returns to its letter.
        _drives.Set(A(Home));
        service.Locate(pinned.Id)!.Path.Should().Be(folder);
    }

    [Fact]
    public void A_Clone_Makes_Both_Uncertain_And_Stays_So_When_One_Leaves()
    {
        _drives.Set(A(Home));
        var service = NewService();
        var pinned = service.Pin(Project());

        _drives.Set(A(Home), A(@"Q:\") with { VolumeName = @"\\?\Volume{other}\" });
        service.Current().Volumes.Should().HaveCount(2).And.OnlyContain(v => v.Match == VolumeMatch.Ambiguous);
        service.Locate(pinned.Id)!.Path.Should().BeNull();
        service.WhyNotWritable(Path.Combine(_root, "x")).Should().Contain("same identity");

        _drives.Set(A(Home));
        service.Locate(pinned.Id)!.State.Should().Be(ProjectState.Ambiguous, "it may be the clone");
        service.Forget(pinned.VolumeId).Should().BeTrue();
        service.Current().Volumes.Single(v => v.IsOnline).Match.Should().Be(VolumeMatch.Unique);
        service.Current().Projects.Should().BeEmpty();
    }

    [Fact]
    public void A_Formatted_Drive_Is_A_New_One_And_A_Wrong_Partition_Size_Is_Uncertain()
    {
        _drives.Set(A(@"Q:\"));
        var service = NewService();
        var before = service.Current().Volumes.Single().Id;

        _drives.Set(A(@"Q:\") with { Serial = "9999-1111" });
        service.Current().Volumes.Single(v => v.IsOnline).Id.Should().NotBe(before);

        _drives.Set(A(@"Q:\") with { PartitionLength = 2_000_000 });
        service.Current().Volumes.Single(v => v.IsOnline).Match.Should().Be(VolumeMatch.Ambiguous);
    }

    [Theory]
    [InlineData(null, "A1B2-C3D4")]
    [InlineData("gpt:aaaaaaaa11112222333344445555aaaa", "0000-0000")]
    [InlineData("gpt:aaaaaaaa11112222333344445555aaaa", null)]
    public void A_Drive_Without_A_Real_Identity_Holds_No_Project(string? partition, string? serial)
    {
        _drives.Set(Drive(Home, partition, serial, "Stick"));
        var service = NewService();

        service.Current().Volumes.Single().Match.Should().Be(VolumeMatch.Weak);
        service.Invoking(s => s.Pin(Project())).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_Folder_That_Now_Holds_Another_Project_Is_Not_Handed_Out()
    {
        _drives.Set(A(Home));
        var service = NewService();
        var folder = Project();
        var pinned = service.Pin(folder);

        File.WriteAllText(Path.Combine(folder, "README.md"), "an edit");
        service.Locate(pinned.Id)!.State.Should().Be(ProjectState.Ready);

        Project(origin: "https://example.com/another.git");
        var at = service.Locate(pinned.Id)!;
        at.State.Should().Be(ProjectState.Changed);
        at.Path.Should().BeNull();
    }

    [Fact]
    public void The_Drives_Are_Read_Only_When_They_May_Have_Changed()
    {
        _drives.Set(A(@"Q:\"), B(@"R:\"));
        var service = NewService();
        for (var i = 0; i < 20; i++)
        {
            service.Current();
        }

        _drives.Reads.Should().Be(1);
        service.Current().Generation.Should().Be(1);
    }

    [Fact]
    public void Offline_Drives_And_Names_Survive_A_Restart_And_A_Damaged_File()
    {
        _drives.Set(Enumerable.Range(0, 15).Select(i => Drive($"{(char)('F' + i)}:\\", $"gpt:{i:x8}11112222333344445555aaaa", $"A1B2-{i:X4}", $"Disk {i}")).ToArray());
        var service = NewService();
        var id = service.Current().Volumes[0].Id;
        service.Rename(id, "Render SSD").Should().BeTrue();
        _drives.Set();
        service.Current().Volumes.Should().HaveCount(15).And.OnlyContain(v => !v.IsOnline);

        NewService().Current().Volumes.Single(v => v.Id == id).DisplayName.Should().Be("Render SSD");

        File.WriteAllText(Path.Combine(Library, "library.json"), "{ half a fi");
        var restored = NewService().Current();
        restored.Volumes.Should().HaveCount(15);
        restored.Volumes.Single(v => v.Id == id).Nickname.Should().Be("Render SSD");
    }

    [Fact]
    public void A_Newer_Library_Is_Never_Overwritten()
    {
        Directory.CreateDirectory(Library);
        var file = Path.Combine(Library, "library.json");
        const string newer = "{\"version\":99,\"generation\":4,\"volumes\":[],\"projects\":[],\"later\":true}";
        File.WriteAllText(file, newer);
        _drives.Set(A(@"Q:\"));

        NewService().Current().Volumes.Should().ContainSingle();

        File.ReadAllText(file).Should().Be(newer);
    }

    [Fact]
    public void The_Assistant_Server_Reads_The_Library_And_Writes_Nothing()
    {
        _drives.Set(A(Home));
        var app = NewService();
        var server = NewService(remember: false);
        server.Current().Projects.Should().BeEmpty();
        Directory.Exists(Library).Should().BeFalse("the server looked at the drives and saved nothing");

        var pinned = app.Pin(Project());
        File.SetLastWriteTimeUtc(Path.Combine(Library, "library.json"), DateTime.UtcNow.AddSeconds(2));
        server.Locate(pinned.Id)!.State.Should().Be(ProjectState.Ready, "the server follows what the app saved");

        var saved = File.ReadAllText(Path.Combine(Library, "library.json"));
        _drives.Set(B(Home));
        server.Locate(pinned.Id)!.State.Should().Be(ProjectState.Offline);
        File.ReadAllText(Path.Combine(Library, "library.json")).Should().Be(saved);
    }

    [Fact]
    public void A_Brief_Names_Only_What_Changed()
    {
        _drives.Set(A(Home));
        var service = NewService();
        var folder = Project();
        var id = service.Pin(folder).Id;
        var first = ProjectBrief.Read(service, id)!;
        first.Branch.Should().Be("main");
        first.Commit.Should().StartWith("0123456789ab");
        ProjectBrief.Read(service, id, first.Token)!.Changed.Should().BeEmpty();

        File.WriteAllText(Path.Combine(folder, ".git", "refs", "heads", "main"), "ffff456789abcdef0123456789abcdef01234567\n");
        ProjectBrief.Read(service, id, first.Token)!.Changed.Should().Equal("commit");
        ProjectBrief.Read(service, "prj-none").Should().BeNull();
    }

    [Fact]
    public async Task A_Proposal_Does_Not_Run_On_A_Drive_That_Took_The_Letter()
    {
        var file = Path.Combine(_root, "old.txt");
        File.WriteAllText(file, "keep me");
        _drives.Set(A(Home));
        var guard = NewService();
        var queue = new ChangeProposalQueue(Path.Combine(_root, "queue"), guard: guard);
        // The temporary folder is inside AppData, where proposals are refused, so the item is written by hand.
        var volumes = new Dictionary<string, string> { [Home.TrimEnd('\\').ToUpperInvariant()] = guard.VolumeIdOf(file)! };
        var proposal = new ChangeProposal("20261226-120000-abcdef", ProposedChangeKind.Recycle, string.Empty, null, DateTime.UtcNow, DateTime.UtcNow.AddHours(1),
            new[] { new ProposedChange(1, ProposedChangeKind.Recycle, file, null, null, false) }, Array.Empty<RefusedChange>()) { Volumes = volumes };
        queue.Save(proposal);
        queue.Load(proposal.Id)!.Volumes.Should().Equal(volumes);
        var transfers = new Mock<IFileTransferService>(MockBehavior.Strict);
        var runner = new ChangeProposalRunner(queue, transfers.Object, Mock.Of<IFileUndoService>(), guard: guard);

        _drives.Set(B(Home));
        var result = await runner.ApproveAsync(queue.Load(proposal.Id)!, new[] { 1 });

        result.Changes.Single().Outcome.Should().Be(ProposedChangeOutcome.Skipped);
        result.Changes.Single().Error.Should().Contain("not the drive it was proposed for");
        File.ReadAllText(file).Should().Be("keep me");
    }

    // The kit's USB cases (SCENARIOS.json CASE-05 to CASE-08) and its probe's self-test.
    [Theory]
    [InlineData(2, 10, UsbSpeedClass.HighSpeed, UsbSpeedClass.SuperSpeedPlus)]
    [InlineData(2, 3, UsbSpeedClass.SuperSpeed, UsbSpeedClass.SuperSpeed)]
    [InlineData(2, 15, UsbSpeedClass.SuperSpeedPlus, UsbSpeedClass.SuperSpeedPlus)]
    [InlineData(2, null, UsbSpeedClass.Unknown, UsbSpeedClass.Unknown)]
    [InlineData(2, 0, UsbSpeedClass.HighSpeed, UsbSpeedClass.HighSpeed)]
    [InlineData(255, null, UsbSpeedClass.Unknown, UsbSpeedClass.Unknown)]
    [InlineData(null, null, UsbSpeedClass.Unknown, UsbSpeedClass.Unknown)]
    public void A_Usb_Link_Is_Classified(int? speed, int? flags, UsbSpeedClass now, UsbSpeedClass can)
    {
        UsbLinkService.Negotiated(speed, flags).Should().Be(now);
        UsbLinkService.Advertised(speed, flags).Should().Be(can);
    }

    [Fact]
    public void A_Fast_Enclosure_On_A_Slow_Shared_Hub_Is_Explained()
    {
        _drives.Set(A(@"Q:\"), B(@"R:\"));
        var service = NewService();
        var links = new Mock<IUsbLinkSource>();
        var hubs = new[] { new UsbHubStep("hub-root", "Root hub", 2, true), new UsbHubStep("hub-desk", "Desk hub", 1, false) };
        links.Setup(l => l.Read(It.IsAny<int>())).Returns(new UsbLinkReading(true) { Controller = "xHCI", Hubs = hubs, Speed = 2, Flags = 10 });
        var usb = new UsbLinkService(service, _drives, links.Object);

        var link = usb.Diagnose(service.Current().Volumes[0].Id)!;

        link.Bottleneck.Should().Be("slower_path");
        link.Negotiated.Should().Be(UsbSpeedClass.HighSpeed);
        link.Recommendation.Should().Contain("without the hub").And.Contain("Media B");
        link.SharedWith.Should().Equal("Media B");
        usb.Diagnose("vol-none").Should().BeNull();
        UsbLinkService.Explain(new UsbLinkReading(false), Array.Empty<string>()).Bottleneck.Should().Be("not_usb");
    }

    [Fact]
    public async Task The_Drive_Library_Page_Shows_Offline_Drives_And_Blocked_Projects()
    {
        _drives.Set(A(Home));
        var service = NewService();
        var page = new AtlasLibraryViewModel(service, null) { PickFolder = () => Project() };
        await page.PinCommand.ExecuteAsync(null);
        page.Drives.Single().Projects.Single().IsReady.Should().BeTrue();

        _drives.Set(B(Home));
        await page.RefreshCommand.ExecuteAsync(null);

        page.Drives.Should().HaveCount(2);
        var a = page.Drives.Single(d => !d.IsOnline);
        a.Where.Should().Contain(Home);
        a.Projects.Single().IsReady.Should().BeFalse();
        a.Projects.Single().Path.Should().BeNull();
        a.Projects.Single().Detail.Should().Contain("Media B");
        a.Name = "Render SSD";
        await page.RenameCommand.ExecuteAsync(a);
        page.Drives.Select(d => d.Name).Should().Contain("Render SSD");
    }

    [Fact]
    public void This_Pc_Can_Be_Read_Without_Administrator_Rights()
    {
        var source = new SystemVolumeObservationSource();
        var system = source.Observe().Single(v => v.Root == Path.GetPathRoot(Environment.SystemDirectory));

        system.Serial.Should().NotBeNullOrEmpty();
        system.TotalBytes.Should().BePositive();
        if (system.DiskNumber is { } disk)
        {
            new SystemUsbLinkSource().Invoking(s => s.Read(disk)).Should().NotThrow();
        }
    }

    private sealed class FakeDrives : IVolumeObservationSource
    {
        private VolumeObservation[] _now = Array.Empty<VolumeObservation>();
        private int _version;

        public int Reads { get; private set; }

        public void Set(params VolumeObservation[] now)
        {
            _now = now;
            _version++;
        }

        public string Fingerprint() => _version.ToString();

        public IReadOnlyList<VolumeObservation> Observe()
        {
            Reads++;
            return _now;
        }
    }
}
