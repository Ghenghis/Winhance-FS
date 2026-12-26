using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Holds the long reads of every area to the shared reading limit (WF-41). <see cref="DriveWork"/> sets it for the work it
/// runs: a file that work opens with <see cref="Open"/>, however deep in it, then waits for its turn megabyte by megabyte.
/// Outside such work a file is read as ever.
/// </summary>
/// <param name="Priority">Background for what assistants started as a job, interactive while someone waits.</param>
public sealed record ReadPace(IReadBudget Budget, ReadPriority Priority)
{
    private static readonly AsyncLocal<Meter?> Now = new();

    /// <summary>Sets the pace for the rest of the async method that calls this, and for all it calls.</summary>
    internal void Begin(CancellationToken cancellationToken) => Now.Value = new Meter(this, cancellationToken);

    /// <summary>Opens a file for reading.</summary>
    internal static FileStream Open(string path, FileShare share, int bufferSize = 4096, FileOptions options = FileOptions.None) =>
        Now.Value is { } meter ? new PacedFile(meter, path, share, bufferSize, options) : new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize, options);

    /// <summary>Counts what was read of a file that is not opened with <see cref="Open"/>.</summary>
    internal static void Count(string path, int bytes) => Now.Value?.Wait(path, bytes);

    private sealed class Meter(ReadPace pace, CancellationToken stop)
    {
        private readonly Dictionary<string, long> _owed = new(StringComparer.OrdinalIgnoreCase);

        public void Wait(string path, int bytes) => WaitAsync(path, bytes).GetAwaiter().GetResult();

        public Task WaitAsync(string path, int bytes)
        {
            path = ExactPath.Normal(path);
            var due = Due(Path.GetPathRoot(path) ?? string.Empty, bytes);
            return due == 0 ? Task.CompletedTask : pace.Budget.WaitAsync(path, due, pace.Priority, stop);
        }

        /// <summary>Small files are counted together: asking for each would take longer than reading it.</summary>
        private long Due(string root, int bytes)
        {
            lock (_owed)
            {
                var owed = _owed.GetValueOrDefault(root) + bytes;
                var isTurn = owed >= SharedReadBudget.Turn;
                _owed[root] = isTurn ? 0 : owed;
                return isTurn ? owed : 0;
            }
        }
    }

    /// <summary>Every other way to read a derived file stream ends in one of these two.</summary>
    private sealed class PacedFile(Meter meter, string path, FileShare share, int bufferSize, FileOptions options)
        : FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize, options)
    {
        private readonly string _path = path;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            meter.Wait(_path, read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await base.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            await meter.WaitAsync(_path, read).ConfigureAwait(false);
            return read;
        }
    }
}
