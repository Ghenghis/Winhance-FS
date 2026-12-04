using System.Collections.Generic;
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
                ViewModel.ProcessSelectionRestore += RestoreProcesses;
                ViewModel.ServiceSelectionRestore += RestoreServices;
                ViewModel.IsActive = true;
            }
        }

        private void View_Unloaded(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
            {
                ViewModel.ProcessSelectionRestore -= RestoreProcesses;
                ViewModel.ServiceSelectionRestore -= RestoreServices;
                ViewModel.IsActive = false;
            }
        }

        // A rebuilt list keeps what was selected (same process: same ID and start time; same service: same name).
        private void RestoreProcesses(IReadOnlySet<(int Id, long Created)> keys)
        {
            foreach (var row in ProcessList.Items.OfType<ProcessRow>().Where(r => keys.Contains((r.Id, r.Entry.CreateTime))))
            {
                ProcessList.SelectedItems.Add(row);
            }
        }

        private void RestoreServices(IReadOnlySet<string> names)
        {
            foreach (var row in ServiceList.Items.OfType<ServiceRow>().Where(r => names.Contains(r.Name)))
            {
                ServiceList.SelectedItems.Add(row);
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
