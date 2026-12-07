using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Plan C13: one behaviour for every list of files. Set <c>FileList.IsEnabled="True"</c> on a ListView or ListBox
    /// whose rows are <see cref="IListedFile"/> and it gets: several rows selectable (Ctrl, Shift, Ctrl+A), the same
    /// right-click menu (Open, Show in Folder, Open Folder in File Browser, Copy Path, Copy Name), Enter and
    /// double-click to open, Ctrl+C to copy the paths, and column headers that sort (click again to reverse, a third
    /// time to go back to the list's own order). Names sort as Windows Explorer does ("file 2" before "file 10").
    /// </summary>
    public static class FileList
    {
        /// <summary>Most files opened by one Open; more is almost always a mistake.</summary>
        internal const int MaxOpenAtOnce = 20;

        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(FileList), new PropertyMetadata(false, OnIsEnabledChanged));

        /// <summary>On a GridViewColumn: the row property its header sorts by (default: its DisplayMemberBinding path).</summary>
        public static readonly DependencyProperty SortByProperty = DependencyProperty.RegisterAttached(
            "SortBy", typeof(string), typeof(FileList), new PropertyMetadata(null));

        private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
            "State", typeof(SortState), typeof(FileList), new PropertyMetadata(null));

        public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);

        public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

        public static string? GetSortBy(DependencyObject d) => (string?)d.GetValue(SortByProperty);

        public static void SetSortBy(DependencyObject d, string? value) => d.SetValue(SortByProperty, value);

        /// <summary>Goes back to the list's own order (for example when the page's Sort choice changes).</summary>
        public static void ClearSort(ListBox list)
        {
            if (list.GetValue(StateProperty) is SortState state)
            {
                Apply(list, state, null, ListSortDirection.Ascending);
            }
        }

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ListBox list || e.NewValue is not true || list.GetValue(StateProperty) != null)
            {
                return;
            }

            list.SetValue(StateProperty, new SortState());
            list.SelectionMode = System.Windows.Controls.SelectionMode.Extended;
            list.ContextMenu = BuildMenu(list, list.ContextMenu);
            list.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, OnCopy, OnCanCopy));
            list.PreviewKeyDown += OnKeyDown;
            list.MouseDoubleClick += OnDoubleClick;
            list.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnHeaderClick));
        }

        private static void OnCopy(object sender, ExecutedRoutedEventArgs e)
        {
            if (sender is ListBox list)
            {
                CopyPaths(list);
                e.Handled = true;
            }
        }

        private static void OnCanCopy(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = sender is ListBox list && Selected(list).Count > 0;
            e.Handled = true;
        }

        // ---- the rows the user picked ----

        internal static List<IListedFile> Selected(ListBox list)
        {
            var rows = list.SelectedItems.OfType<IListedFile>().ToList();
            if (rows.Count == 0 && list.SelectedItem is IListedFile one)
            {
                rows.Add(one);
            }

            // In the order the list shows them, not the order they were clicked.
            if (rows.Count > 1)
            {
                var order = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
                var i = 0;
                foreach (var item in list.Items)
                {
                    order[item] = i++;
                }

                rows.Sort((a, b) => order.GetValueOrDefault(a, int.MaxValue).CompareTo(order.GetValueOrDefault(b, int.MaxValue)));
            }

            return rows;
        }

        private static void Say(ListBox list, string text)
        {
            if (list.DataContext is IFileListHost host)
            {
                host.SayStatus(text);
            }
        }

        // ---- keyboard and mouse ----

        private static void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is ListBox list && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
                && e.OriginalSource is not TextBox && Selected(list).Count > 0)
            {
                Open(list);
                e.Handled = true;
            }
        }

        private static void OnDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListBox list && e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject d
                && ItemsControl.ContainerFromElement(list, d) is ListBoxItem item && item.DataContext is IListedFile row
                && d is not ButtonBase && FindParent<ButtonBase>(d) == null)
            {
                Open(list, new List<IListedFile> { row });
                e.Handled = true;
            }
        }

        // ---- the right-click menu ----

        private static ContextMenu BuildMenu(ListBox list, ContextMenu? own)
        {
            var menu = new ContextMenu();
            var open = Item(T("FM_List_Open", "Open"), "Enter", () => Open(list));
            var show = Item(T("FM_List_ShowInFolder", "Show in Folder"), null, () => ShowInFolder(list));
            var browse = Item(T("FM_List_OpenFolderInBrowser", "Open Folder in File Browser"), null, () => OpenFolderInBrowser(list));
            var copyPath = Item(T("FM_List_CopyPath", "Copy Path"), "Ctrl+C", () => CopyPaths(list));
            var copyName = Item(T("FM_List_CopyName", "Copy Name"), null, () => CopyNames(list));
            menu.Items.Add(open);
            menu.Items.Add(show);
            menu.Items.Add(browse);
            menu.Items.Add(new Separator());
            menu.Items.Add(copyPath);
            menu.Items.Add(copyName);

            // A page's own items (for example Recover) follow the shared ones.
            if (own != null && own.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
                foreach (var extra in own.Items.Cast<object>().ToList())
                {
                    own.Items.Remove(extra);
                    menu.Items.Add(extra);
                }
            }

            menu.Opened += (_, _) =>
            {
                var rows = Selected(list);
                var n = rows.Count;
                open.Header = n > 1 ? string.Format(T("FM_List_OpenItems", "Open {0:N0} Items"), n) : T("FM_List_Open", "Open");
                open.IsEnabled = rows.Any(r => Exists(r.OpenablePath));
                show.IsEnabled = rows.Any(r => FolderToShow(r) != null);
                browse.Visibility = list.DataContext is IFileListHost { OpenInBrowser: not null } ? Visibility.Visible : Visibility.Collapsed;
                browse.IsEnabled = rows.Select(FolderToShow).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 && FolderToShow(rows[0]) != null;
                copyPath.Header = n > 1 ? string.Format(T("FM_List_CopyPaths", "Copy {0:N0} Paths"), n) : T("FM_List_CopyPath", "Copy Path");
                copyName.Header = n > 1 ? string.Format(T("FM_List_CopyNames", "Copy {0:N0} Names"), n) : T("FM_List_CopyName", "Copy Name");
                copyPath.IsEnabled = copyName.IsEnabled = n > 0;
                foreach (var item in menu.Items.OfType<MenuItem>())
                {
                    System.Windows.Automation.AutomationProperties.SetName(item, item.Header as string ?? string.Empty);
                }
            };
            return menu;
        }

        /// <summary>Plan C9: menu text from the language file; the English text when no language is loaded (tests).</summary>
        private static string T(string key, string english)
        {
            var text = Winhance.WPF.Features.Common.Services.LocalizationManager.Instance[key];
            return string.IsNullOrEmpty(text) || text.StartsWith('[') ? english : text;
        }

        private static MenuItem Item(string header, string? gesture, Action action)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty };
            item.Click += (_, _) => action();
            return item;
        }

        // ---- what the commands do ----

        internal static bool Exists(string? path) => !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));

        /// <summary>The folder Show in Folder opens for a row: the file's own folder, or for a deleted file the folder it was in.</summary>
        internal static string? FolderToShow(IListedFile row)
        {
            if (Exists(row.OpenablePath))
            {
                return Path.GetDirectoryName(row.OpenablePath!.TrimEnd('\\')) ?? row.OpenablePath;
            }

            var folder = string.IsNullOrEmpty(row.ListedPath) ? null : Path.GetDirectoryName(row.ListedPath.TrimEnd('\\'));
            return folder != null && Directory.Exists(folder) ? folder : null;
        }

        private static void Open(ListBox list, List<IListedFile>? rows = null)
        {
            rows ??= Selected(list);
            var openable = rows.Select(r => r.OpenablePath).Where(Exists).ToList();
            if (openable.Count == 0)
            {
                Say(list, rows.Count == 1 ? $"{rows[0].ListedPath} is not on the disk any more." : "None of these is on the disk any more.");
                return;
            }

            if (openable.Count > MaxOpenAtOnce)
            {
                Say(list, $"Select {MaxOpenAtOnce} or fewer to open them at once ({openable.Count:N0} selected).");
                return;
            }

            var failed = 0;
            foreach (var path in openable)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
                {
                    failed++;
                    Say(list, $"Could not open {Path.GetFileName(path)}: {ex.Message}");
                }
            }

            var skipped = rows.Count - openable.Count;
            if (failed == 0 && (openable.Count > 1 || skipped > 0))
            {
                Say(list, $"Opened {openable.Count:N0}" + (skipped > 0 ? $"; {skipped:N0} not on the disk any more." : "."));
            }
        }

        private static void ShowInFolder(ListBox list)
        {
            // One Explorer window per folder, at most five.
            var byFolder = Selected(list).Select(r => (Row: r, Folder: FolderToShow(r))).Where(x => x.Folder != null)
                .GroupBy(x => x.Folder!, StringComparer.OrdinalIgnoreCase).Take(5).ToList();
            if (byFolder.Count == 0)
            {
                Say(list, "That folder is not on the disk any more.");
                return;
            }

            foreach (var group in byFolder)
            {
                var first = group.First().Row.OpenablePath;
                try
                {
                    var args = Exists(first) ? $"/select,\"{first}\"" : $"\"{group.Key}\"";
                    Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Say(list, $"Could not open the folder: {ex.Message}");
                }
            }
        }

        private static void OpenFolderInBrowser(ListBox list)
        {
            var rows = Selected(list);
            if (rows.Count > 0 && FolderToShow(rows[0]) is { } folder && list.DataContext is IFileListHost { OpenInBrowser: { } open })
            {
                open(folder);
            }
        }

        internal static string PathsText(IEnumerable<IListedFile> rows) => string.Join(Environment.NewLine, rows.Select(r => r.ListedPath));

        internal static string NamesText(IEnumerable<IListedFile> rows) =>
            string.Join(Environment.NewLine, rows.Select(r => Path.GetFileName(r.ListedPath.TrimEnd('\\')) is { Length: > 0 } n ? n : r.ListedPath));

        private static void CopyPaths(ListBox list) => Copy(list, PathsText, "path");

        private static void CopyNames(ListBox list) => Copy(list, NamesText, "name");

        private static void Copy(ListBox list, Func<IEnumerable<IListedFile>, string> text, string what)
        {
            var rows = Selected(list);
            if (rows.Count == 0)
            {
                return;
            }

            try
            {
                Clipboard.SetText(text(rows));
                Say(list, rows.Count == 1 ? $"Copied: {(what == "path" ? rows[0].ListedPath : NamesText(rows))}" : $"Copied {rows.Count:N0} {what}s.");
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                Say(list, $"Could not copy: {ex.Message}");
            }
        }

        // ---- sorting by column ----

        private sealed class SortState
        {
            public GridViewColumn? Column { get; set; }

            public object? Header { get; set; }

            public ListSortDirection Direction { get; set; }

            public List<SortDescription> OwnSort { get; set; } = new();
        }

        private static void OnHeaderClick(object sender, RoutedEventArgs e)
        {
            if (sender is not ListBox list || e.OriginalSource is not GridViewColumnHeader { Column: { } column }
                || list.GetValue(StateProperty) is not SortState state || SortKey(column) is not { } key)
            {
                return;
            }

            e.Handled = true;
            if (state.Column != column)
            {
                // Sizes and dates start with the largest or newest; text from A.
                Apply(list, state, column, StartsDescending(list, key) ? ListSortDirection.Descending : ListSortDirection.Ascending);
            }
            else if (state.Direction == (StartsDescending(list, key) ? ListSortDirection.Descending : ListSortDirection.Ascending))
            {
                Apply(list, state, column, state.Direction == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending);
            }
            else
            {
                Apply(list, state, null, ListSortDirection.Ascending);
            }
        }

        internal static string? SortKey(GridViewColumn column) =>
            GetSortBy(column) ?? (column.DisplayMemberBinding as Binding)?.Path?.Path;

        private static bool StartsDescending(ListBox list, string key)
        {
            var first = list.Items.Cast<object>().FirstOrDefault(i => i is not CollectionViewGroup);
            var value = first == null ? null : Getter(first.GetType(), key)(first);
            return value is DateTime or DateTimeOffset or TimeSpan or long or int or double or float or decimal or ulong or uint;
        }

        private static void Apply(ListBox list, SortState state, GridViewColumn? column, ListSortDirection direction)
        {
            if (state.Column != null)
            {
                state.Column.Header = state.Header;
            }

            state.Column = column;
            state.Direction = direction;
            state.Header = column?.Header;
            if (column != null)
            {
                column.Header = $"{column.Header} {(direction == ListSortDirection.Ascending ? "▲" : "▼")}";
            }

            if ((list.ItemsSource as ListCollectionView ?? CollectionViewSource.GetDefaultView(list.ItemsSource) as ListCollectionView) is not { } view)
            {
                return;
            }

            // A custom order replaces the view's own sort; keep that to put back.
            if (view.CustomSort is not RowComparer)
            {
                state.OwnSort = view.SortDescriptions.ToList();
            }

            if (column != null)
            {
                view.CustomSort = new RowComparer(view, SortKey(column)!, direction);
                return;
            }

            using (view.DeferRefresh())
            {
                view.CustomSort = null;
                foreach (var own in state.OwnSort)
                {
                    view.SortDescriptions.Add(own);
                }
            }
        }

        /// <summary>
        /// Compares rows by one property. Grouped lists keep their groups in the order they had before sorting
        /// (Today before Yesterday, set 1 before set 2), and sort inside each group.
        /// </summary>
        internal sealed class RowComparer : IComparer
        {
            private readonly string _key;
            private readonly int _sign;
            private readonly Func<object, string?>? _group;
            private readonly Dictionary<string, int> _groupRank = new(StringComparer.Ordinal);
            private Func<object, object?>? _get;

            public RowComparer(ListCollectionView? view, string key, ListSortDirection direction)
            {
                _key = key;
                _sign = direction == ListSortDirection.Descending ? -1 : 1;
                if (view?.GroupDescriptions.FirstOrDefault() is PropertyGroupDescription { PropertyName: { } groupBy })
                {
                    _group = o => Getter(o.GetType(), groupBy)(o)?.ToString();
                    var rank = 0;
                    foreach (var group in view.Groups?.OfType<CollectionViewGroup>() ?? Enumerable.Empty<CollectionViewGroup>())
                    {
                        _groupRank.TryAdd(group.Name?.ToString() ?? string.Empty, rank++);
                    }
                }
            }

            public int Compare(object? x, object? y)
            {
                if (x == null || y == null)
                {
                    return x == null ? (y == null ? 0 : 1) : -1;
                }

                if (_group != null)
                {
                    // A group that appeared after sorting (a new day) goes first.
                    var gx = _groupRank.GetValueOrDefault(_group(x) ?? string.Empty, -1);
                    var gy = _groupRank.GetValueOrDefault(_group(y) ?? string.Empty, -1);
                    if (gx != gy)
                    {
                        return gx.CompareTo(gy);
                    }
                }

                _get ??= Getter(x.GetType(), _key);
                return _sign * CompareValues(_get(x), _get(y));
            }
        }

        /// <summary>Empty values last; text as Windows Explorer orders names; everything else by its own order.</summary>
        internal static int CompareValues(object? a, object? b)
        {
            if (a is null || (a is string sa0 && sa0.Length == 0))
            {
                return b is null || (b is string sb0 && sb0.Length == 0) ? 0 : 1;
            }

            if (b is null || (b is string sb1 && sb1.Length == 0))
            {
                return -1;
            }

            if (a is string sa && b is string sb)
            {
                return StrCmpLogicalW(sa, sb);
            }

            return a is IComparable c && a.GetType() == b.GetType() ? c.CompareTo(b) : StrCmpLogicalW(a.ToString() ?? string.Empty, b.ToString() ?? string.Empty);
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StrCmpLogicalW(string a, string b);

        private static readonly Dictionary<(Type, string), Func<object, object?>> Getters = new();

        /// <summary>Reads a property path such as <c>Entry.Size</c> from a row.</summary>
        internal static Func<object, object?> Getter(Type type, string path)
        {
            lock (Getters)
            {
                if (Getters.TryGetValue((type, path), out var cached))
                {
                    return cached;
                }
            }

            // Resolve each step once for the row type; later steps may differ by value type, so they are looked up lazily.
            var parts = path.Split('.');
            var first = type.GetProperty(parts[0], BindingFlags.Public | BindingFlags.Instance);
            Func<object, object?> get = o =>
            {
                object? value = first?.GetValue(o);
                for (var i = 1; i < parts.Length && value != null; i++)
                {
                    value = value.GetType().GetProperty(parts[i], BindingFlags.Public | BindingFlags.Instance)?.GetValue(value);
                }

                return value;
            };
            lock (Getters)
            {
                Getters[(type, path)] = get;
            }

            return get;
        }

        private static T? FindParent<T>(DependencyObject d)
            where T : DependencyObject
        {
            for (var p = System.Windows.Media.VisualTreeHelper.GetParent(d); p != null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
            {
                if (p is T t)
                {
                    return t;
                }

                if (p is ListBoxItem)
                {
                    return null;
                }
            }

            return null;
        }
    }
}
