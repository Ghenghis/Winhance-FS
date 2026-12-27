using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Projects;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Projects;

/// <summary>Agent contract WF-13, WF-14, WF-15 and WF-19: projects, their copies and the work only one of them has.</summary>
public sealed class ProjectsTests : ProjectFixture
{
    // WF-13 --------------------------------------------------------------------------------------------------------

    [GitFact]
    public async Task An_Installed_Player_A_Validation_Clone_And_The_Authoring_Project_Stay_Separate()
    {
        var authoring = Unity(Repository("Harbor"));
        Commit(authoring, "project");
        Git(authoring, "push", "-q");
        Git(Root, "clone", "-q", Remote("Harbor"), In("qa", "Harbor"));
        Git(In("qa", "Harbor"), "checkout", "-q", "--detach");
        Write(In("qa", "Harbor", "test-output.txt"), "ran");
        Write(In("Installed", "Harbor.exe"), "MZ");
        Write(In("Installed", "UnityPlayer.dll"));
        Write(In("Installed", "Harbor_Data", "app.info"), "Quay\nHarbor");
        Write(Path.Combine(authoring, "Assets", "Boat.cs"), "class Boat {}");
        Commit(authoring, "boat");

        var project = (await ScanAsync()).Projects.Should().ContainSingle().Subject;

        project.Name.Should().Be("Harbor");
        project.Engine.Should().Be("Unity");
        project.Checkouts.Select(c => (c.Folder, c.Kind)).Should().BeEquivalentTo(new[]
        {
            (authoring, CheckoutKind.Authoring), (In("qa", "Harbor"), CheckoutKind.ValidationClone), (In("Installed"), CheckoutKind.PlayerBuild),
        });
        project.Checkouts[0].Id.Should().Be(project.WorkIn).And.Be(At(await ScanAsync(), authoring).Id, "ids stay the same");
        project.Choice.Should().Be("likely");
        project.Matches.Select(m => m.Kind).Should().Contain(new[] { "same_history", "same_project_guid", "same_remote_address", "same_name" });

        // The user's pin decides, whatever the evidence says; an exported game cannot win.
        var pinned = Volumes.Pin(In("qa", "Harbor"));
        project = (await ScanAsync()).Projects.Single();
        (project.Choice, project.Checkouts[0].PinnedId, project.Checkouts[0].Folder).Should().Be(("pinned", pinned.Id, In("qa", "Harbor")));
        project.WorkIn.Should().Be(project.Checkouts[0].Id);

        // On a drive that has a clone, nothing is chosen.
        Drives.Set(Drive(Path.GetPathRoot(Root)!), Drive(@"Q:\") with { VolumeName = "other" });
        Service.FindFolder(Work).Reason.Should().Be("ambiguous");
    }

    [GitFact]
    public async Task Copies_That_Both_Hold_Changes_Are_Not_Decided()
    {
        var first = Repository("Game");
        Git(Root, "clone", "-q", Remote("Game"), In("Game 2"));
        var alike = (await ScanAsync()).Projects.Single();
        alike.WorkIn.Should().BeNull("both are clean and on the same commit");
        alike.Choice.Should().Be("undecided");

        Write(Path.Combine(first, "readme.txt"), "mine\n");
        (await ScanAsync()).Projects.Single().Checkouts[0].Folder.Should().Be(first);

        Write(In("Game 2", "readme.txt"), "other\n");
        var both = (await ScanAsync()).Projects.Single();
        both.WorkIn.Should().BeNull();
        both.Reason.Should().Contain("Pin");
    }

    [Fact]
    public void A_Place_On_A_Drive_That_Is_Not_Certain_Is_Never_Chosen()
    {
        var weak = new CheckoutFacts("weak") { HasHistory = true, HasOwnChanges = true, IsPinned = true, Branch = "main" };
        var sure = new CheckoutFacts("sure") { HasHistory = true, VolumeCertain = true };

        CheckoutRanking.Rank(new[] { weak, sure }).WorkIn.Should().Be("sure");
        CheckoutRanking.Rank(new[] { weak }).Should().Match<CheckoutOrder>(o => o.WorkIn == null && o.Choice == "undecided");
        CheckoutRanking.Rank(new[] { new CheckoutFacts("build") { Fixed = CheckoutKind.PlayerBuild, VolumeCertain = true, IsPinned = true } }).Choice.Should().Be("no_source");
    }

    // WF-14 --------------------------------------------------------------------------------------------------------

    [GitFact]
    public async Task A_Clean_Main_Branch_With_An_Unpublished_Worktree_Still_Needs_Protection()
    {
        var main = Repository("Game");
        (await ScanAsync()).Projects.Single().Checkouts[0].Work.State.Should().Be("clean");
        Git(main, "worktree", "add", "-q", In("Game-combat"), "-b", "combat");
        Write(In("Game-combat", "combat.txt"));
        Commit(In("Game-combat"), "combat");

        var scan = await ScanAsync();
        var checkout = At(scan, main);

        (checkout.Work.Changed, checkout.Work.Staged, checkout.Work.Untracked, checkout.Branch).Should().Be((0, 0, 0, "main"));
        checkout.Work.Unpushed.Should().Equal(new UnpushedCommits("combat", 1));
        checkout.Work.Attached.Should().ContainSingle(a => a.Name == "Game-combat" && a.Relation == "worktree" && a.State == "has_work");
        checkout.Coverage.Decision.Should().Be(CoverageDecision.ProtectUnique);
        checkout.Id.Should().Be(scan.Projects.Single().WorkIn);
        At(scan, In("Game-combat")).Kind.Should().Be(CheckoutKind.LinkedWorktree);

        // Another state that no file count shows: a tag on a commit that no branch has any more.
        Git(main, "checkout", "-q", "--detach");
        Write(Path.Combine(main, "tagged.txt"));
        Commit(main, "tagged");
        Git(main, "tag", "v1");
        Git(main, "checkout", "-q", "main");
        At(await ScanAsync(), main).Work.Unknown.Should().ContainMatch("*tag*not recorded*");
        Git(main, "tag", "-d", "v1");

        // Pushed, but with a file of its own: the same.
        Git(In("Game-combat"), "push", "-q", "-u", "origin", "combat");
        Write(In("Game-combat", "notes.txt"));
        checkout = At(await ScanAsync(), main);
        checkout.Work.Unpushed.Should().BeEmpty();
        checkout.Coverage.Decision.Should().Be(CoverageDecision.ProtectUnique);

        // When only the main folder may be looked at, the worktree is unknown and never called clean.
        checkout = At(await ScanAsync(main), main);
        checkout.Work.State.Should().Be("unknown");
        checkout.Work.Attached.Single().Detail.Should().Contain("outside");
    }

    /// <summary>Compares with Git's own answer, for every way it stores the index and the objects.</summary>
    [GitTheory]
    [InlineData("sha1", 2, false)]
    [InlineData("sha1", 4, true)]
    [InlineData("sha256", 3, true)]
    public async Task Every_Kind_Of_Local_Work_Is_Found_As_Git_Tells_It(string format, int indexVersion, bool packed)
    {
        var folder = Directory.CreateDirectory(In("Harbor")).FullName;
        Git(folder, "init", "-q", "--object-format=" + format);
        Unity(folder);
        for (var i = 0; i < 40; i++)
        {
            Write(Path.Combine(folder, "Assets", $"Data {i % 4}", $"file {i}.txt"), string.Concat(Enumerable.Repeat($"line of file {i}\n", 60)));
        }

        Commit(folder, "first");
        Git(Root, "init", "-q", "--bare", "--object-format=" + format, Remote("Harbor"));
        Git(folder, "remote", "add", "origin", Remote("Harbor"));
        for (var i = 0; i < 12; i++)
        {
            File.AppendAllText(Path.Combine(folder, "Assets", "Data 1", "file 1.txt"), $"change {i}\n");
            Commit(folder, $"change {i}");
        }

        Git(folder, "push", "-q", "-u", "origin", "main");
        Git(folder, "update-index", "--index-version", indexVersion.ToString());
        if (packed)
        {
            Git(folder, "gc", "-q", "--aggressive", "--prune=now");
            Git(folder, "pack-refs", "--all");
        }

        // A tracked file that was only touched is clean; the same length with other content is not.
        File.SetLastWriteTimeUtc(Path.Combine(folder, "Assets", "Data 0", "file 0.txt"), DateTime.UtcNow.AddDays(-1));
        var twin = Path.Combine(folder, "Assets", "Data 2", "file 2.txt");
        File.WriteAllText(twin, File.ReadAllText(twin).Replace('l', 'L'));
        Write(Path.Combine(folder, "Assets", "stash me.txt"));
        Git(folder, "stash", "push", "-q", "-u", "--", "Assets/stash me.txt");
        File.WriteAllText(Path.Combine(folder, "Assets", "Data 3", "file 3.txt"), "staged\n");
        Write(Path.Combine(folder, "Assets", "new staged.txt"), "staged too\n");
        Git(folder, "add", "Assets/Data 3/file 3.txt", "Assets/new staged.txt");
        Git(folder, "rm", "-q", "--cached", "Assets/Data 1/file 5.txt");
        File.Delete(Path.Combine(folder, "Assets", "Data 1", "file 9.txt"));
        Write(Path.Combine(folder, "Assets", "untracked", "déjà vu.txt"));
        Write(Path.Combine(folder, "Assets", "Boat.psd"), "ignored art");
        Write(Path.Combine(folder, "Library", "cache.bin"), "tool");
        Write(Path.Combine(folder, "Library", "kept.blend"), "an original in a tool's folder");
        Write(Path.Combine(folder, "editor.log"), "tool");
        File.AppendAllText(Path.Combine(folder, "Assets", "Main.unity"), "more\n");
        Git(folder, "commit", "-q", "-m", "local", "Assets/Main.unity");
        var said = Git(folder, "-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "-uall", "--no-renames").Split('\0', StringSplitOptions.RemoveEmptyEntries);

        var work = (await ScanAsync()).Projects.Single().Checkouts.Single().Work;

        string[] Git2(Func<string, bool> of) => said.Where(of).Select(l => l[3..]).Order(StringComparer.Ordinal).ToArray();
        string[] Ours(params LocalFileKind[] kinds) => work.Files.Where(f => kinds.Contains(f.Kind)).Select(f => f.Path).Order(StringComparer.Ordinal).ToArray();
        Ours(LocalFileKind.Changed).Should().Equal(Git2(l => l[1] == 'M')).And.Equal("Assets/Data 2/file 2.txt");
        Ours(LocalFileKind.Deleted).Should().Equal(Git2(l => l[1] == 'D')).And.HaveCount(1);
        Ours(LocalFileKind.Staged).Should().Equal(Git2(l => l[0] is 'M' or 'A' or 'D')).And.HaveCount(3);
        Ours(LocalFileKind.Untracked).Should().Equal(Git2(l => l[0] == '?')).And.HaveCount(2);
        Ours(LocalFileKind.Ignored).Should().Equal("Assets/Boat.psd", "Library/kept.blend");
        work.Files.Select(f => f.Path).Take(2).Should().BeEquivalentTo(new[] { "Assets/Boat.psd", "Library/kept.blend" }, "art comes first");
        work.ToolFiles.Should().Be(2);
        work.Stashes.Should().Be(1);
        work.Unpushed.Should().Equal(new UnpushedCommits("main", 1));
        work.Unknown.Should().BeEmpty();
        work.State.Should().Be("has_work");
    }

    [GitFact]
    public async Task A_Stash_And_An_Unfinished_Merge_Are_Work_Of_Their_Own()
    {
        var folder = Repository("Game");
        Git(Root, "clone", "-q", "--no-hardlinks", folder, In("Backup"));
        (await Service.CheckAsync(folder, new[] { In("Backup") })).Decision.Should().Be(CoverageDecision.VerifiedCopy);

        File.WriteAllText(Path.Combine(folder, "readme.txt"), "put aside\n");
        Git(folder, "stash", "push", "-q");
        var stashed = await Service.CheckAsync(folder, new[] { In("Backup") });
        stashed.Decision.Should().Be(CoverageDecision.ProtectUnique);
        stashed.OnlyHere.Should().ContainSingle(o => o.Kind == "stash");
        Git(folder, "stash", "drop", "-q");

        Git(folder, "checkout", "-q", "-b", "other");
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "theirs\n");
        Commit(folder, "theirs");
        Git(folder, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "ours\n");
        Commit(folder, "ours");
        this.Invoking(_ => Git(folder, "merge", "-q", "other")).Should().Throw<InvalidOperationException>("both changed the same line");

        var work = At(await ScanAsync(), folder).Work;
        (work.Conflicts, work.InProgress, work.NotPushed).Should().Be((1, "merge", 2));
        (await Service.CheckAsync(folder, new[] { In("Backup") })).OnlyHere.Select(o => o.Name).Should().Contain(new[] { "main", "other", "the unfinished merge", "readme.txt" });
    }

    [GitFact]
    public async Task What_Cannot_Be_Read_Is_Unknown_And_Never_Clean()
    {
        var folder = Repository("Game");
        var index = Path.Combine(folder, ".git", "index");
        var good = File.ReadAllBytes(index);

        async Task<LocalWork> Now() => (await ScanAsync()).Projects.Single().Checkouts.Single().Work;
        void Rewrite(byte[] bytes) => File.WriteAllBytes(index, bytes);

        (await Now()).State.Should().Be("clean");

        var bad = (byte[])good.Clone();
        bad[20] ^= 0xFF;
        Rewrite(bad);
        var work = await Now();
        (work.State, work.FilesRead).Should().Be(("unknown", false), "its sum no longer fits");
        Rewrite(good[..30]);
        (await Now()).State.Should().Be("unknown");
        File.Delete(index);
        (await Now()).State.Should().Be("unknown");
        Rewrite(good);

        Git(folder, "update-index", "--split-index");
        (await Now()).Unknown.Should().ContainMatch("*split*");
        Git(folder, "update-index", "--no-split-index");

        // A file that a Git filter changes: only the filter could tell, and it is not run.
        Git(folder, "config", "filter.secret.clean", "cmd /c echo ran> \"" + Path.Combine(Root, "ran.txt") + "\"");
        Git(folder, "config", "core.fsmonitor", "cmd /c echo ran> \"" + Path.Combine(Root, "ran.txt") + "\"");
        Write(Path.Combine(folder, ".git", "hooks", "post-checkout"), "#!/bin/sh\necho ran > ../../ran.txt\n");
        Write(Path.Combine(folder, ".gitattributes"), "readme.txt filter=secret\n");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "readme.txt"), DateTime.UtcNow.AddMinutes(-5));
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "other\n");
        (await Now()).Unknown.Should().ContainMatch("*filter*");
        File.Exists(Path.Combine(Root, "ran.txt")).Should().BeFalse("nothing of the project is run");

