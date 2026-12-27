using System.Windows.Controls;
using Winhance.WPF.Features.Common.ViewModels;

namespace Winhance.WPF.Features.Common.Controls;

/// <summary>The live readings of the PC at the bottom of the window.</summary>
public partial class LiveStatsStrip : UserControl
{
    public LiveStatsStrip()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as LiveStatsViewModel)?.Start();
        Unloaded += (_, _) => (DataContext as LiveStatsViewModel)?.Stop();
    }
}
