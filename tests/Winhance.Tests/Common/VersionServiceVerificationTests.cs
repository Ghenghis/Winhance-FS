using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// 1.6.0: updates are only launched after their SHA-256 matches the hash published with the release
/// (GitHub's asset digest and/or the pipeline's ".sha256" file). These tests cover every refusal path;
/// none of them reaches the launch step.
/// </summary>
public class VersionServiceVerificationTests
{
    private const string LatestApi = "https://api.github.com/repos/Ghenghis/Winhance-FS/releases/latest";
    private const string SetupUrl = "https://example.test/Winhance-FS-Setup-v99.0.0.exe";
    private const string ChecksumUrl = "https://example.test/Winhance-FS-Setup-v99.0.0.exe.sha256";
    private static readonly string Zeros = new('0', 64);
    private static readonly string Ones = new('1', 64);

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Download_WithMismatchingDigest_IsRefused()
    {
        var http = new FakeHttp();
        http.Responses[LatestApi] = Release(digest: "sha256:" + Zeros, withChecksumFile: false);
        http.Responses[SetupUrl] = "these bytes do not hash to zeros";

        var service = new VersionService(new Mock<ILogService>().Object, new HttpClient(http));
        var act = () => service.DownloadAndInstallUpdateAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("failed verification");
        http.Requested.Should().Contain(SetupUrl);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Download_WithNoPublishedHash_IsRefusedBeforeDownloading()
    {
        var http = new FakeHttp();
        http.Responses[LatestApi] = Release(digest: null, withChecksumFile: false);

        var service = new VersionService(new Mock<ILogService>().Object, new HttpClient(http));
        var act = () => service.DownloadAndInstallUpdateAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("no published SHA-256");
        http.Requested.Should().NotContain(SetupUrl);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Download_WhenDigestAndChecksumFileDisagree_IsRefusedBeforeDownloading()
    {
        var http = new FakeHttp();
        http.Responses[LatestApi] = Release(digest: "sha256:" + Zeros, withChecksumFile: true);
        http.Responses[ChecksumUrl] = Ones + "  Winhance-FS-Setup-v99.0.0.exe";

        var service = new VersionService(new Mock<ILogService>().Object, new HttpClient(http));
        var act = () => service.DownloadAndInstallUpdateAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("disagree");
        http.Requested.Should().NotContain(SetupUrl);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Download_WithMismatchingChecksumFileOnly_IsRefused()
    {
        var http = new FakeHttp();
        http.Responses[LatestApi] = Release(digest: null, withChecksumFile: true);
        http.Responses[ChecksumUrl] = Ones + "  Winhance-FS-Setup-v99.0.0.exe";
        http.Responses[SetupUrl] = "payload";

        var service = new VersionService(new Mock<ILogService>().Object, new HttpClient(http));
        var act = () => service.DownloadAndInstallUpdateAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("failed verification");
    }

    [Theory]
    [Trait("Category", "Backend")]
    [InlineData("sha256:ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef0123456789", "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("sha512:abcd", null)]
    [InlineData("sha256:nothex", null)]
    [InlineData(null, null)]
    public void ParseSha256Digest_AcceptsOnlyWellFormedSha256(string? digest, string? expected)
    {
        VersionService.ParseSha256Digest(digest).Should().Be(expected);
    }

    [Theory]
    [Trait("Category", "Backend")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  Winhance.zip\r\n", "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("<html>not found</html>", null)]
    [InlineData("", null)]
    public void ParseSha256File_ReadsTheLeadingHash(string text, string? expected)
    {
        VersionService.ParseSha256File(text).Should().Be(expected);
    }

    private static string Release(string? digest, bool withChecksumFile)
    {
        string digestJson = digest == null ? string.Empty : $",\"digest\":\"{digest}\"";
        string checksum = withChecksumFile
            ? $",{{\"name\":\"Winhance-FS-Setup-v99.0.0.exe.sha256\",\"browser_download_url\":\"{ChecksumUrl}\"}}"
            : string.Empty;
        return "{\"tag_name\":\"v99.0.0\",\"html_url\":\"https://example.test/release\",\"assets\":[" +
               $"{{\"name\":\"Winhance-FS-Setup-v99.0.0.exe\",\"browser_download_url\":\"{SetupUrl}\"{digestJson}}}" +
               checksum + "]}";
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public Dictionary<string, string> Responses { get; } = new();
        public List<string> Requested { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            Requested.Add(url);
            return Task.FromResult(Responses.TryGetValue(url, out string? body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
