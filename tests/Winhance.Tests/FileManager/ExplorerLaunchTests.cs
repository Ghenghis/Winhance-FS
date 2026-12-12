using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.Interfaces;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D7, Explorer's right-click menu: the command line Explorer starts Winhance-FS with, the message handed to a
/// running Winhance-FS, what each request shows, and the classic menu's registry entries (on a fake registry).
/// </summary>
public sealed class ExplorerLaunchTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("wfs-explorer-");

    public void Dispose() => _dir.Delete(true);

    // ----- the command line -----

    [Theory]
    [InlineData("--open", ExplorerAction.Open)]
    [InlineData("--search-inside", ExplorerAction.SearchInside)]
    [InlineData("--what-changed", ExplorerAction.WhatChanged)]
    [InlineData("--WHAT-CHANGED", ExplorerAction.WhatChanged)]
    public void Each_Switch_Gives_Its_Action_For_A_Folder(string name, ExplorerAction action)
    {
        ExplorerLaunchRequest.Parse(new[] { name, _dir.FullName })
            .Should().Be(new ExplorerLaunchRequest(action, _dir.FullName));
        ExplorerLaunchRequest.Parse(new[] { "--other", "x", $"{name}={_dir.FullName}" })
            .Should().Be(new ExplorerLaunchRequest(action, _dir.FullName));
    }

    [Fact]
    public void Nothing_Is_Asked_Without_A_Switch_And_An_Existing_Folder()
    {
        ExplorerLaunchRequest.Parse(Array.Empty<string>()).Should().BeNull();
        ExplorerLaunchRequest.Parse(new[] { _dir.FullName }).Should().BeNull();
        ExplorerLaunchRequest.Parse(new[] { "--open" }).Should().BeNull();
        ExplorerLaunchRequest.Parse(new[] { "--open", Path.Combine(_dir.FullName, "missing") }).Should().BeNull();
        ExplorerLaunchRequest.Parse(new[] { "--open", "relative\\folder" }).Should().BeNull("only full paths");
        ExplorerLaunchRequest.Parse(new[] { "--open", "C:\\bad|name" }).Should().BeNull();
        ExplorerLaunchRequest.Parse(new[] { "--run", _dir.FullName }).Should().BeNull();
    }

    [Fact]
    public void A_File_Stands_For_Its_Folder()
    {
        var file = Path.Combine(_dir.FullName, "a.txt");
        File.WriteAllText(file, "x");

        ExplorerLaunchRequest.Parse(new[] { "--what-changed", file })
            .Should().Be(new ExplorerLaunchRequest(ExplorerAction.WhatChanged, _dir.FullName));
    }

    [Theory]
    [InlineData("C:\"")] // "%V" of a drive is "C:\", whose backslash escapes the closing quote
    [InlineData("C:")]
    [InlineData("C:\\")]
    [InlineData("\"C:\\\"")]
    public void A_Drive_Root_Survives_Explorers_Quoting(string value)
    {
        ExplorerLaunchRequest.Parse(new[] { "--open", value }, directoryExists: d => d == @"C:\")
            .Should().Be(new ExplorerLaunchRequest(ExplorerAction.Open, @"C:\"));
    }

    [Fact]
    public void The_Classic_Menu_Command_Reads_Back_As_The_Request()
    {
        // What Windows does with the registry command: %V replaced, then split as every program's arguments are.
        foreach (var entry in ExplorerMenuEntry.All)
        {
            foreach (var folder in new[] { _dir.FullName, @"C:\" })
            {
                var line = entry.Command(@"C:\Program Files\Winhance-FS\Winhance.exe").Replace("%V", folder, StringComparison.Ordinal);
                var args = SplitCommandLine(line);
                args[0].Should().Be(@"C:\Program Files\Winhance-FS\Winhance.exe");
                ExplorerLaunchRequest.Parse(args.Skip(1).ToList(), d => d == folder || Directory.Exists(d))
                    .Should().Be(new ExplorerLaunchRequest(entry.Action, folder), line);
            }
        }
    }

    [Fact]
    public void A_Request_Starts_Winhance_Again_With_The_Same_Request()
    {
        // The elevated restart (and the Windows 11 handler) pass the request on the command line.
        foreach (var request in new[] { new ExplorerLaunchRequest(ExplorerAction.SearchInside, _dir.FullName), new ExplorerLaunchRequest(ExplorerAction.Open, @"C:\") })
        {
            var args = SplitCommandLine("Winhance.exe " + request.ToCommandLine());
            ExplorerLaunchRequest.Parse(args.Skip(1).ToList(), d => d == request.Path).Should().Be(request);
        }
    }

    // ----- the message to a running Winhance-FS -----

    [Fact]
    public void The_Message_Reads_Back_And_Anything_Else_Is_Ignored()
    {
        var request = new ExplorerLaunchRequest(ExplorerAction.WhatChanged, _dir.FullName);
        ExplorerLaunchRequest.FromMessage(request.ToMessage()).Should().Be(request);
        ExplorerLaunchRequest.FromMessage(request.ToMessage().Replace("\n", "\r\n", StringComparison.Ordinal)).Should().Be(request);

        ExplorerLaunchRequest.FromMessage(null).Should().BeNull();
        ExplorerLaunchRequest.FromMessage("--open").Should().BeNull();
        ExplorerLaunchRequest.FromMessage($"--run\n{_dir.FullName}\n").Should().BeNull();
        ExplorerLaunchRequest.FromMessage($"--open\n{_dir.FullName}\\missing\n").Should().BeNull();
        ExplorerLaunchRequest.FromMessage("--open\n" + new string('a', ExplorerLaunchRequest.MaxMessageLength)).Should().BeNull();
    }

    [Fact]
    public async Task A_Running_Winhance_Takes_A_Request_On_Its_Pipe()
    {
        var name = "Winhance-FS.Explorer.test-" + Guid.NewGuid().ToString("N");
        var received = new TaskCompletionSource<ExplorerLaunchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var channel = new ExplorerLaunchChannel(r => received.TrySetResult(r), name))
        {
            channel.Start();
            var request = new ExplorerLaunchRequest(ExplorerAction.SearchInside, _dir.FullName);

            // Garbage first: ignored, and the pipe keeps listening.
            SendRaw(name, "hello\nworld\n").Should().BeTrue();
            ExplorerLaunchChannel.Send(request, name, 5000).Should().BeTrue();

            (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(request);
        }

        ExplorerLaunchChannel.Send(new ExplorerLaunchRequest(ExplorerAction.Open, _dir.FullName), name, 200)
            .Should().BeFalse("nobody listens after Dispose");
        ExplorerLaunchChannel.PipeName(3).Should().Be("Winhance-FS.Explorer.3", "the Windows 11 handler builds the same name");
    }

    // ----- what each request shows -----

    [Fact]
    public async Task Open_Shows_The_Folder_In_The_File_Browser()
    {
        var vm = new FileManagerViewModel();
        vm.SelectActivityTabCommand.Execute(null);

        await vm.OpenFromExplorerAsync(new ExplorerLaunchRequest(ExplorerAction.Open, _dir.FullName));

        vm.IsBrowserTabSelected.Should().BeTrue();
        vm.CurrentView.Should().BeSameAs(vm.BrowserViewModel);
        vm.BrowserViewModel!.LeftPanePath.Should().Be(_dir.FullName);
    }

    [Fact]
    public async Task Search_Inside_A_Folder_Not_In_The_Index_Adds_It_To_Read()
    {
        var vm = new FileManagerViewModel();

        await vm.OpenFromExplorerAsync(new ExplorerLaunchRequest(ExplorerAction.SearchInside, _dir.FullName));

        vm.IsSearchTabSelected.Should().BeTrue();
        vm.FastSearchViewModel!.IsContentMode.Should().BeTrue();
        vm.FastSearchViewModel.Content!.Folders.Should().Contain(_dir.FullName);
        vm.FastSearchViewModel.Content.StatusMessage.Should().Contain("Build Index");
    }

    [Fact]
    public async Task Search_Inside_An_Indexed_Folder_Searches_There_And_Keeps_The_Other_Folders()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir.FullName, "Sub")).FullName;
        var service = new Mock<IContentSearchService>();
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentIndexStatus(true, new[] { _dir.FullName, @"D:\Notes" }, 10, null, false, 0, 0, 0, true, Array.Empty<string>(), null));
        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(Array.Empty<ContentHit>(), 0, Array.Empty<string>(), true, null));
        var content = new ContentSearchViewModel(service.Object) { SearchDelay = TimeSpan.Zero };

        await content.SearchInsideAsync(sub);

        content.Query.Should().Be($"\"folder:{sub}\" ");
        content.Folders.Should().Equal(_dir.FullName, @"D:\Notes");
        content.FoldersChanged.Should().BeFalse("nothing to build again");
    }

    [Fact]
    public async Task What_Changed_Here_Shows_Activity_For_The_Folder()
    {
        var vm = new FileManagerViewModel();

        await vm.OpenFromExplorerAsync(new ExplorerLaunchRequest(ExplorerAction.WhatChanged, _dir.FullName));

        vm.IsActivityTabSelected.Should().BeTrue();
        vm.ActivityViewModel!.Place.Should().Be(_dir.FullName);
    }

    [Fact]
    public async Task A_Request_Brings_The_Window_Up_And_Opens_The_File_Manager_First()
    {
        var vm = new FileManagerViewModel();
        var steps = new List<string>();
        var dispatcher = new ExplorerLaunchDispatcher(
            page =>
            {
                steps.Add("page " + page);
                return true;
            },
            () => vm,
            () => steps.Add("front"));

        (await dispatcher.DispatchAsync(new ExplorerLaunchRequest(ExplorerAction.WhatChanged, _dir.FullName))).Should().BeTrue();

        steps.Should().Equal("front", "page FileManager");
        vm.IsActivityTabSelected.Should().BeTrue();

        var refused = new ExplorerLaunchDispatcher(_ => false, () => vm, () => { });
        (await refused.DispatchAsync(new ExplorerLaunchRequest(ExplorerAction.Open, _dir.FullName))).Should().BeFalse();
        vm.IsActivityTabSelected.Should().BeTrue("nothing changes when the page did not open");
    }

    // ----- the classic menu -----

    [Fact]
    public void The_Classic_Menu_Has_Three_Entries_On_A_Folder_And_Open_On_A_Drive()
    {
        ExplorerMenuEntry.All.GroupBy(e => e.ShellKey).ToDictionary(g => g.Key, g => g.Select(e => e.Action).ToList())
            .Should().BeEquivalentTo(new Dictionary<string, List<ExplorerAction>>
            {
                [@"Directory\shell"] = new() { ExplorerAction.Open, ExplorerAction.SearchInside, ExplorerAction.WhatChanged },
                [@"Directory\Background\shell"] = new() { ExplorerAction.Open, ExplorerAction.SearchInside, ExplorerAction.WhatChanged },
                [@"Drive\shell"] = new() { ExplorerAction.Open },
            });
        ExplorerMenuEntry.All.Select(e => e.Title).Distinct()
            .Should().Equal("Open in Winhance-FS", "Search inside with Winhance-FS", "What changed here");
    }

    [Fact]
    public void Settings_Adds_The_Entries_For_This_User_And_Removes_Them()
    {
        var user = new FakeKeys();
        var machine = new FakeKeys();
        var service = new ExplorerMenuService(user, machine);
        const string exe = @"D:\Tools\Winhance-FS\Winhance.exe";

        service.State.Should().Be(ExplorerMenuState.NotAdded);
        service.AddForCurrentUser(exe).Should().BeTrue();

        service.State.Should().Be(ExplorerMenuState.AddedForThisUser);
        user.Values[(@"Directory\shell\WinhanceFS.SearchInside", "MUIVerb")].Should().Be("Search inside with Winhance-FS");
        user.Values[(@"Directory\shell\WinhanceFS.SearchInside", "Icon")].Should().Be($"\"{exe}\",0");
        user.Values[(@"Directory\shell\WinhanceFS.SearchInside\command", "")].Should().Be($"\"{exe}\" --search-inside \"%V\"");
        user.Values[(@"Drive\shell\WinhanceFS.Open\command", "")].Should().Be($"\"{exe}\" --open \"%V\"");
        user.Values.Keys.Select(k => k.Key).Should().NotContain(k => k.StartsWith(@"Drive\shell\WinhanceFS.SearchInside", StringComparison.Ordinal));
        machine.Values.Should().BeEmpty();

        service.RemoveForCurrentUser().Should().BeTrue();
        service.State.Should().Be(ExplorerMenuState.NotAdded);
        user.Values.Should().BeEmpty();
    }

    [Fact]
    public void The_Setups_Entries_Are_Reported_And_Not_Touched()
    {
        var machine = new FakeKeys();
        machine.SetString(@"Directory\shell\WinhanceFS.Open\command", null, "x");
        var user = new FakeKeys();

        new ExplorerMenuService(user, machine).State.Should().Be(ExplorerMenuState.AddedBySetup);
        new ExplorerMenuService(user, machine).RemoveForCurrentUser();
        machine.Values.Should().NotBeEmpty();
    }

    [Fact]
    public void The_Setup_Writes_The_Same_Entries_As_Settings()
    {
        // extras/explorer/ExplorerMenu.iss (HKLM, every user) against ExplorerMenuEntry (Settings, HKCU).
        var iss = File.ReadAllText(Path.Combine(FindRepo(), "extras", "explorer", "ExplorerMenu.iss"));
        foreach (var entry in ExplorerMenuEntry.All)
        {
            var key = $@"Software\Classes\{entry.ShellKey}\{entry.Verb}";
            iss.Should().Contain($"Subkey: \"{key}\"; ValueType: string; ValueName: \"MUIVerb\"; ValueData: \"{entry.Title}\"");
            var command = entry.Command("{app}\\Winhance.exe").Replace("\"", "\"\"", StringComparison.Ordinal);
            iss.Should().Contain($"Subkey: \"{key}\\command\"; ValueType: string; ValueName: \"\"; ValueData: \"{command}\"");
        }

        iss.Should().Contain("--explorer-package prepare").And.Contain("--explorer-package remove")
            .And.Contain(ExplorerPackage.SignedFile).And.Contain(ExplorerPackage.Name);
    }

    [Fact]
    public async Task The_Settings_Row_Asks_Before_Adding_And_Offers_Remove_After()
    {
        var loc = new Mock<ILocalizationService>();
        loc.Setup(l => l.GetString(It.IsAny<string>())).Returns((string k) => k);
        loc.SetupGet(l => l.CurrentLanguage).Returns("en");
        var dialog = new Mock<IDialogService>();
        dialog.SetupSequence(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false)
            .ReturnsAsync(true);
        var keys = new FakeKeys();
        var settings = new WinhanceSettingsViewModel(loc.Object, Mock.Of<IWindowManagementService>(), Mock.Of<IConfigurationService>(),
            Mock.Of<IUserPreferencesService>(), dialog.Object, explorerMenu: new ExplorerMenuService(keys, new FakeKeys()))
        {
            ExePath = @"D:\Winhance.exe",
        };

        (settings.HasExplorerMenu, settings.CanAddExplorerMenu, settings.CanRemoveExplorerMenu).Should().Be((true, true, false));
        settings.ExplorerMenuStatus.Should().Be("Settings_ExplorerMenu_NotAdded");

        await settings.AddExplorerMenuCommand.ExecuteAsync(null);
        keys.Values.Should().BeEmpty("the user said no");

        await settings.AddExplorerMenuCommand.ExecuteAsync(null);
        (settings.CanAddExplorerMenu, settings.CanRemoveExplorerMenu, settings.ExplorerMenuFailed).Should().Be((false, true, false));
        settings.ExplorerMenuStatus.Should().Be("Settings_ExplorerMenu_Added");

        settings.RemoveExplorerMenuCommand.Execute(null);
        keys.Values.Should().BeEmpty();
        settings.CanAddExplorerMenu.Should().BeTrue();
    }

    internal static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Winhance.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    private static bool SendRaw(string name, string text)
    {
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.Out);
        client.Connect(5000);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        client.Write(bytes, 0, bytes.Length);
        return true;
    }

    /// <summary>Splits a command line as Windows does for every program (CommandLineToArgvW).</summary>
    private static string[] SplitCommandLine(string line)
    {
        var argv = CommandLineToArgvW(line, out var count);
        try
        {
            return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!).ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private sealed class FakeKeys : IClassesKeys
    {
        public Dictionary<(string Key, string Name), string> Values { get; } = new();

        public bool Exists(string subkey) => Values.Keys.Any(k => k.Key.Equals(subkey, StringComparison.OrdinalIgnoreCase)
            || k.Key.StartsWith(subkey + "\\", StringComparison.OrdinalIgnoreCase));

        public void SetString(string subkey, string? name, string value) => Values[(subkey, name ?? string.Empty)] = value;

        public void DeleteTree(string subkey)
        {
            foreach (var k in Values.Keys.Where(k => k.Key.Equals(subkey, StringComparison.OrdinalIgnoreCase)
                || k.Key.StartsWith(subkey + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                Values.Remove(k);
            }
        }
    }
}
