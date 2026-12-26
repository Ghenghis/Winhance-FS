using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Projects;

namespace Winhance.Tests.Agent.Storage;

/// <summary>Storage plans with the projects area's own comparison, on repositories that Git made (agent contract WF-22).</summary>
public sealed class StorageRealCoverageTests : ProjectFixture
{
    [GitFact]
    public async Task A_Plan_Leaves_Out_What_A_Real_Clone_Holds_And_Keeps_What_Only_This_Checkout_Has()
    {
        var ours = Repository("Game", "main.c");
        Write(In("Game", ".gitignore"), "*.log\nobj/\n");
        Write(In("Game", "game.csproj"), "<Project/>");
        Commit(ours, "more");
        Git(ours, "push", "-q");
        Write(In("Game", "debug.log"), "ignored");
        Write(In("Game", "obj", "game.dll"), "built");
        Write(In("Game", "obj", "notes.txt"), "mine");
        var clone = Path.Combine(Root, "elsewhere", "Game");
        Git(Root, "clone", "-q", "--no-hardlinks", ours, clone);
        Volumes.Pin(clone);
        var store = new StoragePlanStore(Path.Combine(Root, "plans"));
        var planner = new StoragePlanner(new DuplicateFinderService(Mock.Of<ILogService>()), new ForensicsService(Mock.Of<ILogService>()), Volumes, new WindowsStorageMeter(), new ModelProgramProbe(), store, Service);

        var coverage = await Service.CheckAsync(ours);
        coverage.Decision.Should().Be(CoverageDecision.VerifiedCopy, coverage.Reason);
        var plan = await planner.MakeAsync(new StorageRequest(StorageGoal.Retire, new[] { Work }));

        var left = store.Omissions(plan.Id).ToList();
        left.Where(o => o.Class == StorageClass.VerifiedElsewhere).Select(o => Path.GetRelativePath(ours, o.Path)).Where(p => !p.StartsWith(@".git\objects\", StringComparison.Ordinal))
            .Should().BeEquivalentTo("main.c", ".gitignore");
        left.Should().NotContain(o => o.Path.EndsWith("debug.log") || o.Path.EndsWith("notes.txt") || o.Path.Contains("hooks"));
        left.Where(o => o.Class == StorageClass.VerifiedElsewhere).Should().OnlyContain(o => o.Reason.Contains(clone)).And.HaveCountGreaterThan(2);

        Write(In("Game", "new.c"), "only here");
        plan = await planner.MakeAsync(new StorageRequest(StorageGoal.Retire, new[] { Work }));

        plan.Reasons.Single(r => r.Class == StorageClass.Unique).Examples.Should().Equal(In("Game", "new.c"));
        plan.Reasons.Should().NotContain(r => r.Class == StorageClass.VerifiedElsewhere);
    }

    [GitFact]
    public async Task Work_That_No_Copy_Has_Is_Unique_When_There_Is_No_Copy_At_All()
    {
        var ours = Repository("Lone", "main.c");
        Write(In("Lone", "main.c"), "changed");
        var store = new StoragePlanStore(Path.Combine(Root, "plans"));
        var planner = new StoragePlanner(new DuplicateFinderService(Mock.Of<ILogService>()), new ForensicsService(Mock.Of<ILogService>()), Volumes, new WindowsStorageMeter(), new ModelProgramProbe(), store, Service);

        var plan = await planner.MakeAsync(new StorageRequest(StorageGoal.Backup, new[] { ours }));

        plan.OmittedFiles.Should().Be(0);
        plan.Reasons.Should().ContainSingle(r => r.Class == StorageClass.Unique);
    }
}
