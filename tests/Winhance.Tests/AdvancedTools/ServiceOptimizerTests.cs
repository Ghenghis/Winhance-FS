using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Plan G8: the service optimizer, with a fake service controller and a fake restore point maker: no real service,
/// start type or restore point is ever touched by these tests.
/// </summary>
public sealed class ServiceOptimizerTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-svcopt-" + Guid.NewGuid().ToString("N")[..10]);
    private DateTime _now = T0;

    public ServiceOptimizerTests()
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

    /// <summary>Services as the fake service manager has them; start types change only through SetStartKindAsync.</summary>
    private sealed class FakeController : IServiceStartController
    {
        public Dictionary<string, ServiceConfigInfo> Services { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(string Name, ServiceStartKind Kind)> Calls { get; } = new();

        public Func<string, bool>? FailFor { get; set; }

        public Action<string>? BeforeSet { get; set; }

        public void Add(string name, ServiceStartKind kind, ServiceState state = ServiceState.Running, bool alone = true, bool driver = false, double cpuSeconds = 1) =>
            Services[name] = new ServiceConfigInfo(name, name + " service", state, kind, driver, state == ServiceState.Running ? 100 + Services.Count : 0,
                alone, state == ServiceState.Running ? TimeSpan.FromSeconds(cpuSeconds) : null);

        public void AddCpu(string name, double seconds) =>
            Services[name] = Services[name] with { HostCpuTime = Services[name].HostCpuTime!.Value + TimeSpan.FromSeconds(seconds) };

        public Task<IReadOnlyList<ServiceConfigInfo>> ReadServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ServiceConfigInfo>>(Services.Values.ToList());

        public Task SetStartKindAsync(string name, ServiceStartKind kind, CancellationToken cancellationToken = default)
        {
            BeforeSet?.Invoke(name);
            Calls.Add((name, kind));
            if (FailFor?.Invoke(name) == true)
            {
                throw new InvalidOperationException("access denied");
            }

            Services[name] = Services[name] with { StartKind = kind };
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRestorePoints(RestorePointOutcome outcome) : IRestorePointMaker
    {
        public int Made { get; private set; }

        public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
        {
            Made++;
            return Task.FromResult(new RestorePointResult(outcome, outcome == RestorePointOutcome.SystemRestoreOff ? "System Restore is turned off on this PC." : "A restore point was made first."));
        }
    }

    /// <summary>The knowledge base, as the tests need it: a few verdicts, everything else unknown.</summary>
    private static IProgramKnowledgeService Knowledge()
    {
        var k = new Mock<IProgramKnowledgeService>();
        k.Setup(x => x.DescribeService(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns((string name, string? _, string? _) =>
            {
                var verdict = name switch
                {
                    "IdleSafe" or "Busy" or "Shared" or "Drv" or "AlreadyManual" or "RpcSs" => SafetyVerdict.Safe,
                    "NeverStop" => SafetyVerdict.Never,
                    _ => SafetyVerdict.Unknown,
                };
                return new KnowledgeEntry(name, $"{name} does things", null, verdict, "Its feature waits until it starts", "Start it again", verdict == SafetyVerdict.Unknown ? KnowledgeSource.None : KnowledgeSource.KnowledgeBase);
            });
        return k.Object;
    }

    private (ServiceOptimizer Optimizer, FakeController Controller, FakeRestorePoints Points) Make(RestorePointOutcome outcome = RestorePointOutcome.Created)
    {
        var c = new FakeController();
        c.Add("IdleSafe", ServiceStartKind.Automatic);
        c.Add("IdleUnknown", ServiceStartKind.AutomaticDelayed, ServiceState.Stopped);
        c.Add("Busy", ServiceStartKind.Automatic);
        c.Add("Shared", ServiceStartKind.Automatic, alone: false);
        c.Add("RpcSs", ServiceStartKind.Automatic);
        c.Add("NeverStop", ServiceStartKind.Automatic);
        c.Add("Drv", ServiceStartKind.Automatic, driver: true);
        c.Add("AlreadyManual", ServiceStartKind.Manual, ServiceState.Stopped);
        var points = new FakeRestorePoints(outcome);
        var o = new ServiceOptimizer(c, points, Knowledge(), null, Path.Combine(_dir, "service-optimizer.json"), () => _now);
        return (o, c, points);
    }

    /// <summary>Three weeks and a day of hourly looks (one a day is enough here): Busy works every day.</summary>
    private async Task WatchThreeWeeks(ServiceOptimizer o, FakeController c)
    {
        for (var day = 0; day <= 22; day++)
        {
            _now = T0.AddDays(day);
            if (day > 0)
            {
                c.AddCpu("Busy", 2);
            }

            await o.SampleAsync();
        }
    }

    [Fact]
    public async Task Nothing_Is_Proposed_Before_The_Services_Were_Watched_Long_Enough()
    {
        var (o, c, _) = Make();
        await o.SampleAsync();
        _now = T0.AddDays(10);
        await o.SampleAsync();

        (await o.ProposeAsync(TimeSpan.FromDays(21))).Should().BeEmpty();
        o.WatchedSinceUtc.Should().Be(T0);
        c.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_Proposal_Lists_Idle_Automatic_Services_And_Never_Protected_Ones_Drivers_Or_Busy_Ones()
    {
        var (o, c, _) = Make();
        await WatchThreeWeeks(o, c);

        var proposals = await o.ProposeAsync(TimeSpan.FromDays(21));

        proposals.Select(p => p.Name).Should().BeEquivalentTo("IdleSafe", "IdleUnknown");
        proposals.Should().NotContain(p => p.Name == "RpcSs", "Windows needs it (protected list)");
        proposals.Should().NotContain(p => p.Name == "NeverStop", "the knowledge base says never stop it");
        proposals.Should().NotContain(p => p.Name == "Drv", "drivers are never touched");
        proposals.Should().NotContain(p => p.Name == "Busy" || p.Name == "Shared", "they did work (or share a process, so their work cannot be told apart)");
        proposals.Should().NotContain(p => p.Name == "AlreadyManual");

        var safe = proposals.Single(p => p.Name == "IdleSafe");
        safe.Recommended.Should().BeTrue();
        safe.IdleDays.Should().Be(22);
        safe.Reason.Should().Contain("no work in the 22 days");
        safe.Knowledge.WhatItIs.Should().Be("IdleSafe does things");
        var unknown = proposals.Single(p => p.Name == "IdleUnknown");
        unknown.Recommended.Should().BeFalse("unknown is never called safe");
        unknown.Reason.Should().Contain("not running at any look");
        c.Calls.Should().BeEmpty("finding changes nothing");
    }

    [Fact]
    public async Task Apply_Makes_A_Restore_Point_Records_The_Originals_First_And_Only_Sets_Manual()
    {
        var (o, c, points) = Make();
        await WatchThreeWeeks(o, c);
        var proposals = await o.ProposeAsync(TimeSpan.FromDays(21));
        var file = Path.Combine(_dir, "service-optimizer.json");
        c.BeforeSet = name => File.ReadAllText(file).Should().Contain($"\"Name\":\"{name}\"", "the original is saved before the service is changed");

        var result = await o.ApplyAsync(proposals, continueWithoutRestorePoint: false);

        result.Applied.Should().BeTrue(result.Message);
        points.Made.Should().Be(1);
        c.Calls.Should().Equal(("IdleSafe", ServiceStartKind.Manual), ("IdleUnknown", ServiceStartKind.Manual));
        c.Services["IdleSafe"].StartKind.Should().Be(ServiceStartKind.Manual);
        o.Changes.Select(x => (x.Name, x.Original, x.Applied)).Should().BeEquivalentTo(new[]
        {
            ("IdleSafe", ServiceStartKind.Automatic, ServiceStartKind.Manual),
            ("IdleUnknown", ServiceStartKind.AutomaticDelayed, ServiceStartKind.Manual),
        });
        result.Message.Should().Contain("2 of 2").And.Contain("Revert all");

        // The record survives a restart of the app.
        var reopened = new ServiceOptimizer(c, points, Knowledge(), null, file, () => _now);
        reopened.Changes.Select(x => x.Name).Should().BeEquivalentTo("IdleSafe", "IdleUnknown");
        (await reopened.ProposeAsync(TimeSpan.FromDays(21))).Should().BeEmpty("what was changed is not proposed again");
    }

    [Fact]
    public async Task Apply_Refuses_Protected_Services_And_Drivers_Even_When_Asked()
    {
        var (o, c, _) = Make();
        var k = Knowledge();
        var forced = new[] { "RpcSs", "NeverStop", "Drv", "AlreadyManual" }
            .Select(n => new ServiceProposal(n, n, ServiceStartKind.Automatic, 30, "forced", k.DescribeService(n), true))
            .ToList();

        var result = await o.ApplyAsync(forced, continueWithoutRestorePoint: false);

        result.Applied.Should().BeFalse();
        result.Outcomes.Should().OnlyContain(x => !x.Succeeded);
        c.Calls.Should().BeEmpty();
        o.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_A_Restore_Point_Nothing_Changes_Until_The_User_Agrees()
    {
        var (o, c, _) = Make(RestorePointOutcome.SystemRestoreOff);
        await WatchThreeWeeks(o, c);
        var proposals = await o.ProposeAsync(TimeSpan.FromDays(21));

        var first = await o.ApplyAsync(proposals, continueWithoutRestorePoint: false);
        first.NeedsConsentWithoutRestorePoint.Should().BeTrue();
        first.Applied.Should().BeFalse();
        first.Message.Should().Contain("System Restore is turned off");
        c.Calls.Should().BeEmpty();

        var second = await o.ApplyAsync(proposals, continueWithoutRestorePoint: true);
        second.Applied.Should().BeTrue();
        second.Message.Should().Contain("No restore point");
        o.Changes.Should().HaveCount(2);
    }

    [Fact]
    public async Task Revert_All_Restores_Every_Original_Start_Type_And_Keeps_What_Failed()
    {
        var (o, c, _) = Make();
        await WatchThreeWeeks(o, c);
        await o.ApplyAsync(await o.ProposeAsync(TimeSpan.FromDays(21)), continueWithoutRestorePoint: false);
        c.Calls.Clear();

        c.FailFor = name => name == "IdleUnknown";
        var failed = await o.RevertAllAsync();
        failed.Single(x => x.Name == "IdleUnknown").Succeeded.Should().BeFalse();
        o.Changes.Should().ContainSingle().Which.Name.Should().Be("IdleUnknown", "a revert that failed stays recorded");

        c.FailFor = null;
        var reverted = await o.RevertAllAsync();
        reverted.Should().ContainSingle().Which.Succeeded.Should().BeTrue();
        o.Changes.Should().BeEmpty();
        c.Services["IdleSafe"].StartKind.Should().Be(ServiceStartKind.Automatic);
        c.Services["IdleUnknown"].StartKind.Should().Be(ServiceStartKind.AutomaticDelayed);
        c.Calls.Should().Contain(("IdleSafe", ServiceStartKind.Automatic)).And.Contain(("IdleUnknown", ServiceStartKind.AutomaticDelayed));
    }

    [Fact]
    public async Task Disable_Is_Never_Requested_And_The_Real_Controller_Refuses_It()
    {
        var (o, c, _) = Make();
        await WatchThreeWeeks(o, c);
        await o.ApplyAsync(await o.ProposeAsync(TimeSpan.FromDays(21)), continueWithoutRestorePoint: true);
        await o.RevertAllAsync();
        c.Calls.Should().NotBeEmpty();
        c.Calls.Should().NotContain(x => x.Kind == ServiceStartKind.Disabled || x.Kind == ServiceStartKind.Boot || x.Kind == ServiceStartKind.System);

        // The Windows controller refuses before it opens the service manager (no real service is touched).
        var real = new WindowsServiceStartController(Mock.Of<IMemoryCleanerService>());
        foreach (var kind in new[] { ServiceStartKind.Disabled, ServiceStartKind.Boot, ServiceStartKind.System, ServiceStartKind.Unknown })
        {
            await real.Invoking(r => r.SetStartKindAsync("NoSuchService_wfs_test", kind)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    [Fact]
    public void Start_Types_And_Restore_Point_Answers_Are_Read_Right()
    {
        WindowsServiceStartController.ParseStartType("Automatic (delayed)").Should().Be(ServiceStartKind.AutomaticDelayed);
        WindowsServiceStartController.ParseStartType("Manual").Should().Be(ServiceStartKind.Manual);
        WindowsServiceStartController.ParseStartType("whatever").Should().Be(ServiceStartKind.Unknown);

        PowerShellRestorePointMaker.Interpret("CREATED").Outcome.Should().Be(RestorePointOutcome.Created);
        PowerShellRestorePointMaker.Interpret("RECENT: A new system restore point cannot be created because one has already been created within the past 1440 minutes.")
            .Covered.Should().BeTrue();
        PowerShellRestorePointMaker.Interpret("FAILED: This operation cannot be performed because System Restore is disabled.")
            .Outcome.Should().Be(RestorePointOutcome.SystemRestoreOff);
        PowerShellRestorePointMaker.Interpret("FAILED: Access denied").Outcome.Should().Be(RestorePointOutcome.Failed);
        PowerShellRestorePointMaker.Interpret(string.Empty).Covered.Should().BeFalse();
    }

    [Fact]
    public async Task The_Page_Lists_Explains_Asks_And_Applies_Only_The_Ticked_Ones()
    {
        var (o, c, _) = Make();
        await WatchThreeWeeks(o, c);
        var asked = new List<string>();
        var answer = false;
        var vm = new MemoryCleanerViewModel(null, null)
        {
            ServiceOptimizer = o,
            Confirm = (_, message) =>
            {
                asked.Add(message);
                return answer;
            },
            Now = () => _now.ToLocalTime(),
        };
        vm.HasServiceOptimizer.Should().BeTrue();

        vm.IsOptimizerOpen = true;
        await vm.FindIdleServicesCommand.ExecuteAsync(null);
        vm.ServiceProposals.Select(r => (r.Name, r.IsChosen)).Should().BeEquivalentTo(new[] { ("IdleSafe", true), ("IdleUnknown", false) },
            "only the ones the knowledge base calls safe are ticked at first");
        vm.ServiceProposals[0].Explanation.Should().Contain("IdleSafe does things");
        vm.OptimizerSummary.Should().Contain("2 service(s)");

        await vm.ApplyServiceProposalsCommand.ExecuteAsync(null);
        asked.Should().ContainSingle().Which.Should().Contain("IdleSafe").And.Contain("restore point").And.Contain("none is disabled");
        c.Calls.Should().BeEmpty("the user said no");

        answer = true;
        await vm.ApplyServiceProposalsCommand.ExecuteAsync(null);
        c.Calls.Should().Equal(("IdleSafe", ServiceStartKind.Manual));
        vm.HasOptimizerChanges.Should().BeTrue();

        await vm.RevertAllServiceChangesCommand.ExecuteAsync(null);
        c.Services["IdleSafe"].StartKind.Should().Be(ServiceStartKind.Automatic);
        vm.OptimizerSummary.Should().Contain("Reverted 1 of 1");
        vm.IsBusy.Should().BeFalse();
    }
}
