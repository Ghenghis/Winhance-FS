using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Search by meaning (plan D11) through the Rust engine (<c>nexus_semantic_*</c>), which runs the model itself (a
/// small BERT encoder in plain Rust, no runtime). This class downloads the model when the user agreed, keeps the
/// switch, and updates the vectors in the background. It never downloads anything by itself: the only download is
/// <see cref="DownloadModelAsync"/>, which the app calls after asking.
/// </summary>
public sealed class SemanticSearchService : ISemanticSearchService, IHostedService, IDisposable
{
    /// <summary>all-MiniLM-L6-v2 at revision e4ce9877 (the files and hashes Hugging Face lists for it).</summary>
    public static SemanticModelInfo MiniLm { get; } = new(
        "all-MiniLM-L6-v2",
        "sentence-transformers",
        "Apache-2.0",
        "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2",
        "e4ce9877abf3edfe10b0d82785e83bdcb973e22e",
        new[]
        {
            new SemanticModelFile("model.safetensors", 90_868_376, "53aa51172d142c89d9012cce15ae4d6cc0ca6895895114379cacb4fab128d9db"),
            new SemanticModelFile("vocab.txt", 231_508, "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3"),
        });

    private static readonly SemanticModelInfo DefaultModel = MiniLm;
    private static readonly SemaphoreSlim OneUpdate = new(1, 1);
    private readonly IContentSearchService _content;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly Func<HttpClient> _http;
    private readonly SemaphoreSlim _oneDownload = new(1, 1);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private bool? _enabled;
    private bool _pending;
    private Task? _background;
    private CancellationTokenSource? _backgroundRun;
    private volatile bool _updating;
    private int _disposed;

    /// <param name="modelsFolder">Where models are kept (default %LOCALAPPDATA%\Winhance\models, or WINHANCE_MODELS_DIR).</param>
    /// <param name="model">The model (tests use a small fake one).</param>
    /// <param name="http">Makes the HTTP client of a download (tests serve the files themselves).</param>
    public SemanticSearchService(
        IContentSearchService content,
        ILogService? log = null,
        string? modelsFolder = null,
        SemanticModelInfo? model = null,
        Func<HttpClient>? http = null,
        IBackgroundWork? work = null,
        IAutomaticFeatures? features = null)
    {
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _log = log;
        _work = work;
        _features = features;
        Model = model ?? DefaultModel;
        ModelFolder = Path.Combine(modelsFolder ?? DefaultModelsFolder(), Model.Name);
        _http = http ?? DefaultHttp;
    }

    public event EventHandler? Changed;

    public SemanticModelInfo Model { get; }

    public string ModelFolder { get; }

    /// <summary>Gets where the switch is saved: beside the inside-files index (content-index.meaning.json), so a test
    /// or UI check with its own index has its own switch.</summary>
    public string SettingsFilePath => Path.ChangeExtension(_content.IndexFilePath, ".meaning.json");

    /// <summary>Gets the vectors file the engine keeps beside the inside-files index.</summary>
    public string VectorFilePath => Path.ChangeExtension(_content.IndexFilePath, ".vec");

    public bool IsModelInstalled
    {
        get
        {
            foreach (var f in Model.Files)
            {
                var path = Path.Combine(ModelFolder, f.Name);
                if (!File.Exists(path) || new FileInfo(path).Length != f.Size)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                _enabled ??= ReadEnabled();
                return _enabled.Value;
            }
        }
    }

    public bool IsUpdating => _updating;

    /// <summary>%LOCALAPPDATA%\Winhance\models, or WINHANCE_MODELS_DIR (tests and UI checks use their own).</summary>
    public static string DefaultModelsFolder() =>
        Environment.GetEnvironmentVariable("WINHANCE_MODELS_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "models");

    public void SetEnabled(bool on)
    {
        lock (_gate)
        {
            if (_enabled == on)
            {
                return;
            }

            _enabled = on;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFilePath) ?? ".");
            var temp = SettingsFilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { enabled = on }));
            File.Move(temp, SettingsFilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"The search-by-meaning switch could not be saved to {SettingsFilePath}: {ex.Message}");
        }

        if (on)
        {
            RequestUpdate();
        }
        else
        {
            StopBackground();
        }

        Raise();
    }

    private bool ReadEnabled()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return false; // off by default
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsFilePath));
            return doc.RootElement.TryGetProperty("enabled", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.Log(LogLevel.Warning, $"The search-by-meaning switch could not be read from {SettingsFilePath}: {ex.Message}");
            return false;
        }
    }

    // ----- the model -----

    public async Task<SemanticDownloadResult> DownloadModelAsync(IProgress<SemanticDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (!await _oneDownload.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return new SemanticDownloadResult(false, false, "The model is already being downloaded");
        }

        string? part = null;
        try
        {
            Directory.CreateDirectory(ModelFolder);
            var total = Model.Size;
            long done = 0;
            using var client = _http();
            foreach (var file in Model.Files)
            {
                var target = Path.Combine(ModelFolder, file.Name);
                if (File.Exists(target) && new FileInfo(target).Length == file.Size
                    && string.Equals(await HashAsync(target, ct).ConfigureAwait(false), file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    done += file.Size;
                    progress?.Report(new SemanticDownloadProgress(done, total, file.Name));
                    continue;
                }

                part = target + ".part";
                var (got, hash) = await FetchAsync(client, Model.FileUrl(file), part, file, done, total, progress, ct).ConfigureAwait(false);
                if (got != file.Size || !string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(part);
                    var why = got != file.Size
                        ? $"{file.Name} has {got:N0} bytes, not the {file.Size:N0} expected"
                        : $"{file.Name} does not match its pinned SHA-256";
                    _log?.Log(LogLevel.Warning, $"Search-by-meaning model not kept: {why}");
                    return new SemanticDownloadResult(false, false, why + "; nothing was kept.");
                }

                File.Move(part, target, overwrite: true);
                part = null;
                done += file.Size;
            }

            _log?.Log(LogLevel.Info, $"Search-by-meaning model {Model.Name} downloaded to {ModelFolder} and checked");
            Raise();
            if (IsEnabled)
            {
                RequestUpdate();
            }

            return new SemanticDownloadResult(true, false, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            return new SemanticDownloadResult(false, true, "cancelled");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            TryDelete(part);
            _log?.Log(LogLevel.Warning, $"The search-by-meaning model could not be downloaded: {ex.Message}");
            return new SemanticDownloadResult(false, false, ex.Message);
        }
        finally
        {
            _oneDownload.Release();
        }
    }

    private static async Task<(long Got, string Hash)> FetchAsync(HttpClient client, string url, string part, SemanticModelFile file, long before, long total, IProgress<SemanticDownloadProgress>? progress, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != file.Size)
        {
            return (length, string.Empty);
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long got = 0;
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            var buffer = new byte[1 << 16];
            var lastReport = 0L;
            int n;
            while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                got += n;
                if (got > file.Size)
                {
                    return (got, string.Empty); // more than pinned: stop reading at once
                }

                sha.AppendData(buffer, 0, n);
                await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                if (got - lastReport >= 1 << 20 || got == file.Size)
                {
                    lastReport = got;
                    progress?.Report(new SemanticDownloadProgress(before + got, total, file.Name));
                }
            }
        }

        return (got, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    internal static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    public async Task RemoveModelAsync()
    {
        SetEnabled(false);
        StopBackground();
        var background = _background;
        if (background != null)
        {
            try
            {
                await background.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // the engine stops at its next batch; the files are removed below either way
            }
        }

        try
        {
            Native.nexus_semantic_unload();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // nothing loaded
        }

        foreach (var path in new[] { VectorFilePath, VectorFilePath + ".tmp" })
        {
            TryDelete(path);
        }

        try
        {
            if (Directory.Exists(ModelFolder))
            {
                Directory.Delete(ModelFolder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"The search-by-meaning model could not be removed from {ModelFolder}: {ex.Message}");
        }

        Raise();
    }

    // ----- status, update and search -----

    public async Task<SemanticStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var installed = IsModelInstalled;
        var enabled = IsEnabled;
        var request = JsonSerializer.Serialize(new { indexFile = _content.IndexFilePath, modelDir = ModelFolder });
        try
        {
            var json = await Task.Run(() => Call(Native.nexus_semantic_status(request)), ct).ConfigureAwait(false);
            return ParseStatus(json, installed, enabled);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new SemanticStatus(installed, enabled, 0, 0, 0, null, false, EngineMissing(ex));
        }
    }

    internal static SemanticStatus ParseStatus(string json, bool installed, bool enabled)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!Bool(r, "ok"))
            {
                return new SemanticStatus(installed, enabled, 0, 0, 0, null, false, Str(r, "error") ?? "Search by meaning could not be read");
            }

            var built = Long(r, "built");
            return new SemanticStatus(
                installed,
                enabled,
                (int)Math.Min(Long(r, "files"), int.MaxValue),
                (int)Math.Min(Long(r, "indexFiles"), int.MaxValue),
                Long(r, "bytes"),
                built > 0 ? DateTimeOffset.FromUnixTimeSeconds(built).LocalDateTime : null,
                Bool(r, "updating"),
                Str(r, "error"));
        }
        catch (JsonException)
        {
            return new SemanticStatus(installed, enabled, 0, 0, 0, null, false, "Unexpected reply from the search engine");
        }
    }

    public async Task<SemanticUpdateResult> UpdateAsync(IProgress<ContentBuildProgress>? progress = null, CancellationToken ct = default)
    {
        if (!IsModelInstalled)
        {
            return new SemanticUpdateResult(false, false, 0, 0, 0, 0, 0, 0, "The search-by-meaning model is not on this PC");
        }

        var request = JsonSerializer.Serialize(new { indexFile = _content.IndexFilePath, modelDir = ModelFolder, begun = true });
        await OneUpdate.WaitAsync(ct).ConfigureAwait(false);
        _updating = true;
        Raise();
        try
        {
            Native.nexus_semantic_begin();
            using var cancel = ct.Register(Native.nexus_semantic_cancel);
            using var poll = progress == null ? null : new Timer(_ => ReportProgress(progress), null, 500, 500);
            var json = await Task.Run(() => Call(Native.nexus_semantic_update(request)), CancellationToken.None).ConfigureAwait(false);
            var result = ParseUpdate(json);
            if (result.Ok && (result.Embedded > 0 || result.Removed > 0))
            {
                _log?.Log(LogLevel.Info, $"Search by meaning updated: {result.Embedded} file(s) embedded, {result.Removed} removed, {result.Seconds:0.#} s");
            }
            else if (!result.Ok && !result.Cancelled)
            {
                _log?.Log(LogLevel.Warning, $"Search by meaning could not be updated: {result.Error}");
            }

            return result;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new SemanticUpdateResult(false, false, 0, 0, 0, 0, 0, 0, EngineMissing(ex));
        }
        finally
        {
            _updating = false;
            OneUpdate.Release();
            Raise();
        }
    }

    internal static SemanticUpdateResult ParseUpdate(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            return new SemanticUpdateResult(
                Bool(r, "ok"),
                Bool(r, "cancelled"),
                Long(r, "files"),
                Long(r, "embedded"),
                Long(r, "reused"),
                Long(r, "removed"),
                Long(r, "left"),
                r.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 0,
                Bool(r, "ok") ? null : Str(r, "error") ?? "Search by meaning could not be updated");
        }
        catch (JsonException)
        {
            return new SemanticUpdateResult(false, false, 0, 0, 0, 0, 0, 0, "Unexpected reply from the search engine");
        }
    }

    private static void ReportProgress(IProgress<ContentBuildProgress> progress)
    {
        try
        {
            using var doc = JsonDocument.Parse(Call(Native.nexus_semantic_progress()));
            var r = doc.RootElement;
            progress.Report(new ContentBuildProgress(1, Long(r, "total"), Long(r, "done")));
        }
        catch (Exception ex) when (ex is JsonException or DllNotFoundException or EntryPointNotFoundException)
        {
            // progress is best effort
        }
    }

    public async Task<ContentSearchResult> SearchAsync(ContentSearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!IsEnabled || !IsModelInstalled || string.IsNullOrWhiteSpace(query.Text))
        {
            return new ContentSearchResult(Array.Empty<ContentHit>(), 0, Array.Empty<string>(), true, null);
        }

        var request = JsonSerializer.Serialize(new
        {
            indexFile = _content.IndexFilePath,
            modelDir = ModelFolder,
            query = query.Text,
            kinds = (query.Kinds ?? Array.Empty<ContentKind>()).Select(k => k.ToString().ToLowerInvariant()).ToArray(),
            folder = string.IsNullOrWhiteSpace(query.Folder) ? null : query.Folder,
            limit = Math.Clamp(query.Limit, 1, 1000),
        });
        try
        {
            // The query is embedded on this call (tens of milliseconds); the first call also loads the model.
            var json = await Task.Run(() => Call(Native.nexus_semantic_search(request)), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var result = ContentSearchService.ParseSearch(json);
            return result with { Words = Array.Empty<string>() };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return ContentSearchResult.Failed(EngineMissing(ex), hasIndex: false) with { EngineUnavailable = true };
        }
    }

    // ----- the background update -----

    public void RequestUpdate()
    {
        if (!IsEnabled || !IsModelInstalled || _stop.IsCancellationRequested)
        {
            return;
        }

        lock (_gate)
        {
            _pending = true;
            if (_background is { IsCompleted: false })
            {
                return;
            }

            _backgroundRun?.Dispose();
            _backgroundRun = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var token = _backgroundRun.Token;
            _background = Task.Run(() => RunAsync(token));
        }
    }

    /// <summary>Gets the background update now running, if any (tests wait for it).</summary>
    internal Task? Background => _background;

    private void StopBackground()
    {
        lock (_gate)
        {
            _pending = false;
            try
            {
                _backgroundRun?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already over
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (!_pending)
                    {
                        return;
                    }

                    _pending = false;
                }

                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                if (!IsEnabled || !IsModelInstalled)
                {
                    return;
                }

                // Shown in the status strip; Pause there stops it (what was done is kept, the rest follows on Resume).
                using var job = _work?.Begin("Updating search by meaning");
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, job?.Paused ?? CancellationToken.None);
                var progress = job == null ? null : BackgroundWork.ContentProgress(job);
                var result = await UpdateAsync(progress, stop.Token).ConfigureAwait(false);
                if (result.Cancelled && job?.Paused.IsCancellationRequested == true && !ct.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        _pending = true; // go on after Resume
                    }
                }
                else if (result.Ok)
                {
                    _features?.Report(AutomaticFeatureIds.ContentIndex, $"Search by meaning: {result.Files:N0} files ready, {result.Embedded:N0} read now");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // turned off or the app is closing
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Warning, "Search by meaning is not updated: the search engine is missing", ex);
        }
    }

    // ----- hosted service: catch up after start -----

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Only local work, and only when the user turned it on and has the model: files changed while the app was
        // closed get their vectors. Nothing is downloaded.
        _ = Task.Run(async () =>
        {
            try
            {
                await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), _stop.Token).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMinutes(2), _stop.Token).ConfigureAwait(false);
                if (_features?.IsOn(AutomaticFeatureIds.ContentIndex) != false)
                {
                    RequestUpdate();
                }
            }
            catch (OperationCanceledException)
            {
                // closing
            }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already disposed
        }

        return Task.CompletedTask;
    }

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
        _backgroundRun?.Dispose();
        _oneDownload.Dispose();
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private static void TryDelete(string? path)
    {
        if (path == null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private static HttpClient DefaultHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Winhance-FS");
        return client;
    }

    private static string EngineMissing(Exception ex) => ex is DllNotFoundException
        ? "The search engine (nexus_core.dll) is missing"
        : "The search engine (nexus_core.dll) is out of date";

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static long Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Call(IntPtr reply)
    {
        if (reply == IntPtr.Zero)
        {
            return "{\"ok\":false,\"error\":\"No reply from the search engine\"}";
        }

        try
        {
            return Marshal.PtrToStringUTF8(reply) ?? string.Empty;
        }
        finally
        {
            Native.nexus_free_string(reply);
        }
    }

    private static class Native
    {
        private const string Dll = "nexus_core";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_semantic_update([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_semantic_search([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_semantic_status([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_semantic_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_semantic_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_semantic_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_semantic_unload();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
