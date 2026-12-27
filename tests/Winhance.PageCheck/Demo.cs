using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.WPF.Features.Common.Services;
using Winhance.WPF.Features.FileManager.Agent;

namespace Winhance.PageCheck;

/// <summary>The made-up PC the pages are shown on: its drives and apps, and what a busy week leaves in the library.</summary>
internal static class Demo
{
    /// <summary>Gets or sets a value indicating whether the pictures are for the guide: names that read well, not ones that are hard on the pages.</summary>
    public static bool IsForGuide { get; set; }

    private static string Long => IsForGuide ? "Lighthouse" : "A project with a really long folder name that nobody would type twice";

    public static void Register(IServiceCollection services, bool busy, string folder)
    {
        services.AddSingleton<IVolumeObservationSource>(new Drives(busy));
        services.AddSingleton<IUsbLinkSource, SlowLink>();
        services.AddSingleton<IPathSources>(new Apps(Path.Combine(folder, "home")));
        services.AddSingleton<IServerProgram>(new Servers(busy));
        if (busy)
        {
            services.AddSingleton<IStorageSignalSource, Signals>();
            services.AddSingleton<ILockOwners, Owners>();
        }
    }

    /// <summary>Two projects, one of them a small game with results, replays, measurements, a coordinator and rubbish, and
    /// what other programs and assistants left for the user to decide.</summary>
    public static async Task FillAsync(IServiceProvider services, string folder)
    {
        var volumes = services.GetRequiredService<IVolumeIdentityService>();
        var drives = (Drives)services.GetRequiredService<IVolumeObservationSource>();
        var projects = Path.Combine(folder, "projects");
        var game = Path.Combine(projects, "Harbor Game");
        Game(game);
        Write(Path.Combine(projects, Long, "project.godot"), "config_version=5\n[application]\nconfig/name=\"Lighthouse\"\n");
        Agents(game, Path.Combine(projects, Long));
        var copies = Copies(game, folder);

        // The drive was at W: before, and an editor still names the folder there.
        drives.Home = "W:\\";
        _ = volumes.Current();
        drives.Home = "C:\\";
        var harbor = volumes.Pin(game);
        volumes.Pin(Path.Combine(projects, Long));
        if (!IsForGuide)
        {
            copies.ForEach(c => volumes.Pin(c));
        }

        var old = "W:" + game[2..].Replace("\\", "\\\\");
        Write(Path.Combine(folder, "home", "Roaming", "Code", "User", "settings.json"), $"{{\"terminal.integrated.cwd\":\"{old}\",\"files.dialog.defaultPath\":\"{old}\\\\Assets\"}}");

        Assistants(Path.Combine(folder, "home"));

        services.GetRequiredService<IPathAliases>().Set("harbor", game);
        var setups = services.GetRequiredService<IProjectSetups>();
        setups.Save(setups.Of(harbor.Id) with { AppExe = Path.Combine(game, "build", "Harbor.exe") });
        var checks = services.GetRequiredService<IProjectChecks>();
        await Task.Run(() => (checks.Tools(harbor.Id), checks.Gates(harbor.Id)));
        var feedback = services.GetRequiredService<IFeedbackInbox>();
        feedback.Add(harbor.Id, "The boat turns too slowly at the quay, and the camera cuts through the crane when it follows.", ["controls", "camera"], []);

        // One copy is done and can be undone, one waits; an assistant asks for the third.
        var planner = services.GetRequiredService<ICopyPlanner>();
        var queue = services.GetRequiredService<IRepairQueue>();
        var broker = services.GetRequiredService<IRepairBroker>();
        broker.Allow(RepairOperations.CopyVerified, true);
        var first = planner.PlanCopy(Path.Combine(game, "Assets"), Path.Combine(folder, "backup"));
        queue.ProposeFromApp(first.Id, first.Operation);
        var waiting = broker.Waiting().Single();
        if (broker.Approve(waiting.Proposal.Id, waiting.Proposal.PlanDigest) is not { Approval: { } approval })
        {
            throw new InvalidOperationException("The demo copy was not approved: " + waiting.Ruling.Reason);
        }

        await broker.RunAsync(approval);
        var second = planner.PlanCopy(game, Path.Combine(folder, "second backup"));
        queue.ProposeFromApp(second.Id, second.Operation);
        var asked = planner.PlanCopy(Path.Combine(game, "Replays"), Path.Combine(folder, "backup"), "Claude Code");
        queue.Propose("demo-1", asked.Id, asked.Operation, "Claude Code");
    }

