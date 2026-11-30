using System.Windows;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    /// <summary>
    /// The quick-search pop-up: shown by the global hotkey over whatever app is in front, hidden again by Esc, by
    /// opening a result or by clicking elsewhere.
    /// </summary>
    public partial class QuickSearchWindow : Window
    {
        public QuickSearchWindow(QuickSearchViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }

        private QuickSearchViewModel ViewModel => (QuickSearchViewModel)DataContext;

        /// <summary>Shows the window centred in the upper third of the screen and puts the cursor in the box.</summary>
        public void ShowAndFocus()
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + ((area.Width - Width) / 2);
            Top = area.Top + (area.Height / 5);
            Show();
            Activate();
            QueryBox.Focus();
            QueryBox.SelectAll();
        }

        private void Window_Deactivated(object? sender, System.EventArgs e) => Hide();

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            if (e.Key is Key.Enter or Key.Space && Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase)
            {
                return; // the focused button (the pin) handles it
            }

            switch (e.Key)
            {
                case Key.Escape:
                    Hide();
                    break;
                case Key.Down:
                case Key.Up:
                    Move(e.Key == Key.Down ? 1 : -1);
                    break;
                case Key.Enter when mods == ModifierKeys.Control:
                    Finish(QuickSearchViewModel.ShowInExplorer(ViewModel.Selected));
                    break;
                case Key.Enter:
                    Finish(QuickSearchViewModel.Open(ViewModel.Selected));
                    break;
                case Key.S when mods == ModifierKeys.Control:
                    ViewModel.ToggleSavedCommand.Execute(null);
                    break;
                case Key.C when mods == (ModifierKeys.Control | ModifierKeys.Shift) && ViewModel.Selected is { } hit:
                    Clipboard.SetText(hit.Path);
                    ViewModel.Status = $"Copied {hit.Path}";
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Finish(QuickSearchViewModel.Open(ViewModel.Selected));

        /// <summary>Arrow keys move through the results while typing continues in the box.</summary>
        private void Move(int step)
        {
            var count = ViewModel.Results.Count;
            if (count == 0)
            {
                return;
            }

            var index = ViewModel.Selected == null ? -1 : ViewModel.Results.IndexOf(ViewModel.Selected);
            index = System.Math.Clamp(index + step, 0, count - 1);
            ViewModel.Selected = ViewModel.Results[index];
            ResultList.ScrollIntoView(ViewModel.Selected);
        }

        private void Finish(string? error)
        {
            if (error == null)
            {
                Hide();
            }
            else
            {
                ViewModel.Status = error;
            }
        }
    }
}
