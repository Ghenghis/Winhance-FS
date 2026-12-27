using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Reads what a check depended on as it is now, and runs a check once (see <see cref="IEvidenceChecks"/>, WF-05). It
/// reads these inputs itself; other names are asked of the registered <see cref="IEvidenceInputSource"/>s:
/// <list type="bullet">
/// <item><c>file:relative/path</c> and <c>folder:relative/path</c>: SHA-256 of the contents (of a folder: of every name
/// and content in it, so that a new file counts too; a folder with a link in it cannot be told, because what lies behind
/// the link can change);</item>
/// <item><c>commit</c>, <c>project</c>: the commit checked out, and what the project is recognised by;</item>
/// <item><c>volume</c>: the drive and how often it was attached, for measurements that a reconnection makes worthless;</item>
/// <item><c>windows</c>: the version of Windows;</item>
/// <item><c>policy</c>: the rules this version of Winhance judges results by;</item>
/// <item><c>result</c>: names the outcome itself, so it is always what it was.</item>
/// </list>
/// Nothing of the project is run, and links out of it are not followed.
/// </summary>
public sealed class EvidenceChecks(EvidenceStore store, IVolumeIdentityService volumes, IAgentJobBoard jobs, IReadBudget budget, IEnumerable<IEvidenceInputSource>? sources = null, IVolumeLeases? leases = null) : IEvidenceChecks
{
    /// <summary>The fingerprint of a file or folder that is not there.</summary>
    public const string Missing = "gone";

    /// <summary>Goes up when the rules change by which a result is called passed, so that what was judged by the old ones is
    /// looked at again.</summary>
    public const string Policy = "1";

    private const int Chunk = 1024 * 1024;

    private readonly IReadOnlyList<IEvidenceInputSource> _sources = sources?.ToList() ?? new List<IEvidenceInputSource>();

    /// <inheritdoc/>
    public EvidenceCost Cost(string projectId, string checkId) =>
        volumes.Locate(projectId) is { State: ProjectState.Ready, Path: { } root } ? Measure(root, Wanted(projectId, checkId), stopWhenLarge: true, default) : new EvidenceCost(0, 0);

