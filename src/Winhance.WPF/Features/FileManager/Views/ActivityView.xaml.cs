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

        private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem
                && DataContext is ActivityViewModel vm && vm.OpenCommand.CanExecute(null))
            {
                vm.OpenCommand.Execute(null);
            }
        }

        private void List_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && DataContext is ActivityViewModel vm && vm.OpenCommand.CanExecute(null))
            {
                vm.OpenCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
