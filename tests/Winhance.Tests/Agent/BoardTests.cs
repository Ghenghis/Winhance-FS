using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Board;
using Winhance.Infrastructure.Features.AgentApp.Board;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Evidence;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Board;

/// <summary>The agent board (WF-29) on real files, laid out and written as HermesProof's own source does it.</summary>
public sealed class BoardTests : IDisposable
{
    /// <summary>A ledger made with Node's own JSON and SHA-256, by HermesProof's documented rule and not by Winhance: texts with
    /// quotes, an emoji cut in half, a control character and numbers that .NET writes differently.</summary>
    private static readonly string[] Entries =
    {
        """{"id":"ev_1","ts_utc":"2026-12-26T10:00:00.000Z","owner":"codex","task_id":null,"kind":"note","summary":"Grüße 🚢 \"quay\" C:\\x \u2028 </b>","data":{},"prev_entry_id":null,"prev_hash":null,"entry_hash":"c3bb4bf3d8db669a7e73d91c4f36afe05beb93b0dc64e0f4e6fa1395ac046eb6"}""",
        """{"id":"ev_2","ts_utc":"2026-12-26T10:05:00.000Z","owner":"claude","task_id":"WF-ART","kind":"gate","summary":"cut \ud83d","data":{"zeta":1,"Alpha":[1.5,1e+21,1e-7,123456789012345680000,0.30000000000000004,-5e-324,0.000001,true,null,[]],"\ud83d\ude00":"\u0001\t\u007f","\uffff":{"b":1,"a":{}}},"prev_entry_id":"ev_1","prev_hash":"c3bb4bf3d8db669a7e73d91c4f36afe05beb93b0dc64e0f4e6fa1395ac046eb6","entry_hash":"b05dfa887257e58756151a409f145d7517dac93566d17818a713ce7d1c7e1001"}""",
        """{"id":"ev_3","ts_utc":"2026-12-26T10:06:00.000Z","owner":"codex","task_id":"WF-ART","kind":"note","summary":"three","data":{"list":[{"y":2,"x":1}]},"prev_entry_id":"ev_2","prev_hash":"b05dfa887257e58756151a409f145d7517dac93566d17818a713ce7d1c7e1001","entry_hash":"4e0cbcebe15a7fbab40252b62995febd6f2ede681a37705af773e967972e7b9c"}""",
    };

    /// <summary>The third entry as a second server writes it that did not see the second, and the note that accepts it.</summary>
    private const string Fork = """{"id":"ev_3","ts_utc":"2026-12-26T10:06:00.000Z","owner":"codex","task_id":"WF-ART","kind":"note","summary":"three","data":{"list":[{"y":2,"x":1}]},"prev_entry_id":"ev_2","prev_hash":"c3bb4bf3d8db669a7e73d91c4f36afe05beb93b0dc64e0f4e6fa1395ac046eb6","entry_hash":"0351d4f34acc0d43586894229c639f0daf769855de534b7c0686775f5a973360"}""";

    private const string Checkpoint = """{"schema":1,"kind":"hermesproof_evidence_ledger_checkpoint","accepted_breaks":[{"index":2,"id":"ev_3","reason":"prev_hash","prev_entry_id":"ev_2","ts_utc":"2026-12-26T10:06:00.000Z","accepted_by":"doc"}],"checkpoint_hash":"6cd4190b1954e3a66ea2fbe45ddcb3237943d835620cf498d2b9d018cc737164"}""";

    private readonly EvidencePc _pc = new();
    private DateTime _now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
    private TimeSpan? _awakeFor;

    public void Dispose() => _pc.Dispose();

    private AgentBoard Board() => new(_pc.Volumes, new HermesBridge(_pc.Volumes, _pc.Store, () => _now), null, () => _now, () => _awakeFor);

