using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Views
{
    public partial class DualPaneBrowserView : UserControl
    {
        public DualPaneBrowserView()
        {
            InitializeComponent();
            DataContextChanged += (_, e) =>
            {
                if (e.OldValue is DualPaneBrowserViewModel old)
                {
                    old.SelectionRestored -= OnSelectionRestored;
                }

                if (e.NewValue is DualPaneBrowserViewModel vm)
                {
                    vm.SelectionRestored += OnSelectionRestored;
                }
            };
        }

        private void CrumbBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitCrumbs(sender as Border);

        private void CrumbItems_SizeChanged(object sender, SizeChangedEventArgs e) =>
            FitCrumbs(((sender as FrameworkElement)?.Parent as FrameworkElement)?.Parent as Border);

        /// <summary>Lists the folders a long path hides at the start of the bar; picking one opens it.</summary>
        private void CrumbOverflow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: IReadOnlyList<PathCrumb> hidden } button || ViewModel is not { } vm)
            {
                return;
            }

            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            foreach (var crumb in hidden)
            {
                var target = crumb;
                var item = new MenuItem { Header = crumb.Name.Replace("_", "__", StringComparison.Ordinal) };
                item.Click += (_, _) => vm.NavigateCrumbCommand.Execute(target);
                menu.Items.Add(item);
            }

            menu.IsOpen = true;
        }

        /// <summary>
        /// Short paths show whole. A path too long for the bar shows its end (the folders nearest): the first folders
        /// are hidden whole until the rest fits, so no folder is ever cut in half, and a "..." button at the start lists
        /// them (plan C4). Clicking the bar shows the full path in the box beneath.
        /// </summary>
        private static void FitCrumbs(Border? bar)
        {
            if (bar?.Child is not DockPanel panel || bar.ActualWidth <= 0 ||
                panel.Children.OfType<ItemsControl>().FirstOrDefault() is not { } items ||
                panel.Children.OfType<Button>().FirstOrDefault() is not { } more)
            {
                return;
            }

            var crumbs = Enumerable.Range(0, items.Items.Count)
                .Select(i => items.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement)
                .ToList();
            if (crumbs.Count == 0 || crumbs.Any(c => c == null))
            {
                return; // not made yet; the bar is fitted again when they are
            }

            var room = bar.ActualWidth - bar.BorderThickness.Left - bar.BorderThickness.Right - 1;
            var widths = crumbs.Select(c =>
            {
                c!.Visibility = Visibility.Visible;
                c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return c.DesiredSize.Width;
            }).ToList();
            var total = widths.Sum();
            if (total > room)
            {
                room -= more.Width; // the "..." button takes its place at the start
            }

            var hidden = new List<PathCrumb>();
            for (var i = 0; i < crumbs.Count; i++)
            {
                var hide = total > room && i < crumbs.Count - 1;
                if (hide)
                {
                    total -= widths[i];
                    if (items.Items[i] is PathCrumb crumb)
                    {
                        hidden.Add(crumb);
                    }
                }

                crumbs[i]!.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
            }

            more.Tag = hidden;
            more.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            items.HorizontalAlignment = HorizontalAlignment.Left;
        }

        private DualPaneBrowserViewModel? ViewModel => DataContext as DualPaneBrowserViewModel;

        private bool _restoringSelection;

        /// <summary>
        /// Re-selects every row of a multi-selection after the view model rebuilt a pane's list. Each added row raises
        /// SelectionChanged, so mirroring into the view model is paused meanwhile and done once at the end (otherwise
        /// restoring n rows would copy the growing selection n times).
        /// </summary>
        private void OnSelectionRestored(object? sender, PaneSelection selection)
        {
            var list = selection.IsLeft ? LeftPaneList : RightPaneList;
            var already = new HashSet<object>(list.SelectedItems.Cast<object>());
            _restoringSelection = true;
            try
            {
                foreach (var item in selection.Items)
                {
                    if (already.Add(item))
                    {
                        list.SelectedItems.Add(item);
                    }
                }
            }
            finally
            {
                _restoringSelection = false;
            }

            MirrorSelection(list);
        }

        private bool IsLeft(object sender) => ReferenceEquals(sender, LeftPaneList);

        private void ActivatePane(object sender)
        {
            if (ViewModel != null)
            {
                ViewModel.IsLeftPaneActive = IsLeft(sender);
            }
        }

        private void Pane_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ActivatePane(sender);

        // Right-click must activate the pane before the context menu command runs.
        private void Pane_PreviewMouseDown(object sender, MouseButtonEventArgs e) => ActivatePane(sender);

        /// <summary>
        /// ListView.SelectedItems is read-only, so the full multi-selection is mirrored into the
        /// view model's SelectedLeftItems/SelectedRightItems here (commands read those collections).
        /// </summary>
        private void Pane_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewModel == null || sender is not ListView list || _restoringSelection)
            {
                return;
            }

            MirrorSelection(list);
        }

        private void MirrorSelection(ListView list)
        {
            if (ViewModel == null)
            {
                return;
            }

            var target = IsLeft(list) ? ViewModel.SelectedLeftItems : ViewModel.SelectedRightItems;
            var selected = list.SelectedItems.OfType<FileItemViewModel>().Where(i => !i.IsParentDirectory).ToList();
            target.Clear();
            foreach (var item in selected)
            {
                target.Add(item);
            }
        }

        private void Pane_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
            {
                ActivatePane(sender);
                PromptRename();
                e.Handled = true;
            }
            else if (e.Key == Key.F3 && Keyboard.Modifiers == ModifierKeys.None && DataContext is ViewModels.DualPaneBrowserViewModel quick)
            {
                // F3: quick view of the selection (as the palette and Help say).
                ActivatePane(sender);
                if (quick.QuickViewCommand.CanExecute(null))
                {
                    quick.QuickViewCommand.Execute(null);
                }

                e.Handled = true;
            }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                // Ctrl+F: filter the active pane.
                ActivatePane(sender);
                FilterBox.Focus();
                FilterBox.SelectAll();
                e.Handled = true;
            }
        }

        private void FilterBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && DataContext is ViewModels.DualPaneBrowserViewModel vm)
            {
                vm.PaneFilter = string.Empty;
                (vm.IsLeftPaneActive ? LeftPaneList : RightPaneList).Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Down && DataContext is ViewModels.DualPaneBrowserViewModel vm2)
            {
                // Down arrow moves into the filtered list. Apply the text typed in the last 150 ms first (the binding
                // is delayed), so the row chosen is one the filter keeps.
                FilterBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                var list = vm2.IsLeftPaneActive ? LeftPaneList : RightPaneList;
                if (list.Items.Count > 0)
                {
                    list.SelectedIndex = Math.Min(list.Items.Count - 1, list.Items[0] is ViewModels.FileItemViewModel { IsParentDirectory: true } ? 1 : 0);

                    // The list is virtualized: a scrolled-away row has no container until it is brought into view.
                    var item = list.SelectedItem;
                    list.ScrollIntoView(item);
                    if (list.ItemContainerGenerator.ContainerFromItem(item) is UIElement row)
                    {
                        row.Focus();
                    }
                    else
                    {
                        list.Dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Loaded,
                            () => ((list.ItemContainerGenerator.ContainerFromItem(item) as UIElement) ?? list).Focus());
                    }
                }

                e.Handled = true;
            }
        }

        /// <summary>
        /// Shortcuts that work anywhere in the browser: tabs (Ctrl+T, Ctrl+W, Ctrl+Tab, Ctrl+Shift+Tab,
        /// Ctrl+Shift+T), the path box (Ctrl+L, Alt+D, F4) and Undo (Ctrl+Z, except while typing in a text box).
        /// </summary>
        private void View_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null)
            {
                return;
            }

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var mods = Keyboard.Modifiers;
            var inTextBox = Keyboard.FocusedElement is TextBox;
            if (mods == ModifierKeys.Control && key == Key.T)
            {
                vm.NewTabCommand.Execute(null);
                FocusActiveListSoon();
            }
            else if (mods == ModifierKeys.Control && (key == Key.W || key == Key.F4))
            {
                vm.CloseTabCommand.Execute(null);
                FocusActiveListSoon();
            }
            else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.T)
            {
                vm.ReopenClosedTabCommand.Execute(null);
                FocusActiveListSoon();
            }
            else if (mods == ModifierKeys.Control && key == Key.Tab)
            {
                vm.NextTabCommand.Execute(null);
                FocusActiveListSoon();
            }
            else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Tab)
            {
                vm.PreviousTabCommand.Execute(null);
                FocusActiveListSoon();
            }
            else if ((mods == ModifierKeys.Control && key == Key.L) || (mods == ModifierKeys.Alt && key == Key.D) || (mods == ModifierKeys.None && key == Key.F4 && !inTextBox))
            {
                var box = vm.IsLeftPaneActive ? LeftPathBox : RightPathBox;
                box.Focus();
                box.SelectAll();
            }
            else if (mods == ModifierKeys.Control && key == Key.Z && !inTextBox)
            {
                _ = vm.UndoLastCommand.ExecuteAsync(null);
            }
            else
            {
                return;
            }

            e.Handled = true;
        }

        /// <summary>After a tab shortcut the new folder's list keeps the keyboard (once it is filled).</summary>
        private void FocusActiveListSoon() => Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            () => (ViewModel?.IsLeftPaneActive != false ? LeftPaneList : RightPaneList).Focus());

        /// <summary>Esc in a path box puts the current folder back and returns to the list.</summary>
        private void PathBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || ViewModel is not { } vm)
            {
                return;
            }

            var isLeft = ReferenceEquals(sender, LeftPathBox);
            var crumbs = isLeft ? vm.LeftCrumbs : vm.RightCrumbs;
            if (crumbs.Count > 0)
            {
                if (isLeft)
                {
                    vm.LeftPanePath = crumbs[^1].Path;
                }
                else
                {
                    vm.RightPanePath = crumbs[^1].Path;
                }
            }

            (isLeft ? LeftPaneList : RightPaneList).Focus();
            e.Handled = true;
        }

        /// <summary>A click on the path bar's empty space (not on a folder) switches to typing a path.</summary>
        private void CrumbBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            for (var element = e.OriginalSource as DependencyObject; element != null && !ReferenceEquals(element, sender); element = VisualTreeHelper.GetParent(element))
            {
                if (element is ButtonBase)
                {
                    return; // a folder or its arrow
                }
            }

            var box = sender is FrameworkElement { Tag: "Right" } ? RightPathBox : LeftPathBox;
            box.Focus();
            box.SelectAll();
            e.Handled = true;
        }

        /// <summary>The arrow after a path-bar folder lists its subfolders; picking one opens it.</summary>
        private void CrumbChevron_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PathCrumb crumb } button || ViewModel is not { } vm)
            {
                return;
            }

            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            var names = vm.ListSubfolders(crumb.Path);
            if (names.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "(no folders)", IsEnabled = false });
            }

            foreach (var name in names)
            {
                var target = new PathCrumb(name, Path.Combine(crumb.Path, name), crumb.IsLeft);
                var item = new MenuItem { Header = name.Replace("_", "__", StringComparison.Ordinal) };
                item.Click += (_, _) => vm.NavigateCrumbCommand.Execute(target);
                menu.Items.Add(item);
            }

            menu.IsOpen = true;
        }

        private void Rename_Click(object sender, RoutedEventArgs e) => PromptRename();

        private void PromptRename()
        {
            var vm = ViewModel;
            if (vm == null)
            {
                return;
            }

            vm.StartRenameCommand.Execute(null);
            var item = vm.RenamingItem;
            if (item == null)
            {
                return;
            }

            var newName = ShowRenameDialog(item.Name, item.IsDirectory);
            if (newName == null)
            {
                vm.RenamingItem = null;
                return;
            }

            vm.CompleteRenameCommand.Execute(newName);
        }

        /// <summary>Shows a modal rename prompt. Returns the new name, or null if cancelled.</summary>
        private string? ShowRenameDialog(string currentName, bool isDirectory)
        {
            var textBox = new TextBox
            {
                Text = currentName,
                MinWidth = 320,
                Margin = new Thickness(0, 6, 0, 10),
            };
            var error = new TextBlock
            {
                Foreground = System.Windows.Media.Brushes.IndianRed,
                Visibility = Visibility.Collapsed,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var ok = new Button { Content = "Rename", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = isDirectory ? "New folder name:" : "New file name:" });
            panel.Children.Add(textBox);
            panel.Children.Add(error);
            panel.Children.Add(buttons);

            var dialog = new Window
            {
                Title = "Rename",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                Owner = Window.GetWindow(this),
            };

            ok.Click += (_, _) =>
            {
                var name = textBox.Text.Trim();
                string? problem = null;
                if (name.Length == 0)
                {
                    problem = "Name cannot be empty.";
                }
                else if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    problem = "Name contains characters that are not allowed: \\ / : * ? \" < > |";
                }
                else if (name is "." or "..")
                {
                    problem = "That name is reserved.";
                }

                if (problem != null)
                {
                    error.Text = problem;
                    error.Visibility = Visibility.Visible;
                    return;
                }

                dialog.DialogResult = true;
            };

            dialog.Loaded += (_, _) =>
            {
                textBox.Focus();
                // Select the base name so typing replaces it but keeps the extension.
                var dot = isDirectory ? -1 : currentName.LastIndexOf('.');
                textBox.Select(0, dot > 0 ? dot : currentName.Length);
            };

            return dialog.ShowDialog() == true ? textBox.Text.Trim() : null;
        }
    }
}
