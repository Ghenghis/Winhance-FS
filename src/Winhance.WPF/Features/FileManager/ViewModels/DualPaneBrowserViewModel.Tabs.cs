using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>A tab of one pane: its folder and its own Back / Forward history.</summary>
    public sealed partial class PaneTab : ObservableObject
    {
        [ObservableProperty]
        private string _path;

        public PaneTab(bool isLeft, string path, Stack<string>? back = null, Stack<string>? forward = null)
        {
            IsLeft = isLeft;
            _path = path;
            Back = back ?? new Stack<string>();
            Forward = forward ?? new Stack<string>();
        }

        /// <summary>Gets a value indicating whether the tab belongs to the left pane.</summary>
        public bool IsLeft { get; }

        /// <summary>Gets the folder's name ("C:\" for a drive).</summary>
        public string Title
        {
            get
            {
                var trimmed = Path.TrimEnd('\\');
                var name = System.IO.Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? Path : name;
            }
        }

        /// <summary>Gets the tab's Back history.</summary>
        public Stack<string> Back { get; }

        /// <summary>Gets the tab's Forward history.</summary>
        public Stack<string> Forward { get; }

        partial void OnPathChanged(string value) => OnPropertyChanged(nameof(Title));
    }

    /// <summary>One part of the clickable path bar.</summary>
    /// <remarks>
    /// A class, not a record: WPF keys the accessibility peers of list items by item equality, so equal records in a
    /// rebuilt path bar would keep peers that point at discarded buttons (invisible to screen readers and UI tests).
    /// </remarks>
    public sealed class PathCrumb(string name, string path, bool isLeft)
    {
        public string Name { get; } = name;

        public string Path { get; } = path;

        public bool IsLeft { get; } = isLeft;

        public override string ToString() => Name;
    }

    /// <summary>
    /// 1.8.0: tabs in each pane (Ctrl+T, Ctrl+W, Ctrl+Tab, Ctrl+Shift+T), restored at start-up, and the clickable
    /// path bar.
    /// </summary>
    public partial class DualPaneBrowserViewModel
    {
        private const int MaxClosedTabs = 20;
        private const int MaxSubfolders = 300;
        private readonly Stack<(bool IsLeft, string Path)> _closedTabs = new();
        private IBrowserSessionStore? _sessionStore;
        private bool _sessionReady;
        private bool _switchingTab;
        private CancellationTokenSource? _saveSession;

        /// <summary>Gets the left pane's tabs.</summary>
        public ObservableCollection<PaneTab> LeftTabs { get; } = new();

        /// <summary>Gets the right pane's tabs.</summary>
        public ObservableCollection<PaneTab> RightTabs { get; } = new();

        /// <summary>Gets the left path bar.</summary>
        public ObservableCollection<PathCrumb> LeftCrumbs { get; } = new();

        /// <summary>Gets the right path bar.</summary>
        public ObservableCollection<PathCrumb> RightCrumbs { get; } = new();

        [ObservableProperty]
        private PaneTab? _selectedLeftTab;

        [ObservableProperty]
        private PaneTab? _selectedRightTab;

        /// <summary>Uses a session store (tests pass one directly; the app gets it from the service provider).</summary>
        public void UseSessionStore(IBrowserSessionStore? store) => _sessionStore = store;

        /// <summary>Splits a path into its folders for the path bar: drive (or share), then each folder.</summary>
        public static IReadOnlyList<PathCrumb> BuildCrumbs(string path, bool isLeft)
        {
            var crumbs = new List<PathCrumb>();
            string full;
            try
            {
                full = System.IO.Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return crumbs;
            }

            var root = System.IO.Path.GetPathRoot(full) ?? string.Empty;
            if (root.Length == 0)
            {
                return crumbs;
            }

            crumbs.Add(new PathCrumb(root.TrimEnd('\\'), root, isLeft));
            var current = root;
            foreach (var part in full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = System.IO.Path.Combine(current, part);
                crumbs.Add(new PathCrumb(part, current, isLeft));
            }

            return crumbs;
        }

        /// <summary>Lists the subfolders of a path-bar folder for its "›" menu (names only, sorted).</summary>
        public IReadOnlyList<string> ListSubfolders(string path)
        {
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = ShowHiddenFiles ? 0 : FileAttributes.Hidden | FileAttributes.System };
                return new DirectoryInfo(path).EnumerateDirectories("*", options)
                    .Select(d => d.Name)
                    .OrderBy(n => n, NaturalStringComparer.Instance)
                    .Take(MaxSubfolders)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>Opens a folder of the path bar (or of its "›" menu) in that pane.</summary>
        [RelayCommand]
        private async Task NavigateCrumbAsync(PathCrumb? crumb)
        {
            if (crumb == null)
            {
                return;
            }

            IsLeftPaneActive = crumb.IsLeft;
            if (crumb.IsLeft)
            {
                await NavigateLeftAsync(crumb.Path);
            }
            else
            {
                await NavigateRightAsync(crumb.Path);
            }
        }

        /// <summary>Ctrl+T or a pane's + button ("Left" / "Right"): a new tab showing the same folder.</summary>
        [RelayCommand]
        private void NewTab(string? pane)
        {
            var isLeft = pane switch
            {
                "Left" => true,
                "Right" => false,
                _ => IsLeftPaneActive,
            };
            OpenTab(isLeft, isLeft ? LeftPanePath : RightPanePath);
        }

        /// <summary>Opens a folder of the active pane in a new tab of that pane.</summary>
        [RelayCommand]
        private void OpenInNewTab(FileItemViewModel? item)
        {
            item ??= IsLeftPaneActive ? SelectedLeftItem : SelectedRightItem;
            if (item is { IsDirectory: true })
            {
                OpenTab(IsLeftPaneActive, item.FullPath);
            }
            else
            {
                StatusMessage = "Select a folder to open it in a new tab";
            }
        }

        /// <summary>Ctrl+W, the tab's × button or a middle click: closes a tab (the last tab of a pane stays).</summary>
        [RelayCommand]
        private void CloseTab(PaneTab? tab)
        {
            tab ??= IsLeftPaneActive ? SelectedLeftTab : SelectedRightTab;
            if (tab == null)
            {
                return;
            }

            var tabs = tab.IsLeft ? LeftTabs : RightTabs;
            if (tabs.Count <= 1)
            {
                StatusMessage = "The last tab of a pane stays open";
                return;
            }

            var index = tabs.IndexOf(tab);
            var wasSelected = ReferenceEquals(tab, tab.IsLeft ? SelectedLeftTab : SelectedRightTab);
            _closedTabs.Push((tab.IsLeft, tab.Path));
            while (_closedTabs.Count > MaxClosedTabs)
            {
                var keep = _closedTabs.Reverse().Skip(1).ToList();
                _closedTabs.Clear();
                foreach (var t in keep)
                {
                    _closedTabs.Push(t);
                }
            }

            tabs.RemoveAt(index);
            if (wasSelected)
            {
                SelectTab(tabs[Math.Min(index, tabs.Count - 1)]);
            }

            SaveSessionSoon();
        }

        /// <summary>Ctrl+Shift+T: reopens the most recently closed tab.</summary>
        [RelayCommand]
        private void ReopenClosedTab()
        {
            if (_closedTabs.Count == 0)
            {
                StatusMessage = "No closed tabs to reopen";
                return;
            }

            var (isLeft, path) = _closedTabs.Pop();
            OpenTab(isLeft, path);
        }

        /// <summary>Ctrl+Tab: the next tab of the active pane.</summary>
        [RelayCommand]
        private void NextTab() => CycleTab(+1);

        /// <summary>Ctrl+Shift+Tab: the previous tab of the active pane.</summary>
        [RelayCommand]
        private void PreviousTab() => CycleTab(-1);

        partial void OnSelectedLeftTabChanged(PaneTab? value) => OnTabSelected(value);

        partial void OnSelectedRightTabChanged(PaneTab? value) => OnTabSelected(value);

        private void CycleTab(int step)
        {
            var tabs = IsLeftPaneActive ? LeftTabs : RightTabs;
            var current = IsLeftPaneActive ? SelectedLeftTab : SelectedRightTab;
            if (tabs.Count <= 1 || current == null)
            {
                return;
            }

            SelectTab(tabs[(tabs.IndexOf(current) + step + tabs.Count) % tabs.Count]);
        }

        private void OpenTab(bool isLeft, string path)
        {
            EnsureTabs();
            var tabs = isLeft ? LeftTabs : RightTabs;
            var current = isLeft ? SelectedLeftTab : SelectedRightTab;
            var tab = new PaneTab(isLeft, path);
            tabs.Insert(current == null ? tabs.Count : tabs.IndexOf(current) + 1, tab);
            SelectTab(tab);
            SaveSessionSoon();
        }

        private void SelectTab(PaneTab tab)
        {
            if (tab.IsLeft)
            {
                SelectedLeftTab = tab;
            }
            else
            {
                SelectedRightTab = tab;
            }
        }

        /// <summary>Switching tabs swaps the pane's folder and history for the tab's.</summary>
        private void OnTabSelected(PaneTab? tab)
        {
            if (tab == null || _switchingTab)
            {
                return;
            }

            _switchingTab = true;
            try
            {
                IsLeftPaneActive = tab.IsLeft;
                if (tab.IsLeft)
                {
                    LeftPathHistory = tab.Back;
                    LeftForwardHistory = tab.Forward;
                    LeftPanePath = tab.Path;
                    _ = LoadLeftPaneAsync();
                }
                else
                {
                    RightPathHistory = tab.Back;
                    RightForwardHistory = tab.Forward;
                    RightPanePath = tab.Path;
                    _ = LoadRightPaneAsync();
                }
            }
            finally
            {
                _switchingTab = false;
            }

            SaveSessionSoon();
        }

        /// <summary>Every pane starts with one tab sharing the pane's current folder and history.</summary>
        private void EnsureTabs()
        {
            _switchingTab = true;
            try
            {
                if (LeftTabs.Count == 0)
                {
                    var tab = new PaneTab(true, LeftPanePath, LeftPathHistory, LeftForwardHistory);
                    LeftTabs.Add(tab);
                    SelectedLeftTab = tab;
                }

                if (RightTabs.Count == 0)
                {
                    var tab = new PaneTab(false, RightPanePath, RightPathHistory, RightForwardHistory);
                    RightTabs.Add(tab);
                    SelectedRightTab = tab;
                }
            }
            finally
            {
                _switchingTab = false;
            }
        }

        /// <summary>After a folder is listed: the tab and the path bar follow, and the session is saved.</summary>
        private void OnPaneShown(bool isLeft)
        {
            EnsureTabs();
            var path = isLeft ? LeftPanePath : RightPanePath;
            var tab = isLeft ? SelectedLeftTab : SelectedRightTab;
            if (tab != null)
            {
                tab.Path = path;
            }

            var crumbs = isLeft ? LeftCrumbs : RightCrumbs;
            crumbs.Clear();
            foreach (var crumb in BuildCrumbs(path, isLeft))
            {
                crumbs.Add(crumb);
            }

            SaveSessionSoon();
        }

        /// <summary>Restores the tabs saved last time (folders that no longer exist are dropped).</summary>
        private async Task RestoreSessionAsync()
        {
            _sessionStore ??= _serviceProvider?.GetService<IBrowserSessionStore>();
            EnsureTabs();
            if (_sessionStore == null)
            {
                return;
            }

            BrowserSession? session;
            try
            {
                session = await _sessionStore.LoadAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                session = null;
            }

            if (session != null)
            {
                _switchingTab = true;
                try
                {
                    RestorePane(true, session.Left);
                    RestorePane(false, session.Right);
                    IsLeftPaneActive = session.LeftActive;
                }
                finally
                {
                    _switchingTab = false;
                }
            }

            _sessionReady = true;
        }

        private void RestorePane(bool isLeft, PaneSession pane)
        {
            var existing = pane.Tabs.Select((p, i) => (Path: p, Index: i)).Where(t => Directory.Exists(t.Path)).ToList();
            if (existing.Count == 0)
            {
                return;
            }

            var tabs = isLeft ? LeftTabs : RightTabs;
            tabs.Clear();
            foreach (var (path, _) in existing)
            {
                tabs.Add(new PaneTab(isLeft, path));
            }

            var selectedIndex = existing.FindIndex(t => t.Index == pane.Selected);
            var selected = tabs[selectedIndex < 0 ? 0 : selectedIndex];
            if (isLeft)
            {
                SelectedLeftTab = selected;
                LeftPathHistory = selected.Back;
                LeftForwardHistory = selected.Forward;
                LeftPanePath = selected.Path;
            }
            else
            {
                SelectedRightTab = selected;
                RightPathHistory = selected.Back;
                RightForwardHistory = selected.Forward;
                RightPanePath = selected.Path;
            }
        }

        /// <summary>Saves the tabs half a second after the last change (navigation, open, close, switch).</summary>
        private void SaveSessionSoon()
        {
            if (!_sessionReady || _sessionStore == null)
            {
                return;
            }

            _saveSession?.Cancel();
            var cts = _saveSession = new CancellationTokenSource();
            var session = new BrowserSession(
                new PaneSession(LeftTabs.Select(t => t.Path).ToList(), SelectedLeftTab == null ? 0 : LeftTabs.IndexOf(SelectedLeftTab)),
                new PaneSession(RightTabs.Select(t => t.Path).ToList(), SelectedRightTab == null ? 0 : RightTabs.IndexOf(SelectedRightTab)),
                IsLeftPaneActive);
            var store = _sessionStore;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, cts.Token);
                    await store.SaveAsync(session, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // superseded by a newer save
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // the next change tries again
                }
            });
        }
    }
}
