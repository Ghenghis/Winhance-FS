using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// Plan D14: portable mode. With a marker next to the program every state path resolves under the program's folder,
/// and a copy of that folder runs with its settings and indexes beside it. The program's folder is set for the test's
/// own flow only (<see cref="AppDataPaths.ExeDirectoryOverride"/>), so tests running side by side are not affected
/// and nothing of the user's is read or written.
/// </summary>
[Collection("NexusEngine")]
public sealed class PortableModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-portable-" + Guid.NewGuid().ToString("N")[..10]);

    public PortableModeTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        AppDataPaths.ExeDirectoryOverride = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string App(string name, string? marker = AppDataPaths.PortableMarkerFile)
    {
        var app = Path.Combine(_dir, name);
        Directory.CreateDirectory(app);
        if (marker != null)
        {
            File.WriteAllText(Path.Combine(app, marker), string.Empty);
        }

        return app;
    }

    /// <summary>Every default state path of the app, with the WINHANCE_* variable that moves it (null: none).</summary>
    private static IEnumerable<(string What, string? Variable, string Path)> StatePaths()
    {
        yield return ("Root", null, AppDataPaths.Root);
        yield return ("FsRoot", null, AppDataPaths.FsRoot);
        yield return ("RoamingRoot", null, AppDataPaths.RoamingRoot);
        yield return ("RoamingFsRoot", null, AppDataPaths.RoamingFsRoot);
        yield return ("Logs", null, AppDataPaths.Logs);
        yield return ("MainLogs", null, AppDataPaths.MainLogs);
        yield return ("search index", "WINHANCE_FS_INDEX", NexusIndexerService.DefaultIndexPath());
        yield return ("content index", "WINHANCE_CONTENT_INDEX", ContentSearchService.DefaultIndexPath());
        yield return ("drive catalogs", "WINHANCE_FS_CATALOGS", DriveCatalogStore.DefaultFolder());
        yield return ("assistant proposals", "WINHANCE_FS_PROPOSALS", ChangeProposalQueue.DefaultFolder());
        yield return ("memory history", null, MemoryHistoryStore.DefaultFolder);
        yield return ("automatic features", "WINHANCE_AUTOMATIC_FILE", AutomaticFeatures.DefaultFile);
        yield return ("notices", null, NoticeService.DefaultFile);
        yield return ("notice log", "WINHANCE_NOTICE_LOG", NoticeLog.DefaultPath);
        yield return ("saved searches", null, SavedSearchStore.DefaultFile);
        yield return ("watch rules", null, WatchFolderService.DefaultFile);
        yield return ("autopilot", "WINHANCE_AUTOPILOT_FILE", AutopilotService.DefaultStateFile());
        yield return ("update check", "WINHANCE_UPDATE_CHECK_FILE", UpdateCheckSetting.DefaultFile);
        yield return ("foreground boost", "WINHANCE_FOREGROUND_BOOST_FILE", ForegroundWatchService.DefaultSettingsFile());
        yield return ("startup watch", "WINHANCE_STARTUP_WATCH_FILE", StartupWatchState.DefaultPath);
        yield return ("space history", "WINHANCE_SPACE_HISTORY", SpaceHistory.DefaultPath);
        yield return ("drive weeks", "WINHANCE_DRIVE_WEEKS", DriveDashboardService.DefaultPath);
        yield return ("space timeline", "WINHANCE_SPACE_TIMELINE_FILE", SpaceTimelineService.DefaultPath);
        yield return ("weekly reports", "WINHANCE_WEEKLY_REPORT_FILE", WeeklyReportService.DefaultPath);
        yield return ("tripwire log", "WINHANCE_TRIPWIRE_LOG", TripwireService.DefaultLogFile);
        yield return ("duplicate watch", "WINHANCE_DUPLICATE_WATCH_FILE", DuplicateWatchList.DefaultFile);
        yield return ("drive health", null, DriveHealthService.DefaultStatePath);
        yield return ("service optimizer", null, ServiceOptimizer.DefaultFile);
        yield return ("memory cleaner", null, MemoryCleanerViewModel.DefaultSettingsFile);
        yield return ("command palette", null, CommandPaletteViewModel.DefaultRecentFile);
        foreach (var item in SettingsTransferService.DefaultItems())
        {
            yield return ("export item " + item.Id, null, item.Path);
        }
    }

    [Fact]
    public void With_A_Portable_Marker_Every_State_Path_Is_Under_The_Program_Folder()
    {
        if (AppDataPaths.DataRootOverride != null)
        {
            return; // the whole data folder is moved for this run: portable mode is not what decides
        }

        var app = App("usb-stick");
        AppDataPaths.ExeDirectoryOverride = app;

        AppDataPaths.IsPortable.Should().BeTrue();
        AppDataPaths.LocalBase.Should().Be(Path.Combine(app, "Data"));
        var data = Path.Combine(app, "Data") + Path.DirectorySeparatorChar;
        var checkedPaths = 0;
        foreach (var (what, variable, path) in StatePaths())
        {
            if (variable != null && Environment.GetEnvironmentVariable(variable) is { Length: > 0 })
            {
                continue; // moved by its own override for this run (UI sweeps, tests): that one still wins
            }

            path.Should().StartWith(data, what);
            checkedPaths++;
        }

        checkedPaths.Should().BeGreaterThan(30);
    }

    [Fact]
    public void The_Second_Marker_Name_Also_Makes_It_Portable_And_No_Marker_Keeps_The_User_Folders()
    {
        if (AppDataPaths.DataRootOverride != null)
        {
            return;
        }

        AppDataPaths.ExeDirectoryOverride = App("alt", AppDataPaths.PortableMarkerAltFile);
        AppDataPaths.IsPortable.Should().BeTrue();
        AppDataPaths.Root.Should().Be(Path.Combine(_dir, "alt", "Data", "Winhance"));

        AppDataPaths.ExeDirectoryOverride = App("installed", marker: null);
        AppDataPaths.IsPortable.Should().BeFalse();
        AppDataPaths.Root.Should().Be(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance"));
        AppDataPaths.FsRoot.Should().Be(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS"));
        AppDataPaths.RoamingRoot.Should().Be(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Winhance"));
        AppDataPaths.MainLogs.Should().Be(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Winhance", "Logs"));
    }

    [Fact]
    public void The_Override_Holds_For_The_Test_Flow_Only()
    {
        var app = App("flow");
        AppDataPaths.ExeDirectoryOverride = app;
        string? other = null;
        var thread = new System.Threading.Thread(() => other = AppDataPaths.ExeDirectory);
        using (System.Threading.ExecutionContext.SuppressFlow())
        {
            thread.Start(); // an unrelated flow, as a test running beside this one has
        }

        thread.Join();

        AppDataPaths.ExeDirectory.Should().Be(app);
        other.Should().NotBe(app, "another flow (a test running beside this one) keeps the real program folder");
    }

    [Fact]
    public async Task A_Copy_Of_The_Program_Folder_Runs_With_Its_Settings_And_Indexes_Beside_It()
    {
        if (AppDataPaths.DataRootOverride != null || Environment.GetEnvironmentVariable("WINHANCE_CONTENT_INDEX") is { Length: > 0 })
        {
            return;
        }

        // A folder of documents to index (anywhere: here beside the stick).
        var docs = Path.Combine(_dir, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "plan.txt"), "The zebrafish survey starts on Monday.");

        // 1. The app runs from the stick: a saved search, the OCR language and a content index land in its Data folder.
        var stick = App("stick");
        AppDataPaths.ExeDirectoryOverride = stick;
        var store = new SavedSearchStore();
        store.Add("zebrafish", "Survey").Should().BeTrue();
        store.SetAlert("zebrafish", true).Should().BeTrue();
        var content = new ContentSearchService();
        content.IndexFilePath.Should().StartWith(Path.Combine(stick, "Data", "Winhance-FS"));
        content.SetOcrLanguage("de-DE");
        var built = await content.BuildAsync(new[] { docs }, ocr: false);
        built.Ok.Should().BeTrue(built.Error);

        File.Exists(Path.Combine(stick, "Data", "Winhance", "saved-searches.json")).Should().BeTrue();
        File.Exists(Path.Combine(stick, "Data", "Winhance-FS", "content-index.bin")).Should().BeTrue();
        File.Exists(Path.Combine(stick, "Data", "Winhance-FS", "content-index.settings.json")).Should().BeTrue();

        // 2. The whole folder is copied to another place (another PC, another drive letter) and run from there.
        var copy = Path.Combine(_dir, "copy");
        CopyFolder(stick, copy);
        AppDataPaths.ExeDirectoryOverride = copy;
        AppDataPaths.IsPortable.Should().BeTrue();

        var copiedStore = new SavedSearchStore();
        copiedStore.All.Should().ContainSingle(s => s.Query == "zebrafish" && s.Alert);
        var copiedContent = new ContentSearchService();
        copiedContent.IndexFilePath.Should().StartWith(copy);
        copiedContent.OcrLanguage.Should().Be("de-DE");
        copiedContent.SavedFolders.Should().Equal(docs);
        var hits = (await copiedContent.SearchAsync(new ContentSearchQuery("zebrafish"))).Hits;
        hits.Select(h => h.Name).Should().Equal("plan.txt");
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dir.Replace(from, to, StringComparison.OrdinalIgnoreCase));
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, file.Replace(from, to, StringComparison.OrdinalIgnoreCase));
        }
    }
}
