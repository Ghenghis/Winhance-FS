using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D9: watch-folder rules (dry run first, then quietly in the background, every action undoable) and folder
/// compare with a one-way sync (preview, Recycle Bin for replaced files, undo). Temporary folders only; the Recycle
/// Bin is a test folder.
/// </summary>
public sealed class FolderRulesAndSyncTests : IDisposable
{
    private static readonly FolderRulesTimings Timings = new(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-rules-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads;
    private readonly string _pdfs;
    private readonly string _state;
    private readonly TestRecycler _bin;

    public FolderRulesAndSyncTests()
    {
        _downloads = Path.Combine(_root, "Downloads");
        _pdfs = Path.Combine(_root, "Documents", "PDF");
        _state = Path.Combine(_root, "state", "folder-rules.json");
        _bin = new TestRecycler(Path.Combine(_root, "bin"));
        Directory.CreateDirectory(_downloads);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task Pdfs_In_Downloads_Go_To_Documents_Pdf_After_The_Dry_Run_Is_Accepted_And_Can_Be_Undone()
    {
        var rules = New();
        Write(_downloads, "invoice.pdf");
        Write(_downloads, "manual.PDF");
        Write(_downloads, "notes.txt");
        Write(_downloads, "big.pdf.crdownload"); // still downloading: never touched

        var rule = await rules.AddAsync(PdfRule());

        // The dry run: says what it would move, moves nothing, also not in the background.
        rule.State.Should().Be(FolderRuleState.DryRun);
        rules.DryRun(rule.Id).Select(p => Path.GetFileName(p.SourcePath)).Should().BeEquivalentTo("invoice.pdf", "manual.PDF");
        rules.DryRun(rule.Id).Select(p => p.DestinationPath).Should().BeEquivalentTo(Path.Combine(_pdfs, "invoice.pdf"), Path.Combine(_pdfs, "manual.PDF"));
        await rules.ScanOnceAsync();
        File.Exists(Path.Combine(_downloads, "invoice.pdf")).Should().BeTrue();
        Directory.Exists(_pdfs).Should().BeFalse();
        rules.Log.Should().BeEmpty();

        // Accepted: the noted files move now.
        (await rules.AcceptAsync(rule.Id)).Should().Be(2);
        File.Exists(Path.Combine(_pdfs, "invoice.pdf")).Should().BeTrue();
        File.Exists(Path.Combine(_pdfs, "manual.PDF")).Should().BeTrue();
        File.Exists(Path.Combine(_downloads, "notes.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_downloads, "big.pdf.crdownload")).Should().BeTrue();

        // Afterwards it runs by itself: a new PDF moves on the next look; a clash gets a numbered name.
        Write(_downloads, "invoice.pdf", "second invoice");
        await rules.ScanOnceAsync();
        File.Exists(Path.Combine(_pdfs, "invoice (1).pdf")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_pdfs, "invoice.pdf")).Should().Be("invoice.pdf", "nothing is overwritten");
        rules.Log.Should().HaveCount(3);
        rules.Log.Should().OnlyContain(e => e.Action == FolderRuleAction.MoveTo && e.RuleId == rule.Id);

        // Undo one, then all: every file is back, and the rule does not take them again.
        var newest = rules.Log[0];
        (await rules.UndoAsync(newest.Id)).Ok.Should().BeTrue();
        File.ReadAllText(Path.Combine(_downloads, "invoice.pdf")).Should().Be("second invoice");
        var all = await rules.UndoAllAsync();
        all.Restored.Should().Be(1);
        all.Problems.Should().ContainSingle(p => p.Contains("something of that name"), "the invoice put back first is in the way of the other one");
        rules.Log.Count(e => e.UndoneUtc == null).Should().Be(1, "the move that could not be undone stays open for undo");
        File.Exists(Path.Combine(_downloads, "manual.PDF")).Should().BeTrue();
        await rules.ScanOnceAsync();
        File.Exists(Path.Combine(_downloads, "manual.PDF")).Should().BeTrue("a file put back by undo is left alone");
        File.Exists(Path.Combine(_downloads, "invoice.pdf")).Should().BeTrue();
    }

    [Fact]
    public async Task Rules_And_Log_Survive_A_Restart_And_Turning_Off_Stops_The_Rule()
    {
        var rules = New();
        var rule = await rules.AddAsync(PdfRule());
        await rules.AcceptAsync(rule.Id);
        Write(_downloads, "a.pdf");
        await rules.ScanOnceAsync();

        var again = New();
        again.Rules.Should().ContainSingle(r => r.Id == rule.Id && r.State == FolderRuleState.On);
        again.Log.Should().ContainSingle(e => e.SourcePath == Path.Combine(_downloads, "a.pdf"));

        await again.TurnOffAsync(rule.Id);
        Write(_downloads, "b.pdf");
        await again.ScanOnceAsync();
        File.Exists(Path.Combine(_downloads, "b.pdf")).Should().BeTrue("the rule is off");
        (await again.AcceptAsync(rule.Id)).Should().BeNull("a rule that is off needs a new dry run first");
        (await again.RunDryRunAsync(rule.Id)).Should().ContainSingle(p => p.SourcePath.EndsWith("b.pdf", StringComparison.Ordinal));
        (await again.UndoAllAsync(rule.Id)).Restored.Should().Be(1);
        File.Exists(Path.Combine(_downloads, "a.pdf")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Copy_Rule_Copies_Each_Version_Once_And_Undo_Recycles_The_Copy()
    {
        var rules = New();
        var backup = Path.Combine(_root, "Backup");
        Write(_downloads, "holiday.jpg");
        Write(_downloads, "readme.txt");
        var rule = await rules.AddAsync(new FolderRuleDraft("Back up photos", _downloads, new FolderRuleCondition { Types = new[] { "pictures" } }, FolderRuleAction.CopyTo, backup));
        rules.DryRun(rule.Id).Should().ContainSingle("the engine's kind table says .jpg is a picture");

        await rules.AcceptAsync(rule.Id);
        await rules.ScanOnceAsync();
        await rules.ScanOnceAsync();
        Directory.GetFiles(backup).Select(Path.GetFileName).Should().Equal("holiday.jpg");
        File.Exists(Path.Combine(_downloads, "holiday.jpg")).Should().BeTrue("a copy rule leaves the file where it is");
        rules.Log.Should().ContainSingle();

        (await rules.UndoAllAsync()).Ok.Should().BeTrue();
        Directory.GetFiles(backup).Should().BeEmpty();
        _bin.Items.Should().ContainSingle(p => p.EndsWith("holiday.jpg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Recycle_Rule_Takes_Only_Old_Large_Files_And_Undo_Restores_Them()
    {
        var rules = New();
        var rule = await rules.AddAsync(new FolderRuleDraft(
            "Old installers",
            _downloads,
            new FolderRuleCondition { NamePattern = "setup*", OlderThanDays = 30, LargerThanBytes = 1000 },
            FolderRuleAction.RecycleBin,
            null));
        Write(_downloads, "setup-old.exe", new string('x', 5000), DateTime.UtcNow.AddDays(-60));
        Write(_downloads, "setup-new.exe", new string('x', 5000), DateTime.UtcNow.AddDays(-2));
        Write(_downloads, "setup-tiny.exe", "x", DateTime.UtcNow.AddDays(-60));
        Write(_downloads, "other-old.exe", new string('x', 5000), DateTime.UtcNow.AddDays(-60));

        (await rules.RunDryRunAsync(rule.Id)).Select(p => Path.GetFileName(p.SourcePath)).Should().Equal("setup-old.exe");
        (await rules.AcceptAsync(rule.Id)).Should().Be(1);
        File.Exists(Path.Combine(_downloads, "setup-old.exe")).Should().BeFalse();
        Directory.GetFiles(_downloads).Should().HaveCount(3);

        (await rules.UndoAllAsync()).Ok.Should().BeTrue();
        File.ReadAllText(Path.Combine(_downloads, "setup-old.exe")).Should().HaveLength(5000);
    }

    [Fact]
    public async Task The_Automatic_Page_Says_What_The_Rules_Do()
    {
        var rules = New();
        AutomaticFeatureReporter.Rules(rules).Should().Contain("No rule yet");
        Write(_downloads, "a.pdf");
        var rule = await rules.AddAsync(PdfRule());
        AutomaticFeatureReporter.Rules(rules).Should().Be("0 rules on; 1 dry run waits for you; 0 files handled (each can be undone)");
        await rules.AcceptAsync(rule.Id);
        AutomaticFeatureReporter.Rules(rules).Should().Be("1 rule on; 1 file handled (it can be undone)");
    }

    [Fact]
    public void A_Rule_Needs_A_Folder_A_Condition_And_Another_Target()
    {
        var rules = New();
        rules.Check(new FolderRuleDraft("x", _downloads, new FolderRuleCondition(), FolderRuleAction.MoveTo, _pdfs)).Should().Contain("which files");
        rules.Check(new FolderRuleDraft("x", _downloads, new FolderRuleCondition { Types = new[] { "pdf" } }, FolderRuleAction.MoveTo, _downloads + "\\")).Should().Contain("folder they are in");
        rules.Check(new FolderRuleDraft("x", Path.Combine(_root, "nope"), new FolderRuleCondition { Types = new[] { "pdf" } }, FolderRuleAction.MoveTo, _pdfs)).Should().Contain("not found");
        rules.Check(new FolderRuleDraft("x", _downloads, new FolderRuleCondition { Types = new[] { "pdf" } }, FolderRuleAction.MoveTo, "relative")).Should().Contain("full path");
        rules.Check(PdfRule()).Should().BeNull();
    }

    [Fact]
    public async Task Compare_Lists_Each_File_By_Size_And_Date_Or_By_Content()
    {
        var (left, right, sync) = SyncFolders();

        var byDate = await sync.CompareAsync(left, right, FolderCompareBy.SizeAndDate);
        State(byDate, "only-left.txt").Should().Be(FolderCompareState.OnlyLeft);
        State(byDate, Path.Combine("sub", "deep.txt")).Should().Be(FolderCompareState.OnlyLeft);
        State(byDate, "only-right.txt").Should().Be(FolderCompareState.OnlyRight);
        State(byDate, "same.txt").Should().Be(FolderCompareState.Same);
        State(byDate, "sneaky.txt").Should().Be(FolderCompareState.Same, "same size and date: only the content differs");
        State(byDate, "bigger.txt").Should().Be(FolderCompareState.Different);
        (byDate.OnlyLeft, byDate.OnlyRight, byDate.Different, byDate.Same).Should().Be((2, 1, 1, 2));

        var byContent = await sync.CompareAsync(left, right, FolderCompareBy.Content);
        State(byContent, "sneaky.txt").Should().Be(FolderCompareState.Different);
        State(byContent, "same.txt").Should().Be(FolderCompareState.Same);

        await FluentActions.Invoking(() => sync.CompareAsync(left, Path.Combine(left, "sub"), FolderCompareBy.SizeAndDate)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task One_Way_Sync_Has_A_Preview_Recycles_Replaced_Files_And_Can_Be_Undone()
    {
        var (left, right, sync) = SyncFolders();
        var report = await sync.CompareAsync(left, right, FolderCompareBy.Content);

        var plan = sync.PlanLeftToRight(report);
        plan.Steps.Select(s => (s.RelativePath, s.Kind)).Should().BeEquivalentTo(new[]
        {
            ("only-left.txt", FolderSyncStepKind.Copy),
            (Path.Combine("sub", "deep.txt"), FolderSyncStepKind.Copy),
            ("bigger.txt", FolderSyncStepKind.Replace),
            ("sneaky.txt", FolderSyncStepKind.Replace),
        });
        File.Exists(Path.Combine(right, "only-left.txt")).Should().BeFalse("the preview changes nothing");

        var outcome = await sync.SyncAsync(plan);
        outcome.Problems.Should().BeEmpty();
        File.ReadAllText(Path.Combine(right, "only-left.txt")).Should().Be("L only");
        File.ReadAllText(Path.Combine(right, "sub", "deep.txt")).Should().Be("deep");
        File.ReadAllText(Path.Combine(right, "bigger.txt")).Should().Be("left is longer");
        File.ReadAllText(Path.Combine(right, "only-right.txt")).Should().Be("R only", "one-way sync never removes files on the right");
        _bin.Items.Should().HaveCount(2, "the two replaced right files went to the Recycle Bin");
        var after = await sync.CompareAsync(left, right, FolderCompareBy.Content);
        (after.OnlyLeft, after.Different).Should().Be((0, 0));
        sync.Runs.Should().ContainSingle();

        var undo = await sync.UndoAsync(outcome.Run.Id);
        undo.Ok.Should().BeTrue(string.Join("; ", undo.Problems));
        undo.Undone.Should().Be(4);
        File.Exists(Path.Combine(right, "only-left.txt")).Should().BeFalse();
        Directory.Exists(Path.Combine(right, "sub")).Should().BeFalse("the folder the sync made is removed again");
        File.ReadAllText(Path.Combine(right, "bigger.txt")).Should().Be("short");
        File.ReadAllText(Path.Combine(right, "sneaky.txt")).Should().Be("BBBB");
        sync.Runs[0].UndoneUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Undo_Keeps_A_File_Changed_After_The_Sync()
    {
        var (left, right, sync) = SyncFolders();
        var outcome = await sync.SyncAsync(sync.PlanLeftToRight(await sync.CompareAsync(left, right, FolderCompareBy.SizeAndDate)));
        File.WriteAllText(Path.Combine(right, "only-left.txt"), "edited on the right afterwards");

        var undo = await sync.UndoAsync(outcome.Run.Id);

        undo.Problems.Should().ContainSingle(p => p.Contains("changed since the sync"));
        File.ReadAllText(Path.Combine(right, "only-left.txt")).Should().Be("edited on the right afterwards");
        sync.Runs[0].UndoneUtc.Should().BeNull("one step is still not undone");
    }

    [Fact]
    public async Task The_Rule_Editor_Makes_A_Dry_Run_First_And_Accept_Acts()
    {
        Write(_downloads, "a.pdf");
        Write(_downloads, "b.txt");
        var rules = New();
        var vm = new FolderRulesViewModel(rules, a => a())
        {
            NewFolder = _downloads,
            NewTypes = "pdf",
            NewTarget = _pdfs,
            NewOlderThanDays = "x",
        };

        await vm.AddRuleCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Contain("whole number of days");
        rules.Rules.Should().BeEmpty();

        vm.NewOlderThanDays = string.Empty;
        await vm.AddRuleCommand.ExecuteAsync(null);
        vm.Rules.Should().ContainSingle();
        vm.SelectedRule!.Name.Should().Be($"pdf files in Downloads → PDF");
        vm.SelectedRule.StateText.Should().Be("Dry run: would move 1 file(s)");
        vm.DryRunFiles.Select(f => f.Name).Should().Equal("a.pdf");
        File.Exists(Path.Combine(_downloads, "a.pdf")).Should().BeTrue("nothing happens before the dry run is accepted");

        await vm.AcceptCommand.ExecuteAsync(null);
        File.Exists(Path.Combine(_pdfs, "a.pdf")).Should().BeTrue();
        vm.SelectedRule!.StateText.Should().Be("On");
        vm.Log.Should().ContainSingle(l => l.Name == "a.pdf" && l.CanUndo);

        await vm.UndoCommand.ExecuteAsync(vm.Log[0]);
        File.Exists(Path.Combine(_downloads, "a.pdf")).Should().BeTrue();
        vm.Log[0].IsUndone.Should().BeTrue();
    }

    [Fact]
    public async Task The_Sync_Panel_Compares_Previews_Syncs_And_Undoes()
    {
        var (left, right, sync) = SyncFolders();
        var vm = new FolderSyncViewModel(sync, a => a()) { Left = left, Right = right };

        await vm.CompareCommand.ExecuteAsync(null);
        vm.Summary.Should().Be("2 only left · 1 only right · 1 different · 2 same");
        vm.Rows.Should().HaveCount(4, "files that are the same are hidden until asked for");
        vm.ShowSame = true;
        vm.Rows.Should().HaveCount(6);

        vm.PreviewCommand.Execute(null);
        vm.Steps.Should().HaveCount(3);
        vm.SyncCommand.CanExecute(null).Should().BeTrue();
        await vm.SyncCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().StartWith("Synced: 3 file(s) written");
        vm.Summary.Should().Be("0 only left · 1 only right · 0 different · 5 same");
        vm.Runs.Should().ContainSingle(r => r.CanUndo);

        await vm.UndoCommand.ExecuteAsync(vm.Runs[0]);
        vm.StatusMessage.Should().StartWith("Sync undone: 3 file(s)");
        File.ReadAllText(Path.Combine(right, "bigger.txt")).Should().Be("short");
    }

    private static FolderCompareState State(FolderCompareReport report, string path) =>
        report.Rows.Single(r => r.RelativePath == path).State;

    private (string Left, string Right, FolderSyncService Sync) SyncFolders()
    {
        var left = Path.Combine(_root, "Left");
        var right = Path.Combine(_root, "Right");
        var when = DateTime.UtcNow.AddDays(-5);
        Write(left, "only-left.txt", "L only", when);
        Write(left, Path.Combine("sub", "deep.txt"), "deep", when);
        Write(right, "only-right.txt", "R only", when);
        Write(left, "same.txt", "same", when);
        Write(right, "same.txt", "same", when);
        Write(left, "sneaky.txt", "AAAA", when);
        Write(right, "sneaky.txt", "BBBB", when);
        Write(left, "bigger.txt", "left is longer", when);
        Write(right, "bigger.txt", "short", when);
        var sync = new FolderSyncService(new CompareService(), Path.Combine(_root, "state", "folder-sync.json")) { Recycler = _bin };
        return (left, right, sync);
    }

    private FolderRuleDraft PdfRule() =>
        new("PDFs to Documents", _downloads, new FolderRuleCondition { Types = new[] { "pdf" } }, FolderRuleAction.MoveTo, _pdfs);

    private FolderRulesService New() =>
        new(_state, () => new Dictionary<string, string> { ["pdf"] = "documents", ["jpg"] = "pictures", ["txt"] = "documents" }, timings: Timings) { Recycler = _bin };

    private static void Write(string folder, string name, string? text = null, DateTime? lastWriteUtc = null)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text ?? name);
        File.SetLastWriteTimeUtc(path, lastWriteUtc ?? DateTime.UtcNow.AddMinutes(-5));
    }

    /// <summary>A Recycle Bin in a test folder: items keep their name inside a numbered folder.</summary>
    private sealed class TestRecycler : IFileRecycler
    {
        private readonly string _folder;
        private int _next;

        public TestRecycler(string folder) => _folder = folder;

        public List<string> Items { get; } = new();

        public (string? Error, string? RecycledAs) Recycle(string path)
        {
            var into = Path.Combine(_folder, (_next++).ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(path));
            Directory.CreateDirectory(Path.GetDirectoryName(into)!);
            File.Move(path, into);
            Items.Add(into);
            return (null, into);
        }

        public string? Restore(string? recycledAs, string originalPath)
        {
            if (recycledAs == null || !File.Exists(recycledAs))
            {
                return "not in the test bin";
            }

            if (File.Exists(originalPath))
            {
                return "something is in the way";
            }

            File.Move(recycledAs, originalPath);
            Items.Remove(recycledAs);
            return null;
        }
    }
}
