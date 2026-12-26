using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>
/// Backup guards as one file each (see <see cref="IBackupGuards"/>). A guard passes only when every path is still on the
/// drive it was made for, that drive is certain and healthy enough, and there is something to back up: an empty source
/// would make a mirroring backup empty the copy.
/// </summary>
public sealed class BackupGuards(IVolumeIdentityService volumes, IVolumeHealth? health = null, string? folder = null, Func<DateTime>? clock = null) : IBackupGuards
{
    /// <summary>The MCP server's option for the check before a backup.</summary>
    public const string CheckOption = "--check-backup";

    /// <summary>The server's exit code for "the backup may run". It is not 0: a server from before this option ignores it
    /// and ends with 0, whatever the drives are.</summary>
    public const int MayRun = 42;

    /// <summary>What a server that can do the check says about itself in its version information (Comments), so that it can be
    /// told from an older one without starting it.</summary>
    public const string CheckerMark = "Checks backup guards: --check-backup ends with 42 when the backup may run.";

    /// <summary>The log, beside the command files, which write to it too when there is no checker.</summary>
    public const string LogName = "guards.log";

    private const int MostLogBytes = 256 * 1024;

    private readonly string _folder = folder ?? AgentFiles.Folder("guards");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>Gets where the guards, their command files and the log are.</summary>
    public string Folder => _folder;

    private string LogFile => Path.Combine(_folder, LogName);

    /// <inheritdoc/>
    public IReadOnlyList<BackupGuard> All() => !Directory.Exists(_folder)
        ? Array.Empty<BackupGuard>()
        : Directory.GetFiles(_folder, "grd-*.json").Select(AgentFiles.Read<BackupGuard>).Where(IsWhole).Select(g => g!).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <inheritdoc/>
    public GuardedPath Describe(string path)
    {
        var full = DrivePaths.Full(path);
        var volume = DrivePaths.VolumeAt(volumes.Current(), full) ?? throw new InvalidOperationException($"{full} is not on a connected local drive.");
        if (volume.Match != VolumeMatch.Unique)
        {
            throw new InvalidOperationException($"{full}: {volume.Problem}");
        }

        return DrivePaths.HasLink(full)
            ? throw new InvalidOperationException($"{full} goes through a link to another place. Choose the real folder.")
            : new GuardedPath(full, volume.Id, volume.DisplayName);
    }

    public BackupGuard? Get(string id) => AgentFiles.IsId(id, "grd-") && AgentFiles.Read<BackupGuard>(FileOf(id)) is { } guard && IsWhole(guard) && guard.Id == id ? guard : null;

    /// <summary>Only an approved plan saves or removes a guard.</summary>
    internal void Save(BackupGuard guard) => AgentFiles.Write(FileOf(guard.Id), guard);

    internal void Remove(string id) => File.Delete(FileOf(id));

    /// <inheritdoc/>
    public BackupVerdict Check(string guardId) => Check(guardId, null);

    /// <param name="problem">Something else that would stop the backup.</param>
    internal BackupVerdict Check(string guardId, string? problem)
    {
        var guard = Get(guardId);
        var problems = new List<string>();
        if (guard == null)
        {
            problems.Add("There is no such backup guard, or its file is damaged.");
        }
        else
        {
            var now = volumes.Current();
            problems.AddRange(guard.Sources.Select(p => Problem(now, p) ?? Empty(p)).OfType<string>());
            problems.AddRange(guard.Destinations.Select(p => Problem(now, p)).OfType<string>());
            problems = problems.Append(problem).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        }

        Note(problems.Count == 0 ? $"OK {guard!.Name}" : $"STOPPED {guard?.Name ?? "unknown guard"}: {string.Join(" ", problems)} No files were written.");
        return new BackupVerdict(problems.Count == 0, problems);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> Log(int lines)
    {
        try
        {
            return File.Exists(LogFile) ? File.ReadLines(LogFile).TakeLast(lines).Reverse().ToList() : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Why a path must not be used; null when its letter still means the drive it was made for.</summary>
    private string? Problem(VolumeSnapshot now, GuardedPath path)
    {
        var letter = (Path.GetPathRoot(path.Path) ?? string.Empty).TrimEnd('\\');
        var here = DrivePaths.VolumeAt(now, path.Path);
        var home = now.Volumes.FirstOrDefault(v => v.Id == path.VolumeId);
        if (here?.Id != path.VolumeId)
        {
            return (here == null ? $"{letter} is not connected; {path.Drive} was expected there." : $"{letter} is {here.DisplayName} now, a different drive than {path.Drive}.")
                + (home is { IsOnline: true } ? $" {path.Drive} is at {home.Root} now." : string.Empty);
        }

        if (here.Match != VolumeMatch.Unique)
        {
            return $"{letter} cannot be told from another drive. {here.Problem}";
        }

        if (health?.Of(here.Id) is { State: VolumeIoState.Stop } bad)
        {
            return $"{letter} ({here.DisplayName}) must be left alone. {bad.Reason}";
        }

        return DrivePaths.HasLink(path.Path) ? $"{path.Path} now goes through a link to another place." : null;
    }

    private static string? Empty(GuardedPath source)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(source.Path).Any() ? null : $"{source.Path} is empty, so a mirroring backup would empty the copy.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{source.Path} cannot be read: {ex.Message}";
        }
    }

    private void Note(string text)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            if (new FileInfo(LogFile) is { Exists: true, Length: > MostLogBytes })
            {
                File.WriteAllLines(LogFile, File.ReadLines(LogFile).TakeLast(500).ToList());
            }

            File.AppendAllText(LogFile, $"{_clock().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)} {text.ReplaceLineEndings(" ")}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the answer still stands (the caller prints it); only the log line is lost
        }
    }

    private static bool IsWhole(BackupGuard? guard) => guard is { Sources.Count: > 0, Destinations.Count: > 0 };

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");
}
