using System.Windows.Controls;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.Controls;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>The space map (1.9.0): a treemap and the same items as a list, inside Space Recovery.</summary>
    public partial class SpaceMapView : UserControl
    {
        public SpaceMapView()
        {
            InitializeComponent();
        }

        private SpaceMapViewModel? ViewModel => DataContext as SpaceMapViewModel;

        private void Map_ItemClicked(object? sender, TreeMapItem item)
        {
            if (ViewModel != null)
            {
                ViewModel.Selected = item;
                ItemList.ScrollIntoView(item);
            }
        }

        private void Map_ItemDoubleClicked(object? sender, TreeMapItem item) => ViewModel?.OpenCommand.Execute(item);

        private void ItemList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ViewModel?.OpenCommand.Execute(ViewModel.Selected);

        private void ItemList_KeyDown(object sender, KeyEventArgs e)
        {
            if (ViewModel == null)
            {
                return;
            }

            switch (e.Key)
            {
                case Key.Enter:
                    ViewModel.OpenCommand.Execute(ViewModel.Selected);
                    break;
                case Key.Back:
                    ViewModel.UpCommand.Execute(null);
                    break;
                case Key.Delete:
                    ViewModel.RecycleCommand.Execute(ViewModel.Selected);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }
    }
}
