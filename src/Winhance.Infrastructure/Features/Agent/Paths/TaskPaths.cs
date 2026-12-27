using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>
/// Finds scheduled tasks that would read or write a letter the project's drive no longer has, such as a nightly backup.
/// Looks at any folder on that letter, in the task and in the script it runs. Tasks are only read.
/// </summary>
internal static partial class TaskPaths
{
    private const int MaxScript = 256 * 1024;

    /// <summary>Windows runs no longer command.</summary>
    private const int MaxLine = 8191;

    private static readonly string[] Scripts = { ".cmd", ".bat", ".ps1" };

    public static IReadOnlyList<BrokenPath> Read(IEnumerable<ScheduledTaskText> tasks, KnownVolume home, VolumeSnapshot now)
    {
        var letters = PathMoves.Roots(home)
            .Where(r => home.Root == null || !PathMoves.Same(r, home.Root))
            .Select(r => (Root: r, Holder: now.Volumes.FirstOrDefault(v => v.Id != home.Id && v.Root != null && PathMoves.Same(v.Root, r))))
            .Where(l => l.Holder != null || home.Root != null || !PathMoves.Same(l.Root, home.LastRoot))
            .ToList();
        return letters.Count == 0
            ? Array.Empty<BrokenPath>()
            : tasks.SelectMany(t => Used(t).Select(u => (Task: t, u.Path, u.Script)))
                .DistinctBy(u => (u.Task.Name, u.Path.ToUpperInvariant()))
                .SelectMany(u => letters.Where(l => u.Path.StartsWith(l.Root, StringComparison.OrdinalIgnoreCase)).Select(l => Tell(u.Task, u.Path, u.Script, home, l.Root, l.Holder, now)))
                .ToList();
    }

    private static BrokenPath Tell(ScheduledTaskText task, string path, string? script, KnownVolume home, string root, KnownVolume? holder, VolumeSnapshot now)
    {
        var there = holder != null && path.Length > root.Length && (Directory.Exists(path) || File.Exists(path)); // a whole drive says nothing

        // Drives take turns at a letter: the task can be for another one that is unplugged now.
        var last = holder != null ? null : now.Volumes.Where(v => v.Id != home.Id && PathMoves.Same(v.LastRoot, root)).MaxBy(v => v.LastSeenUtc);
        var when = task.NextRun is { } next ? $"runs next on {next.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} and" : "is on and";
        var used = script == null ? $"uses {path}" : $"runs {Path.GetFileName(script)}, which uses {path}";
        var letter = holder != null ? $"{root} is {holder.DisplayName} now, not {home.DisplayName}" : $"{home.DisplayName} is not at {root} any more";
        return new BrokenPath(
            "ref-" + AgentFiles.Hash("task|" + task.Name.ToUpperInvariant() + "|" + path.ToUpperInvariant()),
            "scheduled_task",
            task.Name,
            script == null ? "action" : script,
            there || last != null ? "uncertain" : holder != null ? "held_by_other_drive" : home.Root != null ? "moved" : "offline",
            path,
            null,
            $"This task {when} {used}. {letter}.")
        {
            WhyNoFix = (there ? $"{holder!.DisplayName} has that path too, so the task may be right. "
                    : last != null ? $"{last.DisplayName} was at {root} when it was last connected, so the task may be meant for that one. "
                    : string.Empty)
                + (home.Root is { } at
                    ? $"Winhance only reads tasks. On {home.DisplayName} it is {PathMoves.Trim(at)}{path[root.Length..]} now; change it in Task Scheduler."
                    : $"Winhance only reads tasks. Connect {home.DisplayName} before it runs, or turn the task off."),
        };
    }

    /// <summary>The full paths a task's actions name, and the script each one is in.</summary>
    private static IEnumerable<(string Path, string? Script)> Used(ScheduledTaskText task)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(task.Xml).Root!;
        }
        catch (XmlException)
        {
            yield break;
        }

        string? One(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        IEnumerable<XElement> All(string name) => root.Elements().Where(e => e.Name.LocalName == name);

        if (All("Settings").Any(s => string.Equals(One(s, "Enabled")?.Trim(), "false", StringComparison.OrdinalIgnoreCase)))
        {
            yield break;
        }

        foreach (var action in All("Actions").Elements().Where(e => e.Name.LocalName == "Exec"))
        {
            var words = Words($"\"{One(action, "Command")?.Trim().Trim('"')}\" {One(action, "Arguments")}")
                .Append(One(action, "WorkingDirectory")?.Trim().Trim('"') ?? string.Empty).ToList();
            foreach (var path in words.SelectMany(PathsIn))
            {
                yield return (path, null);
            }

            foreach (var script in words.SelectMany(w => PathsIn(Environment.ExpandEnvironmentVariables(w))).Where(w => Scripts.Contains(Path.GetExtension(w), StringComparer.OrdinalIgnoreCase)))
            {
                foreach (var path in Lines(script).SelectMany(Words).SelectMany(PathsIn))
                {
                    yield return (path, script);
                }
            }
        }
    }

    /// <summary>The lines of a script that do something. It is read, never run.</summary>
    private static IReadOnlyList<string> Lines(string script)
    {
        try
        {
            return !File.Exists(script) || new FileInfo(script).Length > MaxScript
                ? Array.Empty<string>()
                : File.ReadAllLines(script).Where(l => !Comment().IsMatch(l)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>The words of a command line. A command handed on to a shell in quotes (<c>cmd /c "robocopy C:\Data D:\Copies"</c>)
    /// is taken apart like a line of its own.</summary>
    private static IEnumerable<string> Words(string line) => line.Length > MaxLine ? Array.Empty<string>() : ShellCommand().Match(line).Groups[1] is { Success: true } inner
        ? Words(line[..(inner.Index - 1)]).Concat(Words(inner.Value.Replace("\\\"", "\"", StringComparison.Ordinal))).Concat(Words(line[(inner.Index + inner.Length + 1)..]))
        : Word().Matches(line).Select(w => w.Value.Replace("\"", string.Empty, StringComparison.Ordinal));

    /// <summary>The full paths in a word such as <c>/log:D:\Logs\a.txt</c>, and drives named by their letter alone
    /// (<c>-backupTarget:D:</c>).</summary>
    private static IEnumerable<string> PathsIn(string word) => FullPath().Matches(word).Select(m => m.Value.TrimEnd('\\', '/'));

    [GeneratedRegex("\\b(?:cmd|powershell|pwsh|bash)(?:\\.exe)?\"?\\s(?:[^\"]*\\s)?(?:/[ck]|-c|-command)\\s+\"(.+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ShellCommand();

    [GeneratedRegex("(?:\"[^\"]*\"|'[^']*'|[^\\s\"])+")]
    private static partial Regex Word();

    [GeneratedRegex("(?<![A-Za-z0-9])[A-Za-z]:(?:[\\\\/][^\"'<>|?*;,=\\r\\n]*|(?=[\\s\"';,)]|\\z))")]
    private static partial Regex FullPath();

    [GeneratedRegex("^\\s*(@?rem\\b|::|#)", RegexOptions.IgnoreCase)]
    private static partial Regex Comment();
}
