using System.Windows;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>The review window of one assistant proposal (plan D8): opened from its notice, never by itself.</summary>
    public partial class AssistantProposalWindow : Window
    {
        public AssistantProposalWindow(AssistantProposalViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            viewModel.RequestClose = Close;
        }

        /// <summary>Gets the proposal shown.</summary>
        public AssistantProposalViewModel ViewModel => (AssistantProposalViewModel)DataContext;

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        }
    }
}
