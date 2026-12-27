using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// Plans in the agent folder: each as one JSON file with a digest, its omissions as one JSON line each beside it, and the
/// receipt of what was proposed from it. Only the newest <see cref="Keep"/> plans stay.
/// </summary>
public sealed class StoragePlanStore(string? folder = null)
{
    public const int Keep = 30;

    /// <summary>How long after it was made something can be proposed from a plan.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>What the id of a storage plan begins with.</summary>
    public const string Prefix = "splan-";

    private readonly string _folder = folder ?? AgentFiles.Folder("storage");

    public static string NewId() => Prefix + Guid.NewGuid().ToString("N");

    public void Save(StoragePlan plan)
    {
        AgentFiles.Write(FileOf(plan.Id, ".json"), new Saved(plan, Digest(plan)));
        Prune();
    }

    public StoragePlan? Load(string planId) =>
        AgentFiles.IsId(planId, Prefix) && AgentFiles.Read<Saved>(FileOf(planId, ".json")) is { Plan: { } plan } saved && plan.Id == planId && saved.Digest == Digest(plan) ? plan : null;

    public void Save(StorageReceipt receipt) => AgentFiles.Write(FileOf(receipt.PlanId, ".receipt.json"), receipt);

    public StorageReceipt? Receipt(string planId) => AgentFiles.IsId(planId, Prefix) ? AgentFiles.Read<StorageReceipt>(FileOf(planId, ".receipt.json")) : null;

    public Ledger StartLedger(string planId) => new(FileOf(planId, ".omissions.jsonl"));

    public IEnumerable<StorageOmission> Omissions(string planId, int skip = 0)
    {
        var file = AgentFiles.IsId(planId, Prefix) ? FileOf(planId, ".omissions.jsonl") : null;
        return file != null && File.Exists(file)
            ? File.ReadLines(file).Skip(skip).Select(Line).OfType<StorageOmission>()
            : Enumerable.Empty<StorageOmission>();
    }

    /// <summary>One line; null when it is damaged. The plan itself says how many there are.</summary>
    private static StorageOmission? Line(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<StorageOmission>(text, AgentFiles.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Digest(StoragePlan plan) => AgentFiles.Hash(JsonSerializer.Serialize(plan, AgentFiles.Json));

    private string FileOf(string id, string ending) => Path.Combine(_folder, id + ending);

    private void Prune()
    {
        foreach (var old in new DirectoryInfo(_folder).EnumerateFiles(Prefix + "*").GroupBy(f => f.Name.Split('.')[0], StringComparer.Ordinal).OrderByDescending(g => g.Max(f => f.LastWriteTimeUtc)).Skip(Keep).SelectMany(g => g).ToList())
        {
            try
            {
                old.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use by the other program (app or MCP server); it goes next time.
            }
        }
    }

    private sealed record Saved(StoragePlan Plan, string Digest);

    /// <summary>The omissions of a plan being made, written as they come. Removed again unless the plan is finished.</summary>
    public sealed class Ledger : IDisposable
    {
        private readonly string _file;
        private readonly StreamWriter _writer;
        private bool _keep;

        internal Ledger(string file)
        {
            _file = file;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            _writer = new StreamWriter(file);
        }

        public void Write(StorageOmission line) => _writer.WriteLine(JsonSerializer.Serialize(line, AgentFiles.Json));

        public void Finish()
        {
            _writer.Flush();
            _keep = true;
        }

        public void Dispose()
        {
            _writer.Dispose();
            if (!_keep)
            {
                File.Delete(_file);
            }
        }
    }
}
