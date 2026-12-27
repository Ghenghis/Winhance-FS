using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Projects;
using Winhance.Tests.Agent.Repairs;
using Winhance.Tests.Agent.Storage;
using Xunit;

namespace Winhance.Tests.Agent.Acceptance;

/// <summary>
/// Acceptance of projects, path fixes, storage plans and models (WF-13 to WF-22, WF-24, WF-46) where areas meet: on the
/// app's own registrations, with only the drives, the user's app folders and Windows' lists made up.
/// </summary>
public sealed class AcceptanceCTests
{
    // WF-16 --------------------------------------------------------------------------------------------------------

    /// <summary>The usual ways a nightly backup is written down. Media A was at Q:, which is Media B now.</summary>
    [Theory]
    [InlineData("robocopy.exe", @"C:\Data Q:\Backups /MIR", @"Q:\Backups")]
    [InlineData("cmd.exe", "/c \"robocopy C:\\Data Q:\\Backups /MIR\"", @"Q:\Backups")]
    [InlineData("cmd.exe", "/c \"\"C:\\Program Files\\7-Zip\\7z.exe\" a \"Q:\\Night Copies\\all.7z\" \"C:\\Data\"\"", @"Q:\Night Copies\all.7z")]
    [InlineData("powershell.exe", "-NoProfile -Command \"Copy-Item 'C:\\My Data' 'Q:\\Night Copies' -Recurse\"", @"Q:\Night Copies")]
    [InlineData("xcopy.exe", "/c \"C:\\My Data\" \"Q:\\Night Copies\" /e", @"Q:\Night Copies")]
    [InlineData("wbadmin.exe", "start backup -backupTarget:Q: -include:C: -quiet", "Q:")]
    public async Task WF_16_A_Nightly_Backup_To_A_Letter_Another_Drive_Has_Is_Reported_However_It_Is_Written(string command, string arguments, string target)
    {
        using var pc = new ShippedApp();
        var project = pc.Volumes.Pin(pc.Folder("Work", "Game"));
        pc.AllTasks.Add(new ScheduledTaskText(@"\Nightly", ShippedApp.TaskXml(command, arguments), new DateTime(2027, 1, 2, 2, 0, 0)));

        var report = (await pc.Get<IPathAudit>().AuditAsync(project.Id))!;

        var task = report.Broken.Should().ContainSingle(b => b.Source == "scheduled_task").Subject;
        (task.Before, task.State, task.After).Should().Be((target, "held_by_other_drive", null));
        task.Problem.Should().Contain("2027-01-02 02:00").And.Contain("Media B").And.Contain("Media A");
    }

    [Fact]
    public void WF_16_The_Tasks_Of_This_Pc_Can_Be_Listed()
    {
        var tasks = new SystemPathSources().Tasks(); // throws when Windows does not list them; a fresh PC may have none of its own

        tasks.Where(t => !t.Name.StartsWith('\\') || XDocument.Parse(t.Xml).Root!.Name.LocalName != "Task").Should().BeEmpty();
    }

    /// <summary>An assistant starts with the brief; when the drive moved it learns there where to look for such a backup.</summary>
    [Fact]
    public void WF_16_The_Brief_Of_A_Project_Whose_Drive_Got_Another_Letter_Points_At_The_Path_Check()
    {
        using var pc = new ShippedApp();
        var project = pc.Volumes.Pin(pc.Folder("Work", "Game"));
        ProjectBrief.Read(pc.Volumes, project.Id)!.NextAction.Should().Be("Work in the path given here.");
        pc.MediaAIsAt(@"Q:");
        var before = ProjectBrief.Read(pc.Volumes, project.Id)!;

        pc.MediaAIsAt(null);
        var after = ProjectBrief.Read(pc.Volumes, project.Id, before.Token)!;

        after.Location.State.Should().Be(ProjectState.Ready);
        after.Changed.Should().Contain("location");
        after.NextAction.Should().Contain("path_audit").And.Contain("backup");
        ProjectBrief.Read(pc.Volumes, project.Id, after.Token)!.NextAction.Should().NotContain("path_audit", "it is said once");
    }

