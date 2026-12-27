using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Paths;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>
/// Connects one assistant to the MCP server, repairs or removes the connection (HP-07). A plan is not trusted: the file
/// must be the one that assistant uses, and the change must be exactly the one the Assistants page would prepare now.
/// </summary>
public sealed class ConnectClientOperation(AssistantConnections connections) : IRepairOperation
{
    internal const string AssistantKey = "assistant";

    private const string ChangeKey = "change";
    private const string FileKey = "file";
    private const string ProgramKey = "program";
    private const string BeforeKey = "before";
    private const string AfterKey = "after";
    private const string NoFile = "none";
    private const string NoEntry = "No Winhance-FS entry";
    private const string Again = "Look at the Assistants page again.";

    public string Name => RepairOperations.ConnectClient;

    public string Title => "Connect assistants to the Winhance-FS server";

    /// <summary>Gets a value indicating whether it is on: it changes one entry of a settings file, and undo puts it back.</summary>
    public bool OnByDefault => true;

    public string? Check(RepairPlan plan, RepairStep step) => PatchRefsOperation.Try(() => Find(plan, step, out var asked) ?? (IsMade(asked) ? null : WhyNot(asked, out _)));

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken) => Task.Run(() =>
    {
        var isWritten = false;
        var result = Result(() =>
        {
            if (Find(plan, step, out var asked) is { } problem)
            {
                return problem;
            }

            PathText.Recover(asked.Settings.Place);
            if (IsMade(asked))
            {
                return null; // Winhance ended right after the file was written.
            }

            if ((WhyNot(asked, out var work) ?? Write(work!, asked, CopyOf(asked.File, plan.Id))) is { } refused)
            {
                return refused;
            }

            isWritten = true;
            return HashOf(asked.File) == asked.After ? null : "Another program wrote the file at the same moment. " + Again;
        });
        return result.Ok || !isWritten ? result : result with { Undo = new Dictionary<string, string> { [AfterKey] = step.Data[AfterKey] } };
    }, cancellationToken);

    /// <summary>Puts the file back as it was. When something else in it changed since, only the entry is put back; when the
    /// entry itself changed, nothing is.</summary>
    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) => Task.Run(() => Result(() =>
    {
        if (Find(plan, step, out var asked) is { } problem)
        {
            return problem;
        }

        PathText.Recover(asked.Settings.Place);
        var copy = CopyOf(asked.File, plan.Id);
        var now = asked.Settings.Text;
        if ((now == null ? NoFile : AgentFiles.Hash(now.Text)) == asked.Before)
        {
            File.Delete(copy);
            return null;
        }

        if (now == null || asked.Settings.List is not { } list)
        {
            return now == null ? "The settings file is not there any more." : "The settings file cannot be used. " + asked.Settings.Problem;
        }

        if (asked.Before != NoFile && (!File.Exists(copy) || HashOf(copy) != asked.Before))
        {
            return $"The copy {Path.GetFileName(copy)} is gone or was changed, so it is not certain what to put back. Use the Assistants page instead.";
        }

        var was = asked.Before == NoFile ? string.Empty : TextOf(copy);
        if (AgentFiles.Hash(now.Text) != asked.After)
        {
            if (Back(asked, ServerList.Read(was, asked.Settings.File), list) is not { } next)
            {
                return "Somebody changed the Winhance-FS entry since, so it was left as it is.";
            }

            was = next;
        }
        else if (asked.Before == NoFile)
        {
            File.Delete(asked.File);
            return null;
        }

        if (now.Save(was) is { } refused)
        {
            return refused;
        }

        File.Delete(copy);
        return null;
    }), cancellationToken);

    internal static RepairStep Step(AssistantWork work)
    {
        var (settings, ours) = (work.Settings, work.Settings.List!.Ours);
        var data = new Dictionary<string, string>
        {
            [AssistantKey] = settings.Kind.Id,
            [ChangeKey] = work.Change.ToString(),
            [FileKey] = settings.File.Path,
            [BeforeKey] = settings.Text == null ? NoFile : AgentFiles.Hash(settings.Text.Text),
            [AfterKey] = AgentFiles.Hash(work.Next),
        };
        if (work.Program != null)
        {
            data[ProgramKey] = work.Program;
        }

        // What an entry starts instead of the server is not told: a command can hold anything.
        var before = ours == null ? NoEntry : $"{ours.Name}: {(ServerList.StartsOurs(ours) ? ours.Command : "another program")}";
        var verb = work.Change switch { AssistantChange.Connect => "add the entry to", AssistantChange.Repair => "change the entry in", _ => "remove the entry from" };
        return new RepairStep(verb, settings.File.Path, before, work.Program == null ? NoEntry : $"{ours?.Name ?? ServerList.OurName}: {work.Program}") { Data = data };
    }

    internal static IReadOnlyList<string> Notes(AssistantWork work, string planId)
    {
        var (kind, file) = (work.Settings.Kind, work.Settings.File.Path);
        return new[]
        {
            work.Settings.Text == null ? "The file is not there yet; it is made with this one entry." : "Only this entry changes. Everything else in the file stays exactly as it is.",
            work.Settings.Text == null ? null : $"A copy of the file as it is now is kept beside it: {Path.GetFileName(CopyOf(file, planId))}. Like the file itself it can hold keys of your other servers. Undo removes it.",
            kind.WritesWhileRunning ? "Close Claude first, both Claude Desktop and Claude Code: while it runs it writes this file itself. Winhance does not close it."
                : $"If {kind.Name} is open, close it and open it again afterwards: it reads this file when it starts. Winhance does not close it.",
        }.OfType<string>().ToList();
    }

    private static string CopyOf(string file, string planId) => $"{file}.winhance-{planId.Split('-')[^1][..8]}.bak";

    private static RepairStepResult Result(Func<string?> work) => PatchRefsOperation.Try(work) is { } problem ? RepairStepResult.Refused(problem) : RepairStepResult.Done;

    private static string TextOf(string file) => PathText.Open(AssistantConnections.PlaceOf(file))[0].Text;

    private static string HashOf(string file) => AgentFiles.Hash(TextOf(file));

    private static bool IsMade(Asked asked) => asked.Settings.Text is { } text && AgentFiles.Hash(text.Text) == asked.After;

    /// <summary>The text with the entry as it was before; null when the entry is not as this change left it.</summary>
    private static string? Back(Asked asked, ServerList was, ServerList now)
    {
        var made = ServerList.Read(AssistantConnections.Make(was, asked.Change, asked.Program), asked.Settings.File).Ours;
        var name = made?.Name ?? was.Ours!.Name;
        var there = now.Entries.FirstOrDefault(e => e.Name == name);
        return (asked.Change, there, made) switch
        {
            (AssistantChange.Disconnect, null, _) => now.WithAgain(was.Ours!),
            (AssistantChange.Connect, not null, not null) when now.IsSame(there, made) => now.Without(there),
            (AssistantChange.Repair, not null, not null) when now.IsSame(there, made) => now.Pointing(there, was.Ours!.Command!),
            _ => null,
        };
    }

    /// <summary>A file that must not be there yet, whole or not at all.</summary>
    private static void Create(string file, string text)
    {
        var fresh = file + ".winhance-new";
        File.Delete(fresh);
        using (var stream = new FileStream(fresh, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        try
        {
            File.Move(fresh, file, overwrite: false);
        }
        finally
        {
            File.Delete(fresh);
        }
    }

    /// <summary>Copies the file for the same people only: it can hold keys.</summary>
    private static void Copy(string file, string copy)
    {
        var rights = new FileSecurity();
        rights.SetSecurityDescriptorSddlForm(new FileInfo(file).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
        File.Delete(copy);
        using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var to = new FileInfo(copy).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, rights);
        from.CopyTo(to);
        to.Flush(flushToDisk: true);
    }

    /// <summary>Writes the new text, with a copy of the old one beside it. Answers why nothing was written, or null.</summary>
    private static string? Write(AssistantWork work, Asked asked, string copy)
    {
        if (work.Settings.Text is not { } text)
        {
            Create(asked.File, work.Next);
            return null;
        }

        try
        {
            Copy(asked.File, copy);
            return HashOf(copy) == asked.Before ? text.Save(work.Next) : "The settings file changed at the same moment. " + Again;
        }
        finally
        {
            if (HashOf(asked.File) == asked.Before)
            {
                File.Delete(copy); // Nothing was written, so nothing has to be put back.
            }
        }
    }

    /// <summary>Reads a plan's step and the file it is about. Answers why it cannot be done at all, or null.</summary>
    private string? Find(RepairPlan plan, RepairStep step, out Asked asked)
    {
        asked = null!;
        if (plan.Operation != Name || plan.Principal != null || plan.Steps.Count != 1 || !step.Data.TryGetValue(FileKey, out var file)
            || !step.Data.TryGetValue(BeforeKey, out var before) || !step.Data.TryGetValue(AfterKey, out var after)
            || !Enum.TryParse<AssistantChange>(step.Data.GetValueOrDefault(ChangeKey), out var change)
            || AssistantKind.All.FirstOrDefault(k => k.IsCertain && k.Id == step.Data.GetValueOrDefault(AssistantKey)) is not { } kind)
        {
            return "This is not a connection prepared on the Assistants page.";
        }

        if (connections.Open(kind) is not { } settings || !string.Equals(settings.File.Path, file, StringComparison.OrdinalIgnoreCase))
        {
            return $"{kind.Name} is not installed any more, or uses another settings file now.";
        }

        asked = new Asked(step, settings, file, change, step.Data.GetValueOrDefault(ProgramKey), before, after);
        return connections.CloseFirst(kind) ?? connections.WhyNotChanged(settings.Place);
    }

    /// <summary>Why the change is not the one that would be prepared now; null when it is.</summary>
    private string? WhyNot(Asked asked, out AssistantWork? work)
    {
        (work, var problem) = connections.Prepare(asked.Settings.Kind.Id, asked.Change);
        return work == null ? problem
            : asked.Before != (work.Settings.Text == null ? NoFile : AgentFiles.Hash(work.Settings.Text.Text)) ? "The settings file changed since this was prepared. " + Again
            : asked.Program != work.Program || asked.After != AgentFiles.Hash(work.Next) ? "The server program is not the one this was prepared for. " + Again
            : !asked.Step.ReadsLike(Step(work)) ? RepairStep.Unlike
            : null;
    }

    /// <summary>A plan's step, and its file as it is now.</summary>
    private sealed record Asked(RepairStep Step, AssistantSettings Settings, string File, AssistantChange Change, string? Program, string Before, string After);
}