    private string At(double minutesAgo) => _now.AddMinutes(-minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private void Put(string name, string text, string project = "Harbor Game") => _pc.Write(project, Path.Combine(HermesBridge.FolderName, name), text);

    private void Lock(string id, string file, string owner, double beat, double left, string task = "T-1", string project = "Harbor Game") =>
        Put($@"locks\{id}.lockdir\metadata.json", $$"""{"lock_id":"{{id}}","file":"{{file}}","owner":"{{owner}}","role":"agent","task_id":"{{task}}","reason":"","acquired_utc":"{{At(500)}}","heartbeat_utc":"{{At(beat)}}","expires_utc":"{{At(-left)}}","history":[]}""", project);

    private void Presence(string owner, string status, double seen, string? task = null, string? waits = null) =>
        Put($@"presence\{owner}.json", $$"""{"owner":"{{owner}}","role":"agent","status":"{{status}}","task_id":{{Json(task)}},"files":[],"note":"","waiting_on":{{Json(waits)}},"updated_utc":"{{At(seen)}}","expires_utc":"{{At(seen - 2)}}","ttl_seconds":120}""");

    private void Queued(string folder, string id, string? owner = null, double beat = 1, string more = "", string project = "Harbor Game") =>
        Put($@"tasks\{folder}\{id}.json", $$"""{"task_schema_version":1,"task_id":"{{id}}","title":"{{id}} title","claimed_by":{{Json(owner)}},"claimed_utc":{{Json(owner == null ? null : At(300))}},"heartbeat_utc":{{Json(owner == null ? null : At(beat))}},"ttl_minutes":120,"blocked_reason":null,"data":{}{{more}}}""", project);

    private void Letter(string owner, string id, string type, string from, double asked, string meta = "{}", string? answer = null) =>
        Put($@"inbox\{owner}\{id}.json", $$"""{"id":"{{id}}","status":"unread","type":"{{type}}","sender":"{{from}}","recipient":"{{owner}}","subject":"About {{type}}","files":[],"requires_ack":true,"metadata":{{meta}},"created_utc":"{{At(asked)}}","acked_utc":{{Json(answer == null ? null : At(0))}},"ack_status":{{Json(answer)}}}""");

    private void Handoff(string id, string from, string owner, string file, double asked, string status = "requested") =>
        Put($@"handoffs\{id}.json", $$"""{"id":"{{id}}","status":"{{status}}","requester":"{{from}}","current_owner":"{{owner}}","task_id":"T-1","files":["{{file}}"],"reason":"","requested_utc":"{{At(asked)}}","decision_utc":null}""");

    private static string Json(string? text) => text == null ? "null" : "\"" + text + "\"";

    private void Ledger(params string[] lines) => Put(@"evidence\ledger.ndjson", string.Concat(lines.Select(l => l + "\n")));

    [Fact]
    public void The_Board_Tells_Who_Works_On_What_And_Writes_Nothing()
    {
        var game = _pc.Game();
        _pc.Volumes.Pin(Directory.CreateDirectory(Path.Combine(_pc.Root, "Plain")).FullName);
        Presence("codex", "working", 1, "T-1");
        Presence("claude", "waiting", 3, null, "T-1");
        Presence("old", "idle", 6000);
        Lock("1a", "Assets/Art", "codex", 1, 89);
        Queued("claimed", "T-1", "codex");
        Queued("pending", "T-2", more: ",\"depends_on\":[\"T-1\",\"T-0\"]");
        Queued("done", "T-0", "codex", 400);
        Put(@"tasks\blocked\T-3.json", """{"task_schema_version":1,"task_id":"T-3","title":"Crane","claimed_by":"kilo","blocked_reason":"no licence","data":{}}""");
        Put(@"bug_tickets\b1.json", """{"ticket_schema_version":1,"ticket_id":"b1","title":"Boat sinks","severity":"high","status":"open","assignee":null,"release_blocker":true}""");
        Put(@"bug_tickets\b2.json", """{"ticket_schema_version":1,"ticket_id":"b2","title":"Fixed","severity":"critical","status":"closed"}""");
        Ledger(Entries);
        var folder = Path.Combine(_pc.Root, "Harbor Game");
        List<string> Files() => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).Order().ToList();
        var before = Files();

        var board = Board().Read();

        Files().Should().Equal(before);
        board.Projects.Single(p => p.Name == "Plain").Should().Match<BoardProject>(p => !p.HasCoordinator && p.Problem == null);
        var project = board.Projects.Single(p => p.ProjectId == game.Id);
        project.Should().Match<BoardProject>(p => p.HasCoordinator && p.KnowsAllTasks && p.Notes.Count == 0 && p.Ledger.State == LedgerState.Whole && p.Ledger.Detail == null);
        project.Agents.Select(a => (a.Name, a.Status, a.TaskId, a.WaitsFor)).Should().Equal(("codex", "working", "T-1", ""), ("claude", "waiting", "", "T-1"), ("old", "idle", "", ""));
        project.SeenUtc.Should().Be(_now.AddMinutes(-1));
        project.Tasks.Select(t => (t.Task.Id, t.Task.State, t.Task.Owner)).Should().BeEquivalentTo(new[] { ("T-1", "claimed", "codex"), ("T-2", "pending", ""), ("T-3", "blocked", "kilo"), ("T-0", "done", "codex") });
        project.Tasks.Single(t => t.Task.Id == "T-1").ExpiresUtc.Should().Be(_now.AddMinutes(119));
        project.Tasks.Single(t => t.Task.Id == "T-3").BlockedReason.Should().Be("no licence");
        project.Locks.Should().Equal(new HermesLock("Assets/Art", "codex", "T-1", _now.AddMinutes(89)));
        project.Tickets.Should().ContainSingle().Which.Should().Match<BoardTicket>(t => t.Id == "b1" && t.Severity == "high" && t.BlocksRelease);
        board.Findings.Should().BeEmpty();
    }

