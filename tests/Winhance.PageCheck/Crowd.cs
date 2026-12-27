using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.PageCheck;

/// <summary>
/// The PC of somebody with very much of everything: 60 drives, 300 projects, a repair of 20,000 steps, a hundred projects
/// with agents. The services answer at once with made-up results, so what is seen is what the page itself does with them.
/// A page that builds controls for what is not on screen freezes the app; how many it built tells that on any PC.
/// </summary>
internal static class Crowd
{
    /// <summary>The most elements a page may have made: some screens full, whatever it lists.</summary>
    public const int MostElements = 5000;

    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly string[] None = [];

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton(Fake<IRepairBroker>.With(("get_Problem", _ => null), ("Kinds", _ => new[] { new RepairKind("patch_refs", "Change paths", true, false) }), ("Waiting", _ => Waiting()), ("Runs", _ => Runs())));
        services.AddSingleton(Fake<IStoragePlanner>.With(("MakeAsync", _ => Task.FromResult(Plan()))));
        services.AddSingleton(Fake<IAgentBoard>.With(("Read", _ => Board())));
        services.AddSingleton(Fake<IEvidenceStore>.With(("Of", _ => Receipts())));
        services.AddSingleton(Fake<IEvidenceChecks>.With(("Cost", _ => new EvidenceCost(1, 1)), ("LookAsync", a => Task.FromResult(new EvidenceDecision("reuse", null, None, None) { Reasons = ["It passed, and nothing it depends on has changed since."] }))));
        services.AddSingleton(Fake<IAgentJobBoard>.With(("Jobs", _ => Enumerable.Range(0, 200).Select(i => new AgentJobView(new AgentJobStatus("job-" + i, "storage_plan", i < 100 ? AgentJobState.Running : AgentJobState.Done, i, 1000, "files", 1) { StartedUtc = Now, EndedUtc = i < 100 ? null : Now }, null, 1)).ToList())));
        services.AddSingleton(Fake<IProjectChecks>.With(("Tools", _ => Tools()), ("Gates", _ => Gates())));
        services.AddSingleton(Fake<IFeedbackInbox>.With(("Of", _ => Feedback())));
        services.AddSingleton(Fake<IPathAudit>.With(("AuditAsync", _ => Task.FromResult<PathAuditReport?>(Audit()))));
        services.AddSingleton(Fake<IProjectInventory>.With(("Find", _ => new InventoryRoot("C:\\Games", null)), ("ScanAsync", _ => Task.FromResult(Inventory()))));
        services.AddSingleton(Fake<IAccessDiagnosis>.With(("DiagnosePath", _ => Owners()), ("LockedDrives", _ => None)));
    }

    /// <summary>60 drives, 26 of them connected, and 300 projects pinned in the temporary folder.</summary>
    public static void Fill(IServiceProvider services, string folder)
    {
        var volumes = services.GetRequiredService<IVolumeIdentityService>();
        for (var i = 0; i < 300; i++)
        {
            volumes.Pin(Directory.CreateDirectory(Path.Combine(folder, "projects", $"Project {i:000}")).FullName);
        }
    }

    /// <summary>What a person presses to see the results; the pages not named here show theirs at once.</summary>
    public static async Task UseAsync(string page, FrameworkElement paper)
    {
        var hand = new Hand(paper);
        switch (page)
        {
            case "Projects":
                await hand.PressAsync("LookAtPinned");
                break;
            case "Paths":
                await hand.PressAsync("PathsCheck");
                break;
            case "Access":
                await hand.TypeAsync("AccessTarget", @"C:\Games\Harbor\save.dat");
                await hand.PressAsync("AccessCheck");
                break;
            case "Storage":
                await hand.PressAsync("MakeStoragePlan");
                break;
            case "Toolchain":
                await hand.PressAsync("ToolchainCheck");
                break;
            case "Repairs":
                await hand.PressAsync("Show all 20000 steps");
                break;
        }

        await hand.RestAsync();
    }

    public static int Elements(DependencyObject root)
    {
        var count = 1;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            count += Elements(VisualTreeHelper.GetChild(root, i));
        }

        return count;
    }

    private static RepairPlan PlanOf(int n, int steps) => new($"plan-{n:x32}", "patch_refs", $"Fix the paths of project {n}", Enumerable.Range(0, steps).Select(i => new RepairStep("change path", $@"C:\Games\Project {n}\Settings\file {i}.json", $@"/recent/{i}: E:\Games\Project {n}", $@"/recent/{i}: C:\Games\Project {n}")).ToList(), Now, Now.AddHours(20))
    {
        Notes = ["Only these fields change, and only while they still are as shown."],
    };

    private static List<RepairReview> Waiting() => Enumerable.Range(0, 50).Select(n =>
    {
        var plan = PlanOf(n, n == 0 ? 20_000 : 30);
        return new RepairReview(new RepairProposal($"prop-{n:x20}", plan.Id, plan.Operation, plan.Title, "digest", Now, plan.ExpiresUtc) { Principal = "Claude" }, plan, new string?[plan.Steps.Count], RepairRuling.Eligible);
    }).ToList();

    private static List<RepairRun> Runs() => Enumerable.Range(0, 200).Select(n =>
    {
        var plan = PlanOf(1000 + n, n == 0 ? 20_000 : 30);
        return new RepairRun($"run-{n:x32}", RepairRunState.Done, plan, plan.Steps.Select(_ => new RepairStepRecord(RepairStepState.Verified, null, null)).ToList(), Now.AddDays(-n)) { Undo = RepairRuling.Eligible };
    }).ToList();

    private static StoragePlan Plan() => new("splan-1", StorageGoal.Inspect, [new StoragePlace("C:\\", null, 1)], Now)
    {
        Totals = new StorageTotals { Files = 8_000_000, Folders = 900_000, AllocatedBytes = 1L << 42 },
        Reasons = Enumerable.Range(0, 400).Select(i => new StorageReason(i % 2 == 0 ? StorageClass.Unknown : StorageClass.Generated, $"reason {i}: a tool makes it again from the files beside it", 1000 - i, 1L << 30, [$@"C:\Games\a\{i}", $@"C:\Games\b\{i}"])).ToList(),
        Candidates = Enumerable.Range(1, 5000).Select(i => new StorageCandidate(i, StorageCandidateKind.ExactCopy, $"film {i}.mp4", [new StorageCandidateItem($@"C:\Films\film {i}.mp4", false, 1, 1 << 30, null, Now)], 1 << 30, "Same content as the copy that is kept.") { KeptCopy = $@"D:\Films\film {i}.mp4" }).ToList(),
        Models = Enumerable.Range(0, 1000).Select(i => new StorageModel($"llama3:{i}b", "Ollama") { Bytes = 1L << 33 }).ToList(),
    };

    private static BoardState Board() => new(Now, Enumerable.Range(0, 100).Select(p => new BoardProject($"prj-{p}", $"Project {p:000}")
    {
        HasCoordinator = true,
        SeenUtc = Now,
        Agents = Enumerable.Range(0, 12).Select(a => new BoardAgent($"agent-{a}", "working") { SeenUtc = Now, TaskId = $"T-{a}", Note = "Works on the physics of the boat" }).ToList(),
        Tasks = Enumerable.Range(0, 60).Select(t => new BoardTask(new HermesTask($"T-{t}", $"A task with a title of some length {t}", string.Empty, "pending", ["T-0"]))).ToList(),
        Locks = Enumerable.Range(0, 30).Select(l => new HermesLock($"Assets/Scripts/File{l}.cs", $"agent-{l % 12}", $"T-{l}", Now.AddHours(1))).ToList(),
    }).ToList(), Enumerable.Range(0, 900).Select(f => new BoardFinding($"fnd-{f}", "silent_agent", BoardSeverity.Medium, $"prj-{f % 100}", $"Project {f % 100:000}", $"agent-{f} was not heard of for 3 hours and holds 2 locks.", "Ask it whether it still works on this.", "Are you still there?") { Agent = $"agent-{f}", SinceUtc = Now }).ToList());

    private static List<EvidenceReceipt> Receipts() => Enumerable.Range(0, 1000).Select(i => new EvidenceReceipt($"rcp-{i}", "prj-1", $"check-{i}", EvidenceOutcome.Passed, [new EvidenceInput("commit", "abc")], Now, Now.AddMinutes(-i)) { Summary = "42 tests passed." }).ToList();

    private static ToolchainReport Tools() => new(Enumerable.Range(0, 12).Select(i => new ToolFinding("tool" + i, "Tool " + i, ToolState.Ok) { Path = $@"C:\Tools\{i}\tool.exe", Version = "1.2.3" }).ToList(), [], Enumerable.Range(0, 100).Select(e => new ExportPreflight("Godot", $"Preset {e}", Enumerable.Range(0, 5).Select(c => new PreflightCheck("editor", PreflightState.Ok, "The editor is there.")).ToList())).ToList(), []);

    private static GateSummary Gates() => new(new[] { "input", "controls", "camera", "geometry", "collision", "physics", "loop" }.Select(g => new GateResult(g, GateState.Passed, 40, 0, "Every test passed.")).ToList(), new GateDecision("continue", None, None))
    {
        Replays = Enumerable.Range(0, 200).Select(i => new ReplayResult($"lap {i}", $"Replays/lap{i}.replay.json", ReplayState.Valid, "It ended as it was recorded.")).ToList(),
        Captures = Enumerable.Range(0, 100).Select(i => new PerformanceCapture($"perf/{i}.perf.json", $"run {i}", Now)).ToList(),
        Assets = new AssetReport(Enumerable.Range(0, 20_000).Select(i => new AssetRecord($"Assets/Art/picture {i}.png", "texture", 1000)).ToList(), true, null),
        Feedback = Feedback(),
    };

    private static List<FeedbackItem> Feedback() => Enumerable.Range(0, 300).Select(i => new FeedbackItem($"fb-{i}", "prj-1", $"The boat turns too slowly at quay {i}.", ["controls"], Now)).ToList();

    private static PathAuditReport Audit() => new(new KnownProject("prj-1", "Harbor", "vol-1", "Games\\Harbor"), ProjectState.Ready, null,
        Enumerable.Range(0, 3000).Select(i => new BrokenPath($"ref-{i}", "vscode", $@"C:\Users\me\AppData\Roaming\Code\{i}\settings.json", $"/recent/{i}", "moved", $@"E:\Games\Harbor\{i}", $@"C:\Games\Harbor\{i}", "Harbor is at C: now.")).ToList(),
        [], Enumerable.Range(0, 100).Select(i => new MissingAsset($"{i:x32}", "unity_guid", "unknown", [$"Assets/Main{i}.unity"], 3)).ToList(), null);

    private static ProjectInventoryResult Inventory() => new("inv-1", new InventoryRoot("C:\\Games", null), 1, Now, "t", Enumerable.Range(0, 300).Select(p => new ProjectFamily($"grp-{p}", $"Project {p}", "Unity", $"chk-{p}-0", "certain", "It is the one you pinned.",
        Enumerable.Range(0, 3).Select(c => new ProjectCheckout($"chk-{p}-{c}", $@"C:\Games\{c}\Project {p}", c == 0 ? CheckoutKind.Authoring : CheckoutKind.Clone) { Branch = "main", Commit = new string('a', 40), VolumeCertain = true }).ToList())).ToList());

    private static AccessReport Owners() => new(AccessCause.SharingViolation, "Programs have it open.", "Close them.")
    {
        Owners = Enumerable.Range(0, 300).Select(i => new LockOwner(i, 1, $"Program {i}") { CanClose = true, SameUser = true, SameSession = true }).ToList(),
    };

    /// <summary>A service of which only what a page asks is answered; everything else gives nothing.</summary>
    internal class Fake<T> : DispatchProxy
        where T : class
    {
        private readonly Dictionary<string, Func<object?[], object?>> _answers = new(StringComparer.Ordinal);

        public static T With(params (string Name, Func<object?[], object?> Answer)[] answers)
        {
            var fake = Create<T, Fake<T>>();
            foreach (var (name, answer) in answers)
            {
                ((Fake<T>)(object)fake)._answers[name] = answer;
            }

            return fake;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (_answers.TryGetValue(method!.Name, out var answer))
            {
                return answer(arguments ?? []);
            }

            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        }
    }

    /// <summary>26 connected drives; the 34 others were seen before.</summary>
    internal sealed class Drives(char home) : IVolumeObservationSource
    {
        private int _looks;

        public string Fingerprint() => _looks < 34 ? "" + _looks : "all";

        public IReadOnlyList<VolumeObservation> Observe()
        {
            _looks++;
            return Enumerable.Range('A', 26).Select(c => new VolumeObservation((char)c + ":\\")
            {
                // The drive that is not the one of the temporary folder is another one at each look, until 60 were seen.
                PartitionId = $"gpt:abc{c:x}{(c == (home == 'Z' ? 'Y' : 'Z') ? _looks : 0):x4}",
                Serial = $"{c:X4}-1C2D",
                PartitionLength = 5,
                Label = "Media " + (char)c,
                Model = "Generic USB 3.2 Enclosure",
                FileSystem = "NTFS",
                TotalBytes = 2_000_000_000_000,
                IsExternal = c != home,
                DiskNumber = c,
            }).ToList();
        }
    }

    /// <summary>The longest time the page's thread was busy with one thing.</summary>
    internal sealed class Stopwatches : IDisposable
    {
        private readonly DispatcherHooks _hooks = Dispatcher.CurrentDispatcher.Hooks;
        private readonly Dictionary<DispatcherOperation, long> _started = [];

        public Stopwatches()
        {
            _hooks.OperationStarted += Started;
            _hooks.OperationCompleted += Ended;
        }

        public TimeSpan Longest { get; private set; }

        public void Dispose()
        {
            _hooks.OperationStarted -= Started;
            _hooks.OperationCompleted -= Ended;
        }

        private void Started(object? sender, DispatcherHookEventArgs e) => _started[e.Operation] = Stopwatch.GetTimestamp();

        private void Ended(object? sender, DispatcherHookEventArgs e)
        {
            if (_started.Remove(e.Operation, out var at) && Stopwatch.GetElapsedTime(at) is var took && took > Longest)
            {
                Longest = took;
            }
        }
    }
}
