using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Winhance.WPF.Features.AdvancedTools.ViewModels;

namespace Winhance.WPF.Features.AdvancedTools.Views
{
    public partial class MemoryCleanerView : UserControl
    {
        public MemoryCleanerView()
        {
            InitializeComponent();
        }

        private MemoryCleanerViewModel? ViewModel => DataContext as MemoryCleanerViewModel;

        // The memory map refreshes every 2 seconds only while the page is on screen.
        private void View_Loaded(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
            {
                ViewModel.IsActive = true;
            }
        }

        private void View_Unloaded(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
            {
                ViewModel.IsActive = false;
            }
        }

        private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewModel == null)
            {
                return;
            }

            ViewModel.SelectedProcesses.Clear();
            ViewModel.SelectedProcesses.AddRange(ProcessList.SelectedItems.OfType<ProcessRow>());
        }

        private void ServiceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewModel == null)
            {
                return;
            }

            ViewModel.SelectedServices.Clear();
            ViewModel.SelectedServices.AddRange(ServiceList.SelectedItems.OfType<ServiceRow>());
        }
    }
}