    /// <summary>What a person would do on a page.</summary>
    public static async Task UseAsync(string page, FrameworkElement paper, string folder, IServiceProvider services)
    {
        var hand = new Hand(paper);
        switch (page)
        {
            case "Assistants":
                await hand.PressAsync("AssistantsLook");
                if (!services.GetRequiredService<IAssistantConnections>().Look().Assistants.Single(a => a.Id == "codex").IsWaiting)
                {
                    await hand.PressAsync("Connect Codex");
                }

                break;
            case "Projects":
                if (IsForGuide)
                {
                    var model = services.GetServices<IAgentPage>().OfType<ProjectsPage>().Single().CreateView().DataContext as ProjectsViewModel;
                    model!.PickFolder = () => folder;
                    await model.ChooseCommand.ExecuteAsync(null);
                }
                else
                {
                    await hand.ChooseAsync("PinnedProjects", "Harbor");
                    await hand.PressAsync("LookAtPinned");
                }

                break;
            case "Paths":
                await hand.ChooseAsync("PathsProject", "Harbor");
                await hand.PressAsync("PathsCheck");
                break;
            case "Access":
                var held = Path.Combine(folder, "projects", "Harbor Game", "Assets", "Art", Owners.Held);
                await File.WriteAllTextAsync(held, "held");
                using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    await hand.TypeAsync("AccessTarget", held);
                    await hand.PressAsync("AccessCheck");
                }

                break;
            case "Storage":
                await hand.ChooseAsync("StoragePlace", "Harbor");
                await hand.PressAsync("MakeStoragePlan");
                break;
            case "Toolchain":
                await hand.ChooseAsync("ToolchainProject", "Harbor");
                await hand.PressAsync("ToolchainCheck");
                break;
            case "Evidence":
                var project = services.GetRequiredService<IVolumeIdentityService>().Current().Projects.Single(p => p.Name.StartsWith("Harbor", StringComparison.Ordinal)).Id;
                var exchange = services.GetRequiredService<IHandoffExchange>();
                exchange.Import(Path.GetDirectoryName(await exchange.ExportAsync(project, Directory.CreateDirectory(Path.Combine(folder, "share")).FullName))!);
                await hand.ChooseAsync("EvidenceProject", "Harbor");
                await hand.PressAsync(LocalizationManager.Instance["FM_Evidence_Refresh"]);
                await hand.PressAsync(LocalizationManager.Instance["FM_Evidence_Preview"]);
                break;
            case "Board":
                // The page reads the board again by itself while it is shown; here that is not waited for.
                await services.GetServices<IAgentPage>().OfType<BoardPage>().Single().ShownAsync();
                break;
        }

