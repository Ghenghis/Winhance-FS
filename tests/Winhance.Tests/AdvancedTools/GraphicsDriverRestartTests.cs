using System;
using System.Collections.Generic;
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
/// Plan G10: "Restart the graphics driver" (Win+Ctrl+Shift+B). The key presses go to a fake here: no key is ever sent
/// and no driver restarted by these tests.
/// </summary>
public sealed class GraphicsDriverRestartTests
{
    private const ulong MB = 1024 * 1024;
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_Restart_Sends_Win_Ctrl_Shift_B_And_Says_Whether_Windows_Took_It()
    {
        ushort[]? sent = null;
        var restarter = new GraphicsDriverRestarter(keys =>
        {
            sent = keys;
            return keys.Length * 2;
        });

        var ok = await restarter.RestartAsync();

        sent.Should().Equal((ushort)0x5B, (ushort)0x11, (ushort)0x10, (ushort)0x42); // Win, Ctrl, Shift, B
        ok.Succeeded.Should().BeTrue();
        ok.Message.Should().Contain("flashes");

        var refused = await new GraphicsDriverRestarter(_ => 0).RestartAsync();
        refused.Succeeded.Should().BeFalse();
        refused.Message.Should().Contain("Win+Ctrl+Shift+B yourself");
    }

    private static (MemoryCleanerViewModel Vm, Mock<IGraphicsDriverRestarter> Driver, List<string> Asked) Page(bool answer, bool holders)
    {
        var watch = new Mock<IGpuMemoryWatch>();
        watch.SetupGet(w => w.Available).Returns(true);
        watch.SetupGet(w => w.IsWatching).Returns(true);
        watch.Setup(w => w.FindMinimizedHolders(It.IsAny<TimeSpan>(), It.IsAny<ulong>()))
            .Returns(holders ? new[] { new MinimizedGpuHolder(10, 1010, "game.exe", "Game", 1500 * MB, T0) } : Array.Empty<MinimizedGpuHolder>());
        var driver = new Mock<IGraphicsDriverRestarter>();
        driver.Setup(d => d.RestartAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "The graphics driver is restarting."));
        var asked = new List<string>();
        var vm = new MemoryCleanerViewModel(Mock.Of<IMemoryCleanerService>(), null)
        {
            GpuWatch = watch.Object,
            GraphicsDriver = driver.Object,
            Confirm = (_, message) =>
            {
                asked.Add(message);
                return answer;
            },
            Now = () => T0.AddMinutes(20).ToLocalTime(),
        };
        return (vm, driver, asked);
    }

    [Fact]
    public async Task It_Is_Offered_Only_While_Minimized_Programs_Hold_Graphics_Memory()
    {
        var (none, _, _) = Page(answer: true, holders: false);
        await none.FindGpuHoldersCommand.ExecuteAsync(null);
        none.IsGraphicsDriverRestartOffered.Should().BeFalse();

        var (held, _, _) = Page(answer: true, holders: true);
        await held.FindGpuHoldersCommand.ExecuteAsync(null);
        held.IsGraphicsDriverRestartOffered.Should().BeTrue();
    }

    [Fact]
    public async Task It_Asks_First_Explains_The_Flash_And_Restarts_Only_On_Yes()
    {
        var (vm, driver, asked) = Page(answer: false, holders: true);
        await vm.RestartGraphicsDriverCommand.ExecuteAsync(null);
        asked.Should().ContainSingle().Which.Should().Contain("Win+Ctrl+Shift+B").And.Contain("flashes").And.Contain("Programs keep running");
        driver.Verify(d => d.RestartAsync(It.IsAny<CancellationToken>()), Times.Never);
        vm.IsBusy.Should().BeFalse();

        var (yes, yesDriver, _) = Page(answer: true, holders: true);
        await yes.RestartGraphicsDriverCommand.ExecuteAsync(null);
        yesDriver.Verify(d => d.RestartAsync(It.IsAny<CancellationToken>()), Times.Once);
        yes.StatusMessage.Should().Be("The graphics driver is restarting.");
        yes.IsBusy.Should().BeFalse();
    }
}
