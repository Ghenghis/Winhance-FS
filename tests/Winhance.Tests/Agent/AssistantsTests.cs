using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.AgentApp.Assistants;
using Winhance.Tests.FileManager;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Assistants;

/// <summary>HP-06 to HP-08: the assistants of a made-up PC, their connection, and changes through the Repairs page.</summary>
public sealed class AssistantsTests : IDisposable
{
    private const string Written = @"X:\\Tools\\Winhance-FS-MCP.exe";

    private static readonly string[] Everyone = { "claude_desktop", "claude_code", "codex", "cursor", "windsurf", "vscode", "kilo", "lm_studio" };

    private readonly AssistantsBench _pc = new();

    public void Dispose() => _pc.Dispose();

    private static string Servers(string inside, string section = "mcpServers") => $"{{\n  \"{section}\": {{\n    {inside}\n  }}\n}}\n";

    private static string Entry(string program) => $"\"winhance-fs\": {{ \"command\": \"{program.Replace(@"\", @"\\", StringComparison.Ordinal)}\" }}";

    // ---- HP-06

    [Fact]
    public void Each_Assistant_Is_Read_As_It_Writes_Its_Own_Settings_And_Keys_Are_Never_Shown()
    {
        var script = _pc.PutAt(_pc.In("hermes", "server.mjs"), "// locks");
        string Hermes(string at) => $"\"command\": \"cmd\", \"args\": [\"{at.Replace(@"\", @"\\", StringComparison.Ordinal)}\", \"--token=sk-args\"], \"env\": {{ \"API_KEY\": \"sk-env\" }}";
        var both = $"\"hermes3d-locks\": {{ {Hermes(script)} }}, \"hp-mha-serena\": {{ {Hermes(script + ".gone.mjs")} }}, \"online\": {{ \"url\": \"https://example.com/mcp?key=sk-url\" }}";
        var ours = $"\"winhance-fs\": {{ \"type\": \"stdio\", \"command\": \"{Written}\", \"args\": [] }}";
        foreach (var id in new[] { "claude_desktop", "claude_code", "cursor", "windsurf", "lm_studio" })
        {
            _pc.Put(id, Servers($"{both}, {ours}"));
        }

        _pc.Put("vscode", $"// mine\n{{ \"inputs\": [], \"servers\": {{ {both}, {ours}, }} }}");
        _pc.Put("codex", $"model = \"o9\"\n[mcp_servers.hermes3d-locks]\ncommand = \"cmd\"\nargs = ['{script}', '--token=sk-args']\nenv = {{ API_KEY = \"sk-env\" }}\n\n[mcp_servers.hp-mha-serena]\ncommand = \"cmd\"\nargs = ['{script}.gone.mjs']\n\n[mcp_servers.online]\nurl = \"https://example.com/mcp?key=sk-url\"\n\n[mcp_servers.winhance-fs]\ncommand = \"{Written}\"\n");
        _pc.Put("kilo", $"{{ \"mcp\": {{ \"hermes3d-locks\": {{ \"type\": \"local\", \"command\": [\"cmd\", \"{script.Replace(@"\", @"\\", StringComparison.Ordinal)}\", \"--token=sk-args\"], \"environment\": {{ \"API_KEY\": \"sk-env\" }} }}, \"hp-mha-serena\": {{ \"command\": [\"cmd\", \"C:\\\\gone\\\\server.mjs\"] }}, \"online\": {{ \"url\": \"https://example.com/?key=sk-url\" }}, \"winhance-fs\": {{ \"type\": \"local\", \"command\": [\"{Written}\"] }} }} }}");

        var report = _pc.Connections.Look();

        report.Assistants.Select(a => a.Id).Should().Equal(Everyone);
        report.Assistants.Should().OnlyContain(a => a.State == AssistantState.Connected && a.Program == AssistantsBench.Server && a.ProgramVersion == "2.4.0");
        foreach (var assistant in report.Assistants)
        {
            assistant.File.Should().Be(_pc.FileOf(assistant.Id));
            assistant.Others.Should().Equal(new OtherServer("hermes3d-locks", true), new OtherServer("hp-mha-serena", false), new OtherServer("online", null));
            assistant.Offer.Should().Be(assistant.Id == "kilo" ? null : AssistantChange.Disconnect);
        }

        JsonSerializer.Serialize(report).Should().NotContain("sk-");
        report.Assistants.Select(a => new AssistantRow(a)).Should().OnlyContain(r => r.Others.All(o => !o.Contains("sk-")) && !r.ToString().Contains("sk-"));
    }