    // WF-17, WF-18 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task WF_18_One_Hub_Row_And_Its_Nested_Path_Move_And_A_Crash_Half_Way_Is_Rolled_Back_After_A_Restart()
    {
        using var pc = new ShippedApp();
        var game = pc.Folder("Work", "Harbor");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(game, "ProjectSettings")).FullName, "ProjectSettings.asset"), "PlayerSettings:\n  productGUID: 22222222222222222222222222222222\n");
        var (old, newer) = (ShippedApp.Old(game), ShippedApp.Old(game) + " (Unity 6)");
        static string Row(string path, string version) => JsonSerializer.Serialize(new { title = "Harbor", path, containingFolderPath = Path.GetDirectoryName(path), version, isFavorite = true });
        var hub = Path.Combine(pc.AppData, "UnityHub", "hub.db");
        Directory.CreateDirectory(Path.GetDirectoryName(hub)!);
        using (var made = new SqliteRows.Database(hub, 6))
        {
            made.Run("CREATE TABLE projects (path TEXT PRIMARY KEY, data TEXT NOT NULL, updated_at INTEGER NOT NULL)");
            made.Run($"INSERT INTO projects VALUES ('{old}','{Row(old, "2022.3.10f1")}',5),('{newer}','{Row(newer, "6000.0.1f1")}',7)");
        }

        var settings = Path.Combine(pc.AppData, "Cursor", "User", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        var before = $$"""{ "cwd": {{JsonSerializer.Serialize(old)}}, "other": {{JsonSerializer.Serialize(newer)}}, "theme": "dark" }""";
        File.WriteAllText(settings, before);
        var project = pc.Volumes.Pin(game);

        // The page finds two places, and Repairs waits while Unity Hub is open.
        var audit = pc.Get<IPathAudit>();
        var plan = audit.Propose((await audit.AuditAsync(project.Id))!)!;
        plan.Steps.Select(s => s.Target).Should().Equal(hub, settings);
        pc.Get<IRepairQueue>().ProposeFromApp(plan.Id, plan.Operation).Should().BeNull();
        RepairReview Review() => pc.Get<IRepairBroker>().Waiting().Single(r => r.Proposal.PlanId == plan.Id);
        pc.RunningPrograms.Add("Unity Hub");
        Review().StepProblems[0].Should().Contain("Close Unity Hub");
        pc.RunningPrograms.Clear();
        var (approval, ruling) = pc.Get<IRepairBroker>().Approve(Review().Proposal.Id, RepairPlanStore.Digest(Review().Plan!));
        approval.Should().NotBeNull(ruling.Reason);
        var run = (await pc.Get<IRepairBroker>().RunAsync(approval!)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        Rows(hub).Should().Equal((game, Row(game, "2022.3.10f1")), (newer, Row(newer, "6000.0.1f1")));
        File.ReadAllText(settings).Should().Be(before.Replace(JsonSerializer.Serialize(old), JsonSerializer.Serialize(game)), "a longer name is another folder");

        // The power went while the second file was written: the journal ends there, and the settings are half written.
        var journal = Path.Combine(AgentFiles.Folder("runs"), run.Id + ".jsonl");
        var lines = File.ReadAllLines(journal).ToList();
        File.WriteAllText(journal, string.Concat(lines.Take(lines.FindLastIndex(l => l.Contains("\"kind\":\"Prepared\"", StringComparison.Ordinal)) + 1).Select(l => l + "\n")));
        File.WriteAllText(settings + ".winhance-old", before);
        File.Move(settings, settings + ".winhance-new", overwrite: true);
        File.WriteAllText(settings + ".winhance-new", "{ \"cw");
        pc.Restart();

        // Unity Hub was used in between.
        using (var used = new SqliteRows.Database(hub, 2))
        {
            used.Run("UPDATE projects SET updated_at = 99");
        }

        run = pc.Get<IRepairBroker>().Runs().Single(r => r.Id == run.Id);
        run.State.Should().Be(RepairRunState.Interrupted);
        run = (await pc.Get<IRepairBroker>().UndoAsync(run.Id)).Run!;

        run.State.Should().Be(RepairRunState.Undone, run.Problem);
        Rows(hub).Should().Equal((old, Row(old, "2022.3.10f1")), (newer, Row(newer, "6000.0.1f1")));
        File.ReadAllText(settings).Should().Be(before);
        Directory.GetFiles(Path.GetDirectoryName(settings)!).Should().ContainSingle();
    }

    private static List<(string Path, string Data)> Rows(string file)
    {
        using var database = new SqliteRows.Database(file, 2);
        using var select = database.Prepare("SELECT path, data FROM projects ORDER BY length(path)");
        var rows = new List<(string, string)>();
        while (select.Step())
        {
            rows.Add((select.TextAt(0)!, select.TextAt(1)!));
        }

        return rows;
    }

    // WF-46 --------------------------------------------------------------------------------------------------------

    /// <summary>Godot 4.4 names the main scene, autoloads and preloaded files by their UID alone.</summary>
    [Fact]
    public async Task WF_46_A_Shared_Godot_File_Used_By_Its_Uid_Only_Gives_A_Suggestion_To_The_Project_That_Uses_It_Only()
    {
        using var pc = new ShippedApp();
        void Put(string folder, string file, string text) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!).FullName, Path.GetFileName(file)), text);
        var (game, other, shared) = (pc.Folder("Games", "Lagoon"), pc.Folder("Games", "Quay"), pc.Folder("Shared"));
        Put(game, "project.godot", "config_version=5\n\n[application]\n\nconfig/name=\"Lagoon\"\nrun/main_scene=\"uid://b1main\"\n\n[autoload]\n\nMusic=\"*uid://c2music\"\n");
        Put(game, @"scenes\main.tscn", "[gd_scene format=3 uid=\"uid://b1main\"]\n");
        Put(game, @"scripts\boat.gd", "extends Node\nconst WAVE = preload(\"uid://d3wave\")\n");
        Put(other, "project.godot", "config_version=5\n\n[application]\n\nconfig/name=\"Quay\"\n");
        Put(shared, "project.godot", "config_version=5\n\n[application]\n\nconfig/name=\"Shared\"\n");
        Put(shared, @"audio\music.gd", "extends Node\n");
        Put(shared, @"audio\music.gd.uid", "uid://c2music\n");
        Put(shared, @"fx\wave.tscn", "[gd_scene format=3 uid=\"uid://d3wave\"]\n");
        var library = pc.Volumes.Pin(shared);
        var (first, second) = (pc.Volumes.Pin(game), pc.Volumes.Pin(other));

        var report = (await pc.Get<IPathAudit>().AuditAsync(first.Id))!;

        report.Assets.Select(a => (a.Id, a.State, a.FoundInProjectId, a.UsedBy[0])).Should().BeEquivalentTo(new[]
        {
            ("uid://c2music", "in_other_project", library.Id, "project.godot"), ("uid://d3wave", "in_other_project", library.Id, @"scripts\boat.gd"),
        }, "the main scene is there");
        report.Affected.Select(a => a.ProjectId).Should().Equal(first.Id);
        (await pc.Get<IPathAudit>().AuditAsync(second.Id))!.Assets.Should().BeEmpty();
    }

    // WF-18 and WF-19: one fact, two tools ------------------------------------------------------------------------

    /// <summary>Unity finds a scene of the build by its GUID when its path is an old one.</summary>
    [Fact]
    public async Task WF_18_A_Build_Scene_That_Only_Moved_Is_Missing_In_Neither_The_Inventory_Nor_The_Path_Check()
    {
        using var pc = new ShippedApp();
        var game = pc.Folder("Games", "Harbor");
        void Put(string file, string text) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(game, file))!).FullName, Path.GetFileName(file)), text);
        Put(@"ProjectSettings\ProjectSettings.asset", "PlayerSettings:\n  productGUID: 33333333333333333333333333333333\n  productName: Harbor\n");
        Put(@"ProjectSettings\ProjectVersion.txt", "m_EditorVersion: 6000.0.23f1\n");
        Put(@"ProjectSettings\EditorBuildSettings.asset", "EditorBuildSettings:\n  m_Scenes:\n"
            + "  - enabled: 1\n    path: Assets/Old/Main.unity\n    guid: 44444444444444444444444444444444\n"
            + "  - enabled: 1\n    path: \"Assets/Dock # night.unity\"\n    guid: 55555555555555555555555555555555\n"
            + "  - enabled: 1\n    path: Assets/Gone.unity\n    guid: 66666666666666666666666666666666\n");
        Put(@"Assets\Scenes\Main.unity", "%YAML 1.1\n");
        Put(@"Assets\Scenes\Main.unity.meta", "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\n");
        Put(@"Assets\Dock # night.unity", "%YAML 1.1\n");
        var project = pc.Volumes.Pin(game);

        var inventory = pc.Get<IProjectInventory>();
        var engine = (await inventory.ScanAsync(inventory.Find(project.Id))).Projects.Single().Checkouts.Single().Engines.Single();
        var unity = (await pc.Get<IPathAudit>().AuditAsync(project.Id))!.Unity!;

        unity.MissingBuildScenes.Should().Equal("Assets/Gone.unity");
        engine.MissingLinks.Should().Equal(new MissingLink("scene of the build", "Assets/Gone.unity"));
        engine.Scenes.Should().Equal(unity.BuildScenes);
    }

    // WF-21 --------------------------------------------------------------------------------------------------------

    /// <summary>Moving a model is a model cleanup too: what the storage plan calls protected stays when the originals go.</summary>
    [Fact]
    public async Task WF_21_A_Database_And_A_Quantization_Script_Stay_When_A_Moved_Models_Originals_Are_Proposed()
    {
        using var bench = new RepairsBench();
        var store = Path.Combine(bench.DriveA, "lm");
        var model = Directory.CreateDirectory(Path.Combine(store, "acme", "Tiny-GGUF")).FullName;
        File.WriteAllText(Path.Combine(model, "Tiny-Q4_K_M.gguf"), "GGUF weights");
        File.WriteAllText(Path.Combine(model, "quantize.py"), "print('q4')");
        File.WriteAllText(Path.Combine(model, "chats.db"), "a database");

        var run = (await bench.ApproveAndRun(bench.Broker(), bench.Propose(bench.Planner.PlanModels(store, new[] { "acme/Tiny-GGUF" }, Path.Combine(bench.DriveB, "lm"))))).Run!;
        run.State.Should().Be(RepairRunState.Done, run.Problem);
        (await bench.Models.CheckAsync(run)).Ok.Should().BeTrue();
        var (id, text) = await bench.Models.ProposeOriginalsAsync(run);

        bench.Proposals.Load(id!)!.Changes.Select(c => Path.GetFileName(c.Path)).Should().Equal("Tiny-Q4_K_M.gguf");
        text.Should().Contain("2 files stay");
    }

    /// <summary>After a move the user chooses the new folder in LM Studio; the Repairs page and the storage plan both know it then.</summary>
    [Fact]
    public async Task WF_21_Models_In_The_Folder_Chosen_In_LM_Studio_Are_Known_As_Its_Models()
    {
        using var pc = new ShippedApp();
        var chosen = pc.Folder("Media", "LLM");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(pc.UserProfile, ".lmstudio")).FullName, "settings.json"), JsonSerializer.Serialize(new { downloadsFolder = chosen }));
        var model = Path.Combine(Directory.CreateDirectory(Path.Combine(chosen, "acme", "Tiny-GGUF")).FullName, "Tiny-Q4_K_M.gguf");
        File.WriteAllText(model, "GGUF weights");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(chosen, "checkpoints", "mine")).FullName, "mine.safetensors"), "trained here, for another program");

        ModelFolders.Present(pc.UserProfile).Should().Equal(Path.Combine(pc.UserProfile, ".lmstudio"), chosen);
        var plan = await pc.Get<IStoragePlanner>().MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { pc.Folder("Media") }));

        plan.Models.Should().HaveCount(2);
        plan.Models.Single(m => m.CustomRisk.Count == 0).Should().BeEquivalentTo(new { Name = "acme/Tiny-GGUF/Tiny-Q4_K_M", Program = "LM Studio" });
        plan.Candidates.Should().ContainSingle("the folder is shared with another program").Which.Name.Should().Be("acme/Tiny-GGUF/Tiny-Q4_K_M");
    }

    // WF-22 and WF-24 ----------------------------------------------------------------------------------------------

    /// <summary>A checkout with more files of its own than a comparison shows.</summary>
    [GitFact]
    public async Task WF_22_Every_File_That_Is_Only_Here_Is_Called_So_However_Many_There_Are()
    {
        using var projects = new Repositories();
        var plan = await projects.PlanOfManyOwnFilesAsync(60);

        plan.Reasons.Single(r => r.Class == StorageClass.Unique).Files.Should().Be(60);
    }

    /// <summary>What a stopped copy left is no download: it goes on from there.</summary>
    [Fact]
    public async Task WF_24_An_Unfinished_Copy_Of_Winhance_Is_Not_Offered_As_A_Broken_Download()
    {
        using var bench = new RepairsBench();
        RepairsBench.Write(Path.Combine(bench.DriveA, "Films", "holiday.mp4"), 500_000);
        using var stop = new CancellationTokenSource();
        var broker = bench.Broker();
        broker.Progress += (_, p) => stop.Cancel();
        var downloads = Path.Combine(bench.DriveB, "Downloads");
        var run = (await bench.ApproveAndRun(broker, bench.Propose(bench.Planner.PlanCopy(Path.Combine(bench.DriveA, "Films"), downloads)), stop.Token)).Run!;
        run.State.Should().Be(RepairRunState.Stopped);
        var part = Directory.GetFiles(downloads, "*.part", SearchOption.AllDirectories).Should().ContainSingle("it goes on from there").Subject;
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddHours(-3));
        using var box = new StorageSandbox();
        var planner = new StoragePlanner(box.Duplicates, new ForensicsService(Mock.Of<ILogService>()), bench.Volumes, new WindowsStorageMeter(), box, box.Store);

        var inspect = await planner.MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { downloads }));
        var backup = await planner.MakeAsync(new StorageRequest(StorageGoal.Backup, new[] { downloads }));

        inspect.Candidates.Should().BeEmpty();
        inspect.Reasons.Should().ContainSingle().Which.Text.Should().Contain("Winhance-FS").And.Contain("Repairs");
        backup.OmittedFiles.Should().Be(0);
    }

    /// <summary>One enclosure, two disks: after the clean-up another drive has the letter.</summary>
    [Fact]
    public async Task WF_24_Another_Drive_At_The_Same_Letter_Is_Not_Taken_For_Freed_Space()
    {
        using var box = new StorageSandbox();
        box.Write("Music/song.wav", 1 << 20, seed: 1);
        var copy = box.Write("Downloads/song.wav", 1 << 20, seed: 1);
        var plan = await box.Make(StorageGoal.Inspect);
        var queue = new ChangeProposalQueue(Path.Combine(box.Root, "queue"));
        var forensics = new Mock<IForensicsService>();
        forensics.Setup(f => f.ListRecycleBinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<RecycleBinItem>());
        var cleanup = new StorageCleanup(queue, box.Duplicates, forensics.Object, box.Volumes, box.Meter, box.Store);
        var proposal = queue.Load((await cleanup.ProposeAsync(plan, new[] { 1 })).Receipt!.ProposalId)!;
        File.Delete(copy); // approved, and the bin was emptied
        queue.Save(proposal with { State = ProposalState.Done, Changes = proposal.Changes.Select(c => c with { Outcome = ProposedChangeOutcome.Done }).ToList() });

        box.SwapDrive();
        box.Free += 500_000_000_000;
        var swapped = (await cleanup.MeasureAsync(plan.Id))!;

        (swapped.MeasuredBytes, swapped.State).Should().Be((null, StorageReceiptState.InRecycleBin), "neither its free space nor its bin can be seen now");

        box.SwapBack();
        box.Free -= 500_000_000_000 - (1 << 20);
        var back = (await cleanup.MeasureAsync(plan.Id))!;
        (back.MeasuredBytes, back.State).Should().Be((1L << 20, StorageReceiptState.Gone));
        box.SwapDrive();
        (await cleanup.MeasureAsync(plan.Id)).Should().BeEquivalentTo(back, "what was measured stays");
    }

    /// <summary>Repositories made with the real Git, and the storage planner with the real comparison.</summary>
    private sealed class Repositories : ProjectFixture
    {
        public async Task<StoragePlan> PlanOfManyOwnFilesAsync(int count)
        {
            var ours = Repository("Game", "main.c");
            var clone = Path.Combine(Root, "elsewhere", "Game");
            Git(Root, "clone", "-q", "--no-hardlinks", ours, clone);
            Volumes.Pin(clone);
            for (var i = 0; i < count; i++)
            {
                Write(In("Game", "own", $"{i}.c"), $"only here {i}");
            }

            var planner = new StoragePlanner(new DuplicateFinderService(Mock.Of<ILogService>()), new ForensicsService(Mock.Of<ILogService>()), Volumes, new WindowsStorageMeter(), new ModelProgramProbe(), new StoragePlanStore(Path.Combine(Root, "plans")), Service);
            return await planner.MakeAsync(new StorageRequest(StorageGoal.Retire, new[] { ours }));
        }
    }

    /// <summary>
    /// What <c>AddAgentContract</c> registers in the app, on a PC where Media A was at Q: and is now at the test PC's own
    /// letter, while Media B took Q:. The apps' files are in a made-up home.
    /// </summary>
    private sealed class ShippedApp : IVolumeObservationSource, IPathSources, IModelProgramProbe, IDisposable
    {
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "winhance-accept-" + Guid.NewGuid().ToString("N")[..12])).FullName;
        private VolumeObservation[] _drives;
        private ServiceProvider _services;

        public ShippedApp()
        {
            _drives = new[] { Drive(@"Q:\", "a", "Media A") };
            _services = Start();
            Volumes.Current();
            MediaAIsAt(null);
        }

        public IVolumeIdentityService Volumes => Get<IVolumeIdentityService>();

        public List<ScheduledTaskText> AllTasks { get; } = new();

        public HashSet<string> RunningPrograms { get; } = new();

        public string AppData => Path.Combine(_root, "home", "Roaming");

        public string LocalAppData => Path.Combine(_root, "home", "Local");

        public string UserProfile => Path.Combine(_root, "home");

        public IReadOnlyList<string> ShortcutFolders => Array.Empty<string>();

        public bool SeesAllTasks => true;

        /// <summary>A path as it was while Media A was at Q:.</summary>
        public static string Old(string path) => "Q" + path[1..];

        public static string TaskXml(string command, string arguments) => new XElement(
            "Task",
            new XElement("Actions", new XElement("Exec", new XElement("Command", command), new XElement("Arguments", arguments)))).ToString();

        public T Get<T>()
            where T : notnull => _services.GetRequiredService<T>();

        public string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts.Prepend(_root).ToArray())).FullName;

        /// <param name="root">Null for the test PC's own letter; then Media B is at Q:.</param>
        public void MediaAIsAt(string? root) => _drives = root != null
            ? new[] { Drive(root, "a", "Media A") }
            : new[] { Drive(Path.GetPathRoot(_root)!, "a", "Media A"), Drive(@"Q:\", "b", "Media B") };

        /// <summary>The app ends and is started again.</summary>
        public void Restart()
        {
            _services.Dispose();
            _services = Start();
        }

        public string Fingerprint() => string.Join('|', _drives.Select(d => d.Root + d.PartitionId));

        public IReadOnlyList<VolumeObservation> Observe() => _drives;

        public IReadOnlyList<ScheduledTaskText> Tasks() => AllTasks;

        public IReadOnlyList<UnityHistoryValue> UnityHistory() => Array.Empty<UnityHistoryValue>();

        public bool IsRunning(string program) => RunningPrograms.Contains(program);

        public IReadOnlyList<string> Running() => RunningPrograms.ToList();

        public IReadOnlyList<string> LmStudioFolders() => ModelStores.LmStudioFolders(UserProfile);

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private static VolumeObservation Drive(string at, string id, string label) => new(at)
        {
            PartitionId = $"gpt:{id}0{id}0{id}0{id}011112222333344445555",
            PartitionLength = 1_000_000,
            Serial = $"{id}0{id}0-1234",
            Label = label,
            VolumeName = "volume-" + id,
            FileSystem = "NTFS",
            TotalBytes = 1_000_000,
        };

        private ServiceProvider Start()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IVolumeObservationSource>(this);
            services.AddSingleton<IVolumeIdentityService>(new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(_root, "library"))));
            services.AddSingleton<IPathSources>(this);
            services.AddSingleton<IModelProgramProbe>(this);
            services.AddSingleton(Mock.Of<ILogService>());
            services.AddSingleton(Mock.Of<IFileTransferService>());
            services.AddSingleton<IDuplicateFinderService>(sp => new DuplicateFinderService(sp.GetRequiredService<ILogService>()));
            services.AddSingleton<IForensicsService>(sp => new ForensicsService(sp.GetRequiredService<ILogService>()));
            services.AddSingleton<IChangeProposalQueue>(sp => new ChangeProposalQueue(Path.Combine(_root, "proposals"), guard: sp.GetRequiredService<IVolumeIdentityService>()));
            return services.AddAgentContract(inApp: true).BuildServiceProvider();
        }
    }
}
