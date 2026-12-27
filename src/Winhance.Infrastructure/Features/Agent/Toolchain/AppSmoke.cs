using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>An app that is open now.</summary>
public sealed record AppRun(DateTime StartedUtc, bool HasWindow);

/// <summary>What Windows knows about an app's runs (the system, or a fake in tests). Nothing is started or closed.</summary>
public interface IAppRunSource
{
    /// <summary>The runs of exactly this program file that are open now.</summary>
    IReadOnlyList<AppRun> Running(string exe);

    /// <summary>The crashes and hangs recorded for it since a time; null when Windows' records cannot be read.</summary>
    IReadOnlyList<AppCrash>? Crashes(string exe, DateTime sinceUtc);
}

/// <summary>
/// Whether the user's app opened and kept running the last time someone tried it (WF-42), from its build files, its logs,
/// its screenshots and what Windows and the engine recorded. A crash of this build is a failure whatever else there is,
/// and without a log or crash folder of the app itself a crash is not ruled out.
/// </summary>
internal static class AppSmoke
{
    /// <summary>The input that says whether the build crashed: a crash ends an earlier pass though no file of it changed.</summary>
    public const string CrashInput = "crashes";

    /// <summary>Engines keep a handful of older logs; more say nothing new.</summary>
    private const int MaxLogs = 10;

    private static readonly string[] CrashMarks =
    {
        "Crash!!!", "OUTPUTTING STACK TRACE", "Fatal error!", "=== Critical error", "Unhandled Exception", "Unhandled exception.", "EXCEPTION_ACCESS_VIOLATION",
        "Program crashed", "Traceback (most recent call last)", "panicked at",
    };

    private static readonly string[] ErrorMarks = { "ERROR:", "Error:", "SCRIPT ERROR", "NullReferenceException", "Exception:" };

    private static readonly string[] Pictures = { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".mp4", ".webm", ".gif" };

    public static AppSmokeResult Read(ProjectSetup setup, string root, ToolMachine pc, IVolumeGuard volumes, IAppRunSource runs, ReceiptBook book)
    {
        if (setup.AppExe is not { } exe)
        {
            return new AppSmokeResult("not_set_up", "No app is chosen for this project.");
        }

        if (setup.AppVolumeId != null && volumes.VolumeIdOf(exe) is var here && here != setup.AppVolumeId)
        {
            return new AppSmokeResult("unknown", here == null ? "The drive the app is on is not connected." : "Another drive has the letter of the drive the app was on.");
        }

        var programs = AppRecords.Programs(exe);
        var build = programs.SelectMany(BuildFiles).ToList();
        if (!build.Contains(exe))
        {
            return new AppSmokeResult("unknown", "The app is not there any more.");
        }

        var builtUtc = build.Max(File.GetLastWriteTimeUtc);
        var running = programs.SelectMany(runs.Running).Where(r => r.StartedUtc >= builtUtc).ToList();
        var (crashes, found, logs, logCrash, keepsCrashes) = Look(setup, exe, root, pc, runs, programs, builtUtc);
        var pictures = setup.AppSamples == null ? 0 : ProjectFiles.Files(setup.AppSamples, "*").Count(f => Pictures.Contains(Path.GetExtension(f).ToLowerInvariant()) && File.GetLastWriteTimeUtc(f) >= builtUtc);
        var result = new AppSmokeResult("unknown", string.Empty)
        {
            Launched = running.Count > 0 || logs.Count > 0 || found.Count > 0 || pictures > 0,
            WindowSeen = running.Exists(r => r.HasWindow) || pictures > 0,
            Crashes = found,
            LogErrors = logs.SelectMany(l => l.Text.Split('\n')).Count(l => ErrorMarks.Any(m => l.Contains(m, StringComparison.Ordinal))),
            Screenshots = pictures,
        };
        var (state, reason) =
            found.Count > 0 ? ("failed", $"This build {(found[0].Kind == "hang" ? "stopped answering" : "crashed")}{(found[0].Module.Length > 0 ? $" in {found[0].Module}" : string.Empty)}{(found.Count > 1 ? $", {found.Count} times in all" : string.Empty)}.{(pictures > 0 ? " A screenshot does not change that." : string.Empty)}")
            : logCrash != null ? ("failed", $"A log of this build tells of a crash (\"{logCrash}\").{(pictures > 0 ? " A screenshot does not change that." : string.Empty)}")
            : !result.Launched ? ("unknown", "Nothing shows that this build was opened yet.")
            : crashes == null ? ("unknown", "It was opened, but Windows' crash records cannot be read, so a crash cannot be ruled out.")
            : !result.WindowSeen ? ("unknown", "It was opened and did not crash, but nothing shows its window. Leave it open while you check, or save a screenshot.")
            : logs.Count == 0 && !keepsCrashes ? ("unknown", "It opened and Windows recorded no crash, but many games handle a crash themselves, and no log of this build was found. Choose its log file in Winhance-FS > Projects > Tools and builds.")
            : ("passed", "This build opened, showed its window and has no crash on record.");
        result = result with { State = state, Reason = reason };
        if (!result.Launched)
        {
            return result;
        }

        var endUtc = found.Select(c => c.TimeUtc).Concat(running.Select(r => r.StartedUtc)).Concat(logs.Select(l => l.Utc)).Append(builtUtc).Max();
        var standing = book.Stand(new CheckRun(
            "app-smoke",
            state == "failed" ? EvidenceOutcome.Failed : state == "passed" ? EvidenceOutcome.Passed : EvidenceOutcome.Partial,
            AgentFiles.Hash(string.Join('|', state, reason, endUtc.Ticks, pictures, result.LogErrors)),
            builtUtc,
            endUtc,
            Array.Empty<string>(),
            build.Select(f => new EvidenceInput("app:" + Path.GetFileName(f), ProjectFiles.Fingerprint(f) ?? "gone")).Append(new EvidenceInput(CrashInput, Told(found, logCrash))).ToList(),
            reason)
        {
            Numbers = new Dictionary<string, double> { ["crashes"] = found.Count, ["logErrors"] = result.LogErrors, ["screenshots"] = pictures },
        });
        return result with { ReceiptId = standing.ReceiptId };
    }

