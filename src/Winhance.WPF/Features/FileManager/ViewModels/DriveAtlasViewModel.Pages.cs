using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>The Drive Atlas's pages.</summary>
    public enum AtlasPage
    {
        /// <summary>Kinds of file per indexed drive and their types (2.0).</summary>
        Kinds,

        /// <summary>Every drive side by side (plan H4).</summary>
        AllDrives,

        /// <summary>Where space went (plan H7).</summary>
        Timeline,

        /// <summary>Problem finders (plan H10).</summary>
        Problems,

        /// <summary>Where a file's pieces lie (plan H12).</summary>
        Pieces,
    }

    /// <summary>The Drive Atlas pages added for 2.4 (plan H4, H7, H10, H12); each reads its data when first shown.</summary>
    public sealed partial class DriveAtlasViewModel
    {
        private AtlasDashboardViewModel _dashboard = null!;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowKinds), nameof(ShowAllDrives), nameof(ShowTimeline), nameof(ShowProblems), nameof(ShowPieces))]
        private AtlasPage _page = AtlasPage.Kinds;

        /// <summary>Gets or sets the all-drives dashboard (set by the File Manager with its service).</summary>
        public AtlasDashboardViewModel Dashboard
        {
            get => _dashboard;
            set
            {
                _dashboard = value ?? new AtlasDashboardViewModel(null);
                _dashboard.IndexedRoots = () => Drives.Select(d => d.Path).ToList();
                _dashboard.OpenDrive = OpenKindsOf;
                OnPropertyChanged();
            }
        }

        public AtlasTimelineViewModel Timeline { get; set; } = new(null);

        public AtlasProblemsViewModel Problems { get; set; } = new(null, null, null);

        public AtlasPiecesViewModel Pieces { get; set; } = new(null);

        public bool ShowKinds
        {
            get => Page == AtlasPage.Kinds;
            set => Choose(value, AtlasPage.Kinds);
        }

        public bool ShowAllDrives
        {
            get => Page == AtlasPage.AllDrives;
            set => Choose(value, AtlasPage.AllDrives);
        }

        public bool ShowTimeline
        {
            get => Page == AtlasPage.Timeline;
            set => Choose(value, AtlasPage.Timeline);
        }

        public bool ShowProblems
        {
            get => Page == AtlasPage.Problems;
            set => Choose(value, AtlasPage.Problems);
        }

        public bool ShowPieces
        {
            get => Page == AtlasPage.Pieces;
            set => Choose(value, AtlasPage.Pieces);
        }

        private void Choose(bool on, AtlasPage page)
        {
            if (on)
            {
                Page = page;
            }
        }

        partial void OnPageChanged(AtlasPage value)
        {
            // Each page reads its data the first time it is shown (the timeline and dashboard are quick; problems are
            // looked for when asked, since a whole index takes a few seconds).
            if (value == AtlasPage.AllDrives && !Dashboard.Loaded && !Dashboard.IsBusy)
            {
                Dashboard.RefreshCommand.Execute(null);
            }
            else if (value == AtlasPage.Timeline && !Timeline.Loaded && !Timeline.IsBusy)
            {
                Timeline.RefreshCommand.Execute(null);
            }
        }

        /// <summary>Shows an indexed drive's kinds of file (from the all-drives page).</summary>
        private void OpenKindsOf(string root)
        {
            var drive = Drives.FirstOrDefault(d => string.Equals(System.IO.Path.GetPathRoot(d.Path), root, StringComparison.OrdinalIgnoreCase));
            if (drive != null)
            {
                SelectDriveCommand.Execute(drive);
            }

            Page = AtlasPage.Kinds;
        }

        /// <summary>Shows where the pieces of the selected type's largest file lie (plan H12).</summary>
        [RelayCommand]
        private void ShowPiecesOf(AtlasType? type)
        {
            type ??= SelectedType;
            if (type == null || string.IsNullOrEmpty(type.LargestPath))
            {
                return;
            }

            Pieces.FilePath = type.LargestPath;
            Page = AtlasPage.Pieces;
            Pieces.ReadCommand.Execute(null);
        }

        /// <summary>Opens a folder in the File Browser (Explorer when the File Manager set no browser).</summary>
        [RelayCommand]
        private void OpenFolderPath(string? folder)
        {
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            if (OpenInBrowser != null)
            {
                OpenInBrowser(folder);
                return;
            }

            try
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.OpenFolder(folder);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.IO.IOException)
            {
                Status = $"Explorer could not be opened: {ex.Message}";
            }
        }

        /// <summary>Looks for problems on the selected drive (plan H10).</summary>
        [RelayCommand]
        private void FindProblemsOn(AtlasDrive? drive)
        {
            drive ??= SelectedDrive;
            Problems.Folder = drive?.Path ?? string.Empty;
            Page = AtlasPage.Problems;
            Problems.FindCommand.Execute(null);
        }
    }
}