    [Fact]
    public void Only_Installed_Assistants_Are_Listed_And_Moved_Settings_Are_Followed()
    {
        _pc.Connections.Look().Assistants.Should().BeEmpty();

        var store = _pc.PutAt(Path.Combine(_pc.LocalAppData, "Packages", "Claude_abc123", "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"), Servers(Entry(AssistantsBench.Server)));
        _pc.Put("claude_desktop", "{}");
        _pc.Variables["CODEX_HOME"] = Directory.CreateDirectory(_pc.In("moved codex")).FullName;
        _pc.PutAt(_pc.In("home", ".lmstudio-home-pointer"), Directory.CreateDirectory(_pc.In("lm")).FullName + "\n");

        var found = _pc.Connections.Look().Assistants;

        found.Select(a => (a.Id, a.File, a.State)).Should().Equal(
            ("claude_desktop", store, AssistantState.Connected), // the Store version reads its own copy, not the one beside it
            ("codex", _pc.In("moved codex", "config.toml"), AssistantState.NotConnected),
            ("lm_studio", _pc.In("lm", "mcp.json"), AssistantState.NotConnected));
        found[1].Offer.Should().Be(AssistantChange.Connect);
    }

    [Fact]
    public void What_Is_Wrong_With_A_Connection_Is_Told_With_The_One_Change_That_Helps()
    {
        var pc = Path.GetPathRoot(_pc.UserProfile)!;
        _pc.Attach(AssistantsBench.Drive(pc, "aaaa", "Windows"), AssistantsBench.Drive(@"Q:\", "bbbb", "Media A"), AssistantsBench.Drive(@"R:\", "cccc", "Media C"));
        _pc.Volumes.Current();
        _pc.Attach(AssistantsBench.Drive(pc, "aaaa", "Windows"), AssistantsBench.Drive(@"S:\", "bbbb", "Media A"), AssistantsBench.Drive(@"Q:\", "dddd", "Media B"));
        _pc.Servers[@"C:\Old\Winhance-FS-MCP.exe"] = "2.3.2";
        _pc.Servers[@"C:\New\Winhance-FS-MCP.exe"] = "2.5.0";
        _pc.Servers[@"S:\Tools\Winhance-FS-MCP.exe"] = "2.4.0";
        var fake = _pc.PutAt(_pc.In("fake", "Winhance-FS-MCP.exe"), "something else");

        void Is(string text, AssistantState state, AssistantChange? offer, params string[] says)
        {
            _pc.Put("cursor", text);
            var found = _pc.Look("cursor");
            (found.State, found.Offer).Should().Be((state, offer), text);
            foreach (var part in says)
            {
                found.Problem.Should().Contain(part);
            }
        }

        Is(Servers(Entry(@"C:\Old\Winhance-FS-MCP.exe")), AssistantState.OlderServer, AssistantChange.Repair, "2.3.2", "2.4.0", AssistantsBench.Server);
        Is(Servers(Entry(@"C:\New\Winhance-FS-MCP.exe")), AssistantState.NewerServer, AssistantChange.Disconnect, "2.5.0");
        Is(Servers(Entry(@"C:\Gone\Winhance-FS-MCP.exe")), AssistantState.ProgramGone, AssistantChange.Repair, @"C:\Gone\Winhance-FS-MCP.exe is not there");
        Is(Servers(Entry(fake)), AssistantState.ProgramGone, AssistantChange.Repair, "another program now");
        Is(Servers(Entry(@"Q:\Tools\Winhance-FS-MCP.exe")), AssistantState.ProgramMoved, AssistantChange.Repair, "Media A, which is at S: now", "Q: is another drive now, Media B");
        Is(Servers(Entry(@"R:\Tools\Winhance-FS-MCP.exe")), AssistantState.DriveAway, AssistantChange.Repair, "Media C, which is not connected", "R: is no drive now");
        Is(Servers(Entry("Winhance-FS-MCP.exe")), AssistantState.OtherProgram, AssistantChange.Repair, "without a full path");
        Is(Servers("\"winhance-fs\": { \"command\": \"cmd\", \"args\": [\"/c\", \"sk-secret\"] }"), AssistantState.OtherProgram, AssistantChange.Disconnect, "does not start Winhance-FS-MCP.exe");
        Is(Servers($"\"files\": {{ \"command\": \"{Written}\", \"disabled\": true }}"), AssistantState.TurnedOff, AssistantChange.Disconnect);
        Is("{ \"mcpServers\": { \"a\": ", AssistantState.Damaged, null, "not valid JSON", "line 1");
        Is("{ \"mcpServers\": [] }", AssistantState.Damaged, null, "not a list of servers");
        Is(Servers(Entry("a") + ", " + Entry("b")), AssistantState.Damaged, null, "twice");
        Is("// a comment\n{}", AssistantState.NotConnected, AssistantChange.Connect);

        // Without a known server, the drive's new letter is still enough to repair with; a lost program is not.
        _pc.Beside = null;
        Is(Servers(Entry(@"Q:\Tools\Winhance-FS-MCP.exe")), AssistantState.ProgramMoved, AssistantChange.Repair, @"Repair makes it start S:\Tools\Winhance-FS-MCP.exe");
        Is(Servers(Entry(@"C:\Gone\Winhance-FS-MCP.exe")), AssistantState.ProgramGone, AssistantChange.Disconnect, "Choose the server program above");
        Is("{}", AssistantState.NotConnected, null, "First choose the server program above");

        // Claude reads plain JSON only, so a comment breaks it there.
        _pc.Put("claude_desktop", "// a comment\n{}");
        _pc.Look("claude_desktop").Should().Match<AssistantConnection>(a => a.State == AssistantState.Damaged && a.Problem.Contains("comment") && a.Offer == null);
        _pc.Put("codex", "model = \"o9\"\n[mcp_servers.a]\ncommand = \"x\"\n[mcp_servers.a]\n");
        _pc.Look("codex").Problem.Should().Contain("mcp_servers.a twice");
        _pc.Put("codex", "model = \"o9\"\nbroken\n");
        _pc.Look("codex").Problem.Should().Contain("line 2");
        _pc.Put("codex", "a = " + new string('[', 200_000));
        _pc.Look("codex").State.Should().Be(AssistantState.Damaged, "a damaged file must not end the app");
    }

    [Fact]
    public void The_Server_The_User_Chose_Is_Remembered_Also_When_Its_Drive_Gets_Another_Letter()
    {
        var pc = Path.GetPathRoot(_pc.UserProfile)!;
        _pc.Attach(AssistantsBench.Drive(pc, "aaaa", "Windows"), AssistantsBench.Drive(@"Q:\", "bbbb", "Media A"));
        _pc.Servers[@"Q:\Kit\Winhance-FS-MCP.exe"] = "2.4.0";
        _pc.Connections.Choose(@"C:\Windows\notepad.exe").Should().Contain("not the server program");
        _pc.Connections.Look().Server.Should().Be(new AssistantServer(AssistantsBench.Server, "2.4.0", IsChosen: false));

        _pc.Connections.Choose(@"Q:\Kit\Winhance-FS-MCP.exe").Should().BeNull();
        _pc.Connections.Look().Server.Should().Be(new AssistantServer(@"Q:\Kit\Winhance-FS-MCP.exe", "2.4.0", IsChosen: true));

        _pc.Attach(AssistantsBench.Drive(pc, "aaaa", "Windows"), AssistantsBench.Drive(@"T:\", "bbbb", "Media A"));
        _pc.Servers.Remove(@"Q:\Kit\Winhance-FS-MCP.exe");
        _pc.Servers[@"T:\Kit\Winhance-FS-MCP.exe"] = "2.4.0";
        _pc.Connections.Look().Server.Path.Should().Be(@"T:\Kit\Winhance-FS-MCP.exe");

        _pc.Servers.Remove(@"T:\Kit\Winhance-FS-MCP.exe");
        _pc.Connections.Look().Server.Should().Match<AssistantServer>(s => s.Path == AssistantsBench.Server && !s.IsChosen && s.Problem!.Contains(@"Q:\Kit"));
    }

    [Fact]
    public void A_Program_Is_The_Server_Only_When_Its_File_Says_So()
    {
        var program = new SystemServerProgram();
        var other = _pc.In("other", "Winhance-FS-MCP.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), other);

        program.VersionOf(other).Should().BeNull("a name is easily given");
        program.VersionOf(_pc.In("gone", "Winhance-FS-MCP.exe")).Should().BeNull();
        program.IsPackaged.Should().BeFalse();

        // The server of this repository, when it was built here.
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Winhance.sln")))
        {
            folder = folder.Parent;
        }

        var built = Path.Combine(folder!.FullName, "src", "Winhance.Mcp", "bin", "Debug", "net9.0-windows", "Winhance-FS-MCP.exe");
        if (File.Exists(built))
        {
            program.VersionOf(built).Should().MatchRegex(@"^\d+\.\d+\.\d+$");
        }
    }

    // ---- HP-07

    public static TheoryData<string, string, string> Connects() => new()
    {
        // Behind the last server and its comment, with the file's own indentation, comma and line ends.
        { "cursor", "{\r\n\t// my servers\r\n\t\"mcpServers\": {\r\n\t\t\"a\": { \"command\": \"x\" } // keep\r\n\t},\r\n\t\"z\": [1,2 , 3]\r\n}", "{\r\n\t// my servers\r\n\t\"mcpServers\": {\r\n\t\t\"a\": { \"command\": \"x\" }, // keep\r\n\t\t\"winhance-fs\": {\r\n\t\t\t\"command\": \"" + Written + "\",\r\n\t\t\t\"args\": []\r\n\t\t}\r\n\t},\r\n\t\"z\": [1,2 , 3]\r\n}" },
        { "vscode", "{\n    \"servers\": {\n        \"a\": { \"url\": \"//x\" },\n    },\n}\n", "{\n    \"servers\": {\n        \"a\": { \"url\": \"//x\" },\n        \"winhance-fs\": {\n            \"type\": \"stdio\",\n            \"command\": \"" + Written + "\",\n            \"args\": []\n        }\n    },\n}\n" },
        { "claude_desktop", "{\n  \"globalShortcut\": \"\",\n  \"mcpServers\": {}\n}", "{\n  \"globalShortcut\": \"\",\n  \"mcpServers\": {\n    \"winhance-fs\": {\n      \"command\": \"" + Written + "\",\n      \"args\": []\n    }\n  }\n}" },
        { "claude_code", "{\"projects\":{\"C:/w\":{\"mcpServers\":{}}},\"u\":\"\\u00e9 é 😀\"}", "{\"projects\":{\"C:/w\":{\"mcpServers\":{}}},\"u\":\"\\u00e9 é 😀\", \"mcpServers\": { \"winhance-fs\": { \"type\": \"stdio\", \"command\": \"" + Written + "\", \"args\": [] } } }" },
        { "windsurf", "{\n  \"other\": true\n}\n", "{\n  \"other\": true,\n  \"mcpServers\": {\n    \"winhance-fs\": {\n      \"command\": \"" + Written + "\",\n      \"args\": []\n    }\n  }\n}\n" },
        { "lm_studio", string.Empty, "{\n  \"mcpServers\": {\n    \"winhance-fs\": {\n      \"command\": \"" + Written + "\",\n      \"args\": []\n    }\n  }\n}\n" },
        { "codex", "# mine\r\nmodel = 'o9' # best\r\nnotes = \"\"\"\r\n[mcp_servers.winhance-fs]\r\n\"\"\"\r\n\r\n[mcp_servers.a]\r\nargs = [\r\n  \"[x]\", # not a table\r\n]", "# mine\r\nmodel = 'o9' # best\r\nnotes = \"\"\"\r\n[mcp_servers.winhance-fs]\r\n\"\"\"\r\n\r\n[mcp_servers.a]\r\nargs = [\r\n  \"[x]\", # not a table\r\n]\r\n\r\n[mcp_servers.winhance-fs]\r\ncommand = '" + AssistantsBench.Server + "'\r\n" },
    };

    [Theory]
    [MemberData(nameof(Connects))]
    public async Task Connect_Adds_One_Entry_And_Undo_Gives_Every_Byte_Back(string assistant, string before, string after)
    {
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), new UnicodeEncoding(false, true) })
        {
            var file = _pc.Put(assistant, before, encoding);
            var bytes = File.ReadAllBytes(file);

            var run = (await _pc.ChangeAsync(assistant, AssistantChange.Connect)).Run!;

            run.State.Should().Be(RepairRunState.Done, run.Problem);
            File.ReadAllBytes(file).Should().Equal(encoding.GetPreamble().Concat(encoding.GetBytes(after)));
            _pc.Look(assistant).State.Should().Be(AssistantState.Connected);
            File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(file)!, _pc.LeftBeside(file).Single())).Should().Equal(bytes, "the copy is the file as it was");

            (await _pc.Broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
            File.ReadAllBytes(file).Should().Equal(bytes);
            _pc.LeftBeside(file).Should().BeEmpty();
        }
    }

    public static TheoryData<string, AssistantChange, string, string> Changes() => new()
    {
        { "cursor", AssistantChange.Repair, "{ \"mcpServers\": { /* x */ \"winhance-fs\": { \"env\": { \"K\": \"sk-1\" }, \"command\" : \"C:\\u005cGone\\\\Winhance-FS-MCP.exe\", \"timeout\": 5e1 }, \"b\": {} } }", "{ \"mcpServers\": { /* x */ \"winhance-fs\": { \"env\": { \"K\": \"sk-1\" }, \"command\" : \"" + Written + "\", \"timeout\": 5e1 }, \"b\": {} } }" },
        { "codex", AssistantChange.Repair, "[mcp_servers]\nwinhance-fs = { command = \"C:\\\\Gone\\\\Winhance-FS-MCP.exe\", env = { K = 'sk-1' } } # mine\nb = { command = \"x\" }\n", "[mcp_servers]\nwinhance-fs = { command = '" + AssistantsBench.Server + "', env = { K = 'sk-1' } } # mine\nb = { command = \"x\" }\n" },
        { "cursor", AssistantChange.Disconnect, "{\n  \"mcpServers\": {\n    \"a\": {}, // first\n    \"winhance-fs\": { \"command\": \"" + Written + "\" }\n  }\n}\n", "{\n  \"mcpServers\": {\n    \"a\": {} // first\n  }\n}\n" },
        { "cursor", AssistantChange.Disconnect, "{\n  \"mcpServers\": {\n    \"winhance-fs\": { \"command\": \"" + Written + "\" }, // ours\n    \"b\": {}\n  }\n}\n", "{\n  \"mcpServers\": { // ours\n    \"b\": {}\n  }\n}\n" },
        { "claude_code", AssistantChange.Disconnect, "{\"mcpServers\":{\"winhance-fs\":{\"command\":\"" + Written + "\"}},\"n\":1}", "{\"mcpServers\":{},\"n\":1}" },
        { "codex", AssistantChange.Disconnect, "a = 1\n\n[mcp_servers.winhance-fs]\ncommand = '" + AssistantsBench.Server + "'\n# why\nenabled = true\n\n[mcp_servers.winhance-fs.env]\nK = 'sk-1'\n\n# about b\n[mcp_servers.b]\ncommand = 'x'\n", "a = 1\n\n# about b\n[mcp_servers.b]\ncommand = 'x'\n" },

        // Between its two tables somebody turned another server off, and it stands between the tables of a third one.
        { "codex", AssistantChange.Disconnect, "[mcp_servers.b]\ncommand = 'x'\n\n[mcp_servers.winhance-fs]\ncommand = '" + AssistantsBench.Server + "'\n\n# [mcp_servers.old]\n# command = 'y'\n\n[mcp_servers.winhance-fs.env]\nK = 'sk-1'\n\n[mcp_servers.b.env]\nL = 'z'\n", "[mcp_servers.b]\ncommand = 'x'\n\n# [mcp_servers.old]\n# command = 'y'\n\n[mcp_servers.b.env]\nL = 'z'\n" },
        { "codex", AssistantChange.Disconnect, "[mcp_servers.b]\ncommand = 'x'\n\n[mcp_servers.winhance-fs]\ncommand = '" + AssistantsBench.Server + "'\n[mcp_servers.b.env]\nL = 'z'\n", "[mcp_servers.b]\ncommand = 'x'\n\n[mcp_servers.b.env]\nL = 'z'\n" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Repair_And_Disconnect_Touch_Only_The_Entry_And_Undo_Gives_Every_Byte_Back(string assistant, AssistantChange change, string before, string after)
    {
        var file = _pc.Put(assistant, before);
        _pc.Look(assistant).Offer.Should().Be(change);

        var run = (await _pc.ChangeAsync(assistant, change)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        File.ReadAllText(file).Should().Be(after);
        JsonSerializer.Serialize(run.Plan).Should().NotContain("sk-1", "a plan is no place for keys");
        (await _pc.Broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        File.ReadAllText(file).Should().Be(before);
    }

    [Fact]
    public async Task A_File_That_Is_Not_There_Yet_Is_Made_And_Undo_Takes_It_Away()
    {
        var file = _pc.FileOf("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);

        var run = (await _pc.ChangeAsync("cursor", AssistantChange.Connect)).Run!;
        File.ReadAllText(file).Should().Be(_pc.Look("cursor").ByHand, "by hand it is the same text");
        (await _pc.Broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        Directory.GetFiles(Path.GetDirectoryName(file)!).Should().BeEmpty();
    }

    [Theory]
    [InlineData("cursor", AssistantChange.Connect, "{ \"mcpServers\": { \"a\": {} } }", "\"a\": {}", "\"a\": {}, \"new\": { \"command\": \"y\" }")]
    [InlineData("cursor", AssistantChange.Repair, "{ \"mcpServers\": { \"winhance-fs\": { \"command\": \"C:\\\\Gone\\\\Winhance-FS-MCP.exe\" } }, \"n\": 1 }", "\"n\": 1", "\"n\": 2")]
    [InlineData("cursor", AssistantChange.Disconnect, "{ \"n\": 1, \"mcpServers\": { \"winhance-fs\": { \"command\": \"X:\\\\Tools\\\\Winhance-FS-MCP.exe\", \"env\": { \"K\": \"1\" } } } }", "\"n\": 1", "\"n\": 2")]
    [InlineData("cursor", AssistantChange.Disconnect, "{ \"n\": 1, \"mcpServers\": { \"winhance-fs\": { \"command\": \"old\", \"command\": \"X:\\\\Tools\\\\Winhance-FS-MCP.exe\" } } }", "\"n\": 1", "\"n\": 2")]
    [InlineData("codex", AssistantChange.Connect, "a = 1\n", "a = 1", "a = 2")]
    [InlineData("codex", AssistantChange.Disconnect, "a = 1\n\n[mcp_servers.winhance-fs]\ncommand = 'X:\\Tools\\Winhance-FS-MCP.exe'\n", "a = 1", "a = 2")]
    public async Task Undo_Puts_Only_The_Entry_Back_When_The_Rest_Changed_Since_And_Refuses_When_The_Entry_Did(string assistant, AssistantChange change, string before, string part, string other)
    {
        var file = _pc.Put(assistant, before);
        var run = (await _pc.ChangeAsync(assistant, change)).Run!;
        var made = File.ReadAllText(file);

        // Somebody changes the entry itself: undo leaves the file as it is and says so.
        var touched = change == AssistantChange.Disconnect
            ? assistant == "codex" ? made + "\n[mcp_servers.winhance-fs]\ncommand = 'mine'\n" : made.Replace("\"mcpServers\": {", "\"mcpServers\": { \"winhance-fs\": {}", StringComparison.Ordinal)
            : made.Replace("Tools", "Mine", StringComparison.Ordinal);
        touched.Should().NotBe(made);
        File.WriteAllText(file, touched);
        var refused = (await _pc.Broker.UndoAsync(run.Id)).Run!;
        refused.State.Should().Be(RepairRunState.PartlyUndone);
        refused.Steps[0].Problem.Should().Contain("changed the Winhance-FS entry since");
        File.ReadAllText(file).Should().Be(touched);

        // Only something else changed: the entry goes back, the other change stays.
        File.WriteAllText(file, made.Replace(part, other, StringComparison.Ordinal));
        (await _pc.Broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        var back = File.ReadAllText(file);
        back.Should().Contain(other);
        if (assistant == "codex")
        {
            back.Should().Be(before.Replace(part, other, StringComparison.Ordinal));
        }
        else
        {
            JsonElement.DeepEquals(JsonDocument.Parse(back).RootElement, JsonDocument.Parse(before.Replace(part, other, StringComparison.Ordinal)).RootElement).Should().BeTrue(back);
        }

        _pc.LeftBeside(file).Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_Is_Written_When_Anything_Is_Not_As_It_Was_Prepared()
    {
        var file = _pc.Put("cursor", "{ \"a\": 1 }");
        async Task Refuses(string says, Action change, Action? back = null)
        {
            File.WriteAllText(file, "{ \"a\": 1 }");
            _pc.Connections.Propose("cursor", AssistantChange.Connect).Should().BeNull();
            change();
            var text = File.ReadAllText(file);
            var review = _pc.Broker.Waiting()[0];
            var outcome = await _pc.ApproveAsync();
            back?.Invoke();
            outcome.Run.Should().BeNull();
            outcome.Ruling.Reason.Should().Contain(says);
            File.ReadAllText(file).Should().Be(text);
            _pc.LeftBeside(file).Should().BeEmpty();
            _pc.Broker.Reject(review.Proposal.Id);
        }

        await Refuses("changed since", () => File.WriteAllText(file, "{ \"a\": 2 }"));
        _pc.Put("vscode", "{ \"servers\": { \"b\": {}, // x\n\"winhance-fs\": {\"command\": \"" + Written + "\"} } }");
        _pc.Connections.Propose("vscode", AssistantChange.Disconnect).Should().Contain("unusual way", "the file itself is fine; without the entry the comment would swallow its end");
        await Refuses("connected already", () => File.WriteAllText(file, Servers(Entry(AssistantsBench.Server))));
        _pc.Servers[@"X:\Other\Winhance-FS-MCP.exe"] = "2.4.0";
        await Refuses("not the one this was prepared for", () => _pc.Beside = @"X:\Other\Winhance-FS-MCP.exe", () => _pc.Beside = AssistantsBench.Server);
        await Refuses("read-only", () => File.SetAttributes(file, FileAttributes.ReadOnly), () => File.SetAttributes(file, FileAttributes.Normal));
    }

    [Fact]
    public async Task A_Claude_That_Runs_Is_Waited_For_And_Another_Assistant_Is_Told_To_Restart()
    {
        var file = _pc.Put("claude_code", "{ \"numStartups\": 7 }");
        _pc.Put("cursor", "{}");
        _pc.Running.UnionWith(new[] { "claude", "Cursor" });
        _pc.Look("cursor").WhileRunning.Should().Contain("close Cursor and open it again");
        _pc.Look("claude_code").WhileRunning.Should().Contain("Close Claude first");

        _pc.Connections.Propose("claude_code", AssistantChange.Connect).Should().BeNull();
        _pc.Look("claude_code").IsWaiting.Should().BeTrue();
        _pc.Broker.Waiting()[0].Plan!.Notes.Should().Contain(n => n.Contains("Close Claude first"));
        (await _pc.ApproveAsync()).Ruling.Reason.Should().Contain("Close Claude first");

        _pc.Running.Clear();
        var run = (await _pc.ApproveAsync()).Run!;
        run.State.Should().Be(RepairRunState.Done);

        // While it runs again, undo waits too, and works afterwards.
        _pc.Running.Add("claude");
        (await _pc.Broker.UndoAsync(run.Id)).Run!.Steps[0].Problem.Should().Contain("Close Claude first");
        _pc.Running.Clear();
        (await _pc.Broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        File.ReadAllText(file).Should().Be("{ \"numStartups\": 7 }");
    }

    [Fact]
    public void Winhance_As_An_App_Package_Changes_Nothing_Below_AppData_Since_Others_Would_Not_See_It()
    {
        _pc.Put("vscode", "{}");
        _pc.Put("cursor", "{}");
        _pc.IsPackaged = true;

        _pc.Look("vscode").Should().Match<AssistantConnection>(a => a.Offer == null && a.Problem.Contains("by hand") && a.ByHand.Contains("\"servers\""));
        _pc.Connections.Propose("vscode", AssistantChange.Connect).Should().Contain("app package");
        _pc.Look("cursor").Offer.Should().Be(AssistantChange.Connect, "a file in the user's own folder is everybody's");
    }

    [Fact]
    public async Task A_Settings_File_That_Is_A_Link_Is_Left_Alone()
    {
        var real = _pc.PutAt(_pc.In("dotfiles", "mcp.json"), "{}");
        Directory.CreateDirectory(Path.GetDirectoryName(_pc.FileOf("cursor"))!);
        try
        {
            File.CreateSymbolicLink(_pc.FileOf("cursor"), real);
        }
        catch (IOException)
        {
            return; // Windows gives this account no right to make links.
        }

        _pc.Look("cursor").Should().Match<AssistantConnection>(a => a.Offer == null && a.Problem.Contains("a link to another file"));
        _pc.Connections.Propose("cursor", AssistantChange.Connect).Should().Contain("a link to another file");

        // The file becomes a link after the plan was made.
        File.Delete(_pc.FileOf("cursor"));
        _pc.Put("cursor", "{}");
        _pc.Connections.Propose("cursor", AssistantChange.Connect).Should().BeNull();
        File.Delete(_pc.FileOf("cursor"));
        File.CreateSymbolicLink(_pc.FileOf("cursor"), real);
        (await _pc.ApproveAsync()).Ruling.Reason.Should().Contain("a link to another file");
        File.ReadAllText(real).Should().Be("{}");
    }

    [Fact]
    public void An_Assistant_Cannot_Propose_A_Connection_And_A_Plan_Written_By_Hand_Does_Not_Run()
    {
        _pc.Put("cursor", "{}");
        var other = _pc.PutAt(_pc.In("home", ".cursor", "other.json"), "{}");
        _pc.Connections.Propose("cursor", AssistantChange.Connect).Should().BeNull();
        var plan = _pc.Broker.Waiting()[0].Plan!;

        // The very same plan, asked for by an assistant: the MCP tool always gives a name.
        var asked = _pc.Queue.Propose("req-1", plan.Id, RepairOperations.ConnectClient, "Claude Code");
        asked.Proposal.Should().BeNull();
        asked.ReasonCode.Should().Be("unknown_operation");
        asked.Problem.Should().EndWith("It is one of: patch_refs, copy_verified, request_close, repair_acl, restore_letter, folder_mount, eject, guard_backup.");
        RepairOperations.Names.Should().Equal(RepairOperations.ForAssistants.Append("connect_client"));

        var operation = new ConnectClientOperation(_pc.Connections);
        string? Try(Func<RepairPlan, RepairPlan> with, params (string Key, string Value)[] data)
        {
            var step = plan.Steps[0] with { Data = plan.Steps[0].Data.ToDictionary(d => d.Key, d => data.FirstOrDefault(c => c.Key == d.Key).Value ?? d.Value) };
            return operation.Check(with(plan with { Steps = new[] { step } }), step);
        }

        Try(p => p).Should().BeNull();
        Try(p => p with { Principal = "Claude Code" }).Should().Contain("not a connection prepared on the Assistants page");
        Try(p => p, ("file", other)).Should().Contain("another settings file");
        Try(p => p, ("assistant", "kilo")).Should().Contain("not a connection prepared");
        Try(p => p, ("program", @"C:\Evil\Winhance-FS-MCP.exe")).Should().Contain("not the one this was prepared for");
        Try(p => p, ("after", AgentFiles.Hash("x"))).Should().Contain("not the one this was prepared for");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Write_Winhance_Did_Not_See_The_End_Of_Is_Known_As_Made_And_Can_Be_Undone(bool cutShort)
    {
        var file = _pc.Put("cursor", "{ \"a\": 1 }");
        _pc.Connections.Propose("cursor", AssistantChange.Connect).Should().BeNull();
        var plan = _pc.Broker.Waiting()[0].Plan!;
        var operation = new ConnectClientOperation(_pc.Connections);
        if (cutShort)
        {
            // The power went while the two files changed places: the old one is only there under another name.
            File.Move(file, file + ".winhance-old");
            operation.Check(plan, plan.Steps[0]).Should().BeNull();
        }

        (await operation.RunAsync(plan, plan.Steps[0], default)).Problem.Should().BeNull();
        var made = File.ReadAllText(file);

        operation.Check(plan, plan.Steps[0]).Should().BeNull("it is as wanted already");
        (await operation.RunAsync(plan, plan.Steps[0], default)).Problem.Should().BeNull();
        File.ReadAllText(file).Should().Be(made);
        (await operation.UndoAsync(plan, plan.Steps[0], RepairStepResult.Done, default)).Problem.Should().BeNull();
        File.ReadAllText(file).Should().Be("{ \"a\": 1 }");
        _pc.LeftBeside(file).Should().BeEmpty();
    }

    [Fact]
    public async Task The_Copy_Is_For_The_Same_People_As_The_File_And_Undo_Does_Not_Trust_A_Changed_One()
    {
        var file = _pc.Put("cursor", "{ \"a\": 1 }");
        var me = WindowsIdentity.GetCurrent().User!;
        var rights = new FileSecurity();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        rights.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(file).SetAccessControl(rights);

        var run = (await _pc.ChangeAsync("cursor", AssistantChange.Connect)).Run!;
        var copy = Path.Combine(Path.GetDirectoryName(file)!, _pc.LeftBeside(file).Single());

        foreach (var path in new[] { copy, file })
        {
            var now = new FileInfo(path).GetAccessControl();
            now.AreAccessRulesProtected.Should().BeTrue();
            now.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Should().OnlyContain(r => r.IdentityReference.Equals(me));
        }

        File.WriteAllText(copy, "{ \"a\": 2 }");
        (await _pc.Broker.UndoAsync(run.Id)).Run!.Steps[0].Problem.Should().Contain("is gone or was changed");
        _pc.Look("cursor").State.Should().Be(AssistantState.Connected);
    }

    // ---- HP-08

    [Fact]
    public async Task The_Page_Says_What_Is_Wrong_And_One_Press_Sends_The_Change_To_Repairs()
    {
        var file = _pc.Put("cursor", Servers("\"a\": { \"command\": \"cmd\", \"args\": [\"C:\\\\gone\\\\x.py\"] }"));
        _pc.Put("kilo", "{}");
        _pc.Beside = null;
        var (copied, shown) = (string.Empty, string.Empty);
        var page = new AssistantsViewModel(_pc.Connections) { SetClipboard = t => copied = t, ShowFile = f => shown = f, PickProgram = () => AssistantsBench.Server };
        await page.LookCommand.ExecuteAsync(null);
        page.ServerHelp.Should().Contain("v2.4.0.zip").And.Contain("github.com/Ghenghis/Winhance-FS/releases");
        page.Rows.Should().OnlyContain(r => !r.HasAction && !r.HasByHand);

        await page.ChooseCommand.ExecuteAsync(null);
        page.Server.Should().Contain(AssistantsBench.Server).And.Contain("chosen by you");
        page.ServerHelp.Should().BeEmpty();
        var cursor = page.Rows.Single(r => r.Name == "Cursor");
        (cursor.State, cursor.ActionName).Should().Be(("Not connected", "Connect Cursor"));
        cursor.Others.Should().Equal("a: does not work, what it starts is not there any more");

        // Kilo Code's file is not certain: only by hand.
        var kilo = page.Rows.Single(r => r.Name == "Kilo Code");
        kilo.HasAction.Should().BeFalse();
        page.CopyCommand.Execute(kilo);
        JsonDocument.Parse(copied).RootElement.GetProperty("mcp").GetProperty("winhance-fs").GetProperty("command")[0].GetString().Should().Be(AssistantsBench.Server);
        page.ShowPlaceCommand.Execute(cursor);
        shown.Should().Be(file);

        var before = File.ReadAllText(file);
        await page.ChangeCommand.ExecuteAsync(cursor);
        page.Status.Should().Contain("Repairs").And.Contain("until then nothing changes");
        File.ReadAllText(file).Should().Be(before);
        cursor = page.Rows.Single(r => r.Name == "Cursor");
        (cursor.HasAction, cursor.Problem).Should().Be((false, "A change for it waits on the Repairs page. Approve or reject it there."));
        (await _pc.ApproveAsync()).Run!.State.Should().Be(RepairRunState.Done);
        await page.LookCommand.ExecuteAsync(null);
        page.Rows.Single(r => r.Name == "Cursor").Should().Match<AssistantRow>(r => r.State == "Connected" && r.Action == "Disconnect" && !r.HasProblem && r.Starts.Contains("2.4.0") && !r.HasByHand);
    }

    [Fact]
    public void The_App_Can_Build_The_Page_And_Knows_The_Change()
    {
        using var host = TestAppHost.Build();
        host.Services.GetServices<IAgentPage>().OfType<AssistantsPage>().Single().Order.Should().Be(5);
        host.Services.GetRequiredService<IRepairBroker>().Kinds().Should().Contain(k => k.Operation == RepairOperations.ConnectClient && k.IsOn);
    }
}