    /// <summary>The input <see cref="CrashInput"/> as it is now; null when it cannot be told.</summary>
    public static string? Crashes(ProjectSetup setup, string root, ToolMachine pc, IVolumeGuard volumes, IAppRunSource runs)
    {
        if (setup.AppExe is not { } exe || (setup.AppVolumeId != null && volumes.VolumeIdOf(exe) != setup.AppVolumeId))
        {
            return null;
        }

        var programs = AppRecords.Programs(exe);
        var build = programs.SelectMany(BuildFiles).ToList();
        if (build.Count == 0)
        {
            return null;
        }

        var seen = Look(setup, exe, root, pc, runs, programs, build.Max(File.GetLastWriteTimeUtc));
        return seen.Recorded == null && seen.Found.Count == 0 && seen.LogCrash == null ? null : Told(seen.Found, seen.LogCrash);
    }

    private static string Told(List<AppCrash> found, string? logCrash) => found.Count == 0 && logCrash == null ? "none" : $"{found.Count}{(logCrash == null ? string.Empty : " and in a log")}";

    /// <summary>What tells of crashes of a build: Windows' records (null when they cannot be read), those with the engine's
    /// own, the logs, the crash a log tells of, and whether the engine keeps records at all.</summary>
    private static (List<AppCrash>? Recorded, List<AppCrash> Found, List<(DateTime Utc, string Text)> Logs, string? LogCrash, bool KeepsCrashes) Look(ProjectSetup setup, string exe, string root, ToolMachine pc, IAppRunSource runs, IReadOnlyList<string> programs, DateTime builtUtc)
    {
        var recorded = programs.Select(p => runs.Crashes(p, builtUtc)).ToList();
        var crashes = recorded.Contains(null) ? null : recorded.SelectMany(c => c!).ToList();
        var own = AppRecords.Of(exe, root, pc);
        var logs = (setup.AppLog != null ? new[] { setup.AppLog } : own.Logs).Where(File.Exists).Select(l => (File: l, Utc: File.GetLastWriteTimeUtc(l)))
            .Where(l => l.Utc >= builtUtc).OrderByDescending(l => l.Utc).Take(MaxLogs).Select(l => (l.Utc, Text: ProjectFiles.Tail(l.File)!)).Where(l => l.Text != null).ToList();
        var logCrash = logs.Select(l => CrashMarks.FirstOrDefault(m => l.Text.Contains(m, StringComparison.Ordinal))).FirstOrDefault(m => m != null);

        // The same crash can be with Windows and with the engine, a few seconds apart.
        var known = crashes ?? new List<AppCrash>();
        var found = known.Concat(own.Crashes(builtUtc).Where(c => !known.Exists(k => (k.TimeUtc - c.TimeUtc).Duration() < TimeSpan.FromMinutes(1)))).OrderByDescending(c => c.TimeUtc).ToList();
        return (crashes, found, logs, logCrash, own.KeepsCrashes);
    }

    /// <summary>The program file and what engines put beside it: the stub itself is often the same in every build.</summary>
    internal static List<string> BuildFiles(string exe)
    {
        var folder = Path.GetDirectoryName(exe)!;
        var name = Path.GetFileNameWithoutExtension(exe);
        var data = Path.Combine(folder, name + "_Data");
        return new[]
        {
            exe, Path.Combine(folder, name + ".dll"), Path.Combine(folder, name + ".pck"), Path.Combine(folder, "GameAssembly.dll"),
            Path.Combine(data, "globalgamemanagers"), Path.Combine(data, "data.unity3d"), Path.Combine(data, "Managed", "Assembly-CSharp.dll"),
        }.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList();
    }
}
