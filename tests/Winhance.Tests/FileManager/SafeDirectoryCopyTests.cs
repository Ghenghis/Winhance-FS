using System;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>The race tests set static hooks in SafeDirectoryCopy, so nothing else may run at the same time.</summary>
[CollectionDefinition("SafeDirectoryCopyHooks", DisableParallelization = true)]
public class SafeDirectoryCopyHooksCollection
{
}

/// <summary>1.6.0: folder copy/move used by F5/F6 and paste never follows links and never loses the source.</summary>
[Collection("SafeDirectoryCopyHooks")]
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

    [Fact]
    [Trait("Category", "Backend")]
    public void Copy_RefusesASourceThatIsItselfAJunction()
    {
        // Review fix: the root was never checked, so copying a junction copied its target.
        var link = Path.Combine(_root, "linked-src");
        MakeJunction(link, Path.Combine(_root, "src"));

        var act = () => SafeDirectoryCopy.Copy(link, Path.Combine(_root, "dst"));

        act.Should().Throw<IOException>().WithMessage("*is a link*");
        Directory.Exists(Path.Combine(_root, "dst")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_RefusesAnExistingDestination_AndNeverDeletesIt()
    {
        // Review fix: a failed move used to delete the whole destination, even one it had not created.
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(dst, "someone-elses.txt"), "keep me");

        var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst);

        act.Should().Throw<IOException>().WithMessage("*already exists*");
        File.ReadAllText(Path.Combine(dst, "someone-elses.txt")).Should().Be("keep me");
        File.Exists(Path.Combine(_root, "src", "a.txt")).Should().BeTrue("the source stays when nothing was moved");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_FailedMove_KeepsFilesAConcurrentCopyWroteIntoTheDestination()
    {
        // Review fix: cleanup after a failed move deleted the reserved folder recursively, including files another
        // operation had written into it meanwhile.
        var dst = Path.Combine(_root, "dst");
        SafeDirectoryCopy.AfterReserveForTests = d =>
        {
            File.WriteAllText(Path.Combine(d, "other-op.txt"), "theirs");
            File.WriteAllText(Path.Combine(d, "a.txt"), "theirs too"); // makes the move's own copy of a.txt fail
        };
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst);
            act.Should().Throw<IOException>();
        }
        finally
        {
            SafeDirectoryCopy.AfterReserveForTests = null;
        }

        File.ReadAllText(Path.Combine(dst, "other-op.txt")).Should().Be("theirs");
        File.ReadAllText(Path.Combine(dst, "a.txt")).Should().Be("theirs too");
        File.ReadAllText(Path.Combine(_root, "src", "a.txt")).Should().Be("aaaa", "the source is untouched");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_KeepsASourceFileReplacedBySameSizeContentDuringTheMove()
    {
        // Review fix: removal compared only path and size, so a different same-size file was deleted.
        var srcFile = Path.Combine(_root, "src", "a.txt");
        SafeDirectoryCopy.BeforeRemoveSourceForTests = _ =>
        {
            File.Delete(srcFile);
            File.WriteAllText(srcFile, "zzzz"); // same 4 bytes, different file
        };
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));
            act.Should().Throw<IOException>().WithMessage("*kept*");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }

        File.ReadAllText(srcFile).Should().Be("zzzz", "the replacement was never copied, so it must not be deleted");
        File.ReadAllText(Path.Combine(_root, "dst", "a.txt")).Should().Be("aaaa");
        File.Exists(Path.Combine(_root, "src", "sub", "b.txt")).Should().BeFalse("unchanged copied files are still moved");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void Copy_SkipsFileSymbolicLinks()
    {
        // Review fix: file links were copied as the file they point to. Creating one needs Administrator
        // rights or Developer Mode; without them the test has nothing to check.
        var outside = Path.Combine(_root, "outside-secret.txt");
        File.WriteAllText(outside, "secret");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "src", "link.txt"), outside);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        var stats = SafeDirectoryCopy.Copy(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));

        stats.SkippedLinks.Should().Be(1);
        stats.Files.Should().Be(2);
        File.Exists(Path.Combine(_root, "dst", "link.txt")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void PowerShellLiteral_EscapesEveryKindOfSingleQuote()
    {
        // Review fix: PowerShell also ends a '...' literal at ‘ ’ ‚ ‛, so a name like x’; calc; # could run a command.
        Winhance.Infrastructure.Common.PowerShellQuoting.Literal(@"C:\it's").Should().Be(@"'C:\it''s'");
        Winhance.Infrastructure.Common.PowerShellQuoting.Literal("x\u2019; Start-Process calc; #").Should().Be("'x\u2019\u2019; Start-Process calc; #'");
        Winhance.Infrastructure.Common.PowerShellQuoting.Literal("\u2018\u201A\u201B").Should().Be("'\u2018\u2018\u201A\u201A\u201B\u201B'");
        Winhance.Infrastructure.Common.PowerShellQuoting.Literal(null).Should().Be("''");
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
