using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Reads measured runs and compares two of them (WF-48). A run is a <c>*.perf.json</c> file with the machine, the route
/// and the frame times (or the name of a CSV beside it that has them), or a CSV of PresentMon or Unreal alone, which
/// rarely names its route. Runs of another machine or route are never compared.
/// </summary>
internal static class PerformanceLibrary
{
    public const string Extension = ".perf.json";

    /// <summary>Fewer frames say nothing about the slowest ones.</summary>
    public const int FewestFrames = 100;

    private const int MaxRuns = 100;

    private static readonly string[] Places = { "performance", "perf", "captures", "profiling", "benchmarks" };
    private static readonly string[] FrameColumns = { "frametimems", "msbetweenpresents", "frametime", "frame time", "frame_ms" };
    private static readonly string[] MemoryColumns = { "memorymb", "physicalusedmb", "usedmemorymb", "memory_mb" };
    private static readonly string[] StallColumns = { "stallms", "streamingstallms", "stall_ms" };

    public static IReadOnlyList<PerformanceCapture> Read(ProjectListing listing)
    {
        var files = listing.Files.Where(f => !f.Generated && f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)).ToList();
        var captures = files.OrderByDescending(f => f.ModifiedUtc).Take(MaxRuns).Select(f => FromJson(listing, f)).ToList();
        var used = captures.Select(c => c.Csv).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var alone = listing.Files.Where(f => f.Extension == ".csv" && !used.Contains(f.Relative) && IsPlace(f.Relative))
            .OrderByDescending(f => f.ModifiedUtc).Take(MaxRuns).Select(f => FromCsv(listing, f)).OfType<PerformanceCapture>();
        return captures.Select(c => c.Capture).Concat(alone).OrderByDescending(c => c.CapturedUtc).ToList();
    }

    /// <summary>The newest run against the user's baseline, or else against the newest earlier one of the same route and
    /// machine. With a baseline, only a run made after it is held against it.</summary>
    public static (PerformanceCapture? Before, PerformanceCapture? After) Pair(IReadOnlyList<PerformanceCapture> captures, string? baseline)
    {
        var kept = captures.FirstOrDefault(c => c.File.Equals(baseline, StringComparison.OrdinalIgnoreCase));
        if (kept != null)
        {
            return (kept, captures.FirstOrDefault(c => c.CapturedUtc > kept.CapturedUtc));
        }

        var after = captures.FirstOrDefault();
        var earlier = captures.Skip(1).ToList();
        return (earlier.FirstOrDefault(c => c.Problem == null && Differences(c, after!).Count == 0) ?? earlier.FirstOrDefault(), after);
    }

    /// <summary>Compares two runs. Any doubt that they are comparable ends in "incomparable" or "partial", never in a pass.</summary>
    public static PerformanceComparison Compare(PerformanceCapture? before, PerformanceCapture? after, IReadOnlyList<ReplayResult> replays)
    {
        if (before == null || after == null)
        {
            return new PerformanceComparison("none", before, after, Array.Empty<PerformanceMetric>(), new[] { before == null ? "Two runs are needed for a comparison." : "No run is newer than the baseline yet." });
        }

        var reasons = new[] { before, after }.Where(c => c.Problem != null).Select(c => $"{OutsideText.Name(c.Name)}: {c.Problem}").Concat(Differences(before, after)).ToList();
        if (reasons.Count > 0)
        {
            return new PerformanceComparison("incomparable", before, after, Array.Empty<PerformanceMetric>(), reasons);
        }

        // A run driven by a replay is only as good as that replay.
        var names = new[] { before.Replay, after.Replay }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var off = names.Where(n => replays.FirstOrDefault(r => r.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is not { State: ReplayState.Valid }).ToList();
        if (off.Count > 0)
        {
            return new PerformanceComparison("stale", before, after, Array.Empty<PerformanceMetric>(), off.Select(n => $"The replay {OutsideText.Name(n)} that drove it does not hold any more. Play it again and measure again.").ToList());
        }

        var metrics = new List<PerformanceMetric>
        {
            new("average_frame", before.AverageMs, after.AverageMs, "ms", IsWorse("frame", before.AverageMs, after.AverageMs)),
            new("p95_frame", before.P95Ms, after.P95Ms, "ms", IsWorse("frame", before.P95Ms, after.P95Ms)),
            new("p99_frame", before.P99Ms, after.P99Ms, "ms", IsWorse("frame", before.P99Ms, after.P99Ms)),
        };
        if (before.PeakMemoryMb is { } m1 && after.PeakMemoryMb is { } m2)
        {
            metrics.Add(new PerformanceMetric("peak_memory", m1, m2, "MB", IsWorse("memory", m1, m2)));
        }

        if (before.StallMs is { } s1 && after.StallMs is { } s2)
        {
            metrics.Add(new PerformanceMetric("streaming_stalls", s1, s2, "ms", IsWorse("stalls", s1, s2)));
        }

        if (before.PeakMemoryMb == null || after.PeakMemoryMb == null)
        {
            reasons.Add("Memory was not measured in both runs.");
        }

        if (before.StallMs == null || after.StallMs == null)
        {
            reasons.Add("Streaming stalls were not measured in both runs.");
        }

        if (before.Driver != null && after.Driver != null && before.Driver != after.Driver)
        {
            reasons.Add($"The graphics driver changed ({OutsideText.Name(before.Driver)}, then {OutsideText.Name(after.Driver)}).");
        }

        var unmeasured = before.PeakMemoryMb == null || after.PeakMemoryMb == null || before.StallMs == null || after.StallMs == null;
        return new PerformanceComparison(metrics.Any(m => m.Worse) ? "regression" : unmeasured ? "partial" : "pass", before, after, metrics, reasons);
    }

    /// <summary>More than 5% and more than the measurement wobbles by itself.</summary>
    private static bool IsWorse(string kind, double before, double after) =>
        after > before * 1.05 && after - before > kind switch { "frame" => 0.3, "memory" => 32, _ => 20 };

    /// <summary>What makes two runs incomparable: a difference, or something neither names.</summary>
    private static List<string> Differences(PerformanceCapture a, PerformanceCapture b)
    {
        var found = new List<string>();
        void Must(string what, string? x, string? y, bool needed)
        {
            if (x != null && y != null)
            {
                if (!string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    found.Add($"Another {what}: {OutsideText.Name(x)}, then {OutsideText.Name(y)}.");
                }
            }
            else if (needed || x != y)
            {
                found.Add(x == y ? $"Neither run says which {what} it used." : $"Only one of the runs says which {what} it used.");
            }
        }

        Must("graphics card", a.Gpu, b.Gpu, needed: true);
        Must("route", a.Route, b.Route, needed: true);
        Must("processor", a.Cpu, b.Cpu, needed: false);
        Must("resolution", a.Resolution, b.Resolution, needed: false);
        Must("quality setting", a.Quality, b.Quality, needed: false);
        return found;
    }

    private static (PerformanceCapture Capture, string? Csv) FromJson(ProjectListing listing, ProjectFile file)
    {
        var name = file.Name[..^Extension.Length];
        var capture = new PerformanceCapture(file.Relative, name, file.ModifiedUtc) { Problem = "The file is damaged or not finished." };
        using var json = ToolPins.Json(Path.Combine(listing.Root, file.Relative.Replace('/', '\\')));
        if (json == null || json.RootElement.ValueKind != JsonValueKind.Object)
        {
            return (capture, null);
        }

        var run = json.RootElement;
        var machine = ToolPins.Object(run, "machine") ?? run;
        capture = capture with
        {
            Name = ToolPins.Said(run, "name") ?? name,
            CapturedUtc = DateTimeOffset.TryParse(ToolPins.String(run, "capturedUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : file.ModifiedUtc,
            Gpu = ToolPins.Said(machine, "gpu"),
            Cpu = ToolPins.Said(machine, "cpu"),
            Driver = ToolPins.Said(machine, "driver"),
            Route = ToolPins.Said(run, "route"),
            Resolution = ToolPins.Said(run, "resolution"),
            Quality = ToolPins.Said(run, "quality"),
            Build = ToolPins.Said(run, "build"),
            Replay = ToolPins.Said(run, "replay"),
        };
        List<double> frames = Numbers(run, "frameTimesMs"), memory = Numbers(run, "memoryMb"), stalls = Numbers(run, "stallsMs");
        var hasStalls = run.TryGetProperty("stallsMs", out _);
        string? csv = null;
        if (frames.Count == 0 && ToolPins.String(run, "csv") is { } table)
        {
            var folder = file.Relative.Contains('/') ? file.Relative[..(file.Relative.LastIndexOf('/') + 1)] : string.Empty;
            csv = folder + table.Replace('\\', '/');
            if (ProjectFiles.Inside(listing.Root, csv) is not { } path || Table(path) is not { } columns)
            {
                return (capture with { Problem = "Its CSV is missing or has no frame times." }, csv);
            }

            frames = columns.Frames;
            memory = memory.Count > 0 ? memory : columns.Memory;
            (stalls, hasStalls) = hasStalls ? (stalls, true) : (columns.Stalls, columns.HasStalls);
        }

        var peak = ReplayLibrary.Number(run, "peakMemoryMb") ?? (memory.Count > 0 ? memory.Max() : null);
        return (Measured(capture, frames, peak, hasStalls ? stalls.Sum() : null), csv);
    }

    private static PerformanceCapture? FromCsv(ProjectListing listing, ProjectFile file)
    {
        if (Table(Path.Combine(listing.Root, file.Relative.Replace('/', '\\'))) is not { } table)
        {
            return null;
        }

        string? Fact(string name) => table.Facts.TryGetValue(name, out var said) ? OutsideText.Short(said) : null;
        return Measured(
            new PerformanceCapture(file.Relative, Path.GetFileNameWithoutExtension(file.Name), file.ModifiedUtc)
            {
                Gpu = Fact("gpu"),
                Cpu = Fact("cpu"),
                Build = Fact("buildversion"),
                Route = Fact("route"),
            },
            table.Frames,
            table.Memory.Count > 0 ? table.Memory.Max() : null,
            table.HasStalls ? table.Stalls.Sum() : null);
    }

    private static PerformanceCapture Measured(PerformanceCapture capture, List<double> frames, double? memory, double? stalls)
    {
        frames.RemoveAll(f => f <= 0);
        frames.Sort();
        double At(double part) => frames[(int)Math.Ceiling(frames.Count * part) - 1];
        return frames.Count < FewestFrames
            ? capture with { Frames = frames.Count, Problem = $"It has {frames.Count} frames; at least {FewestFrames} are needed." }
            : capture with { Frames = frames.Count, AverageMs = frames.Average(), P95Ms = At(0.95), P99Ms = At(0.99), PeakMemoryMb = memory, StallMs = stalls, Problem = null };
    }

    private sealed record FrameTable(List<double> Frames, List<double> Memory, List<double> Stalls, bool HasStalls, Dictionary<string, string> Facts);

    /// <summary>The frame times of a CSV, and what Unreal writes about the machine in its last lines; null without them.</summary>
    private static FrameTable? Table(string path)
    {
        var lines = ProjectFiles.Text(path, 64 * 1024 * 1024)?.Split('\n') ?? Array.Empty<string>();
        var head = Array.FindIndex(lines, l => Cells(l).Any(c => FrameColumns.Contains(c.ToLowerInvariant())));
        if (head is < 0 or > 20)
        {
            return null;
        }

        var names = Cells(lines[head]).Select(c => c.ToLowerInvariant()).ToList();
        int Column(string[] known) => names.FindIndex(known.Contains);
        int frame = Column(FrameColumns), memory = Column(MemoryColumns), stall = Column(StallColumns);
        var table = new FrameTable(new(), new(), new(), stall >= 0, new(StringComparer.OrdinalIgnoreCase));
        foreach (var line in lines.Skip(head + 1))
        {
            var cells = Cells(line);
            for (var i = 0; i + 1 < cells.Length && cells[0].StartsWith('['); i += 2)
            {
                table.Facts.TryAdd(cells[i].Trim('[', ']'), cells[i + 1]);
            }

            Add(table.Frames, cells, frame);
            Add(table.Memory, cells, memory);
            Add(table.Stalls, cells, stall);
        }

        return table.Frames.Count == 0 ? null : table;
    }

    private static void Add(List<double> to, string[] cells, int column)
    {
        if (column >= 0 && column < cells.Length && double.TryParse(cells[column], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
        {
            to.Add(number);
        }
    }

    private static string[] Cells(string line) => line.Split(',').Select(c => c.Trim().Trim('"')).ToArray();

    private static List<double> Numbers(JsonElement json, string name) =>
        json.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).Where(double.IsFinite).ToList()
            : new List<double>();

    private static bool IsPlace(string file) =>
        file.Split('/')[..^1].Any(f => Places.Contains(f.ToLowerInvariant()));
}
