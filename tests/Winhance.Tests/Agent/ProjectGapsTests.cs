using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Projects;

/// <summary>Agent contract WF-13, WF-14, WF-15 and WF-19: places where a project or its work could be missed, or a copy
/// be promised that is none.</summary>
public sealed class ProjectGapsTests : ProjectFixture
{
    // Finding projects -------------------------------------------------------------------------------------------

    [GitFact]
    public async Task A_Project_Beside_Or_Below_An_Exported_Game_Is_Found()
    {
        // An export in the projects folder itself, and builds beside the projects they were made from.
        Write(In("demo.pck"), "GDPC....");
        Godot(In("Lagoon"), "Lagoon");
        Write(In("Harbor", "Harbor.exe"), "MZ");
        Write(In("Harbor", "Harbor_Data", "app.info"), "Quay\nHarbor");
        Godot(In("Harbor", "Harbor_Data", "StreamingAssets", "sample"), "Part of the build");
        Unity(In("Harbor", "Project"));
        Repository(Path.Combine("Harbor", "Tools"));
        Directory.CreateDirectory(In("Shipped", "Engine"));
        Write(In("Shipped", "Reef", "Content", "Paks", "Reef.pak"));
        Write(In("Shipped", "Dev", "Shoal.uproject"), "{}");

        // A repository with a build at its top and the project further in.
        var quay = Repository("Quay");
        Write(Path.Combine(quay, "Quay_Data", "app.info"), "Quay\nQuay");
        Godot(Path.Combine(quay, "game"), "Quay");

        var result = await ScanAsync();

        result.Projects.SelectMany(p => p.Checkouts).Select(c => (c.Folder, c.Kind == CheckoutKind.PlayerBuild)).Should().BeEquivalentTo(new[]
        {
            (Work, true), (In("Lagoon"), false), (In("Harbor"), true), (In("Harbor", "Project"), false), (In("Harbor", "Tools"), false),
            (In("Shipped"), true), (In("Shipped", "Dev"), false), (quay, false),
        });
        var harbor = result.Projects.Single(p => p.Checkouts.Any(c => c.Folder == In("Harbor")));
        harbor.WorkIn.Should().Be(At(result, In("Harbor", "Project")).Id, "the build is not source");
        At(result, quay).Engines.Single().Folder.Should().Be("game");
    }

    [GitFact]
    public async Task Two_Games_That_Only_Share_A_Name_Stay_Two()
    {
        string Game(string name)
        {
            var folder = Repository(name, Path.GetFileName(name) + ".txt");
            Godot(folder, "Platformer");
            Commit(folder, "game");
            Git(folder, "push", "-q");
            return folder;
        }

        var jam = Game(Path.Combine("mine", "jam"));
        var copy = Godot(In("mine", "old copy"), "Platformer");
        Write(In("mine", "out", "Platformer.pck"), "GDPC....");
        (await ScanAsync(In("mine"))).Projects.Should().ContainSingle("a name ties a copy without Git and an export to the one project that has it").Which.Checkouts.Should().HaveCount(3);

        var shop = Game("shop");
        File.AppendAllText(Path.Combine(jam, "jam.txt"), "edited\n");
        var result = await ScanAsync();

        result.Projects.Should().HaveCount(4, "no name tells which of the two the copy and the export belong to");
        foreach (var folder in new[] { jam, shop })
        {
            var project = result.Projects.Single(p => p.Checkouts.Any(c => c.Folder == folder));
            project.Checkouts.Should().ContainSingle();
            project.WorkIn.Should().Be(At(result, folder).Id);
        }

        // Both pinned: each is the copy to work in of its own game, and one is not compared with the other.
        Volumes.Pin(jam);
        Volumes.Pin(shop);
        (await ScanAsync()).Projects.Where(p => p.Choice == "pinned").Should().HaveCount(2);
        (await ScanAsync(In("mine"))).Projects.SelectMany(p => p.Checkouts).Select(c => c.Folder).Should().Contain(new[] { jam, copy }).And.NotContain(shop);
        (await Service.CheckAsync(jam)).Comparisons.Should().NotContain(c => c.Other == shop);
    }

    [Fact]
    public async Task A_Project_File_That_Makes_No_Sense_Is_A_Problem_Of_That_Project_Only()
    {
        Unity(In("Harbor"));
        Write(In("Bad", "Bad.uproject"), "{ \"Modules\": [ { \"Name\": 5 } ] }");
        Write(In("Worse", "Worse.uproject"), "{ \"Modules\": [ { \"Name\": \"\\ud800\" } ] }");

        var result = await ScanAsync();

        result.Projects.Select(p => p.Name).Should().BeEquivalentTo("Harbor", "Bad", "Worse");
        At(result, In("Bad")).Engines.Single().MissingLinks.Should().NotBeEmpty();
        At(result, In("Worse")).Engines.Single().MissingLinks.Should().ContainSingle(l => l.What == "project file" && l.Target.Contains("Worse.uproject"));
    }

