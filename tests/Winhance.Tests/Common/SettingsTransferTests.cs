using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// Plan D14: Winhance-FS settings export and import. Every test uses its own files in a temporary folder; the
/// user's real settings are never read or written.
/// </summary>
public sealed class SettingsTransferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-settings-" + Guid.NewGuid().ToString("N")[..10]);

    public SettingsTransferTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private IReadOnlyList<SettingsItem> Items(string pc) => new[]
    {
        new SettingsItem("automatic-features", "Automatic features", Path.Combine(_dir, pc, "Winhance", "automatic-features.json")),
        new SettingsItem("saved-searches", "Saved searches and their alerts", Path.Combine(_dir, pc, "Winhance", "saved-searches.json")),
        new SettingsItem("content-search", "Search inside files", Path.Combine(_dir, pc, "Winhance-FS", "content-index.settings.json")),
        new SettingsItem("update-check", "Check for updates at start", Path.Combine(_dir, pc, "Winhance", "update-check.json")),
    };

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private const string Features = """{"Version":1,"Features":{"tray-icon":{"On":false},"space-watch":{"On":true}}}""";
    private const string Searches = """[{"Name":"Taxes","Query":"invoice 2026","Alert":true}]""";
    private const string Content = """{"ocrLanguage":"de-DE","folders":["C:\\Work","D:\\Photos"]}""";

    [Fact]
    public void The_Default_Items_Cover_The_Settings_The_Plan_Names_And_No_Index()
    {
        var items = SettingsTransferService.DefaultItems();
        items.Select(i => i.Id).Should().Contain(new[]
        {
            "automatic-features", "notices", "saved-searches", "watch-rules", "autopilot", "content-search", "update-check",
        });
        items.Select(i => i.Id).Should().OnlyHaveUniqueItems();
        items.Should().OnlyContain(i => i.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase), "indexes (.bin) and catalogs are never exported");
    }

    [Fact]
    public async Task Export_Then_Import_Round_Trips_And_Asks_Before_Writing()
    {
        var a = Items("pc-a");
        Write(a[0].Path, Features);
        Write(a[1].Path, Searches);
        Write(a[2].Path, Content);
        // a[3] (update check) was never changed on PC A: no file, so it is not exported

        var service = new SettingsTransferService(a);
        var file = Path.Combine(_dir, "mine" + ISettingsTransferService.Extension);
        var exported = await service.ExportAsync(file);
        exported.Ok.Should().BeTrue(exported.Message);
        exported.Items.Should().Be(3);
        using (var zip = ZipFile.OpenRead(file))
        {
            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(
                "manifest.json", "items/automatic-features.json", "items/saved-searches.json", "items/content-search.json");
        }

        // On PC A the settings change after the export: one replaced, one removed, one kept.
        Write(a[0].Path, """{"Version":1,"Features":{"tray-icon":{"On":true},"space-watch":{"On":true}}}""");
        File.Delete(a[1].Path);

        var plan = await service.PreviewImportAsync(file);
        plan.Error.Should().BeNull();
        plan.HasChanges.Should().BeTrue();
        plan.ExportedUtc.Should().NotBeNull();
        plan.Changes.Single(c => c.Id == "automatic-features").Kind.Should().Be(SettingsChangeKind.Replaced);
        plan.Changes.Single(c => c.Id == "automatic-features").Details.Should().ContainSingle().Which.Should().StartWith("Features:");
        plan.Changes.Single(c => c.Id == "saved-searches").Kind.Should().Be(SettingsChangeKind.Added);
        plan.Changes.Single(c => c.Id == "content-search").Kind.Should().Be(SettingsChangeKind.Unchanged);
        plan.Describe().Should().Contain("Automatic features: replaced").And.Contain("Saved searches and their alerts: added").And.Contain("1 other item(s) are the same");

        // The preview wrote nothing.
        File.Exists(a[1].Path).Should().BeFalse();
        File.ReadAllText(a[0].Path).Should().Contain("\"tray-icon\":{\"On\":true}");

        var imported = await service.ImportAsync(plan);
        imported.Ok.Should().BeTrue(imported.Message);
        imported.Items.Should().Be(2);
        File.ReadAllText(a[0].Path).Should().Be(Features);
        File.ReadAllText(a[1].Path).Should().Be(Searches);
        File.ReadAllText(a[2].Path).Should().Be(Content);
        File.Exists(a[3].Path).Should().BeFalse("an item not in the file is left alone");
        File.ReadAllText(a[0].Path + SettingsTransferService.BeforeImportSuffix).Should().Contain("\"tray-icon\":{\"On\":true}", "the replaced file is kept");

        // On another PC (or a portable copy) with nothing yet, everything is added as it was exported.
        var b = Items("pc-b");
        var other = new SettingsTransferService(b);
        var planB = await other.PreviewImportAsync(file);
        planB.Changes.Should().OnlyContain(c => c.Kind == SettingsChangeKind.Added);
        (await other.ImportAsync(planB)).Ok.Should().BeTrue();
        File.ReadAllText(b[0].Path).Should().Be(Features);
        File.ReadAllText(b[1].Path).Should().Be(Searches);
        File.ReadAllText(b[2].Path).Should().Be(Content);

        // Importing the same file again changes nothing.
        (await other.PreviewImportAsync(file)).HasChanges.Should().BeFalse();
    }

    [Fact]
    public async Task A_File_That_Is_Not_A_Settings_Export_Or_Is_Damaged_Is_Refused_Before_Anything_Is_Written()
    {
        var a = Items("pc-c");
        var service = new SettingsTransferService(a);

        var notZip = Path.Combine(_dir, "notes.winhance-fs-settings");
        File.WriteAllText(notZip, "hello");
        (await service.PreviewImportAsync(notZip)).Error.Should().NotBeNull();

        var wrongFormat = Path.Combine(_dir, "other.winhance-fs-settings");
        using (var zip = ZipFile.Open(wrongFormat, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write("""{"format":"something-else","version":1}""");
        }

        (await service.PreviewImportAsync(wrongFormat)).Error.Should().Contain("not a Winhance-FS settings file");

        var damaged = Path.Combine(_dir, "damaged.winhance-fs-settings");
        using (var zip = ZipFile.Open(damaged, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            {
                w.Write("""{"format":"winhance-fs-settings","version":1}""");
            }

            using var d = new StreamWriter(zip.CreateEntry("items/saved-searches.json").Open());
            d.Write("{ not json");
        }

        var plan = await service.PreviewImportAsync(damaged);
        plan.Error.Should().Contain("damaged");
        (await service.ImportAsync(plan)).Ok.Should().BeFalse();
        a.Should().OnlyContain(i => !File.Exists(i.Path), "nothing was written");

        var newer = Path.Combine(_dir, "newer.winhance-fs-settings");
        using (var zip = ZipFile.Open(newer, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write("""{"format":"winhance-fs-settings","version":99}""");
        }

        (await service.PreviewImportAsync(newer)).Error.Should().Contain("newer Winhance-FS");
    }

    [Fact]
    public async Task The_Settings_Page_Shows_What_Changes_And_Imports_Only_When_The_User_Agrees()
    {
        var a = Items("pc-d");
        Write(a[1].Path, Searches);
        var service = new SettingsTransferService(a);
        var file = Path.Combine(_dir, "page" + ISettingsTransferService.Extension);
        var loc = new Mock<ILocalizationService>();
        loc.Setup(l => l.GetString(It.IsAny<string>())).Returns((string k) => k);
        loc.SetupGet(l => l.CurrentLanguage).Returns("en");
        var page = new WinhanceSettingsViewModel(loc.Object, Mock.Of<IWindowManagementService>(), Mock.Of<IConfigurationService>(),
            Mock.Of<IUserPreferencesService>(), Mock.Of<IDialogService>(), settingsTransfer: service);
        page.HasSettingsTransfer.Should().BeTrue();
        page.DataFolderText.Should().NotBeNullOrEmpty();

        page.PickExportFile = () => file;
        await page.ExportFsSettingsAsync();
        page.SettingsTransferStatus.Should().StartWith("Exported 1 setting item(s)");

        File.Delete(a[1].Path);
        string? asked = null;
        page.PickImportFile = () => file;
        page.ConfirmImport = (_, message) =>
        {
            asked = message;
            return false;
        };
        await page.ImportFsSettingsAsync();
        asked.Should().Contain("Saved searches and their alerts: added");
        page.SettingsTransferStatus.Should().Contain("nothing was changed");
        File.Exists(a[1].Path).Should().BeFalse("the user said no");

        page.ConfirmImport = (_, _) => true;
        await page.ImportFsSettingsAsync();
        File.ReadAllText(a[1].Path).Should().Be(Searches);
        page.SettingsTransferStatus.Should().Contain("Restart Winhance-FS");
    }
}
