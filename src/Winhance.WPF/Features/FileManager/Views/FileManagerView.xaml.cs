using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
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
        private IInputElement? _focusBeforeGuide;
        private FileManagerViewModel? _guideOwner;

        public FileManagerView()
        {
            InitializeComponent();
            IsVisibleChanged += (_, e) => (DataContext as FileManagerViewModel)?.SetOnScreen((bool)e.NewValue);
            SizeChanged += (_, _) => FitHeader();
        }

        // Plan C4: on a short window (150 % or 200 % display scaling) the header shrinks so the pages keep their room.
        private void FitHeader()
        {
            // Smaller icon and title, no status line (the status bar below says the same); not a scaled-down copy.
            var compact = ActualHeight > 0 && ActualHeight < 700;
            HeaderGrid.Height = compact ? 50 : 80;
            HeaderInner.MinHeight = compact ? 50 : 80;
            HeaderIcon.Width = HeaderIcon.Height = compact ? 36 : 60;
            HeaderTitle.FontSize = compact ? 24 : 32;
            HeaderStatus.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            MainContent.Margin = new Thickness(0, compact ? 54 : 85, 0, 0);
        }

        // Plan C4: every tab is at least as wide as its label. When the strip is narrower than that, the icons go
        // first; only then does the strip scroll sideways (Tab, arrow keys and the mouse wheel still reach every tab).
        private void TabScroller_SizeChanged(object sender, SizeChangedEventArgs e) => FitTabs();

        private void FitTabs()
        {
            var available = TabScroller.ActualWidth;
            if (available <= 0)
            {
                return;
            }

            var tabs = TabGrid.Children.OfType<RadioButton>().ToList();
            double Need(bool icons, double padding = 10)
            {
                SetIcons(tabs, icons);
                foreach (var tab in tabs)
                {
                    tab.Padding = new Thickness(padding, 8, padding, 8);
                }

                var total = 0.0;
                foreach (UIElement child in TabGrid.Children)
                {
                    child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    total += child.DesiredSize.Width;
                }

                return total;
            }

            // Icons first, then tighter tabs; scrolling only if neither is enough.
            var need = Need(true);
            if (need > available)
            {
                need = Need(false);
            }

            if (need > available)
            {
                need = Need(false, 5);
            }
            foreach (UIElement child in TabGrid.Children)
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var column = TabGrid.ColumnDefinitions[Grid.GetColumn(child)];
                if (column.Width.IsStar)
                {
                    column.MinWidth = child.DesiredSize.Width;
                }
            }

            TabGrid.Width = Math.Max(available, need);
            UpdateTabArrows();
        }

        // The arrows show only while some tabs are out of view, each only when there is something on its side.
        private void UpdateTabArrows()
        {
            TabScroller.UpdateLayout();
            var overflow = TabScroller.ExtentWidth > TabScroller.ViewportWidth + 1;
            TabsLeft.Visibility = overflow && TabScroller.HorizontalOffset > 8 ? Visibility.Visible : Visibility.Collapsed;
            TabsRight.Visibility = overflow && TabScroller.HorizontalOffset < TabScroller.ScrollableWidth - 8 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TabScroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateTabArrows();

        private void TabsLeft_Click(object sender, RoutedEventArgs e) => TabScroller.ScrollToHorizontalOffset(Math.Max(0, TabScroller.HorizontalOffset - 240));

        private void TabsRight_Click(object sender, RoutedEventArgs e) => TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset + 240);

        // The chosen tab is always in view, also when it was chosen from the palette or with the keyboard.
        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            // 2.3.2: the header icon takes the open tab's family colour (docs/COLOURS.md).
            if (sender is FrameworkElement { Tag: string family } && HeaderIcon != null)
            {
                HeaderIcon.SetResourceReference(Control.ForegroundProperty, $"Feature{family}Brush");
            }

            if (sender is FrameworkElement tab)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => tab.BringIntoView());
            }
        }

        private static void SetIcons(IEnumerable<RadioButton> tabs, bool show)
        {
            foreach (var tab in tabs)
            {
                if (tab.Content is Panel { Children.Count: > 1 } panel && panel.Children[0] is FrameworkElement icon)
                {
                    icon.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                }
            }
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

            _guideOwner = DataContext as FileManagerViewModel;
            if (_guideOwner != null)
            {
                _guideOwner.PropertyChanged += Guide_PropertyChanged;
            }

            (DataContext as FileManagerViewModel)?.SetOnScreen(IsVisible);
        }

        // Plan C2: Help and the welcome take the keyboard while open (Tab stays inside), and give it back on close.
        private void Guide_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(FileManagerViewModel.IsGuideOpen) || sender is not FileManagerViewModel vm)
            {
                return;
            }

            if (vm.IsGuideOpen)
            {
                var focused = Keyboard.FocusedElement;
                _focusBeforeGuide = focused is DependencyObject d && IsAncestorOf(d) && !HelpOverlay.IsAncestorOf(d) ? focused : null;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => HelpCloseButton.Focus());
            }
            else
            {
                var back = _focusBeforeGuide;
                _focusBeforeGuide = null;
                if (back is UIElement element && element.IsVisible)
                {
                    element.Focus();
                }
            }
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

            if (_guideOwner != null)
            {
                _guideOwner.PropertyChanged -= Guide_PropertyChanged;
                _guideOwner = null;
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
