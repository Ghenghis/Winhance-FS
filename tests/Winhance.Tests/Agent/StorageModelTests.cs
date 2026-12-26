using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.AgentApp;
using Xunit;

namespace Winhance.Tests.Agent.Storage;

/// <summary>Agent contract WF-21: AI model folders. The stores are made up here; the user's own are never touched.</summary>
public sealed class StorageModelTests : IDisposable
{
    private readonly StorageSandbox _box = new();

    public void Dispose() => _box.Dispose();

    /// <summary>The head of a GGUF file with text and number keys, then filler.</summary>
    private static byte[] Gguf(int size, int seed, params (string Key, object Value)[] keys)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(0ul);
        writer.Write((ulong)keys.Length + 1);
        Text("tokenizer.ggml.tokens"); // a long list before what matters, as real files have
        writer.Write(9u);
        writer.Write(8u);
        writer.Write(300ul);
        for (var i = 0; i < 300; i++)
        {
            Text("token" + i);
        }

        foreach (var (key, value) in keys)
        {
            Text(key);
            switch (value)
            {
                case string text:
                    writer.Write(8u);
                    Text(text);
                    break;
                case ushort small:
                    writer.Write(2u);
                    writer.Write(small);
                    break;
                default:
                    writer.Write(4u);
                    writer.Write(Convert.ToUInt32(value));
                    break;
            }
        }

        var filler = new byte[Math.Max(size - (int)stream.Length, 0)];
        new Random(seed).NextBytes(filler);
        writer.Write(filler);
        return stream.ToArray();

        void Text(string text)
        {
            writer.Write((ulong)Encoding.UTF8.GetByteCount(text));
            writer.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    private string Blob(byte[] bytes)
    {
        var name = "sha256-" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        _box.Write("ollama/blobs/" + name, bytes);
        return name;
    }

    private void Model(string name, params (string Kind, string Blob, string? From)[] layers) => _box.Text("ollama/manifests/" + name, JsonSerializer.Serialize(new
    {
        schemaVersion = 2,
        config = new { mediaType = "application/vnd.docker.container.image.v1+json", digest = Blob(Encoding.UTF8.GetBytes("{\"model_family\":\"llama\",\"model_type\":\"8B\",\"file_type\":\"Q4_K_M\"}")).Replace("sha256-", "sha256:") },
        layers = layers.Select(l => new Dictionary<string, string?> { ["mediaType"] = "application/vnd.ollama.image." + l.Kind, ["digest"] = l.Blob.Replace("sha256-", "sha256:"), ["from"] = l.From }.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value)),
    }));

