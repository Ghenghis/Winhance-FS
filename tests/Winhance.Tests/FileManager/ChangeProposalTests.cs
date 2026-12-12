using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D8: assistants propose moves, renames and deletes; nothing changes until the user approves in the app, only
/// the ticked items run, undo restores them, and a rejected or expired proposal does nothing. Temporary folders only;
/// a folder stands in for the Recycle Bin.
/// </summary>
[Collection("SafeDirectoryCopyHooks")]
public sealed class ChangeProposalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-proposals-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _files;
    private readonly string _queueFolder;
    private readonly FakeBin _bin;
    private DateTime _now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    public ChangeProposalTests()
    {
        _files = Path.Combine(_root, "files");
        _queueFolder = Path.Combine(_root, "queue");
        Directory.CreateDirectory(_files);
        _bin = new FakeBin(Path.Combine(_root, "bin"));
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

    private ChangeProposalQueue Queue() => new(_queueFolder, () => _now);

    private (ChangeProposalRunner Runner, FileUndoService Undo) Runner(ChangeProposalQueue queue)
    {
        var undo = new FileUndoService(_bin.Service) { Recycle = _bin.Send };
        return (new ChangeProposalRunner(queue, new FileTransferService { Recycle = _bin.Send }, undo, utcNow: () => _now), undo);
    }

    private string Write(string relative, string text = "data")
    {
        var path = Path.Combine(_files, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Folder(string relative) => Directory.CreateDirectory(Path.Combine(_files, relative)).FullName.TrimEnd('\\');

    /// <summary>Every item below the test folder with its size, time and attributes.</summary>
    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFileSystemEntries(_files, "*", SearchOption.AllDirectories).ToDictionary(
            p => p,
            p => File.Exists(p) ? $"{new FileInfo(p).Length}|{File.GetLastWriteTimeUtc(p).Ticks}|{File.GetAttributes(p)}|{File.ReadAllText(p)}" : $"dir|{File.GetAttributes(p)}",
            StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Proposing_Never_Changes_A_File()
    {
        var a = Write("inbox/a.txt", "alpha");
        var b = Write("inbox/b.txt", "bravo");
        var sub = Folder("inbox/photos");
        Write("inbox/photos/p.jpg", "picture");
        var sorted = Folder("sorted");
        var before = Snapshot();
        var queue = Queue();

        var moves = queue.Submit(ProposedChangeKind.Move, new[] { new ProposedItem(a, sorted), new ProposedItem(sub, sorted) }, "Sort the inbox", "Test client");
        var renames = queue.Submit(ProposedChangeKind.Rename, new[] { new ProposedItem(b, "b renamed.txt") }, "Clearer name");
        var recycle = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(a), new ProposedItem(sub) }, "Not needed");

        Snapshot().Should().Equal(before, "a proposal only writes to the queue folder");
        new[] { moves, renames, recycle }.Should().OnlyContain(r => r.Proposal != null && r.Refused.Count == 0);
        Directory.GetFiles(_queueFolder, "*.json").Should().HaveCount(3);
        var listed = queue.List();
        listed.Should().HaveCount(3).And.OnlyContain(p => p.State == ProposalState.Pending);
        var move = queue.Load(moves.Proposal!.Id)!;
        move.Client.Should().Be("Test client");
        move.Reason.Should().Be("Sort the inbox");
        move.ExpiresUtc.Should().Be(_now + ChangeProposalQueue.DefaultLifetime);
        move.Changes.Select(c => c.Target).Should().Equal(Path.Combine(sorted, "a.txt"), Path.Combine(sorted, "photos"));
        move.Changes.Select(c => c.Number).Should().Equal(1, 2);
        move.Changes[1].IsFolder.Should().BeTrue();
    }

    [Fact]
    public void Requests_Are_Checked_Before_Anything_Is_Queued()
    {
        var a = Write("a.txt");
        var taken = Write("dest/a.txt", "already here");
        var dest = Path.GetDirectoryName(taken)!;
        var folder = Folder("folder");
        var inner = Folder("folder/inner");
        Write("folder/inside.txt");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var queue = Queue();

        string Why(ProposedChangeKind kind, string path, string? to = null) =>
            ChangeProposalRules.CheckItem(kind, path, to, _queueFolder).Problem ?? "accepted";

        Why(ProposedChangeKind.Move, Path.Combine(_files, "missing.txt"), dest).Should().Be("it does not exist");
        Why(ProposedChangeKind.Move, "a.txt", dest).Should().Contain("full path");
        Why(ProposedChangeKind.Recycle, Path.Combine(_files, "*.txt")).Should().Contain("wildcards");
        Why(ProposedChangeKind.Move, a, dest).Should().StartWith("name conflict").And.Contain("already exists");
        Why(ProposedChangeKind.Move, folder, inner).Should().Be("a folder cannot be moved into itself");
        Why(ProposedChangeKind.Move, folder, folder).Should().Be("a folder cannot be moved into itself");
        Why(ProposedChangeKind.Move, a, _files).Should().Be("it is already in that folder");
        Why(ProposedChangeKind.Move, a, Path.Combine(_files, "nowhere")).Should().Contain("does not exist");
        Why(ProposedChangeKind.Move, a, windows).Should().Contain("part of Windows");
        Directory.CreateDirectory(_queueFolder);
        Why(ProposedChangeKind.Move, a, _queueFolder).Should().Contain("assistant proposal queue");
        Why(ProposedChangeKind.Recycle, windows).Should().StartWith("protected").And.Contain("Windows");
        Why(ProposedChangeKind.Recycle, Path.GetPathRoot(windows)!).Should().Contain("whole drive");
        Why(ProposedChangeKind.Rename, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "x").Should().StartWith("protected");
        Why(ProposedChangeKind.Rename, a, "b/c.txt").Should().Contain("not a valid name");
        Why(ProposedChangeKind.Rename, a, "CON.txt").Should().Contain("devices");
        Why(ProposedChangeKind.Rename, a, "a.txt").Should().Be("it already has that name");
        Why(ProposedChangeKind.Rename, a, "A.TXT").Should().Be("accepted", "a change of letter case is a rename");
        Why(ProposedChangeKind.Rename, a, "folder").Should().StartWith("name conflict");
        Why(ProposedChangeKind.Rename, a, " ").Should().Be("no new name was given");
        Why(ProposedChangeKind.Recycle, a).Should().Be("accepted");

        // Against the other items of the request: twice, inside another item, the same new name twice.
        var other = Write("other.txt");
        var result = queue.Submit(
            ProposedChangeKind.Rename,
            new[] { new ProposedItem(a, "new.txt"), new ProposedItem(a, "newer.txt"), new ProposedItem(other, "new.txt") },
            "names");
        result.Accepted.Select(c => c.Path).Should().Equal(a);
        result.Refused.Select(r => r.Reason).Should().Equal("it is listed twice", $"name conflict: another item of this request would also become {Path.Combine(_files, "new.txt")}");
        var nested = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(Path.Combine(folder, "inside.txt")), new ProposedItem(folder) }, "tidy");
        nested.Accepted.Select(c => c.Path).Should().Equal(folder);
        nested.Refused.Single().Reason.Should().Contain("inside " + folder);

        Directory.Delete(_queueFolder, recursive: true);
        var none = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(windows), new ProposedItem(Path.Combine(_files, "missing")) }, "bad");
        none.Proposal.Should().BeNull();
        none.Refused.Should().HaveCount(2);
        Directory.Exists(_queueFolder).Should().BeFalse("nothing is queued when every item is refused");
    }

    [Fact]
    public async Task Approval_Moves_Exactly_The_Ticked_Items_And_Undo_Puts_Them_Back()
    {
        var a = Write("inbox/a.txt", "alpha");
        var b = Write("inbox/b.txt", "bravo");
        var photos = Folder("inbox/photos");
        Write("inbox/photos/p.jpg", "picture");
        var sorted = Folder("sorted");
        var queue = Queue();
        var proposal = queue.Submit(ProposedChangeKind.Move, new[] { new ProposedItem(a, sorted), new ProposedItem(b, sorted), new ProposedItem(photos, sorted) }, "sort").Proposal!;
        var (runner, undo) = Runner(queue);

        var done = await runner.ApproveAsync(proposal, new[] { 1, 3 });

        done.State.Should().Be(ProposalState.Done);
        done.Changes.Select(c => c.Outcome).Should().Equal(ProposedChangeOutcome.Done, ProposedChangeOutcome.NotTicked, ProposedChangeOutcome.Done);
        done.Summary.Should().Be("2 of 2 moved; 1 not ticked.");
        File.ReadAllText(Path.Combine(sorted, "a.txt")).Should().Be("alpha");
        File.ReadAllText(Path.Combine(sorted, "photos", "p.jpg")).Should().Be("picture");
        File.Exists(a).Should().BeFalse();
        File.ReadAllText(b).Should().Be("bravo", "the unticked item is left as it is");
        File.Exists(Path.Combine(sorted, "b.txt")).Should().BeFalse();
        queue.Load(proposal.Id)!.State.Should().Be(ProposalState.Done, "the result is written back for proposal_status");
        undo.NextDescription.Should().Be("Assistant proposal: 2 items moved", "Ctrl+Z in the File Browser can undo it too");
        runner.CanUndo(proposal.Id).Should().BeTrue();

        var undone = await runner.UndoAsync(done);

        undone.State.Should().Be(ProposalState.Undone);
        undone.Changes.Select(c => c.Outcome).Should().Equal(ProposedChangeOutcome.Undone, ProposedChangeOutcome.NotTicked, ProposedChangeOutcome.Undone);
        File.ReadAllText(a).Should().Be("alpha");
        File.ReadAllText(Path.Combine(photos, "p.jpg")).Should().Be("picture");
        Directory.EnumerateFileSystemEntries(sorted).Should().BeEmpty();
        undo.CanUndo.Should().BeFalse("the proposal's entry left the undo history");
        queue.Load(proposal.Id)!.State.Should().Be(ProposalState.Undone);
        runner.CanUndo(proposal.Id).Should().BeFalse();

        var again = await runner.ApproveAsync(undone, new[] { 1, 2, 3 });
        again.State.Should().Be(ProposalState.Undone, "a decided proposal never runs again");
        File.ReadAllText(b).Should().Be("bravo");
    }

    [Fact]
    public async Task Approved_Renames_And_Recycles_Run_And_Undo_Restores_Them()
    {
        var a = Write("a.txt", "alpha");
        var folder = Folder("old folder");
        Write("old folder/x.txt", "x");
        var gone1 = Write("junk/one.tmp", "1");
        var gone2 = Folder("junk/cache");
        Write("junk/cache/c.bin", "c");
        var queue = Queue();
        var (runner, undo) = Runner(queue);

        var renames = queue.Submit(ProposedChangeKind.Rename, new[] { new ProposedItem(a, "Alpha 2026.txt"), new ProposedItem(folder, "New Folder Name") }, "names").Proposal!;
        var renamed = await runner.ApproveAsync(renames, new[] { 1, 2 });
        renamed.Summary.Should().Be("2 of 2 renamed.");
        File.ReadAllText(Path.Combine(_files, "Alpha 2026.txt")).Should().Be("alpha");
        File.Exists(Path.Combine(_files, "New Folder Name", "x.txt")).Should().BeTrue();

        var recycle = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(gone1), new ProposedItem(gone2) }, "junk").Proposal!;
        var recycled = await runner.ApproveAsync(recycle, new[] { 1, 2 });
        recycled.Summary.Should().Be("2 of 2 sent to the Recycle Bin.");
        File.Exists(gone1).Should().BeFalse();
        Directory.Exists(gone2).Should().BeFalse();
        _bin.Items.Should().HaveCount(2, "deletes only go to the Recycle Bin");

        (await runner.UndoAsync(recycled)).State.Should().Be(ProposalState.Undone);
        File.ReadAllText(gone1).Should().Be("1");
        File.ReadAllText(Path.Combine(gone2, "c.bin")).Should().Be("c");

        // The renames are undone from the File Browser's own history (Ctrl+Z): the newest entry left is theirs.
        undo.NextDescription.Should().Be("Assistant proposal: 2 items renamed");
        (await undo.UndoAsync())!.Problems.Should().BeEmpty();
        File.ReadAllText(a).Should().Be("alpha");
        File.Exists(Path.Combine(folder, "x.txt")).Should().BeTrue();
        (await runner.UndoAsync(renamed)).Summary.Should().Contain("already undone", "the proposal says so instead of undoing twice");
    }

    [Fact]
    public async Task A_Rejected_Proposal_Does_Nothing_Even_If_Approved_Later()
    {
        var a = Write("a.txt");
        var queue = Queue();
        var proposal = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(a) }, "junk").Proposal!;
        var (runner, undo) = Runner(queue);
        var before = Snapshot();

        var rejected = runner.Reject(proposal);
        var approved = await runner.ApproveAsync(proposal, new[] { 1 }); // the stale, still-pending copy

        rejected.State.Should().Be(ProposalState.Rejected);
        rejected.Changes.Should().OnlyContain(c => c.Outcome == ProposedChangeOutcome.NotTicked);
        approved.State.Should().Be(ProposalState.Rejected);
        queue.Load(proposal.Id)!.Summary.Should().Be("Rejected; nothing was changed.");
        Snapshot().Should().Equal(before);
        _bin.Items.Should().BeEmpty();
        undo.CanUndo.Should().BeFalse();
    }

    [Fact]
    public async Task An_Expired_Proposal_Does_Nothing_And_Is_Marked_Expired()
    {
        var a = Write("a.txt");
        var dest = Folder("dest");
        var queue = Queue();
        var proposal = queue.Submit(ProposedChangeKind.Move, new[] { new ProposedItem(a, dest) }, "sort").Proposal!;
        var (runner, undo) = Runner(queue);
        var before = Snapshot();
        _now += ChangeProposalQueue.DefaultLifetime + TimeSpan.FromMinutes(1);

        var result = await runner.ApproveAsync(proposal, new[] { 1 });

        result.State.Should().Be(ProposalState.Expired);
        Snapshot().Should().Equal(before);
        undo.CanUndo.Should().BeFalse();
        queue.Load(proposal.Id)!.State.Should().Be(ProposalState.Expired);

        // The watch marks the others expired by itself, and posts no notice for them.
        var second = queue.Submit(ProposedChangeKind.Move, new[] { new ProposedItem(a, dest) }, "again").Proposal!;
        _now += ChangeProposalQueue.DefaultLifetime;
        var notices = new Mock<INoticeService>();
        var watch = new ChangeProposalWatchService(queue, notices.Object, enabled: false);
        (await watch.CheckAsync()).Should().BeEmpty();
        queue.Load(second.Id)!.State.Should().Be(ProposalState.Expired);
        notices.Verify(n => n.Post(It.IsAny<Notice>()), Times.Never);
        File.Exists(a).Should().BeTrue();
    }

    [Fact]
    public async Task Each_Item_Is_Checked_Again_On_Approval_And_Nothing_Is_Overwritten()
    {
        var a = Write("a.txt", "mine");
        var b = Write("b.txt", "bravo");
        var dest = Folder("dest");
        var queue = Queue();
        var proposal = queue.Submit(ProposedChangeKind.Move, new[] { new ProposedItem(a, dest), new ProposedItem(b, dest) }, "sort").Proposal!;
        File.WriteAllText(Path.Combine(dest, "a.txt"), "arrived since"); // the name is taken after the proposal
        File.Delete(b); // and b is gone
        var (runner, _) = Runner(queue);

        var result = await runner.ApproveAsync(proposal, new[] { 1, 2 });

        result.Changes[0].Outcome.Should().Be(ProposedChangeOutcome.Skipped);
        result.Changes[0].Error.Should().StartWith("name conflict");
        result.Changes[1].Outcome.Should().Be(ProposedChangeOutcome.Skipped);
        result.Changes[1].Error.Should().Be("it does not exist");
        File.ReadAllText(Path.Combine(dest, "a.txt")).Should().Be("arrived since");
        File.ReadAllText(a).Should().Be("mine");
        runner.CanUndo(proposal.Id).Should().BeFalse("nothing ran");
    }

    [Fact]
    public async Task The_Watch_Posts_One_Notice_Per_New_Proposal_That_Opens_It()
    {
        var a = Write("a.txt");
        var queue = Queue();
        var notices = new List<Notice>();
        var service = new Mock<INoticeService>();
        service.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(notices.Add);
        var watch = new ChangeProposalWatchService(queue, service.Object, enabled: false);
        var proposal = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(a) }, "Old download").Proposal!;

        (await watch.CheckAsync()).Should().ContainSingle();
        (await watch.CheckAsync()).Should().BeEmpty("a proposal is announced once");

        var notice = notices.Single();
        notice.Kind.Should().Be(NoticeKind.AssistantProposal);
        notice.Title.Should().Be("An assistant proposes 1 change");
        notice.Message.Should().Contain("Old download").And.Contain("nothing changes until you approve");
        notice.OpenInApp.Should().Be("proposal:" + proposal.Id);
        notice.Elapsed.Should().BeGreaterThanOrEqualTo(NoticeBarViewModel.WatchedLongEnough, "it shows even when Winhance is in front");
        watch.Pending.Should().ContainSingle(p => p.Id == proposal.Id);

        // The notice's Open button opens the proposal in the app.
        string? opened = null;
        var bar = new NoticeBarViewModel(new NoticeService(Path.Combine(_root, "notices.json")), a => a(), key => opened = key)
        {
            AppIsActive = () => true,
            FlashTaskbar = () => { },
        };
        bar.Show(notice);
        bar.HasOpenTarget.Should().BeTrue();
        bar.OpenCommand.Execute(null);
        opened.Should().Be("proposal:" + proposal.Id);
        File.Exists(a).Should().BeTrue();
    }

    [Fact]
    public void The_Queue_Only_Reads_Its_Own_Proposal_Files()
    {
        var queue = Queue();
        Directory.CreateDirectory(_queueFolder);
        File.WriteAllText(Path.Combine(_root, "secret.json"), "{}");
        File.WriteAllText(Path.Combine(_queueFolder, "20261212-100000-abcdef.json"), "{ not json");

        queue.Load(@"..\secret").Should().BeNull();
        queue.Load("20261212-100000-abcdef").Should().BeNull("a damaged file is skipped");
        queue.List().Should().BeEmpty();
        ChangeProposalQueue.IsId("20261212-100000-abcdef").Should().BeTrue();
        ChangeProposalQueue.IsId("20261212-100000-abcdef.json").Should().BeFalse();
    }

    [Fact]
    public async Task The_Review_Runs_Only_What_Is_Ticked()
    {
        var a = Write("a.txt", "alpha");
        var b = Write("b.txt", "bravo");
        var queue = Queue();
        var proposal = queue.Submit(ProposedChangeKind.Rename, new[] { new ProposedItem(a, "a2.txt"), new ProposedItem(b, "b2.txt") }, "names").Proposal!;
        var (runner, _) = Runner(queue);
        var vm = new AssistantProposalViewModel(proposal, runner, () => _now);

        vm.Heading.Should().Be("An assistant proposes 2 changes");
        vm.IsPending.Should().BeTrue();
        vm.Items.Should().OnlyContain(i => i.IsTicked && i.IsEditable);
        vm.TickNoneCommand.Execute(null);
        vm.ApproveCommand.CanExecute(null).Should().BeFalse("nothing is ticked");
        vm.Items[1].IsTicked = true;
        vm.TickedText.Should().Be("1 of 2 ticked");

        await vm.ApproveCommand.ExecuteAsync(null);

        File.ReadAllText(a).Should().Be("alpha");
        File.ReadAllText(Path.Combine(_files, "b2.txt")).Should().Be("bravo");
        vm.IsPending.Should().BeFalse();
        vm.Items[0].Outcome.Should().Be("Not done (not ticked)");
        vm.Items[1].Outcome.Should().Be("Done");
        vm.Items.Should().OnlyContain(i => !i.IsEditable);
        vm.UndoCommand.CanExecute(null).Should().BeTrue();

        await vm.UndoCommand.ExecuteAsync(null);
        File.ReadAllText(b).Should().Be("bravo");
        vm.StateText.Should().Be("Undone");
    }

    /// <summary>A Recycle Bin in a folder: Send moves items in, the forensics mock lists and restores them.</summary>
    private sealed class FakeBin
    {
        private readonly string _dir;
        private int _next;

        public FakeBin(string dir)
        {
            _dir = dir;
            Directory.CreateDirectory(dir);
            var mock = new Mock<IForensicsService>();
            mock.Setup(m => m.ListRecycleBinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Items.ToList());
            mock.Setup(m => m.RestoreFromRecycleBinAsync(It.IsAny<RecycleBinItem>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RecycleBinItem item, string? _, CancellationToken _) =>
                {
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
            return new RecycleOutcome(null, data + ".info");
        }
    }
}
