using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using PathFormat = Winhance.Infrastructure.Features.Agent.Paths.PathFormat;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>An assistant's settings file as it is now.</summary>
/// <param name="Text">Null when the file is not there yet.</param>
/// <param name="List">Null when it could not be read; then <paramref name="Problem"/> says why.</param>
internal sealed record AssistantSettings(AssistantKind Kind, AssistantFile File, PathPlace Place, PathText? Text, ServerList? List, AssistantState State, string Problem);

/// <summary>A change worked out in full, and not made yet.</summary>
/// <param name="Program">The server program the entry will start; null when the entry goes.</param>
internal sealed record AssistantWork(AssistantSettings Settings, AssistantChange Change, string? Program, string Next);

/// <summary>Reads and prepares; see <see cref="IAssistantConnections"/>. Only <see cref="ConnectClientOperation"/> writes.</summary>
public sealed class AssistantConnections(IPathSources pc, IVolumeIdentityService volumes, IRepairPlans plans, IRepairQueue queue, IServerProgram program, string? folder = null) : IAssistantConnections
{
    private static readonly string[] Scripts = { ".js", ".mjs", ".cjs", ".ts", ".py", ".ps1", ".cmd", ".bat", ".exe", ".dll", ".jar" };

    private readonly string _file = Path.Combine(folder ?? AgentFiles.Folder("assistants"), "server.json");

    public AssistantsReport Look()
    {
        var server = Server();
        var waiting = queue.List().Where(p => p is { State: RepairProposalState.Waiting, Operation: RepairOperations.ConnectClient })
            .Select(p => plans.Load(p.PlanId)?.Steps[0].Data.GetValueOrDefault(ConnectClientOperation.AssistantKey)).ToHashSet();
        return new AssistantsReport(server, program.AppVersion, AssistantKind.All.Select(Open).OfType<AssistantSettings>()
            .Select(s => Describe(s, server, waiting.Contains(s.Kind.Id))).ToList());
    }

    public string? Choose(string file)
    {
        if (!Path.IsPathFullyQualified(file ?? string.Empty) || program.VersionOf(file!) == null)
        {
            return $"This is not the server program. It is called {ServerList.OurProgram}.";
        }

        // Also by its place on the drive: a drive that comes back under another letter still has it.
        var path = Path.GetFullPath(file!);
        var place = VolumeRef.Find(volumes.Current(), path) is { Volume.Match: VolumeMatch.Unique } at ? VolumeRef.Of(at.Volume.Id, at.Relative) : null;
        return PatchRefsOperation.Try(() =>
        {
            AgentFiles.Write(_file, new Chosen(path, place));
            return null;
        });
    }

    public string? Propose(string assistantId, AssistantChange change)
    {
        var (work, problem) = Prepare(assistantId, change);
        if (work == null)
        {
            return problem;
        }

        var name = work.Settings.Kind.Name;
        return PatchRefsOperation.Try(() =>
        {
            var plan = plans.Save(
                RepairOperations.ConnectClient,
                change switch { AssistantChange.Connect => $"Connect {name}", AssistantChange.Repair => $"Repair the connection of {name}", _ => $"Disconnect {name}" },
                new[] { ConnectClientOperation.Step(work) },
                p => p with { Volumes = Drive(work.Settings.File.Path), Notes = ConnectClientOperation.Notes(work, p.Id) });
            return queue.ProposeFromApp(plan.Id, plan.Operation);
        });
    }

