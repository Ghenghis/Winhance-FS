using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    public partial class FileManagerView : UserControl
    {
        private Window? _window;
        private CommandPaletteViewModel? _palette;
        private IInputElement? _focusBeforePalette;

        public FileManagerView()
        {
            InitializeComponent();
            IsVisibleChanged += (_, e) => (DataContext as FileManagerViewModel)?.SetOnScreen((bool)e.NewValue);
        }

        private CommandPaletteViewModel? Palette => (DataContext as FileManagerViewModel)?.CommandPalette;

        // Ctrl+K (or Ctrl+Shift+P) is handled at the window, so it works wherever the keyboard is while the File
        // Manager is on screen, not only when a File Manager control already has focus.
        private void View_Loaded(object sender, RoutedEventArgs e)
        {
            _window = Window.GetWindow(this);
            if (_window != null)
            {
                _window.PreviewKeyDown += Window_PreviewKeyDown;
            }

            _palette = Palette;
            if (_palette != null)
            {
                _palette.PropertyChanged += Palette_PropertyChanged;
            }

            (DataContext as FileManagerViewModel)?.SetOnScreen(IsVisible);
        }

        private void View_Unloaded(object sender, RoutedEventArgs e)
        {
            (DataContext as FileManagerViewModel)?.SetOnScreen(false); // stops Activity's auto-refresh off screen

            if (_window != null)
            {
                _window.PreviewKeyDown -= Window_PreviewKeyDown;
                _window = null;
            }

            if (_palette != null)
            {
                _palette.PropertyChanged -= Palette_PropertyChanged;
                _palette = null;
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!IsVisible || Palette is not { } palette)
            {
                return;
            }

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var mods = Keyboard.Modifiers;
            if (key == Key.Escape && DataContext is FileManagerViewModel { IsHelpOpen: true } or FileManagerViewModel { IsWelcomeOpen: true })
            {
                ((FileManagerViewModel)DataContext).CloseHelpCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if ((mods == ModifierKeys.Control && key == Key.K) || (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.P))
            {
                palette.Toggle();
                e.Handled = true;
            }
        }

        private void Palette_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(CommandPaletteViewModel.IsOpen) || sender is not CommandPaletteViewModel palette)
            {
                return;
            }

            if (palette.IsOpen)
            {
                var focused = Keyboard.FocusedElement;
                _focusBeforePalette = focused is DependencyObject d && IsAncestorOf(d) && !PaletteOverlay.IsAncestorOf(d) ? focused : null;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    PaletteBox.Focus();
                    Keyboard.Focus(PaletteBox);
                });
            }
            else
            {
                // Back to where the keyboard was, before the chosen action runs (Rename and Delete act on the list
                // that had the keyboard).
                var back = _focusBeforePalette;
                _focusBeforePalette = null;
                if (back is UIElement element && element.IsVisible)
                {
                    element.Focus();
                }
                else
                {
                    Focus();
                }
            }
        }

        private void PaletteBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Palette is not { } palette)
            {
                return;
            }

            switch (e.Key)
            {
                case Key.Escape:
                    palette.Close();
                    break;
                case Key.Enter:
                    palette.RunSelected();
                    break;
                case Key.Down:
                    palette.Move(1);
                    break;
                case Key.Tab:
                    // Tab stays in the palette (the controls behind it are covered) and moves the highlight.
                    palette.Move(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                    break;
                case Key.Up:
                    palette.Move(-1);
                    break;
                case Key.PageDown:
                    palette.Move(8);
                    break;
                case Key.PageUp:
                    palette.Move(-8);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        private void PaletteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PaletteList.SelectedItem != null)
            {
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            }
        }

        private void PaletteList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(PaletteList, e.OriginalSource as DependencyObject) is ListViewItem { DataContext: PaletteCommand command })
            {
                Palette?.Execute(command);
                e.Handled = true;
            }
        }

        private void PaletteBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Palette?.Close();

        private void HelpBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            (DataContext as FileManagerViewModel)?.CloseHelpCommand.Execute(null);
    }
}