        // Its history borrowed from another repository, and then its commit gone.
        Write(Path.Combine(folder, ".git", "objects", "info", "alternates"), "C:/elsewhere/objects\n");
        (await Now()).Unknown.Should().ContainMatch("*alternates*");
        File.Delete(Path.Combine(folder, ".git", "objects", "info", "alternates"));
        var commit = Git(folder, "rev-parse", "HEAD").Trim();
        var file = Path.Combine(folder, ".git", "objects", commit[..2], commit[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);
        work = await Now();
        work.StagedRead.Should().BeFalse();
        work.Unknown.Should().ContainMatch("*commit it is on is not here*");

        // Branches in a form that is not read.
        File.AppendAllText(Path.Combine(folder, ".git", "config"), "[extensions]\n\trefStorage = reftable\n");
        work = await Now();
        work.CommitsRead.Should().BeFalse();
        work.Unknown.Should().ContainMatch("*reftable*");
    }

    [Fact]
    public void Git_Ignore_Rules_Are_Read_As_Git_Reads_Them()
    {
        var root = new GitIgnoreRules(null, string.Empty, "# note\n*.psd\n!keep.psd\n/build/\nlogs/**/old\n**/cache/*.bin\ndoc/*.txt\n\\#odd\nname\\ \n[Tt]emp\nspaced.txt   \n");
        var inner = new GitIgnoreRules(root, "Art/", "!hero.psd\n/raw\n");

        string[] ignored = { "a.psd", "Art/x/b.PSD", "logs/old", "logs/a/b/old", "x/cache/a.bin", "doc/a.txt", "#odd", "name ", "temp", "spaced.txt" };
        string[] kept = { "keep.psd", "x/keep.psd", "build", "x/logs/old", "x/cache/y/a.bin", "doc/x/a.txt", "x/doc/a.txt", "tempo" };
        ignored.Should().OnlyContain(p => root.Ignores(p, false));
        kept.Should().OnlyContain(p => !root.Ignores(p, false));
        root.Ignores("build", true).Should().BeTrue();
        root.Ignores("x/build", true).Should().BeFalse();
        inner.Ignores("Art/hero.psd", false).Should().BeFalse("the nearest file decides");
        inner.Ignores("Art/other.psd", false).Should().BeTrue();
        inner.Ignores("Art/raw", false).Should().BeTrue();
        inner.Ignores("Art/x/raw", false).Should().BeFalse();
    }

