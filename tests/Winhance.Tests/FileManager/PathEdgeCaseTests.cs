using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// 2.0 (plan B12): the paths real drives have. One sandbox holds a path over 260 characters, emoji and non-Latin
/// names, names ending in a dot or a space (only reachable with the \\?\ prefix), a junction that loops back to its
/// parent, a case-sensitive folder with two names differing only in case, and an online-only (cloud) file. Every
/// feature that walks or changes folders runs over it. Defined behaviour: see docs/PATH_EDGE_CASES.md.
/// </summary>
[Collection("NexusEngine")]
public sealed class PathEdgeCaseTests : IDisposable
{
    private const string Word = "pelicanquartz";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-edges-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly string _deep;
    private readonly string _emoji;
    private readonly string _dotted;
    private readonly string _spaced;
    private readonly string _loop;
    private readonly string _offline;
    private readonly bool _caseSensitive;

    public PathEdgeCaseTests()
    {
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "plain.txt"), $"{Word} plain");

        var deepDir = _data;
        while (deepDir.Length < 300)
        {
            deepDir = Path.Combine(deepDir, "a-rather-long-folder-name-0123456789");
        }

        Directory.CreateDirectory(deepDir);
        _deep = Path.Combine(deepDir, "deep note.txt");
        File.WriteAllText(_deep, $"{Word} deep");

        Directory.CreateDirectory(Path.Combine(_data, "names"));
        _emoji = Path.Combine(_data, "names", "📷 Ферма 😀.txt");
        File.WriteAllText(_emoji, $"{Word} emoji");

        // Win32 strips a trailing dot or space; only the \\?\ form keeps it (made by other tools, Linux, WSL).
        _dotted = Path.Combine(_data, "names", "trailing dot.txt.");
        File.WriteAllText(Long(_dotted), $"{Word} dotted");
        _spaced = Path.Combine(_data, "names", "spaced out.txt ");
        File.WriteAllText(Long(_spaced), $"{Word} spaced");

        _loop = Path.Combine(_data, "loop");
        Run($"mklink /J \"{_loop}\" \"{_data}\"");

        var cased = Path.Combine(_data, "cased");
        Directory.CreateDirectory(cased);
        _caseSensitive = Run($"fsutil file setCaseSensitiveInfo \"{cased}\" enable") == 0;
        if (_caseSensitive)
        {
            File.WriteAllText(Path.Combine(cased, "Readme.txt"), $"{Word} upper");
            File.WriteAllText(Path.Combine(cased, "README.txt"), $"{Word} lower");
        }

        _offline = Path.Combine(_data, "names", "cloud only.txt");
        File.WriteAllText(_offline, $"{Word} cloud");
        File.SetAttributes(_offline, FileAttributes.Offline);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_loop))
            {
                Directory.Delete(_loop); // the junction only, never what it points to
            }

            foreach (var file in Directory.EnumerateFiles(Long(_root), "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Long(_root), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Long(string path) => @"\\?\" + path;

    private static int Run(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>The files a full walk must find, each once.</summary>
    private IEnumerable<string> Expected()
    {
        yield return _deep;
        yield return _emoji;
        yield return _dotted;
        yield return _spaced;
    }

    [Fact]
    public async Task The_Name_Index_Finds_Every_Name_Once_And_Does_Not_Follow_The_Junction()
    {
        var engine = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        await engine.BuildIndexAsync(new[] { _data });

        foreach (var (query, path) in new[] { ("deep note", _deep), ("Ферма", _emoji), ("trailing", _dotted), ("spaced", _spaced) })
        {
            var found = await engine.SearchAsync(query);
            found.Results.Select(r => r.Path).Should().ContainSingle(p => p.Equals(path, StringComparison.Ordinal), query);
        }

        var all = await engine.SearchAsync("note", limit: 1000);
        all.Results.Should().NotContain(r => r.Path.StartsWith(_loop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "the junction is listed but never walked into");
        if (_caseSensitive)
        {
            var cased = await engine.SearchAsync("readme");
            cased.Results.Select(r => r.Name).Should().Contain(new[] { "Readme.txt", "README.txt" }, "both names in a case-sensitive folder are kept");
        }
    }

    [Fact]
    public async Task The_Content_Index_Reads_Every_File_Once_And_Leaves_Cloud_Files_Undownloaded()
    {
        var service = new ContentSearchService(indexFilePath: Path.Combine(_root, "content", "index.bin"));
        var build = await service.BuildAsync(new[] { _data }, ocr: false);

        build.Ok.Should().BeTrue(build.Error);
        build.OnlineOnly.Should().Be(1, "the cloud file is not downloaded to be read");
        var hits = (await service.SearchAsync(new ContentSearchQuery(Word))).Hits.Select(h => h.Path).ToList();
        hits.Should().Contain(Expected());
        hits.Should().OnlyHaveUniqueItems().And.NotContain(p => p.StartsWith(_loop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (_caseSensitive)
        {
            hits.Should().Contain(Path.Combine(_data, "cased", "Readme.txt")).And.Contain(Path.Combine(_data, "cased", "README.txt"));
        }
    }

    [Fact]
    public async Task Space_Recovery_Counts_Every_File_Once()
    {
        var service = new SpaceAnalyzerService(Mock.Of<ILogService>());
        var result = await service.AnalyzeAsync(_data, new SpaceAnalysisOptions());

        var files = 1 + 4 + 1 + (_caseSensitive ? 2 : 0); // plain, the four odd names, the cloud file, the cased pair
        static IEnumerable<string> Leaves(TreemapNode n) => n.IsFile ? new[] { n.FullPath } : n.Children.SelectMany(Leaves);
        result.TotalFiles.Should().Be(files, "the junction is not walked, so nothing is counted twice: " + string.Join(" | ", Leaves(result.RootNode).Select(p => p.Replace(_data, "D").Replace("a-rather-long-folder-name-0123456789", "L"))));
    }

    [Fact]
    public async Task Duplicates_Are_Found_Across_Odd_Names_And_Cloud_Files_Are_Not_Downloaded()
    {
        foreach (var path in Expected())
        {
            File.WriteAllText(Long(path), new string('d', 4096));
        }

        File.SetAttributes(_offline, FileAttributes.Normal);
        File.WriteAllText(_offline, new string('d', 4096));
        File.SetAttributes(_offline, FileAttributes.Offline);

        var service = new DuplicateFinderService(Mock.Of<ILogService>());
        var result = await service.ScanForDuplicatesAsync(new[] { _data }, new DuplicateScanOptions { VerifyWithFullHash = true });

        var group = result.Groups.Should().ContainSingle().Subject;
        group.Files.Select(f => f.Path).Should().BeEquivalentTo(Expected(), "each path once; the cloud file is left out");
        result.Notes.Should().Contain(n => n.Contains("online-only", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_File_Browser_Lists_Odd_Names_As_They_Are()
    {
        var service = new FileManagerService(Mock.Of<ILogService>());
        var names = (await service.GetDirectoryContentsAsync(Path.Combine(_data, "names"))).Select(e => e.Name).ToList();
        names.Should().Contain(new[] { "📷 Ферма 😀.txt", "trailing dot.txt.", "spaced out.txt ", "cloud only.txt" });

        var deep = (await service.GetDirectoryContentsAsync(Path.GetDirectoryName(_deep)!)).Select(e => e.Name);
        deep.Should().Contain("deep note.txt", "a folder over 260 characters lists like any other");
    }

    [Fact]
    public async Task Batch_Rename_Works_On_Emoji_And_Long_Paths()
    {
        var service = new BatchRenameService(Mock.Of<ILogService>());
        var rules = new[] { new RenameRule { Type = RenameRuleType.AddText, Enabled = true, TextToAdd = "new_", Position = TextPosition.Prefix } };

        var result = await service.ExecuteRenameAsync(new[] { _emoji, _deep }, rules);

        result.FilesFailed.Should().Be(0, string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
        File.Exists(Path.Combine(_data, "names", "new_📷 Ферма 😀.txt")).Should().BeTrue();
        File.Exists(Path.Combine(Path.GetDirectoryName(_deep)!, "new_deep note.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task Copying_The_Folder_Keeps_Every_Odd_Name_And_Skips_The_Junction()
    {
        var target = Path.Combine(_root, "copy");
        Directory.CreateDirectory(target);
        var engine = new FileTransferService { Recycle = _ => "not used" };

        var result = await engine.TransferAsync(new TransferRequest(TransferKind.Copy, new[] { _data }, target), _ => Task.FromResult(ConflictChoice.Skip));

        result.Failed.Should().Be(0, string.Join("; ", result.Items.Where(i => i.Outcome == TransferOutcome.Failed).Select(i => $"{i.Source}: {i.Error}")));
        result.SkippedLinks.Should().BeGreaterThan(0, "the junction is not copied into (it would copy forever)");
        string Copied(string path) => Path.Combine(target, "data") + path[_data.Length..]; // GetRelativePath would strip a trailing dot
        foreach (var path in Expected())
        {
            File.Exists(Long(Copied(path))).Should().BeTrue(path);
        }

        File.ReadAllText(Long(Copied(_dotted))).Should().Contain("dotted", "the name ending in a dot is the same file, not a stripped twin");
    }

    [Fact]
    public async Task A_Drive_That_Goes_Away_Mid_Copy_Fails_Those_Items_And_Ends_Normally()
    {
        var letter = "PQRSTUVWXYZ".Select(c => $"{c}:").FirstOrDefault(d => !Directory.Exists(d + "\\"));
        if (letter == null)
        {
            return; // no free drive letter on this machine
        }

        var source = Path.Combine(_root, "many");
        Directory.CreateDirectory(source);
        for (var i = 0; i < 200; i++)
        {
            File.WriteAllBytes(Path.Combine(source, $"f{i:000}.bin"), new byte[256 * 1024]);
        }

        var backing = Path.Combine(_root, "removable");
        Directory.CreateDirectory(backing);
        if (Run($"subst {letter} \"{backing}\"") != 0)
        {
            return; // subst is not available here
        }

        try
        {
            var removed = 0;
            var engine = new FileTransferService { Recycle = _ => "not used" };
            var progress = new Progress<TransferProgress>(_ =>
            {
                if (Interlocked.Exchange(ref removed, 1) == 0)
                {
                    Run($"subst {letter} /d");
                }
            });

            var copy = engine.TransferAsync(new TransferRequest(TransferKind.Copy, Directory.GetFiles(source), letter + "\\"), _ => Task.FromResult(ConflictChoice.Skip), progress: progress);
            var result = await copy.WaitAsync(TimeSpan.FromMinutes(2));

            result.Cancelled.Should().BeFalse();
            result.Items.Should().HaveCount(200, "every item has an outcome");
            result.Failed.Should().BeGreaterThan(0, "items after the drive went away fail");
            result.Items.Where(i => i.Outcome == TransferOutcome.Failed).Should().OnlyContain(i => !string.IsNullOrEmpty(i.Error), "each failure says why");
        }
        finally
        {
            Run($"subst {letter} /d");
        }
    }

    [Fact]
    public async Task A_Network_Path_Lists_And_Indexes_By_Walking()
    {
        var unc = @"\\localhost\" + _data[0] + "$" + _data[2..];
        if (!Directory.Exists(unc))
        {
            return; // no administrative share here
        }

        var listed = (await new FileManagerService(Mock.Of<ILogService>()).GetDirectoryContentsAsync(Path.Combine(unc, "names"))).Select(e => e.Name);
        listed.Should().Contain("📷 Ферма 😀.txt");

        var engine = new NexusIndexerService(null, Path.Combine(_root, "index-unc", "search-index.bin"));
        var info = await engine.BuildIndexAsync(new[] { unc });
        info.Roots.Should().ContainSingle().Which.Method.Should().Be("scan", "a network folder has no drive table to read");
        (await engine.SearchAsync("deep note")).Results.Should().ContainSingle();
    }
}
