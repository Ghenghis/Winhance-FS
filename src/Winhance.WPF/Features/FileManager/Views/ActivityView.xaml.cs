using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>"What changed": recent file activity on the live drives.</summary>
    public partial class ActivityView : UserControl
    {
        public ActivityView()
        {
            InitializeComponent();
            DataContextChanged += (_, e) =>
            {
                if (e.NewValue is ActivityViewModel vm)
                {
                    vm.Dispatch = action => Dispatcher.BeginInvoke(action);
                }
            };
        }

    }
}
