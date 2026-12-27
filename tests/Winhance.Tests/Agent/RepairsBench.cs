using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Repairs;

/// <summary>
/// Everything repairs need, in one temporary folder: two made-up drives (folders <c>A</c> and <c>B</c>) and the PC's own
/// letter, a data folder, a clock and a Recycle Bin that is a folder. A new <see cref="Broker"/> is the app started again.
/// </summary>
internal sealed class RepairsBench : IDisposable, IVolumeObservationSource
{
    private readonly Dictionary<string, VolumeObservation> _attached = new(StringComparer.Ordinal);
    private int _looks;

    public RepairsBench()
    {
        Root = Path.Combine(Path.GetTempPath(), "winhance-repairs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DriveA);
        Directory.CreateDirectory(DriveB);
        Attach("A", DriveA);
        Attach("B", DriveB);
        Attach("PC", Path.GetPathRoot(Root)!);
        Volumes = new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(Root, "library")));
        Plans = new RepairPlanStore(Path.Combine(Data, "plans"), () => Now);
        Queue = new RepairQueue(Plans, Volumes, Path.Combine(Data, "repairs"), () => Now, Off.Contains);
        Planner = new CopyPlanner(Volumes, Plans, Copies, _ => Free);
        Evidence = new EvidenceStore(Path.Combine(Data, "evidence"));
        Proposals = new ChangeProposalQueue(Path.Combine(Root, "proposals"), () => Now);
        var transfers = new Mock<IFileTransferService>();
        transfers.Setup(t => t.RecycleAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns((IReadOnlyList<string> paths, CancellationToken _) =>
        {
            Directory.CreateDirectory(Bin);
            foreach (var path in paths)
            {
                Recycled.Add(path);
                Directory.Move(path, Path.Combine(Bin, Guid.NewGuid().ToString("N")));
            }

            return Task.FromResult(new RecycleResult(paths, Array.Empty<string>(), null));
        });
        Runtimes = new FakeRuntimes();
        Copy = new CopyVerifiedOperation(Volumes, transfers.Object, Runtimes, Evidence, Seal, folder: Copies, chunkBytes: 64 * 1024, freeBytes: _ => Free);
        Models = new ModelRelocation(Copy, Runtimes, Proposals, () => Now);
    }

    public string Root { get; }

    public string DriveA => Path.Combine(Root, "A") + "\\";

    public string DriveB => Path.Combine(Root, "B") + "\\";

    public string Data => Path.Combine(Root, "data");

    public string Copies => Path.Combine(Data, "copies");

    public string RunsFolder => Path.Combine(Data, "runs");

    public string Bin => Path.Combine(Root, "bin");

    public DateTime Now { get; set; } = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    public string User { get; set; } = "me";

    public long Free { get; set; } = 1L << 40;

    /// <summary>Gets the operations turned off on this PC.</summary>
    public HashSet<string> Off { get; } = new(StringComparer.Ordinal);

    public RepairSeal Seal { get; set; } = new(new byte[] { 1, 2, 3 });

    public VolumeIdentityService Volumes { get; }

    public RepairPlanStore Plans { get; }

    public RepairQueue Queue { get; }

    public CopyPlanner Planner { get; }

    public EvidenceStore Evidence { get; }

    public ChangeProposalQueue Proposals { get; }

    public List<string> Recycled { get; } = new();

    public FakeRuntimes Runtimes { get; }

    public CopyVerifiedOperation Copy { get; }

    public ModelRelocation Models { get; }

    public string Id(string drive) => Volumes.Current().Volumes.Single(v => v.Label == "Media " + drive).Id;

    public int Generation(string drive) => Volumes.Current().Volumes.Single(v => v.Label == "Media " + drive).Generation;

    public void Attach(string drive, string at, string? identity = null)
    {
        identity ??= drive;
        _attached[drive] = new VolumeObservation(at)
        {
            PartitionId = "gpt:" + string.Concat(Enumerable.Repeat(((int)identity[0]).ToString("x"), 8)) + "11112222",
            PartitionLength = 1_000_000,
            Serial = $"{(int)identity[0]:X4}-1C2D",
            Label = "Media " + identity,
            VolumeName = $"volume-{drive}-{identity}",
            FileSystem = "NTFS",
            TotalBytes = 1_000_000,
        };
        _looks++;
    }

    public void Detach(string drive)
    {
        _attached.Remove(drive);
        _looks++;
    }

    public string Fingerprint() => _looks.ToString();

    public IReadOnlyList<VolumeObservation> Observe() => _attached.Values.ToList();

    /// <summary>The app, started (again), with the copy operation and these.</summary>
    public RepairBroker Broker(params IRepairOperation[] operations) => new(Queue, Plans, Volumes, operations.Append(Copy), Seal, root: Data, clock: () => Now, user: () => User, isOff: Off.Contains);

    /// <summary>A plan of <paramref name="operation"/> on drive A, queued.</summary>
    public RepairProposal Propose(string operation, params RepairStep[] steps)
    {
        var plan = Plans.Save(operation, "Test plan", steps, p => p with { Volumes = new Dictionary<string, int> { [Id("A")] = Generation("A") } });
        return Propose(plan);
    }

