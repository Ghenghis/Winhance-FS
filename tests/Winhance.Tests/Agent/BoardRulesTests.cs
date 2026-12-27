using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Board;
using Xunit;

namespace Winhance.Tests.Agent.Board;

/// <summary>What on the agent board needs somebody (WF-29): each rule on made-up boards, without a file.</summary>
public sealed class BoardRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime Ago(double minutes) => Now.AddMinutes(-minutes);

    private static BoardProject Project(string name = "Harbor") => new("prj-" + name, name) { HasCoordinator = true, KnowsAllTasks = true, Place = "place-" + name };

    private static BoardAgent Agent(string name, double minutesAgo, string status = "working") => new(name, status) { SeenUtc = Ago(minutesAgo) };

    private static HermesLock Lock(string file, string owner, double minutesLeft, string task = "T-1") => new(file, owner, task, Now.AddMinutes(minutesLeft));

    private static BoardTask Open(string id, string state = "pending", string owner = "", params string[] needs) => new(new HermesTask(id, "x", owner, state, needs));

    [Fact]
    public void An_Agent_Is_Silent_Only_When_It_Was_Heard_Before_And_Still_Holds_Something()
    {
        var project = Project() with { Agents = new[] { Agent("codex", 20) }, Locks = new[] { Lock("Assets/Art", "codex", 30), Lock("README.md", "claude", 30) } };
        var found = BoardRules.SilentAgents(project, Now).Should().ContainSingle().Subject;
        found.Should().Match<BoardFinding>(f => f.Kind == "silent_agent" && f.Severity == BoardSeverity.Medium && f.Agent == "codex" && f.SinceUtc == Ago(20));
        found.What.Should().Contain("codex").And.Contain("Assets/Art").And.NotContain("README.md");
        found.Message.Should().StartWith("HermesProof: ").And.Contain("Assets/Art").And.Contain("2026-12-26 11:40 UTC").And.Contain("hermes_heartbeat")
            .And.Contain("do not complete or release the task", "HermesProof counts a released task of its queue as done").And.NotContain("hermes_release_task");

        BoardRules.SilentAgents(project with { Agents = new[] { Agent("codex", 14) } }, Now).Should().BeEmpty("a build may take that long");
        BoardRules.SilentAgents(project with { Agents = new[] { Agent("codex", 20) with { QuietUntilUtc = Now.AddHours(1) } } }, Now).Should().BeEmpty("it said how long it would be quiet");
        BoardRules.SilentAgents(project with { Agents = new[] { Agent("codex", 0) with { SeenUtc = null } } }, Now).Should().BeEmpty("nobody knows when it was last there");
        BoardRules.SilentAgents(project with { Locks = Array.Empty<HermesLock>() }, Now).Should().BeEmpty("it holds nothing up");
        BoardRules.IsSilent(Agent("codex", 600, "done"), Now).Should().BeFalse("it said good-bye");
        BoardRules.SilentAgents(project with { Agents = new[] { Agent("codex", 20, "done") } }, Now).Single().What.Should().Be("codex said that it is done, but still holds a lock on Assets/Art.");
        BoardRules.SilentAgents(project with { Locks = new[] { Lock("Assets/Art", "codex", -1) } }, Now).Should().BeEmpty("what ran out is told as that");
        BoardRules.SilentAgents(project with { Locks = Array.Empty<HermesLock>(), Tasks = new[] { Open("T-1", "claimed", "codex") } }, Now).Single().What.Should().Contain("the task T-1");

        var waited = new[]
        {
            project with { Requests = new[] { new BoardRequest("handoff_1", BoardRequestKind.Unlock, "claude", new[] { "codex" }, "Assets/Art", Ago(1), null) } },
            project with { Tasks = new[] { Open("T-1", "claimed", "codex"), Open("T-2", "pending", "", "T-1") } },
            project with { Agents = new[] { Agent("codex", 20), Agent("claude", 1, "waiting") with { WaitsFor = "codex" } } },
        };
        waited.Select(p => BoardRules.SilentAgents(p, Now).Single().Severity).Should().OnlyContain(s => s == BoardSeverity.High, "others cannot go on");
    }

    [Fact]
    public void What_Ran_Out_Is_Told_Once_For_Each_Agent_And_Task()
    {
        var project = Project() with
        {
            Locks = new[] { Lock("a.cs", "codex", -5), Lock("b.cs", "codex", -9), Lock("c.cs", "codex", 5), Lock("d.cs", "claude", -1, "T-2"), new HermesLock("e.cs", "claude", "T-3", null) },
            Tasks = new[] { Open("T-1", "claimed", "codex") with { ExpiresUtc = Ago(3) }, Open("T-2", "claimed", "claude") with { ExpiresUtc = Now.AddMinutes(3) }, Open("T-4", "claimed", "claude") },
        };

        var found = BoardRules.RanOut(project, Now).ToList();

        found.Select(f => (f.Kind, f.Agent)).Should().Equal(("lock_ran_out", "codex"), ("lock_ran_out", "claude"), ("claim_ran_out", "codex"));
        found[0].What.Should().Contain("a.cs, b.cs").And.NotContain("c.cs");
        found[0].SinceUtc.Should().Be(Ago(9));
        found[0].Message.Should().Contain("your lock on a.cs, b.cs ran out").And.Contain("hermes_recover_stale_locks");
        found[2].Message.Should().Contain("T-1").And.Contain("hermes_recover_stale_tasks");
    }

    [Fact]
    public void Tasks_That_Wait_For_Each_Other_Are_One_Finding_And_Those_Behind_Them_Are_Not_In_It()
    {
        var project = Project() with { Tasks = new[] { Open("A", "pending", "", "B"), Open("B", "claimed", "codex", "C"), Open("C", "pending", "", "A"), Open("Behind", "pending", "", "A"), Open("Self", "pending", "", "Self"), Open("Free") } };

        var found = BoardRules.StuckTasks(project, Now).ToList();

        found.Should().HaveCount(2).And.OnlyContain(f => f.Kind == "waits_in_circle" && f.Severity == BoardSeverity.High && f.Message.Contains("Do not edit HermesProof's files"), "it has no tool that changes a dependency");
        found.Select(f => f.What).Should().Contain(w => w.Contains("A, B, C")).And.Contain(w => w.Contains("Self waits for itself")).And.NotContain(w => w.Contains("Behind"));
    }

    [Fact]
    public void Waiting_For_Something_Done_Or_Unknown_Is_Told_Only_When_It_Is_Certain()
    {
        var done = new Dictionary<string, DateTime> { ["T-1"] = Ago(40), ["T-9"] = Ago(20), ["T-now"] = Ago(3) };
        var project = Project() with { Done = done, Tasks = new[] { Open("T-2", "pending", "", "T-404"), Open("T-3", "pending", "", "T-1") } };
        BoardRules.StuckTasks(project, Now).Should().ContainSingle("a task that can start is no finding").Which.Should().Match<BoardFinding>(f => f.Kind == "waits_for_unknown" && f.What.Contains("T-404"));
        BoardRules.StuckTasks(project with { KnowsAllTasks = false }, Now).Should().BeEmpty("it may be in a file that was not read");

        BoardFinding? Blocked(string reason, params string[] needs) => BoardRules.StuckTasks(project with { Tasks = new[] { Open("T-2", "blocked", "codex", needs) with { BlockedReason = reason } } }, Now).SingleOrDefault();
        Blocked(string.Empty, "T-1", "T-9").Should().Match<BoardFinding>(f => f.Kind == "waits_for_done" && f.Agent == "codex" && f.Message.Contains("T-1, T-9"));
        Blocked("waiting for T-1", "T-1").Should().NotBeNull();
        Blocked("no licence for the crane model", "T-1").Should().BeNull("it is blocked for another reason");
        Blocked("see T-10", "T-1").Should().BeNull("that is another task");
        Blocked(string.Empty, "T-1", "T-now").Should().BeNull("its agent has not looked yet");

        BoardFinding? Waits(string what, double minutesAgo) => BoardRules.StuckTasks(project with { Tasks = Array.Empty<BoardTask>(), Agents = new[] { Agent("claude", minutesAgo, "waiting") with { WaitsFor = what } } }, Now).SingleOrDefault();
        Waits("T-1", 5).Should().Match<BoardFinding>(f => f.Kind == "waits_for_done" && f.Agent == "claude");
        Waits("T-now", 5).Should().BeNull("an agent that waits looks again every few minutes");
        Waits("the user", 5).Should().BeNull("its own words are not guessed at");
        Waits("T-1", 60 * 48).Should().BeNull("it ended long ago");
    }

    [Fact]
    public void A_Request_Counts_As_Unanswered_After_The_Time_Its_Asker_Gave()
    {
        BoardRequest Asked(BoardRequestKind kind, double? minutesAgo, double? answerIn = null) =>
            new("handoff_1", kind, "claude", new[] { "codex" }, "Assets/Art", minutesAgo is { } m ? Ago(m) : null, answerIn is { } a ? Now.AddMinutes(a) : null);
        BoardFinding? Found(BoardRequest request) => BoardRules.NoAnswer(Project() with { Requests = new[] { request } }, Now).SingleOrDefault();

        Found(Asked(BoardRequestKind.Unlock, 31)).Should().Match<BoardFinding>(f => f.Severity == BoardSeverity.Medium && f.Agent == "codex" && f.Message.Contains("hermes_approve_handoff") && f.Message.Contains("handoff_1"));
        Found(Asked(BoardRequestKind.Unlock, 29)).Should().BeNull();
        Found(Asked(BoardRequestKind.Unlock, 31, answerIn: 5)).Should().BeNull("it has time left");
        Found(Asked(BoardRequestKind.Unlock, 5, answerIn: -1)).Should().NotBeNull();
        Found(Asked(BoardRequestKind.Unlock, null)).Should().BeNull("nobody knows since when");
        Found(Asked(BoardRequestKind.Help, 31))!.Severity.Should().Be(BoardSeverity.Low, "help is asked of whoever has time");
        Found(Asked(BoardRequestKind.Help, 60 * 25)).Should().BeNull("nobody waits for that any more");
        Found(Asked(BoardRequestKind.Unlock, 60 * 25)).Should().NotBeNull("the file is still locked");

        // An agent on autopilot asks every few minutes.
        var often = Enumerable.Range(1, 60).Select(i => Asked(BoardRequestKind.Help, 30 + i) with { Id = "msg_" + i, What = "review " + i }).Append(Asked(BoardRequestKind.Unlock, 40)).Append(Asked(BoardRequestKind.Unlock, 50) with { Id = "handoff_2" }).ToList();
        var found = BoardRules.NoAnswer(Project() with { Requests = often }, Now).ToList();
        found.Should().HaveCount(2);
        found[0].Should().Match<BoardFinding>(f => f.What.Contains("and 57 more") && f.SinceUtc == Ago(90));
        found[1].SinceUtc.Should().Be(Ago(50));
    }

    [Fact]
    public void Two_Coordination_Folders_Of_One_Repository_Are_Told_Once_And_Only_With_Work_In_Both()
    {
        var main = Project("Main") with { Repository = new[] { "git", "url" }, Tasks = new[] { Open("T-1") } };
        var copy = Project("Copy") with { Repository = new[] { "other", "url" }, Locks = new[] { Lock("a.cs", "codex", 5) } };
        var strange = Project("Strange") with { Repository = new[] { "x" }, Tasks = new[] { Open("T-1") } };

        var found = BoardRules.SeparateFolders(new[] { strange, main, copy }, Now).Should().ContainSingle().Subject;
        found.What.Should().Contain("Copy, Main").And.NotContain("Strange");
        BoardRules.SeparateFolders(new[] { main, copy with { Locks = new[] { Lock("a.cs", "codex", -5) } } }, Now).Should().BeEmpty("nobody works in the second one");

        var tree = new BoardTwin("physics-tree", "place-tree", true, null);
        BoardRules.SeparateFolders(new[] { main with { Twins = new[] { tree } } }, Now).Single().What.Should().Contain("Main, physics-tree");
        BoardRules.SeparateFolders(new[] { main with { Twins = new[] { tree with { HasOpenTasks = false, LockedUntilUtc = Ago(1) } } } }, Now).Should().BeEmpty();
        BoardRules.SeparateFolders(new[] { main with { Twins = new[] { tree with { Place = copy.Place } } }, copy with { Locks = Array.Empty<HermesLock>() } }, Now).Should().BeEmpty("a pinned checkout speaks for itself");
    }

    [Fact]
    public void The_Worst_Comes_First_And_A_Finding_Keeps_Its_Name()
    {
        var project = Project() with
        {
            Agents = new[] { Agent("codex", 20) },
            Locks = new[] { Lock("Assets/Art", "codex", 300) },
            Requests = new[] { new BoardRequest("msg_1", BoardRequestKind.Help, "claude", new[] { "codex", "kilo" }, "review", Ago(90), null) },
            Ledger = new BoardLedger(LedgerState.Broken, "Entry ev_2 of the evidence ledger was changed after it was written."),
        };

        var found = BoardRules.Find(new[] { project }, Now);
        found.Select(f => f.Kind).Should().Equal("ledger_broken", "silent_agent", "no_answer");
        BoardRules.Find(new[] { project }, Now.AddMinutes(40)).Select(f => f.Id).Should().Equal(found.Select(f => f.Id), "time alone makes no new finding");
        BoardRules.Find(new[] { project }, Now, hasJustWoken: true).Select(f => f.Kind).Should().Equal(new[] { "ledger_broken" }, "while the PC slept nobody could give a sign of life or answer");

        // One after the other runs out: that is told by itself, and the silence is not told again.
        var holds = project with { Locks = new[] { Lock("Assets/Art", "codex", 300), Lock("README.md", "codex", 5, "T-2") }, Tasks = new[] { Open("T-1", "claimed", "codex"), Open("T-3", "claimed", "codex") with { ExpiresUtc = Now.AddMinutes(9) } } };
        string Silence(double minutes) => BoardRules.SilentAgents(holds, Now.AddMinutes(minutes)).Single().Id;
        new[] { Silence(6), Silence(10) }.Should().Equal(Silence(0), Silence(0));
        found.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        BoardRules.BrokenLedger(project with { Ledger = new BoardLedger(LedgerState.Unchecked, "It is too large.") }).Should().BeEmpty("not checked is not broken");
        BoardRules.Find(new[] { new BoardProject("prj-away", "Away") { Problem = "The drive is not connected." } }, Now).Should().BeEmpty();
    }
}
