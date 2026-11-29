using System;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>1.6.0: folder copy/move used by F5/F6 and paste never follows links and never loses the source.</summary>
public class SafeDirectoryCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-safecopy-" + Guid.NewGuid().ToString("N"));

    public SafeDirectoryCopyTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "sub"));
        File.WriteAllText(Path.Combine(_root, "src", "a.txt"), "aaaa");
        File.WriteAllText(Path.Combine(_root, "src", "sub", "b.txt"), "bb");
    }

    public void Dispose()
    {
        // Remove junctions first so the recursive delete never follows them.
        foreach (var dir in Directory.Exists(_root)
                     ? Directory.EnumerateDirectories(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                     : Array.Empty<string>())
        {
            try
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(dir);
                }
            }
            catch (IOException)
            {
            }
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void Copy_SkipsALoopingJunction_InsteadOfRecursingForever()
    {
        MakeJunction(Path.Combine(_root, "src", "sub", "loop"), Path.Combine(_root, "src"));

        var stats = SafeDirectoryCopy.Copy(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));

        stats.Files.Should().Be(2);
        stats.Bytes.Should().Be(6);
        stats.SkippedLinks.Should().Be(1);
        Directory.Exists(Path.Combine(_root, "dst", "sub", "loop")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_RefusesTreesWithLinks_AndKeepsTheSource()
    {
        MakeJunction(Path.Combine(_root, "src", "sub", "link"), Path.Combine(_root, "elsewhere"));

        var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));

        act.Should().Throw<IOException>().WithMessage("*links*");
        File.Exists(Path.Combine(_root, "src", "sub", "b.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "dst")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_CopiesEverything_ThenRemovesSource()
    {
        SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));

        Directory.Exists(Path.Combine(_root, "src")).Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "dst", "a.txt")).Should().Be("aaaa");
        File.ReadAllText(Path.Combine(_root, "dst", "sub", "b.txt")).Should().Be("bb");
    }

    private static void MakeJunction(string link, string target)
    {
        Directory.CreateDirectory(target);
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, "the test needs a junction");
    }
}
