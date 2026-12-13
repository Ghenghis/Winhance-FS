using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Winhance.WPF.Features.FileManager.Views;

/// <summary>Plan D9, shown in Smart Organizer.</summary>
public partial class FolderRulesView : UserControl
{
    public FolderRulesView()
    {
        InitializeComponent();
        // The header holds the title and its explanation, so the expander's own open/close button has no text for
        // screen readers: give it the panel's name (as Downloads tidy does; plan C3).
        Panel.Loaded += (_, _) =>
        {
            if (Panel.Template?.FindName("HeaderSite", Panel) is ToggleButton header)
            {
                AutomationProperties.SetName(header, AutomationProperties.GetName(Panel));
            }
        };
    }
}
