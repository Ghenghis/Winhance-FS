using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Winhance.WPF.Features.Common.Utilities;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>The illustrated guide ships beside the app and each page of the app opens its own guide page.</summary>
public class UserGuideTests
{
    private static string Docs()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var docs = Path.Combine(dir.FullName, "docs");
            if (File.Exists(Path.Combine(docs, "index.html")) && Directory.Exists(Path.Combine(docs, "guide")))
            {
                return docs;
            }
        }

        throw new InvalidOperationException("docs folder not found above " + AppContext.BaseDirectory);
    }

    [Theory]
    [InlineData("SoftwareApps")]
    [InlineData("ExternalApps")]
    [InlineData("Optimize")]
    [InlineData("Customize")]
    [InlineData("WimUtil")]
    [InlineData("MemoryCleaner")]
    [InlineData("WinhanceSettings")]
    [InlineData("FileManager")]
    [InlineData("SomethingElse")]
    public void Every_Page_Of_The_App_Has_A_Guide_Page(string route)
    {
        var page = UserGuide.PageFor(route);

        File.Exists(Path.Combine(Docs(), page.Replace('/', Path.DirectorySeparatorChar))).Should().BeTrue(page);
    }

    [Fact]
    public void The_Guide_Is_Copied_Beside_The_App_And_Opens_From_There()
    {
        // The test output receives the app's Guide folder the same way the app's own output does.
        var folder = UserGuide.Folder();

        folder.Should().NotBeNull("the Guide folder ships beside the app");
        UserGuide.Target("guide/optimize.html").Should().Be(Path.Combine(folder!, "guide", "optimize.html"));
        UserGuide.Target("guide/no-such-page.html").Should().Be(Path.Combine(folder!, "index.html"));
        File.Exists(Path.Combine(folder!, "assets", "site.css")).Should().BeTrue();
        Directory.EnumerateFiles(Path.Combine(folder!, "images"), "*.png").Should().NotBeEmpty();
    }

    [Fact]
    public void Without_The_Guide_Folder_The_Guide_On_GitHub_Opens()
    {
        var empty = Path.Combine(Path.GetTempPath(), "winhance-noguide-" + Guid.NewGuid().ToString("N"));

        UserGuide.Target("guide/optimize.html", empty).Should().Be(UserGuide.OnlineFolder);
    }

    [Fact]
    public void Every_Link_And_Picture_In_The_Guide_Exists()
    {
        var docs = Docs();
        var missing = Directory.EnumerateFiles(docs, "*.html", SearchOption.AllDirectories)
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"(?:href|src|srcset)=""([^""#:]+)""")
                .Select(m => m.Groups[1].Value.Split('?')[0])
                .Where(target => target.Length > 0)
                .Where(target => !File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, target)))
                                 && !Directory.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, target))))
                .Select(target => $"{Path.GetRelativePath(docs, file)} -> {target}"))
            .ToList();

        missing.Should().BeEmpty();
    }
}
