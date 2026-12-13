using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>2.0 (plan B13, Z4): settings files survive a power cut and a damaged file, silently.</summary>
public sealed class SettingsFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winhance-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsFileTests() => Directory.CreateDirectory(_dir);

    private string File_ => Path.Combine(_dir, "prefs.json");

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

    private static Dictionary<string, int>? Parse(string json) => JsonSerializer.Deserialize<Dictionary<string, int>>(json);

    private static string Json(int size) => JsonSerializer.Serialize(new Dictionary<string, int> { ["size"] = size });

    [Fact]
    public void Saving_Keeps_The_Previous_Copy_And_Leaves_No_Temporary_Files()
    {
        SettingsFile.Save(File_, Json(1));
        SettingsFile.Save(File_, Json(2));

        SettingsFile.Load(File_, Parse)!["size"].Should().Be(2);
        Parse(File.ReadAllText(File_ + ".bak"))!["size"].Should().Be(1);
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().BeEquivalentTo("prefs.json", "prefs.json.bak", ".settings-versions");
    }

    [Theory]
    [InlineData("{\"size\":")]          // cut off
    [InlineData("")]                    // empty after a power cut
    [InlineData("\0\0\0\0\0\0\0\0")]    // zeros where the text should be
    [InlineData("null")]                // holds no settings
    public void A_Damaged_File_Is_Set_Aside_And_The_Last_Good_Copy_Restored(string damaged)
    {
        SettingsFile.Save(File_, Json(1));
        SettingsFile.Save(File_, Json(2));
        File.WriteAllText(File_, damaged);
        var log = new Mock<ILogService>();

        var value = SettingsFile.Load(File_, Parse, log.Object);

        value!["size"].Should().Be(1, "the last good copy is used");
        File.ReadAllText(File_ + ".damaged").Should().Be(damaged, "the damaged file is kept for a look");
        Parse(File.ReadAllText(File_))!["size"].Should().Be(1, "the good copy is put back");
        log.Verify(l => l.Log(LogLevel.Warning, It.Is<string>(m => m.Contains("prefs.json") && m.Contains("last good copy")), null), Times.Once);
    }

    [Fact]
    public void A_Damaged_File_Without_A_Good_Copy_Gives_Defaults()
    {
        File.WriteAllText(File_, "{ not json");
        File.WriteAllText(File_ + ".bak", "also broken");
        var log = new Mock<ILogService>();

        SettingsFile.Load(File_, Parse, log.Object).Should().BeNull();

        File.Exists(File_).Should().BeFalse();
        File.Exists(File_ + ".damaged").Should().BeTrue();
        log.Verify(l => l.Log(LogLevel.Warning, It.Is<string>(m => m.Contains("defaults are used")), null), Times.Once);
    }

    [Fact]
    public void A_Deleted_File_Is_Not_Brought_Back_Because_Deleting_Is_How_People_Reset()
    {
        SettingsFile.Save(File_, Json(1));
        SettingsFile.Save(File_, Json(2));
        File.Delete(File_);

        SettingsFile.Load(File_, Parse).Should().BeNull();
        File.Exists(File_).Should().BeFalse();
    }

    [Fact]
    public void A_Locked_File_Is_Not_Called_Damaged()
    {
        SettingsFile.Save(File_, Json(1));
        using (new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var read = () => SettingsFile.Load(File_, Parse);
            read.Should().Throw<IOException>();
        }

        File.Exists(File_ + ".damaged").Should().BeFalse();
        SettingsFile.Load(File_, Parse)!["size"].Should().Be(1);
    }

    [Fact]
    public void Temporary_Files_Of_Saves_That_Never_Finished_Are_Removed_When_Old()
    {
        SettingsFile.Save(File_, Json(1));
        var old = File_ + ".4242-1.tmp";
        var fresh = File_ + ".4242-2.tmp";
        File.WriteAllText(old, "half");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-5));
        File.WriteAllText(fresh, "another window is saving");

        SettingsFile.Load(File_, Parse);

        File.Exists(old).Should().BeFalse();
        File.Exists(fresh).Should().BeTrue();
    }

    [Fact]
    public void Saved_Searches_Come_Back_From_The_Last_Good_Copy()
    {
        var file = Path.Combine(_dir, "saved-searches.json");
        var store = new SavedSearchStore(file);
        store.Add("ext:pdf invoice").Should().BeTrue();
        store.Add("size:>1GB", "Big files").Should().BeTrue();
        File.WriteAllText(file, "[{\"name\":\"Big");

        var reopened = new SavedSearchStore(file);

        reopened.All.Select(s => s.Query).Should().Equal("ext:pdf invoice");
        File.Exists(file + ".damaged").Should().BeTrue();
    }

    [Fact]
    public void An_Upgrade_Keeps_The_Older_Versions_File_Before_Changing_It()
    {
        var was = SettingsFile.AppVersion;
        try
        {
            SettingsFile.AppVersion = "1.9.0";
            SettingsFile.Save(File_, Json(1));
            SettingsFile.Save(File_, Json(2));
            File.Exists(File_ + ".before-1.9.0").Should().BeFalse("the same version changing its own file keeps no copy");

            SettingsFile.AppVersion = "2.0.0";
            SettingsFile.Save(File_, Json(3));
            SettingsFile.Save(File_, Json(4));
            Parse(File.ReadAllText(File_ + ".before-2.0.0"))!["size"].Should().Be(2, "the file as 1.9.0 left it, kept once");
            SettingsFile.Load(File_, Parse)!["size"].Should().Be(4);

            // A file from before these notes (no entry) counts as written by an older version.
            var other = Path.Combine(_dir, "old.json");
            File.WriteAllText(other, Json(7));
            SettingsFile.Save(other, Json(8));
            Parse(File.ReadAllText(other + ".before-2.0.0"))!["size"].Should().Be(7);
        }
        finally
        {
            SettingsFile.AppVersion = was;
        }
    }

    [Fact]
    public void Many_Saves_Of_A_New_File_At_Once_All_Succeed_And_One_Copy_Wins()
    {
        // First start: adding the default favorites saves the file several times at once (seen in CI: "Cannot create
        // a file when that file already exists").
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        System.Threading.Tasks.Parallel.For(0, 32, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 16 }, n =>
        {
            try
            {
                SettingsFile.Save(File_, Json(n));
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        errors.Should().BeEmpty();
        Parse(File.ReadAllText(File_))!["size"].Should().BeInRange(0, 31);
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty();
    }
}
