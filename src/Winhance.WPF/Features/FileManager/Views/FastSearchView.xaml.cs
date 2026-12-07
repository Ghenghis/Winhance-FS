using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>
    /// Search tab view.
    /// </summary>
    public partial class FastSearchView : UserControl
    {
        public FastSearchView()
        {
            InitializeComponent();

            // The page is kept between tab switches (plan C14): the search box gets the keyboard each time it is shown.
            IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is true && IsLoaded)
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => QueryBox.Focus());
                }
            };
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            QueryBox.Focus();
            if (DataContext is FastSearchViewModel vm)
            {
                await vm.EnsureLoadedAsync();
            }
        }

        // A new Sort choice replaces a column the user clicked.
        private void OnSortChanged(object sender, SelectionChangedEventArgs e) => Controls.FileList.ClearSort(ResultsList);
    }
}