    [Fact]
    public async Task The_Page_Says_When_A_Folder_Could_Not_Be_Looked_Through()
    {
        var page = new ProjectsViewModel(Volumes, new Failing()) { PickFolder = () => Work };

        await page.ChooseCommand.ExecuteAsync(null);

        page.Status.Should().Contain("a wrong value");
        page.IsBusy.Should().BeFalse();
    }

    // Work that is only here -------------------------------------------------------------------------------------

    [GitFact]
    public async Task A_File_Git_Does_Not_Ignore_Is_Work_Also_In_A_Folder_That_Tools_Fill()
    {
        var folder = Repository("Tool", "Tool.csproj");
        Write(Path.Combine(folder, ".gitignore"), "obj/\n*.user\n");
        Commit(folder, "ignore");
        Git(Root, "clone", "-q", "--no-hardlinks", folder, In("Backup"));
        Write(Path.Combine(folder, "obj", "cache.bin"));
        Write(Path.Combine(folder, "Tool.csproj.user"));
        (await Service.CheckAsync(folder, new[] { In("Backup") })).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.VerifiedCopy && c.Reason.Contains("2 files that tools write"));

        Write(Path.Combine(folder, "bin", "deploy.ps1"));
        Write(Path.Combine(folder, "bin", "levels.json"), "{}");
        Git(folder, "status", "--porcelain", "-uall").Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal("?? bin/deploy.ps1", "?? bin/levels.json");

