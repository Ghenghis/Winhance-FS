using System.Windows;
using System.Windows.Controls;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.Controls;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.PageCheck;

/// <summary>The storage map, as if it were a page: one drive alone, and a folder of very different sizes.</summary>
internal sealed class Maps : IAgentPage
{
    private const long GB = 1L << 30;

    private static readonly (string Kind, double Share)[] Mix =
        [("data", 0.23), ("apps", 0.21), ("disk images", 0.14), ("archives", 0.10), ("other", 0.096), ("code", 0.09), ("pictures", 0.088), ("video", 0.014), ("system", 0.012), ("documents", 0.008), ("music", 0.002)];

    public string TitleKey => string.Empty;

    public int Order => int.MaxValue;

    public FrameworkElement CreateView()
    {
        var panel = new StackPanel();
        panel.Children.Add(new TreeMapControl { Height = 400, Margin = new Thickness(0, 0, 0, 12), ItemsSource = [Item("C:\\", 1546, 0, 1904, 503)] });
        string[] folders = ["Users", "Program Files", "Windows", "Games", "ProgramData", "Projects", "Temp", "Drivers", "Recovery", "Logs"];
        panel.Children.Add(new TreeMapControl { Height = 400, ItemsSource = folders.Select((name, i) => Item(name, 620 / (1 << i), i)).ToList() });
        return panel;
    }

    public Task ShownAsync() => Task.CompletedTask;

    private static TreeMapItem Item(string name, long gigabytes, int turn, long capacity = 0, long free = 0)
    {
        var parts = Mix.Select((m, i) => new TreeMapPart(DriveAtlasViewModel.TitleOf(Mix[(i + turn) % Mix.Length].Kind), DriveAtlasViewModel.BrushOf(Mix[(i + turn) % Mix.Length].Kind), (long)(m.Share * gigabytes * GB))).ToList();
        return new TreeMapItem { Name = name, Size = Math.Max(1, gigabytes) * GB, ItemCount = 6_837_298, IsDirectory = true, Capacity = capacity * GB, Free = free * GB, Parts = parts, Fill = parts[0].Brush, KindTitle = parts[0].Title };
    }
}
