using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>The command palette (Ctrl+K): every tab and File Browser action, Quick Access folders and typed paths.</summary>
    public partial class FileManagerViewModel
    {
        private CommandPaletteViewModel? _commandPalette;

        public CommandPaletteViewModel CommandPalette => _commandPalette ??= new CommandPaletteViewModel(
            PaletteCommands,
            PaletteCommandForText,
            _serviceProvider == null ? null : CommandPaletteViewModel.DefaultRecentFile)
        {
            Report = message => StatusMessage = message,
        };

        /// <summary>All actions, built when the palette opens so titles say what a toggle will do now.</summary>
        public IReadOnlyList<PaletteCommand> PaletteCommands()
        {
            var list = new List<PaletteCommand>();

            void Tab(string title, object? view, string keywords) =>
                list.Add(new PaletteCommand("Go to", title, () => ShowTab(view), keywords: keywords));

            Tab("File Browser", BrowserViewModel, "explorer folders files dual pane home");
            Tab("Search", FastSearchViewModel, "find everything index locate");
            if (FastSearchViewModel?.Content != null)
            {
                list.Add(new PaletteCommand("Go to", "Search Inside Files", () =>
                {
                    ShowTab(FastSearchViewModel);
                    FastSearchViewModel.IsContentMode = true;
                }, keywords: "content full text words documents pdf ocr pictures scans grep"));
            }
            Tab("Activity", ActivityViewModel, "what changed recent history log journal");
            Tab("Batch Rename", BatchRenameViewModel, "rename many files pattern");
            Tab("Smart Organizer", OrganizerViewModel, "organize sort tidy downloads");
            Tab("Space Recovery", SpaceRecoveryViewModel, "disk space free cleanup big large space map");
            Tab("Environment", EnvironmentDoctorViewModel, "doctor path variables dev tools");
            Tab("Duplicates", DuplicateFinderViewModel, "duplicate same identical copies");
            Tab("Forensics", ForensicsViewModel, "streams hidden inspect");

            void Section(string title, string section, string keywords) =>
                list.Add(new PaletteCommand("Forensics", title, () =>
                {
                    ShowTab(ForensicsViewModel);
                    ForensicsViewModel?.ShowSection(section);
                }, keywords: keywords));

            Section("Find Deleted Files", "Deleted", "undelete recover lost restore mft");
            Section("Recycle Bin", "Recycle", "trash restore deleted");
            Section("Previous Versions", "Versions", "shadow copies restore point backup");
            Section("Hidden Streams", "Streams", "ads alternate data zone identifier");
            Section("Content Check", "Content", "file type signature extension mismatch");

            if (ActivityViewModel != null)
            {
                list.Add(new PaletteCommand("Activity", "What changed today", () =>
                {
                    ShowTab(ActivityViewModel);
                    ActivityViewModel.Period = ActivityViewModel.PeriodChoices.FirstOrDefault(p => p.Contains("today", StringComparison.OrdinalIgnoreCase)) ?? ActivityViewModel.Period;
                }, keywords: "recent changes modified new"));
            }

            var b = BrowserViewModel;
            if (b == null)
            {
                return list;
            }

            void Browser(string title, ICommand command, string? shortcut = null, string? keywords = null, object? parameter = null) =>
                list.Add(new PaletteCommand("File Browser", title, () =>
                {
                    ShowTab(b);
                    if (command.CanExecute(parameter))
                    {
                        command.Execute(parameter);
                    }
                }, shortcut, keywords));

            Browser("New Folder", b.NewFolderCommand, "Ctrl+Shift+N", "create make directory");
            Browser("Rename", b.StartRenameCommand, "F2", "name");
            Browser("Delete", b.DeleteCommand, "Del", "remove trash recycle erase");
            Browser("Copy", b.CopyToClipboardCommand, "Ctrl+C", "clipboard");
            Browser("Cut", b.CutToClipboardCommand, "Ctrl+X", "clipboard move");
            Browser("Paste", b.PasteFromClipboardCommand, "Ctrl+V", "clipboard");
            Browser("Copy to Other Pane", b.CopyToOtherPaneCommand, "F5", "duplicate transfer");
            Browser("Move to Other Pane", b.MoveToOtherPaneCommand, "F6", "transfer");
            Browser("Undo Last Operation", b.UndoLastCommand, "Ctrl+Z", "revert restore");
            Browser("Copy Path", b.CopyPathCommand, "Ctrl+Shift+C", "clipboard full path location");
            Browser("Copy Path in Quotes", b.CopyPathCommand, null, "clipboard quoted as path", "Quoted");
            Browser("Properties", b.ShowPropertiesCommand, "Alt+Enter", "details info size attributes");
            Browser("Quick View", b.QuickViewCommand, "F3", "preview look open");
            Browser("Edit in Notepad", b.EditItemCommand, "F4", "text editor");
            Browser("Open in Windows Explorer", b.OpenInExplorerCommand, null, "shell show");
            Browser("Open Terminal Here", b.OpenTerminalHereCommand, null, "powershell command prompt console shell wt cmd");
            Browser("Open in VS Code", b.OpenInVsCodeCommand, null, "visual studio code editor");
            Browser("Back", b.GoBackCommand, "Alt+Left", "previous history");
            Browser("Forward", b.GoForwardCommand, "Alt+Right", "next history");
            Browser("Up One Folder", b.NavigateUpCommand, "Alt+Up", "parent");
            Browser("Refresh", b.RefreshAllCommand, "Ctrl+R", "reload update");
            Browser("New Tab", b.NewTabCommand, "Ctrl+T");
            Browser("Close Tab", b.CloseTabCommand, "Ctrl+W");
            Browser("Reopen Closed Tab", b.ReopenClosedTabCommand, "Ctrl+Shift+T", "restore undo");
            Browser("Next Tab", b.NextTabCommand, "Ctrl+Tab");
            Browser("Previous Tab", b.PreviousTabCommand, "Ctrl+Shift+Tab");
            Browser("Switch Pane", b.ToggleActivePaneCommand, "Tab", "other panel left right");
            Browser("Compare with Other Pane", b.CompareWithOtherPanelCommand, null, "diff differences");
            Browser("Select All", b.SelectAllCommand, "Ctrl+A");
            Browser("Clear Selection", b.ClearSelectionCommand, null, "deselect none");
            Browser("Invert Selection", b.InvertSelectionCommand, null, "reverse");
            Browser("Select by Pattern...", b.ShowAdvancedSelectionCommand, null, "advanced wildcard filter");
            Browser(b.ShowHiddenFiles ? "Hide Hidden Files" : "Show Hidden Files", b.ToggleHiddenFilesCommand, "Ctrl+H", "system dotfiles");
            Browser(b.IsPreviewVisible ? "Hide Preview Pane" : "Show Preview Pane", b.TogglePreviewCommand, "Alt+P", "preview");
            Browser(b.ShowQuickAccess ? "Hide Quick Access" : "Show Quick Access", b.ToggleQuickAccessCommand, null, "sidebar favorites");
            Browser("Add or Remove Favorite Folder", b.ToggleFavoriteFolderCommand, "Ctrl+D", "bookmark pin star quick access");
            Browser("View as Details", b.SetDetailsViewCommand, null, "layout columns");
            Browser("View as List", b.SetListViewCommand, null, "layout");
            Browser("View as Icons", b.SetIconsViewCommand, null, "layout");
            Browser("View as Tiles", b.SetTilesViewCommand, null, "layout");
            Browser("View as Thumbnails", b.SetThumbnailsViewCommand, null, "layout pictures images photos");
            Browser("Sort by Name", b.SortByNameCommand, null, "order");
            Browser("Sort by Size", b.SortBySizeCommand, null, "order largest biggest");
            Browser("Sort by Type", b.SortByTypeCommand, null, "order extension");
            Browser("Sort by Date", b.SortByDateCommand, null, "order modified newest");
            Browser("Reverse Sort Order", b.ToggleSortOrderCommand, null, "ascending descending");
            Browser("Folders First On or Off", b.ToggleFoldersFirstCommand, null, "group directories sort");
            Browser("Clear Finished Transfers", b.ClearFinishedTransfersCommand, null, "copies moves jobs");
            Browser("Keyboard Shortcuts", b.ShowKeyboardHelpCommand, null, "keys help hotkeys");

            foreach (var item in b.QuickAccessItems.Where(i => !string.IsNullOrEmpty(i.Path)))
            {
                list.Add(new PaletteCommand("Folder", item.Name, () => OpenInBrowser(item.Path), keywords: "go open", detail: item.Path));
            }

            return list;
        }

        /// <summary>
        /// For typed text: a folder or file path opens in the File Browser (environment variables such as %USERPROFILE%
        /// work); anything else may be looked up in the Search tab's index.
        /// </summary>
        public PaletteCommand? PaletteCommandForText(string text)
        {
            var path = Environment.ExpandEnvironmentVariables(text.Trim().Trim('"'));
            if (LooksLikePath(path))
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        var full = Path.GetFullPath(path);
                        return new PaletteCommand("Path", $"Open {full}", () => OpenInBrowser(full), detail: "Folder") { Pinned = true };
                    }

                    if (File.Exists(path))
                    {
                        var full = Path.GetFullPath(path);
                        return new PaletteCommand("Path", $"Show {Path.GetFileName(full)} in its folder", () => OpenInBrowser(Path.GetDirectoryName(full)!, full), detail: full) { Pinned = true };
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                return null;
            }

            if (FastSearchViewModel == null || text.Trim().Length < 2)
            {
                return null;
            }

            var query = text.Trim();
            return new PaletteCommand("Search", $"Search all files for \"{query}\"", () =>
            {
                ShowTab(FastSearchViewModel);
                FastSearchViewModel.IsContentMode = false;
                FastSearchViewModel.Query = query;
            }, detail: "Search tab (file names in the index)");
        }

        private static bool LooksLikePath(string text) =>
            (text.Length >= 2 && char.IsLetter(text[0]) && text[1] == ':') || text.StartsWith(@"\\", StringComparison.Ordinal);

        /// <summary>Opens a folder in the active pane of the File Browser and, when given, selects a file in it.</summary>
        private void OpenInBrowser(string folder, string? select = null)
        {
            var b = BrowserViewModel;
            if (b == null)
            {
                return;
            }

            ShowTab(b);
            _ = OpenInBrowserAsync(b, folder, select);
        }

        private static async Task OpenInBrowserAsync(DualPaneBrowserViewModel b, string folder, string? select)
        {
            var left = b.IsLeftPaneActive;
            await (left ? b.NavigateLeftCommand : b.NavigateRightCommand).ExecuteAsync(folder);
            if (select == null)
            {
                return;
            }

            var item = (left ? b.LeftPaneItems : b.RightPaneItems)
                .FirstOrDefault(i => string.Equals(i.FullPath, select, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                if (left)
                {
                    b.SelectedLeftItem = item;
                }
                else
                {
                    b.SelectedRightItem = item;
                }
            }
        }
    }
}
