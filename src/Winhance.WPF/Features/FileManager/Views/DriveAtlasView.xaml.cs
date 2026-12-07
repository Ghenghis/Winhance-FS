using System.Windows.Controls;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>Drive Atlas (2.0.0): a coloured bar per indexed drive and its file types, inside Space Recovery.</summary>
    public partial class DriveAtlasView : UserControl
    {
        public DriveAtlasView()
        {
            InitializeComponent();
        }

        // Plan C2: Enter does what a double-click does.
        private void TypeList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && DataContext is DriveAtlasViewModel { SelectedType: { } type } vm)
            {
                vm.SearchFilesCommand.Execute(type);
                e.Handled = true;
            }
        }

        private void TypeList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is DriveAtlasViewModel { SelectedType: { } type } vm)
            {
                vm.SearchFilesCommand.Execute(type);
            }
        }
    }
}
