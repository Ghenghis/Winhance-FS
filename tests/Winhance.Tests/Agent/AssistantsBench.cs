using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.AgentApp.Assistants;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Assistants;

/// <summary>
/// A made-up PC in one temporary folder: a home for the assistants' settings, drives, running programs, and server
/// programs that are only names with a version. The settings of the real assistants on this PC are never looked at.
/// </summary>
internal sealed class AssistantsBench : IPathSources, IVolumeObservationSource, IServerProgram, IDisposable
{
    public const string Server = @"X:\Tools\Winhance-FS-MCP.exe";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-assistants-" + Guid.NewGuid().ToString("N"));
    private IReadOnlyList<VolumeObservation> _attached = Array.Empty<VolumeObservation>();
    private int _looks;

    public AssistantsBench()
    {
        Directory.CreateDirectory(UserProfile);
        Directory.CreateDirectory(LocalAppData);
        Attach(Drive(Path.GetPathRoot(_root)!, "aaaa", "Windows"));
        Volumes = new VolumeIdentityService(this, new VolumeIdentityStore(In("library")));
        Plans = new RepairPlanStore(In("data", "plans"));
        Queue = new RepairQueue(Plans, Volumes, In("data", "repairs"));
        Connections = new AssistantConnections(this, Volumes, Plans, Queue, this, In("data", "assistants"));
        Broker = new RepairBroker(Queue, Plans, Volumes, new[] { new ConnectClientOperation(Connections) }, new RepairSeal(new byte[] { 1, 2, 3 }), root: In("data"), user: () => "me");
    }

    public string AppData => In("home", "AppData", "Roaming");

    public string LocalAppData => In("home", "AppData", "Local");

    public string UserProfile => In("home");

    public IReadOnlyList<string> ShortcutFolders => Array.Empty<string>();

    public bool SeesAllTasks => true;

    public string AppVersion => "2.4.0";

    public bool IsPackaged { get; set; }

    /// <summary>Gets the server programs there are, with their versions.</summary>
    public Dictionary<string, string> Servers { get; } = new(StringComparer.OrdinalIgnoreCase) { [Server] = "2.4.0" };

    public string? Beside { get; set; } = Server;

    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public VolumeIdentityService Volumes { get; }

    public RepairPlanStore Plans { get; }

    public RepairQueue Queue { get; }

    public AssistantConnections Connections { get; }

    public RepairBroker Broker { get; }

    public static VolumeObservation Drive(string at, string id, string label) => new(at)
    {
        PartitionId = "gpt:" + id,
        PartitionLength = 1_000_000,
        Serial = id.ToUpperInvariant() + "-1C2D",
        Label = label,
        VolumeName = $@"\\?\Volume{{{id}}}\",
        FileSystem = "NTFS",
        TotalBytes = 1_000_000,
        IsExternal = label != "Windows",
    };

    public void Attach(params VolumeObservation[] now) => (_attached, _looks) = (now, _looks + 1);

    public string Fingerprint() => _looks.ToString();

    public IReadOnlyList<VolumeObservation> Observe() => _attached;

    public IReadOnlyList<ScheduledTaskText> Tasks() => Array.Empty<ScheduledTaskText>();

    public IReadOnlyList<UnityHistoryValue> UnityHistory() => Array.Empty<UnityHistoryValue>();

    public bool IsRunning(string program) => Running.Contains(program);

    public string? Variable(string name) => Variables.GetValueOrDefault(name);

    public string? BesideApp() => Beside;

    public string? VersionOf(string file) => Servers.GetValueOrDefault(file);

    public string In(params string[] parts) => Path.Combine(parts.Prepend(_root).ToArray());

    /// <summary>The settings file of an assistant in the made-up home.</summary>
    public string FileOf(string assistant) => assistant switch
    {
        "claude_desktop" => In("home", "AppData", "Roaming", "Claude", "claude_desktop_config.json"),
        "claude_code" => In("home", ".claude.json"),
        "codex" => In("home", ".codex", "config.toml"),
        "cursor" => In("home", ".cursor", "mcp.json"),
        "windsurf" => In("home", ".codeium", "windsurf", "mcp_config.json"),
        "vscode" => In("home", "AppData", "Roaming", "Code", "User", "mcp.json"),
        "kilo" => In("home", ".config", "kilo", "kilo.jsonc"),
        "lm_studio" => In("home", ".lmstudio", "mcp.json"),
        _ => throw new ArgumentOutOfRangeException(nameof(assistant)),
    };

    public string Put(string assistant, string text, Encoding? encoding = null) => PutAt(FileOf(assistant), text, encoding);

    public string PutAt(string file, string text, Encoding? encoding = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, encoding ?? new UTF8Encoding(false));
        return file;
    }

    public AssistantConnection Look(string assistant) => Connections.Look().Assistants.Single(a => a.Id == assistant);

    /// <summary>The user presses the button, then approves the change on the Repairs page.</summary>
    public async Task<RepairOutcome> ChangeAsync(string assistant, AssistantChange change)
    {
        if (Connections.Propose(assistant, change) is { } refused)
        {
            throw new InvalidOperationException(refused);
        }

        return await ApproveAsync();
    }

    public async Task<RepairOutcome> ApproveAsync()
    {
        var review = Broker.Waiting()[0];
        var (approval, ruling) = Broker.Approve(review.Proposal.Id, review.Proposal.PlanDigest);
        return approval == null ? new RepairOutcome(ruling, null) : await Broker.RunAsync(approval);
    }

    /// <summary>What is beside a settings file: copies and anything left behind.</summary>
    public IReadOnlyList<string> LeftBeside(string file) => Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + "*").Select(f => Path.GetFileName(f)).Where(f => f != Path.GetFileName(file)).ToList();

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
