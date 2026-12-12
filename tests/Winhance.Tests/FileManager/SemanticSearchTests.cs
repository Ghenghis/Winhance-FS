using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D11: search by meaning. Off by default; the model is downloaded only after the user agrees, checked against
/// pinned SHA-256 hashes, and removable. The real model's check ("rental contract" finds "tenancy agreement") runs
/// when <c>WINHANCE_TEST_SEMANTIC_MODEL</c> names a folder with it, or <c>WINHANCE_ALLOW_MODEL_DOWNLOAD=1</c> lets the
/// test download it into a test folder; otherwise it is skipped (passes without doing anything).
/// </summary>
[Collection("NexusEngine")]
public sealed class SemanticSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-meaning-" + Guid.NewGuid().ToString("N")[..10]);

    public SemanticSearchTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static readonly byte[] WeightsBytes = Encoding.ASCII.GetBytes("pretend weights of a tiny model");
    private static readonly byte[] VocabBytes = Encoding.ASCII.GetBytes("[PAD]\n[UNK]\n[CLS]\n[SEP]\n");

    private static SemanticModelInfo TinyModel(byte[]? weights = null) => new(
        "tiny-model",
        "tests",
        "MIT",
        "https://models.example.test/tiny",
        "0123456789abcdef",
        new[]
        {
            new SemanticModelFile("model.safetensors", WeightsBytes.Length, Sha(weights ?? WeightsBytes)),
            new SemanticModelFile("vocab.txt", VocabBytes.Length, Sha(VocabBytes)),
        });

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Serves the tiny model's files and counts the requests.</summary>
    private sealed class Server(Func<string, byte[]?> files) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (Requests)
            {
                Requests.Add(url);
            }

            var body = files(url);
            return Task.FromResult(body == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private static byte[]? Files(string url) =>
        url.EndsWith("/resolve/0123456789abcdef/model.safetensors", StringComparison.Ordinal) ? WeightsBytes
        : url.EndsWith("/resolve/0123456789abcdef/vocab.txt", StringComparison.Ordinal) ? VocabBytes
        : null;

    private SemanticSearchService Service(Server server, SemanticModelInfo? model = null, string index = "content-index.bin") =>
        new(new ContentSearchService(indexFilePath: Path.Combine(_dir, index)), modelsFolder: Path.Combine(_dir, "models"),
            model: model ?? TinyModel(), http: () => new HttpClient(server, disposeHandler: false));

    [Fact]
    public async Task It_Is_Off_By_Default_And_Never_Downloads_By_Itself()
    {
        var server = new Server(Files);
        using var meaning = Service(server);

        meaning.IsEnabled.Should().BeFalse("search by meaning is off until the user turns it on");
        meaning.IsModelInstalled.Should().BeFalse();
        await meaning.StartAsync(CancellationToken.None);
        meaning.RequestUpdate();
        var status = await meaning.GetStatusAsync();
        status.ModelInstalled.Should().BeFalse();
        status.Enabled.Should().BeFalse();
        (await meaning.SearchAsync(new ContentSearchQuery("rental contract"))).Hits.Should().BeEmpty();
        (await meaning.UpdateAsync()).Error.Should().Contain("not on this PC");
        await meaning.StopAsync(CancellationToken.None);

        server.Requests.Should().BeEmpty("nothing is downloaded without the user's click");
        Directory.Exists(meaning.ModelFolder).Should().BeFalse();

        // The switch is saved beside the index; without the model nothing runs.
        meaning.SetEnabled(true);
        using var again = Service(server);
        again.IsEnabled.Should().BeTrue();
        again.RequestUpdate();
        again.Background.Should().BeNull("no model, no work");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public void The_Model_Is_Kept_Under_LocalAppData_Winhance_Models_And_Pinned()
    {
        var saved = Environment.GetEnvironmentVariable("WINHANCE_MODELS_DIR");
        Environment.SetEnvironmentVariable("WINHANCE_MODELS_DIR", null);
        try
        {
            SemanticSearchService.DefaultModelsFolder().Should().Be(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "models"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_MODELS_DIR", saved);
        }

        var m = SemanticSearchService.MiniLm;
        m.Name.Should().Be("all-MiniLM-L6-v2");
        m.Licence.Should().Be("Apache-2.0");
        m.Revision.Should().MatchRegex("^[0-9a-f]{40}$", "files come from a pinned revision, never from \"main\"");
        m.Files.Should().OnlyContain(f => f.Sha256.Length == 64 && f.Size > 0);
        m.Size.Should().Be(91_099_884);
        m.FileUrl(m.Files[0]).Should().Be("https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/e4ce9877abf3edfe10b0d82785e83bdcb973e22e/model.safetensors");
    }

    [Fact]
    public async Task The_Download_Checks_Each_File_And_Can_Be_Removed()
    {
        var server = new Server(Files);
        using var meaning = Service(server);
        var progress = new List<SemanticDownloadProgress>();
        var result = await meaning.DownloadModelAsync(new SyncProgress<SemanticDownloadProgress>(progress.Add));

        result.Ok.Should().BeTrue(result.Error);
        meaning.IsModelInstalled.Should().BeTrue();
        File.ReadAllBytes(Path.Combine(meaning.ModelFolder, "vocab.txt")).Should().Equal(VocabBytes);
        Directory.GetFiles(meaning.ModelFolder, "*.part").Should().BeEmpty();
        progress.Last().Done.Should().Be(meaning.Model.Size);
        server.Requests.Should().HaveCount(2);

        // Already there and matching: not downloaded again.
        (await meaning.DownloadModelAsync()).Ok.Should().BeTrue();
        server.Requests.Should().HaveCount(2);

        meaning.SetEnabled(true);
        await meaning.RemoveModelAsync();
        Directory.Exists(meaning.ModelFolder).Should().BeFalse();
        meaning.IsEnabled.Should().BeFalse("removing the model turns search by meaning off");
        File.Exists(meaning.VectorFilePath).Should().BeFalse();
    }

    [Fact]
    public async Task A_File_That_Does_Not_Match_Its_Pinned_Hash_Is_Not_Kept()
    {
        var server = new Server(Files);
        using var meaning = Service(server, TinyModel(weights: Encoding.ASCII.GetBytes("other weights, same length!!!!!")));
        var result = await meaning.DownloadModelAsync();

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("SHA-256");
        meaning.IsModelInstalled.Should().BeFalse();
        Directory.GetFiles(meaning.ModelFolder).Should().BeEmpty("a file that does not match is deleted");

        // A missing file (HTTP 404) is said, nothing kept.
        using var missing = Service(new Server(_ => null), index: "other.bin");
        var gone = await missing.DownloadModelAsync();
        gone.Ok.Should().BeFalse();
        gone.Error.Should().NotBeNullOrEmpty();

        // Cancelled before it starts: nothing kept.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cancelled = Service(new Server(Files), index: "third.bin");
        var c = await cancelled.DownloadModelAsync(ct: cts.Token);
        c.Cancelled.Should().BeTrue();
        cancelled.IsModelInstalled.Should().BeFalse();
    }

    [Fact]
    public void Engine_Replies_Are_Parsed()
    {
        var t = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var status = SemanticSearchService.ParseStatus($$"""{"ok":true,"modelReady":true,"files":40,"indexFiles":50,"bytes":20000,"built":{{t}},"updating":true}""", true, true);
        status.Should().Be(new SemanticStatus(true, true, 40, 50, 20000, DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, true, null));

        var update = SemanticSearchService.ParseUpdate("""{"ok":false,"cancelled":true,"error":"cancelled","files":30,"embedded":10,"reused":20,"removed":1,"left":5,"seconds":2.5}""");
        update.Should().Be(new SemanticUpdateResult(false, true, 30, 10, 20, 1, 5, 2.5, "cancelled"));

        var hits = ContentSearchService.ParseSearch("""{"ok":true,"total":1,"hits":[{"path":"C:\\Docs\\flat.txt","name":"flat.txt","size":10,"modified":null,"kind":"text","score":0.52,"snippet":"Tenancy agreement"}]}""");
        hits.Hits.Single().Score.Should().Be(0.52);
    }

    // ----- the Inside files panel -----

    private static Mock<ISemanticSearchService> MeaningMock(bool installed, bool enabled)
    {
        var meaning = new Mock<ISemanticSearchService>();
        meaning.SetupGet(m => m.Model).Returns(SemanticSearchService.MiniLm);
        meaning.SetupGet(m => m.ModelFolder).Returns(@"C:\Users\Me\AppData\Local\Winhance\models\all-MiniLM-L6-v2");
        meaning.SetupGet(m => m.IsModelInstalled).Returns(installed);
        meaning.SetupGet(m => m.IsEnabled).Returns(() => enabled);
        meaning.Setup(m => m.SetEnabled(It.IsAny<bool>())).Callback<bool>(on => enabled = on);
        meaning.Setup(m => m.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SemanticStatus(installed, enabled, 3, 3, 100, null, false, null));
        meaning.Setup(m => m.DownloadModelAsync(It.IsAny<IProgress<SemanticDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SemanticDownloadResult(true, false, null));
        return meaning;
    }

    private static Mock<IContentSearchService> ContentMock(params ContentHit[] hits)
    {
        var content = new Mock<IContentSearchService>();
        content.Setup(c => c.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ContentIndexStatus.None());
        content.Setup(c => c.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(hits, hits.Length, new[] { "rental" }, true, null));
        return content;
    }

    private static ContentHit Hit(string path, double score = 1) =>
        new(path, Path.GetFileName(path), 10, new DateTime(2026, 12, 1), ContentKind.Text, score, "text", null);

    [Fact]
    public async Task Get_Model_Asks_First_Naming_The_Model_Size_Licence_And_Source()
    {
        var meaning = MeaningMock(installed: false, enabled: false);
        var vm = new ContentSearchViewModel(ContentMock().Object, meaning.Object);
        await vm.LoadAsync();
        vm.SearchByMeaning.Should().BeFalse("off by default");
        vm.MeaningModelInstalled.Should().BeFalse();
        vm.GetMeaningModelCommand.CanExecute(null).Should().BeTrue();

        string? asked = null;
        vm.Confirm = (message, _) =>
        {
            asked = message;
            return false;
        };
        await vm.GetMeaningModelAsync();
        asked.Should().Contain("all-MiniLM-L6-v2").And.Contain("Apache-2.0").And.Contain("86.9 MB")
            .And.Contain("https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2").And.Contain("SHA-256");
        meaning.Verify(m => m.DownloadModelAsync(It.IsAny<IProgress<SemanticDownloadProgress>>(), It.IsAny<CancellationToken>()), Times.Never, "No means no download");
        vm.StatusMessage.Should().Be("Nothing was downloaded.");

        // Turning it on without the model does nothing.
        vm.SearchByMeaning = true;
        vm.SearchByMeaning.Should().BeFalse();
        meaning.Verify(m => m.SetEnabled(It.IsAny<bool>()), Times.Never);

        vm.Confirm = (_, _) => true;
        await vm.GetMeaningModelAsync();
        meaning.Verify(m => m.DownloadModelAsync(It.IsAny<IProgress<SemanticDownloadProgress>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Files_Found_By_Meaning_Follow_The_Word_Results_Under_Their_Own_Heading()
    {
        var meaning = MeaningMock(installed: true, enabled: true);
        meaning.Setup(m => m.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(new[] { Hit(@"C:\Docs\lease.txt", 0.9), Hit(@"C:\Docs\flat.txt", 0.6) }, 2, Array.Empty<string>(), true, null));
        var vm = new ContentSearchViewModel(ContentMock(Hit(@"C:\Docs\lease.txt")).Object, meaning.Object) { SearchDelay = TimeSpan.Zero };
        await vm.LoadAsync();
        vm.SearchByMeaning.Should().BeTrue();

        vm.Query = "rental contract ext:txt";
        await vm.SearchNowAsync();

        vm.Results.Select(r => r.Name).Should().Equal("lease.txt", "flat.txt");
        vm.Results[0].IsByMeaning.Should().BeFalse();
        vm.Results[1].IsByMeaning.Should().BeTrue();
        vm.Results[1].GroupHeader.Should().Be(ContentSearchViewModel.ByMeaningHeader);
        vm.Results[1].MeaningSuffix.Should().Contain("60");
        vm.Summary.Should().Contain("1 more by meaning");
        meaning.Verify(m => m.SearchAsync(It.Is<ContentSearchQuery>(q => q.Text == "rental contract"), It.IsAny<CancellationToken>()), Times.AtLeastOnce);

        // Off: no meaning search at all.
        vm.SearchByMeaning = false;
        meaning.Verify(m => m.SetEnabled(false), Times.Once);
        await vm.SearchNowAsync();
        vm.Results.Select(r => r.Name).Should().Equal("lease.txt");
    }

    [Fact]
    public void The_Meaning_Of_A_Query_Leaves_Filters_And_Operators_Out()
    {
        ContentSearchViewModel.MeaningText("\"rental contract\" ext:pdf folder:C:\\Docs !draft OR lease").Should().Be("rental contract lease");
        ContentSearchViewModel.MeaningText("size:<1mb").Should().BeEmpty();
    }

    // ----- the real model, through the engine -----

    [Fact]
    public async Task Real_Model_Finds_A_Tenancy_Agreement_By_Rental_Contract()
    {
        var models = await RealModelFolderAsync();
        if (models == null)
        {
            return; // skipped: no model and no permission to download it
        }

        var docs = Path.Combine(_dir, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "flat-papers.txt"), "Tenancy agreement between the landlord and the tenant for the flat at 12 Harbour Street. The monthly rent is due on the first day of each month.");
        File.WriteAllText(Path.Combine(docs, "cake.txt"), "Mix the flour, sugar and eggs, then bake the cake for forty minutes.");
        File.WriteAllText(Path.Combine(docs, "trip.txt"), "Our holiday itinerary: train to the coast, two nights by the sea, hiking on Sunday.");
        var content = new ContentSearchService(indexFilePath: Path.Combine(_dir, "content-index.bin"));
        (await content.BuildAsync(new[] { docs }, ocr: false)).Ok.Should().BeTrue();

        using var meaning = new SemanticSearchService(content, modelsFolder: models, http: () => throw new InvalidOperationException("no download here"));
        meaning.IsModelInstalled.Should().BeTrue();
        meaning.SetEnabled(true);
        if (meaning.Background is { } running)
        {
            await running; // the update SetEnabled started
        }

        var update = await meaning.UpdateAsync();
        update.Ok.Should().BeTrue(update.Error);
        update.Files.Should().Be(3);
        (await content.SearchAsync(new ContentSearchQuery("rental contract"))).Total.Should().Be(0, "no file has these words");

        var found = await meaning.SearchAsync(new ContentSearchQuery("rental contract"));
        found.Error.Should().BeNull();
        found.Hits.Select(h => h.Name).First().Should().Be("flat-papers.txt");
        found.Hits.Select(h => h.Name).Should().NotContain("cake.txt");
        (await meaning.GetStatusAsync()).Files.Should().Be(3);
        File.Exists(meaning.VectorFilePath).Should().BeTrue();
    }

    /// <summary>The real model's folder (its parent, as <c>modelsFolder</c>): named by WINHANCE_TEST_SEMANTIC_MODEL,
    /// or downloaded into %TEMP%\winhance-test-models when WINHANCE_ALLOW_MODEL_DOWNLOAD=1; otherwise null.</summary>
    private static async Task<string?> RealModelFolderAsync()
    {
        if (Environment.GetEnvironmentVariable("WINHANCE_TEST_SEMANTIC_MODEL") is { Length: > 0 } dir)
        {
            dir = Path.GetFullPath(dir).TrimEnd('\\');
            Path.GetFileName(dir).Should().Be(SemanticSearchService.MiniLm.Name, "WINHANCE_TEST_SEMANTIC_MODEL names the model's own folder");
            return Path.GetDirectoryName(dir);
        }

        if (Environment.GetEnvironmentVariable("WINHANCE_ALLOW_MODEL_DOWNLOAD") != "1")
        {
            return null;
        }

        var parent = Path.Combine(Path.GetTempPath(), "winhance-test-models");
        using var downloader = new SemanticSearchService(new ContentSearchService(indexFilePath: Path.Combine(parent, "unused.bin")), modelsFolder: parent);
        var result = await downloader.DownloadModelAsync();
        result.Ok.Should().BeTrue(result.Error);
        return parent;
    }

    /// <summary>Reports on the calling thread.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
