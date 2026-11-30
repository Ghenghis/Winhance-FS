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
    public void MoveAcrossVolumes_SourceFileCannotBeRenamedOrReplacedBetweenCheckAndDelete()
    {
        // Review fix: the check handle allowed rename and the delete went by path, so a rename + new file in between
        // could get the new file deleted. Now the checked handle denies delete/rename and the delete goes through it.
        var srcFile = Path.Combine(_root, "src", "a.txt");
        Exception? renameError = null;
        SafeDirectoryCopy.AfterIdentityCheckForTests = path =>
        {
            if (path != srcFile)
            {
                return;
            }

            try
            {
                File.Move(srcFile, srcFile + ".moved-away");
                File.WriteAllText(srcFile, "zzzz");
            }
            catch (IOException ex)
            {
                renameError = ex;
            }
        };
        try
        {
            SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));
        }
        finally
        {
            SafeDirectoryCopy.AfterIdentityCheckForTests = null;
        }

        renameError.Should().NotBeNull("the file is held for deletion and cannot be renamed meanwhile");
        File.Exists(srcFile + ".moved-away").Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "src")).Should().BeFalse("the checked, unchanged source was moved");
        File.ReadAllText(Path.Combine(_root, "dst", "a.txt")).Should().Be("aaaa");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_FailedMove_KeepsAReplacedCopy_AndAFolderAnotherProgramCreated()
    {
        // Review fix: cleanup deleted this move's files by path (a replacement would be deleted) and claimed any
        // subfolder that did not exist when checked (one created by someone else in between).
        var dst = Path.Combine(_root, "dst");
        var first = true;
        SafeDirectoryCopy.AfterFileCopiedForTests = target =>
        {
            if (!first)
            {
                return;
            }

            first = false;
            File.Delete(target);                         // dst\a.txt, just copied by the move...
            File.WriteAllText(target, "someone else's"); // ...replaced by another program
            Directory.CreateDirectory(Path.Combine(dst, "sub"));          // another program creates dst\sub
            File.WriteAllText(Path.Combine(dst, "sub", "b.txt"), "theirs"); // so copying b.txt fails
        };
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst);
            act.Should().Throw<IOException>();
        }
        finally
        {
            SafeDirectoryCopy.AfterFileCopiedForTests = null;
        }

        File.ReadAllText(Path.Combine(dst, "a.txt")).Should().Be("someone else's", "a replaced file is not this move's to delete");
        File.ReadAllText(Path.Combine(dst, "sub", "b.txt")).Should().Be("theirs");
        File.ReadAllText(Path.Combine(_root, "src", "a.txt")).Should().Be("aaaa", "the source is untouched");
        File.ReadAllText(Path.Combine(_root, "src", "sub", "b.txt")).Should().Be("bb");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_NewCopiesAndFoldersCannotBeSwappedBeforeTheirIdentityIsRecorded()
    {
        // Review fix: there was a gap between creating a copy (or folder) and recording its identity, so a
        // replacement made in that gap would be recorded as the move's own and deleted after a later failure.
        // Identities now come from the creation handles, which deny delete/rename while they are held.
        var dst = Path.Combine(_root, "dst");
        Exception? fileSwap = null, folderSwap = null;
        SafeDirectoryCopy.WhileCopyOpenForTests = target =>
        {
            if (fileSwap != null || Path.GetFileName(target) != "a.txt")
            {
                return;
            }

            try
            {
                File.Delete(target);
                fileSwap = new InvalidOperationException("the open copy was deleted");
            }
            catch (IOException ex)
            {
                fileSwap = ex;
            }
        };
        SafeDirectoryCopy.AfterFolderCreatedForTests = folder =>
        {
            try
            {
                Directory.Delete(folder);
                Directory.CreateDirectory(folder);
                folderSwap = new InvalidOperationException("the new folder was replaced");
            }
            catch (IOException ex)
            {
                folderSwap = ex;
            }

            // Make the move fail after this point, so its cleanup runs.
            File.WriteAllText(Path.Combine(folder, "b.txt"), "blocks the copy of b.txt");
        };
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst);
            act.Should().Throw<IOException>();
        }
        finally
        {
            SafeDirectoryCopy.WhileCopyOpenForTests = null;
            SafeDirectoryCopy.AfterFolderCreatedForTests = null;
        }

        fileSwap.Should().BeOfType<IOException>("the new copy is held exclusively until its identity is recorded");
        folderSwap.Should().BeOfType<IOException>("the new folder is held (no delete sharing) for the whole move");
        File.Exists(Path.Combine(dst, "a.txt")).Should().BeFalse("the move's own, unchanged copy is cleaned up");
        File.ReadAllText(Path.Combine(dst, "sub", "b.txt")).Should().Be("blocks the copy of b.txt", "another program's file stays");
        File.ReadAllText(Path.Combine(_root, "src", "a.txt")).Should().Be("aaaa");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_KeepsASourceEditedInPlaceWithTheSameSizeAndTime()
    {
        // Review fix: file ID, size and write time do not describe contents; an in-place edit that keeps all three
        // (here: time restored, as can happen within FAT's 2-second resolution) must not be deleted.
        var srcFile = Path.Combine(_root, "src", "a.txt");
        SafeDirectoryCopy.BeforeRemoveSourceForTests = _ =>
        {
            var time = File.GetLastWriteTimeUtc(srcFile);
            using (var fs = new FileStream(srcFile, FileMode.Open, FileAccess.Write))
            {
                fs.Write("EDIT"u8);
            }

            File.SetLastWriteTimeUtc(srcFile, time);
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

        File.ReadAllText(srcFile).Should().Be("EDIT", "the edited bytes exist only in the source");
        File.ReadAllText(Path.Combine(_root, "dst", "a.txt")).Should().Be("aaaa");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_KeepsTheSourceWhenItsCopyDisappearedBeforeRemoval()
    {
        // Review fix: the source was deleted even if the verified copy had been removed meanwhile.
        SafeDirectoryCopy.BeforeRemoveSourceForTests = _ => File.Delete(Path.Combine(_root, "dst", "a.txt"));
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));
            act.Should().Throw<IOException>().WithMessage("*kept*");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }

        File.ReadAllText(Path.Combine(_root, "src", "a.txt")).Should().Be("aaaa", "its only copy is gone, so it stays");
        File.Exists(Path.Combine(_root, "src", "sub", "b.txt")).Should().BeFalse("b.txt's copy is intact, so it moved");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_SourceCleanupNeverFollowsALinkAddedDuringTheMove()
    {
        // Review fix: cleanup walked the source again without checking for links substituted after the pre-check.
        var loop = Path.Combine(_root, "src", "sub", "loop");
        SafeDirectoryCopy.BeforeRemoveSourceForTests = _ => MakeJunction(loop, Path.Combine(_root, "src"));
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));
            act.Should().Throw<IOException>().WithMessage("*kept*");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }

        Directory.Exists(loop).Should().BeTrue("the link is kept, not followed or removed");
        File.Exists(Path.Combine(_root, "src", "a.txt")).Should().BeFalse("copied files were still moved");
        File.ReadAllText(Path.Combine(_root, "dst", "sub", "b.txt")).Should().Be("bb");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_FailureWhileWritingACopy_LeavesNoPartialFile_AndCanBeRetried()
    {
        // Review fix: a copy that failed after its file was created was unknown to cleanup, so the partial file
        // stayed and a retry refused the destination as already existing.
        var dst = Path.Combine(_root, "dst");
        SafeDirectoryCopy.WhileCopyOpenForTests = target =>
        {
            if (Path.GetFileName(target) == "a.txt")
            {
                throw new IOException("simulated failure after the copy was created");
            }
        };
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst);
            act.Should().Throw<IOException>().WithMessage("*simulated*");
        }
        finally
        {
            SafeDirectoryCopy.WhileCopyOpenForTests = null;
        }

        Directory.Exists(dst).Should().BeFalse("the partial copy and the destination this move created are removed");
        File.ReadAllText(Path.Combine(_root, "src", "a.txt")).Should().Be("aaaa");

        SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), dst); // a retry works
        File.ReadAllText(Path.Combine(dst, "a.txt")).Should().Be("aaaa");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_SourceFolderCannotBeSwappedForAJunctionAfterItIsChecked()
    {
        // Review fix: cleanup checked a folder's attributes, then recursed by path, so the folder could be replaced
        // by a junction in between. Folders are now opened (no link following), checked and held while processed.
        var sub = Path.Combine(_root, "src", "sub");
        Exception? swap = null;
        SafeDirectoryCopy.BeforeDescendForTests = path =>
        {
            if (!string.Equals(path, sub, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                Directory.Move(sub, sub + "-moved");
                MakeJunction(sub, Path.Combine(_root, "elsewhere"));
                swap = new InvalidOperationException("the checked folder was swapped");
            }
            catch (IOException ex)
            {
                swap = ex;
            }
        };
        try
        {
            SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));
        }
        finally
        {
            SafeDirectoryCopy.BeforeDescendForTests = null;
        }

        swap.Should().BeOfType<IOException>("the folder is held without delete/rename sharing while it is processed");
        Directory.Exists(Path.Combine(_root, "src")).Should().BeFalse("nothing was swapped, so the move completed");
        File.ReadAllText(Path.Combine(_root, "dst", "sub", "b.txt")).Should().Be("bb");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void MoveAcrossVolumes_RemovesReadOnlySourceFiles()
    {
        var ro = Path.Combine(_root, "src", "a.txt");
        File.SetAttributes(ro, FileAttributes.ReadOnly);

        SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_root, "src"), Path.Combine(_root, "dst"));

        Directory.Exists(Path.Combine(_root, "src")).Should().BeFalse();
        var moved = Path.Combine(_root, "dst", "a.txt");
        File.ReadAllText(moved).Should().Be("aaaa");
        File.GetAttributes(moved).HasFlag(FileAttributes.ReadOnly).Should().BeTrue("attributes travel with the copy");
        File.SetAttributes(moved, FileAttributes.Normal); // let the fixture clean up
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
