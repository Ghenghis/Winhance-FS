using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>Writes storage plans and model lists as JSON files the user chose a name for. Each is written whole or not at all.</summary>
public static class StorageExport
{
    private static readonly JsonSerializerOptions Json = new(AgentFiles.Json) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The plan with everything it leaves out (one entry at a time, since there can be many).</summary>
    public static void WritePlan(string file, StoragePlan plan, IEnumerable<StorageOmission> omissions) => WriteWhole(file, json =>
    {
        // File numbers of this PC say nothing elsewhere.
        var shown = plan with { Candidates = plan.Candidates.Select(c => c with { Items = c.Items.Select(i => i with { Id = null }).ToList() }).ToList() };
        json.WriteStartObject();
        json.WritePropertyName("plan");
        JsonSerializer.Serialize(json, shown, Json);
        json.WriteStartArray("omissions");
        foreach (var omission in omissions)
        {
            JsonSerializer.Serialize(json, omission, Json);
            if (json.BytesPending > 1 << 16)
            {
                json.Flush();
            }
        }

        json.WriteEndArray();
        json.WriteEndObject();
    });

    /// <summary>The models by name, edition and parts, to have them again later. No weights and no contents are in it.</summary>
    public static void WriteModels(string file, StoragePlan plan) => WriteWhole(file, json => JsonSerializer.Serialize(
        json,
        new { madeUtc = plan.MadeUtc, note = "Names and parts of the models only. No weights, templates or parameters are in this file.", models = plan.Models },
        Json));

    private static void WriteWhole(string file, Action<Utf8JsonWriter> write)
    {
        var tmp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var stream = File.Create(tmp))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = Json.Encoder }))
            {
                write(json);
            }

            File.Move(tmp, file, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
