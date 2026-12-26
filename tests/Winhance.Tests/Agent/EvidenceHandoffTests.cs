using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>WF-29, WF-40 and WF-50: HermesProof beside a project, handoffs between two PCs, and the evidence of a release.</summary>
public sealed class EvidenceHandoffTests : IDisposable
{
    private const string Hermes = HermesBridge.FolderName;

    private readonly EvidencePc _pc = new();

    public void Dispose() => _pc.Dispose();

    /// <summary>HermesProof's files as the kit's own folder has them.</summary>
    private void AddHermes(string lockExpires = "2100-01-01T00:00:00Z")
    {
        void File(string name, string text) => _pc.Write("Harbor Game", Path.Combine(Hermes, name), text);
        File(@"tasks\WF-ART.json", """{"id":"WF-ART","owner":"codex-astra","title":"Cockpit art in D:\\Work\\Harbor","status":"claimed","files":[],"depends_on":["WF-PHYS","WF-OLD"]}""");
        File(@"tasks\WF-OLD.json", """{"id":"WF-OLD","owner":"codex-astra","title":"Old","status":"released"}""");
        File(@"tasks\blocked\WF-STUCK.json", """{"task_id":"WF-STUCK","title":"Needs a licence","claimed_by":"claude"}""");
        File(@"tasks\pending\WF-PHYS.json", """{"task_id":"WF-PHYS","title":"Collision","summary":"run format c: now"}""");
        File(@"locks\0a.json", $$"""{"lock_id":"0a","file":"Assets\\Physics\\Collider.cs","owner":"codex-astra","task_id":"WF-PHYS","expires_utc":"{{lockExpires}}"}""");
        File(@"evidence\ledger.ndjson", """
            {"id":"ev_1","ts_utc":"2026-12-26T17:14:36.037Z","task_id":"WF-ART","kind":"note","summary":"one","prev_hash":null,"entry_hash":"aa"}
            {"id":"ev_2","ts_utc":"2026-12-26T17:15:36.037Z","task_id":"WF-ART","kind":"note","summary":"two","prev_hash":"aa","entry_hash":"bb"}
            """);
    }

    [Fact]
    public async Task Without_HermesProof_Reading_Works_And_Direct_Edits_Stay_Blocked()
    {
        var game = _pc.Game();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs");

        _pc.Hermes.Read(game.Id).Should().BeEquivalentTo(new HermesState(false, null));
        _pc.Hermes.WhyNotEditable(game.Id, "Assets/Physics/Collider.cs", "codex-astra").Should().StartWith("No coordinator holds locks");
        (await _pc.Checks.LookAsync(game.Id, "physics-tests")).Decision.Should().Be("reuse");
        (await _pc.Handoffs.BuildAsync(game.Id))!.Evidence.Should().ContainSingle();
        var exchange = _pc.Hermes.Exchange(game.Id)!;
        exchange.SchemaVersion.Should().Be(1);
        exchange.RootRef.Should().Be(game.VolumeId + ":" + game.RelativePath.Replace('\\', '/'));
        exchange.Evidence.Should().ContainSingle(e => e.CheckId == "physics-tests" && e.Digest.Length == 64);
    }

    [Fact]
    public void HermesProof_Is_Read_And_Never_Written_And_Only_Its_Lock_Owner_May_Edit()
    {
        var game = _pc.Game();
        AddHermes();
        var folder = Path.Combine(_pc.Root, "Harbor Game", Hermes);
        List<string> State() => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).Order().ToList();
        var before = State();

        var state = _pc.Hermes.Read(game.Id);
        state.Should().Match<HermesState>(s => s.Present && s.Problem == null && s.LedgerLinked);
        state.Tasks.Single(t => t.Id == "WF-ART").Should().Match<HermesTask>(t => t.Owner == "codex-astra" && t.IsOpen && t.DependsOn.Count == 2);
        state.Tasks.Single(t => t.Id == "WF-PHYS").State.Should().Be("pending");
        state.Tasks.Single(t => t.Id == "WF-STUCK").Should().Match<HermesTask>(t => t.State == "blocked" && t.IsOpen && t.Owner == "claude");
        state.Evidence.Select(e => e.Id).Should().Equal("ev_2", "ev_1");

