using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
