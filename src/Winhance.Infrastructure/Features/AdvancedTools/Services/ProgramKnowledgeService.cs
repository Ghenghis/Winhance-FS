using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Plan G2: what common processes and Windows services are, who makes them, whether ending or stopping them is safe,
/// what breaks and how to undo it. The files ship inside the app (<c>Knowledge/processes.json</c> and
/// <c>services.json</c>); a newer file with a higher <c>version</c> in <c>%LocalAppData%\Winhance\Knowledge</c> adds to
/// and overrides them. Items not in either say "unknown", never "safe". The guard lists Memory Cleaner enforces
/// (<see cref="MemoryCleanerService.CoreSystemProcesses"/>, <see cref="MemoryCleanerService.EssentialServices"/>) always
/// win over a file. Sources and licences: <c>docs/KNOWLEDGE_BASE.md</c>.
/// </summary>
public sealed partial class ProgramKnowledgeService : IProgramKnowledgeService
{
    private static readonly Lazy<ProgramKnowledgeService> LazyShared = new(() => new ProgramKnowledgeService(DefaultFolder()));

    private readonly Dictionary<string, Row> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Row> _services = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new instance reading the shipped files and, when given, newer files in <paramref name="updateFolder"/>.</summary>
    public ProgramKnowledgeService(string? updateFolder = null)
    {
        var processVersion = Load("processes", "processes", 5, _processes, updateFolder);
        var serviceVersion = Load("services", "services", 4, _services, updateFolder);
        Versions = (processVersion, serviceVersion);
    }

    /// <summary>Gets the instance the app shares.</summary>
    public static ProgramKnowledgeService Shared => LazyShared.Value;

    /// <inheritdoc />
    public int ProcessCount => _processes.Count;

    /// <inheritdoc />
    public int ServiceCount => _services.Count;

    /// <inheritdoc />
    public (int Processes, int Services) Versions { get; }

    /// <inheritdoc />
    public KnowledgeEntry DescribeProcess(string name, string? fileDescription = null, string? company = null)
    {
        name ??= string.Empty;
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var guarded = MemoryCleanerService.CoreSystemProcesses.Contains(name) || MemoryCleanerService.CoreSystemProcesses.Contains(bare + ".exe");
        if (_processes.TryGetValue(name, out var row) || _processes.TryGetValue(bare, out row) || _processes.TryGetValue(bare + ".exe", out row))
        {
            var verdict = guarded ? SafetyVerdict.Never : row.Verdict;
            return new KnowledgeEntry(name, row.What, row.Publisher, verdict, row.Effect, ProcessUndo(verdict), KnowledgeSource.KnowledgeBase);
        }

        if (guarded)
        {
            return new KnowledgeEntry(name, fileDescription ?? "Part of Windows", "Microsoft", SafetyVerdict.Never, "Windows needs it", ProcessUndo(SafetyVerdict.Never), KnowledgeSource.KnowledgeBase);
        }

        var described = !string.IsNullOrWhiteSpace(fileDescription);
        return new KnowledgeEntry(
            name,
            described ? fileDescription!.Trim() : "Not in the knowledge base",
            string.IsNullOrWhiteSpace(company) ? null : company.Trim(),
            SafetyVerdict.Unknown,
            "Unknown: end it only if you know what it is",
            ProcessUndo(SafetyVerdict.Unknown),
            described ? KnowledgeSource.Description : KnowledgeSource.None);
    }