        var work = At(await ScanAsync(), folder).Work;
        (work.Untracked, work.ToolFiles, work.State).Should().Be((2, 2, "has_work"));
        var found = await Service.CheckAsync(folder, new[] { In("Backup") });
        found.Decision.Should().Be(CoverageDecision.ProtectUnique);
        found.OnlyHere.Select(o => o.Name).Should().BeEquivalentTo("bin/deploy.ps1", "bin/levels.json");
    }

    [Fact]
    public async Task Without_Git_Files_That_May_Be_A_Tools_Are_Told_And_Never_Called_Covered()
    {
        foreach (var folder in new[] { In("Tool"), In("Backup") })
        {
            Write(Path.Combine(folder, "Tool.csproj"), "<Project/>");
        }

        async Task<WorkCoverage> Check() => await Service.CheckAsync(In("Tool"), new[] { In("Backup") });
        (await Check()).Decision.Should().Be(CoverageDecision.VerifiedCopy);

        Write(In("Tool", "bin", "save.json"), "{}");
        Write(In("Tool", "notes.log"));
        var found = await Check();
        found.Decision.Should().Be(CoverageDecision.Unknown);
        found.Reason.Should().Contain("2 files").And.Contain("not compared");
    }

    [GitFact]
    public async Task Work_In_A_Submodule_Whose_Files_Are_Gone_Is_Still_Found()
    {
        Repository("engine");
        var ours = Repository("Harbor");
        Git(ours, "submodule", "--quiet", "add", "--name", "core/engine", new Uri(Remote("engine")).AbsoluteUri, "Engine");
        Commit(ours, "engine");
        Git(ours, "push", "-q");
        Git(Root, "clone", "-q", "--no-hardlinks", "--recurse-submodules", ours, In("Backup"));
        Git(Root, "clone", "-q", "--no-hardlinks", ours, In("Plain"));
        async Task<WorkCoverage> Check() => await Service.CheckAsync(ours, new[] { In("Backup") });
        async Task<AttachedCheckout> Attached(string folder) => At(await ScanAsync(), folder).Work.Attached.Single(a => a.Relation == "submodule" && !a.Name.Contains("-fish"));
        (await Check()).Decision.Should().Be(CoverageDecision.VerifiedCopy);

        // Its files are gone, and its repository holds nothing of its own.
        Git(ours, "submodule", "--quiet", "deinit", "-f", "Engine");
        (await Attached(ours)).Should().Match<AttachedCheckout>(a => a.Name == "core/engine" && a.State == "clean" && !a.Detail!.Contains("not downloaded"));
        (await Check()).Decision.Should().Be(CoverageDecision.VerifiedCopy);
        (await Attached(In("Plain"))).Should().Match<AttachedCheckout>(a => a.Name == "Engine" && a.State == "not_here" && a.Detail!.Contains("not downloaded"));

        // One that cannot be read is told, not passed over.
        var head = Path.Combine(ours, ".git", "modules", "core", "engine", "HEAD");
        File.Move(head, head + ".away");
        (await Attached(ours)).State.Should().Be("unknown");
        (await Check()).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.Unknown && c.Reason.Contains("core/engine"));
        File.Move(head + ".away", head);

        // A commit on a branch that is only in it.
        Git(ours, "submodule", "--quiet", "update", "--init");
        Git(Path.Combine(ours, "Engine"), "checkout", "-q", "-b", "wip");
        Write(Path.Combine(ours, "Engine", "fast.txt"));
        Commit(Path.Combine(ours, "Engine"), "fast");
        Write(Path.Combine(ours, "Engine", "staged.txt"));
        Git(Path.Combine(ours, "Engine"), "add", "staged.txt");
        Git(ours, "submodule", "--quiet", "deinit", "-f", "Engine");
        Git(ours, "status", "--porcelain").Should().BeEmpty();
        (await Attached(ours)).Should().Match<AttachedCheckout>(a => a.State == "has_work" && a.Detail!.Contains("1 staged") && a.Detail.Contains("1 commit not pushed"));
        (await Check()).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.ProtectUnique && c.OnlyHere.Any(o => o.Kind == "submodule" && o.Name == "core/engine"));

        // The same on a branch that does not have the submodule at all.
        Git(ours, "checkout", "-q", "-b", "without");
        Git(ours, "rm", "-q", "-f", "Engine", ".gitmodules");
        Git(ours, "commit", "-q", "-m", "without");
        Git(ours, "push", "-q", "origin", "without");
        (await Attached(ours)).State.Should().Be("has_work");
        (await Check()).OnlyHere.Should().Contain(o => o.Kind == "submodule");

        // A worktree has its own repository of the submodule, which stays when its folder is deleted.
        var fish = In("Harbor-fish");
        Git(ours, "worktree", "add", "-q", fish, "main");
        Git(fish, "submodule", "--quiet", "update", "--init");
        Git(Path.Combine(fish, "Engine"), "checkout", "-q", "-b", "fish");
        Write(Path.Combine(fish, "Engine", "fish.txt"));
        Commit(Path.Combine(fish, "Engine"), "fish");
        Directory.Delete(fish, recursive: true);
        At(await ScanAsync(), ours).Work.Attached.Should().Contain(a => a.Name == "Harbor-fish/core/engine" && a.State == "has_work");
    }

    [GitFact]
    public async Task A_Git_File_That_Cannot_Be_Opened_Is_Unknown_And_Not_Empty()
    {
        var folder = Repository("Game");
        Git(Root, "clone", "-q", "--no-hardlinks", folder, In("Backup"));
        Git(folder, "checkout", "-q", "-b", "feature");
        Write(Path.Combine(folder, "feature.txt"));
        Commit(folder, "feature");
        Git(folder, "checkout", "-q", "main");
        foreach (var text in new[] { "one\n", "two\n" })
        {
            File.WriteAllText(Path.Combine(folder, "readme.txt"), text);
            Git(folder, "stash", "push", "-q");
        }

        var log = Path.Combine(folder, ".git", "logs", "refs", "stash");
        At(await ScanAsync(), folder).Work.Should().Match<LocalWork>(w => w.Stashes == 2 && w.Unknown.Count == 0 && w.NotPushed == 1);
        using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            At(await ScanAsync(), folder).Work.Should().Match<LocalWork>(w => !w.CommitsRead && w.Unknown.Count > 0);
        }

        Git(folder, "stash", "clear");
        Git(folder, "pack-refs", "--all");
        (await Service.CheckAsync(folder, new[] { In("Backup") })).Decision.Should().Be(CoverageDecision.ProtectUnique);
        using (new FileStream(Path.Combine(folder, ".git", "packed-refs"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var work = At(await ScanAsync(), folder).Work;
            (work.CommitsRead, work.StagedRead, work.State).Should().Be((false, false, "unknown"));
            (await Service.CheckAsync(folder, new[] { In("Backup") })).Decision.Should().Be(CoverageDecision.Unknown);
        }

        // A branch file that a power cut left empty: nothing is staged, but that cannot be told any more.
        Write(Path.Combine(folder, ".git", "refs", "heads", "feature"), string.Empty);
        At(await ScanAsync(), folder).Work.Should().Match<LocalWork>(w => w.Unknown.Count > 0 && w.StagedRead && w.Staged == 0);
        File.Delete(Path.Combine(folder, ".git", "packed-refs"));
        Write(Path.Combine(folder, ".git", "refs", "heads", "main"), string.Empty);
        At(await ScanAsync(), folder).Work.Should().Match<LocalWork>(w => !w.StagedRead && w.Staged == 0);
    }

    // What is no copy --------------------------------------------------------------------------------------------

    [GitFact]
    public async Task What_The_Other_Repository_Only_Keeps_As_Leftovers_Is_Not_Covered()
    {
        // A file that was staged and unstaged again: Git still has its content, until it cleans up.
        var game = Repository("Game");
        var hero = Path.Combine(game, "Assets", "Hero.txt");
        Write(Path.Combine(game, "Assets", "Boat.txt"));
        Commit(game, "boat");
        Write(hero, "hero");
        Git(game, "add", "-A");
        Git(game, "reset", "-q");
        async Task<WorkCoverage> Assets() => await Service.CheckAsync(Path.Combine(game, "Assets"));
        (await Assets()).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.Unknown && c.Reason.Contains("no branch"));

        // Committed on another branch, it is there to stay.
        Git(game, "checkout", "-q", "-b", "art");
        Commit(game, "hero");
        Git(game, "checkout", "-q", "main");
        Write(hero, "hero");
        (await Assets()).Decision.Should().Be(CoverageDecision.VerifiedCopy);
        File.Delete(hero);

        // The commits of a branch that was deleted in the copy.
        Git(Root, "clone", "-q", "--no-hardlinks", game, In("Backup"));
        Git(In("Backup"), "branch", "-q", "art", "origin/art");
        Git(In("Backup"), "remote", "remove", "origin");
        async Task<WorkCoverage> Backup() => await Service.CheckAsync(game, new[] { In("Backup") });
        (await Backup()).Decision.Should().Be(CoverageDecision.VerifiedCopy);
        Git(In("Backup"), "branch", "-q", "-D", "art");
        (await Backup()).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.Unknown && c.Reason.Contains("no branch"));
        Git(In("Backup"), "reflog", "expire", "--expire=now", "--all");
        Git(In("Backup"), "gc", "-q", "--prune=now");
        (await Backup()).Decision.Should().Be(CoverageDecision.ProtectUnique);

        // A commit that only a worktree is on: its repository keeps it no longer than the worktree.
        var tree = In("Game-try");
        Git(game, "worktree", "add", "-q", "--detach", tree);
        Write(Path.Combine(tree, "try.txt"));
        Commit(tree, "try");
        (await Service.CheckAsync(tree)).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.Unknown && c.Reason.Contains("no branch"));
        Git(tree, "branch", "try");
        (await Service.CheckAsync(tree)).Decision.Should().Be(CoverageDecision.VerifiedCopy);
    }

    [GitFact]
    public async Task Where_There_Is_Nothing_To_Compare_No_Copy_Is_Promised()
    {
        Directory.CreateDirectory(In("Empty", "Assets"));
        Git(Root, "init", "-q", In("New"));
        Write(In("Harbor", "Library", "a.bin"));
        Directory.CreateDirectory(In("Harbor", "ProjectSettings"));
        Write(In("Unrelated", "x.txt"));

        foreach (var folder in new[] { "Empty", "New" })
        {
            (await Service.CheckAsync(In(folder), new[] { In("Unrelated") })).Should().Match<WorkCoverage>(c => c.Decision == CoverageDecision.Unknown && c.Reason.Contains("nothing to compare"), folder);
        }

        (await Service.CheckAsync(In("Harbor"), new[] { In("Unrelated") })).Decision.Should().Be(CoverageDecision.Unknown);
    }

    [GitFact]
    public async Task A_Copy_Whose_Pack_Was_Cut_To_Nothing_Is_Damaged_And_Ends_No_Check()
    {
        var ours = Repository("Game");
        Git(Root, "clone", "-q", "--no-hardlinks", ours, In("Backup"));
        Git(In("Backup"), "gc", "-q");
        var pack = Directory.GetFiles(In("Backup", ".git", "objects", "pack"), "*.pack").Single();
        File.SetAttributes(pack, FileAttributes.Normal);
        File.WriteAllBytes(pack, Array.Empty<byte>());

        (await Service.CheckAsync(ours, new[] { In("Backup") })).Decision.Should().NotBe(CoverageDecision.VerifiedCopy);
        (await ScanAsync()).Projects.Should().NotBeEmpty();
    }

    private static string Godot(string folder, string name)
    {
        Write(Path.Combine(folder, "project.godot"), $"config_version=5\n\n[application]\n\nconfig/name=\"{name}\"\n");
        return folder;
    }

    private sealed class Failing : IProjectInventory
    {
        public InventoryRoot Find(string rootRef) => new(rootRef, null);

        public InventoryRoot FindFolder(string folder) => new(folder, null);

        public Task<ProjectInventoryResult> ScanAsync(InventoryRoot root, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromException<ProjectInventoryResult>(new InvalidOperationException("a wrong value"));

        public ProjectInventoryResult? Recent(string id) => null;
    }
}
