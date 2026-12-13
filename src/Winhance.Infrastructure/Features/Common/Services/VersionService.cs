using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Infrastructure.Features.Common.Services
{
    public class VersionService : IVersionService
    {
        private readonly ILogService _logService;
        private readonly HttpClient _httpClient;
        private readonly Func<VersionInfo>? _currentVersionProvider;
        private readonly IUpdateCheckSetting? _updateCheck;
        private const string RepositoryOwner = "Ghenghis";
        private const string RepositoryName = "Winhance-FS";
        private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest";
        private const string ReleasesApiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases";
        private const string LatestReleasePageUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/latest";
        private const string UserAgent = "Winhance-FS-Update-Checker";
        private ReleaseAsset? _latestReleaseAsset;

        /// <summary>
        /// A downloadable release file plus what is needed to verify it: GitHub's own SHA-256
        /// <c>digest</c> for the asset and/or the URL of the <c>.sha256</c> file the release pipeline
        /// publishes next to it.
        /// </summary>
        private sealed record ReleaseAsset(string Name, string Url, string? Digest, string? ChecksumUrl);

        public VersionService(ILogService logService)
            : this(logService, new HttpClient())
        {
        }

        public VersionService(ILogService logService, HttpClient httpClient)
            : this(logService, httpClient, null)
        {
        }

        public VersionService(ILogService logService, HttpClient httpClient, Func<VersionInfo>? currentVersionProvider)
            : this(logService, httpClient, currentVersionProvider, null)
        {
        }

        /// <param name="updateCheck">Settings → "Check for updates" (plan E9); without it the check at start is off.</param>
        public VersionService(ILogService logService, HttpClient httpClient, Func<VersionInfo>? currentVersionProvider, IUpdateCheckSetting? updateCheck)
        {
            _logService = logService;
            _httpClient = httpClient;
            _currentVersionProvider = currentVersionProvider;
            _updateCheck = updateCheck;

            if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
            {
                _httpClient.DefaultRequestHeaders.Add("User-Agent", UserAgent);
            }
        }

        public VersionInfo GetCurrentVersion()
        {
            if (_currentVersionProvider != null)
            {
                return _currentVersionProvider();
            }

            try
            {
                // Get the assembly version
                Assembly assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();

                // Prefer the version embedded in the assembly: Assembly.Location is empty in single-file
                // (portable) builds, so reading the file's version info alone reported 0.0.0 there.
                string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

                if (string.IsNullOrWhiteSpace(version))
                {
                    string? location = !string.IsNullOrEmpty(assembly.Location) ? assembly.Location : Environment.ProcessPath;
                    if (string.IsNullOrEmpty(location))
                    {
                        _logService.Log(LogLevel.Error, "Could not determine the application version for the update check");
                        return CreateDefaultVersion();
                    }

                    FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(location);
                    version = versionInfo.ProductVersion ?? versionInfo.FileVersion ?? "v0.0.0";
                }

                // Trim any build metadata (anything after the + symbol)
                int plusIndex = version.IndexOf('+');
                if (plusIndex > 0)
                {
                    version = version.Substring(0, plusIndex);
                }

                // If the version doesn't start with 'v', add it
                if (!version.StartsWith("v", StringComparison.Ordinal))
                {
                    version = $"v{version}";
                }

                return VersionInfo.FromTag(version);
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error getting current version: {ex.Message}", ex);
                return CreateDefaultVersion();
            }
        }

        /// <inheritdoc />
        public async Task<VersionInfo?> CheckForUpdateAtStartAsync()
        {
            if (_updateCheck?.IsOn != true)
            {
                return null;
            }

            return await CheckForUpdateAsync();
        }

        public async Task<VersionInfo> CheckForUpdateAsync()
        {
            try
            {
                _logService.Log(LogLevel.Info, $"Checking for updates from {RepositoryOwner}/{RepositoryName}...");

                // Get the latest release information from GitHub API
                HttpResponseMessage response = await _httpClient.GetAsync(LatestReleaseApiUrl);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    _logService.Log(
                        LogLevel.Info,
                        $"No published releases found for {RepositoryOwner}/{RepositoryName}.");
                    return new VersionInfo { IsUpdateAvailable = false };
                }

                response.EnsureSuccessStatusCode();

                string responseBody = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(responseBody);

                // Extract the tag name (version) from the response
                string tagName = doc.RootElement.GetProperty("tag_name").GetString() ?? "v0.0.0";
                string htmlUrl = doc.RootElement.GetProperty("html_url").GetString() ?? string.Empty;
                DateTime publishedAt = doc.RootElement.TryGetProperty("published_at", out JsonElement publishedElement) &&
                                      DateTime.TryParse(publishedElement.GetString(), out DateTime published)
                                      ? published
                                      : DateTime.MinValue;

                VersionInfo latestVersion = VersionInfo.FromTag(tagName);
                if (string.IsNullOrWhiteSpace(latestVersion.Version))
                {
                    _logService.Log(LogLevel.Warning, $"Latest release tag '{tagName}' could not be parsed.");
                    return new VersionInfo { IsUpdateAvailable = false };
                }

                if (publishedAt != DateTime.MinValue)
                {
                    latestVersion.ReleaseDate = publishedAt;
                }

                ReleaseAsset? asset = SelectBestReleaseAsset(doc.RootElement);
                _latestReleaseAsset = asset;
                string? assetDownloadUrl = asset?.Url;
                latestVersion.DownloadUrl = !string.IsNullOrWhiteSpace(assetDownloadUrl)
                    ? assetDownloadUrl
                    : (!string.IsNullOrWhiteSpace(htmlUrl) ? htmlUrl : LatestReleasePageUrl);

                // Compare with current version
                VersionInfo currentVersion = GetCurrentVersion();
                latestVersion.IsUpdateAvailable =
                    latestVersion.IsNewerThan(currentVersion) &&
                    !string.IsNullOrWhiteSpace(assetDownloadUrl);

                if (latestVersion.IsNewerThan(currentVersion) && string.IsNullOrWhiteSpace(assetDownloadUrl))
                {
                    _logService.Log(
                        LogLevel.Warning,
                        $"Release {latestVersion.Version} exists on {RepositoryOwner}/{RepositoryName}, but it has no downloadable assets.");
                }

                _logService.Log(LogLevel.Info, $"Current version: {currentVersion.Version}, Latest version: {latestVersion.Version}, Update available: {latestVersion.IsUpdateAvailable}");

                return latestVersion;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Offline, no name resolution, GitHub did not answer in time, or it answered with an error status:
                // not an app error (the 2.2.0 soak's only log error was this, during a network outage).
                string why = ex is HttpRequestException { StatusCode: { } status }
                    ? $"GitHub answered {(int)status} {status}"
                    : "no connection to GitHub";
                _logService.Log(LogLevel.Warning, $"Could not check for updates ({why}): {ex.Message}");
                return new VersionInfo { IsUpdateAvailable = false };
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error checking for updates: {ex.Message}", ex);
                return new VersionInfo { IsUpdateAvailable = false };
            }
        }

        public async Task DownloadAndInstallUpdateAsync()
        {
            try
            {
                _logService.Log(LogLevel.Info, "Downloading update...");

                ReleaseAsset? asset = _latestReleaseAsset ?? await GetLatestReleaseAssetAsync();
                if (asset == null)
                {
                    throw new InvalidOperationException(
                        $"No downloadable release asset was found for {RepositoryOwner}/{RepositoryName}. Publish an installer or portable ZIP on GitHub Releases first.");
                }

                await DownloadVerifyAndLaunchAsync(asset);

                _logService.Log(LogLevel.Info, "Update package launched successfully");
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error downloading or installing update: {ex.Message}", ex);
                throw;
            }
        }

        private async Task<ReleaseAsset?> GetLatestReleaseAssetAsync()
        {
            HttpResponseMessage response = await _httpClient.GetAsync(LatestReleaseApiUrl);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();

            string responseBody = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(responseBody);

            return SelectBestReleaseAsset(doc.RootElement);
        }

        /// <summary>
        /// Downloads a release asset into a fresh folder, verifies its SHA-256 against the published hash
        /// and launches it. The file stays open with writes blocked from verification until well after the
        /// launch, so nothing else can swap it in between. Throws (and deletes the download) when the hash
        /// is missing or does not match.
        /// </summary>
        private async Task DownloadVerifyAndLaunchAsync(ReleaseAsset asset)
        {
            string expected = await GetExpectedSha256Async(asset);

            string fileName = Path.GetFileName(asset.Name);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                fileName = "Winhance-FS.Update";
            }

            string folder = Path.Combine(Path.GetTempPath(), "Winhance-FS-Update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, fileName);

            FileStream? locked = null;
            try
            {
                // Download, then re-open read-only and deny writers: the bytes hashed are the bytes that get
                // launched. Everything from here on is inside the cleanup scope, so a failed or partial download
                // never leaves a file (or its folder) behind.
                using (HttpResponseMessage download = await _httpClient.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead))
                {
                    download.EnsureSuccessStatusCode();
                    await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await download.Content.CopyToAsync(target);
                }

                locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                string actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(locked));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The downloaded update '{fileName}' failed verification (SHA-256 {actual} does not match the published {expected}). It was deleted and not opened.");
                }

                _logService.Log(LogLevel.Info, $"Update {fileName} verified (SHA-256 {actual}), launching...");
                Process? process = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });

                // Keep the write lock while the installer (or Explorer, for a ZIP) opens the file.
                FileStream held = locked;
                locked = null;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (process != null)
                        {
                            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(10));
                        }
                        else
                        {
                            await Task.Delay(TimeSpan.FromMinutes(2));
                        }
                    }
                    catch (Exception)
                    {
                        // Timeout or process access error: release the lock anyway.
                    }
                    finally
                    {
                        held.Dispose();
                    }
                });
            }
            catch
            {
                locked?.Dispose(); // close before deleting
                TryDelete(path);
                try
                {
                    Directory.Delete(folder);
                }
                catch (Exception)
                {
                    // Not empty or already gone: nothing else to clean up.
                }

                throw;
            }
        }

        /// <summary>
        /// Returns the expected SHA-256 (upper-case hex) for an asset from GitHub's asset digest and/or the
        /// published <c>.sha256</c> file. Both must agree when both exist; at least one is required.
        /// </summary>
        private async Task<string> GetExpectedSha256Async(ReleaseAsset asset)
        {
            string? fromDigest = ParseSha256Digest(asset.Digest);
            string? fromFile = null;

            if (!string.IsNullOrWhiteSpace(asset.ChecksumUrl))
            {
                try
                {
                    string text = await _httpClient.GetStringAsync(asset.ChecksumUrl);
                    fromFile = ParseSha256File(text);
                }
                catch (HttpRequestException ex)
                {
                    _logService.Log(LogLevel.Warning, $"Could not read the checksum file for {asset.Name}: {ex.Message}");
                }
            }

            if (fromDigest != null && fromFile != null &&
                !string.Equals(fromDigest, fromFile, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The published checksums for '{asset.Name}' disagree (GitHub digest {fromDigest}, .sha256 file {fromFile}). The update was not downloaded.");
            }

            return fromDigest ?? fromFile ?? throw new InvalidOperationException(
                $"The release asset '{asset.Name}' has no published SHA-256, so it cannot be verified. The update was not downloaded; get it from {LatestReleasePageUrl} instead.");
        }

        /// <summary>Parses GitHub's asset digest (<c>sha256:&lt;hex&gt;</c>) into upper-case hex, or null.</summary>
        public static string? ParseSha256Digest(string? digest)
        {
            const string prefix = "sha256:";
            if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return NormalizeSha256(digest[prefix.Length..]);
        }

        /// <summary>Parses a <c>.sha256</c> file ("&lt;hex&gt;  name" or just the hex) into upper-case hex, or null.</summary>
        public static string? ParseSha256File(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string first = text.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
            return NormalizeSha256(first);
        }

        private static string? NormalizeSha256(string hex)
        {
            hex = hex.Trim();
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : null;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
                string? folder = Path.GetDirectoryName(path);
                if (folder != null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception)
            {
                // Best effort: the file is in a private temp folder.
            }
        }

        private static ReleaseAsset? SelectBestReleaseAsset(JsonElement release)
        {
            if (!release.TryGetProperty("assets", out JsonElement assets) ||
                assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            // name -> download URL, used to find each asset's published ".sha256" companion.
            var urlsByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement a in assets.EnumerateArray())
            {
                if (a.TryGetProperty("name", out JsonElement n) && a.TryGetProperty("browser_download_url", out JsonElement u) &&
                    n.GetString() is { Length: > 0 } nn && u.GetString() is { Length: > 0 } uu)
                {
                    urlsByName[nn] = uu;
                }
            }

            string architecture = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64",
            };

            ReleaseAsset? best = null;
            int bestScore = int.MinValue;

            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out JsonElement nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                string url = asset.TryGetProperty("browser_download_url", out JsonElement urlElement)
                    ? urlElement.GetString() ?? string.Empty
                    : string.Empty;

                if (string.IsNullOrWhiteSpace(url) || name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string normalizedName = name.ToLowerInvariant();
                int score = 0;

                if (normalizedName.Contains("winhance", StringComparison.Ordinal))
                {
                    score += 30;
                }

                if (normalizedName.Contains(architecture, StringComparison.Ordinal))
                {
                    score += 20;
                }

                if (normalizedName.Contains("setup", StringComparison.Ordinal) ||
                    normalizedName.Contains("installer", StringComparison.Ordinal))
                {
                    score += 40;
                }

                if (normalizedName.EndsWith(".exe", StringComparison.Ordinal))
                {
                    score += 12;
                }
                else if (normalizedName.EndsWith(".msi", StringComparison.Ordinal))
                {
                    score += 10;
                }
                else if (normalizedName.EndsWith(".zip", StringComparison.Ordinal))
                {
                    score += 8;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    string? digest = asset.TryGetProperty("digest", out JsonElement digestElement) &&
                                     digestElement.ValueKind == JsonValueKind.String
                        ? digestElement.GetString()
                        : null;
                    urlsByName.TryGetValue(name + ".sha256", out string? checksumUrl);
                    best = new ReleaseAsset(name, url, digest, checksumUrl);
                }
            }

            return best;
        }

        private VersionInfo CreateDefaultVersion()
        {
            // Create a default version based on the current date
            DateTime now = DateTime.Now;
            string versionTag = $"v{now.Year - 2000:D2}.{now.Month:D2}.{now.Day:D2}";

            return new VersionInfo
            {
                Version = versionTag,
                ReleaseDate = now,
            };
        }

        /// <inheritdoc />
        public async Task<VersionHistory> GetVersionHistoryAsync(int count = 10)
        {
            try
            {
                _logService.Log(LogLevel.Info, $"Fetching version history (last {count} releases)...");
                
                string apiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases?per_page={count}";
                HttpResponseMessage response = await _httpClient.GetAsync(apiUrl);
                
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    _logService.Log(LogLevel.Info, "No releases found.");
                    return new VersionHistory();
                }
                
                response.EnsureSuccessStatusCode();
                
                string responseBody = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                
                var history = new VersionHistory();
                VersionInfo currentVersion = GetCurrentVersion();
                history.CurrentVersion = currentVersion.Version;
                
                foreach (JsonElement release in doc.RootElement.EnumerateArray())
                {
                    string tagName = release.GetProperty("tag_name").GetString() ?? "v0.0.0";
                    string htmlUrl = release.GetProperty("html_url").GetString() ?? string.Empty;
                    string body = release.TryGetProperty("body", out JsonElement bodyElement) 
                        ? bodyElement.GetString() ?? string.Empty 
                        : string.Empty;
                    
                    DateTime publishedAt = release.TryGetProperty("published_at", out JsonElement publishedElement) &&
                                          DateTime.TryParse(publishedElement.GetString(), out DateTime published)
                                          ? published
                                          : DateTime.MinValue;
                    
                    bool isPrerelease = release.TryGetProperty("prerelease", out JsonElement prereleaseElement) &&
                                       prereleaseElement.GetBoolean();
                    
                    string? assetUrl = SelectBestReleaseAsset(release)?.Url;
                    
                    var entry = new VersionHistoryEntry
                    {
                        Version = tagName,
                        DisplayName = tagName,
                        ReleaseDate = publishedAt,
                        DownloadUrl = assetUrl ?? htmlUrl,
                        ReleaseNotes = body.Length > 500 ? body.Substring(0, 500) + "..." : body,
                        IsStable = !isPrerelease,
                        IsInstalled = tagName == currentVersion.Version,
                    };
                    
                    history.AddOrUpdateEntry(entry);
                }
                
                _logService.Log(LogLevel.Info, $"Fetched {history.Entries.Count} releases.");
                return history;
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error fetching version history: {ex.Message}", ex);
                return new VersionHistory { CurrentVersion = GetCurrentVersion().Version };
            }
        }

        /// <inheritdoc />
        public async Task DownloadAndInstallVersionAsync(string version)
        {
            try
            {
                _logService.Log(LogLevel.Info, $"Downloading version {version}...");
                
                // Get the specific release
                string apiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/tags/{version}";
                HttpResponseMessage response = await _httpClient.GetAsync(apiUrl);
                
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    throw new InvalidOperationException($"Version {version} not found on GitHub.");
                }
                
                response.EnsureSuccessStatusCode();
                
                string responseBody = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                
                ReleaseAsset? asset = SelectBestReleaseAsset(doc.RootElement);
                if (asset == null)
                {
                    throw new InvalidOperationException($"No downloadable asset found for version {version}.");
                }

                await DownloadVerifyAndLaunchAsync(asset);

                _logService.Log(LogLevel.Info, $"Version {version} installer launched successfully");
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error downloading version {version}: {ex.Message}", ex);
                throw;
            }
        }

        /// <inheritdoc />
        public async Task<VersionHistoryEntry?> GetPreviousVersionAsync()
        {
            try
            {
                var history = await GetVersionHistoryAsync(10);
                return history.GetPreviousVersion();
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Error, $"Error getting previous version: {ex.Message}", ex);
                return null;
            }
        }

        /// <inheritdoc />
        public bool CanRollback()
        {
            try
            {
                var history = GetVersionHistoryAsync(5).GetAwaiter().GetResult();
                return history.AvailableForRollback.Any();
            }
            catch
            {
                return false;
            }
        }
    }
}
