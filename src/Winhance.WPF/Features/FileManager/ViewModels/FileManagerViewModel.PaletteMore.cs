using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// 2.0 (plan C8): the command palette also holds recent folders, every tab's main action, the other Winhance pages
    /// (Memory Cleaner, Settings, ...), "Search inside files for ...", and quick answers for a typed folder (its size).
    /// </summary>
    public partial class FileManagerViewModel
    {
        /// <summary>How many recently opened folders the palette lists.</summary>
        internal const int MaxRecentFolders = 12;

        private readonly List<string> _recentFolders = new();

        /// <summary>Gets folders opened in the File Browser, most recent first.</summary>
        public IReadOnlyList<string> RecentFolders => _recentFolders;

        /// <summary>Opens another Winhance page by its view name (replaced in tests).</summary>
        internal Action<string>? OpenPage { get; set; }

        /// <summary>Remembers a folder opened in the File Browser.</summary>
        internal void NoteRecentFolder(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            var path = folder.Trim();
            _recentFolders.RemoveAll(f => string.Equals(f.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            _recentFolders.Insert(0, path);
            if (_recentFolders.Count > MaxRecentFolders)
            {
                _recentFolders.RemoveRange(MaxRecentFolders, _recentFolders.Count - MaxRecentFolders);
            }
        }

        /// <summary>The main action of every tab, the other Winhance pages and recent folders.</summary>
        private void AddMoreCommands(List<PaletteCommand> list)
        {
            void Run(string title, object? view, ICommand? command, string keywords, Action? before = null)
            {
                if (view == null || command == null)
                {
                    return;
                }

                list.Add(new PaletteCommand("Run", title, () =>
                {
                    ShowTab(view);
                    before?.Invoke();
                    if (command.CanExecute(null))
                    {
                        command.Execute(null);
                    }
                }, keywords: keywords));
            }

            Run("Find Duplicate Files", DuplicateFinderViewModel, DuplicateFinderViewModel?.ScanCommand, "duplicates same copies scan wasted space");
            Run("Check Environment Variables and PATH", EnvironmentDoctorViewModel, EnvironmentDoctorViewModel?.ScanCommand, "environment doctor path variables scan problems");
            Run("Build the Search Index", FastSearchViewModel, FastSearchViewModel?.BuildIndexCommand, "index build rebuild drives everything");
            Run("Organize a Folder (Analyze)", OrganizerViewModel, OrganizerViewModel?.AnalyzeCommand, "organize sort tidy analyze preview");
            Run("Save Activity as CSV", ActivityViewModel, ActivityViewModel?.SaveCsvCommand, "export csv changes report");
            if (SpaceRecoveryViewModel is { } space)
            {
                void Mode(string title, string mode, string keywords) =>
                    list.Add(new PaletteCommand("Space Recovery", title, () =>
                    {
                        ShowTab(space);
                        space.Mode = mode;
                    }, keywords: keywords));

                Mode("Drive Atlas: What Kinds of File Use the Space", "Atlas", "atlas kinds types colours colors drive bar");
                Mode("Space Map", "Map", "treemap biggest folders boxes");
                Mode("Cleanup Suggestions", "Cleanup", "clean temp old downloads free space");
                Mode("Weekly Report: What Winhance Found and Did", "Report", "weekly report week summary space returned leaks found autopilot");
                Run("Analyze a Drive", space, space.AnalyzeCommand, "analyze drive large folders recovery", () => space.Mode = "Analyze");
            }

            if (BrowserViewModel is { } b)
            {
                list.Add(new PaletteCommand("Activity", "What Changed in This Folder", () => b.ShowChangesHereCommand.Execute(null), keywords: "recent changes folder history here"));
            }

            void Page(string title, string view, string keywords) =>
                list.Add(new PaletteCommand("Winhance", title, () => GoToPage(view), keywords: keywords));

            Page("Memory Cleaner", "MemoryCleaner", "ram memory free clean standby leak advanced tools");
            Page("Automatic Features", "Automatic", "automatic background pause switch self maintenance health drive smart watch");
            Page("Winhance Settings", "WinhanceSettings", "settings options preferences theme dark light");
            Page("Optimize Windows", "Optimize", "optimize performance privacy tweaks");
            Page("Customize Windows", "Customize", "customize appearance taskbar start explorer");
            Page("Software and Apps", "SoftwareApps", "apps install remove bloat software");
            Page("Windows Image Tool (WIM)", "WimUtil", "wim iso image advanced tools");

            foreach (var folder in _recentFolders)
            {
                var name = Path.GetFileName(folder.TrimEnd('\\'));
                list.Add(new PaletteCommand("Recent", string.IsNullOrEmpty(name) ? folder : name, () => OpenInBrowser(folder), keywords: "recent last visited folder", detail: folder));
            }
        }

        private void GoToPage(string view)
        {
            if (OpenPage != null)
            {
                OpenPage(view);
                return;
            }

            var nav = _serviceProvider?.GetService<Winhance.Core.Features.Common.Interfaces.INavigationService>();
            if (nav == null || !nav.NavigateTo(view))
            {
                StatusMessage = "That page could not be opened.";
            }
        }

        /// <summary>
        /// More commands for typed text: "Search inside files for ..." for words, and for a typed folder its size and
        /// its recent changes. Cheap to build (nothing is read until a command is chosen).
        /// </summary>
        public IEnumerable<PaletteCommand> MorePaletteCommandsForText(string text)
        {
            var typed = text.Trim();
            var path = Environment.ExpandEnvironmentVariables(typed.Trim('"'));
            if (LooksLikePath(path))
            {
                if (IsNetworkPath(path))
                {
                    yield break;
                }

                bool isFolder;
                try
                {
                    isFolder = Directory.Exists(path);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    isFolder = false;
                }

                if (isFolder)
                {
                    var full = Path.GetFullPath(path);
                    yield return new PaletteCommand("Answer", $"Size of {full}", () => _ = ReportFolderSizeAsync(full), detail: "Shown in the status line");
                    if (ActivityViewModel != null)
                    {
                        yield return new PaletteCommand("Activity", $"What changed in {full}", () =>
                        {
                            ShowTab(ActivityViewModel);
                            ActivityViewModel.ShowFolder(full);
                        });
                    }
                }

                yield break;
            }

            if (typed.Length >= 2 && FastSearchViewModel?.Content != null)
            {
                yield return new PaletteCommand("Search", $"Search inside files for \"{typed}\"", () =>
                {
                    ShowTab(FastSearchViewModel);
                    FastSearchViewModel.IsContentMode = true;
                    FastSearchViewModel.Content.Query = typed;
                }, detail: "Search tab (words inside documents, PDFs and pictures)");
            }
        }

        /// <summary>Says how big a folder is: from the search index when it has the folder (instant), else by walking it.</summary>
        internal async Task ReportFolderSizeAsync(string folder)
        {
            StatusMessage = $"Measuring {folder}…";
            try
            {
                if (_nexusIndexer is { IsAvailable: true, HasIndex: true })
                {
                    try
                    {
                        var report = await _nexusIndexer.GetKindsAsync(folder, 1);
                        if (report.Scopes.FirstOrDefault() is { } scope)
                        {
                            StatusMessage = $"{folder} holds {FileItemViewModel.FormatBytes(scope.Size)} in {scope.Files:N0} files (from the search index).";
                            return;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // not in the index: walk it below
                    }
                }

                var (bytes, files, skipped) = await Task.Run(() => Walk(folder));
                StatusMessage = $"{folder} holds {FileItemViewModel.FormatBytes(bytes)} in {files:N0} files"
                    + (skipped > 0 ? $" ({skipped:N0} folders could not be read)." : ".");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                StatusMessage = $"Could not measure {folder}: {ex.Message}";
            }
        }

        private static (long Bytes, long Files, int Skipped) Walk(string folder)
        {
            long bytes = 0, files = 0;
            var skipped = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                var dir = new DirectoryInfo(pending.Pop());
                try
                {
                    foreach (var item in dir.EnumerateFileSystemInfos("*", options))
                    {
                        if (item is FileInfo f)
                        {
                            bytes += f.Length;
                            files++;
                        }
                        else
                        {
                            pending.Push(item.FullName);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                }
            }

            return (bytes, files, skipped);
        }
    }
}