    /// <summary>Works a change out from the file as it is now, or says why there is none.</summary>
    internal (AssistantWork? Work, string? Problem) Prepare(string assistantId, AssistantChange change)
    {
        if (AssistantKind.All.FirstOrDefault(k => k.Id == assistantId) is not { IsCertain: true } kind)
        {
            return (null, "Winhance does not change the settings of this assistant.");
        }

        if (Open(kind) is not { } settings)
        {
            return (null, $"{kind.Name} is not installed for this user.");
        }

        if (settings.List is not { } list || WhyNotChanged(settings.Place) is not null)
        {
            return (null, settings.List == null ? "Its settings file cannot be used. " + settings.Problem : WhyNotChanged(settings.Place));
        }

        var server = Server();
        var target = change switch
        {
            AssistantChange.Connect => server.Path,
            AssistantChange.Repair => server.Path ?? (list.Ours == null ? null : Judge(list.Ours).Moved),
            _ => null,
        };
        if ((list.Ours == null) != (change == AssistantChange.Connect))
        {
            return (null, list.Ours == null ? $"{kind.Name} is not connected." : $"{kind.Name} is connected already.");
        }

        if (target == null && change != AssistantChange.Disconnect)
        {
            return (null, $"Choose first where {ServerList.OurProgram} is.");
        }

        try
        {
            return (new AssistantWork(settings, change, target, Make(list, change, target)), null);
        }
        catch (FormatException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>The text of a settings file with the change made.</summary>
    internal static string Make(ServerList list, AssistantChange change, string? target) => change switch
    {
        AssistantChange.Connect => list.WithOurs(target!),
        AssistantChange.Repair => list.Pointing(list.Ours!, target!),
        _ => list.Without(list.Ours!),
    };

    /// <summary>The settings of an assistant as they are now; null when it is not installed for this user.</summary>
    internal AssistantSettings? Open(AssistantKind kind)
    {
        IReadOnlyList<AssistantFile> files = Array.Empty<AssistantFile>();
        PatchRefsOperation.Try(() =>
        {
            files = kind.Files(pc);
            return null;
        });
        var all = files.Select(f => Open(kind, f)).ToList();
        return all.Find(s => s.List?.Ours != null) ?? all.Find(s => s.Text != null) ?? all.FirstOrDefault();
    }

    /// <summary>A settings file as a whole text, read and written the way the path fixes do.</summary>
    internal static PathPlace PlaceOf(string file) => new("assistant", file, PathFormat.Text);

    /// <summary>Why nobody may write this file now; null when it may be written.</summary>
    internal string? WhyNotChanged(PathPlace place) => volumes.WhyNotWritable(place.File) ?? place.WhyLinked()
        ?? (File.Exists(place.File) && new FileInfo(place.File).IsReadOnly ? "Its settings file is read-only."
            : program.IsPackaged && new[] { pc.AppData, pc.LocalAppData }.Any(f => VolumeRef.IsBelow(place.File, f)) ? "Winhance was installed as an app package, and Windows does not let such an app change this file for others. Change it by hand."
            : null);

    /// <summary>Whether the assistant has to be closed before its file can be changed, in a sentence.</summary>
    internal string? CloseFirst(AssistantKind kind) => kind.WritesWhileRunning && pc.IsRunning(kind.Program)
        ? "Close Claude first, both Claude Desktop and Claude Code: while it runs it writes this file itself, and the change would be lost. Winhance does not close it."
        : null;

    private static AssistantSettings Open(AssistantKind kind, AssistantFile file)
    {
        var place = PlaceOf(file.Path);
        PathText? text = null;
        var problem = PatchRefsOperation.Try(() =>
        {
            text = File.Exists(file.Path) || PathText.IsCutShort(place) ? PathText.Open(place)[0] : null;
            return null;
        });
        if (problem != null)
        {
            return new AssistantSettings(kind, file, place, null, null, AssistantState.Unreadable, problem);
        }

        try
        {
            return new AssistantSettings(kind, file, place, text, ServerList.Read(text?.Text ?? string.Empty, file), AssistantState.NotConnected, string.Empty);
        }
        catch (FormatException ex)
        {
            return new AssistantSettings(kind, file, place, text, null, AssistantState.Damaged, ex.Message + " Put it right by hand; Winhance does not change it like this.");
        }
    }

    private static bool? IsThere(ServerEntry entry)
    {
        var runs = Exists(entry.Command);
        var script = entry.Arguments.FirstOrDefault(a => IsLocal(a) && Scripts.Contains(Path.GetExtension(a), StringComparer.OrdinalIgnoreCase));
        return script != null && !File.Exists(script) ? false : runs;
    }

    /// <summary>Whether a program is there. One named without its folder is only found or not known: the assistant may look
    /// in other places than Winhance.</summary>
    private static bool? Exists(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var machine = ToolMachine.ThisPc();
        bool IsAt(string path) => File.Exists(path) || machine.Extensions.Any(e => File.Exists(path + e));
        return IsLocal(command) ? IsAt(command)
            : command.IndexOfAny(new[] { '\\', '/', '%', '$', '"' }) < 0 && machine.PathEntries.Where(Path.IsPathFullyQualified).Any(f => IsAt(Path.Combine(f, command))) ? true
            : null;
    }

    private static bool IsLocal(string path) => path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && Path.IsPathFullyQualified(path);

    private static bool IsNewer(string? version, string? than) => VersionRule.Compare(VersionRule.Numbers(version), VersionRule.Numbers(than)) > 0;

    private AssistantServer Server()
    {
        var chosen = AgentFiles.Read<Chosen>(_file);
        var now = chosen == null ? null : new[] { VolumeRef.Resolve(volumes.Current(), chosen.Place), chosen.Path }.FirstOrDefault(p => p != null && program.VersionOf(p) != null);
        var path = now ?? program.BesideApp();
        return new AssistantServer(path, path == null ? null : program.VersionOf(path), now != null, chosen != null && now == null ? $"The program you chose is not there now: {chosen.Path}" : null);
    }

    /// <summary>The drives a plan for this file holds for. The one Windows runs from cannot be another one meanwhile.</summary>
    private IReadOnlyDictionary<string, int> Drive(string file)
    {
        var id = VolumeRef.IsBelow(file, Path.GetPathRoot(Environment.SystemDirectory)!) ? null : volumes.VolumeIdOf(file);
        return volumes.Current().Volumes.Where(v => v.Id == id).ToDictionary(v => v.Id, v => v.Generation, StringComparer.Ordinal);
    }

    private AssistantConnection Describe(AssistantSettings settings, AssistantServer server, bool isWaiting)
    {
        var kind = settings.Kind;
        var ours = settings.List?.Ours;
        var (state, problem, version, moved) = settings.List == null ? (settings.State, settings.Problem, null, null) : Judge(ours);
        var target = server.Path ?? moved;
        var (offer, next) = settings.List == null ? (null, string.Empty) : Advise(settings, ours, state, IsNewer(server.Version, version), target);
        var isRunning = (isWaiting || offer is AssistantChange.Connect or AssistantChange.Repair) && pc.IsRunning(kind.Program);
        return new AssistantConnection(kind.Id, kind.Name, kind.IsCertain || settings.Text != null ? settings.File.Path : string.Empty, state, (problem + " " + next).Trim(), ByHand(settings.File, target))
        {
            Program = ours != null && ServerList.StartsOurs(ours) ? ours.Command : null,
            ProgramVersion = version,
            Offer = offer,
            IsWaiting = isWaiting,
            WhileRunning = !isRunning ? string.Empty : CloseFirst(kind) ?? $"After the change, close {kind.Name} and open it again: it reads its settings when it starts.",
            Others = settings.List?.Entries.Where(e => e != ours).Select(e => new OtherServer(e.Name, IsThere(e))).ToList() ?? new List<OtherServer>(),
        };
    }

    /// <summary>The one change that helps, and what the user should know about it or do instead.</summary>
    /// <param name="hasNewer">The server program Winhance knows is newer than the one this entry starts.</param>
    private (AssistantChange? Offer, string Next) Advise(AssistantSettings settings, ServerEntry? ours, AssistantState state, bool hasNewer, string? target)
    {
        if (!settings.Kind.IsCertain)
        {
            return (null, "Winhance is not certain which settings file this version uses, so change it by hand.");
        }

        if (WhyNotChanged(settings.Place) is { } why)
        {
            return (null, why);
        }

        if (ours == null)
        {
            return target == null ? (null, "First choose the server program above.") : (AssistantChange.Connect, string.Empty);
        }

        var isBroken = state is AssistantState.ProgramGone or AssistantState.ProgramMoved or AssistantState.DriveAway
            || (state == AssistantState.OtherProgram && ServerList.StartsOurs(ours)) || (state == AssistantState.OlderServer && hasNewer);
        return isBroken && target != null && ours.CommandAt != null ? (AssistantChange.Repair, $"Repair makes it start {target}.")
            : (AssistantChange.Disconnect, isBroken ? "Choose the server program above to repair it, or disconnect it."
                : state == AssistantState.OlderServer ? "Get the newer server program."
                : string.Empty);
    }

    private static string ByHand(AssistantFile file, string? target) => target == null ? string.Empty : ServerList.Read(string.Empty, file).WithOurs(target);

    /// <summary>How the entry stands: the program it starts, its version, its drive.</summary>
    private (AssistantState State, string Problem, string? Version, string? Moved) Judge(ServerEntry? ours)
    {
        if (ours == null)
        {
            return (AssistantState.NotConnected, string.Empty, null, null);
        }

        if (!ServerList.StartsOurs(ours))
        {
            return (AssistantState.OtherProgram, $"Its entry {ours.Name} does not start {ServerList.OurProgram}, so Winhance cannot tell whether it works.", null, null);
        }

        var path = ours.Command!;
        if (!Path.IsPathFullyQualified(path))
        {
            return (AssistantState.OtherProgram, "Its entry names the program without a full path, so it is not certain which one starts.", null, null);
        }

        if (program.VersionOf(path) is not { } version)
        {
            var (state, problem, moved) = Missing(path);
            return (state, problem, null, moved);
        }

        var app = program.AppVersion;
        return IsNewer(app, version) ? (AssistantState.OlderServer, $"It starts version {version}, and this app is version {app}.", version, null)
            : IsNewer(version, app) ? (AssistantState.NewerServer, $"It starts version {version}, which is newer than this app ({app}).", version, null)
            : ours.IsOff ? (AssistantState.TurnedOff, "Turn it on in the assistant itself.", version, null)
            : (AssistantState.Connected, string.Empty, version, null);
    }

    /// <summary>Why the program is not at its place: its drive has another letter, is away, or the program is gone.</summary>
    private (AssistantState State, string Problem, string? Moved) Missing(string path)
    {
        var now = volumes.Current();
        var root = Path.GetPathRoot(path)!;
        var holder = now.Volumes.FirstOrDefault(v => v.Root != null && PathMoves.Same(v.Root, root));
        var had = now.Volumes.Where(v => v != holder && PathMoves.Roots(v).Contains(PathMoves.Trim(root), StringComparer.OrdinalIgnoreCase)).ToList();
        var letter = PathMoves.Trim(root) + (holder == null ? " is no drive now" : $" is another drive now, {holder.DisplayName}");
        foreach (var drive in had.Where(v => v is { Root: not null, Match: VolumeMatch.Unique }))
        {
            var moved = Path.Combine(drive.Root!, path[root.Length..]);
            if (program.VersionOf(moved) != null)
            {
                return (AssistantState.ProgramMoved, $"Its program is on {drive.DisplayName}, which is at {PathMoves.Trim(drive.Root!)} now; {letter}.", moved);
            }
        }

        return had.Find(v => v.Root == null) is { } away && !File.Exists(path)
            ? (AssistantState.DriveAway, $"Its program is {path}. It may be on {away.DisplayName}, which is not connected; {letter}. Plug it in and look again.", null)
            : (AssistantState.ProgramGone, File.Exists(path) ? $"{path} is another program now." : $"{path} is not there any more.", null);
    }

    /// <param name="Place">The same as <see cref="VolumeRef"/>; null when the drive has no certain identity.</param>
    private sealed record Chosen(string Path, string? Place);
}
