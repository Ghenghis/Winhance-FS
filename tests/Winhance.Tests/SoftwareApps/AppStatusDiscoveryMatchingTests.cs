using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.SoftwareApps.Interfaces;
using Winhance.Core.Features.SoftwareApps.Models;
using Winhance.Infrastructure.Features.SoftwareApps.Services;
using Xunit;

namespace Winhance.Tests.SoftwareApps;

/// <summary>
/// Installed-app matching on the Software &amp; Apps page: sample package and uninstall lists only, nothing is
/// installed or queried.
/// </summary>
public class AppStatusDiscoveryMatchingTests
{
    private const string VcRedistX64Pattern =
        "Microsoft Visual C++ 2015-2022 Redistributable (x64) - {version}|Microsoft Visual C++ v14 Redistributable (x64) - {version}";

    private const string DotNet31Pattern =
        "Microsoft .NET Runtime - 3.1.{version} ({arch})|Microsoft .NET Core Runtime - 3.1.{version} ({arch})";

    private static AppStatusDiscoveryService CreateService() => new(
        Mock.Of<ILogService>(),
        Mock.Of<IPowerShellExecutionService>(),
        Mock.Of<IWinGetService>());

    private static ItemDefinition Runtime(string winGetId) =>
        ExternalAppDefinitions.RuntimesAndDependencies.GetRuntimesAndDependencies().Items
            .Single(d => d.WinGetPackageId == winGetId);

    private static HashSet<(string DisplayName, string Publisher)> Programs(params string[] displayNames) =>
        displayNames.Select(n => (n, "Microsoft Corporation")).ToHashSet();

    [Theory]
    [InlineData("Microsoft .NET Core Runtime - 3.1.32 (x64)", DotNet31Pattern, true)]
    [InlineData("Microsoft .NET Runtime - 3.1.32 (x64)", DotNet31Pattern, true)]
    [InlineData("Microsoft Visual C++ v14 Redistributable (x64) - 14.51.36247", VcRedistX64Pattern, true)]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135", VcRedistX64Pattern, true)]
    [InlineData("Microsoft Visual C++ 2008 Redistributable - x64 9.0.30729.6161", "Microsoft Visual C++ 2008 Redistributable - x64 {version}", true)]
    [InlineData("Microsoft .NET Runtime - 5.0.17 (x64)", DotNet31Pattern, false)]
    [InlineData("Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.30501", VcRedistX64Pattern, false)]
    [InlineData("Microsoft Visual C++ v14 Redistributable (x86) - 14.51.36247", VcRedistX64Pattern, false)]
    [InlineData("", "Foo {version}", false)]
    public void MatchesDisplayNamePattern_ReturnsExpected(string input, string pattern, bool expected)
    {
        AppStatusDiscoveryService.MatchesDisplayNamePattern(input, pattern).Should().Be(expected);
    }

    [Theory]
    [InlineData("Microsoft.VCRedist.2015+.x64", "Microsoft Visual C++ v14 Redistributable (x64) - 14.51.36247")]
    [InlineData("Microsoft.VCRedist.2015+.x64", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135")]
    [InlineData("Microsoft.VCRedist.2015+.x86", "Microsoft Visual C++ v14 Redistributable (x86) - 14.51.36247")]
    [InlineData("Microsoft.VCRedist.2015+.arm64", "Microsoft Visual C++ v14 Redistributable (arm64) - 14.51.36247")]
    [InlineData("Microsoft.VCRedist.2013.x64", "Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.40664")]
    [InlineData("Microsoft.VCRedist.2010.x86", "Microsoft Visual C++ 2010  x86 Redistributable - 10.0.40219")]
    [InlineData("Microsoft.DotNet.Runtime.3_1", "Microsoft .NET Core Runtime - 3.1.32 (x64)")]
    [InlineData("Microsoft.DotNet.Runtime.8", "Microsoft .NET Runtime - 8.0.11 (x64)")]
    public void Fallback_DetectsCatalogRuntimeFromItsUninstallDisplayName(string winGetId, string displayName)
    {
        var sut = CreateService();

        sut.MatchesInstalledProgram(Runtime(winGetId), Programs(displayName)).Should().BeTrue();
    }

    [Theory]
    [InlineData("Microsoft.VCRedist.2015+.x64", "Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.40664")]
    [InlineData("Microsoft.VCRedist.2015+.x64", "Microsoft Visual C++ v14 Redistributable (x86) - 14.51.36247")]
    [InlineData("Microsoft.DotNet.Runtime.8", "Microsoft .NET Runtime - 6.0.36 (x64)")]
    [InlineData("Microsoft.DotNet.Runtime.8", "Microsoft ASP.NET Core 8.0.11 - Shared Framework (x64)")]
    public void Fallback_DoesNotReportAnotherRuntimeAsInstalled(string winGetId, string displayName)
    {
        var sut = CreateService();

        sut.MatchesInstalledProgram(Runtime(winGetId), Programs(displayName)).Should().BeFalse();
    }

    [Fact]
    public void Fallback_WithoutDisplayNamePattern_StillUsesWinGetIdMatch()
    {
        var sut = CreateService();
        var app = new ItemDefinition
        {
            Id = "external-app-vlc",
            Name = "VLC media player",
            Description = "",
            WinGetPackageId = "VideoLAN.VLC",
        };

        sut.MatchesInstalledProgram(app, new HashSet<(string, string)> { ("VLC media player", "VideoLAN") }).Should().BeTrue();
        sut.MatchesInstalledProgram(app, Programs("MediaMonkey 5")).Should().BeFalse();
    }

    [Fact]
    public void WinGetTable_KeepsStoreProductIds_SoStoreInstallsMatchTheirCatalogEntry()
    {
        var sut = CreateService();
        var table = string.Join('\n',
            "Name                       Id                            Version        Source",
            "-----------------------------------------------------------------------------------",
            "WhatsApp                   9NKSQGP7F2NH                  2.2450.6.0     msstore",
            "Foxit PDF Reader           XPFCG5NRKXQPKT                2025.1.0       msstore",
            "7-Zip 24.09 (x64)          7zip.7zip                     24.09          winget",
            "Some Tool                  SomeTool                      1.0",
            "");
        var ids = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);

        sut.ParseWinGetTableOutput(table, ids, names);

        ids.Should().Contain(["9NKSQGP7F2NH", "XPFCG5NRKXQPKT", "7zip.7zip"]);
        ids.Should().NotContain("SomeTool");
        names.Should().Contain(["WhatsApp", "Foxit PDF Reader"]);
    }

    [Theory]
    [InlineData("9NKSQGP7F2NH", true)]
    [InlineData("XPFCG5NRKXQPKT", true)]
    [InlineData("Microsoft.VCRedist.2015+.x64", true)]
    [InlineData("SomeTool", false)]
    [InlineData("9NKSQGP7F2N", false)]
    [InlineData("", false)]
    public void IsListedPackageId_AcceptsWinGetAndStoreIds(string id, bool expected)
    {
        AppStatusDiscoveryService.IsListedPackageId(id).Should().Be(expected);
    }
}
