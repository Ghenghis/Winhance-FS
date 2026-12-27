using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>A made-up PC for the Evidence tests: the real services on a temporary folder, with one made-up drive under
/// the letter that folder has.</summary>
internal sealed class EvidencePc : IDisposable
{
    public const string Commit = "0123456789abcdef0123456789abcdef01234567";

    public EvidencePc()
    {
        Directory.CreateDirectory(Root);
        Attach();
        Volumes = new VolumeIdentityService(Drives, new VolumeIdentityStore(Data("drives")));
        Jobs = new AgentJobs(Data("jobs"));
        Store = new EvidenceStore(Data("evidence"), Jobs, Volumes);
        Budget = new SharedReadBudget(Data("budget"), null, null, null, null);
        Drafts = new ReleaseDrafts(Data("release"));
        Checks = new EvidenceChecks(Store, Volumes, Jobs, Budget, new IEvidenceInputSource[] { Drafts, Tools });
        Hermes = new HermesBridge(Volumes, Store);
        Handoffs = new Handoffs(Volumes, Store, Checks, Hermes, Data("handoffs"));
        Releases = new ReleaseBundles(Drafts, Volumes, Store, Checks);
        Exchange = new HandoffExchange(Handoffs, Releases, Hermes, Volumes, Checks, Data("handoffs"), Data("exchange"));
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "winhance-evidence-" + Guid.NewGuid().ToString("N"));

    public FakeDrives Drives { get; } = new();

    public FakeTools Tools { get; } = new();

    public VolumeIdentityService Volumes { get; }

    public AgentJobs Jobs { get; }

    public EvidenceStore Store { get; }

    public IReadBudget Budget { get; }

    public ReleaseDrafts Drafts { get; }

    public EvidenceChecks Checks { get; }

    public HermesBridge Hermes { get; }

    public Handoffs Handoffs { get; }

    public ReleaseBundles Releases { get; }

    public HandoffExchange Exchange { get; }

    public string Data(string name) => Path.Combine(Root, "data", name);

    public void Attach(string label = "Media A") => Drives.Set(new VolumeObservation(Path.GetPathRoot(Root)!)
    {
        PartitionId = "gpt:" + label,
        PartitionLength = 1_000_000,
        Serial = "A1B2-C3D4",
        Label = label,
        VolumeName = label,
        FileSystem = "NTFS",
        TotalBytes = 999_999,
        IsExternal = true,
        DiskNumber = 1,
    });

    /// <summary>A small game under Git, pinned.</summary>
    public KnownProject Game(string name = "Harbor Game")
    {
        Write(name, @".git\config", "[remote \"origin\"]\n\turl = https://example.com/harbor.git\n");
        Write(name, @".git\HEAD", "ref: refs/heads/main\n");
        Write(name, @".git\refs\heads\main", Commit + "\n");
        Write(name, @"Assets\Physics\Collider.cs", "class Collider { float radius = 1; }");
        Write(name, @"Assets\Physics\Player.cs", "class Player { }");
        Write(name, "README.md", "Harbor Game");
        return Volumes.Pin(Path.Combine(Root, name));
    }

    public void Write(string project, string file, string text)
    {
        var path = Path.Combine(Root, project, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A folder in the project that is a link to another place.</summary>
    public string Link(string project, string link, string target)
    {
        var path = Path.Combine(Root, project, link);
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{Path.Combine(Root, target)}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        made.WaitForExit();
        return new DirectoryInfo(path) is { Exists: true, LinkTarget: not null } ? path : throw new IOException("The link could not be made.");
    }

    /// <summary>What the project's inputs with these names are now.</summary>
    public async Task<IReadOnlyList<EvidenceInput>> Inputs(KnownProject project, params string[] names) =>
        await Checks.ReadAsync(Volumes.Locate(project.Id)!, names.Select(n => new EvidenceInput(n, string.Empty)).ToList());

    /// <summary>Runs a check that ends at once, and waits for its receipt.</summary>
    public async Task<EvidenceReceipt> Passes(KnownProject project, string check, params string[] inputs)
    {
        var run = Checks.Run(project.Id, check, await Inputs(project, inputs), (_, _) => Task.FromResult(new EvidenceResult(EvidenceOutcome.Passed, "42 tests") { Numbers = new Dictionary<string, double> { ["passed"] = 42 } }));
        await EndOf(Jobs, run.Ticket!.JobId);
        return Store.Of(project.Id).First(r => r.CheckId == check);
    }

    public static async Task<AgentJobStatus> EndOf(IAgentJobs jobs, string id)
    {
        await Until(() => jobs.Status(id) is { EndedUtc: not null });
        return jobs.Status(id)!;
    }

    public static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1500; i++)
        {
            if (done())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException();
    }

    public void Dispose()
    {
        Jobs.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A worker lets go of its last file; it is in the temporary folder.
        }
    }
}

internal sealed class FakeDrives : IVolumeObservationSource
{
    private VolumeObservation[] _now = Array.Empty<VolumeObservation>();
    private int _version;

    public void Set(params VolumeObservation[] now)
    {
        _now = now;
        _version++;
    }

    public string Fingerprint() => _version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public IReadOnlyList<VolumeObservation> Observe() => _now;
}

/// <summary>Tells the version of a made-up engine.</summary>
internal sealed class FakeTools : IEvidenceInputSource
{
    public string? Unity { get; set; } = "6000.0.1f1";

    public bool Reads(string name) => name == "tool:unity";

    public string? Read(ProjectLocation at, string name) => Unity;
}
