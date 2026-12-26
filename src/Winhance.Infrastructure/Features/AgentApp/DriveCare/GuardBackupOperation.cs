using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>
/// Makes a backup guard (agent contract WF-38): what the backup may read and write, and a small command file the user puts
/// before the backup command. Both are Winhance's own files. No scheduled task is read or changed.
/// </summary>
public sealed class GuardBackupOperation(BackupGuards guards, IRepairPlans plans) : IRepairOperation
{
    public const string OperationName = "guard_backup";
    public const string CheckerName = "Winhance-FS-MCP.exe";

    private const string GuardKey = "guard";
    private const string CheckerKey = "checker";

    public string Name => OperationName;

    public string Title => "Check the drives before a backup runs";

    public bool OnByDefault => true;

    /// <summary>Gets whether a program is the checker (replaced in tests).</summary>
    internal Func<string, bool> IsChecker { get; init; } = file =>
        string.Equals(Path.GetFileName(file), CheckerName, StringComparison.OrdinalIgnoreCase) && File.Exists(file)
        && FileVersionInfo.GetVersionInfo(file).ProductName == "Winhance-FS MCP Server";

    /// <summary>The checker beside the app, where a portable copy or a full install has it; null when it is elsewhere.</summary>
    public string? FindChecker()
    {
        var app = AppContext.BaseDirectory;
        return new[] { Path.Combine(app, CheckerName), Path.Combine(app, "mcp", CheckerName), Path.GetFullPath(Path.Combine(app, "..", "mcp", CheckerName)) }.FirstOrDefault(IsChecker);
    }

    /// <summary>The command file of a guard.</summary>
    public string CommandFile(string guardId) => Path.Combine(guards.Folder, guardId + ".cmd");

    public DriveProposal Plan(string name, IReadOnlyList<string> sources, IReadOnlyList<string> destinations, string? checker)
    {
        if (string.IsNullOrWhiteSpace(name) || sources.Count == 0 || destinations.Count == 0)
        {
            return new DriveProposal("incomplete", "Give the backup a name, at least one folder to read and one to write to.");
        }

        if (checker == null || !IsChecker(checker))
        {
            return new DriveProposal("no_checker", $"Choose where {CheckerName} is. It is the program that does the check.");
        }

        BackupGuard guard;
        try
        {
            guard = new BackupGuard("grd-" + Guid.NewGuid().ToString("N"), name.Trim(), sources.Select(guards.Describe).ToList(), destinations.Select(guards.Describe).ToList(), DateTime.UtcNow);
        }
        catch (InvalidOperationException ex)
        {
            return new DriveProposal("refused", ex.Message);
        }

        if (Overlap(guard) is { } overlap)
        {
            return new DriveProposal("refused", overlap);
        }

        var step = new RepairStep("make backup guard", guard.Name, null, CommandFile(guard.Id))
        {
            Data = new Dictionary<string, string> { [GuardKey] = JsonSerializer.Serialize(guard, AgentFiles.Json), [CheckerKey] = Path.GetFullPath(checker) },
        };
        return new DriveProposal("ready", "The guard is ready to approve.", plans.Save(Name, $"Guard the backup {guard.Name}", new[] { step }, p => p with
        {
            Notes = guard.Sources.Select(s => $"May read {s.Path} on {s.Drive}").Concat(guard.Destinations.Select(d => $"May write {d.Path} on {d.Drive}"))
                .Append($"Your scheduled task is not changed. Put this before its command yourself: call \"{CommandFile(guard.Id)}\" && ...").ToList(),
        }));
    }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        if (AgentSwitch.IsOff(Name))
        {
            return "This kind of change is turned off on this PC.";
        }

        if (plan.Operation != Name || Read(step) is not { } guard || step.Data.GetValueOrDefault(CheckerKey) is not { } checker)
        {
            return "The plan is not a backup guard.";
        }

        if (!IsChecker(checker))
        {
            return $"{checker} is not there any more, or it is another program.";
        }

        try
        {
            // The paths still mean the drives the user saw when it was prepared.
            var moved = guard.Sources.Concat(guard.Destinations).FirstOrDefault(p => guards.Describe(p.Path) is var now && (now.VolumeId != p.VolumeId || now.Path != p.Path));
            return moved != null ? $"{moved.Path} is on another drive now than when this was prepared." : Overlap(guard);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Check(plan, step) is { } problem)
        {
            return Task.FromResult(RepairStepResult.Refused(problem));
        }

        var guard = Read(step)!;
        try
        {
            guards.Save(guard);
            File.WriteAllText(CommandFile(guard.Id), Command(guard, step.Data[CheckerKey]), new UTF8Encoding(false));
            return Task.FromResult(RepairStepResult.Done);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Remove(guard.Id);
            return Task.FromResult(RepairStepResult.Refused($"The guard could not be saved: {ex.Message}"));
        }
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Read(step) is not { } guard || step.Data.GetValueOrDefault(CheckerKey) is not { } checker)
        {
            return Task.FromResult(RepairStepResult.Refused("The plan is not a backup guard."));
        }

        var file = CommandFile(guard.Id);
        if (File.Exists(file) && File.ReadAllText(file) != Command(guard, checker))
        {
            return Task.FromResult(RepairStepResult.Refused($"{file} was changed since, so it was left as it is."));
        }

        // The command file stays away with the guard: a backup that still calls it then does not run at all.
        Remove(guard.Id);
        return Task.FromResult(RepairStepResult.Done);
    }

    private void Remove(string id)
    {
        guards.Remove(id);
        File.Delete(CommandFile(id));
    }

    /// <summary>The command file. It names the data folders itself, so that it also works in a task of another account.</summary>
    private string Command(BackupGuard guard, string checker)
    {
        var text = new StringBuilder("@echo off\r\nsetlocal\r\nchcp 65001 >nul\r\n");
        text.Append("rem Made by Winhance-FS. It stops when a drive of this backup is not the one it was set up for.\r\n");
        text.Append("rem Put it before the backup command:  call \"").Append(Escape(CommandFile(guard.Id))).Append("\" && your backup command\r\n");
        text.Append("set \"WINHANCE_FS_AGENT_DATA=").Append(Escape(Path.GetDirectoryName(guards.Folder)!)).Append("\"\r\n");
        text.Append("set \"WINHANCE_FS_DRIVES=").Append(Escape(Path.GetFullPath(VolumeIdentityStore.DefaultFolder()))).Append("\"\r\n");
        text.Append('"').Append(Escape(checker)).Append("\" --check-backup ").Append(guard.Id).Append("\r\n");
        return text.Append("exit /b %errorlevel%\r\n").ToString();

        static string Escape(string path) => path.Replace("%", "%%", StringComparison.Ordinal);
    }

    /// <summary>A backup into its own source, or onto the same folder, is never right.</summary>
    private static string? Overlap(BackupGuard guard) =>
        guard.Sources.SelectMany(s => guard.Destinations.Where(d => Inside(d.Path, s.Path) || Inside(s.Path, d.Path)).Select(d => $"{d.Path} and {s.Path} overlap, so the backup would copy into itself.")).FirstOrDefault();

    private static bool Inside(string path, string folder) =>
        (path.TrimEnd('\\') + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static BackupGuard? Read(RepairStep step)
    {
        try
        {
            return step.Data.TryGetValue(GuardKey, out var text) && JsonSerializer.Deserialize<BackupGuard>(text, AgentFiles.Json) is { Sources.Count: > 0, Destinations.Count: > 0, Name.Length: > 0 } guard && AgentFiles.IsId(guard.Id, "grd-")
                ? guard
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
