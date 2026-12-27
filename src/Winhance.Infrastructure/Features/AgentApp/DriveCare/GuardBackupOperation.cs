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

    public string Name => OperationName;

    public string Title => "Check the drives before a backup runs";

    public bool OnByDefault => true;

    /// <summary>Gets why a program cannot be the checker; null when it can (replaced in tests). It is not started for this:
    /// Winhance runs as administrator, and a plan file that names a program is not trusted.</summary>
    internal Func<string, string?> WhyNotChecker { get; init; } = file =>
    {
        if (!string.Equals(Path.GetFileName(file), CheckerName, StringComparison.OrdinalIgnoreCase) || file.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(file)
            || FileVersionInfo.GetVersionInfo(file) is not { ProductName: "Winhance-FS MCP Server" } version)
        {
            return $"{file} is not there, or it is another program.";
        }

        return version.Comments == BackupGuards.CheckerMark ? null
            : $"{file} is of another version that does not know this check. Choose the {CheckerName} that came with this version of Winhance-FS.";
    };

    /// <summary>Gets the places beside the app where a portable copy or a full install has the MCP server, which is the checker.</summary>
    public static IReadOnlyList<string> PlacesBesideApp { get; } = new[] { ".", "mcp", @"..\mcp" }.Select(f => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, f, CheckerName))).ToList();

    /// <summary>The checker beside the app; null when it is elsewhere.</summary>
    public string? FindChecker() => PlacesBesideApp.FirstOrDefault(f => WhyNotChecker(f) == null);

    /// <summary>The command file of a guard.</summary>
    public string CommandFile(string guardId) => Path.Combine(guards.Folder, guardId + ".cmd");

    public DriveProposal Plan(string name, IReadOnlyList<string> sources, IReadOnlyList<string> destinations, string? checker)
    {
        if (string.IsNullOrWhiteSpace(name) || sources.Count == 0 || destinations.Count == 0)
        {
            return new DriveProposal("incomplete", "Give the backup a name, at least one folder to read and one to write to.");
        }

        if ((checker == null ? $"Choose where {CheckerName} is. It is the program that does the check." : WhyNotChecker(checker)) is { } unfit)
        {
            return new DriveProposal("no_checker", unfit);
        }

        BackupGuard guard;
        try
        {
            guard = new BackupGuard("grd-" + Guid.NewGuid().ToString("N"), name.Trim(), sources.Select(guards.Describe).ToList(), destinations.Select(guards.Describe).ToList(), DateTime.UtcNow)
            {
                Checker = Path.GetFullPath(checker!),
            };
        }
        catch (InvalidOperationException ex)
        {
            return new DriveProposal("refused", ex.Message);
        }

        if (Overlap(guard) is { } overlap)
        {
            return new DriveProposal("refused", overlap);
        }

        var step = Words(guard) with
        {
            Data = new Dictionary<string, string> { [GuardKey] = JsonSerializer.Serialize(guard, AgentFiles.Json) },
        };
        return new DriveProposal("ready", "The guard is ready to approve.", plans.Save(Name, $"Guard the backup {guard.Name}", new[] { step }, p => p with
        {
            Notes = Places(guard).Append($"Your scheduled task is not changed. Put this before its command yourself: call \"{CommandFile(guard.Id)}\" && ...").ToList(),
        }));
    }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        if (AgentSwitch.IsOff(Name))
        {
            return "This kind of change is turned off on this PC.";
        }

        if (plan.Operation != Name || Read(step) is not { } guard)
        {
            return "The plan is not a backup guard.";
        }

        if (!step.ReadsLike(Words(guard)) || !plan.Notes.Take(guard.Sources.Count + guard.Destinations.Count).SequenceEqual(Places(guard)))
        {
            return RepairStep.Unlike;
        }

        if (WhyNotChecker(guard.Checker!) is { } unfit)
        {
            return unfit;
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

    /// <summary>Checks a guard now as the backup would: the drives, and that the command file and its checker are still there.</summary>
    public BackupVerdict Try(string guardId) => guards.Check(guardId, guards.Get(guardId) is not { } guard ? null
        : !File.Exists(CommandFile(guardId)) ? $"{CommandFile(guardId)} is not there any more. Make the guard again."
        : guard.Checker == null ? "It does not say which program does the check. Make the guard again."
        : WhyNotChecker(guard.Checker));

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
            File.WriteAllText(CommandFile(guard.Id), Command(guard), new UTF8Encoding(false));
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
        if (Read(step) is not { } guard)
        {
            return Task.FromResult(RepairStepResult.Refused("The plan is not a backup guard."));
        }

        var file = CommandFile(guard.Id);
        if (File.Exists(file) && File.ReadAllText(file) != Command(guard))
        {
            return Task.FromResult(RepairStepResult.Refused($"{file} was changed since, so it was left as it is."));
        }

        // The command file stays away with the guard: a backup that still calls it then does not run at all.
        Remove(guard.Id);
        return Task.FromResult(RepairStepResult.Done);
    }

    private RepairStep Words(BackupGuard guard) => new("make backup guard", guard.Name, null, CommandFile(guard.Id));

    /// <summary>What the backup may read and write: the notes of the plan, since a step has no room for it.</summary>
    private static IEnumerable<string> Places(BackupGuard guard) =>
        guard.Sources.Select(s => $"May read {s.Path} on {s.Drive}").Concat(guard.Destinations.Select(d => $"May write {d.Path} on {d.Drive}"));

    private void Remove(string id)
    {
        guards.Remove(id);
        File.Delete(CommandFile(id));
    }

    /// <summary>The command file. It names the data folders itself, so that it also works in a task of another account. Only
    /// the checker's own "may run" lets the backup start; any other end, or no checker at all, stops it.</summary>
    private string Command(BackupGuard guard)
    {
        const string Answer = "WINHANCE_FS_ANSWER", CodePage = "WINHANCE_FS_CODEPAGE";
        var check = Lines(
            "rem Made by Winhance-FS. It stops when a drive of this backup is not the one it was set up for.",
            $"rem Put it before the backup command:  call \"{Escape(CommandFile(guard.Id))}\" && your backup command",
            $"set \"WINHANCE_FS_AGENT_DATA={Escape(Path.GetDirectoryName(guards.Folder)!)}\"",
            $"set \"WINHANCE_FS_DRIVES={Escape(Path.GetFullPath(VolumeIdentityStore.DefaultFolder()))}\"",
            $"set \"{Answer}=none\"",
            $"\"{Escape(guard.Checker!)}\" {BackupGuards.CheckOption} {guard.Id} <nul",
            $"if errorlevel 1 if not errorlevel 2 set \"{Answer}=stop\"",
            $"if errorlevel {BackupGuards.MayRun} if not errorlevel {BackupGuards.MayRun + 1} set \"{Answer}=run\"");
        if (!Ascii.IsValid(check))
        {
            // Such names are only read right as UTF-8. The lines after the call are read in the code page there was before,
            // so it is put back; its number is the last word chcp says, in any language.
            check = Lines($"for /f \"delims=\" %%a in ('chcp') do for %%b in (%%a) do set \"{CodePage}=%%b\"", "chcp 65001 >nul")
                + check + Lines($"chcp %{CodePage}:.=% >nul");
        }

        return Lines("@echo off", "setlocal EnableExtensions DisableDelayedExpansion") + check + Lines(
            $"if %{Answer}%==run exit /b 0",
            $"if %{Answer}%==stop exit /b 1",
            $"echo Winhance-FS stopped this backup: {CheckerName} did not answer, so the drives were not checked. No files were written. 1>&2",
            $">>\"%~dp0{BackupGuards.LogName}\" echo %date% %time% STOPPED {guard.Id}: {CheckerName} did not answer, so the drives were not checked. No files were written.",
            "exit /b 1");

        static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));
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
            return step.Data.TryGetValue(GuardKey, out var text) && JsonSerializer.Deserialize<BackupGuard>(text, AgentFiles.Json) is { Sources.Count: > 0, Destinations.Count: > 0, Name.Length: > 0, Checker.Length: > 0 } guard && AgentFiles.IsId(guard.Id, "grd-")
                ? guard
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
