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

        private void TypeList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is DriveAtlasViewModel { SelectedType: { } type } vm)
            {
                vm.SearchFilesCommand.Execute(type);
            }
        }
    }
}