        await hand.OpenAllAsync();
    }

    /// <summary>Six assistants, each with something else to say about its connection.</summary>
    private static void Assistants(string home)
    {
        static string Json(string servers) => "{\n  \"mcpServers\": {\n    " + servers + "\n  }\n}\n";
        static string Ours(string program) => $"\"winhance-fs\": {{ \"command\": \"{program.Replace("\\", "\\\\")}\", \"args\": [] }}";
        Write(Path.Combine(home, ".claude.json"), Json(Ours(Servers.Current)));
        Write(Path.Combine(home, "Roaming", "Claude", "claude_desktop_config.json"), Json(Ours(Servers.Current) + ","));
        Write(Path.Combine(home, ".cursor", "mcp.json"), Json("\"github\": { \"command\": \"cmd\" }, \"browser\": { \"command\": \"cmd\", \"args\": [\"C:\\\\gone\\\\server.mjs\"] }, \"docs\": { \"url\": \"https://example.com/mcp\" }, " + Ours(Servers.Older)));
        Write(Path.Combine(home, ".codeium", "windsurf", "mcp_config.json"), Json(Ours("W" + Servers.Current[1..])));
        Write(Path.Combine(home, ".codex", "config.toml"), "model = \"best\"\n");
        Write(Path.Combine(home, ".config", "kilo", "kilo.jsonc"), "{ }\n");
    }

    /// <summary>Makes a real repository of the game and two more copies of it, one with work that is nowhere else. Without Git on
    /// this PC the game keeps its made-up one, and there are no copies.</summary>
    private static List<string> Copies(string game, string folder)
    {
        var (old, spare) = (Path.Combine(folder, "old", "Old harbor"), Path.Combine(folder, "spare", "Spare harbor"));
        Write(Path.Combine(game, ".gitignore"), "/Library/\n/obj/\n/build/\n/.hermes3d_orchestrator/\n");
        Directory.Move(Path.Combine(game, ".git"), Path.Combine(folder, "made-up.git"));
        if (!Git(game, "init", "-q", "-b", "main"))
        {
            Directory.Move(Path.Combine(folder, "made-up.git"), Path.Combine(game, ".git"));
            return [];
        }

        Directory.Delete(Path.Combine(folder, "made-up.git"), true);
        Git(game, "add", "-A");
        Git(game, "commit", "-q", "-m", "The quay and the crane");
        Git(game, "update-ref", "refs/remotes/origin/main", "HEAD");
        foreach (var copy in new[] { old, spare })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            Git(folder, "clone", "-q", "--no-hardlinks", game, copy); // else both share their files on the disk, and are one copy
        }

        foreach (var (name, what) in new[] { ("Tide", "Tide that follows the moon"), ("Fog", "Fog in the morning") })
        {
            Write(Path.Combine(old, "Assets", "Scripts", name + ".cs"), $"public class {name} {{ }}");
            Git(old, "add", "-A");
            Git(old, "commit", "-q", "-m", what);
        }

        foreach (var place in new[] { game, old, spare })
        {
            Git(place, "config", "remote.origin.url", "https://example.com/harbor.git");
            Git(place, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        }

        return [old, spare];
    }

    /// <summary>Runs Git for the made-up projects, without this PC's own settings. False when it is not there or did not work.</summary>
    private static bool Git(string folder, params string[] words)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var word in new[] { "-c", "user.name=Demo", "-c", "user.email=demo@example.com", "-c", "core.autocrlf=false", "-c", "gc.auto=0" }.Concat(words))
        {
            start.ArgumentList.Add(word);
        }

        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        try
        {
            using var git = System.Diagnostics.Process.Start(start)!;
            git.OutputDataReceived += (_, _) => { };
            git.BeginOutputReadLine();
            var said = git.StandardError.ReadToEnd();
            git.WaitForExit();
            return git.ExitCode == 0 ? true : throw new InvalidOperationException($"git {words[0]}: {said}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void Game(string game)
    {
        var tested = DateTime.UtcNow.AddHours(-3);
        void File(string name, string text, int hoursAgo = 5) => Write(Path.Combine(game, name), text, DateTime.UtcNow.AddHours(-hoursAgo));
        File(@".git\config", "[remote \"origin\"]\n\turl = https://example.com/harbor.git\n");
        File(@".git\HEAD", "ref: refs/heads/main\n");
        File(@".git\refs\heads\main", "0123456789abcdef0123456789abcdef01234567\n");
        File(@"ProjectSettings\ProjectVersion.txt", "m_EditorVersion: 2022.3.10f1\nm_EditorVersionWithRevision: 2022.3.10f1 (ff3792e53c62)\n");
        File(@"ProjectSettings\ProjectSettings.asset", "PlayerSettings:\n  productName: Harbor\n  productGUID: 0123456789abcdef0123456789abcdef\n");
        File(".nvmrc", "20.11.0\n");
        File("package.json", "{ \"name\": \"harbor\" }");
        foreach (var part in new[] { "Controls", "Camera", "Input", "Geometry", "Collision", "Physics", "GameLoop" })
        {
            File($@"Assets\Scripts\{part}Rig.cs", $"public class {part}Rig {{ }}", part == "Camera" ? 1 : 5);
            File($@"Assets\Tests\{part}Tests.cs", $"public class {part}Tests {{ {part}Rig r; }}");
        }

        File(
            @"TestResults\results.xml",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<test-run id=\"2\" end-time=\"{tested:yyyy-MM-dd HH:mm:ss}Z\"><test-suite type=\"Assembly\" name=\"Game.Tests\">"
            + string.Concat(new[] { "Controls", "Camera", "Input", "Geometry", "!Collision", "Physics" }.Select(g => $"<test-case fullname=\"{g.TrimStart('!')}Tests.Works\" classname=\"{g.TrimStart('!')}Tests\" methodname=\"Works\" result=\"{(g[0] == '!' ? "Failed" : "Passed")}\" />"))
            + "</test-suite></test-run>",
            3);
        foreach (var (name, end) in new[] { ("harbor-lap", "end-1"), ("quay-turn", "end-2") })
        {
            File($@"Replays\{name}.replay.json", $"{{ \"name\": \"{name}\", \"engine\": \"Unity 2022.3.10f1\", \"build\": \"b12\", \"seed\": 42, \"stepMs\": 16.6, \"controllers\": [\"ControlsRig\"], \"gates\": [\"controls\"], \"endState\": \"end-1\", \"samples\": [\"{name}.png\"], \"inputs\": [ {{ \"t\": 0, \"a\": \"move\", \"v\": 1 }}, {{ \"t\": 480, \"a\": \"jump\" }} ], \"played\": {{ \"endState\": \"{end}\", \"atUtc\": \"{tested:yyyy-MM-ddTHH:mm:ssZ}\" }} }}", 3);
        }

        foreach (var (name, frame, hours) in new[] { ("before", 8, 4), ("after", 11, 3) })
        {
            File($@"perf\{name}.perf.json", $"{{ \"capturedUtc\": \"{DateTime.UtcNow.AddHours(-hours):yyyy-MM-ddTHH:mm:ssZ}\", \"machine\": {{ \"gpu\": \"RTX 3090 Ti\" }}, \"route\": \"harbor\", \"peakMemoryMb\": {frame * 100}, \"stallsMs\": [5], \"frameTimesMs\": [{string.Join(',', Enumerable.Repeat(frame, 300))}] }}", hours);
        }

        File(@"build\Harbor.exe", "not a real program", 4);
        File(@"obj\cache.bin", "built");
        var picture = new byte[3_000_000];
        new Random(7).NextBytes(picture);
        foreach (var name in new[] { @"Assets\Art\quay.png", @"Assets\Art\quay copy.png", @"Library\Artifacts\hull.png" })
        {
            File(name, string.Empty);
            System.IO.File.WriteAllBytes(Path.Combine(game, name), picture);
            File(name + ".meta", "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n");
        }

    }

    /// <summary>What coding agents left in HermesProof's folders: one went silent with its locks, another waits for it, and in
    /// the second project the evidence was changed.</summary>
    private static void Agents(string game, string other)
    {
        static string At(double minutesAgo) => DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        static void Put(string project, string name, string text) => Write(Path.Combine(project, ".hermes3d_orchestrator", name), text);
        static void Agent(string project, string name, string status, double seen, string task, string waits, string note) =>
            Put(project, $@"presence\{name}.json", $"{{\"owner\":\"{name}\",\"status\":\"{status}\",\"task_id\":\"{task}\",\"waiting_on\":\"{waits}\",\"note\":\"{note}\",\"updated_utc\":\"{At(seen)}\",\"expires_utc\":\"{At(seen - 2)}\"}}");
        static void Lock(string project, string id, string file, string owner, string task, double beat, double left) =>
            Put(project, $@"locks\{id}.lockdir\metadata.json", $"{{\"lock_id\":\"{id}\",\"file\":\"{file}\",\"owner\":\"{owner}\",\"task_id\":\"{task}\",\"heartbeat_utc\":\"{At(beat)}\",\"expires_utc\":\"{At(-left)}\"}}");

        Agent(game, "codex", "working", 48, "WF-ART", string.Empty, "Painting the quay wall and the bollards");
        Agent(game, "claude-physics", "waiting", 1, "WF-PHYS", "WF-ART", "Needs the new hull before the collision can be tried");
        Agent(game, "kilo", "idle", 4000, string.Empty, string.Empty, string.Empty);
        Put(game, @"tasks\WF-ART.json", $"{{\"id\":\"WF-ART\",\"owner\":\"codex\",\"title\":\"Paint the quay\",\"status\":\"claimed\",\"heartbeat_utc\":\"{At(48)}\"}}");
        Put(game, @"tasks\claimed\WF-PHYS.json", $"{{\"task_schema_version\":1,\"task_id\":\"WF-PHYS\",\"title\":\"Collision at the crane\",\"claimed_by\":\"claude-physics\",\"heartbeat_utc\":\"{At(1)}\",\"ttl_minutes\":120,\"depends_on\":[\"WF-ART\"]}}");
        Put(game, @"tasks\pending\WF-SOUND.json", "{\"task_schema_version\":1,\"task_id\":\"WF-SOUND\",\"title\":\"Water sounds that follow the speed of the boat and the depth of the harbour basin\"}");
        Put(game, @"tasks\blocked\WF-CRANE.json", "{\"task_schema_version\":1,\"task_id\":\"WF-CRANE\",\"title\":\"Move the crane\",\"claimed_by\":\"kilo\",\"blocked_reason\":\"No licence for the model yet\"}");
        Lock(game, "0a", "Assets/Art", "codex", "WF-ART", 48, 42);
        Lock(game, "0b", "Assets/Scripts/CollisionRigWithAVeryLongNameThatNobodyWouldShorten.cs", "claude-physics", "WF-PHYS", 1, 89);
        Lock(game, "0c", "docs/crane.md", "kilo", "WF-CRANE", 200, -110);
        Put(game, @"handoffs\handoff_7a.json", $"{{\"id\":\"handoff_7a\",\"status\":\"requested\",\"requester\":\"claude-physics\",\"current_owner\":\"codex\",\"files\":[\"Assets/Art\"],\"requested_utc\":\"{At(44)}\"}}");
        Put(game, @"bug_tickets\boat-sinks.json", $"{{\"ticket_schema_version\":1,\"ticket_id\":\"boat-sinks\",\"title\":\"The boat sinks when it touches the pier at full speed\",\"severity\":\"high\",\"status\":\"open\",\"release_blocker\":true,\"updated_utc\":\"{At(90)}\"}}");

        Agent(other, "windsurf", "testing", 3, "WF-LONG", string.Empty, string.Empty);
        Put(other, @"tasks\pending\WF-HALF.json", "{\"task_id\":\"WF-HA");
        Put(other, @"evidence\ledger.ndjson", "{\"id\":\"ev_1\",\"summary\":\"changed later\",\"prev_hash\":null,\"entry_hash\":\"00\"}\n");
    }

    private static void Write(string path, string text, DateTime? changedUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (changedUtc is { } at)
        {
            File.SetLastWriteTimeUtc(path, at);
        }
    }

    private sealed class Drives(bool busy) : IVolumeObservationSource
    {
        /// <summary>Gets or sets where the drive the temporary folder is on seems to be.</summary>
        public string Home { get; set; } = "C:\\";

        public string Fingerprint() => Home;

        public IReadOnlyList<VolumeObservation> Observe() => busy
            ? [Drive(Home, "ab12", "Work SSD", 0), Drive("Q:\\", "ef56", "Archive", 1), Drive("R:\\", "ef56", "Archive", 2) with { VolumeName = "copy" }, Drive("S:\\", "77aa", string.Empty, 3)]
            : [Drive(Home, "ab12", "Windows", 0)];

        private static VolumeObservation Drive(string at, string id, string label, int disk) => new(at)
        {
            PartitionId = "gpt:" + id,
            Serial = id.ToUpperInvariant() + "-1C2D",
            PartitionLength = 5,
            Label = label,
            VolumeName = id,
            Model = disk > 0 ? "USB 3.2 Enclosure" : "NVMe SSD",
            FileSystem = disk > 0 ? "exFAT" : "NTFS",
            TotalBytes = 2_000_000_000_000,
            FreeBytes = 140_000_000_000,
            IsExternal = disk > 0,
            DiskNumber = disk,
        };
    }

    /// <summary>What Windows logged: one drive had to try again a few times, and one has errors.</summary>
    private sealed class Signals : IStorageSignalSource
    {
        private static readonly DateTime Now = DateTime.UtcNow;

        public IReadOnlyList<AttachedDisk> Disks() => Enumerable.Range(0, 4).Select(n => new AttachedDisk(n, Device(n), Now.AddHours(-9), $@"\Device\RaidPort{n}")).ToList();

        public IReadOnlyList<StorageEvent> Events(DateTime sinceUtc) =>
        [
            .. Enumerable.Range(1, 3).Select(n => new StorageEvent(Now.AddMinutes(-70 * n), StorageSignal.Retry, Device(1), null)),
            .. Enumerable.Range(1, 6).Select(n => new StorageEvent(Now.AddMinutes(-25 * n), StorageSignal.Error, Device(3), null)),
        ];

        public string? DeviceOf(string root) => null;

        private static string Device(int disk) => $@"\Device\Harddisk{disk}\DR{disk}";
    }

    /// <summary>Blender has a file of the game open.</summary>
    private sealed class Owners : ILockOwners
    {
        public const string Held = "dock.blend";

        private static readonly long Started = DateTime.UtcNow.AddMinutes(-95).ToFileTimeUtc();

        public LockLook Of(IReadOnlyList<string> files, TimeSpan whichFiles, CancellationToken cancellationToken = default) =>
            new(files.Where(f => f.EndsWith(Held, StringComparison.OrdinalIgnoreCase)).Select(f => new LockOwner(4312, Started, "Blender") { Program = "blender.exe", Kind = LockOwnerKind.App, SameUser = true, SameSession = true, CanClose = true, Windows = 1, Files = [f] }).ToList(), true);

        public long? StartOf(int processId) => processId == 4312 ? Started : null;
    }

    private sealed class SlowLink : IUsbLinkSource
    {
        public UsbLinkReading Read(int diskNumber) => new(true) { Speed = 2, Flags = 10, Hubs = [new UsbHubStep("a", "Root hub", 1, true), new UsbHubStep("b", "Desk hub", 2, false)] };
    }

    /// <summary>The apps' settings and tasks of the made-up PC: a nightly backup still goes to W:.</summary>
    private sealed class Apps(string home) : IPathSources
    {
        public string AppData => Path.Combine(home, "Roaming");

        public string LocalAppData => Path.Combine(home, "Local");

        public string UserProfile => home;

        public IReadOnlyList<string> ShortcutFolders => [];

        public bool SeesAllTasks => false;

        public IReadOnlyList<ScheduledTaskText> Tasks() => [];

        public IReadOnlyList<UnityHistoryValue> UnityHistory() => [];

        public bool IsRunning(string program) => program is "claude" or "Cursor";
    }

    /// <summary>Two copies of the MCP server, one from an earlier version.</summary>
    private sealed class Servers(bool busy) : IServerProgram
    {
        public const string Current = @"C:\Tools for assistants\Winhance-FS-MCP\Winhance-FS-MCP.exe";
        public const string Older = @"C:\Tools for assistants\Winhance-FS-MCP 2.2\Winhance-FS-MCP.exe";

        public string AppVersion => "2.4.0";

        public bool IsPackaged => false;

        public string? BesideApp() => busy ? Current : null;

        public string? VersionOf(string file) => file switch
        {
            Current => "2.4.0",
            Older => "2.2.0",
            _ => null,
        };
    }
}

/// <summary>The check keeps no log.</summary>
internal sealed class NoLog : ILogService
{
    public event EventHandler<LogMessageEventArgs>? LogMessageGenerated
    {
        add { }
        remove { }
    }

    public void StartLog()
    {
    }

    public void StopLog()
    {
    }

    public void LogInformation(string message)
    {
    }

    public void LogWarning(string message) => Console.WriteLine("log: " + message);

    public void LogError(string message, Exception? exception = null) => Console.WriteLine($"log: {message} {exception?.Message}");

    public void LogSuccess(string message)
    {
    }

    public string GetLogPath() => string.Empty;

    public void Log(LogLevel level, string message, Exception? exception = null)
    {
    }

    public Task LogPerformanceAsync(string operation, TimeSpan duration, string? source = null) => Task.CompletedTask;
}
