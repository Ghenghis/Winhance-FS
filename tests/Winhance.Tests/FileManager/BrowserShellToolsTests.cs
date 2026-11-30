using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>1.9.0: Copy path, Open terminal here, Open in VS Code.</summary>
public sealed class BrowserShellToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-shell-" + Guid.NewGuid().ToString("N"));
    private readonly List<ProcessStartInfo> _started = new();
    private readonly List<string> _clipboard = new();

    public BrowserShellToolsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "folder; with ';' and spaces"));
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "b");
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

    private async Task<DualPaneBrowserViewModel> CreateAsync(params string[] installed)
    {
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, CancellationToken _) => Task.FromResult<IEnumerable<FileSystemEntry>>(
                Directory.EnumerateFileSystemEntries(path).Select(p => new FileSystemEntry
                {
                    Name = Path.GetFileName(p),
                    FullPath = p,
                    IsDirectory = Directory.Exists(p),
                }).ToList()));
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel() };
        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object)
        {
            StartProcess = info =>
            {
                _started.Add(info);
                return true;
            },
            SetClipboardText = text => _clipboard.Add(text),
            ToolExists = path => installed.Any(i => path.EndsWith(i, StringComparison.OrdinalIgnoreCase)),
        };
        for (var i = 0; i < 200 && vm.LeftTabs.Count == 0; i++)
        {
            await Task.Delay(25);
        }

        vm.IsLeftPaneActive = true;
        await vm.NavigateLeftCommand.ExecuteAsync(_root);
        return vm;
    }

    private static void Select(DualPaneBrowserViewModel vm, params string[] names)
    {
        var items = vm.LeftPaneItems.Where(i => names.Contains(i.Name)).ToList();
        vm.SelectedLeftItem = items[0];
        vm.SelectedLeftItems.Clear();
        foreach (var item in items)
        {
            vm.SelectedLeftItems.Add(item);
        }
    }

    [Fact]
    public async Task Copy_Path_Copies_Each_Selected_Path_Or_The_Folder()
    {
        var vm = await CreateAsync();

        vm.CopyPathCommand.Execute(null);
        _clipboard.Should().ContainSingle().Which.Should().Be(_root, "nothing selected: the folder itself");

        Select(vm, "a.txt", "b.txt");
        vm.CopyPathCommand.Execute(null);
        _clipboard[^1].Should().Be(Path.Combine(_root, "a.txt") + Environment.NewLine + Path.Combine(_root, "b.txt"));

        vm.CopyPathCommand.Execute("Quoted");
        _clipboard[^1].Should().Be($"\"{Path.Combine(_root, "a.txt")}\"{Environment.NewLine}\"{Path.Combine(_root, "b.txt")}\"");
    }

    [Fact]
    public async Task Open_Terminal_Here_Prefers_Windows_Terminal_And_Never_Puts_The_Path_On_Its_Command_Line()
    {
        var vm = await CreateAsync("wt.exe");
        Select(vm, "folder; with ';' and spaces");

        vm.OpenTerminalHereCommand.Execute(null);

        var info = _started.Should().ContainSingle().Which;
        info.FileName.Should().EndWith("wt.exe");
        info.WorkingDirectory.Should().Be(Path.Combine(_root, "folder; with ';' and spaces"));
        info.ArgumentList.Should().Equal("-d", ".");
    }

    [Fact]
    public async Task Open_Terminal_Here_Falls_Back_To_PowerShell_In_The_Active_Folder()
    {
        var vm = await CreateAsync();
        Select(vm, "a.txt"); // a file: the terminal opens in its folder

        vm.OpenTerminalHereCommand.Execute(null);

        var info = _started.Should().ContainSingle().Which;
        info.FileName.Should().Be(DualPaneBrowserViewModel.SystemPowerShell(), "never looked up in the folder being opened");
        Path.IsPathFullyQualified(info.FileName).Should().BeTrue();
        info.UseShellExecute.Should().BeFalse();
        info.WorkingDirectory.Should().Be(_root);
    }

    [Fact]
    public async Task Open_In_VS_Code_Passes_Each_Selected_Path_As_One_Argument()
    {
        var vm = await CreateAsync("Code.exe");
        Select(vm, "a.txt", "folder; with ';' and spaces");

        vm.OpenInVsCodeCommand.Execute(null);

        var info = _started.Should().ContainSingle().Which;
        info.FileName.Should().EndWith("Code.exe");
        info.ArgumentList.Should().BeEquivalentTo(Path.Combine(_root, "a.txt"), Path.Combine(_root, "folder; with ';' and spaces"));
    }

    [Fact]
    public async Task Open_In_VS_Code_Says_So_When_It_Is_Not_Installed()
    {
        var vm = await CreateAsync();

        vm.OpenInVsCodeCommand.Execute(null);

        _started.Should().BeEmpty();
        vm.StatusMessage.Should().Contain("Visual Studio Code was not found");
    }
}