    [Fact]
    public async Task A_Shared_Blob_Survives_The_Removal_Of_One_Tag()
    {
        var shared = Blob(Gguf(40_000, 1));
        var alone = Blob(Gguf(60_000, 2));
        var template = Blob("{{ .Prompt }}"u8.ToArray());
        var adapter = Blob(Gguf(30_000, 3, ("general.type", "adapter")));
        var other = Blob(Gguf(50_000, 4));
        var lost = Blob(Gguf(20_000, 5));
        Model("registry.ollama.ai/library/llama3/8b", ("model", shared, null), ("template", template, null));
        Model("registry.ollama.ai/library/llama3/latest", ("model", shared, null), ("template", template, null));
        Model("registry.ollama.ai/library/phi3/mini", ("model", alone, null), ("params", template, null));
        Model("registry.ollama.ai/me/helper/v1", ("model", other, null), ("adapter", adapter, null));
        _box.Write("ollama/blobs/sha256-" + new string('a', 64) + "-partial", 10_000);

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Models.Select(m => m.Name).Should().BeEquivalentTo("llama3:8b", "llama3:latest", "phi3:mini", "me/helper:v1");
        var tag = plan.Models.Single(m => m.Name == "llama3:8b");
        tag.FreesBytes.Should().Be(0, "llama3:latest still needs the blob");
        tag.SharedWith.Should().Equal("llama3:latest");
        tag.Quantization.Should().Be("Q4_K_M");
        var custom = plan.Models.Single(m => m.Name == "me/helper:v1");
        (custom.FreesBytes, custom.Replacement).Should().Be((0L, null), "its adapter is the user's own");
        custom.CustomRisk.Should().Equal("has its own adapter");
        var phi = plan.Models.Single(m => m.Name == "phi3:mini");
        phi.Replacement.Should().Be("ollama pull phi3:mini");
        var weights = new WindowsStorageMeter().Measure(_box.At("ollama/blobs/" + alone), 0, 0).Allocated;
        phi.FreesBytes.Should().Be(weights);

        plan.Candidates.Select(c => c.Kind).Should().BeEquivalentTo(new[] { StorageCandidateKind.Model, StorageCandidateKind.PartialDownload });
        plan.Candidates.Single(c => c.Kind == StorageCandidateKind.Model).Blocked.Should().Contain("ollama rm phi3:mini", "taking its blob away would break the store");
        plan.Reasons.Should().Contain(r => r.Text == "an Ollama file that no model names" && r.Examples.Single().EndsWith(lost));
        plan.Totals.VerifiedBytes.Should().Be(0);
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task With_One_Unreadable_List_Nothing_Of_The_Store_Is_Offered_And_A_Running_Download_Is_Left_Alone()
    {
        Model("registry.ollama.ai/library/phi3/mini", ("model", Blob(Gguf(60_000, 2)), null));
        _box.Text("ollama/manifests/registry.ollama.ai/library/phi3/broken", "{\"editor.fontSize\": 12}");
        _box.Write("ollama/blobs/sha256-" + new string('b', 64) + "-partial-0", 10_000);
        _box.Programs.Add("Ollama");

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Candidates.Should().BeEmpty();
        plan.Totals.LikelyBytes.Should().Be(0);
        plan.Notes.Should().Contain(n => n.StartsWith("Ollama is running"));
        plan.Notes.Should().Contain(n => n.Contains("broken is not a model list"));
        _box.ShouldAddUp(plan);
    }

    /// <summary>WF-21's acceptance, CASE-21.</summary>
    [Theory]
    [InlineData(StorageGoal.Inspect)]
    [InlineData(StorageGoal.Backup)]
    [InlineData(StorageGoal.Retire)]
    [InlineData(StorageGoal.Relocate)]
    public async Task A_Database_And_A_Quantization_Script_Survive_Every_Cleanup(StorageGoal goal)
    {
        // The same two files in every place that is most likely to be cleaned.
        var kept = new List<string>();
        foreach (var folder in new[] { ".lmstudio/models/acme/Tiny-GGUF", "Downloads", "ollama/blobs", "tool/bin" })
        {
            kept.Add(_box.Write(folder + "/chats.db", 9000, seed: 1));
            kept.Add(_box.Text(folder + "/quantize.py", "print('q4')" + new string(' ', 9000)));
        }

        _box.Text("tool/tool.csproj", "<Project/>");
        _box.Write("tool/bin/tool.dll", 9000);
        _box.Write(".lmstudio/models/acme/Tiny-GGUF/Tiny-Q4_K_M.gguf", Gguf(20_000, 1));
        Model("registry.ollama.ai/library/phi3/mini", ("model", Blob(Gguf(60_000, 2)), null));

        var plan = await _box.Make(goal);

        plan.Candidates.SelectMany(c => c.Items).Select(i => i.Path).Should().NotContain(kept);
        _box.Store.Omissions(plan.Id).Select(o => o.Path).Should().NotContain(kept);
        plan.Candidates.Where(c => c.Kind == StorageCandidateKind.Rebuildable && c.Blocked == null).Should().BeEmpty("the build folder holds both files");
        plan.Models.Single(m => m.Program == "LM Studio").CustomRisk.Should().ContainSingle(r => r.Contains("scripts"), "a quantization script beside it suggests own work");
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task LM_Studio_Models_Are_Told_From_Its_Own_Files_Shards_Projectors_And_Unfinished_Downloads()
    {
        const string shelf = ".lmstudio/models/";
        _box.Write(shelf + "acme/Big-GGUF/Big-00001-of-00003.gguf", Gguf(20_000, 1, ("general.architecture", "qwen2"), ("general.file_type", 17u), ("split.count", (ushort)3)));
        _box.Write(shelf + "acme/Big-GGUF/Big-00002-of-00003.gguf", Gguf(20_000, 2));
        _box.Write(shelf + "acme/Eye-GGUF/Eye-Q8_0.gguf", Gguf(20_000, 3, ("general.size_label", "7B")));
        _box.Write(shelf + "acme/Eye-GGUF/mmproj-Eye-f16.gguf", Gguf(10_000, 4, ("general.architecture", "clip")));
        _box.Write(shelf + "acme/Eye-GGUF/downloading_Eye-Q4_0.gguf.part", 9000);
        _box.Write(shelf + "imported-models/uncategorized/mine.gguf", Gguf(20_000, 5));
        _box.Write(".lmstudio/conversations/chat.json", 9000);
        _box.Write(".lmstudio/extensions/backends/llama/ggml.dll", 9000);
        _box.Write(".lmstudio/extensions/backends/llama/__pycache__/run.pyc", 9000);
        var named = _box.Write(shelf + "acme/Two-GGUF/Two-Q6_K.gguf", Gguf(20_000, 6));
        StorageSandbox.Link(named, _box.At("two.gguf"));
        _box.Write("Downloads/Eye again.gguf", Gguf(20_000, 3, ("general.size_label", "7B")));

        var plan = await _box.Make(StorageGoal.Inspect);

        var big = plan.Models.Single(m => m.Name == "acme/Big-GGUF/Big");
        (big.Architecture, big.Quantization, big.IsComplete, big.Parts.Count).Should().Be(("qwen2", "Q5_K_M", false, 2));
        var eye = plan.Models.Single(m => m.Name == "acme/Eye-GGUF/Eye-Q8_0");
        (eye.SizeLabel, eye.Quantization, eye.Replacement).Should().Be(("7B", "Q8_0", "Hugging Face, acme/Eye-GGUF"));
        eye.Parts.Select(p => p.Role).Should().Equal("weights", "projector");
        plan.Models.Single(m => m.Name.EndsWith("/mine")).CustomRisk.Should().NotBeEmpty();
        plan.Models.Single(m => m.Name == "acme/Two-GGUF/Two-Q6_K").FreesBytes.Should().Be(0, "the file has a second name elsewhere");
        plan.Candidates.Should().NotContain(c => c.Kind == StorageCandidateKind.Rebuildable, "a program's own caches are not the user's to rebuild");
        plan.Reasons.Select(r => r.Text).Should().Contain(new[] { "program files that run models", "LM Studio's own settings, chats and databases" });
        var copy = plan.Candidates.Single(c => c.IsVerified);
        copy.Items[0].Path.Should().Be(_box.At(@"Downloads\Eye again.gguf"), "LM Studio's own copy is the one to keep");
        plan.Candidates.Single(c => c.Name == eye.Name).Should().BeEquivalentTo(new { Blocked = (string?)null, Bytes = eye.FreesBytes });
        plan.Candidates.Should().ContainSingle(c => c.Kind == StorageCandidateKind.PartialDownload);
        _box.ShouldAddUp(plan);

        var backup = await _box.Make(StorageGoal.Backup);
        _box.Store.Omissions(backup.Id).Should().ContainSingle("a name like acme/Eye-GGUF does not prove that the weights can be had again").Which.Path.Should().EndWith(".part");
        _box.ShouldAddUp(backup);

        _box.Programs.Add("LM Studio");
        (await _box.Make(StorageGoal.Inspect)).Candidates.Where(c => c.Kind == StorageCandidateKind.Model).Should().OnlyContain(c => c.Blocked!.StartsWith("LM Studio is running"));

        var file = Path.Combine(_box.Root, "models.json");
        StorageExport.WriteModels(file, plan);
        new FileInfo(file).Length.Should().BeLessThan(10_000, "the list holds no weights");
        File.ReadAllText(file).Should().Contain("acme/Eye-GGUF/Eye-Q8_0").And.Contain("Q5_K_M").And.Contain("projector");
    }

    /// <summary>A model file is a download: nothing in it may be believed.</summary>
    [Fact]
    public void A_Damaged_Or_Hostile_Model_File_Is_Read_Safely()
    {
        static byte[] Head(params object[] values)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("GGUF"u8);
            foreach (var value in values)
            {
                switch (value)
                {
                    case uint u: writer.Write(u); break;
                    case ulong u: writer.Write(u); break;
                    case string s: writer.Write((ulong)s.Length); writer.Write(Encoding.UTF8.GetBytes(s)); break;
                }
            }

            return stream.ToArray();
        }

        GgufInfo? Read(params object[] values) => GgufHeader.Read(new MemoryStream(Head(values)));

        Read().Should().BeNull();
        Read(3u, 0ul, ulong.MaxValue).Should().BeNull("the keys it promises are not there");
        Read(3u, 0ul, 1ul, ulong.MaxValue).Should().BeNull("a key longer than the file");
        Read(0x03000000u, 0ul, 0ul).Should().BeNull("big-endian files are not read");
        Read(3u, 0ul, 3ul, "general.architecture", 8u, "llama", "x", 8u, ulong.MaxValue).Should().BeEquivalentTo(new GgufInfo { Architecture = "llama" }, "a value longer than the file ends the reading");
        Read(3u, 0ul, 3ul, "general.architecture", 8u, "llama", "x", 9u, 12u, ulong.MaxValue / 4).Should().BeEquivalentTo(new GgufInfo { Architecture = "llama" }, "a count that overflows is no count");
        Read(3u, 0ul, 3ul, "general.architecture", 8u, "llama", "x", 9u, 9u, 5ul).Should().BeEquivalentTo(new GgufInfo { Architecture = "llama" }, "lists of lists are not followed");
        Read(3u, 0ul, 2ul, "general.architecture", 8u, "llama", "general.file_type", 4u, 900u).Should().BeEquivalentTo(new GgufInfo { Architecture = "llama" }, "an unknown type has no name");
        GgufHeader.Read(new MemoryStream(Gguf(5000, 1, ("general.name", "Tiny"), ("general.file_type", 1024u + 15u)))).Should().BeEquivalentTo(new GgufInfo { Name = "Tiny", Quantization = "Q4_K_M" });
    }
}