    // WF-15 --------------------------------------------------------------------------------------------------------

    /// <summary>Kit scenarios CASE-15, CASE-16 and CASE-17.</summary>
    [Theory]
    [InlineData(true, true, false, false, false, CoverageDecision.ProtectUnique)]
    [InlineData(false, false, false, false, false, CoverageDecision.Unknown)]
    [InlineData(false, false, true, true, true, CoverageDecision.VerifiedCopy)]
    [InlineData(false, false, true, false, true, CoverageDecision.Unknown)]
    public void Only_Verified_Independent_And_Complete_Is_A_Copy(bool untracked, bool localDelta, bool bytes, bool independent, bool objects, CoverageDecision expected) =>
        new CoverageFacts(untracked, localDelta, bytes, independent, objects, SameRemote: true).Decide().Should().Be(expected);

    [GitFact]
    public async Task The_Same_Remote_Address_Alone_Is_Never_Coverage()
    {
        const string address = "https://builder:hunter2@example.com/Quay/Harbor.git";
        var ours = Repository("Harbor", push: false);
        var theirs = Repository("Harbor copy", "other.txt", push: false);
        foreach (var folder in new[] { ours, theirs })
        {
            Git(folder, "remote", "add", "origin", address);
            Git(folder, "update-ref", "refs/remotes/origin/main", "HEAD");
        }

        var result = await ScanAsync();
        var checkout = At(result, ours);

        checkout.Work.State.Should().Be("clean", "as Git sees it, everything is pushed");
        checkout.Coverage.Decision.Should().Be(CoverageDecision.Unknown);
        var comparison = checkout.Coverage.Comparisons.Single();
        (comparison.SameRemote, comparison.AllObjectsPresent, comparison.Decision).Should().Be((true, false, CoverageDecision.Unknown));
        result.Projects.Single().Matches.Should().Contain(m => m.Kind == "same_remote_address" && m.Detail!.Contains("does not show"));
        checkout.Remote.Should().Be("example.com/quay/harbor");
        JsonSerializer.Serialize(result).Should().NotContain("hunter2").And.NotContain("builder");

        // The same with work of its own.
        Write(Path.Combine(ours, "notes.txt"));
        At(await ScanAsync(), ours).Coverage.Decision.Should().Be(CoverageDecision.ProtectUnique);
    }

