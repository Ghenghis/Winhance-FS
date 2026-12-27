using System.Windows;
using System.Windows.Controls;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.Controls;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.Agent;

namespace Winhance.PageCheck;

/// <summary>The strips under every page, in each state they can have, as if they were one page.</summary>
internal sealed class Strips : IAgentPage
{
    public string TitleKey => string.Empty;

    public int Order => int.MaxValue;

    public FrameworkElement CreateView()
    {
        var panel = new StackPanel();
        Add(new BackgroundStatusStrip { DataContext = Work("Updating the inside-files index", 0.43, "120 of 400 files", 10, true) });
        Add(new BackgroundStatusStrip { DataContext = Work("Checking for recently deleted files", null, null, 40, true) });
        Add(new BackgroundStatusStrip { DataContext = Work("Updating search by meaning", 0.71, "9,120 of 12,800 files", 90, false) });
        var stats = new LiveStatsViewModel(new NoReader());
        stats.Show(new SystemLoad(37, 62, 23_400_000_000, 34_281_799_680, 412_000_000, 96_500_000, 81, 11_800_000, 420_000, 0, 0));
        Add(new LiveStatsStrip { DataContext = stats });
        var none = new LiveStatsViewModel(new NoReader());
        none.Show(new SystemLoad(4, null, 9_000_000_000, 17_100_000_000, null, null, null, null, null, 0, 0));
        Add(new LiveStatsStrip { DataContext = none });
        return panel;

        void Add(UserControl strip)
        {
            strip.Margin = new Thickness(0, 0, 0, 10);
            panel.Children.Add(strip);
        }
    }

    public Task ShownAsync() => Task.CompletedTask;

    /// <summary>A job that reported for ten seconds and is looked at <paramref name="at"/> seconds after its start.</summary>
    private static BackgroundStatusViewModel Work(string title, double? done, string? detail, int at, bool ownWork)
    {
        var work = new BackgroundWork();
        var now = TimeSpan.Zero;
        var strip = new BackgroundStatusViewModel(work, a => a()) { Now = () => now };
        var job = work.Begin(title);
        for (var i = 0; i <= 10; i++)
        {
            now = TimeSpan.FromSeconds(i);
            job.Report(done - ((10 - i) * 0.01), detail);
        }

        for (var i = 11; i <= at; i++)
        {
            strip.Beat(TimeSpan.FromSeconds(i), ownWork);
        }

        return strip;
    }

    private sealed class NoReader : ISystemLoadReader
    {
        public SystemLoad Read(bool withHelpers) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
