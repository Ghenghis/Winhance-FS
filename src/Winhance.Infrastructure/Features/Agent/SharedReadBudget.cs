using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>What a path is read through: everything with the same key shares one limit.</summary>
/// <param name="Limit">MB a second; 0 for none.</param>
internal sealed record ReadRoute(string Key, int Limit);

/// <summary>
/// One reading limit for all programs of this user (see <see cref="IReadBudget"/>, WF-41). For each controller a small
/// file says when the next read may start. Whoever wants to read moves that time on by what its read takes at the limit
/// and waits for its own turn, so the total stays below the limit and two readers take turns, megabyte by megabyte. Time
/// nobody used is not saved up, so after a pause nobody bursts or gets ahead.
/// </summary>
public sealed class SharedReadBudget : IReadBudget
{
    /// <summary>The most that is read in one turn.</summary>
    internal const int Turn = 1024 * 1024;

    /// <summary>How long background reading holds back after an interactive read.</summary>
    internal static readonly TimeSpan Yield = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    private readonly string _folder;
    private readonly Func<string, ReadRoute> _route;
    private readonly IBuildActivity? _builds;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _limitsLock = new();
    private (DateTime ReadUtc, ReadingLimits Value) _limits;

    public SharedReadBudget(IVolumeIdentityService volumes, IUsbLinkService usb, IBuildActivity? builds = null, string? folder = null)
        : this(folder ?? AgentFiles.Folder("budget"), null, builds, null, null)
    {
        _route = new RouteFinder(volumes, usb, () => Limits).Find;
    }

    internal SharedReadBudget(string folder, Func<string, ReadRoute>? route, IBuildActivity? builds, Func<DateTime>? clock, Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _folder = folder;
        _route = route ?? (_ => new ReadRoute("all", 0));
        _builds = builds;
        _clock = clock ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <inheritdoc/>
    public string? BackgroundPause => Limits.PauseForBuilds && _builds?.IsBuilding() == true ? "build" : null;

    /// <inheritdoc/>
    public ReadingLimits Limits
    {
        get
        {
            lock (_limitsLock)
            {
                if ((_clock() - _limits.ReadUtc).Duration() > TimeSpan.FromSeconds(2) || _limits.Value == null) // also when the clock was set back
                {
                    _limits = (_clock(), AgentFiles.Read<ReadingLimits>(LimitsFile) ?? new ReadingLimits());
                }

                return _limits.Value;
            }
        }

        set
        {
            lock (_limitsLock)
            {
                AgentFiles.Write(LimitsFile, value);
                _limits = (_clock(), value);
            }
        }
    }

    private string LimitsFile => Path.Combine(_folder, "limits.json");

    /// <inheritdoc/>
    public async Task WaitAsync(string path, long bytes, ReadPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var route = _route(path);
        while (bytes > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (priority == ReadPriority.Background && BackgroundPause != null)
            {
                await _delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }

            var turn = (int)Math.Min(bytes, Turn);
            if (Reserve(route, turn, priority) is { } wait)
            {
                bytes -= turn;
                if (wait > TimeSpan.Zero)
                {
                    await _delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await _delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>MB a second a drive can give away without being slow for its user, by how it is connected.</summary>
    internal static int Automatic(bool external, UsbSpeedClass speed) => !external ? 500 : speed switch
    {
        UsbSpeedClass.LowSpeed or UsbSpeedClass.FullSpeed => 1,
        UsbSpeedClass.HighSpeed => 24,
        UsbSpeedClass.SuperSpeed => 250,
        UsbSpeedClass.SuperSpeedPlus => 500,
        _ => 100,
    };

    /// <summary>Takes the next turn: how long to wait for it, or null when an interactive reader goes first.</summary>
    private TimeSpan? Reserve(ReadRoute route, int bytes, ReadPriority priority)
    {
        Directory.CreateDirectory(_folder);
        using var file = ExclusiveFile.Open(FileOf(route));
        Span<byte> state = stackalloc byte[16];
        state.Clear();
        file.ReadAtLeast(state, state.Length, throwOnEndOfStream: false);
        var now = _clock();
        var next = At(BitConverter.ToInt64(state), now);
        var interactive = At(BitConverter.ToInt64(state[8..]), now);
        if (priority == ReadPriority.Background && now < interactive)
        {
            return null;
        }

        var start = next > now ? next : now;
        var end = route.Limit > 0 ? start + TimeSpan.FromSeconds(bytes / (route.Limit * 1024.0 * 1024.0)) : start;
        BitConverter.TryWriteBytes(state, end.Ticks);
        BitConverter.TryWriteBytes(state[8..], (priority == ReadPriority.Interactive ? end + Yield : interactive).Ticks);
        file.Position = 0;
        file.Write(state);
        return start - now;
    }

    /// <summary>A time read from the file; one far ahead (a damaged file, or the PC's clock was set back) counts as now.</summary>
    private static DateTime At(long ticks, DateTime now) =>
        ticks > 0 && ticks <= (now + Longest).Ticks ? new DateTime(ticks, DateTimeKind.Utc) : now;

    private string FileOf(ReadRoute route) => Path.Combine(_folder, "turn-" + AgentFiles.Hash(route.Key) + ".bin");

    /// <summary>Finds the controller a path is read through, once for each time its drive is attached.</summary>
    private sealed class RouteFinder(IVolumeIdentityService volumes, IUsbLinkService usb, Func<ReadingLimits> limits)
    {
        private readonly ConcurrentDictionary<(string Id, int Generation), (string Key, bool External, UsbSpeedClass Speed)> _known = new();
        private readonly ConcurrentDictionary<string, (long At, ReadRoute Route)> _recent = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Asked before every megabyte, so the drives are looked at every two seconds only.</summary>
        public ReadRoute Find(string path)
        {
            var root = Path.GetPathRoot(path) ?? string.Empty;
            if (_recent.TryGetValue(root, out var recent) && Environment.TickCount64 - recent.At < 2000)
            {
                return recent.Route;
            }

            var route = Look(path);
            _recent[root] = (Environment.TickCount64, route);
            return route;
        }

        private ReadRoute Look(string path)
        {
            var id = volumes.VolumeIdOf(path);
            if (id == null || volumes.Current().Volumes.FirstOrDefault(v => v.Id == id) is not { } volume)
            {
                return new ReadRoute("other", limits().External ?? Automatic(true, UsbSpeedClass.Unknown)); // a network place
            }

            var (key, external, speed) = _known.GetOrAdd((volume.Id, volume.Generation), _ =>
                volume.IsExternal && usb.Diagnose(volume.Id) is { Bottleneck: not "not_usb" } link
                    ? ("usb:" + link.Controller, true, link.Negotiated)
                    : ("volume:" + volume.Id, volume.IsExternal, UsbSpeedClass.Unknown));
            var set = external ? limits().External : limits().Internal;

            // Several enclosures on one controller share its turns; each turn is as long as the slower link needs.
            return new ReadRoute(key, set ?? Automatic(external, speed));
        }
    }
}
