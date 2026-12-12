using System.IO;
using System.Net;
using System.Net.Http;
using FluentAssertions;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Tests.Common;

/// <summary>Plan E9: the update check at start is off by default and sends nothing beyond the version request.</summary>
public sealed class UpdateCheckSettingTests : IDisposable
{
    private const string LatestUrl = "https://api.github.com/repos/Ghenghis/Winhance-FS/releases/latest";

    private const string NewerRelease = """
        {
          "tag_name": "v99.0.0",
          "html_url": "https://github.com/Ghenghis/Winhance-FS/releases/tag/v99.0.0",
          "published_at": "2026-12-12T12:00:00Z",
          "assets": [
            {
              "name": "Winhance-FS-Setup-v99.0.0.exe",
              "browser_download_url": "https://github.com/Ghenghis/Winhance-FS/releases/download/v99.0.0/Winhance-FS-Setup-v99.0.0.exe"
            }
          ]
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winhance-update-check-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string File_ => Path.Combine(_dir, "update-check.json");

    [Fact]
    public void Setting_is_off_by_default()
    {
        new UpdateCheckSetting(file: File_).IsOn.Should().BeFalse();
        File.Exists(File_).Should().BeFalse("reading the setting writes nothing");
    }

    [Fact]
    public void Setting_is_remembered()
    {
        new UpdateCheckSetting(file: File_).SetOn(true).Should().BeTrue();
        new UpdateCheckSetting(file: File_).IsOn.Should().BeTrue();

        new UpdateCheckSetting(file: File_).SetOn(false).Should().BeTrue();
        new UpdateCheckSetting(file: File_).IsOn.Should().BeFalse();
    }

    [Fact]
    public void Damaged_setting_file_means_off()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "{ damaged");
        new UpdateCheckSetting(file: File_).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task Check_at_start_sends_nothing_while_the_setting_is_off()
    {
        var handler = new RecordingHandler(_ => Ok(NewerRelease));
        using var http = new HttpClient(handler);
        var service = new VersionService(new NullLog(), http, () => VersionInfo.FromTag("v1.0.0"), new UpdateCheckSetting(file: File_));

        var result = await service.CheckForUpdateAtStartAsync();

        result.Should().BeNull();
        handler.Requests.Should().BeEmpty("with the check off nothing is sent to GitHub");
    }

    [Fact]
    public async Task Check_at_start_without_a_setting_is_off()
    {
        var handler = new RecordingHandler(_ => Ok(NewerRelease));
        using var http = new HttpClient(handler);
        var service = new VersionService(new NullLog(), http, () => VersionInfo.FromTag("v1.0.0"));

        (await service.CheckForUpdateAtStartAsync()).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Check_at_start_when_on_says_a_newer_release_exists_with_one_plain_version_request()
    {
        var setting = new UpdateCheckSetting(file: File_);
        setting.SetOn(true);
        var handler = new RecordingHandler(_ => Ok(NewerRelease));
        using var http = new HttpClient(handler);
        var service = new VersionService(new NullLog(), http, () => VersionInfo.FromTag("v2.3.0"), setting);

        var result = await service.CheckForUpdateAtStartAsync();

        result.Should().NotBeNull();
        result!.IsUpdateAvailable.Should().BeTrue();
        result.Version.Should().Be("v99.0.0");

        // Only the version request: one GET of the latest release, no body, no cookies or identifiers, and no header
        // beyond the User-Agent GitHub requires.
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.Should().Be(new Uri(LatestUrl));
        request.HadContent.Should().BeFalse();
        request.Headers.Should().BeEquivalentTo(new[] { "User-Agent" });
    }

    [Fact]
    public async Task Check_at_start_when_on_and_up_to_date_offers_nothing()
    {
        var setting = new UpdateCheckSetting(file: File_);
        setting.SetOn(true);
        var handler = new RecordingHandler(_ => Ok(NewerRelease));
        using var http = new HttpClient(handler);
        var service = new VersionService(new NullLog(), http, () => VersionInfo.FromTag("v99.0.0"), setting);

        var result = await service.CheckForUpdateAtStartAsync();

        result.Should().NotBeNull();
        result!.IsUpdateAvailable.Should().BeFalse();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Turning_the_setting_on_takes_effect_without_a_restart()
    {
        var setting = new UpdateCheckSetting(file: File_);
        var handler = new RecordingHandler(_ => Ok(NewerRelease));
        using var http = new HttpClient(handler);
        var service = new VersionService(new NullLog(), http, () => VersionInfo.FromTag("v2.3.0"), setting);

        (await service.CheckForUpdateAtStartAsync()).Should().BeNull();
        setting.SetOn(true);
        (await service.CheckForUpdateAtStartAsync())!.IsUpdateAvailable.Should().BeTrue();
        handler.Requests.Should().ContainSingle();
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed record Sent(HttpMethod Method, Uri? Uri, bool HadContent, IReadOnlyList<string> Headers);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(request.Method, request.RequestUri, request.Content != null, request.Headers.Select(h => h.Key).ToList()));
            return Task.FromResult(send(request));
        }
    }

    private sealed class NullLog : ILogService
    {
        public event EventHandler<LogMessageEventArgs>? LogMessageGenerated;

        public string GetLogPath() => string.Empty;

        public void Log(LogLevel level, string message, Exception? exception = null) =>
            LogMessageGenerated?.Invoke(this, new LogMessageEventArgs(level, message, exception));

        public void LogError(string message, Exception? exception = null) => Log(LogLevel.Error, message, exception);

        public void LogInformation(string message) => Log(LogLevel.Info, message);

        public Task LogPerformanceAsync(string operation, TimeSpan duration, string? source = null) => Task.CompletedTask;

        public void LogSuccess(string message) => Log(LogLevel.Success, message);

        public void LogWarning(string message) => Log(LogLevel.Warning, message);

        public void StartLog()
        {
        }

        public void StopLog()
        {
        }
    }
}
