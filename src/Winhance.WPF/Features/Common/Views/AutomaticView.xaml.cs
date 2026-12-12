using System.Windows.Controls;

namespace Winhance.WPF.Features.Common.Views;

/// <summary>2.3 (plan Z17): the Automatic page.</summary>
public partial class AutomaticView : UserControl
{
    public AutomaticView()
    {
        InitializeComponent();
        // Switches can change elsewhere (Settings, the Memory Cleaner) while the page is away: read them again.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && DataContext is ViewModels.AutomaticViewModel vm)
            {
                vm.Refresh();
            }
        };
    }
}