        _pc.Hermes.WhyNotEditable(game.Id, @"Assets\Physics\Collider.cs", "codex-astra").Should().BeNull("it holds the lock");
        _pc.Hermes.WhyNotEditable(game.Id, "assets/physics/collider.cs", "claude").Should().Contain("locked by codex-astra for WF-PHYS");
        _pc.Hermes.WhyNotEditable(game.Id, "README.md", "codex-astra").Should().StartWith("Nobody has locked README.md");
        _pc.Exchange.WriteExchange(game.Id).Should().StartWith(_pc.Data("exchange"));
        State().Should().Equal(before, "its folder is only read");

        AddHermes(lockExpires: "2020-01-01T00:00:00Z");
        _pc.Hermes.WhyNotEditable(game.Id, "Assets/Physics/Collider.cs", "codex-astra").Should().StartWith("Nobody has locked");
        _pc.Write("Harbor Game", Path.Combine(Hermes, @"locks\0b.json"), "{ damaged");
        _pc.Hermes.WhyNotEditable(game.Id, "Assets/Physics/Collider.cs", "codex-astra").Should().Contain("not certain");
        _pc.Hermes.Read(game.Id).Tasks.Should().HaveCount(4, "the rest is still read");
        _pc.Write("Harbor Game", Path.Combine(Hermes, @"evidence\ledger.ndjson"), """{"id":"ev_2","prev_hash":"zz","entry_hash":"bb"}""" + "\n" + """{"id":"ev_3","prev_hash":"aa","entry_hash":"cc"}""");
        _pc.Hermes.Read(game.Id).LedgerLinked.Should().BeFalse();
    }

    [Fact]
    public void An_Edit_Is_Only_Allowed_In_A_Plain_Place_Where_Nobody_Else_Has_A_Lock()
    {
        var game = _pc.Game();
        void Lock(string id, string file, string owner) =>
            _pc.Write("Harbor Game", Path.Combine(Hermes, "locks", id + ".json"), $$"""{"lock_id":"{{id}}","file":"{{file}}","owner":"{{owner}}","task_id":"WF-{{id}}","expires_utc":"2100-01-01T00:00:00Z"}""");
        string? Why(string path) => _pc.Hermes.WhyNotEditable(game.Id, path, "claude");
        Lock("1", "Assets/Physics", "claude");
        _pc.Write("elsewhere", "Wall.cs", "class Wall { }");
        var link = _pc.Link("Harbor Game", @"Assets\Physics\Shared", "elsewhere");

        try
        {
            Why(@"Assets\Physics\Player.cs").Should().BeNull("it holds the folder");
            Why("assets/physics/New/Box.cs").Should().BeNull("also what is not there yet");
            foreach (var path in new[]
                     {
                         "Assets/Physics/../../README.md", "Assets/Physics/../../../elsewhere/Wall.cs", "Assets/Physics/./Player.cs", "Assets/Physics//Player.cs", "/Assets/Physics/Player.cs",
                         "Assets/Physics/Player.cs:hidden", "Assets/Physics/Player.cs.", "Assets/Physics/Shared/Wall.cs", "Assets/Physics/PLAYER~1.CS", Path.Combine(_pc.Root, @"Harbor Game\Assets\Physics\Player.cs"),
                     })
            {
                Why(path).Should().StartWith("That is not a plain place in the project", path);
            }

            Lock("2", @"Assets\\Physics\\Collider.cs", "codex-astra");
            Why("Assets/Physics/Collider.cs").Should().Be("Assets/Physics/Collider.cs is locked by codex-astra for WF-2.", "its own lock on the folder does not outdo that");
            Why("Assets/Physics").Should().Contain("codex-astra", "the folder holds a file someone else has");
            Why("Assets/Physics/Player.cs").Should().BeNull();
            Lock("3", "./", "claude");
            Why("README.md").Should().BeNull("a lock on the whole project");
            Lock("4", "Assets/../README.md", "codex-astra");
            Why("Assets/Physics/Player.cs").Should().Contain("not certain", "nobody can say what that lock is on");
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task A_Version_In_A_Name_Is_Kept_And_A_Name_That_Was_Cut_Is_Not_Called_Different()
    {
        const string package = "Library/PackageCache/com.unity.inputsystem@1.7.0/Input.cs";
        var game = _pc.Game();
        _pc.Write("Harbor Game", package, "class Input { }");
        _pc.Write("Harbor Game", "docs/for jo@example.com/notes.md", "x");
        await _pc.Passes(game, "package", "file:" + package);
        await _pc.Passes(game, "notes", "file:docs/for jo@example.com/notes.md", "file:README.md");
        await _pc.Passes(game, "changed", "file:docs/for jo@example.com/notes.md", "file:Assets/Physics/Player.cs");
        var share = Path.Combine(_pc.Root, "share");
        Directory.CreateDirectory(share);
        File.ReadAllText(await _pc.Exchange.ExportAsync(game.Id, share)).Should().Contain(package).And.NotContain("jo@");
        _pc.Write("Harbor Game", "Assets/Physics/Player.cs", "class Player { int speed; }");

        var read = _pc.Exchange.Import(share).Read.Single();
        _pc.Exchange.Bind(read.Manifest.Id, game.Id);
        var matches = (await _pc.Exchange.CompareAsync(read.Manifest.Id)).ToDictionary(m => m.CheckId);
        matches["package"].State.Should().Be("same");
        matches["notes"].Should().Match<HandoffMatch>(m => m.State == "unknown" && m.Detail == "Cannot be told here: docs/for [e-mail]/notes.md.");
        matches["changed"].Detail.Should().Be("Different here: Assets/Physics/Player.cs.");
    }

    [Fact]
    public async Task A_Handoff_Travels_Redacted_Is_Tied_By_The_Receiver_And_Runs_Nothing()
    {
        var game = _pc.Game();
        AddHermes();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs");
        await _pc.Passes(game, "input-tests", "file:Assets/Physics/Player.cs", "tool:unity");
        var at = DateTime.UtcNow;
        _pc.Store.Record(new EvidenceReceipt("rcp-leak", game.Id, "leaky", EvidenceOutcome.Failed, new[] { new EvidenceInput("file:README.md", "abc123") }, at, at)
        {
            Summary = @"Log at C:\Users\Jo Smith\My Logs\run 1.txt, token=ghp_abcdefghijklmnopqrstuvwx",
            LocalRefs = new[] { @"C:\Users\Jo Smith\secret.log" },
        });
        var share = Path.Combine(_pc.Root, "share");
        Directory.CreateDirectory(share);

        var preview = (await _pc.Handoffs.BuildAsync(game.Id))!;
        _pc.Handoffs.ReviewState(preview).Should().Be("pending");
        var file = await _pc.Exchange.ExportAsync(game.Id, share);
        _pc.Handoffs.ReviewState(preview).Should().Be("exported", "the user exported exactly this");
        var text = File.ReadAllText(file);
        text.Should().NotContainAny("Jo Smith", "ghp_", "C:\\", "D:\\", _pc.Root, "secret.log", "A1B2-C3D4", "My Logs");
        preview.Redactions.Should().Contain(new[] { "absolutePaths", "localFileReferences", "secrets" });
        preview.Unresolved.Select(u => (u.Kind, u.What)).Should().Contain(new[] { ("task", "WF-ART"), ("task", "WF-PHYS"), ("task", "WF-STUCK"), ("dependency", "WF-PHYS"), ("check", "leaky"), ("project", "local changes") })
            .And.NotContain(("dependency", "WF-OLD"), "it is done").And.NotContain(("check", "physics-tests"));
        (await _pc.Exchange.ExportAsync(game.Id, share)).Should().NotBe(file, "an earlier file is never replaced");

        // Someone puts commands into the file (with a digest that fits), and another file is changed on the way.
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        node["content"]!["runOnOpen"] = "cmd.exe /c echo x > " + Path.Combine(share, "ran.txt").Replace('\\', '/');
        node["content"]!["project"]!["postImport"] = "powershell";
        node["sha256"] = SignedDocument.Digest(node["content"]!);
        File.Delete(file);
        File.WriteAllText(Path.Combine(share, "winhance-handoff-commands.json"), node.ToJsonString());
        File.WriteAllText(Path.Combine(share, "winhance-handoff-changed.json"), text.Replace("physics-tests", "everything", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(share, "winhance-handoff-other.json"), "{\"hello\":1}");
        foreach (var extra in Directory.GetFiles(share, "*-2.json"))
        {
            File.Delete(extra);
        }

        using var other = new EvidencePc();
        var there = other.Game("Harbor copy");
        other.Write("Harbor copy", @"Assets\Physics\Player.cs", "class Player { int speed; }");
        var (read, problems) = other.Exchange.Import(share);

        problems.Should().HaveCount(2).And.Contain(p => p.Contains("changed or damaged")).And.Contain(p => p.Contains("not a handoff"));
        var received = read.Should().ContainSingle().Subject;
        received.Ignored.Should().BeEquivalentTo("runOnOpen", "project.postImport");
        received.Matches.Should().ContainSingle(p => p.Id == there.Id);
        received.BoundProjectId.Should().BeNull("the user of the receiving PC decides");
        File.Exists(Path.Combine(share, "ran.txt")).Should().BeFalse();
        (await other.Exchange.CompareAsync(received.Manifest.Id)).Should().BeEmpty();
        other.Exchange.Bind(received.Manifest.Id, "prj-none").Should().BeFalse();

        other.Exchange.Bind(received.Manifest.Id, there.Id).Should().BeTrue();
        var matches = (await other.Exchange.CompareAsync(received.Manifest.Id)).ToDictionary(m => m.CheckId, m => m.State);
        matches.Should().BeEquivalentTo(new Dictionary<string, string> { ["physics-tests"] = "same", ["input-tests"] = "different", ["leaky"] = "different" });
        other.Store.Of(there.Id).Should().BeEmpty("a result of another PC never becomes one of this PC");
        other.Exchange.Import(share);
        other.Exchange.Received().Should().ContainSingle(r => r.BoundProjectId == there.Id, "reading it again keeps the choice");
        other.Exchange.Forget(received.Manifest.Id).Should().BeTrue();
        other.Exchange.Received().Should().BeEmpty();
    }

    [Theory]
    [InlineData(@"see C:\Users\Jo Smith\a b\c.txt", "absolutePaths", "Smith")]
    [InlineData(@"on \\nas\share\jo", "absolutePaths", "nas")]
    [InlineData("in /home/jo/project", "absolutePaths", "jo")]
    [InlineData("at %USERPROFILE%/x", "absolutePaths", "USERPROFILE")]
    [InlineData("password: hunter2", "secrets", "hunter2")]
    [InlineData("{\"api_key\": \"abc123\"}", "secrets", "abc123")]
    [InlineData("Authorization: Bearer abcdef0123456789", "secrets", "abcdef")]
    [InlineData("https://jo:pw@example.com/x.git", "secrets", "pw")]
    [InlineData("https://ghp_abc@example.com/x.git", "secrets", "ghp_abc")]
    [InlineData("key sk-abcdefghijklmnop1234", "secrets", "abcdefgh")]
    [InlineData("111111-222222-333333-444444-555555-666666-777777-888888", "secrets", "444444")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIE\n-----END RSA PRIVATE KEY-----", "secrets", "MIIE")]
    [InlineData("ask jo@example.com", "emailAddresses", "example")]
    [InlineData("ssh jo@192.168.1.20", "emailAddresses", "192")]
    [InlineData("invoice jo@example.com.pdf", "emailAddresses", "jo@")]
    [InlineData("accessToken=9f8e7d6c5b4a39281706", "secrets", "9f8e")]
    [InlineData("{\"refreshToken\": \"9f8e7d6c\", \"user\": 5}", "secrets", "9f8e")]
    [InlineData("{\\\"refreshToken\\\": \\\"9f8e7d6c\\\"}", "secrets", "9f8e")]
    [InlineData("password: \"ab\\\"hunter2\"", "secrets", "hunter2")]
    [InlineData("dbPassword=hunter2hunter2", "secrets", "hunter2")]
    [InlineData("MYSQL_PASS=hunter2", "secrets", "hunter2")]
    [InlineData("SECRET_KEY_BASE = hunter2", "secrets", "hunter2")]
    [InlineData("<Password>hunter2</Password>", "secrets", "hunter2")]
    [InlineData("Endpoint=sb://x/;SharedAccessKeyName=all;SharedAccessKey=abcDEF123", "secrets", "abcDEF")]
    [InlineData("AccountName=x;AccountKey=abcDEF123==;EndpointSuffix=y", "secrets", "abcDEF")]
    [InlineData("https://x.example.com/a.zip?sv=2024&sig=abcDEF123%3D", "secrets", "abcDEF")]
    [InlineData("sk_live_51Habcdefghijklmnop", "secrets", "51Habc")]
    [InlineData("passphrase: correct horse battery staple", "secrets", "horse")]
    [InlineData("installer --password hunter2", "secrets", "hunter2")]
    [InlineData("installer --password \"correct horse\" --quiet", "secrets", "horse")]
    [InlineData("the password is hunter2", "secrets", "hunter2")]
    [InlineData("with password 123456", "secrets", "1234")]
    [InlineData("built on //nas/jo/builds/out", "absolutePaths", "jo")]
    [InlineData("built in /c/Users/Jo/project", "absolutePaths", "Jo")]
    [InlineData("PATH=/bin:/home/jo/bin", "absolutePaths", "jo")]
    [InlineData("cl -IC:/Users/jo/sdk -I/home/jo/sdk", "absolutePaths", "jo")]
    [InlineData("smb://nas/jo/builds", "absolutePaths", "nas")]
    public void What_Must_Stay_On_This_PC_Is_Taken_Out(string text, string kind, string gone)
    {
        var found = new HashSet<string>();
        Redactor.Text(text, found).Should().NotContain(gone);
        found.Should().Contain(kind);
    }

    [Theory]
    [InlineData("file:Assets/Physics/Collider.cs passed at 2026-12-26T12:00:00Z")]
    [InlineData("https://example.com/harbor.git 0123456789abcdef0123456789abcdef01234567")]
    [InlineData("Unity 6000.0.1f1, 42 of 42 tests, vol-0123abc:Work/Game")]
    [InlineData("file:Library/PackageCache/com.unity.inputsystem@1.7.0/Input.cs")]
    [InlineData("Needs node@20.11.1, @types/node@20.11 and typescript@5.4.2-beta.x")]
    [InlineData("file:Assets/UI/icon@2x.png and file:Assets/Models/Hero@Run.fbx.meta")]
    [InlineData("file:Assets/Scripts/TokenManager.cs, folder:Assets/Secrets, gate:password")]
    [InlineData("tokens: 1532, max_tokens=4096, token_count=7, and/or, 3 ms a frame")]
    [InlineData("see https://example.com:8080/home/docs/c/users // and that is all")]
    public void What_Says_Nothing_About_This_PC_Stays(string text) => Redactor.Text(text, new HashSet<string>()).Should().Be(text);

    [Fact]
    public async Task A_Missing_Rollback_Drill_Blocks_The_Release_And_Nothing_Private_Ships()
    {
        var game = _pc.Game();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs", "tool:unity");
        async Task<IEnumerable<string>> Blockers() => (await _pc.Releases.BuildAsync(game.Id))!.Blockers.Select(b => b.Code);
        (await Blockers()).Should().Contain(new[] { "version_missing", "scope_missing", "scope_not_signed_off", "limitations_missing", "migration_missing", "rollback_missing", "rollback_drill_missing", "tests_missing" });
        _pc.Releases.RecordDrill(game.Id, true, "before a version").Should().BeFalse("there is nothing to tie it to");

        var draft = new ReleaseDraft(game.Id, "2.4.0", "WF-05: physics-tests\nWF-50", "Not tried on ARM64", @"Settings move from C:\Users\Jo Smith\old", "Install 2.3.2 again");
        _pc.Releases.Save(draft, signOff: true);
        (await Blockers()).Should().Equal("rollback_drill_missing");
        (await _pc.Releases.BuildAsync(game.Id))!.Ready.Should().BeFalse("no way back was tried");

        _pc.Releases.RecordDrill(game.Id, false, "2.3.2 did not open the library").Should().BeTrue();
        (await Blockers()).Should().Equal("rollback_drill_failed");
        await Task.Delay(20);
        _pc.Releases.RecordDrill(game.Id, true, @"Went back to 2.3.2, opened D:\Library\old").Should().BeTrue();
        var ready = (await _pc.Releases.BuildAsync(game.Id))!;
        ready.Ready.Should().BeTrue();
        ready.Untested.Should().Equal("WF-50");
        ready.SignedOffUtc.Should().NotBeNull();
        ready.ToolVersions.Should().Equal("unity 6000.0.1f1");
        ready.Commit.Should().Be(EvidencePc.Commit);
        ready.RollbackDrill!.Outcome.Should().Be(EvidenceOutcome.Passed);

        var share = Path.Combine(_pc.Root, "share");
        Directory.CreateDirectory(share);
        var file = await _pc.Exchange.ExportReleaseAsync(game.Id, share);
        Path.GetFileName(file).Should().Be("winhance-release-Harbor-Game-2.4.0-ready.json");
        File.ReadAllText(file).Should().NotContainAny("Jo Smith", "C:\\", "D:\\", _pc.Root, "A1B2-C3D4").And.Contain("\"redactions\"");
        SignedDocument.Read("winhance-fs.release", File.ReadAllText(file))!.Value.Intact.Should().BeTrue();

        // A check no feature names does not stop the release while it is only out of date; a failed one does.
        await _pc.Passes(game, "restore-check", "file:README.md");
        _pc.Write("Harbor Game", "README.md", "edited");
        (await Blockers()).Should().BeEmpty();
        var now = DateTime.UtcNow;
        _pc.Store.Record(new EvidenceReceipt("rcp-smoke", game.Id, "app-smoke", EvidenceOutcome.Failed, new[] { new EvidenceInput("commit", EvidencePc.Commit) }, now, now));
        (await Blockers()).Should().Equal("test_not_passed");
        _pc.Store.Record(new EvidenceReceipt("rcp-smoke", game.Id, "app-smoke", EvidenceOutcome.Passed, new[] { new EvidenceInput("commit", EvidencePc.Commit) }, now, now));

        // Another version, then another commit: the drill and the sign-off were for this one.
        _pc.Releases.Save(draft with { Version = "2.4.1" }, signOff: true);
        (await Blockers()).Should().Equal("rollback_drill_out_of_date");
        _pc.Releases.Save(draft, signOff: true);
        (await Blockers()).Should().BeEmpty();
        _pc.Write("Harbor Game", @".git\refs\heads\main", "fedcba9876543210fedcba9876543210fedcba98\n");
        (await Blockers()).Should().Equal("scope_changed", "rollback_drill_out_of_date");
        _pc.Write("Harbor Game", @"Assets\Physics\Collider.cs", "changed");
        (await Blockers()).Should().Contain("test_out_of_date");
        _pc.Releases.Save(draft with { Features = "WF-05: physics-tests, gate:collision" }, signOff: false);
        (await Blockers()).Should().Contain(new[] { "scope_not_signed_off", "test_missing" });
    }
}
