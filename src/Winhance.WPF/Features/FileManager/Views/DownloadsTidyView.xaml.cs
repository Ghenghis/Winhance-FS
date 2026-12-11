using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>Downloads tidy (2.1, plan Z9), shown at the top of Smart Organizer.</summary>
    public partial class DownloadsTidyView : UserControl
    {
        public DownloadsTidyView()
        {
            InitializeComponent();
            // The header holds the title and the on/off switch, so the expander's own open/close button has no text
            // for screen readers: give it the panel's name.
            Panel.Loaded += (_, _) =>
            {
                if (Panel.Template?.FindName("HeaderSite", Panel) is ToggleButton header)
                {
                    AutomationProperties.SetName(header, AutomationProperties.GetName(Panel));
                }
            };
        }
    }
}