    /// <inheritdoc/>
    public async Task<EvidenceDecision> LookAsync(string projectId, string checkId, ReadPriority priority = ReadPriority.Interactive, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<EvidenceInput> now = Array.Empty<EvidenceInput>();
        if (volumes.Locate(projectId) is { State: ProjectState.Ready } at)
        {
            now = await ReadAsync(at, Wanted(projectId, checkId), priority, progress, cancellationToken).ConfigureAwait(false);
        }

        return store.Look(projectId, checkId, now);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<EvidenceInput>> ReadAsync(ProjectLocation at, IReadOnlyList<EvidenceInput> like, ReadPriority priority = ReadPriority.Interactive, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(at);
        ArgumentNullException.ThrowIfNull(like);
        var readsFiles = like.Any(i => i.Name.StartsWith("file:", StringComparison.Ordinal) || i.Name.StartsWith("folder:", StringComparison.Ordinal));
        return DriveWork.ReadAsync(leases, new[] { readsFiles ? at.Volume?.Id : null }, "Evidence check", token => ReadNowAsync(at, like, priority, progress, token), cancellationToken, new ReadPace(budget, priority));
    }

    private async Task<IReadOnlyList<EvidenceInput>> ReadNowAsync(ProjectLocation at, IReadOnlyList<EvidenceInput> like, ReadPriority priority, IAgentJobProgress? progress, CancellationToken cancellationToken)
    {
        var root = at.Path ?? throw new DirectoryNotFoundException(at.Problem ?? "The project is not there now.");
        var read = new List<EvidenceInput>();
        var (bytes, total) = (0L, progress == null ? 0 : Measure(root, like, stopWhenLarge: false, cancellationToken).Bytes);
        var all = like.DistinctBy(i => i.Name).ToList(); // a new list for each reading: a source looks things up once for it
        foreach (var input in all)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? now;
            if (input.Name == "result")
            {
                now = input.Fingerprint;
            }
            else if (input.Name.StartsWith("file:", StringComparison.Ordinal) || input.Name.StartsWith("folder:", StringComparison.Ordinal))
            {
                var ends = input.Fingerprint.StartsWith(ProjectFiles.OfEnds, StringComparison.Ordinal) && input.Name.StartsWith("file:", StringComparison.Ordinal);
                if (!ends && input.Fingerprint.Length > 0 && input.Fingerprint != Missing && !input.Fingerprint.All(char.IsAsciiHexDigit))
                {
                    continue; // hashed in another way: it cannot be told whether it is the same
                }

                try
                {
                    now = !ends ? await ContentAsync(root, input.Name).ConfigureAwait(false)
                        : Inside(root, input.Name) is not { } large ? null
                        : !File.Exists(large) ? Missing
                        : ProjectFiles.Fingerprint(large) is { } hash && hash.StartsWith(ProjectFiles.OfEnds, StringComparison.Ordinal) ? hash : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    now = null; // in use, damaged or not ours to read: it cannot be told
                }

                if (now is null or Missing)
                {
                    StillThere(at);
                }
            }
            else
            {
                now = Known(at, input.Name) ?? _sources.FirstOrDefault(s => s.Reads(input.Name))?.Read(at, input.Name, all);
            }

            if (now != null)
            {
                // Receipts may hold the first part of a hash, or capitals: the same contents keep the same words.
                var same = input.Fingerprint.Length >= 16 && now.StartsWith(input.Fingerprint, StringComparison.OrdinalIgnoreCase);
                read.Add(new EvidenceInput(input.Name, same ? input.Fingerprint : now));
            }
        }

        return read;

        async Task<string?> ContentAsync(string project, string name)
        {
            if (Inside(project, name) is not { } path)
            {
                return null;
            }

            if (name.StartsWith("file:", StringComparison.Ordinal))
            {
                return File.Exists(path) ? await HashAsync(path).ConfigureAwait(false) : Missing;
            }

            if (!Directory.Exists(path))
            {
                return Missing;
            }

            var files = FilesIn(path).ToList();
            if (files.Any(f => f.IsLink))
            {
                return null;
            }

            var lines = new StringBuilder();
            foreach (var (file, relative, _) in files.OrderBy(f => f.Relative, StringComparer.Ordinal))
            {
                lines.Append(relative).Append('|').Append(await HashAsync(file).ConfigureAwait(false)).Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString()))).ToLowerInvariant();
        }

        async Task<string> HashAsync(string path)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (file.ConfigureAwait(false))
            {
                var (length, written) = (file.Length, File.GetLastWriteTimeUtc(path));
                var buffer = new byte[(int)Math.Clamp(length, 1, Chunk)];
                for (long done = 0; done < length;)
                {
                    await budget.WaitAsync(path, Math.Min(buffer.Length, length - done), priority, cancellationToken).ConfigureAwait(false);
                    var n = await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, n);
                    (done, bytes) = (done + n, bytes + n);
                    progress?.Report(bytes, Math.Max(bytes, total), "bytes");
                }

                if (file.Length != length || File.GetLastWriteTimeUtc(path) != written)
                {
                    throw new IOException("The file changed while it was read.");
                }
            }

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
    }

    /// <inheritdoc/>
    public EvidenceRun Run(string projectId, string checkId, IReadOnlyList<EvidenceInput> inputs, Func<IAgentJobProgress, CancellationToken, Task<EvidenceResult>> work)
    {
        ArgumentException.ThrowIfNullOrEmpty(checkId);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(work);
        var decision = store.Look(projectId, checkId, inputs);
        if (decision.Decision is "reuse" or "invalidate")
        {
            return new EvidenceRun(decision, null);
        }

        EvidenceReceipt? receipt = null;
        var key = string.Join('\n', inputs.OrderBy(i => i.Name, StringComparer.Ordinal).Select(i => i.Name + "=" + i.Fingerprint).Prepend(projectId));
        var ticket = jobs.Start(
            "check:" + checkId,
            key,
            async (progress, token) =>
            {
                var started = DateTime.UtcNow;
                var result = await work(progress, token).ConfigureAwait(false);
                receipt = new EvidenceReceipt("rcp-" + Guid.NewGuid().ToString("N"), projectId, checkId, result.Outcome, inputs, started, DateTime.UtcNow)
                {
                    Summary = result.Summary,
                    Numbers = result.Numbers,
                    LocalRefs = result.LocalRefs,
                };
                return new { receiptId = receipt.Id, checkId, outcome = result.Outcome, summary = result.Summary, numbers = result.Numbers };
            },
            () => store.Record(receipt!)); // only for the worker whose result counts
        store.Begin(projectId, checkId, inputs, ticket.JobId);
        return new EvidenceRun(ticket.Joined ? decision with { Decision = "join", JobId = ticket.JobId } : decision, ticket);
    }

    private static EvidenceCost Measure(string root, IReadOnlyList<EvidenceInput> inputs, bool stopWhenLarge, CancellationToken cancellationToken)
    {
        var cost = new EvidenceCost(0, 0);
        foreach (var name in inputs.Select(i => i.Name))
        {
            if (Inside(root, name) is not { } path)
            {
                continue;
            }

            try
            {
                foreach (var file in name.StartsWith("folder:", StringComparison.Ordinal) ? FilesIn(path).Where(f => !f.IsLink).Select(f => f.Path) : new[] { path })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    cost = new EvidenceCost(cost.Files + 1, cost.Bytes + (File.Exists(file) ? new FileInfo(file).Length : 0));
                    if (stopWhenLarge && cost.IsLarge)
                    {
                        return cost;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Reading it will say what is wrong.
            }
        }

        return cost;
    }

    /// <summary>The full path of a <c>file:</c> or <c>folder:</c> input; null when it is not a plain place in the project
    /// or goes through a link.</summary>
    internal static string? Inside(string root, string name)
    {
        var relative = name[(name.IndexOf(':', StringComparison.Ordinal) + 1)..].Replace('/', '\\');
        if (!(name.StartsWith("file:", StringComparison.Ordinal) || name.StartsWith("folder:", StringComparison.Ordinal))
            || relative.Contains(':', StringComparison.Ordinal) || relative.StartsWith('\\')
            || relative.Split('\\').Any(p => p == ".." || p.EndsWith(' ') || (p.Length > 0 && p != "." && p.EndsWith('.'))))
        {
            return null;
        }

        var path = root;
        foreach (var part in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, part);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // It is not there, which is an answer too.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        return path;
    }

    /// <summary>Every file and link below a folder, Git's own folder left out. Links are named, not followed.</summary>
    private static IEnumerable<(string Path, string Relative, bool IsLink)> FilesIn(string folder)
    {
        return !Directory.Exists(folder)
            ? Array.Empty<(string, string, bool)>()
            : new System.IO.Enumeration.FileSystemEnumerable<(string, string, bool)>(
                folder,
                (ref System.IO.Enumeration.FileSystemEntry e) => (e.ToFullPath(), Path.GetRelativePath(folder, e.ToFullPath()).Replace('\\', '/'), IsLink(ref e)),
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry e) => !e.IsDirectory || (IsLink(ref e) && !IsGit(ref e)),
                ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry e) => !IsLink(ref e) && !IsGit(ref e),
            };

        static bool IsLink(ref System.IO.Enumeration.FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) != 0;
        static bool IsGit(ref System.IO.Enumeration.FileSystemEntry e) => e.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Known(ProjectLocation at, string name) => name switch
    {
        "commit" => ProjectMarkers.Head(at.Path!).Commit,
        "project" => at.Project.Marker,
        "volume" => at.Volume == null ? null : $"{at.Volume.Id}:{at.Volume.Generation.ToString(CultureInfo.InvariantCulture)}",
        "windows" => Environment.OSVersion.Version.ToString(),
        "policy" => Policy,
        _ => null,
    };

    /// <summary>The inputs to read: those of the check that runs now and of its last receipt.</summary>
    private IReadOnlyList<EvidenceInput> Wanted(string projectId, string checkId)
    {
        var last = store.Of(projectId).FirstOrDefault(r => r.CheckId == checkId)?.Inputs ?? Array.Empty<EvidenceInput>();
        return store.Running(projectId, checkId) is { } run ? last.Concat(run.Inputs).DistinctBy(i => i.Name).ToList() : last;
    }

    /// <summary>A drive that went away must not look like files that were deleted.</summary>
    private void StillThere(ProjectLocation at)
    {
        if (volumes.Locate(at.Project.Id) is not { State: ProjectState.Ready } now || now.Volume?.Generation != at.Volume?.Generation)
        {
            throw new DirectoryNotFoundException("The project's drive was disconnected or changed while it was read.");
        }
    }
}