    public RepairProposal Propose(RepairPlan plan) => Queue.Propose("r-" + plan.Id, plan.Id, plan.Operation, plan.Principal).Proposal ?? throw new InvalidOperationException("Not queued");

    /// <summary>Approves a proposal as it is shown and runs it.</summary>
    public async Task<RepairOutcome> ApproveAndRun(RepairBroker broker, RepairProposal proposal, CancellationToken cancellationToken = default)
    {
        var review = broker.Waiting().Single(r => r.Proposal.Id == proposal.Id);
        var (approval, ruling) = broker.Approve(proposal.Id, RepairPlanStore.Digest(review.Plan!));
        return approval == null ? new RepairOutcome(ruling, null) : await broker.RunAsync(approval, cancellationToken);
    }

    /// <summary>Takes the end off the journal, from the last line of a kind on: what a crash there leaves.</summary>
    public void CrashAfter(string kind)
    {
        var file = Directory.GetFiles(RunsFolder, "run-*.jsonl").Single();
        var lines = File.ReadAllLines(file).ToList();
        lines.RemoveRange(lines.FindLastIndex(l => l.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal)) + 1, lines.Count - lines.FindLastIndex(l => l.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal)) - 1);
        File.WriteAllText(file, string.Concat(lines.Select(l => l + "\n")));
    }

    public static string Write(string path, int bytes, int seed = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    public static void Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        made.WaitForExit();
        if (made.ExitCode != 0)
        {
            throw new IOException("The junction could not be made.");
        }
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            // The links themselves, and never through one: a test may have made one to a place that is not its own.
            var folders = new Stack<string>(new[] { Root });
            while (folders.TryPop(out var folder))
            {
                foreach (var inside in new DirectoryInfo(folder).GetDirectories("*", new EnumerationOptions { AttributesToSkip = 0 }))
                {
                    if (inside.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        inside.Delete();
                    }
                    else
                    {
                        folders.Push(inside.FullName);
                    }
                }
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal sealed class FakeRuntimes : IModelRuntimes
    {
        public List<string> Now { get; } = new();

        public IReadOnlyList<string> Running(string store) => Now;
    }
}

/// <summary>A repair that sets words in memory: <c>Data["name"]</c> from Before to After.</summary>
internal sealed class WordOperation(string name, bool onByDefault = true) : IRepairOperation
{
    public Dictionary<string, string> Words { get; } = new(StringComparer.Ordinal);

    public List<string> Ran { get; } = new();

    /// <summary>Gets or sets what happens while a step is made.</summary>
    public Action<RepairStep>? During { get; set; }

    public string Name => name;

    public string Title => "Set " + name;

    public bool OnByDefault => onByDefault;

    public static RepairStep Step(string word, string before, string after, string? path = null) => new("set word", word, before, after)
    {
        Data = path == null ? new Dictionary<string, string> { ["name"] = word } : new Dictionary<string, string> { ["name"] = word, ["path"] = path },
    };

    public string? Check(RepairPlan plan, RepairStep step) => Words.GetValueOrDefault(step.Target) == step.Before ? null : $"{step.Target} is not {step.Before} any more.";

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        Ran.Add(step.Target);
        During?.Invoke(step);
        Words[step.Target] = step.After!;
        return Task.FromResult(new RepairStepResult(true) { Undo = new Dictionary<string, string> { ["was"] = step.Before! } });
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken)
    {
        if (Words.GetValueOrDefault(step.Target) != step.After)
        {
            return Task.FromResult(RepairStepResult.Refused($"{step.Target} was changed since."));
        }

        Words[step.Target] = done.Undo["was"];
        return Task.FromResult(RepairStepResult.Done);
    }
}

/// <summary>A long repair that moves a file: it copies it and removes the original. Removing twice would be a loss.</summary>
internal sealed class MovingOperation : ILongRepairOperation
{
    public event EventHandler<RepairProgress>? Progress;

    public int Removals { get; private set; }

    public int Checks { get; private set; }

    public string Name => "guard_backup";

    public string Title => "Move a file";

    public bool OnByDefault => true;

    public string? Check(RepairPlan plan, RepairStep step) => File.Exists(step.Before) ? null : "The original is gone.";

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        Progress?.Invoke(this, new RepairProgress(plan.Id, 1, 1, step.Target));
        File.Copy(step.Before!, step.After!);
        File.Delete(step.Before!);
        Removals++;
        return Task.FromResult(RepairStepResult.Done);
    }

    public Task<RepairStepResult> VerifyAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken)
    {
        Checks++;
        return Task.FromResult(File.Exists(step.After) ? RepairStepResult.Done : RepairStepResult.Refused("The copy is not there."));
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) => Task.FromResult(RepairStepResult.Refused("Not in this test."));

    public RepairDetails Details(RepairPlan plan, RepairStep step) => new(null, Array.Empty<string>());
}
