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
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Regression tests for File Manager bugs found during end-to-end testing.
/// </summary>
public class FileManagerRegressionTests : IDisposable
{
    private readonly string _dir;

    public FileManagerRegressionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "winhance-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string MakeFile(string name, DateTime? modified = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, name);
        if (modified.HasValue)
        {
            File.SetLastWriteTime(path, modified.Value);
        }

        return path;
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task BatchRename_DateRule_UsesFileModifiedDate_NotToday()
    {
        var file = MakeFile("photo.jpg", new DateTime(2019, 7, 4, 12, 0, 0));
        var service = new BatchRenameService(Mock.Of<ILogService>());
        var rule = new RenameRule { Type = RenameRuleType.DateTime, DateFormat = "yyyy-MM-dd", DateSource = DateSource.FileModified, Position = TextPosition.Prefix };

        var preview = (await service.PreviewRenameAsync(new[] { file }, new[] { rule })).Single();

        preview.NewName.Should().Be("2019-07-04_photo.jpg");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task BatchRename_RuleViewModel_SendsEverySetting_ToTheRenamer()
    {
        var file = MakeFile("IMG_0001.jpeg");
        var service = new BatchRenameService(Mock.Of<ILogService>());
        var rules = new[]
        {
            new RenameRuleViewModel { RuleType = RenameRuleType.ChangeExtension, NewExtension = "jpg", Order = 1 },
            new RenameRuleViewModel { RuleType = RenameRuleType.Counter, CounterStart = 7, CounterPadding = 2, CounterPrefix = "-", Position = TextPosition.Suffix, Order = 2 },
        }.Select(r => r.ToRule());

        var preview = (await service.PreviewRenameAsync(new[] { file }, rules)).Single();

        preview.NewName.Should().Be("IMG_0001-07.jpg");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SpaceRecovery_ReportsTotals_AndNoDuplicateLocations()
    {
        var service = new OrganizerService(Mock.Of<ILogService>());
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');

        var analysis = await service.AnalyzeSpaceRecoveryAsync(systemDrive);

        analysis.RecoverableSpace.Should().Be(analysis.TotalRecoverableSize);
        analysis.TotalRecoverableSize.Should().Be(analysis.Opportunities.Sum(o => o.Size));
        analysis.Opportunities.Select(o => o.Path).Should().OnlyHaveUniqueItems(o => o.ToUpperInvariant());
        analysis.Opportunities.All(o => o.RecommendedAction == o.Action).Should().BeTrue();
        analysis.Opportunities.Where(o => o.Action == RecoveryAction.Relocate).All(o => !o.IsSafeToClean).Should().BeTrue("relocatable folders must never be auto-cleaned");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SpaceRecovery_OnlyReportsFoldersOnTheRequestedDrive()
    {
        var service = new OrganizerService(Mock.Of<ILogService>());
        var otherDrive = Enumerable.Range('D', 23).Select(c => $"{(char)c}:")
            .First(d => !string.Equals(d + "\\", Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), StringComparison.OrdinalIgnoreCase));

        var analysis = await service.AnalyzeSpaceRecoveryAsync(otherDrive);

        analysis.Opportunities.All(o => o.Path.StartsWith(otherDrive, StringComparison.OrdinalIgnoreCase)).Should().BeTrue("folders on other drives must not be reported");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Organizer_Apply_SendsTheAnalyzedFiles_ToTheService()
    {
        var source = MakeFile("report.pdf");
        var analyzed = new OrganizationPlan
        {
            SourcePath = _dir,
            Strategy = OrganizationStrategy.ByType,
            Categories = new[]
            {
                new OrganizationCategory
                {
                    Name = "Documents",
                    DestinationFolder = Path.Combine(_dir, "Documents"),
                    FileCount = 1,
                    Items = new[] { new OrganizationItem { SourcePath = source, FileName = "report.pdf", DestinationPath = Path.Combine(_dir, "Documents", "report.pdf") } },
                },
            },
            TotalFiles = 1,
        };
        OrganizationPlan? executed = null;
        var organizer = new Mock<IOrganizerService>();
        organizer.Setup(o => o.AnalyzeAsync(It.IsAny<string>(), It.IsAny<OrganizationStrategy>(), It.IsAny<CancellationToken>())).ReturnsAsync(analyzed);
        organizer.Setup(o => o.ExecuteAsync(It.IsAny<OrganizationPlan>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationPlan, CancellationToken>((p, _) => executed = p)
            .ReturnsAsync(new OrganizationResult { Success = true, FilesOrganized = 1, TransactionId = "t1" });
        var vm = new OrganizerViewModel(organizer.Object) { SourcePath = _dir, SelectedStrategy = OrganizationStrategy.ByType };

        await vm.AnalyzeAsync();
        await vm.ApplyOrganizationCommand.ExecuteAsync(null);

        executed.Should().NotBeNull();
        executed!.Categories.SelectMany(c => c.Items).Select(i => i.SourcePath).Should().Equal(source);

        // Review fix: a failed undo save must be shown, not hidden behind "Organized 1, failed 0".
        organizer.Setup(o => o.ExecuteAsync(It.IsAny<OrganizationPlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResult
            {
                Success = false,
                FilesOrganized = 1,
                Errors = new List<string> { "The undo record could not be saved (disk full); the 1 moved files cannot be undone automatically." },
            });
        await vm.AnalyzeAsync();
        await vm.ApplyOrganizationCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Contain("Organized 1, failed 0").And.Contain("undo record could not be saved");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Organizer_CancelledAfterAMove_ThrowsWithTheUndoRecord_AndUndoRestoresIt()
    {
        // Review fix: a cancelled run saved its undo record but the caller never got the ID; and a cancel caught
        // inside the per-file handling was reported as a failed file instead of a cancellation.
        var a = MakeFile("a.pdf");
        var b = MakeFile("b.pdf");
        var docs = Path.Combine(_dir, "Documents");
        var plan = new OrganizationPlan
        {
            SourcePath = _dir,
            Categories = new[]
            {
                new OrganizationCategory
                {
                    Name = "Documents",
                    DestinationFolder = docs,
                    Items = new[]
                    {
                        new OrganizationItem { SourcePath = a, DestinationPath = Path.Combine(docs, "a.pdf"), FileName = "a.pdf" },
                        new OrganizationItem { SourcePath = b, DestinationPath = Path.Combine(docs, "b.pdf"), FileName = "b.pdf" },
                    },
                },
            },
        };

        using var cts = new CancellationTokenSource();
        var log = new Mock<ILogService>();
        log.Setup(l => l.Log(Winhance.Core.Features.Common.Enums.LogLevel.Debug, It.Is<string>(m => m.StartsWith("Moved:")), It.IsAny<Exception?>()))
           .Callback(() => cts.Cancel()); // cancel right after the first move
        var service = new OrganizerService(log.Object);

        var act = () => service.ExecuteAsync(plan, cts.Token);
        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;

        var id = thrown.Data[OrganizerService.TransactionIdKey] as string;
        id.Should().NotBeNullOrEmpty("one file was moved before the cancel");
        ((OrganizationResult)thrown.Data[OrganizerService.ResultKey]!).FilesOrganized.Should().Be(1);
        File.Exists(a).Should().BeFalse();
        File.Exists(b).Should().BeTrue("the second file was not moved");

        (await service.UndoAsync(id!)).FilesOrganized.Should().Be(1);
        File.Exists(a).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Organizer_CancelledInsideTheLastFilesMove_ThrowsWithTheUndoRecord()
    {
        // Review fix: a cancel inside the per-file handling (Task.Run cancelled before the final move) used to be
        // recorded as a failed file and returned as a normal result.
        var a = MakeFile("a.pdf");
        var b = MakeFile("b.pdf");
        var docs = Path.Combine(_dir, "Documents");
        var plan = new OrganizationPlan
        {
            SourcePath = _dir,
            Categories = new[]
            {
                new OrganizationCategory
                {
                    Name = "Documents",
                    DestinationFolder = docs,
                    Items = new[]
                    {
                        new OrganizationItem { SourcePath = a, DestinationPath = Path.Combine(docs, "a.pdf"), FileName = "a.pdf" },
                        new OrganizationItem { SourcePath = b, DestinationPath = Path.Combine(docs, "b.pdf"), FileName = "b.pdf" },
                    },
                },
            },
        };

        using var cts = new CancellationTokenSource();
        var service = new OrganizerService(Mock.Of<ILogService>())
        {
            // Cancel after the loop's own check for the last file, so the cancellation surfaces from Task.Run.
            BeforeMoveForTests = path =>
            {
                if (path == b)
                {
                    cts.Cancel();
                }
            },
        };

        var act = () => service.ExecuteAsync(plan, cts.Token);
        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;

        var partial = (OrganizationResult)thrown.Data[OrganizerService.ResultKey]!;
        partial.FilesOrganized.Should().Be(1);
        partial.FilesFailed.Should().Be(0, "a cancelled file is not a failed file");
        var id = thrown.Data[OrganizerService.TransactionIdKey] as string;
        id.Should().NotBeNullOrEmpty();
        File.Exists(b).Should().BeTrue("the last file was not moved");

        (await service.UndoAsync(id!)).FilesOrganized.Should().Be(1);
        File.Exists(a).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Organizer_ErrorPartWayThrough_StillSavesUndo_AndUndoRestoresMovedFiles()
    {
        // Regression (1.6.0): an error outside the per-file handling (here: the second category's folder
        // cannot be created because a file has that name) skipped saving the undo log, so files already
        // moved by the first category could not be put back.
        var a = MakeFile("a.pdf");
        var b = MakeFile("b.pdf");
        var docs = Path.Combine(_dir, "Documents");
        var blocker = MakeFile("Blocked");   // a FILE where the second category wants a folder

        var plan = new OrganizationPlan
        {
            SourcePath = _dir,
            Categories = new[]
            {
                new OrganizationCategory
                {
                    Name = "Documents",
                    DestinationFolder = docs,
                    Items = new[]
                    {
                        new OrganizationItem { SourcePath = a, DestinationPath = Path.Combine(docs, "a.pdf"), FileName = "a.pdf" },
                        new OrganizationItem { SourcePath = b, DestinationPath = Path.Combine(docs, "b.pdf"), FileName = "b.pdf" },
                    },
                },
                new OrganizationCategory
                {
                    Name = "Blocked",
                    DestinationFolder = blocker,
                    Items = new[] { new OrganizationItem { SourcePath = a, DestinationPath = Path.Combine(blocker, "x"), FileName = "x" } },
                },
            },
        };

        var service = new OrganizerService(Mock.Of<ILogService>());
        var result = await service.ExecuteAsync(plan);

        result.Success.Should().BeFalse();
        result.FilesOrganized.Should().Be(2);
        result.TransactionId.Should().NotBeNullOrEmpty("files were moved, so an undo record must exist");
        File.Exists(a).Should().BeFalse();

        var undo = await service.UndoAsync(result.TransactionId);

        undo.FilesOrganized.Should().Be(2);
        File.Exists(a).Should().BeTrue();
        File.Exists(b).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task BatchRename_PartialFailure_KeepsUndoForTheRenamedFiles()
    {
        var ok = MakeFile("one.txt");
        var locked = MakeFile("two.txt");
        var service = new BatchRenameService(Mock.Of<ILogService>());
        var rules = new[] { new RenameRule { Type = RenameRuleType.AddText, Enabled = true, TextToAdd = "new_", Position = TextPosition.Prefix } };

        RenameResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))   // rename of two.txt fails
        {
            result = await service.ExecuteRenameAsync(new[] { ok, locked }, rules);
        }

        result.FilesRenamed.Should().Be(1);
        result.FilesFailed.Should().Be(1);
        result.TransactionId.Should().NotBeNullOrEmpty();

        var undo = await service.UndoRenameAsync(result.TransactionId);
        undo.FilesRenamed.Should().Be(1);
        File.Exists(ok).Should().BeTrue();
        File.Exists(locked).Should().BeTrue();
    }
}
