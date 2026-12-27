using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Paths;

/// <summary>
/// Agent contract WF-16, WF-17, WF-18, WF-46. A made-up drive was at Q: and is now at the test PC's own letter, so that
/// real files in a temporary folder can be "at the new place". The apps' files are in a made-up home in that folder; the
/// registry, the Task Scheduler and running programs are a fake.
/// </summary>
public sealed class PathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-paths-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDrives _drives = new();
    private readonly FakeSources _sources;
    private readonly VolumeIdentityService _volumes;
    private readonly RepairPlanStore _plans;
    private readonly PathAudit _audit;
    private readonly RepairQueue _queue;
    private readonly string _game;

    public PathsTests()
    {
        _sources = new FakeSources(Path.Combine(_root, "home"));
        _volumes = new VolumeIdentityService(_drives, new VolumeIdentityStore(Path.Combine(_root, "library")));
        _plans = new RepairPlanStore(Path.Combine(_root, "plans"));
        _audit = new PathAudit(_volumes, _sources, _plans);
        _queue = new RepairQueue(_plans, _volumes, Path.Combine(_root, "repairs"));
        _game = Folder("Work", "Game");
        File.WriteAllText(Path.Combine(_game, "project.godot"), "config/name=\"Harbor\"\n");

        // The project's drive was at Q:, then came back at this PC's letter while Media B took Q:.
        _drives.Set(A(@"Q:\"));
        _volumes.Current();
        _drives.Set(A(Home), B(@"Q:\"));
    }

    private string Home => Path.GetPathRoot(_root)!;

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

    private static VolumeObservation A(string at) => Drive(at, "gpt:aaaaaaaa11112222333344445555aaaa", "A1B2-C3D4", "Media A");

    private static VolumeObservation B(string at) => Drive(at, "gpt:bbbbbbbb11112222333344445555bbbb", "0B0B-1234", "Media B");

    private static VolumeObservation Drive(string at, string partition, string serial, string label) => new(at)
    {
        PartitionId = partition,
        PartitionLength = 1_000_000,
        Serial = serial,
        Label = label,
        VolumeName = $@"\\?\Volume{{{partition}}}\",
        TotalBytes = 999_999,
        IsExternal = true,
    };

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts.Prepend(_root).ToArray())).FullName;

    /// <summary>A path as it was when the drive was at Q:.</summary>
    private static string Old(string path) => "Q" + path[1..];

    private static string Json(string text) => text.Replace(@"\", @"\\", StringComparison.Ordinal);

    private static string Slashes(string text) => text.Replace('\\', '/');

    private static string Address(string path) => "file:///" + char.ToLowerInvariant(path[0]) + "%3A" + Slashes(path[2..]);

    private string Put(string file, string text, Encoding? encoding = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, (encoding ?? new UTF8Encoding(false)) is var e ? e.GetPreamble().Concat(e.GetBytes(text)).ToArray() : Array.Empty<byte>());
        return file;
    }

    private string InAppData(params string[] parts) => Path.Combine(parts.Prepend(_sources.AppData).ToArray());

    private async Task<PathAuditReport> Audit(KnownProject project) => (await _audit.AuditAsync(project.Id))!;

    private PatchRefsOperation Operation() => new(_volumes, _sources);

    private async Task Run(RepairPlan plan, bool undo = false)
    {
        foreach (var step in undo ? plan.Steps.Reverse() : plan.Steps)
        {
            var result = undo ? await Operation().UndoAsync(plan, step, RepairStepResult.Done, default) : await Operation().RunAsync(plan, step, default);
            result.Problem.Should().BeNull();
        }
    }

    // ---- WF-16

    [Fact]
    public async Task A_Nightly_Backup_To_A_Letter_Another_Drive_Has_Now_Is_Reported_Before_It_Runs()
    {
        var project = _volumes.Pin(_game);
        var script = Put(Path.Combine(_root, "scripts", "backup.cmd"), "@echo off\r\nrem copies to Q:\\Old notes\r\nrobocopy C:\\Data \"Q:\\Nightly Copies\\Game\" /MIR\r\n");
        _sources.AllTasks.Add(Task("Nightly backup", "robocopy.exe", @"""C:\Data"" Q:\Backups /MIR /LOG:Q:\Logs\n.txt", new DateTime(2027, 1, 2, 2, 0, 0)));
        _sources.AllTasks.Add(Task("Scripted backup", script, string.Empty, null));
        _sources.AllTasks.Add(Task("Turned off", "robocopy.exe", @"C:\Data Q:\Backups", null, enabled: false));
        _sources.AllTasks.Add(Task("Elsewhere", "robocopy.exe", @"C:\Data E:\Backups", null));

        var report = await Audit(project);

        var tasks = report.Broken.Where(b => b.Source == "scheduled_task").ToList();
        tasks.Select(t => (t.Place, t.Before)).Should().BeEquivalentTo(new[]
        {
            ("Nightly backup", @"Q:\Backups"), ("Nightly backup", @"Q:\Logs\n.txt"), ("Scripted backup", @"Q:\Nightly Copies\Game"),
        });
        tasks.Should().OnlyContain(t => t.State == "held_by_other_drive" && t.After == null && t.Problem.Contains("Media B") && t.Problem.Contains("Media A"));
        tasks[0].Problem.Should().Contain("2027-01-02 02:00");
        tasks[0].WhyNoFix.Should().Contain(PathMoves.Trim(Home) + @"\Backups");
        report.Steps.Should().BeEmpty("tasks are only read");
        report.Affected.Should().ContainSingle(p => p.ProjectId == project.Id);
    }

    [Fact]
    public async Task Tasks_Windows_Keeps_From_A_Normal_User_Are_Never_An_All_Clear()
    {
        var project = _volumes.Pin(_game);
        (await Audit(project)).IsAllClear.Should().BeTrue();

        // Without administrator rights Windows leaves out a nightly backup that runs as SYSTEM, and gives no error.
        _sources.SeesAllTasks = false;
        var report = await Audit(project);

        report.Broken.Should().BeEmpty();
        report.NotChecked.Should().ContainSingle(n => n.Contains("administrator"));
        report.IsAllClear.Should().BeFalse();
        var page = new PathsViewModel(_volumes, _audit, _queue);
        await page.LoadCommand.ExecuteAsync(null);
        await page.CheckCommand.ExecuteAsync(null);
        page.Status.Should().Contain("not everything");
        page.Groups.Should().ContainSingle(g => g.Rows.Single().Title == report.NotChecked[0]);
    }

    [Fact]
    public async Task Old_Folders_Are_Found_In_Every_Place_That_Is_Looked_At_And_Nowhere_Else()
    {
        var old = Old(_game);
        Put(InAppData("UnityHub", "projects-v1.json"), $$$"""{"data":{"{{{Json(old)}}}":{"path":"{{{Json(old)}}}"}} }""");
        Put(InAppData("Godot", "projects.cfg"), $"[{Slashes(old)}]\n\nfavorite=false\n");
        Put(InAppData("Godot", "editor_settings-4.5.tres"), $"[resource]\nfilesystem/directories/default_project_path = \"{Slashes(old)}\"\n");
        Put(Path.Combine(_sources.LocalAppData, "UnrealEngine", "5.6", "Saved", "Config", "WindowsEditor", "EditorSettings.ini"), $"[/Script/UnrealEd.EditorSettings]\r\nRecentlyOpenedProjectFiles=(ProjectName=\"{Slashes(old)}/Game.uproject\",LastOpenTime=2026.1.1)\r\n");
        Put(InAppData("Code", "User", "globalStorage", "storage.json"), $$$"""{"backupWorkspaces":{"folders":[{"folderUri":"{{{Address(old)}}}"}]}}""");
        Table(InAppData("Code", "User", "globalStorage", "state.vscdb"), "CREATE TABLE ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)",
            $$$"""INSERT INTO ItemTable VALUES ('history.recentlyOpenedPathsList','{"entries":[{"folderUri":"{{{Address(old)}}}"}]}'),('other','{{{Address(old)}}}')""");
        Put(InAppData("JetBrains", "Rider2026.1", "options", "recentSolutions.xml"), $"<application><entry key=\"{Slashes(old)}/Game.sln\" /></application>");
        Put(InAppData("Claude", "claude_desktop_config.json"), $$$"""{"mcpServers":{"x":{"args":["--root={{{Json(old)}}}","--key=secret"]}} }""");
        Put(Path.Combine(_game, ".vscode", "launch.json"), $$$"""{ /* run */ "program": "{{{Json(old)}}}\\game.exe", "command": "copy {{{Json(old)}}} C:\\x", }""");
        Put(Path.Combine(_sources.UserProfile, "unlisted.json"), $$$"""{"path":"{{{Json(old)}}}"}""");
        Put(Path.Combine(_sources.UserProfile, "Desktop", "Game.lnk"), "L\0\0\0" + old + "\\Game.exe\0", Encoding.Latin1);
        var data = Encoding.UTF8.GetBytes(Slashes(old) + "\0");
        _sources.History.Add(new UnityHistoryValue("RecentlyUsedProjectPaths-0_h1", "REG_BINARY", data));

        var report = await Audit(_volumes.Pin(_game));

        report.NotChecked.Should().BeEmpty();
        report.Broken.Where(b => b.After != null).Select(b => (b.Source, Path.GetFileName(b.Place))).Should().BeEquivalentTo(new[]
        {
            ("unity_hub", "projects-v1.json"), ("unity_hub", "projects-v1.json"), ("godot", "projects.cfg"), ("godot", "editor_settings-4.5.tres"),
            ("unreal", "EditorSettings.ini"), ("vscode", "storage.json"), ("vscode", "state.vscdb"), ("rider", "recentSolutions.xml"),
            ("tool_settings", "claude_desktop_config.json"), ("project_file", "launch.json"),
        });
        report.Broken.Where(b => b.After == null).Select(b => b.Source).Should().BeEquivalentTo("project_file", "shortcut", "unity_history");
        report.Broken.Should().OnlyContain(b => b.State == "held_by_other_drive");
        report.Broken.Where(b => b.After == null).Should().OnlyContain(b => b.WhyNoFix != null);
        report.Broken.Single(b => b.Source == "vscode" && b.Place.EndsWith("storage.json")).After.Should().Be(Address(_game)["file:///".Length..], "the way it was written stays");
        JsonSerializer.Serialize(report).Should().NotContain("secret", "only the old folder of a value is told");

        // The registry list is told with its type and the bytes after the text; nothing is proposed for it.
        report.Broken.Single(b => b.Source == "unity_history").Field.Should().Contain("REG_BINARY, bytes after the text: 1");
        report.Broken.Select(b => b.Id).Should().OnlyHaveUniqueItems();
        (await Audit(_volumes.Current().Projects.Single())).Broken.Select(b => b.Id).Should().Equal(report.Broken.Select(b => b.Id), "a place keeps its id");
    }

    [Fact]
    public async Task A_Longer_Name_Another_Pinned_Project_And_An_Unplugged_Drive_Are_Not_Called_Moved()
    {
        var old = Old(_game);
        var file = InAppData("Cursor", "User", "settings.json");
        Put(file, $$$"""{"a":"{{{Json(old)}}} 2","b":"{{{Json(old)}}}-old","c":"{{{Json(old)}}}2\\x"}""");
        var project = _volumes.Pin(_game);
        (await Audit(project)).Broken.Should().BeEmpty("those are other folders");

        // Media B has a pinned project at the very same path: which one is meant is not known.
        Put(file, $$$"""{"a":"{{{Json(old)}}}"}""");
        _drives.Set(B(Home));
        var other = _volumes.Pin(_game, "Other game");
        _drives.Set(A(Home), B(@"Q:\"));
        var report = await Audit(project);
        report.Broken.Should().ContainSingle(b => b.State == "uncertain" && b.After == null && b.WhyNoFix!.Contains("Other game"));
        report.Steps.Should().BeEmpty();

        // The two drives take turns in one enclosure. Media B is unplugged now, but it had the letter last.
        _drives.Set(A(Home));
        _sources.AllTasks.Add(Task("Nightly backup", "robocopy.exe", @"C:\Data Q:\Backups", null));
        report = await Audit(project);
        report.Broken.Should().HaveCount(2).And.OnlyContain(b => b.State == "uncertain" && b.After == null);
        report.Broken.Single(b => b.Source == "vscode").WhyNoFix.Should().Contain("Other game").And.Contain("Media B");
        report.Broken.Single(b => b.Source == "scheduled_task").WhyNoFix.Should().Contain("Media B was at Q: when it was last connected");
        report.Steps.Should().BeEmpty();
        _sources.AllTasks.Clear();
        _volumes.Unpin(other.Id);

        // A drive Winhance does not know (a network drive) has the letter, and that folder too.
        PathMoves.Of(_volumes.Locate(project.Id)!, Array.Empty<ProjectLocation>(), _volumes.Current(), _ => true)
            .Should().ContainSingle(m => m.Old == old && m.New == null && m.State == "uncertain" && m.WhyNoFix!.Contains("not certain"));
        PathMoves.Of(_volumes.Locate(project.Id)!, Array.Empty<ProjectLocation>(), _volumes.Current(), _ => false)
            .Should().ContainSingle(m => m.Old == old && m.New == _game && m.State == "moved");

        // Its drive is just unplugged: its last letter is right again when it comes back, an older one is not.
        _drives.Set();
        Put(file, $$$"""{"now":"{{{Json(_game)}}}","before":"{{{Json(old)}}}"}""");
        report = await Audit(project);
        report.State.Should().Be(ProjectState.Offline);
        report.Broken.Should().ContainSingle(b => b.Before == old && b.State == "offline" && b.WhyNoFix!.Contains("not connected"));
    }

    [Fact]
    public async Task A_Project_Pinned_Again_After_Its_Folder_Moved_Is_The_New_Place_Of_The_Old_One()
    {
        var before = _volumes.Pin(_game);
        var link = Path.Combine(_sources.UserProfile, "game-link");
        Directory.CreateDirectory(_sources.UserProfile);
        Junction(link, _game);
        var moved = Path.Combine(_root, "Projects", "Harbor & Co");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(_game, moved);
        var project = _volumes.Pin(moved);
        var rider = Put(InAppData("JetBrains", "Rider2026.1", "options", "recentSolutions.xml"), $"<application><entry key=\"{Slashes(_game)}/Game.sln\" /></application>");

        var report = await Audit(project);
        report.Broken.Should().HaveCount(2).And.OnlyContain(b => b.State == "moved" && b.Problem.Contains(moved));
        report.Broken.Single(b => b.Source == "rider").After.Should().Be(Slashes(moved));
        report.Broken.Single(b => b.Source == "link").Should().Match<BrokenPath>(b => b.Place == link && b.Before == _game && b.After == null, "a link is made again, not edited");
        await Run(_audit.Propose(report)!);

        File.ReadAllText(rider).Should().Be($"<application><entry key=\"{Slashes(moved).Replace("&", "&amp;")}/Game.sln\" /></application>");
        _volumes.Locate(before.Id)!.State.Should().Be(ProjectState.Missing);
        Directory.Delete(link); // it leads nowhere, which the clean-up would trip over
    }

    [Fact]
    public async Task A_Drive_That_Leaves_During_The_Check_Stops_It_And_So_Does_The_User()
    {
        var project = _volumes.Pin(_game);
        _sources.WhenAskedForTasks = () => _drives.Set(B(@"Q:\"));
        await _audit.Invoking(a => a.AuditAsync(project.Id)).Should().ThrowAsync<DriveNotFoundException>();

        _sources.WhenAskedForTasks = null;
        _drives.Set(A(Home), B(@"Q:\"));
        await _audit.Invoking(a => a.AuditAsync(project.Id, null, new CancellationToken(true))).Should().ThrowAsync<OperationCanceledException>();
        (await _audit.AuditAsync("prj-none")).Should().BeNull();
    }

    // ---- WF-17

    public static TheoryData<string, string, string, int> Files() => new()
    {
        // What it holds: {J} the old folder in JSON, {S} with slashes, {A} as an address, {N} JSON inside a JSON string.
        { "Cursor/User/settings.json", "utf8-bom", "{\r\n\t// my notes on {S}\r\n  \"b\": 1.50, \"a\" : [ \"{J}\\\\src\", true, null, ],\r\n  \"b2\": \"\\u00e9\\/{J2}\", \"nested\": \"{N}\",\r\n}\r\n\0\0", 2 },
        { "Cursor/User/settings.json", "utf16", "{\"path\":\"{J}\",\"Größe\":\"日本\"}\n\n", 1 },
        { "Code/User/globalStorage/storage.json", "utf8", "{\"workspaces\":{\"{A}\":\"__default__\",\"{A}2\":\"x\"},\"n\":1e3}", 1 },
        { "Godot/projects.cfg", "utf8", "; list\r\n[{S}]\r\n\r\nfavorite=true\r\n\r\n[{S} 2]\nfavorite=false", 1 },
        { "Godot/editor_settings-4.5.tres", "latin1", "[resource]\nname = \"caf\u00e9\"\npath = \"{S}\"\n", 1 },
        { "JetBrains/Rider2026.1/options/recentSolutions.xml", "utf8", "<?xml version=\"1.0\"?>\r\n<a>\r\n  <!-- {S} -->\r\n  <entry\tkey='{S}/a &amp; b.sln' other=\"&#x41;\"/>\r\n  <v>{S}</v>\r\n</a>\r\n\r\n", 2 },
    };

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Only_Exact_Matches_Change_And_Undo_Gives_Every_Byte_Back(string name, string encoding, string template, int edits)
    {
        var project = _volumes.Pin(_game);
        string Fill(string folder) => template
            .Replace("{N}", $"{{\"last\":\"{Json(folder)}\",\"n\":1}}".Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace("{J2}", Json(Old(_game)) + " is old", StringComparison.Ordinal)
            .Replace("{J}", Json(folder), StringComparison.Ordinal).Replace("{S}", Slashes(folder), StringComparison.Ordinal).Replace("{A}", Address(folder), StringComparison.Ordinal);
        var kind = encoding switch { "utf8-bom" => new UTF8Encoding(true), "utf16" => Encoding.Unicode, "latin1" => Encoding.Latin1, _ => new UTF8Encoding(false) };
        var file = Put(InAppData(name.Split('/')), Fill(Old(_game)), kind);
        var before = File.ReadAllBytes(file);

        var report = await Audit(project);
        report.NotChecked.Should().BeEmpty();
        report.Broken.Count(b => b.After != null).Should().Be(edits);
        var plan = _audit.Propose(report)!;
        var step = plan.Steps.Should().ContainSingle().Subject;
        step.Before.Should().NotBe(step.After);
        Operation().Check(plan, step).Should().BeNull();
        var done = await Operation().RunAsync(plan, step, default);
        done.Problem.Should().BeNull();

        // Byte for byte the same file, but for the letter of each exact match.
        var after = File.ReadAllBytes(file);
        after.Should().HaveSameCount(before);
        after.Where((b, i) => b != before[i]).Should().HaveCount(edits).And.OnlyContain(b => char.ToUpperInvariant((char)b) == Home[0]);
        (await Audit(project)).Broken.Should().NotContain(b => b.After != null);
        (await Operation().RunAsync(plan, step, default)).Ok.Should().BeTrue("a second run finds it done");
        File.ReadAllBytes(file).Should().Equal(after);

        (await Operation().UndoAsync(plan, step, done, default)).Problem.Should().BeNull();
        File.ReadAllBytes(file).Should().Equal(before);
        Directory.GetFiles(Path.GetDirectoryName(file)!).Should().ContainSingle("nothing is left beside it");
    }

    [Fact]
    public async Task A_Name_That_Goes_On_With_A_Mark_Is_Another_Folder()
    {
        _volumes.Pin(_game);
        Directory.CreateDirectory(Path.Combine(_root, "Projects"));
        var moved = Path.Combine(_root, "Projects", "Harbor");
        Directory.Move(_game, moved);
        var others = new[]
        {
            _game + @"'s assets\rock.png", _game + @", old copy\rock.png", _game + @";2\rock.png", _game + "#2", _game + ") b", _game + "] b", _game + "`b",
            $"--art={_game}, old copy", $"\"{_game}'s assets\"", $"'{_game}'s assets'", $"({_game}; old copy)", Address(_game) + "'s%20assets/rock.png",
        };
        var own = new Func<string, string>[]
        {
            f => f, f => f + @"\rock.png", f => "--art=" + f, f => $"'{f}'", f => $"open({f})", f => $"[{f}]", f => $"\"{f}\", x", f => $"{f};C:\\Tools", f => $"C:\\Tools;{f};D:\\x",
            f => Address(f) + "#L1", f => $"'{Address(f)}'",
        };
        string Text(string folder) => JsonSerializer.Serialize(others.Concat(own.Select(o => o(folder))));
        var file = Put(InAppData("Cursor", "User", "settings.json"), Text(_game));

        var report = await Audit(_volumes.Pin(moved));
        report.Broken.Where(b => b.After == null).Select(b => b.Field).Should().Equal(others.Select((_, i) => "/" + i));
        report.Broken.Where(b => b.After == null).Should().OnlyContain(b => b.WhyNoFix!.Contains("longer text"));
        await Run(_audit.Propose(report)!);

        JsonSerializer.Deserialize<string[]>(File.ReadAllText(file)).Should().Equal(JsonSerializer.Deserialize<string[]>(Text(moved)));
    }

    [Fact]
    public async Task A_Settings_Folder_That_Is_A_Link_To_Another_Place_Is_Told_And_Never_Written()
    {
        var project = _volumes.Pin(_game);
        var settings = Path.Combine(_game, ".vscode");
        Put(Path.Combine(settings, "settings.json"), $$$"""{"cwd":"{{{Json(Old(_game))}}}"}""");
        var plan = _audit.Propose(await Audit(project))!;

        // The same settings, but now shared with others through a junction.
        var shared = Path.Combine(Folder("Elsewhere"), "shared settings");
        Directory.Move(settings, shared);
        Junction(settings, shared);
        Operation().Check(plan, plan.Steps[0]).Should().Contain("link").And.Contain("shared settings");
        (await Operation().RunAsync(plan, plan.Steps[0], default)).Ok.Should().BeFalse();
        (await Operation().UndoAsync(plan, plan.Steps[0], RepairStepResult.Done, default)).Ok.Should().BeFalse();

        var report = await Audit(project);
        report.Broken.Should().ContainSingle(b => b.Source == "project_file" && b.After == null && b.WhyNoFix!.Contains("shared settings"));
        report.Steps.Should().BeEmpty();
        File.ReadAllText(Path.Combine(shared, "settings.json")).Should().Contain("Q:");
        Directory.Delete(settings); // the link only; left behind, it would trip the clean-up
    }

    [Theory]
    [InlineData("settings.json", false)]
    [InlineData("settings.json", true)]
    [InlineData("Game.code-workspace", false)] // found by its ending
    [InlineData("Game.code-workspace", true)]
    [InlineData("project.godot", false)] // what the project is recognised by
    [InlineData("project.godot", true)]
    public async Task A_Write_That_Was_Cut_Short_Can_Be_Continued_And_Undone(string name, bool undo)
    {
        var folder = name == "settings.json" ? InAppData("Cursor", "User") : _game;
        var file = Put(Path.Combine(folder, name), name == "project.godot"
            ? $"config/name=\"Harbor\"\nart=\"{Slashes(Old(_game))}/art\"\n"
            : $$$"""{"folders":[{"path":"{{{Json(Old(_game))}}}"}]}""");
        var before = File.ReadAllText(file);
        var project = _volumes.Pin(_game);
        var plan = _audit.Propose(await Audit(project))!;

        // The power went while Windows swapped the two files: the settings are only there under another name.
        File.Move(file, file + ".winhance-old");
        File.WriteAllText(file + ".winhance-new", "{\"fol");

        Operation().Check(plan, plan.Steps[0]).Should().BeNull("only then does the Repairs page offer to go on");
        Directory.GetFiles(folder, name + "*").Should().HaveCount(2, "a check changes nothing");
        (await Audit(project)).IsAllClear.Should().BeFalse("the file is not overlooked");
        await Run(plan, undo);

        File.ReadAllText(file).Should().Be(undo ? before : before.Replace("Q:", Home[..2]));
        Directory.GetFiles(folder, "*.winhance-*").Should().BeEmpty();
        _volumes.Locate(project.Id)!.State.Should().Be(ProjectState.Ready);
    }

    [Fact]
    public async Task A_Crash_Between_Files_Is_Taken_Back_And_Settings_Changed_Since_Survive()
    {
        var project = _volumes.Pin(_game);
        var first = Put(InAppData("Cursor", "User", "mcp.json"), $$$"""{"cwd":"{{{Json(Old(_game))}}}","theme":"dark"}""");
        var second = Put(InAppData("Cursor", "User", "settings.json"), $$$"""{"cwd":"{{{Json(Old(_game))}}}"}""");
        var (one, two) = (File.ReadAllText(first), File.ReadAllText(second));
        var plan = _plans.Load(_audit.Propose(await Audit(project))!.Id)!;
        plan.Steps.Should().HaveCount(2);
        var step = plan.Steps.Single(s => s.Target == first);
        var other = plan.Steps.Single(s => s.Target == second);

        // The app changes another setting before the fix runs; then the PC goes down after the first file, with a half
        // written second one, before anything was noted.
        File.WriteAllText(first, one.Replace("dark", "light"));
        (await Operation().RunAsync(plan, step, default)).Ok.Should().BeTrue();
        File.ReadAllText(first).Should().Be($$$"""{"cwd":"{{{Json(_game)}}}","theme":"light"}""");
        File.Move(second, second + ".winhance-old");
        File.WriteAllText(second + ".winhance-new", "{\"cw");

        (await Operation().UndoAsync(plan, other, RepairStepResult.Done, default)).Problem.Should().BeNull();
        File.ReadAllText(second).Should().Be(two, "the whole old file is back");
        File.WriteAllText(first, File.ReadAllText(first).Replace("light", "blue"));
        (await Operation().UndoAsync(plan, step, RepairStepResult.Done, default)).Problem.Should().BeNull();
        File.ReadAllText(first).Should().Be(one.Replace("dark", "blue"));
        Directory.GetFiles(Path.GetDirectoryName(first)!).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_File_That_Is_Open_Changed_Or_Not_Of_The_Plan_Is_Left_Alone()
    {
        var project = _volumes.Pin(_game);
        var file = Put(InAppData("UnityHub", "projects-v1.json"), $$$"""{"data":{"{{{Json(Old(_game))}}}":{"path":"{{{Json(Old(_game))}}}"}} }""");
        var before = File.ReadAllText(file);
        var plan = _audit.Propose(await Audit(project))!;
        var step = plan.Steps.Single();
        async Task Refused(RepairPlan p, RepairStep s, string why)
        {
            Operation().Check(p, s).Should().Contain(why);
            (await Operation().RunAsync(p, s, default)).Problem.Should().Contain(why);
            File.ReadAllText(file).Should().Be(before);
        }

        _sources.Running.Add("Unity Hub");
        await Refused(plan, step, "Close Unity Hub");
        _sources.Running.Clear();
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Operation().Check(plan, step).Should().Contain("open in another program");
        }

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            (await Operation().RunAsync(plan, step, default)).Problem.Should().Contain("open in another program");
        }

        // A plan that says something else than the audit would.
        RepairStep With(string key, string value) => step with { Data = new Dictionary<string, string>(step.Data) { [key] = value } };
        var elsewhere = Put(Path.Combine(_root, "private.json"), before);
        await Refused(plan, With("file", elsewhere), "not one of the files");
        await Refused(plan, With("edits", step.Data["edits"].Replace(JsonSerializer.Serialize(_game)[1..^1], JsonSerializer.Serialize(Home + "Evil")[1..^1])), "not as it was");
        await Refused(plan, With("edits", "[null]"), "not a path fix");
        await Refused(plan, With("volume", "vol-other"), "Another drive");
        await Refused(plan with { Operation = "other" }, step, "not a path fix");
        await Refused(plan with { Volumes = new Dictionary<string, int> { ["vol-gone"] = 1 } }, step, "not here now");
        _drives.Set(B(@"Q:\"));
        await Refused(plan, step, "Another drive");
        _drives.Set(A(Home), B(@"Q:\"));

        // The row itself was changed since.
        before = before.Replace("\"path\":\"", "\"path\":\"X");
        File.WriteAllText(file, before);
        await Refused(plan, step, "not as it was");
        File.ReadAllText(elsewhere).Should().Contain("Q:");
    }

    [Fact]
    public async Task A_Unity_Project_Open_In_Its_Editor_Is_Not_Written()
    {
        var project = UnityGame("Harbor", "11111111111111111111111111111111");
        var manifest = Put(Path.Combine(project, "Packages", "manifest.json"), $$$"""{"dependencies":{"com.a":"file:{{{Slashes(Old(project))}}}/Local"}}""");
        var plan = _audit.Propose(await Audit(_volumes.Pin(project)))!;
        plan.Steps.Single().Target.Should().Be(manifest);

        var held = Put(Path.Combine(project, "Temp", "UnityLockfile"), string.Empty);
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Operation().Check(plan, plan.Steps[0]).Should().Contain("open in another program");
        }

        Operation().Check(plan, plan.Steps[0]).Should().BeNull("a lock file left behind by a crash is not held");
    }

    // ---- WF-18

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Closed_Hub_Moves_One_Row_With_Its_Nested_Path_And_Rolls_Back_Without_Touching_Another_Version(bool logLeftBehind)
    {
        var project = UnityGame("Harbor", "22222222222222222222222222222222");
        var (old, newer) = (Old(project), Old(project) + " (Unity 6)");
        string Row(string path, string version) => JsonSerializer.Serialize(new { title = "Harbor", lastModified = 1790000000000L, isCustomEditor = false, path, containingFolderPath = Path.GetDirectoryName(path), version, isFavorite = true });
        var file = InAppData("UnityHub", "hub.db");
        Table(file, "PRAGMA journal_mode=WAL", "CREATE TABLE projects (path TEXT PRIMARY KEY, data TEXT NOT NULL, updated_at INTEGER NOT NULL)");

        // Unity Hub was ended hard: its latest rows are still in the log beside the database.
        using var hub = new SqliteRows.Database(file, 2);
        hub.Run($"INSERT INTO projects VALUES ('{old}','{Row(old, "2022.3.10f1")}',5),('{newer}','{Row(newer, "6000.0.1f1")}',7)");
        hub.Run("INSERT INTO projects VALUES ('C:\\Damaged','{\"path\"',9)");
        if (!logLeftBehind)
        {
            hub.Dispose();
        }

        var log = logLeftBehind ? new FileInfo(file + "-wal").Length : 0;
        var project1 = _volumes.Pin(project);
        var report = await Audit(project1);
        report.NotChecked.Should().ContainSingle(n => n.Contains("hub.db") && n.Contains("Damaged"), "one damaged row does not hide the others");
        report.Unity!.HubVersion.Should().BeNull("the Hub has the version the project says");
        report.Broken.Where(b => b.Source == "unity_hub").Select(b => (b.Before, b.After)).Should().BeEquivalentTo(new[]
        {
            (old, project), (old, project), (Path.GetDirectoryName(old), Path.GetDirectoryName(project)),
        });
        (logLeftBehind ? new FileInfo(file + "-wal").Length : 0).Should().Be(log, "the check reads a copy");

        var plan = _audit.Propose(report)!;
        var step = plan.Steps.Should().ContainSingle().Subject;
        step.Data["closeFirst"].Should().Be("Unity Hub");
        var done = await Operation().RunAsync(plan, step, default);
        done.Problem.Should().BeNull();
        Rows(file).Should().Equal((project, Row(project, "2022.3.10f1"), "5"), (newer, Row(newer, "6000.0.1f1"), "7"), (@"C:\Damaged", "{\"path\"", "9"));
        (await Operation().RunAsync(plan, step, default)).Ok.Should().BeTrue();

        (await Operation().UndoAsync(plan, step, done, default)).Problem.Should().BeNull();
        Rows(file).Should().Equal((old, Row(old, "2022.3.10f1"), "5"), (newer, Row(newer, "6000.0.1f1"), "7"), (@"C:\Damaged", "{\"path\"", "9"));
    }

    [Fact]
    public async Task A_Hub_That_Already_Lists_The_New_Place_Keeps_Both_Rows()
    {
        var file = InAppData("UnityHub", "projects-v1.json");
        Put(file, $$$"""{"data":{"{{{Json(Old(_game))}}}":{"path":"{{{Json(Old(_game))}}}"},"{{{Json(_game)}}}":{"path":"{{{Json(_game)}}}"}} }""");

        var report = await Audit(_volumes.Pin(_game));

        report.Broken.Should().HaveCount(2).And.OnlyContain(b => b.After == null && b.WhyNoFix!.Contains("already in the list"));
        _audit.Propose(report).Should().BeNull();
    }

    [Fact]
    public async Task A_Unity_Folder_Says_Whether_It_Still_Has_Scenes_And_Which_Editor_Made_It()
    {
        var project = UnityGame("Harbor", "33333333333333333333333333333333");
        Put(Path.Combine(project, "Assets", "Main.unity"), "%YAML 1.1\n--- !u!1 &1\n");
        Put(Path.Combine(project, "Assets", "Main.unity.meta"), "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\n");
        Put(Path.Combine(project, "Assets", "Boss.unity"), "version https://git-lfs.github.com/spec/v1\noid sha256:1\n");
        Put(Path.Combine(project, "Assets", "Samples", "Demo.unity"), "%YAML 1.1\n");
        Put(Path.Combine(project, "Assets", "Player.cs"), "class Player { }");
        Put(Path.Combine(project, "ProjectSettings", "EditorBuildSettings.asset"), "EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Main.unity\n    guid: 44444444444444444444444444444444\n  - enabled: 1\n    path: Assets/Old/Main.unity\n    guid: 44444444444444444444444444444444\n  - enabled: 0\n    path: Assets/Gone.unity\n    guid: 55555555555555555555555555555555\n");
        Put(InAppData("UnityHub", "projects-v1.json"), $$$"""{"data":{"{{{Json(project)}}}":{"path":"{{{Json(project)}}}","version":"6000.0.1f1"}} }""");
        var unity = (await Audit(_volumes.Pin(project))).Unity!;

        (unity.Kind, unity.EditorVersion, unity.Scenes, unity.SceneStubs, unity.Scripts).Should().Be(("authoring", "2022.3.10f1", 1, 1, 1));
        unity.BuildScenes.Should().HaveCount(3);
        unity.MissingBuildScenes.Should().Equal("Assets/Gone.unity");
        unity.HubVersion.Should().Be("6000.0.1f1");

        File.Delete(Path.Combine(project, "Assets", "Main.unity"));
        (await Audit(_volumes.Current().Projects.Single())).Unity!.Kind.Should().Be("scripts_only");
    }

    // ---- WF-46

    [Fact]
    public async Task A_Relocated_Shared_Asset_Gives_A_Suggestion_To_The_Projects_That_Use_It_Only()
    {
        const string rock = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
        const string gone = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2";
        var shared = Folder("Shared assets");
        var stone = Put(Path.Combine(shared, "Models", "rock.fbx"), "fbx");
        Put(stone + ".meta", $"fileFormatVersion: 2\nguid: {rock}\n");
        var projects = new[] { "One", "Two", "Three" }.Select((n, i) => UnityGame(n, new string((char)('4' + i), 32))).ToList();
        foreach (var user in projects.Take(2))
        {
            Put(Path.Combine(user, "Assets", "Beach.unity"), $"%YAML 1.1\n  m_Mesh: {{fileID: 1, guid: {rock}, type: 3}}\n  m_Icon: {{fileID: 10, guid: 0000000000000000f000000000000000, type: 0}}\n  m_X: {{guid: {gone}}}\n");
            Put(Path.Combine(user, "Packages", "manifest.json"), $$$"""{"dependencies":{"com.studio.shared":"file:{{{Slashes(Old(shared))}}}","com.unity.ugui":"2.0.0"}}""");
        }

        Put(Path.Combine(projects[2], "Packages", "manifest.json"), """{"dependencies":{"com.unity.ugui":"2.0.0"}}""");
        var sharedPin = _volumes.Pin(shared);
        var pins = projects.Select(p => _volumes.Pin(p)).ToList();

        foreach (var pin in pins.Take(2))
        {
            var report = await Audit(pin);
            var asset = report.Assets.Single(a => a.Id == rock);
            (asset.State, asset.FoundAt, asset.FoundInProjectId, asset.Uses).Should().Be(("in_other_project", stone, sharedPin.Id, 1));
            asset.UsedBy.Should().Equal(@"Assets\Beach.unity");
            asset.Suggestion.Should().Contain(".meta");
            report.Assets.Single(a => a.Id == gone).Should().Match<MissingAsset>(a => a.State == "unknown" && a.Suggestion == null, "nothing is made up");
            report.Assets.Single(a => a.Kind == "file_alias").FoundAt.Should().Be(shared);
            report.Affected.Select(a => a.ProjectId).Should().Equal(pin.Id);
        }

        var clean = await Audit(pins[2]);
        clean.Assets.Should().BeEmpty();
        clean.Broken.Should().BeEmpty();
        clean.Affected.Should().BeEmpty();

        // Asked about the shared folder itself, the two that took it by its old path are named, with an edit for each.
        var moved = await Audit(sharedPin);
        moved.Affected.Select(a => a.Name).Should().BeEquivalentTo("One", "Two");
        moved.Steps.Select(s => s.Target).Should().BeEquivalentTo(projects.Take(2).Select(p => Path.Combine(p, "Packages", "manifest.json")));
    }

    [Fact]
    public async Task A_Godot_Project_Resolves_Uids_And_Paths()
    {
        Put(Path.Combine(_game, "art", "tree.png"), "png");
        Put(Path.Combine(_game, "art", "tree.png.import"), "[remap]\nuid=\"uid://tree1\"\npath=\"res://.godot/imported/tree.ctex\"\n");
        Put(Path.Combine(_game, "level.tscn"), "[gd_scene load_steps=2 format=3 uid=\"uid://level1\"]\n"
            + "[ext_resource type=\"Texture2D\" uid=\"uid://tree1\" path=\"res://old/tree.png\" id=\"1\"]\n"
            + "[ext_resource type=\"Texture2D\" uid=\"uid://rock1\" path=\"res://art/rock.png\" id=\"2\"]\n"
            + "[ext_resource type=\"Script\" path=\"res://old/player.gd\" id=\"3\"]\n");
        Put(Path.Combine(_game, "scripts", "player.gd"), "var next = preload(\"res://level.tscn\")\nvar any = load(\"res://levels/%s.tscn\" % n)\n");
        var library = Folder("Library of art");
        Put(Path.Combine(library, "project.godot"), "config/name=\"Art\"\n");
        Put(Path.Combine(library, "stones", "rock.png"), "png");
        Put(Path.Combine(library, "stones", "rock.png.import"), "[remap]\nuid=\"uid://rock1\"\n");
        var art = _volumes.Pin(library);

        var assets = (await Audit(_volumes.Pin(_game))).Assets;

        assets.Select(a => (a.Id, a.Kind, a.State, a.FoundInProjectId)).Should().BeEquivalentTo(new[]
        {
            ("uid://rock1", "godot_uid", "in_other_project", art.Id), ("res://old/player.gd", "file_alias", "moved_inside", null),
        });
        assets.Single(a => a.State == "moved_inside").FoundAt.Should().Be(@"scripts\player.gd");
    }

    // ---- The page

    [Fact]
    public async Task The_Page_Shows_Before_And_After_And_Sends_The_Edits_To_Repairs_Once()
    {
        var project = _volumes.Pin(_game);
        Put(InAppData("Cursor", "User", "settings.json"), $$$"""{"cwd":"{{{Json(Old(_game))}}}"}""");
        _sources.AllTasks.Add(Task("Nightly backup", "robocopy.exe", @"C:\Data Q:\Backups", null));
        var page = new PathsViewModel(_volumes, _audit, _queue);
        await page.LoadCommand.ExecuteAsync(null);
        page.Project.Should().Be(project);
        page.SendCommand.CanExecute(null).Should().BeFalse();

        await page.CheckCommand.ExecuteAsync(null);

        page.Groups.Should().HaveCount(2);
        var row = page.Groups[0].Rows.Single();
        row.Before.Should().EndWith(Old(_game));
        row.After.Should().EndWith(_game);
        page.Groups[1].Rows.Single().Where.Should().Contain("Nightly backup");
        await page.SendCommand.ExecuteAsync(null);
        page.SendCommand.CanExecute(null).Should().BeFalse("it was sent");
        _queue.List().Should().ContainSingle(p => p.Operation == "patch_refs" && p.State == RepairProposalState.Waiting && p.Principal == null, "the Repairs page lists what is in the queue");
        var plan = _plans.Load(Path.GetFileNameWithoutExtension(Directory.GetFiles(Path.Combine(_root, "plans")).Single()))!;
        plan.Operation.Should().Be("patch_refs");
        plan.ProjectId.Should().Be(project.Id);
        plan.Volumes.Should().Contain(project.VolumeId, _volumes.Current().Volumes.Single(v => v.Id == project.VolumeId).Generation);
        plan.Steps.Single().Before.Should().Contain(Old(_game));
        plan.Reversible.Should().BeTrue();
        File.ReadAllText(InAppData("Cursor", "User", "settings.json")).Should().Contain("Q:", "the page changes nothing");
    }

    private string UnityGame(string name, string product)
    {
        var folder = Folder("Games", name);
        Put(Path.Combine(folder, "ProjectSettings", "ProjectSettings.asset"), $"PlayerSettings:\n  productGUID: {product}\n");
        Put(Path.Combine(folder, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.10f1\n");
        Directory.CreateDirectory(Path.Combine(folder, "Library", "PackageCache"));
        return folder;
    }

    private static ScheduledTaskText Task(string name, string command, string arguments, DateTime? next, bool enabled = true) => new(name, $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Settings><Enabled>{(enabled ? "true" : "false")}</Enabled></Settings>
          <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(command)}</Command><Arguments>{System.Security.SecurityElement.Escape(arguments)}</Arguments></Exec></Actions>
        </Task>
        """, next);

    private static void Table(string file, params string[] commands)
    {
        const int createToo = 6;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var database = new SqliteRows.Database(file, createToo);
        foreach (var command in commands)
        {
            database.Run(command);
        }
    }

    private static List<(string Path, string Data, string UpdatedAt)> Rows(string file)
    {
        using var database = new SqliteRows.Database(file, 2);
        using var select = database.Prepare("SELECT path, data, CAST(updated_at AS TEXT) FROM projects ORDER BY updated_at");
        var rows = new List<(string, string, string)>();
        while (select.Step())
        {
            rows.Add((select.TextAt(0)!, select.TextAt(1)!, select.TextAt(2)!));
        }

        return rows;
    }

    private static void Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        made.WaitForExit();
        made.ExitCode.Should().Be(0, "a junction needs no admin rights");
    }

    private sealed class FakeSources(string home) : IPathSources
    {
        public List<ScheduledTaskText> AllTasks { get; } = new();

        public List<UnityHistoryValue> History { get; } = new();

        public HashSet<string> Running { get; } = new();

        public Action? WhenAskedForTasks { get; set; }

        public string AppData => Path.Combine(home, "AppData", "Roaming");

        public string LocalAppData => Path.Combine(home, "AppData", "Local");

        public string UserProfile => home;

        public IReadOnlyList<string> ShortcutFolders => new[] { Path.Combine(home, "Desktop") };

        public bool SeesAllTasks { get; set; } = true;

        public IReadOnlyList<ScheduledTaskText> Tasks()
        {
            WhenAskedForTasks?.Invoke();
            return AllTasks;
        }

        public IReadOnlyList<UnityHistoryValue> UnityHistory() => History;

        public bool IsRunning(string program) => Running.Contains(program);
    }

    private sealed class FakeDrives : IVolumeObservationSource
    {
        private VolumeObservation[] _now = Array.Empty<VolumeObservation>();
        private int _version;

        public void Set(params VolumeObservation[] now) => (_now, _version) = (now, _version + 1);

        public string Fingerprint() => _version.ToString();

        public IReadOnlyList<VolumeObservation> Observe() => _now;
    }
}
