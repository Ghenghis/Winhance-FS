using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>Search tab, "Inside files".</summary>
    public partial class ContentSearchView : UserControl
    {
        public ContentSearchView()
        {
            InitializeComponent();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is ContentSearchViewModel vm)
            {
                vm.Dispatch = action => Dispatcher.BeginInvoke(action);
                vm.ChooseFolder ??= () =>
                {
                    var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder to search inside" };
                    return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderNames.FirstOrDefault() : null;
                };
            }
        }

        private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is ContentSearchViewModel vm && ResultsList.SelectedItem is ContentRow)
            {
                vm.OpenCommand.Execute(null);
            }
        }
    }
}