    [Fact]
    public void An_Agent_That_Only_Sends_Heartbeats_Or_Evidence_Is_Alive()
    {
        _pc.Game();
        Presence("codex", "working", 600);
        Presence("claude", "working", 600);
        Lock("1a", "Assets/Art", "codex", 2, 88);
        Lock("2b", "README.md", "claude", 100, 60);
        Board().Read().Findings.Should().ContainSingle(f => f.Kind == "silent_agent").Which.Agent.Should().Be("claude", "codex renews its locks");

        // The ledger's last entry of claude is from 10:05.
        _now = new DateTime(2026, 12, 26, 10, 15, 0, DateTimeKind.Utc);
        Presence("claude", "working", 600);
        Lock("2b", "README.md", "claude", 100, 60);
        Ledger(Entries);
        Board().Read().Projects.Single().Agents.Single(a => a.Name == "claude").SeenUtc.Should().Be(new DateTime(2026, 12, 26, 10, 5, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Only_Requests_That_Still_Need_An_Answer_Are_Shown()
    {
        _pc.Game();
        Lock("1a", "Assets/Art", "codex", 1, 89);
        Lock("2b", "README.md", "kilo", 1, 89);
        Handoff("handoff_1", "claude", "codex", "Assets/Art", 20);
        Letter("codex", "msg_1", "unlock_request", "claude", 20, """{"handoff_request_id":"handoff_1","needed_by_utc":null,"deadline_minutes":10}""");
        Handoff("handoff_2", "claude", "codex", "README.md", 90); // codex let it go, and kilo has it now
        Handoff("handoff_3", "claude", "codex", "Assets/Art", 90, "denied");
        foreach (var (owner, answer) in new[] { ("codex", (string?)null), ("kilo", "acknowledged") })
        {
            Letter(owner, "msg_help_" + owner, "assistance_request", "claude", 80, answer: answer);
        }

        Letter("codex", "msg_4", "assistance_request", "kilo", 70);
        Letter("kilo", "msg_5", "assistance_request", "kilo", 70, answer: "dismissed");
        Letter("codex", "msg_6", "note", "claude", 70);

        var board = Board().Read();

        board.Projects.Single().Requests.Select(r => (r.Id, r.Kind, r.From, To: r.To.Single())).Should().Equal(("msg_4", BoardRequestKind.Help, "kilo", "codex"), ("handoff_1", BoardRequestKind.Unlock, "claude", "codex"));
        board.Findings.Where(f => f.Kind == "no_answer").Select(f => f.Severity).Should().Equal(new[] { BoardSeverity.Medium, BoardSeverity.Low }, "the asker gave handoff_1 ten minutes");
    }

    [Fact]
    public void The_Ledger_Is_Checked_By_Its_Own_Hashes()
    {
        var game = _pc.Game();
        BoardLedger Now() => Board().Read().Projects.Single(p => p.ProjectId == game.Id).Ledger;

        Ledger(Entries);
        Now().Should().Be(new BoardLedger(LedgerState.Whole, null));
        Put(@"evidence\ledger.ndjson", string.Join('\n', Entries) + "\n" + Entries[2][..40]);
        Now().State.Should().Be(LedgerState.Whole, "its last line is still being written");
        Ledger("""{"id":"ev_0","summary":"from before there was a chain"}""", Entries[0], Entries[1], Entries[2]);
        Now().State.Should().Be(LedgerState.Whole);

        Ledger(Entries[0], Entries[1].Replace("gate", "note"), Entries[2]);
        Now().Should().Match<BoardLedger>(l => l.State == LedgerState.Broken && l.Detail!.StartsWith("Entry ev_2 of the evidence ledger was changed after it was written."));
        Ledger(Entries[0], Entries[2]);
        Now().Detail.Should().Be("Entry ev_3 of the evidence ledger does not follow the one before it.");
        Ledger(Entries[0], "{ damaged", Entries[1]);
        Now().Detail.Should().Be("Line 2 of the evidence ledger is damaged.");

        // A break the project documented is accepted, as it is by HermesProof, unless that note was changed itself.
        Ledger(Entries[0], Entries[1], Fork);
        Now().State.Should().Be(LedgerState.Broken);
        _pc.Write("Harbor Game", @"PROOF\evidence-ledger-checkpoints.json", Checkpoint);
        Now().Should().Match<BoardLedger>(l => l.State == LedgerState.Whole && l.Detail!.Contains("documented"));
        _pc.Write("Harbor Game", @"PROOF\evidence-ledger-checkpoints.json", Checkpoint.Replace("\"doc\"", "\"me\""));
        Now().State.Should().Be(LedgerState.Broken);
    }

    [Fact]
    public void A_Ledger_Too_Large_To_Check_At_Once_Says_So_And_Still_Shows_A_Break_At_Its_End()
    {
        _pc.Game();
        var file = Path.Combine(_pc.Root, "Harbor Game", HermesBridge.FolderName, "evidence", "ledger.ndjson");
        var most = Entries[1].Length + Entries[2].Length + 40;

        Ledger(Entries);
        HermesLedger.Check(file, _pc.Root, most).Ledger.Should().Match<BoardLedger>(l => l.State == LedgerState.Unchecked && l.Detail!.Contains("too large"));
        Ledger(Entries[0], Entries[1], Entries[2].Replace("three", "four"));
        HermesLedger.Check(file, _pc.Root, most).Ledger.State.Should().Be(LedgerState.Broken);

        // One endless entry is not read into memory; the ones around it still are.
        var endless = "{\"id\":\"ev_x\",\"data\":[" + new string('0', 5 << 20) + "]}";
        Ledger(Entries[0], endless, Entries[1], Entries[2]);
        HermesLedger.Check(file, _pc.Root).Ledger.Should().Match<BoardLedger>(l => l.State == LedgerState.Unchecked && l.Detail!.Contains("too large to check"));
        Ledger(Entries[0], endless, Entries[1].Replace("gate", "note"));
        HermesLedger.Check(file, _pc.Root).Ledger.State.Should().Be(LedgerState.Broken);
    }

    /// <summary>Numbers as Node writes them; every one is also what Node reads back.</summary>
    [Fact]
    public void Numbers_Are_Written_As_JavaScript_Writes_Them()
    {
        var expected = new[] { "1", "-1.5", "100", "100000000000000000000", "123456789012345680000", "1e+21", "1.7976931348623157e+308", "0.000001", "0.0000012", "1e-7", "1.25e-7", "5e-324", "0.30000000000000004", "4294967296.5", "1000000000000000", "10000000000000000", "123456789.125" };
        expected.Select(e => HermesJson.Number(double.Parse(e, System.Globalization.CultureInfo.InvariantCulture))).Should().Equal(expected);
        HermesJson.Number(-0.0).Should().Be("0");
    }

    [Fact]
    public void What_Cannot_Be_Read_Is_Told_And_Nothing_Is_Concluded_From_It()
    {
        _pc.Game();
        Presence("codex", "working", 1);
        Queued("pending", "T-1", more: ",\"depends_on\":[\"T-77\"]");
        Queued("pending", "T-2", more: ",\"depends_on\":[\"T-1\"]");
        var board = Board();
        board.Read().Findings.Should().ContainSingle(f => f.Kind == "waits_for_unknown");

        Put(@"tasks\pending\T-77.json", """{"task_schema_version":9,"task_id":"T-77","title":"from a later version"}""");
        Put(@"presence\half.json", """{"owner":"half","sta""");
        Put(@"presence\codex.json.1234.abcd.tmp", "not finished");
        Put(@"bug_tickets\b9.json", """{"ticket_schema_version":9,"ticket_id":"b9","status":"open"}""");
        var read = board.Read();

        read.Findings.Should().BeEmpty("T-77 may be the task that was not understood");
        var project = read.Projects.Single();
        project.KnowsAllTasks.Should().BeFalse();
        project.Tasks.Select(t => t.Task.Id).Should().BeEquivalentTo("T-1", "T-2");
        project.Tickets.Should().BeEmpty();
        project.Agents.Should().ContainSingle();
        project.Notes.Should().HaveCount(3).And.Contain(n => n.Contains("T-77")).And.Contain(n => n.Contains("half.json")).And.Contain(n => n.Contains("b9"));
    }

    /// <summary>Each of these once stopped the board of every project, and with it the app's background work.</summary>
    [Theory]
    [InlineData(@"tasks\claimed\T-1.json", """{"task_schema_version":1,"task_id":"T-1","claimed_by":"codex","heartbeat_utc":"9999-12-31T23:59:59Z","ttl_minutes":120}""")]
    [InlineData(@"inbox\codex\m.json", """{"id":"m","type":"handoff","sender":"a","recipient":"codex","subject":"s","requires_ack":true,"metadata":{"deadline_minutes":60},"created_utc":"9999-12-31T23:59:59Z"}""")]
    [InlineData(@"inbox\codex\m.json", """{"id":"m","type":"handoff","sender":"a","recipient":"codex","subject":"s","requires_ack":true,"metadata":{},"created_utc":"9999-12-31T23:59:59Z"}""")]
    public void A_Time_No_Agent_Can_Have_Written_Is_No_Time(string file, string text)
    {
        _pc.Game();
        Put(file, text);
        var state = Board().Read();
        state.Projects.Single().Should().Match<BoardProject>(p => p.HasCoordinator && p.Tasks.Count + p.Requests.Count == 1 && p.SeenUtc == null);
        state.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task After_Sleep_An_Agent_Gets_Its_Time_Before_It_Is_Called_Silent()
    {
        _pc.Game();
        Presence("codex", "working", 600);
        Lock("1a", "Assets/Art", "codex", 600, 50);
        Lock("2b", "README.md", "codex", 600, -500);
        var page = new BoardViewModel(Board(), _pc.Volumes);

        _awakeFor = TimeSpan.FromMinutes(2);
        await page.RefreshAsync();
        page.Findings.Should().BeEmpty();
        page.Projects.Single().Agents.Single().State.Should().Be("Working");

        _awakeFor = TimeSpan.FromMinutes(20);
        await page.RefreshAsync();
        page.Findings.Should().HaveCount(2);
        page.Projects.Single().Agents.Single().State.Should().Be("Silent");
        if (WindowsSleep.AwakeFor() is { } real)
        {
            real.Should().BePositive().And.BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(Environment.TickCount64), "that is how long Windows has run");
        }
    }

    [Fact]
    public void A_Board_Is_Read_Again_Only_When_A_File_Changed_And_Is_Empty_When_The_Drive_Went()
    {
        var game = _pc.Game();
        Presence("codex", "working", 1);
        Lock("1a", "Assets/Art", "codex", 1, 20);
        var board = Board();
        var first = board.Read().Projects.Single();
        _now = _now.AddMinutes(25);
        var later = board.Read();
        later.Projects.Single().Should().BeSameAs(first, "no file changed");
        later.Findings.Should().ContainSingle(f => f.Kind == "lock_ran_out", "time went on");

        Lock("1a", "Assets/Art", "codex", 0, 90);
        board.Read().Should().Match<BoardState>(s => s.Projects[0] != first && s.Findings.Count == 0);

        _pc.Drives.Set();
        board.Read().Projects.Should().ContainSingle().Which.Should().Match<BoardProject>(p => p.ProjectId == game.Id && p.Problem != null && !p.HasCoordinator && p.Agents.Count == 0 && p.Locks.Count == 0);
        _pc.Attach();
        board.Read().Projects.Single().Agents.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Task_That_Moves_While_It_Is_Read_Is_Never_Called_Unknown()
    {
        _pc.Game();
        Queued("pending", "T-1");
        Queued("pending", "T-2", more: ",\"depends_on\":[\"T-1\"]");
        var tasks = Path.Combine(_pc.Root, "Harbor Game", HermesBridge.FolderName, "tasks");
        Array.ForEach(new[] { "claimed", "done" }, f => Directory.CreateDirectory(Path.Combine(tasks, f)));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var moves = 0;
        var agent = Task.Run(() =>
        {
            for (var at = new[] { "pending", "claimed", "done" }; !stop.IsCancellationRequested; at = new[] { at[1], at[2], at[0] })
            {
                File.Move(Path.Combine(tasks, at[0], "T-1.json"), Path.Combine(tasks, at[1], "T-1.json"));
                moves++;
            }
        });

        var (board, reads) = (Board(), 0);
        for (; !agent.IsCompleted; reads++)
        {
            var state = board.Read();
            state.Projects.Single().HasCoordinator.Should().BeTrue();
            state.Findings.Should().NotContain(f => f.Kind == "waits_for_unknown");
        }

        await agent;
        reads.Should().BeGreaterThan(2, "each waits for a quiet moment that never comes");
        moves.Should().BeGreaterThan(5);
    }

    [Fact]
    public void A_Worktree_With_Its_Own_Coordination_Folder_Is_Found_Through_Git()
    {
        _pc.Game();
        Queued("pending", "T-1");
        var tree = Path.Combine(_pc.Root, "physics-tree");
        _pc.Write("Harbor Game", @".git\worktrees\physics\gitdir", Path.Combine(tree, ".git") + "\n");
        _pc.Write("Harbor Game", @".git\worktrees\physics\commondir", "../..\n");
        _pc.Write("Harbor Game", @".git\worktrees\away\gitdir", @"\\other-pc\share\tree\.git");
        _pc.Write("physics-tree", ".git", "gitdir: " + Path.Combine(_pc.Root, "Harbor Game", ".git", "worktrees", "physics"));
        _pc.Write("Shared", @".git\commondir", @"\\?\C:\other-pc");
        ProjectMarkers.Repository(Path.Combine(_pc.Root, "Shared")).Folder.Should().Be(Path.Combine(_pc.Root, "Shared", ".git"), "a place on the network is never asked");
        var board = Board();
        board.Read().Findings.Should().BeEmpty("the worktree has no folder of its own yet");

        Queued("claimed", "T-5", "codex", project: "physics-tree");
        board.Read().Findings.Should().ContainSingle().Which.Should().Match<BoardFinding>(f => f.Kind == "separate_folders" && f.What.Contains("\"Harbor Game\", physics-tree"));

        // Pinned itself it is the same finding, not a second one; and it stops when the work there is over.
        _pc.Volumes.Pin(tree);
        board.Read().Findings.Should().ContainSingle(f => f.Kind == "separate_folders");
        File.Delete(Path.Combine(tree, HermesBridge.FolderName, "tasks", "claimed", "T-5.json"));
        board.Read().Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task The_Watch_Tells_Each_Finding_Once_Even_After_A_Restart()
    {
        BoardFinding Finding(string id, BoardSeverity severity) => new(id, "silent_agent", severity, "prj-1", "Harbor", id + " is silent.", "Ask.", "HermesProof: ...");
        var state = new BoardState(_now, Array.Empty<BoardProject>(), new[] { Finding("bad", BoardSeverity.High), Finding("so-so", BoardSeverity.Medium), Finding("small", BoardSeverity.Low) });
        var board = new Mock<IAgentBoard>();
        board.Setup(b => b.Read(It.IsAny<CancellationToken>())).Returns(() => state);
        var notices = new List<Notice>();
        var bar = new Mock<INoticeService>();
        bar.Setup(b => b.Post(It.IsAny<Notice>())).Callback<Notice>(notices.Add);
        var data = Path.Combine(_pc.Root, "watch");
        AgentWatchService Watch(IAutomaticFeatures? features = null) => new(board.Object, bar.Object, features, folder: data, clock: () => _now, interval: TimeSpan.FromMilliseconds(20));

        using var watch = Watch();
        watch.Look().Select(n => n.Message).Should().Equal("Harbor: so-so is silent. See File Manager > Projects > Agents.", "Harbor: bad is silent. See File Manager > Projects > Agents.");
        notices.Should().HaveCount(2).And.OnlyContain(n => n.Kind == NoticeKind.AgentNeedsLook);
        state = state with { Findings = Array.Empty<BoardFinding>() };
        watch.Look().Should().BeEmpty();
        state = state with { Findings = new[] { Finding("bad", BoardSeverity.High), Finding("new", BoardSeverity.Medium) } };
        using var restarted = Watch();
        restarted.Look().Should().ContainSingle().Which.Message.Should().Contain("new is silent");

        // Off on the Automatic page it does not even look; on again it does.
        var on = false;
        var features = new Mock<IAutomaticFeatures>();
        features.Setup(f => f.IsOn(AutomaticFeatureIds.AgentWatch)).Returns(() => on);
        board.Invocations.Clear();
        using var switched = Watch(features.Object);
        await switched.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        board.Invocations.Should().BeEmpty();
        on = true;
        await EvidencePc.Until(() => board.Invocations.Count > 0);
        await switched.StopAsync(CancellationToken.None);
        features.Verify(f => f.Report(AutomaticFeatureIds.AgentWatch, It.IsAny<string>()));
    }

    [Fact]
    public void Only_The_App_Watches()
    {
        bool Watches(bool inApp) => new ServiceCollection().AddAgentContract(inApp).Any(s => s.ServiceType == typeof(AgentWatchService));
        Watches(inApp: true).Should().BeTrue();
        Watches(inApp: false).Should().BeFalse();
    }

    [Fact]
    public async Task The_Page_Shows_Findings_First_And_Copies_A_Ready_Message()
    {
        var page = new BoardViewModel(Board(), _pc.Volumes);
        await page.RefreshAsync();
        page.IsEmpty.Should().BeTrue();

        _pc.Game();
        Presence("codex", "working", 40, "T-1");
        Presence("claude", "idle", 5000);
        Lock("1a", "Assets/Art", "codex", 40, 50);
        Queued("claimed", "T-1", "codex", 40);
        Queued("pending", "T-2", more: ",\"depends_on\":[\"T-1\"]");
        await page.RefreshAsync();

        page.IsEmpty.Should().BeFalse();
        var finding = page.Findings.Should().ContainSingle().Subject;
        finding.Severity.Should().Be("Important");
        string? copied = null;
        page.SetClipboard = text => copied = text;
        page.CopyMessageCommand.Execute(finding);
        copied.Should().StartWith("HermesProof: you still hold a lock on Assets/Art, and the task T-1");
        page.Status.Should().Contain("codex");
        var row = page.Projects.Single();
        string? opened = null;
        page.OpenAt = folder => (opened = folder) != null;
        await page.OpenProjectCommand.ExecuteAsync(row);
        opened.Should().Be(Path.Combine(_pc.Root, "Harbor Game"));
        row.Agents.Select(a => (a.Title, a.State)).Should().Equal(new[] { ("codex", "Silent"), ("Agents not seen for a day: 1", "") }, "what it said 40 minutes ago is not so now");
        row.Tasks.Select(t => t.State).Should().BeEquivalentTo("In work: codex", "Cannot start yet");
        var task = row.Tasks[1];

        Lock("2b", "README.md", "codex", 40, 50);
        await page.RefreshAsync();
        page.Projects.Single().Should().BeSameAs(row);
        row.Locks.Should().HaveCount(2);
        row.Tasks[1].Should().BeSameAs(task, "what did not change stays, and with it the place on the page");
        page.Status.Should().Contain("codex", "a quiet look does not take the answer away");
    }
}
