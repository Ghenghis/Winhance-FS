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
/// Whether the user's app opened and kept running the last time someone tried it (WF-42), from its build files, its log,
/// its screenshots and what Windows recorded. A crash of this build is a failure whatever else there is.
/// </summary>
internal static class AppSmoke
{
    private static readonly string[] CrashMarks =
    {
        "Crash!!!", "OUTPUTTING STACK TRACE", "Fatal error!", "=== Critical error", "Unhandled Exception", "Unhandled exception.", "EXCEPTION_ACCESS_VIOLATION",
        "Program crashed with signal", "Traceback (most recent call last)", "panicked at",
    };

    private static readonly string[] ErrorMarks = { "ERROR:", "Error:", "SCRIPT ERROR", "NullReferenceException", "Exception:" };

    private static readonly string[] Pictures = { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".mp4", ".webm", ".gif" };

    public static AppSmokeResult Read(ProjectSetup setup, ToolMachine pc, IVolumeGuard volumes, IAppRunSource runs, ReceiptBook book)
    {
        if (setup.AppExe is not { } exe)
        {
            return new AppSmokeResult("not_set_up", "No app is chosen for this project.");
        }

        if (setup.AppVolumeId != null && volumes.VolumeIdOf(exe) is var here && here != setup.AppVolumeId)
        {
            return new AppSmokeResult("unknown", here == null ? "The drive the app is on is not connected." : "Another drive has the letter of the drive the app was on.");
        }

        var build = BuildFiles(exe);
        if (build.Count == 0)
        {
            return new AppSmokeResult("unknown", "The app is not there any more.");
        }

        var builtUtc = build.Max(File.GetLastWriteTimeUtc);
        var running = runs.Running(exe).Where(r => r.StartedUtc >= builtUtc).ToList();
        var crashes = runs.Crashes(exe, builtUtc);
        var log = setup.AppLog ?? UnityLog(exe, pc);
        var logUtc = log != null && File.Exists(log) ? File.GetLastWriteTimeUtc(log) : (DateTime?)null;
        var text = logUtc >= builtUtc ? ProjectFiles.Tail(log!) : null;
        var logCrash = text == null ? null : CrashMarks.FirstOrDefault(m => text.Contains(m, StringComparison.Ordinal));
        var pictures = setup.AppSamples == null ? 0 : ProjectFiles.Files(setup.AppSamples, "*").Count(f => Pictures.Contains(Path.GetExtension(f).ToLowerInvariant()) && File.GetLastWriteTimeUtc(f) >= builtUtc);
        var found = (crashes ?? Array.Empty<AppCrash>()).OrderByDescending(c => c.TimeUtc).ToList();
        var result = new AppSmokeResult("unknown", string.Empty)
        {
            Launched = running.Count > 0 || text != null || found.Count > 0 || pictures > 0,
            WindowSeen = running.Exists(r => r.HasWindow) || pictures > 0,
            Crashes = found,
            LogErrors = text == null ? 0 : text.Split('\n').Count(l => ErrorMarks.Any(m => l.Contains(m, StringComparison.Ordinal))),
            Screenshots = pictures,
        };
        var (state, reason) =
            found.Count > 0 ? ("failed", $"This build {(found[0].Kind == "hang" ? "stopped answering" : "crashed")}{(found[0].Module.Length > 0 ? $" in {found[0].Module}" : string.Empty)}{(found.Count > 1 ? $", {found.Count} times in all" : string.Empty)}.{(pictures > 0 ? " A screenshot does not change that." : string.Empty)}")
            : logCrash != null ? ("failed", $"The log of this build ends in a crash (\"{logCrash}\").{(pictures > 0 ? " A screenshot does not change that." : string.Empty)}")
            : !result.Launched ? ("unknown", "Nothing shows that this build was opened yet.")
            : crashes == null ? ("unknown", "It was opened, but Windows' crash records cannot be read, so a crash cannot be ruled out.")
            : !result.WindowSeen ? ("unknown", "It was opened and did not crash, but nothing shows its window. Leave it open while you check, or save a screenshot.")
            : ("passed", "This build opened, showed its window and has no crash on record.");
        result = result with { State = state, Reason = reason };
        if (!result.Launched)
        {
            return result;
        }

        var endUtc = found.Select(c => c.TimeUtc).Concat(running.Select(r => r.StartedUtc)).Append(logUtc ?? builtUtc).Append(builtUtc).Max();
        var standing = book.Stand(new CheckRun(
            "app-smoke",
            state == "failed" ? EvidenceOutcome.Failed : state == "passed" ? EvidenceOutcome.Passed : EvidenceOutcome.Partial,
            AgentFiles.Hash(string.Join('|', state, reason, endUtc.Ticks, pictures, result.LogErrors)),
            builtUtc,
            endUtc,
            Array.Empty<string>(),
            build.Select(f => new EvidenceInput("app:" + Path.GetFileName(f), ProjectFiles.Fingerprint(f) ?? "gone")).ToList(),
            reason)
        {
            Numbers = new Dictionary<string, double> { ["crashes"] = found.Count, ["logErrors"] = result.LogErrors, ["screenshots"] = pictures },
        });
        return result with { ReceiptId = standing.ReceiptId };
    }

    /// <summary>The program file and what engines put beside it: the stub itself is often the same in every build.</summary>
    private static List<string> BuildFiles(string exe)
    {
        if (!File.Exists(exe))
        {
            return new List<string>();
        }

        var folder = Path.GetDirectoryName(exe)!;
        var name = Path.GetFileNameWithoutExtension(exe);
        var data = Path.Combine(folder, name + "_Data");
        return new[]
        {
            exe, Path.Combine(folder, name + ".dll"), Path.Combine(folder, name + ".pck"), Path.Combine(folder, "GameAssembly.dll"),
            Path.Combine(data, "globalgamemanagers"), Path.Combine(data, "data.unity3d"), Path.Combine(data, "Managed", "Assembly-CSharp.dll"),
        }.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList();
    }

    /// <summary>Where a Unity game writes its log: <c>app.info</c> in its data folder names the maker and the game.</summary>
    private static string? UnityLog(string exe, ToolMachine pc)
    {
        var info = ProjectFiles.Text(Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileNameWithoutExtension(exe) + "_Data", "app.info"), 4096)?.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var root = Path.Combine(pc.Home, "AppData", "LocalLow");
        return info is { Count: >= 2 } ? ProjectFiles.Inside(root, Path.Combine(info[0], info[1], "Player.log")) : null;
    }
}
