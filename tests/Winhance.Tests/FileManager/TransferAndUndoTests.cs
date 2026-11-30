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

        public string? Send(string path)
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
            return null;
        }
    }
}
