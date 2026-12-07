using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// 1.8.0: the File Browser's transfer engine (conflicts, pause, cancel, progress), its single undo history and the
/// saved tabs. A fake Recycle Bin (a folder) stands in for the real one.
/// </summary>
[Collection("SafeDirectoryCopyHooks")]
public sealed class TransferAndUndoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-transfer-" + Guid.NewGuid().ToString("N"));
    private readonly string _src;
    private readonly string _dst;
    private readonly FakeRecycleBin _bin;

    public TransferAndUndoTests()
    {
        _src = Path.Combine(_root, "src");
        _dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(_src);
        Directory.CreateDirectory(_dst);
        _bin = new FakeRecycleBin(Path.Combine(_root, "bin"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Task<ConflictChoice> Never(TransferConflict c) => throw new InvalidOperationException($"unexpected conflict for {c.DestinationPath}");

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// A source-cleanup hook that only acts on this test's folders: the hooks are static, and a transfer left
    /// running by an earlier test (a view model's queue) must not trigger it.
    /// </summary>
    private Action<string> OnlyMine(Action<string> hook) => path =>
    {
        if (path.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
        {
            hook(path);
        }
    };

    private FileTransferService Engine() => new() { Recycle = _bin.Send };

    private FileUndoService Undo() => new(_bin.Service) { Recycle = _bin.Send };

    [Fact]
    public async Task Copy_CopiesFilesAndFolders_ReportsProgress_AndUndoRemovesOnlyTheCopies()
    {
        var a = Write("src/a.txt", "alpha");
        Write("src/folder/inner.txt", "inner");
        Write("src/folder/deeper/x.bin", new string('x', 5000));
        var reports = new List<TransferProgress>();

        var result = await Engine().TransferAsync(
            new TransferRequest(TransferKind.Copy, new[] { a, Path.Combine(_src, "folder") }, _dst),
            Never,
            new SyncProgress<TransferProgress>(reports.Add));

        result.Done.Should().Be(2);
        File.ReadAllText(Path.Combine(_dst, "a.txt")).Should().Be("alpha");
        File.Exists(Path.Combine(_dst, "folder", "deeper", "x.bin")).Should().BeTrue();
        File.Exists(a).Should().BeTrue("a copy keeps the original");
        reports.Should().NotBeEmpty();
        reports[^1].ItemsDone.Should().Be(2);
        reports[^1].BytesDone.Should().Be(5 + 5 + 5000);
        reports[^1].Percent.Should().Be(100);
        result.Undo.Should().NotBeNull();
        result.Undo!.Description.Should().Be($"Copy 2 items to {_dst}");

        var undo = Undo();
        undo.Record(result.Undo);
        undo.NextDescription.Should().Be(result.Undo.Description);
        var undone = await undo.UndoAsync();

        undone!.Problems.Should().BeEmpty();
        Directory.EnumerateFileSystemEntries(_dst).Should().BeEmpty("Undo sends the copies to the Recycle Bin");
        File.Exists(a).Should().BeTrue();
        Directory.Exists(Path.Combine(_src, "folder")).Should().BeTrue();
        _bin.Items.Should().HaveCount(2);
        undo.CanUndo.Should().BeFalse();
    }

    [Fact]
    public async Task Undo_KeepsACopyThatWasChangedAfterwards()
    {
        var a = Write("src/a.txt", "alpha");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never);
        File.WriteAllText(Path.Combine(_dst, "a.txt"), "edited since, longer");

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        undone!.Undone.Should().Be(0);
        undone.Problems.Should().ContainSingle().Which.Should().Contain("was changed after it was copied");
        File.ReadAllText(Path.Combine(_dst, "a.txt")).Should().Be("edited since, longer");
    }

    [Fact]
    public async Task Conflicts_Skip_KeepBoth_And_Replace_NeverOverwriteInPlace()
    {
        var a = Write("src/a.txt", "new a");
        var b = Write("src/b.txt", "new b");
        var c = Write("src/c.txt", "new c");
        Write("dst/a.txt", "old a");
        Write("dst/b.txt", "old b");
        Write("dst/c.txt", "old c");
        var asked = new List<string>();
        Task<ConflictChoice> Choose(TransferConflict conflict)
        {
            asked.Add(Path.GetFileName(conflict.DestinationPath));
            conflict.CanReplace.Should().BeTrue();
            conflict.DestinationSize.Should().Be(5);
            return Task.FromResult(Path.GetFileName(conflict.SourcePath) switch
            {
                "a.txt" => ConflictChoice.Skip,
                "b.txt" => ConflictChoice.KeepBoth,
                _ => ConflictChoice.Replace,
            });
        }

        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a, b, c }, _dst), Choose);

        asked.Should().Equal("a.txt", "b.txt", "c.txt");
        result.Skipped.Should().Be(1);
        result.Done.Should().Be(2);
        File.ReadAllText(Path.Combine(_dst, "a.txt")).Should().Be("old a");
        File.ReadAllText(Path.Combine(_dst, "b.txt")).Should().Be("old b");
        File.ReadAllText(Path.Combine(_dst, "b (1).txt")).Should().Be("new b");
        File.ReadAllText(Path.Combine(_dst, "c.txt")).Should().Be("new c");
        _bin.Items.Should().ContainSingle(i => i.OriginalPath == Path.Combine(_dst, "c.txt"), "the replaced file goes to the Recycle Bin");

        // Undo: the new c goes to the Recycle Bin and the old c comes back (not the copy just recycled).
        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();
        undone!.Problems.Should().BeEmpty();
        File.ReadAllText(Path.Combine(_dst, "c.txt")).Should().Be("old c");
        File.Exists(Path.Combine(_dst, "b (1).txt")).Should().BeFalse();
        File.ReadAllText(Path.Combine(_dst, "b.txt")).Should().Be("old b");
    }

    [Fact]
    public async Task CopyIntoItsOwnFolder_KeepsBothWithoutAsking()
    {
        var a = Write("src/a.txt", "alpha");
        var folder = Path.Combine(_src, "f");
        Directory.CreateDirectory(folder);

        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a, folder }, _src), Never);

        result.Done.Should().Be(2);
        File.Exists(Path.Combine(_src, "a (1).txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(_src, "f (1)")).Should().BeTrue();
    }

    [Fact]
    public async Task Move_WithinADrive_AndUndoMovesBack()
    {
        var a = Write("src/a.txt", "alpha");
        Write("src/folder/inner.txt", "inner");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { a, Path.Combine(_src, "folder") }, _dst), Never);

        result.Done.Should().Be(2);
        File.Exists(a).Should().BeFalse();
        File.ReadAllText(Path.Combine(_dst, "folder", "inner.txt")).Should().Be("inner");

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();
        undone!.Undone.Should().Be(2);
        File.ReadAllText(a).Should().Be("alpha");
        File.Exists(Path.Combine(_src, "folder", "inner.txt")).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(_dst).Should().BeEmpty();
    }

    [Fact]
    public async Task UndoMove_KeepsTheItemWhenItsOldPlaceIsTakenAgain()
    {
        var a = Write("src/a.txt", "alpha");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { a }, _dst), Never);
        Write("src/a.txt", "someone else's");

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        undone!.Problems.Should().ContainSingle().Which.Should().Contain("again");
        File.ReadAllText(a).Should().Be("someone else's");
        File.ReadAllText(Path.Combine(_dst, "a.txt")).Should().Be("alpha");
    }

    [Fact]
    public async Task Refuses_AFolderIntoItself_AndSkips_AMoveIntoTheSameFolder()
    {
        Write("src/folder/inner.txt", "inner");
        var folder = Path.Combine(_src, "folder");
        var inner = Path.Combine(folder, "sub");
        Directory.CreateDirectory(inner);

        var into = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { folder }, inner), Never);
        into.Failed.Should().Be(1);
        into.Items[0].Error.Should().Contain("into itself");

        var same = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { folder }, _src), Never);
        same.Skipped.Should().Be(1);
        same.Undo.Should().BeNull();
        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public async Task CancelFromTheConflictPrompt_StopsAndSkipsTheRest()
    {
        var a = Write("src/a.txt", "a");
        var b = Write("src/b.txt", "b");
        var c = Write("src/c.txt", "c");
        Write("dst/b.txt", "old");

        var result = await Engine().TransferAsync(
            new TransferRequest(TransferKind.Copy, new[] { a, b, c }, _dst),
            _ => Task.FromResult(ConflictChoice.Cancel));

        result.Cancelled.Should().BeTrue();
        result.Done.Should().Be(1);
        result.Skipped.Should().Be(2);
        File.Exists(Path.Combine(_dst, "c.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task Pause_HoldsTheTransfer_UntilResumed()
    {
        var a = Write("src/a.txt", "a");
        var gate = new PauseGate();
        gate.Pause();

        var task = Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never, pause: gate);
        await Task.Delay(400);
        task.IsCompleted.Should().BeFalse();
        File.Exists(Path.Combine(_dst, "a.txt")).Should().BeFalse();

        gate.Resume();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
        result.Done.Should().Be(1);
    }

    [Fact]
    public async Task Cancel_WhilePaused_LeavesNothingHalfCopied()
    {
        var a = Write("src/a.txt", "a");
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        var task = Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never, pause: gate, cancellationToken: cts.Token);
        await Task.Delay(200);
        cts.Cancel();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(10));

        result.Cancelled.Should().BeTrue();
        Directory.EnumerateFileSystemEntries(_dst).Should().BeEmpty();
    }

    [Fact]
    public async Task Recycle_AndUndo_RestoresTheItems()
    {
        var a = Write("src/a.txt", "alpha");
        Write("src/folder/inner.txt", "inner");

        var recycled = await Engine().RecycleAsync(new[] { a, Path.Combine(_src, "folder") });

        recycled.Recycled.Should().HaveCount(2);
        recycled.Undo!.Description.Should().Be("Delete 2 items");
        File.Exists(a).Should().BeFalse();

        var undo = Undo();
        undo.Record(recycled.Undo);
        var undone = await undo.UndoAsync();
        undone!.Problems.Should().BeEmpty();
        File.ReadAllText(a).Should().Be("alpha");
        File.Exists(Path.Combine(_src, "folder", "inner.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task UndoNewFolder_OnlyRemovesItWhileEmpty()
    {
        var folder = Path.Combine(_dst, "New Folder");
        Directory.CreateDirectory(folder);
        var undo = Undo();
        undo.Record(new UndoEntry("New folder", new[] { new UndoStep(UndoStepKind.RemoveCreated, folder, OnlyIfEmpty: true) }));
        Write("dst/New Folder/kept.txt", "user data");

        var undone = await undo.UndoAsync();

        undone!.Problems.Should().ContainSingle().Which.Should().Contain("no longer empty");
        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public async Task UndoHistory_IsNewestFirst_AndBounded()
    {
        var undo = Undo();
        var changes = 0;
        undo.Changed += (_, _) => changes++;
        undo.Record(new UndoEntry("empty", Array.Empty<UndoStep>()));
        undo.CanUndo.Should().BeFalse("entries without steps are ignored");

        for (var i = 0; i < FileUndoService.MaxEntries + 5; i++)
        {
            undo.Record(new UndoEntry($"op {i}", new[] { new UndoStep(UndoStepKind.RemoveCreated, Path.Combine(_dst, $"missing{i}")) }));
        }

        changes.Should().Be(FileUndoService.MaxEntries + 5);
        undo.NextDescription.Should().Be($"op {FileUndoService.MaxEntries + 4}");
        (await undo.UndoAsync())!.Description.Should().Be($"op {FileUndoService.MaxEntries + 4}");
        undo.NextDescription.Should().Be($"op {FileUndoService.MaxEntries + 3}");
        var count = 1;
        while (await undo.UndoAsync() != null)
        {
            count++;
        }

        count.Should().Be(FileUndoService.MaxEntries);
    }

    [Fact]
    public async Task BrowserSession_RoundTrips_AndSurvivesACorruptFile()
    {
        var file = Path.Combine(_root, "session", "browser-session.json");
        var store = new BrowserSessionStore(file);
        (await store.LoadAsync()).Should().BeNull();

        var tabs = Enumerable.Range(0, BrowserSessionStore.MaxTabsPerPane + 3).Select(i => $@"C:\t{i}").ToList();
        await store.SaveAsync(new BrowserSession(new PaneSession(new[] { @"C:\a", @"D:\b" }, 1), new PaneSession(tabs, 99), LeftActive: false));
        var loaded = await store.LoadAsync();

        loaded!.Left.Tabs.Should().Equal(@"C:\a", @"D:\b");
        loaded.Left.Selected.Should().Be(1);
        loaded.Right.Tabs.Should().HaveCount(BrowserSessionStore.MaxTabsPerPane);
        loaded.Right.Selected.Should().Be(BrowserSessionStore.MaxTabsPerPane - 1);
        loaded.LeftActive.Should().BeFalse();
        File.Exists(file + ".tmp").Should().BeFalse();

        File.WriteAllText(file, "{ not json");
        (await store.LoadAsync()).Should().BeNull();
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to the thread pool and race the assertions).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>A Recycle Bin in a folder: Send moves items in, the forensics mock lists and restores them.</summary>
    // ---------------------------------------------------------------- 1.8.0 review: transfer and undo safety

    [Fact]
    public async Task Copy_Refuses_A_Destination_That_Is_A_Junction_Into_The_Source_Folder()
    {
        Write("src/folder/a.txt", "a");
        var inside = Path.Combine(_src, "folder", "inside");
        var link = Path.Combine(_dst, "link");
        MakeJunction(link, inside);

        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, link), Never);

        result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Failed);
        Directory.EnumerateFileSystemEntries(inside).Should().BeEmpty("nothing is copied into the tree being read");
    }

    [Fact]
    public async Task Cancelling_During_The_Size_Scan_Finishes_The_Job_As_Cancelled()
    {
        Write("src/folder/a.txt", "a");
        Write("src/folder/sub/b.txt", "b");
        Write("src/folder/sub/deeper/c.txt", "c");
        using var cts = new CancellationTokenSource();
        var measured = new List<string>();
        FileTransferService.WhileMeasuringForTests = dir =>
        {
            measured.Add(dir);
            cts.Cancel(); // the user cancels while the first folder is being measured
        };
        try
        {
            var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never, cancellationToken: cts.Token);

            measured.Should().ContainSingle("the scan stopped inside the folder tree");
            result.Cancelled.Should().BeTrue();
            result.Items.Should().OnlyContain(i => i.Outcome == TransferOutcome.Skipped);
            Directory.EnumerateFileSystemEntries(_dst).Should().BeEmpty();
        }
        finally
        {
            FileTransferService.WhileMeasuringForTests = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undoing_A_Partial_Folder_Move_Moves_Back_What_Moved_And_Keeps_A_Copy_That_Changed_Or_Went(bool deleteCopy)
    {
        var a = Write("src/folder/a.txt", "alpha");
        var b = Write("src/folder/b.txt", "bravo");
        var copyOfB = Path.Combine(_dst, "folder", "b.txt");
        FileTransferService.FolderMovesAcrossDrivesForTests = true;
        SafeDirectoryCopy.BeforeRemoveSourceForTests = OnlyMine(_ =>
        {
            // Another program touches the copy of b before the originals are removed, so b's original is kept. It does
            // so a moment later: Windows updates file times once per clock tick (about 15 ms), and a same-size rewrite
            // in the tick the copy was made in leaves the times as they were (seen on a fast CI runner), so the copy
            // still looks like the move's own. A real program never edits a copy within 15 ms of its creation.
            Thread.Sleep(50);
            if (deleteCopy)
            {
                File.Delete(copyOfB);
            }
            else
            {
                File.WriteAllText(copyOfB, "BRAVO"); // same size
            }
        });
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            FileTransferService.FolderMovesAcrossDrivesForTests = false;
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }

        result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Failed);
        File.Exists(a).Should().BeFalse("a was moved");
        File.ReadAllText(b).Should().Be("bravo", "b's original was kept");

        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();

        File.ReadAllText(a).Should().Be("alpha", "the moved file goes back");
        File.ReadAllText(b).Should().Be("bravo");
        if (deleteCopy)
        {
            Directory.Exists(Path.Combine(_dst, "folder")).Should().BeFalse("the folder the move created is empty again and removed");
            _bin.Items.Should().OnlyContain(i => i.IsFolder);
        }
        else
        {
            File.ReadAllText(copyOfB).Should().Be("BRAVO", "a copy changed by another program is not this move's to remove");
            _bin.Items.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Replace_Asks_Again_When_The_Existing_File_Changed_While_The_Prompt_Was_Open()
    {
        var a = Write("src/a.txt", "new");
        var existing = Write("dst/a.txt", "old");
        var asked = new List<TransferConflict>();
        Task<ConflictChoice> Resolve(TransferConflict c)
        {
            asked.Add(c);
            if (asked.Count == 1)
            {
                File.WriteAllText(existing, "written by another program meanwhile");
                return Task.FromResult(ConflictChoice.Replace);
            }

            return Task.FromResult(ConflictChoice.Skip);
        }

        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Resolve);

        asked.Should().HaveCount(2, "the Replace was for a file that is no longer there");
        asked[1].DestinationSize.Should().Be(new FileInfo(existing).Length);
        result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Skipped);
        File.ReadAllText(existing).Should().Be("written by another program meanwhile");
        _bin.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Undoing_A_Folder_Copy_Keeps_What_Was_Added_Or_Edited_Since()
    {
        Write("src/folder/a.txt", "alpha");
        Write("src/folder/sub/b.txt", "bravo");
        Write("src/folder/c.txt", "charl");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        var copy = Path.Combine(_dst, "folder");
        File.WriteAllText(Path.Combine(copy, "added.txt"), "mine");
        File.WriteAllText(Path.Combine(copy, "c.txt"), "CHARL"); // same size

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        File.ReadAllText(Path.Combine(copy, "added.txt")).Should().Be("mine");
        File.ReadAllText(Path.Combine(copy, "c.txt")).Should().Be("CHARL");
        File.Exists(Path.Combine(copy, "a.txt")).Should().BeFalse("an unchanged copied file is removed");
        Directory.Exists(Path.Combine(copy, "sub")).Should().BeFalse("a copied folder left empty is removed");
        undone!.Problems.Should().ContainSingle();
    }

    [Fact]
    public async Task Undoing_An_Untouched_Folder_Copy_Recycles_It_As_One_Item()
    {
        Write("src/folder/a.txt", "alpha");
        Write("src/folder/sub/b.txt", "bravo");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never);

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        undone!.Problems.Should().BeEmpty();
        Directory.Exists(Path.Combine(_dst, "folder")).Should().BeFalse();
        _bin.Items.Should().ContainSingle().Which.IsFolder.Should().BeTrue();
    }

    [Fact]
    public async Task Undoing_A_File_Copy_Keeps_A_Same_Size_Edit_Even_With_Its_Time_Put_Back()
    {
        var a = Write("src/a.txt", "12345");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never);
        var copy = Path.Combine(_dst, "a.txt");
        var written = File.GetLastWriteTimeUtc(copy);
        File.WriteAllText(copy, "54321");
        File.SetLastWriteTimeUtc(copy, written);

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        File.ReadAllText(copy).Should().Be("54321");
        undone!.Problems.Should().ContainSingle();
    }

    [Fact]
    public async Task Undoing_A_Delete_Restores_The_Exact_Version_It_Recycled()
    {
        var a = Write("src/a.txt", "one");
        await Engine().RecycleAsync(new[] { a });
        Write("src/a.txt", "two"); // same size, recycled right after
        var second = await Engine().RecycleAsync(new[] { a });

        var undo = Undo();
        undo.Record(second.Undo!);
        var undone = await undo.UndoAsync();

        undone!.Problems.Should().BeEmpty();
        File.ReadAllText(a).Should().Be("two");
        _bin.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Undoing_A_Delete_Whose_Record_Is_Unknown_Does_Not_Guess_Between_Versions()
    {
        _bin.Identify = false;
        var a = Write("src/a.txt", "one");
        await Engine().RecycleAsync(new[] { a });
        Write("src/a.txt", "two");
        var second = await Engine().RecycleAsync(new[] { a });

        var undo = Undo();
        undo.Record(second.Undo!);
        var undone = await undo.UndoAsync();

        File.Exists(a).Should().BeFalse();
        undone!.Problems.Should().ContainSingle().Which.Should().Contain("cannot tell which");
    }

    [Fact]
    public void A_Folder_Move_Carries_Named_Streams()
    {
        var a = Write("src/folder/a.txt", "alpha");
        File.WriteAllText(a + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");

        SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));

        File.ReadAllText(Path.Combine(_dst, "folder", "a.txt:Zone.Identifier")).Should().Contain("ZoneId=3");
        Directory.Exists(Path.Combine(_src, "folder")).Should().BeFalse();
    }

    [Fact]
    public void A_Partial_Folder_Move_Says_What_Was_Moved_And_What_Was_Only_Copied()
    {
        Write("src/folder/a.txt", "alpha");
        var b = Write("src/folder/b.txt", "bravo");
        SafeDirectoryCopy.BeforeRemoveSourceForTests = OnlyMine(_ => File.AppendAllText(b, "!"));
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));

            var partial = act.Should().Throw<PartialMoveException>().Which;
            partial.Moved.Should().ContainSingle().Which.Source.Should().EndWith("a.txt");
            partial.CopiedOnly.Should().ContainSingle().Which.Target.Should().EndWith("b.txt");
            partial.CreatedFolders.Should().ContainSingle();
            File.Exists(b).Should().BeTrue("the changed original is kept");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }
    }

    [Fact]
    public void Folder_Copies_And_Moves_Stop_Inside_A_Large_File_And_Leave_No_Partial_Copy()
    {
        var folder = Path.Combine(_src, "folder");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "big.bin"), new byte[8 << 20]);

        foreach (var move in new[] { false, true })
        {
            using var cts = new CancellationTokenSource();
            long seen = 0;
            void Cancel(long bytes)
            {
                seen += bytes;
                cts.Cancel();
            }

            var target = Path.Combine(_dst, move ? "moved" : "copied");
            Action act = move
                ? () => SafeDirectoryCopy.MoveAcrossVolumes(folder, target, cts.Token, Cancel)
                : () => SafeDirectoryCopy.Copy(folder, target, cts.Token, Cancel);

            act.Should().Throw<OperationCanceledException>();
            seen.Should().BeLessThan(8 << 20, "it stopped inside the file");
            File.Exists(Path.Combine(target, "big.bin")).Should().BeFalse("the partial copy is removed");
            File.Exists(Path.Combine(folder, "big.bin")).Should().BeTrue();
        }
    }

    // ---------------------------------------------------------------- 1.8.0 review, round 3

    [Fact]
    public async Task A_Folder_Is_Not_Copied_Where_Windows_Cannot_Resolve_The_Destination()
    {
        Write("src/folder/a.txt", "a");
        SafeDirectoryCopy.RealPathForTests = path => string.Equals(path.TrimEnd('\\'), _dst, StringComparison.OrdinalIgnoreCase) ? null : path;
        try
        {
            var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never);

            result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Failed);
            Directory.EnumerateFileSystemEntries(_dst).Should().BeEmpty();
        }
        finally
        {
            SafeDirectoryCopy.RealPathForTests = null;
        }
    }

    [Fact]
    public async Task A_File_Replaced_Right_After_It_Was_Copied_Is_Never_Removed_By_Undo()
    {
        var single = Write("src/single.txt", "mine");
        Write("src/folder/a.txt", "mine");
        Write("src/folder/b.txt", "bravo");
        SafeDirectoryCopy.AfterCopyFileForTests = path =>
        {
            if (path.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith("single.txt", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                File.WriteAllText(path, "theirs"); // another program puts its own file there
            }
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { single, Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            SafeDirectoryCopy.AfterCopyFileForTests = null;
        }

        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();

        File.ReadAllText(Path.Combine(_dst, "single.txt")).Should().Be("theirs");
        File.ReadAllText(Path.Combine(_dst, "folder", "a.txt")).Should().Be("theirs");
        File.Exists(Path.Combine(_dst, "folder", "b.txt")).Should().BeFalse("the copy's own file is still removed");
    }

    [Fact]
    public async Task Without_A_Change_Time_Large_Copies_Are_Compared_By_Content()
    {
        var big = Path.Combine(_src, "big.bin");
        File.WriteAllBytes(big, new byte[65 << 20]);
        SafeDirectoryCopy.NoChangeTimeForTests = true;
        try
        {
            var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { big }, _dst), Never);
            var copy = Path.Combine(_dst, "big.bin");
            var written = File.GetLastWriteTimeUtc(copy);
            using (var stream = new FileStream(copy, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 40 << 20;
                stream.WriteByte(1); // same size
            }

            File.SetLastWriteTimeUtc(copy, written);

            var undo = Undo();
            undo.Record(result.Undo!);
            var undone = await undo.UndoAsync();

            File.Exists(copy).Should().BeTrue("the edit is seen in the content");
            undone!.Problems.Should().ContainSingle();
        }
        finally
        {
            SafeDirectoryCopy.NoChangeTimeForTests = false;
        }
    }

    [Fact]
    public async Task A_Created_File_Without_A_Fingerprint_Is_Kept()
    {
        var file = Write("dst/made.txt", "made");
        var info = new FileInfo(file);
        var undo = Undo();
        undo.Record(new UndoEntry("Copy", new[] { new UndoStep(UndoStepKind.RemoveCreated, file, Size: info.Length, LastWriteUtc: info.LastWriteTimeUtc) }));

        var undone = await undo.UndoAsync();

        File.Exists(file).Should().BeTrue("there is no evidence it is still the file created");
        undone!.Problems.Should().ContainSingle();
    }

    [Fact]
    public void A_Failure_To_List_Named_Streams_Never_Loses_Them()
    {
        var a = Write("src/folder/a.txt", "alpha");
        File.WriteAllText(a + ":Zone.Identifier", "ZoneId=3");
        var folder = Path.Combine(_src, "folder");
        var target = Path.Combine(_dst, "folder");

        // The listing fails after its first entry (the main data), before the named stream: an error, not "no more".
        int? FailAfterFirst(string path, int listed) => path.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase) && listed == 1 ? 5 : null;

        // While copying: the move fails and nothing is removed.
        SafeDirectoryCopy.StreamListResultForTests = FailAfterFirst;
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(folder, target);
            act.Should().Throw<IOException>().Which.Should().NotBeOfType<PartialMoveException>();
            File.ReadAllText(a + ":Zone.Identifier").Should().Be("ZoneId=3");
            Directory.Exists(target).Should().BeFalse();
        }
        finally
        {
            SafeDirectoryCopy.StreamListResultForTests = null;
        }

        // Before the original is removed: it is kept.
        SafeDirectoryCopy.BeforeRemoveSourceForTests = OnlyMine(_ => SafeDirectoryCopy.StreamListResultForTests = FailAfterFirst);
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(folder, target);
            act.Should().Throw<PartialMoveException>().Which.Moved.Should().BeEmpty();
            File.ReadAllText(a + ":Zone.Identifier").Should().Be("ZoneId=3");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
            SafeDirectoryCopy.StreamListResultForTests = null;
        }

        Directory.Delete(target, recursive: true);
    }

    [Fact]
    public void Named_Stream_Listing_That_Ends_Normally_Moves_Every_Stream()
    {
        var a = Write("src/folder/a.txt", "alpha");
        File.WriteAllText(a + ":Zone.Identifier", "ZoneId=3");

        // ERROR_HANDLE_EOF after both entries is the normal end of the list.
        SafeDirectoryCopy.StreamListResultForTests = (_, listed) => listed == 2 ? 38 : null;
        try
        {
            SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));
        }
        finally
        {
            SafeDirectoryCopy.StreamListResultForTests = null;
        }

        File.ReadAllText(Path.Combine(_dst, "folder", "a.txt:Zone.Identifier")).Should().Be("ZoneId=3");
        File.Exists(a).Should().BeFalse();
    }

    [Fact]
    public async Task A_File_Swapped_For_A_Folder_Is_Described_As_The_File_And_Replace_Is_Bound_To_It()
    {
        var a = Write("src/a.txt", "new");
        var existing = Write("dst/a.txt", "original A");
        var aside = Path.Combine(_root, "aside.txt");
        FileTransferService.AfterConflictIdentityForTests = path =>
        {
            File.Move(path, aside);
            Directory.CreateDirectory(path); // a folder B now has the name
        };
        TransferConflict? shown = null;
        Task<ConflictChoice> Resolve(TransferConflict c)
        {
            shown ??= c;
            FileTransferService.AfterConflictIdentityForTests = null;
            if (File.Exists(aside))
            {
                Directory.Delete(existing);
                File.Move(aside, existing); // and A is back
            }

            return Task.FromResult(ConflictChoice.Replace);
        }

        try
        {
            await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Resolve);
        }
        finally
        {
            FileTransferService.AfterConflictIdentityForTests = null;
        }

        shown!.IsDirectory.Should().BeFalse("the prompt describes A, from the same read as the identity");
        _bin.Items.Should().ContainSingle().Which.Size.Should().Be("original A".Length);
    }

    [Fact]
    public async Task Replace_For_A_Folder_Conflict_Leaves_The_Folder_Alone()
    {
        var a = Write("src/a.txt", "new");
        var folder = Path.Combine(_dst, "a.txt");
        Directory.CreateDirectory(folder);
        Write("dst/a.txt/inside.txt", "keep");

        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), _ => Task.FromResult(ConflictChoice.Replace));

        result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Skipped);
        File.ReadAllText(Path.Combine(folder, "inside.txt")).Should().Be("keep");
        _bin.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_Never_Recycles_A_File_Swapped_In_After_The_Check()
    {
        var a = Write("src/a.txt", "new");
        var existing = Write("dst/a.txt", "old");
        FileTransferService.BeforeReplaceRecycleForTests = path =>
        {
            File.Delete(path);
            File.WriteAllText(path, "swapped"); // after the prompt's check, before the recycle
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), _ => Task.FromResult(ConflictChoice.Replace));
        }
        finally
        {
            FileTransferService.BeforeReplaceRecycleForTests = null;
        }

        result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Failed);
        File.ReadAllText(existing).Should().Be("swapped");
        _bin.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task The_Real_Recycle_Bin_Path_Moves_The_Checked_Item_And_Undo_Restores_That_Record()
    {
        var bin = Path.Combine(_root, "realbin");
        Directory.CreateDirectory(bin);
        RecycleBin.FolderForTests = bin;
        try
        {
            var engine = new FileTransferService();
            var undo = new FileUndoService(new ForensicsService(null, null, () => new[] { bin }));

            // Delete, recycle a second version of the same size, undo the second: that exact version comes back.
            var a = Write("src/a.txt", "one");
            (await engine.RecycleAsync(new[] { a })).Recycled.Should().ContainSingle();
            Write("src/a.txt", "two");
            var second = await engine.RecycleAsync(new[] { a });
            File.Exists(a).Should().BeFalse();
            Directory.EnumerateFiles(bin, "$I*").Should().HaveCount(2);
            ForensicsService.TryParseRecycleRecord(second.Undo!.Steps[0].RecycledAs!)!.OriginalPath.Should().Be(Path.GetFullPath(a));

            undo.Record(second.Undo!);
            (await undo.UndoAsync())!.Problems.Should().BeEmpty();
            File.ReadAllText(a).Should().Be("two");

            // A check that no longer matches keeps the item where it is.
            var b = Write("src/b.txt", "bravo");
            SafeDirectoryCopy.TryIdentify(b, out var identity).Should().BeTrue();
            File.WriteAllText(b, "BRAVO!");
            RecycleBin.Send(b, new RecycleCheck(identity, null), null).Error.Should().NotBeNull();
            File.ReadAllText(b).Should().Be("BRAVO!");

            // Folders go the same way.
            Write("src/folder/x.txt", "x");
            var folder = await engine.RecycleAsync(new[] { Path.Combine(_src, "folder") });
            folder.Errors.Should().BeEmpty();
            Directory.Exists(Path.Combine(_src, "folder")).Should().BeFalse();
            undo.Record(folder.Undo!);
            (await undo.UndoAsync())!.Problems.Should().BeEmpty();
            File.ReadAllText(Path.Combine(_src, "folder", "x.txt")).Should().Be("x");
        }
        finally
        {
            RecycleBin.FolderForTests = null;
        }
    }

    [Fact]
    public async Task A_Moved_Copy_Replaced_Before_Its_Fingerprint_Is_Taken_Is_Never_Removed_By_Undo()
    {
        var a = Write("src/folder/a.txt", "alpha");
        var b = Write("src/folder/b.txt", "bravo");
        var copyOfB = Path.Combine(_dst, "folder", "b.txt");
        FileTransferService.FolderMovesAcrossDrivesForTests = true;
        SafeDirectoryCopy.AfterFileCopiedForTests = path =>
        {
            if (path.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                File.WriteAllText(path, "theirs"); // replaced between the copy closing and its fingerprint
            }
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            FileTransferService.FolderMovesAcrossDrivesForTests = false;
            SafeDirectoryCopy.AfterFileCopiedForTests = null;
        }

        File.ReadAllText(b).Should().Be("bravo", "b's copy is not the file the move wrote, so its original is kept");
        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();

        File.ReadAllText(a).Should().Be("alpha");
        File.ReadAllText(copyOfB).Should().Be("theirs", "the replacement is not this move's to remove");
        _bin.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Copy_Whose_Own_Identity_Could_Not_Be_Read_Is_Never_Removed_By_Undo()
    {
        var a = Write("src/a.txt", "alpha");
        Write("src/folder/b.txt", "bravo");
        SafeDirectoryCopy.NoCopyIdentityForTests = true;
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a, Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            SafeDirectoryCopy.NoCopyIdentityForTests = false;
        }

        result.Done.Should().Be(2);
        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        undone!.Problems.Should().HaveCount(2, "Undo says which copies it kept and why");
        File.Exists(Path.Combine(_dst, "a.txt")).Should().BeTrue("it cannot be shown to be this copy's file");
        File.Exists(Path.Combine(_dst, "folder", "b.txt")).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_File_Added_While_A_Copied_Folder_Is_Being_Recycled_Is_Kept(bool realRecycleBin)
    {
        Write("src/folder/a.txt", "alpha");
        var bin = Path.Combine(_root, "realbin");
        Directory.CreateDirectory(bin);
        RecycleBin.FolderForTests = realRecycleBin ? bin : null;
        var copy = Path.Combine(_dst, "folder");
        FileUndoService.BeforeFolderRecycleForTests = folder => File.WriteAllText(Path.Combine(folder, "added.txt"), "mine");
        try
        {
            var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never);
            var undo = realRecycleBin ? new FileUndoService(new ForensicsService(null, null, () => new[] { bin })) : Undo();
            undo.Record(result.Undo!);
            var undone = await undo.UndoAsync();

            File.ReadAllText(Path.Combine(copy, "added.txt")).Should().Be("mine");
            File.Exists(Path.Combine(copy, "a.txt")).Should().BeFalse("the copied file itself is still removed");
            undone!.Problems.Should().ContainSingle();
        }
        finally
        {
            FileUndoService.BeforeFolderRecycleForTests = null;
            RecycleBin.FolderForTests = null;
        }
    }

    [Fact]
    public async Task The_Conflict_Prompt_Describes_The_File_Replace_Is_Bound_To()
    {
        var a = Write("src/a.txt", "new");
        var existing = Write("dst/a.txt", "original A");
        var aside = Path.Combine(_root, "aside.txt");
        var originalSize = new FileInfo(existing).Length;

        // Right after the identity is read, another program swaps A for B; while the prompt is open, it puts A back.
        FileTransferService.AfterConflictIdentityForTests = path =>
        {
            File.Move(path, aside);
            File.WriteAllText(path, "B, a different and longer file");
        };
        TransferConflict? shown = null;
        Task<ConflictChoice> Resolve(TransferConflict c)
        {
            shown ??= c;
            FileTransferService.AfterConflictIdentityForTests = null;
            if (File.Exists(aside))
            {
                File.Delete(existing);
                File.Move(aside, existing);
            }

            return Task.FromResult(ConflictChoice.Replace);
        }

        try
        {
            var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Resolve);
            result.Items.Should().ContainSingle().Which.Outcome.Should().Be(TransferOutcome.Done);
        }
        finally
        {
            FileTransferService.AfterConflictIdentityForTests = null;
        }

        shown!.DestinationSize.Should().Be(originalSize, "the prompt describes A, the file that was then replaced");
        _bin.Items.Should().ContainSingle().Which.Size.Should().Be(originalSize);
        File.ReadAllText(existing).Should().Be("new");
    }

    [Fact]
    public async Task A_Moved_Copy_Edited_In_Place_With_Its_Time_Put_Back_Keeps_Its_Original_And_Is_Kept_By_Undo()
    {
        var a = Write("src/folder/a.txt", "alpha");
        var b = Write("src/folder/b.txt", "bravo");
        var copyOfB = Path.Combine(_dst, "folder", "b.txt");
        FileTransferService.FolderMovesAcrossDrivesForTests = true;
        SafeDirectoryCopy.AfterFileCopiedForTests = path =>
        {
            if (path.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase))
            {
                var written = File.GetLastWriteTimeUtc(path);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
                {
                    stream.Write("BRAVO"u8); // same size, same file
                }

                File.SetLastWriteTimeUtc(path, written);
            }
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            FileTransferService.FolderMovesAcrossDrivesForTests = false;
            SafeDirectoryCopy.AfterFileCopiedForTests = null;
        }

        File.ReadAllText(b).Should().Be("bravo", "its copy no longer holds what was copied, so the original is kept");
        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();

        File.ReadAllText(a).Should().Be("alpha");
        File.ReadAllText(copyOfB).Should().Be("BRAVO", "an edited copy is not this move's to remove");
        _bin.Items.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- 1.8.0 review, round 6

    [Fact]
    public async Task A_File_Added_While_An_Empty_New_Folder_Is_Being_Recycled_Is_Kept()
    {
        var bin = Path.Combine(_root, "realbin");
        Directory.CreateDirectory(bin);
        var folder = Path.Combine(_dst, "New folder");
        Directory.CreateDirectory(folder);
        RecycleBin.FolderForTests = bin;
        FileUndoService.BeforeFolderRecycleForTests = path => File.WriteAllText(Path.Combine(path, "added.txt"), "mine");
        try
        {
            var undo = new FileUndoService(new ForensicsService(null, null, () => new[] { bin }));
            undo.Record(new UndoEntry("New folder", new[] { new UndoStep(UndoStepKind.RemoveCreated, folder, OnlyIfEmpty: true) }));
            var undone = await undo.UndoAsync();

            File.ReadAllText(Path.Combine(folder, "added.txt")).Should().Be("mine");
            undone!.Problems.Should().ContainSingle();
            Directory.EnumerateFileSystemEntries(bin).Should().BeEmpty("the folder was put back");
        }
        finally
        {
            FileUndoService.BeforeFolderRecycleForTests = null;
            RecycleBin.FolderForTests = null;
        }
    }

    [Fact]
    public async Task An_Empty_Copied_Folder_Replaced_By_Another_Is_Kept()
    {
        Write("src/folder/a.txt", "alpha");
        Directory.CreateDirectory(Path.Combine(_src, "folder", "sub"));
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        var sub = Path.Combine(_dst, "folder", "sub");
        Directory.Delete(sub);
        Directory.CreateDirectory(sub); // someone else's empty folder with the same name

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        Directory.Exists(sub).Should().BeTrue();
        File.Exists(Path.Combine(_dst, "folder", "a.txt")).Should().BeFalse();
        undone!.Problems.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Copy_Edited_Before_Its_Fingerprint_Was_Taken_Is_Kept()
    {
        var a = Write("src/a.txt", "alpha");
        SafeDirectoryCopy.AfterCopyFileForTests = path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
            stream.Write("ALPHA"u8); // in place, same size, right after the copy
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never);
        }
        finally
        {
            SafeDirectoryCopy.AfterCopyFileForTests = null;
        }

        var undo = Undo();
        undo.Record(result.Undo!);
        var undone = await undo.UndoAsync();

        File.ReadAllText(Path.Combine(_dst, "a.txt")).Should().Be("ALPHA", "it no longer holds what was copied");
        undone!.Problems.Should().ContainSingle();
    }

    [Fact]
    public void A_Folder_With_Named_Streams_Is_Not_Moved_To_Another_Drive()
    {
        Write("src/folder/sub/a.txt", "alpha");
        File.WriteAllText(Path.Combine(_src, "folder", "sub") + ":tag", "folder data");

        var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));

        act.Should().Throw<IOException>().Which.Should().NotBeOfType<PartialMoveException>();
        File.ReadAllText(Path.Combine(_src, "folder", "sub") + ":tag").Should().Be("folder data");
        Directory.Exists(Path.Combine(_dst, "folder")).Should().BeFalse();
    }

    [Fact]
    public async Task Undoing_A_Partial_Move_Recreates_The_Original_Folders_It_Emptied()
    {
        Write("src/folder/a.txt", "alpha");
        Directory.CreateDirectory(Path.Combine(_src, "folder", "empty"));
        Write("src/folder/full/c.txt", "charlie");
        Write("src/folder/b.txt", "bravo");
        FileTransferService.FolderMovesAcrossDrivesForTests = true;
        SafeDirectoryCopy.BeforeRemoveSourceForTests = OnlyMine(_ => File.AppendAllText(Path.Combine(_dst, "folder", "b.txt"), "!"));
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            FileTransferService.FolderMovesAcrossDrivesForTests = false;
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }

        Directory.Exists(Path.Combine(_src, "folder", "empty")).Should().BeFalse("the move emptied and removed it");
        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();

        Directory.Exists(Path.Combine(_src, "folder", "empty")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_src, "folder", "full", "c.txt")).Should().Be("charlie");
        File.ReadAllText(Path.Combine(_src, "folder", "a.txt")).Should().Be("alpha");
    }

    [Fact]
    public async Task A_Copy_That_Cannot_Be_Read_During_Cleanup_Keeps_Its_Original_And_The_Rest_Can_Be_Undone()
    {
        var a = Write("src/folder/a.txt", "alpha");
        var b = Write("src/folder/b.txt", "bravo");
        FileTransferService.FolderMovesAcrossDrivesForTests = true;
        SafeDirectoryCopy.BeforeVerifyCopyForTests = path =>
        {
            if (path.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("simulated read error");
            }
        };
        TransferResult result;
        try
        {
            result = await Engine().TransferAsync(new TransferRequest(TransferKind.Move, new[] { Path.Combine(_src, "folder") }, _dst), Never);
        }
        finally
        {
            FileTransferService.FolderMovesAcrossDrivesForTests = false;
            SafeDirectoryCopy.BeforeVerifyCopyForTests = null;
        }

        File.ReadAllText(b).Should().Be("bravo");
        File.Exists(a).Should().BeFalse("a was moved before b's check failed");
        var undo = Undo();
        undo.Record(result.Undo!);
        await undo.UndoAsync();
        File.ReadAllText(a).Should().Be("alpha");
    }

    [Fact]
    public void A_Destination_Stream_Changed_Before_Cleanup_Keeps_The_Original()
    {
        var a = Write("src/folder/a.txt", "alpha");
        File.WriteAllText(a + ":Zone.Identifier", "ZoneId=3");
        var copy = Path.Combine(_dst, "folder", "a.txt");
        SafeDirectoryCopy.BeforeRemoveSourceForTests = OnlyMine(_ =>
        {
            var written = File.GetLastWriteTimeUtc(copy);
            File.WriteAllText(copy + ":Zone.Identifier", "ZoneId=0");
            File.SetLastWriteTimeUtc(copy, written);
        });
        try
        {
            var act = () => SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));

            act.Should().Throw<PartialMoveException>().Which.Moved.Should().BeEmpty();
            File.ReadAllText(a + ":Zone.Identifier").Should().Be("ZoneId=3");
        }
        finally
        {
            SafeDirectoryCopy.BeforeRemoveSourceForTests = null;
        }
    }

    [Fact]
    public async Task A_Folder_That_Took_The_Place_Of_A_Copied_File_Or_The_Reverse_Is_Kept()
    {
        var a = Write("src/a.txt", "alpha");
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never);
        var copy = Path.Combine(_dst, "a.txt");
        File.Delete(copy);
        Directory.CreateDirectory(copy);
        var newFolder = Path.Combine(_dst, "New folder");
        File.WriteAllText(newFolder, "a file now");

        var undo = Undo();
        undo.Record(new UndoEntry("New folder", new[] { new UndoStep(UndoStepKind.RemoveCreated, newFolder, OnlyIfEmpty: true) }));
        undo.Record(result.Undo!);
        var copyUndone = await undo.UndoAsync();
        var folderUndone = await undo.UndoAsync();

        Directory.Exists(copy).Should().BeTrue();
        File.ReadAllText(newFolder).Should().Be("a file now");
        copyUndone!.Problems.Should().ContainSingle();
        folderUndone!.Problems.Should().ContainSingle();
        _bin.Items.Should().BeEmpty();
    }

    [Fact]
    public void The_Copy_Stays_Held_Until_Its_Original_Is_Deleted()
    {
        var a = Write("src/folder/a.txt", "alpha");
        File.WriteAllText(a + ":Zone.Identifier", "ZoneId=3");
        var copy = Path.Combine(_dst, "folder", "a.txt");
        var attempts = new List<string>();
        SafeDirectoryCopy.AfterIdentityCheckForTests = _ =>
        {
            // Between the last check and the delete of the original, another program tries to change the copy.
            foreach (var (what, act) in new (string, Action)[]
            {
                ("data", () => File.WriteAllText(copy, "changed")),
                ("stream", () => File.WriteAllText(copy + ":Zone.Identifier", "ZoneId=0")),
                ("delete", () => File.Delete(copy)),
                ("rename", () => File.Move(copy, copy + ".moved")),
            })
            {
                try
                {
                    act();
                    attempts.Add(what + " succeeded");
                }
                catch (IOException)
                {
                    attempts.Add(what + " blocked");
                }
                catch (UnauthorizedAccessException)
                {
                    attempts.Add(what + " blocked");
                }
            }
        };
        try
        {
            SafeDirectoryCopy.MoveAcrossVolumes(Path.Combine(_src, "folder"), Path.Combine(_dst, "folder"));
        }
        finally
        {
            SafeDirectoryCopy.AfterIdentityCheckForTests = null;
        }

        attempts.Should().Equal("data blocked", "stream blocked", "delete blocked", "rename blocked");
        File.ReadAllText(copy).Should().Be("alpha");
        File.ReadAllText(copy + ":Zone.Identifier").Should().Be("ZoneId=3");
        File.Exists(a).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Folder_Swapped_In_After_A_Copied_File_Was_Checked_Is_Kept(bool realRecycleBin)
    {
        var a = Write("src/a.txt", "alpha");
        var bin = Path.Combine(_root, "realbin");
        Directory.CreateDirectory(bin);
        var result = await Engine().TransferAsync(new TransferRequest(TransferKind.Copy, new[] { a }, _dst), Never);
        var copy = Path.Combine(_dst, "a.txt");
        RecycleBin.FolderForTests = realRecycleBin ? bin : null;
        FileUndoService.BeforeFileRecycleForTests = path =>
        {
            File.Delete(path);
            Directory.CreateDirectory(path); // between the checks and the recycle
        };
        try
        {
            var undo = realRecycleBin ? new FileUndoService(new ForensicsService(null, null, () => new[] { bin })) : Undo();
            undo.Record(result.Undo!);
            var undone = await undo.UndoAsync();

            Directory.Exists(copy).Should().BeTrue();
            undone!.Problems.Should().ContainSingle();
            _bin.Items.Should().BeEmpty();
            Directory.EnumerateFileSystemEntries(bin).Should().BeEmpty();
        }
        finally
        {
            FileUndoService.BeforeFileRecycleForTests = null;
            RecycleBin.FolderForTests = null;
        }
    }

    private static void MakeJunction(string link, string target)
    {
        Directory.CreateDirectory(target);
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, "the test needs a junction");
    }

    private sealed class FakeRecycleBin
    {
        private readonly string _dir;
        private int _next;

        public FakeRecycleBin(string dir)
        {
            _dir = dir;
            Directory.CreateDirectory(dir);
            var mock = new Mock<IForensicsService>();
            mock.Setup(m => m.ListRecycleBinAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Items.ToList());
            mock.Setup(m => m.RestoreFromRecycleBinAsync(It.IsAny<RecycleBinItem>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RecycleBinItem item, string? _, CancellationToken _) =>
                {
                    if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                    {
                        return new RestoreResult(false, null, "exists");
                    }

                    if (item.IsFolder)
                    {
                        Directory.Move(item.DataPath, item.OriginalPath);
                    }
                    else
                    {
                        File.Move(item.DataPath, item.OriginalPath);
                    }

                    Items.Remove(item);
                    return new RestoreResult(true, item.OriginalPath, null);
                });
            Service = mock.Object;
        }

        public List<RecycleBinItem> Items { get; } = new();

        public IForensicsService Service { get; }

        /// <summary>Gets or sets a value indicating whether Send reports the record it created (as Windows does).</summary>
        public bool Identify { get; set; } = true;

        public RecycleOutcome Send(string path)
        {
            var isFolder = Directory.Exists(path);
            if (!isFolder && !File.Exists(path))
            {
                return "it no longer exists";
            }

            var data = Path.Combine(_dir, "$R" + _next++);
            var size = isFolder ? 0 : new FileInfo(path).Length;
            if (isFolder)
            {
                Directory.Move(path, data);
            }
            else
            {
                File.Move(path, data);
            }

            Items.Add(new RecycleBinItem(path, DateTime.Now, size, isFolder, data, data + ".info"));
            Thread.Sleep(15); // distinct deletion times
            return new RecycleOutcome(null, Identify ? data + ".info" : null);
        }
    }
}