    /// <inheritdoc />
    public KnowledgeEntry DescribeService(string name, string? displayName = null, string? description = null)
    {
        name ??= string.Empty;
        var bare = PerUserSuffix().Replace(name, string.Empty);
        var guarded = MemoryCleanerService.EssentialServices.Contains(name) || MemoryCleanerService.EssentialServices.Contains(bare);
        if (_services.TryGetValue(name, out var row) || _services.TryGetValue(bare, out row))
        {
            var verdict = guarded ? SafetyVerdict.Never : row.Verdict;
            return new KnowledgeEntry(name, row.What, row.Publisher, verdict, row.Effect, ServiceUndo(verdict), KnowledgeSource.KnowledgeBase);
        }

        if (guarded)
        {
            return new KnowledgeEntry(name, description ?? displayName ?? name, "Microsoft", SafetyVerdict.Never, "Windows needs it", ServiceUndo(SafetyVerdict.Never), KnowledgeSource.KnowledgeBase);
        }

        var text = !string.IsNullOrWhiteSpace(description) ? description!.Trim() : displayName;
        return new KnowledgeEntry(
            name,
            string.IsNullOrWhiteSpace(text) ? "Not in the knowledge base" : text!,
            null,
            SafetyVerdict.Unknown,
            "Unknown: stop it only if you know what it does",
            ServiceUndo(SafetyVerdict.Unknown),
            string.IsNullOrWhiteSpace(text) ? KnowledgeSource.None : KnowledgeSource.Description);
    }

    /// <summary>The words shown for a verdict.</summary>
    public static string VerdictText(SafetyVerdict verdict, bool service = false) => verdict switch
    {
        SafetyVerdict.Safe => service ? "Safe to stop" : "Safe to end",
        SafetyVerdict.Caution => "Ask first",
        SafetyVerdict.Never => "Windows needs it",
        _ => "Unknown",
    };

    private static string ProcessUndo(SafetyVerdict verdict) => verdict switch
    {
        SafetyVerdict.Safe => "Nothing to undo: it starts again by itself when needed",
        SafetyVerdict.Caution => "Start the program again; unsaved work cannot be brought back",
        SafetyVerdict.Never => "Do not end it; if it was ended, restart the PC",
        _ => "Start the program again, or restart the PC",
    };

    private static string ServiceUndo(SafetyVerdict verdict) => verdict switch
    {
        SafetyVerdict.Never => "Do not stop it; if it was stopped, restart the PC",
        _ => "Start it again from the Services list, or restart the PC",
    };

    private static string DefaultFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "Knowledge");

    /// <summary>Reads the shipped file, then a newer file from the update folder over it. Returns the version in use.</summary>
    private static int Load(string file, string property, int columns, Dictionary<string, Row> into, string? updateFolder)
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Knowledge.{file}.json"))
        {
            if (stream == null)
            {
                throw new InvalidOperationException($"The {file} knowledge file is missing from the app.");
            }

            var shipped = Read(JsonDocument.Parse(stream), property, columns, into);
            if (updateFolder == null)
            {
                return shipped;
            }

            var newer = Path.Combine(updateFolder, file + ".json");
            if (!File.Exists(newer))
            {
                return shipped;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(newer));
                if (doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var version) && version > shipped)
                {
                    Read(doc, property, columns, into);
                    return version;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                // A damaged or unreadable update file is ignored; the shipped knowledge stays.
            }

            return shipped;
        }
    }

    private static int Read(JsonDocument doc, string property, int columns, Dictionary<string, Row> into)
    {
        foreach (var item in doc.RootElement.GetProperty(property).EnumerateArray())
        {
            var cells = item.EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToArray();
            if (cells.Length < columns || cells[0].Length == 0)
            {
                continue;
            }

            // Processes: name, publisher, verdict, what, effect. Services: name, verdict, what, effect (publisher Microsoft
            // unless the description says otherwise).
            into[cells[0]] = columns == 5
                ? new Row(cells[1], Verdict(cells[2]), cells[3], cells[4])
                : new Row(null, Verdict(cells[1]), cells[2], cells[3]);
        }

        return doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var version) ? version : 0;
    }

    private static SafetyVerdict Verdict(string text) => text.ToLowerInvariant() switch
    {
        "yes" => SafetyVerdict.Safe,
        "caution" => SafetyVerdict.Caution,
        "no" => SafetyVerdict.Never,
        _ => SafetyVerdict.Unknown,
    };

    [GeneratedRegex("_[0-9a-fA-F]{4,}$")]
    private static partial Regex PerUserSuffix();

    private sealed record Row(string? Publisher, SafetyVerdict Verdict, string What, string Effect);
}