    [GitFact]
    public async Task A_Copy_With_Every_Commit_File_Lfs_Object_And_Submodule_Is_Verified_And_Any_Gap_Undoes_It()
    {
        Repository("engine");
        var ours = Repository("Harbor");
        Git(ours, "submodule", "--quiet", "add", new Uri(Remote("engine")).AbsoluteUri, "Engine"); // an address, so that no files are shared
        var art = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("pixels ", 400)));
        var name = Convert.ToHexString(SHA256.HashData(art)).ToLowerInvariant();
        Write(Path.Combine(ours, ".gitattributes"), "*.tga filter=lfs diff=lfs merge=lfs -text\n");
        Write(Path.Combine(ours, "hero.tga"), $"version https://git-lfs.github.com/spec/v1\noid sha256:{name}\nsize {art.Length}\n");
        Commit(ours, "art");
        Git(ours, "push", "-q");
        Git(Root, "clone", "-q", "--no-hardlinks", "--recurse-submodules", ours, In("Backup"));
        File.WriteAllBytes(Path.Combine(ours, "hero.tga"), art); // what Git LFS puts in the folder
        string Lfs(string repository) => Path.Combine(repository, ".git", "lfs", "objects", name[..2], name[2..4], name);
        foreach (var folder in new[] { ours, In("Backup") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Lfs(folder))!);
            File.WriteAllBytes(Lfs(folder), art);
        }

        Write(Path.Combine(ours, "ideas.txt"), "an idea");
        Write(In("Backup", "moved", "ideas.txt"), "an idea");

        async Task<WorkCoverage> Check() => await Service.CheckAsync(ours, new[] { In("Backup") });
        var whole = await Check();
        whole.Comparisons.Single().Checks.Should().OnlyContain(c => c.Result == "same");
        whole.Comparisons.Single().Checks.Select(c => c.Kind).Should().BeEquivalentTo("commits", "lfs", "submodule", "file");
        (whole.Decision, whole.CoveredBy).Should().Be((CoverageDecision.VerifiedCopy, In("Backup")));

        // The Git LFS object is there by name, but its bytes are others.
        File.WriteAllBytes(Lfs(In("Backup")), art.Reverse().ToArray());
        (await Check()).Decision.Should().Be(CoverageDecision.Unknown);
        File.WriteAllBytes(Lfs(In("Backup")), art);

        // A file with the same name and length but other content.
        Write(In("Backup", "moved", "ideas.txt"), "an iden");
        var lost = await Check();
        lost.Decision.Should().Be(CoverageDecision.ProtectUnique);
        lost.OnlyHere.Should().ContainSingle(o => o.Name == "ideas.txt" && o.Result == "missing");
        Write(In("Backup", "moved", "ideas.txt"), "an idea");

        // Work in the submodule only.
        Write(Path.Combine(ours, "Engine", "patch.txt"));
        (await Check()).OnlyHere.Should().ContainSingle(o => o.Kind == "submodule" && o.Name == "Engine");
        File.Delete(Path.Combine(ours, "Engine", "patch.txt"));
        (await Check()).Decision.Should().Be(CoverageDecision.VerifiedCopy);

        // One damaged object in the copy.
        var blob = Git(In("Backup"), "rev-parse", "HEAD:readme.txt").Trim();
        var file = Path.Combine(In("Backup"), ".git", "objects", blob[..2], blob[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        var commit = Git(ours, "rev-parse", "HEAD").Trim();
        File.Copy(Path.Combine(ours, ".git", "objects", commit[..2], commit[2..]), file, overwrite: true);
        var damaged = await Check();
        damaged.Decision.Should().Be(CoverageDecision.Unknown);
        damaged.Reason.Should().Contain("damaged");
    }

    [GitFact]
    public async Task A_Pack_Is_Read_Whole_Before_It_Counts_And_Shared_Files_Are_One_Copy()
    {
        var ours = Repository("Game");
        Git(ours, "gc", "-q");
        Git(Root, "clone", "-q", "--no-hardlinks", ours, In("Backup"));
        Git(In("Backup"), "gc", "-q");
        (await Service.CheckAsync(ours, new[] { In("Backup") })).Decision.Should().Be(CoverageDecision.VerifiedCopy);

        var pack = Directory.GetFiles(In("Backup", ".git", "objects", "pack"), "*.pack").Single();
        File.SetAttributes(pack, FileAttributes.Normal);
        using (var stream = new FileStream(pack, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Seek(-25, SeekOrigin.End); // in the last object's data; its sum at the end stays
            var b = stream.ReadByte();
            stream.Seek(-1, SeekOrigin.Current);
            stream.WriteByte((byte)(b ^ 1));
        }

        (await Service.CheckAsync(ours, new[] { In("Backup") })).Decision.Should().Be(CoverageDecision.Unknown);

        // A local clone shares its objects with the original on the disk.
        Git(Root, "clone", "-q", "--local", ours, In("Linked"));
        var linked = await Service.CheckAsync(ours, new[] { In("Linked") });
        linked.Decision.Should().Be(CoverageDecision.Unknown);
        linked.Comparisons.Single().Independent.Should().BeFalse();
        linked.Reason.Should().Contain("one copy");

        // A copy inside the folder goes with it; and more than may be read is not verified.
        Git(Root, "clone", "-q", "--no-hardlinks", ours, Path.Combine(ours, "backup"));
        (await Service.CheckAsync(ours, new[] { Path.Combine(ours, "backup") })).Decision.Should().NotBe(CoverageDecision.VerifiedCopy);
        var stingy = new ProjectInventoryService(Volumes, Small, Small with { ReadBytes = 10 });
        Git(Root, "clone", "-q", "--no-hardlinks", Remote("Game"), In("Second"));
        (await stingy.CheckAsync(In("Second"), new[] { ours })).Decision.Should().Be(CoverageDecision.Unknown);
        (await Service.CheckAsync(ours, new[] { In("Backup"), In("Linked") })).Reason.Should().Contain("The closest is").And.Contain(In("Linked")).And.Contain("share the same file");
    }

    [GitFact]
    public async Task A_Folder_Without_Git_Is_Compared_File_By_File_And_Known_Places_Are_Found()
    {
        var ours = Unity(Repository("Harbor"));
        Commit(ours, "project");
        Volumes.Pin(ours);
        var copy = Unity(In("Old", "Harbor"));
        File.Delete(Path.Combine(copy, ".gitignore"));

        var found = await Service.CheckAsync(copy);
        found.Decision.Should().Be(CoverageDecision.VerifiedCopy);
        found.CoveredBy.Should().Be(ours);

        Write(Path.Combine(copy, "Assets", "Hero.psd"), "only here");
        found = await Service.CheckAsync(copy);
        found.Decision.Should().Be(CoverageDecision.ProtectUnique);
        found.OnlyHere.Single().Should().Match<CoverageCheck>(c => c.Kind == "asset" && c.Name == "Assets/Hero.psd");
        At(await ScanAsync(), copy).Kind.Should().Be(CheckoutKind.Copy);

        // A folder in a checkout: its repository keeps what was committed, and nothing else.
        var assets = Path.Combine(ours, "Assets");
        (await Service.CheckAsync(assets)).Decision.Should().Be(CoverageDecision.VerifiedCopy);
        Write(Path.Combine(assets, "Rope.cs"));
        (await Service.CheckAsync(assets)).OnlyHere.Single().Name.Should().Be("Rope.cs");

        await Service.Invoking(s => s.CheckAsync(In("nowhere"))).Should().ThrowAsync<DirectoryNotFoundException>();
    }

    // WF-19 --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Godot_Project_Tells_Its_Version_Scene_Presets_And_Missing_Links()
    {
        var folder = In("Lagoon");
        Write(Path.Combine(folder, "project.godot"), "; Engine configuration file.\nconfig_version=5\n\n[application]\n\nconfig/name=\"Lagoon\"\nrun/main_scene=\"uid://b1main\"\nconfig/features=PackedStringArray(\"4.4\", \"Forward Plus\")\nconfig/icon=\"res://icon.svg\"\n\n[autoload]\n\nMusic=\"*res://audio/music.gd\"\nSave=\"*uid://c2gone\"\n\n[editor_plugins]\n\nenabled=PackedStringArray(\"res://addons/dialog/plugin.cfg\")\n");
        Write(Path.Combine(folder, "scenes", "main.tscn"), "[gd_scene load_steps=2 format=3 uid=\"uid://b1main\"]\n");
        Write(Path.Combine(folder, "icon.svg"));
        Write(Path.Combine(folder, "addons", "dialog", "plugin.cfg"));
        Write(Path.Combine(folder, "export_presets.cfg"), "[preset.0]\n\nname=\"Windows Desktop\"\nplatform=\"Windows Desktop\"\n\n[preset.0.options]\n\nname=\"not a preset\"\n\n[preset.1]\n\nname=\"Phone\"\nplatform=\"Android\"\n");

        // Its export, once with the data beside the program and once inside it.
        Write(In("Out", "Lagoon.exe"), "MZ");
        Write(In("Out", "Lagoon.pck"), "GDPC....");
        var single = Write(In("Single", "Lagoon.exe"), string.Empty);
        File.WriteAllBytes(single, new byte[5 << 20].Concat("GDPC"u8.ToArray()).ToArray());

        var project = (await ScanAsync()).Projects.Should().ContainSingle().Subject;

        var engine = project.Checkouts[0].Engines.Single();
        (engine.Engine, engine.Name, engine.Version, engine.MainScene).Should().Be(("Godot", "Lagoon", "4.4", "res://scenes/main.tscn"));
        engine.ExportPresets.Should().Equal("Windows Desktop", "Phone (Android)");
        engine.MissingLinks.Should().BeEquivalentTo(new[] { new MissingLink("autoload Music", "res://audio/music.gd"), new MissingLink("autoload Save", "uid://c2gone") });
        project.Checkouts.Skip(1).Should().HaveCount(2).And.OnlyContain(c => c.Kind == CheckoutKind.PlayerBuild && c.Engines.Count == 0 && c.Because[0].Contains("not source"));
        project.WorkIn.Should().Be(project.Checkouts[0].Id);
    }

    [Fact]
    public async Task An_Unreal_Project_Is_Source_And_What_It_Packaged_Is_Not()
    {
        var folder = In("Reef");
        Write(Path.Combine(folder, "Reef.uproject"), "{ \"FileVersion\": 3, \"EngineAssociation\": \"5.4\", \"Modules\": [ { \"Name\": \"Reef\" }, { \"Name\": \"ReefEditor\" } ], \"TargetPlatforms\": [ \"Windows\" ], \"AdditionalPluginDirectories\": [ \"../Shared\" ], }");
        Write(Path.Combine(folder, "Source", "Reef", "Reef.Build.cs"));
        Write(Path.Combine(folder, "Config", "DefaultEngine.ini"), "[/Script/EngineSettings.GameMapsSettings]\nEditorStartupMap=/Game/Maps/Dev.Dev\nGameDefaultMap=/Game/Maps/Main.Main\nServerDefaultMap=/Engine/Maps/Entry\n");
        Write(Path.Combine(folder, "Config", "DefaultGame.ini"), "[/Script/EngineSettings.GeneralProjectSettings]\nProjectID=4A5B6C7D11112222333344445555AAAA\n");
        Write(Path.Combine(folder, "Content", "Maps", "Main.umap"));
        Write(Path.Combine(folder, "Plugins", "Water", "Content", "wave.uasset"));

        // Packaged without a .pak the project file is staged too, and with one the paks are.
        Write(In("Staged", "Manifest_UFSFiles_Win64.txt"));
        Write(In("Staged", "Reef", "Reef.uproject"), "{}");
        Write(In("Staged", "Reef", "AssetRegistry.bin"));
        Write(In("Shipped", "Reef.exe"), "MZ");
        Directory.CreateDirectory(In("Shipped", "Engine"));
        Write(In("Shipped", "Reef", "Content", "Paks", "Reef.pak"));

        var project = (await ScanAsync()).Projects.Should().ContainSingle().Subject;

        var engine = project.Checkouts[0].Engines.Single();
        (engine.Engine, engine.Name, engine.Version, engine.MainScene, engine.ProjectGuid).Should().Be(("Unreal", "Reef", "5.4", "/Game/Maps/Main", "4A5B6C7D11112222333344445555AAAA"));
        engine.AssetRoots.Should().Equal("Content", "Plugins/Water/Content");
        engine.ExportPresets.Should().Equal("Windows");
        engine.MissingLinks.Select(l => l.What).Should().BeEquivalentTo("module ReefEditor", "folder of plugins or assets", "EditorStartupMap");
        project.Checkouts.Select(c => c.Kind).Should().Equal(CheckoutKind.Authoring, CheckoutKind.PlayerBuild, CheckoutKind.PlayerBuild);
    }

    [Fact]
    public async Task A_Unity_Project_Tells_Its_Version_Scenes_And_Missing_Links()
    {
        var folder = Unity(In("Harbor"));
        Write(Path.Combine(folder, "Packages", "manifest.json"), "{ \"dependencies\": { \"com.quay.tools\": \"file:../../Tools\", \"com.unity.ugui\": \"2.0.0\", \"com.quay.net\": \"file:\\\\\\\\server\\\\share\\\\net\" } }");
        Write(Path.Combine(folder, "Assets", "Settings", "Build Profiles", "Quest.asset"));

        var engine = (await ScanAsync()).Projects.Single().Checkouts.Single().Engines.Single();

        (engine.Engine, engine.Name, engine.Version, engine.MainScene).Should().Be(("Unity", "Harbor", "6000.0.23f1", "Assets/Main.unity"));
        engine.Scenes.Should().Equal("Assets/Main.unity", "Assets/Gone.unity");
        engine.ExportPresets.Should().Equal("Quest");
        engine.MissingLinks.Select(l => (l.What, l.Target)).Should().Equal(
            ("scene of the build", "Assets/Gone.unity"), ("package com.quay.tools", "../../Tools"), ("package com.quay.net", @"\\server\share\net (not on this PC, so not checked)"));
    }

    // The job ----------------------------------------------------------------------------------------------------

    [GitFact]
    public async Task Links_Are_Not_Followed_Limits_Are_Told_And_Nothing_Is_Written()
    {
        var folder = Repository("Game");
        var outside = Path.Combine(Root, "outside");
        Directory.Move(Repository("Secret"), outside);
        using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{In("link")}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            await link.WaitForExitAsync();
        }

        Write(In("a", "b", "c", "d.txt"));
        string[] State() => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => $"{f} {new FileInfo(f).Length} {File.GetLastWriteTimeUtc(f).Ticks}").ToArray();
        var before = State();

        var result = await ScanAsync();

        result.Projects.Should().ContainSingle();
        result.LeftOut.Should().ContainMatch("1 link*");
        result.IsPartial.Should().BeFalse("links are left out on purpose");
        State().Should().Equal(before);
        Service.FindFolder(In("link")).Reason.Should().Be("link");
        Service.Recent(result.Id).Should().BeSameAs(result);
        (await ScanAsync()).Token.Should().Be(result.Token, "nothing changed");
        Write(Path.Combine(folder, "new.txt"));
        (await ScanAsync()).Token.Should().NotBe(result.Token);

        var short1 = new ProjectInventoryService(Volumes, Small with { Folders = 2 }, Small);
        (await short1.ScanAsync(short1.FindFolder(Work))).IsPartial.Should().BeTrue();
        var short2 = new ProjectInventoryService(Volumes, Small with { Files = 1 }, Small);
        At(await short2.ScanAsync(short2.FindFolder(Work)), folder).Work.Unknown.Should().ContainMatch("*more than 1 files*");
    }

    [GitFact]
    public async Task A_Drive_That_Is_Swapped_While_It_Is_Read_Ends_The_Job()
    {
        Repository("Game");
        var root = Service.FindFolder(Work);
        var jobs = new AgentJobs();
        var progress = new Reported((_, _, unit) =>
        {
            if (unit == "projects")
            {
                Drives.Set(Drive(Path.GetPathRoot(Root)!, "cccc3333dddd4444"));
            }
        });
        var ticket = jobs.Start("project_inventory", "a", async (_, ct) => await Service.ScanAsync(root, progress, ct));
        AgentJobStatus? status = null;
        for (var i = 0; i < 1000 && status?.EndedUtc == null; i++)
        {
            await Task.Delay(10);
            status = jobs.Status(ticket.JobId);
        }

        (status!.State, status.ReasonCode, status.ResultJson).Should().Be((AgentJobState.Failed, "source_removed", null));

        Drives.Set(Drive(Path.GetPathRoot(Root)!));
        using var stop = new CancellationTokenSource();
        var stopping = new Reported((_, _, _) => stop.Cancel());
        await Service.Invoking(s => s.ScanAsync(s.FindFolder(Work), stopping, stop.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void A_Root_Is_A_Plain_Path_On_A_Known_Drive()
    {
        var id = Volumes.Current().Volumes.Single().Id;
        var relative = Path.GetRelativePath(Path.GetPathRoot(Root)!, Work).Replace('\\', '/');

        Service.Find($"{id}:{relative}").Folder.Should().Be(Work);
        Service.Find($"{id}:{relative}/").Folder.Should().Be(Work);
        foreach (var bad in new[] { "../Windows", $"{relative}/../..", "a//b", "C:/Windows", $"{relative}:stream", "//server/share", "?/x" })
        {
            Service.Find($"{id}:{bad}").Should().Match<InventoryRoot>(r => r.Folder == null && r.Reason == "invalid_root", bad);
        }

        Service.Find("vol-none:").Reason.Should().Be("unknown_root");
        Service.Find("prj-none").Reason.Should().Be("unknown_root");
        Service.Find($"{id}:{relative}/gone").Reason.Should().Be("missing");
        Service.FindFolder(@"\\server\share").Reason.Should().Be("unknown_root");
        var pinned = Volumes.Pin(Work);
        Service.Find(pinned.Id).Folder.Should().Be(Work);
        Drives.Set();
        Service.Find($"{id}:{relative}").Reason.Should().Be("offline");
        Service.Find(pinned.Id).Reason.Should().Be("offline");
    }

    [GitFact]
    public async Task A_Pinned_Copy_Elsewhere_Is_A_Known_Place_And_A_Folder_Inside_A_Checkout_Means_The_Checkout()
    {
        var ours = Repository("Game");
        var elsewhere = Path.Combine(Root, "elsewhere", "Game");
        Git(Root, "clone", "-q", "--no-hardlinks", ours, elsewhere);
        Unity(Path.Combine(ours, "Client"));
        Commit(ours, "client");
        Write(Path.Combine(ours, "scratch", "note.txt"));
        (await ScanAsync(Path.Combine(ours, "scratch"))).Projects.Should().BeEmpty("the checkout around it tracks nothing there");
        Volumes.Pin(elsewhere);
        Volumes.Pin(Unity(Path.Combine(Root, "unrelated"), "99999999999999999999999999999991", "Other"));

        var result = await ScanAsync(Path.Combine(ours, "Client"));

        var project = result.Projects.Should().ContainSingle().Subject;
        project.Checkouts.Select(c => (c.Folder, c.OutsideRoot)).Should().BeEquivalentTo(new[] { (ours, false), (elsewhere, true) });
        At(result, ours).Engines.Single().Folder.Should().Be("Client");
        result.LeftOut.Should().ContainMatch("*inside a Git checkout*");
        project.WorkIn.Should().Be(At(result, elsewhere).Id, "it is pinned");
    }

    // The page ---------------------------------------------------------------------------------------------------

    [GitFact]
    public async Task The_Projects_Page_Shows_Copies_What_Is_Only_Here_And_Pins_One()
    {
        var ours = Repository("Game");
        Git(Root, "clone", "-q", Remote("Game"), In("Game 2"));
        Write(In("Game 2", "idea.txt"));
        var opened = new List<string>();
        var page = new ProjectsViewModel(Volumes, Service) { PickFolder = () => Work, OpenFolder = opened.Add };
        await page.ShowAsync();
        page.LookAtPinnedCommand.CanExecute(null).Should().BeFalse("nothing is pinned");

        await page.ChooseCommand.ExecuteAsync(null);

        var family = page.Families.Should().ContainSingle().Subject;
        family.Checkouts.Should().HaveCount(2).And.OnlyContain(c => c.CanPin && !c.IsWorkIn);
        var second = family.Checkouts.Single(c => c.Folder == In("Game 2"));
        second.Protection.Should().Contain("only here");
        second.More.Should().Contain("idea.txt");
        second.ToString().Should().Contain(second.Folder).And.Contain(second.Protection);
        page.Status.Should().Contain("Projects: 1. Folders with them: 2. Folders with work that is only there: 1.");
        page.IsBusy.Should().BeFalse();

        await page.PinCommand.ExecuteAsync(family.Checkouts.Single(c => c.Folder == ours));
        family = page.Families.Single();
        family.Choice.Should().Contain(ours);
        family.Checkouts[0].Should().Match<CheckoutRow>(c => c.IsWorkIn && c.CanUnpin && !c.CanPin);
        page.OpenCommand.Execute(family.Checkouts[0]);
        opened.Should().Equal(ours);

        await page.LookAtPinnedCommand.ExecuteAsync(null);
        page.Families.Single().Checkouts.Should().ContainSingle(c => c.Folder == ours);
        await page.UnpinCommand.ExecuteAsync(page.Families.Single().Checkouts[0]);
        page.PinnedProjects.Should().BeEmpty();
    }

    private sealed class Reported(Action<long, long, string> report) : IAgentJobProgress
    {
        public void Report(long completed, long total, string unit) => report(completed, total, unit);
    }
}
