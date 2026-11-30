using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.FileManager;

public class DualPaneBrowserViewModelTests
{
    [Fact]
    [Trait("Category", "Backend")]
    public void SelectedLeftItem_PopulatesCommandSelection()
    {
        var viewModel = CreateViewModel(new Mock<IFileManagerService>().Object);
        var item = new FileItemViewModel { Name = "report.txt", FullPath = @"C:\Left\report.txt" };

        viewModel.SelectedLeftItem = item;

        viewModel.IsLeftPaneActive.Should().BeTrue();
        viewModel.SelectedLeftItems.Should().ContainSingle().Which.Should().BeSameAs(item);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task CopyToOtherPane_UsesSingleSelectedLeftItem()
    {
        var fileManagerService = new Mock<IFileManagerService>();
        fileManagerService
            .Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fileManagerService
            .Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileSystemEntry>());
        var transfers = new Mock<IFileTransferService>();
        transfers
            .Setup(x => x.TransferAsync(It.IsAny<TransferRequest>(), It.IsAny<Func<TransferConflict, Task<ConflictChoice>>>(), It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<PauseGate?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TransferRequest r, Func<TransferConflict, Task<ConflictChoice>> _, IProgress<TransferProgress>? _, PauseGate? _, CancellationToken _) =>
                new TransferResult(r.Kind, r.Sources.Select(s => new TransferItemResult(s, s, TransferOutcome.Done, null)).ToList(), 0, false, null));

        var viewModel = CreateViewModel(fileManagerService.Object, transfers.Object);
        var item = new FileItemViewModel { Name = "report.txt", FullPath = @"C:\Left\report.txt" };

        viewModel.RightPanePath = @"D:\Right";
        viewModel.SelectedLeftItem = item;

        await viewModel.CopyToOtherPaneCommand.ExecuteAsync(null);

        // F5 goes through the transfer queue (progress, conflicts, undo) with exactly the selected item.
        transfers.Verify(
            x => x.TransferAsync(
                It.Is<TransferRequest>(r => r.Kind == TransferKind.Copy && r.Sources.Single() == @"C:\Left\report.txt" && r.Destination == @"D:\Right"),
                It.IsAny<Func<TransferConflict, Task<ConflictChoice>>>(),
                It.IsAny<IProgress<TransferProgress>?>(),
                It.IsAny<PauseGate?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task ParentEntry_IsFlaggedSortedFirstAndIgnoredByDeleteAndMove()
    {
        // Regression (1.6.0): the ".." row from the service was not flagged as the parent entry, so
        // Del / F6 on it acted on the parent folder itself.
        var fileManagerService = new Mock<IFileManagerService>();
        fileManagerService
            .Setup(x => x.GetDirectoryContentsAsync(@"C:\Root\Left", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new FileSystemEntry { Name = "aaa", FullPath = @"C:\Root\Left\aaa", IsDirectory = true },
                new FileSystemEntry { Name = "..", FullPath = @"C:\Root", IsDirectory = true, IsParentDirectory = true },
                new FileSystemEntry { Name = "file.txt", FullPath = @"C:\Root\Left\file.txt" },
            });
        fileManagerService
            .Setup(x => x.GetDirectoryContentsAsync(It.Is<string>(p => p != @"C:\Root\Left"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileSystemEntry>());

        var transfers = new Mock<IFileTransferService>(MockBehavior.Strict);
        var viewModel = CreateViewModel(fileManagerService.Object, transfers.Object);
        viewModel.RightPanePath = @"D:\Right";
        await viewModel.NavigateLeftCommand.ExecuteAsync(@"C:\Root\Left");

        var parent = viewModel.LeftPaneItems.First();
        parent.Name.Should().Be("..");
        parent.IsParentDirectory.Should().BeTrue();

        viewModel.SelectedLeftItem = parent;
        await viewModel.DeleteCommand.ExecuteAsync(null);   // returns before any confirmation
        await viewModel.MoveToOtherPaneCommand.ExecuteAsync(null);

        transfers.VerifyNoOtherCalls(); // strict: any transfer or recycle call would also have thrown
        fileManagerService.Verify(
            x => x.DeleteFilesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static DualPaneBrowserViewModel CreateViewModel(IFileManagerService fileManagerService, IFileTransferService? transfers = null)
    {
        var serviceProvider = new Mock<IServiceProvider>();
        var services = new Dictionary<Type, object>
        {
            [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel(),
        };
        serviceProvider
            .Setup(x => x.GetService(It.IsAny<Type>()))
            .Returns((Type type) => services.TryGetValue(type, out var service) ? service : null);

        var viewModel = new DualPaneBrowserViewModel(fileManagerService, serviceProvider.Object);
        viewModel.UseFileServices(transfers, null);
        return viewModel;
    }
}
