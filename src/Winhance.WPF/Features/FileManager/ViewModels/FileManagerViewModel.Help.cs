using Winhance.Core.Features.Common.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.ViewModels;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Plan A8: the Help button opens a panel in place (no message box) listing every tab and keyboard shortcut, and
    /// the first time the File Manager is shown a welcome panel explains the two search indexes and why Winhance runs
    /// as Administrator. Both close with Esc, a click outside, or their Close button.
    /// </summary>
    public partial class FileManagerViewModel
    {
        /// <summary>Gets or sets the file whose presence means the welcome was already shown (tests point it elsewhere).</summary>
        internal static string WelcomeMarkerFile { get; set; } = Path.Combine(
            AppDataPaths.Root, "welcome-shown");

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGuideOpen))]
        private bool _isHelpOpen;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGuideOpen))]
        private bool _isWelcomeOpen;

        /// <summary>Gets whether the help or the welcome panel is on screen.</summary>
        public bool IsGuideOpen => IsHelpOpen || IsWelcomeOpen;

        [ObservableProperty]
        private string _nameIndexState = string.Empty;

        [ObservableProperty]
        private string _contentIndexState = string.Empty;

        private bool _welcomeChecked;

        /// <summary>Gets or sets whether the welcome may be shown (the running app; not the designer or tests).</summary>
        internal bool OffersWelcome { get; set; }

        /// <summary>Gets every File Manager tab and what it is for, in the order of the tab bar.</summary>
        public static IReadOnlyList<HelpTerm> TabGuide { get; } = new[]
        {
            new HelpTerm("File Browser", "Two folders side by side, with tabs in each. Copy or move between them, preview files, keep favorites. Your tabs come back the next time you start."),
            new HelpTerm("Search", "Find any file or folder by name on whole drives, as you type. Switch to \"Search inside files\" to find words in documents, PDFs, and text in pictures and scans."),
            new HelpTerm("Activity", "What changed on your drives: files created, changed, renamed, moved or deleted, newest first."),
            new HelpTerm("Batch Rename", "Rename many files at once with a live preview of the new names; undo puts the old names back."),
            new HelpTerm("Smart Organizer", "Sort a folder's files into subfolders by kind (pictures, documents, music...), with a preview first."),
            new HelpTerm("Space Recovery", "What fills your drives: largest folders and files, a space map, temp files, caches and model folders you can clear."),
            new HelpTerm("Projects", "Your drives told apart by what they are, not by their letter, and the projects on them. What assistants may do there, what they ask for, and what they proved."),
            new HelpTerm("Environment", "Check and repair environment variables and PATH: missing folders, duplicates, entries too long."),
            new HelpTerm("Duplicates", "Files with exactly the same content, compared byte for byte, and the space removing the extra copies gives back."),
            new HelpTerm("Forensics", "Deleted files that can still be recovered, the Recycle Bin, previous versions, hidden streams, and files whose content does not match their name."),
        };

        /// <summary>Gets every keyboard shortcut, as the File Manager actually handles them.</summary>
        public static IReadOnlyList<HelpTerm> ShortcutGuide { get; } = new[]
        {
            new HelpTerm("Ctrl+K  or  Ctrl+Shift+P", "Command palette: type part of any action, tab, folder or path, then Enter"),
            new HelpTerm(QuickSearchHotkeyText, "Quick search by name from any program, even when Winhance is in the background"),
            new HelpTerm("Enter", "Open the selected file or folder"),
            new HelpTerm("Backspace  or  Alt+Up", "Up one folder"),
            new HelpTerm("Alt+Left  /  Alt+Right", "Back / forward"),
            new HelpTerm("Ctrl+L  or  Alt+D  or  F4", "Type a path in the address bar"),
            new HelpTerm("Ctrl+F", "Filter the current folder by name"),
            new HelpTerm("F2", "Rename"),
            new HelpTerm("F3", "Quick view of the selected file"),
            new HelpTerm("Ctrl+A", "Select everything in the folder"),
            new HelpTerm("F5  /  F6", "Copy / move the selection to the other side"),
            new HelpTerm("Ctrl+C  /  Ctrl+X  /  Ctrl+V", "Copy / cut / paste"),
            new HelpTerm("Ctrl+Shift+C", "Copy the full path of the selection"),
            new HelpTerm("Del", "Delete (to the Recycle Bin)"),
            new HelpTerm("Ctrl+Z", "Undo the last copy, move, rename or delete"),
            new HelpTerm("Ctrl+Shift+N", "New folder"),
            new HelpTerm("Alt+Enter", "Properties"),
            new HelpTerm("Alt+P", "Show or hide the preview"),
            new HelpTerm("Ctrl+H", "Show or hide hidden files"),
            new HelpTerm("Ctrl+D", "Add or remove the folder from favorites"),
            new HelpTerm("Ctrl+R", "Refresh"),
            new HelpTerm("Ctrl+T  /  Ctrl+W", "New tab / close tab"),
            new HelpTerm("Ctrl+Shift+T", "Reopen the last closed tab"),
            new HelpTerm("Ctrl+Tab  /  Ctrl+Shift+Tab", "Next / previous tab"),
            new HelpTerm("Esc", "Close this panel, the palette, or a search box"),
        };

        /// <summary>Gets the two indexes and Administrator rights, explained for a first-time user.</summary>
        public static IReadOnlyList<HelpTerm> GettingStarted { get; } = new[]
        {
            new HelpTerm("File-name index", "A list of every file and folder name on the drives you choose, so Search finds them as you type. Build it once on the Search tab (seconds for a whole drive); after that it is kept up to date as files change."),
            new HelpTerm("Search-inside-files index", "The words in your documents, PDFs, and (if you turn on OCR) the text in pictures and scans. Build it on the Search tab under \"Search inside files\", for the folders you choose; later builds read only new and changed files. It is slower to build, so start with your Documents folder."),
            new HelpTerm("Administrator rights", "Winhance asks for them when it starts so it can read a drive's file table directly: a whole drive is indexed in seconds, changes are followed live, and deleted files can be found. Without them folders are walked one by one instead, which works but takes minutes."),
            new HelpTerm("Nothing leaves your PC", "Both indexes are files in your own profile folder. Winhance sends nothing anywhere and changes no file while indexing."),
        };

        private static string QuickSearchHotkeyText =>
            Services.QuickSearchHotkey.Hint is { Length: > 0 } hint && hint.IndexOf(':') is var i and >= 0
                ? hint[(i + 1)..].Trim()
                : "Ctrl+Alt+Space";

        /// <summary>Gets whether this process runs with Administrator rights.</summary>
        public static bool IsAdministrator => Environment.IsPrivilegedProcess;

        /// <summary>Gets the sentence about rights shown in the welcome and help panels.</summary>
        public string AdministratorState => IsAdministrator
            ? "Winhance is running as Administrator: whole drives are indexed from their file table."
            : "Winhance is not running as Administrator: folders will be walked instead (slower), and deleted files cannot be listed.";

        [RelayCommand]
        private void ShowHelp()
        {
            IsWelcomeOpen = false;
            RefreshIndexStates();
            IsHelpOpen = !IsHelpOpen;
        }

        /// <summary>Gets the illustrated guide's page for the tab shown now.</summary>
        public string GuidePage =>
            IsSearchTabSelected ? "guide/search.html"
            : IsActivityTabSelected ? "guide/activity.html"
            : IsBatchRenameTabSelected || IsOrganizerTabSelected ? "guide/rename-organize.html"
            : IsSpaceRecoveryTabSelected ? "guide/space-recovery.html"
            : IsEnvironmentTabSelected ? "guide/environment.html"
            : IsDuplicatesTabSelected ? "guide/duplicates.html"
            : IsForensicsTabSelected ? "guide/forensics.html"
            : "guide/file-browser.html";

        /// <summary>Opens the illustrated guide (offline, beside the app) at the page for the tab shown now.</summary>
        [RelayCommand]
        private void OpenGuide()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Winhance.WPF.Features.Common.Utilities.UserGuide.Target(GuidePage)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                StatusMessage = $"Could not open the guide: {ex.Message}";
            }
        }

        [RelayCommand]
        private void CloseHelp()
        {
            IsHelpOpen = false;
            IsWelcomeOpen = false;
        }

        /// <summary>Goes to the Search tab in the given mode, closing the panel.</summary>
        [RelayCommand]
        private void StartIndex(string? kind)
        {
            CloseHelp();
            ShowTab(FastSearchViewModel);
            if (FastSearchViewModel != null)
            {
                FastSearchViewModel.IsContentMode = string.Equals(kind, "content", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Shows the welcome panel the first time the File Manager is on screen (once per user: the marker is written
        /// when it is shown, so it never comes back; the same text is always in Help).
        /// </summary>
        internal void ShowWelcomeOnce()
        {
            if (_welcomeChecked || !OffersWelcome)
            {
                return;
            }

            _welcomeChecked = true;
            try
            {
                if (File.Exists(WelcomeMarkerFile))
                {
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(WelcomeMarkerFile)!);
                File.WriteAllText(WelcomeMarkerFile, DateTime.UtcNow.ToString("o"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // a profile we cannot write to: better no welcome than one on every start
            }

            RefreshIndexStates();
            IsWelcomeOpen = true;
        }

        private void RefreshIndexStates()
        {
            NameIndexState = _nexusIndexer == null || !_nexusIndexer.IsAvailable
                ? "Not available: the search engine (nexus_core.dll) is missing."
                : _nexusIndexer.IsBuilding ? "Being built now."
                : _nexusIndexer.HasIndex || File.Exists(_nexusIndexer.IndexFilePath) ? "Built, and kept up to date." : "Not built yet.";

            var content = _serviceProvider?.GetService<IContentSearchService>();
            ContentIndexState = content == null ? "Not available."
                : content.IsBuilding ? "Being built now."
                : File.Exists(content.IndexFilePath) ? "Built." : "Not built yet.";
        }
    }
}
