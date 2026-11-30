using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>Forensics > Deleted files: files still in a drive's file table, recovered to another drive.</summary>
    public partial class ForensicsViewModel
    {
        internal const string DeletedIntro =
            "Lists files deleted from a drive (including Shift+Delete and an emptied Recycle Bin) that the drive's file table still " +
            "describes. On SSDs the drive usually erases freed space within seconds (TRIM), so recovery works best on hard drives, " +
            "USB sticks and memory cards, and right after a delete. Recovered files are saved to a different drive.";

        private string _deletedSummary = string.Empty;

        public ObservableCollection<DeletedRow> DeletedItems { get; } = new();

        public ObservableCollection<string> DeletedDrives { get; } = new();

        [ObservableProperty]
        private bool _isDeletedSection;

        [ObservableProperty]
        private string? _selectedDeletedDrive;

        [ObservableProperty]
        private string _deletedQuery = string.Empty;

        [ObservableProperty]
        private bool _includeOverwritten;

        [ObservableProperty]
        private DeletedRow? _selectedDeletedItem;

        [ObservableProperty]
        private string _deletedNote = DeletedIntro;

        /// <summary>Folder chooser; tests replace it.</summary>
        internal Func<string?> ChooseRecoveryFolder { get; set; } = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Save the recovered files in this folder (on another drive)" };
            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        };

        public bool CanUseDeletedFiles => _deletedFiles != null;

        /// <summary>Shows one section ("Streams", "Content", "Versions", "Recycle" or "Deleted"), as its tab does.</summary>
        public void ShowSection(string section)
        {
            IsStreamsSection = section == "Streams";
            IsContentSection = section == "Content";
            IsVersionsSection = section == "Versions";
            IsRecycleSection = section == "Recycle";
            IsDeletedSection = section == "Deleted";
        }

        partial void OnIsDeletedSectionChanged(bool value)
        {
            if (!value)
            {
                return;
            }

            Summary = _deletedSummary;
            if (DeletedDrives.Count == 0)
            {
                LoadDeletedDrives();
            }
        }

        internal void LoadDeletedDrives()
        {
            DeletedDrives.Clear();
            foreach (var d in _deletedFiles?.ScannableDrives() ?? Array.Empty<string>())
            {
                DeletedDrives.Add(d);
            }

            SelectedDeletedDrive ??= DeletedDrives.FirstOrDefault();
        }

        [RelayCommand]
        private async Task ScanDeletedAsync()
        {
            if (_deletedFiles == null)
            {
                return;
            }

            IsDeletedSection = true;
            var drive = SelectedDeletedDrive;
            if (string.IsNullOrWhiteSpace(drive))
            {
                StatusMessage = "Choose a drive to scan";
                return;
            }

            var ct = Begin($"Reading the file table of {drive}...");
            try
            {
                DeletedItems.Clear();
                var progress = new Progress<long>(n => StatusMessage = $"Reading the file table of {drive}: {n:N0} entries...");
                var options = new DeletedFileScanOptions { Query = DeletedQuery.Trim(), Limit = 2000, IncludeOverwritten = IncludeOverwritten };
                var scan = await _deletedFiles.ScanAsync(drive, options, progress, ct);
                if (!scan.Success)
                {
                    _deletedSummary = Summary = string.Empty;
                    StatusMessage = $"Could not read {drive}: {scan.Error}";
                    return;
                }

                foreach (var file in scan.Files)
                {
                    DeletedItems.Add(new DeletedRow(file));
                }

                var recoverable = scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Recoverable);
                var erased = scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Erased);
                _deletedSummary = Summary = $"{Plural(scan.Total, "deleted file")} · {recoverable:N0} recoverable";
                StatusMessage = scan.Total == 0
                    ? $"No deleted files{(DeletedQuery.Length > 0 ? $" matching \"{DeletedQuery.Trim()}\"" : string.Empty)} are left in the file table of {scan.Drive}."
                    : $"{scan.Total:N0} deleted file(s){(scan.Truncated ? $", newest {scan.Files.Count:N0} shown" : string.Empty)}: " +
                      $"{recoverable:N0} recoverable, {scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Partial):N0} partly, " +
                      $"{erased:N0} erased by the drive. Tick files and click Recover To...";
                DeletedNote = erased > 0 && erased * 2 >= scan.Files.Count
                    ? $"Most files here were erased by the drive after deletion (TRIM, normal on SSDs). {DeletedIntro}"
                    : DeletedIntro;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Cancelled";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not read the file table: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private List<DeletedRow> ChosenDeletedItems()
        {
            var ticked = DeletedItems.Where(r => r.IsSelected).ToList();
            return ticked.Count > 0 || SelectedDeletedItem == null ? ticked : new List<DeletedRow> { SelectedDeletedItem };
        }

        [RelayCommand]
        private async Task RecoverDeletedAsync()
        {
            if (_deletedFiles == null)
            {
                return;
            }

            var chosen = ChosenDeletedItems();
            var drive = SelectedDeletedDrive;
            if (chosen.Count == 0 || drive == null)
            {
                StatusMessage = "Tick the files to recover first";
                return;
            }

            var usable = chosen.Where(r => r.File.CanRecover).ToList();
            if (usable.Count == 0)
            {
                StatusMessage = $"None of the ticked files can be recovered: {chosen[0].File.Reason ?? chosen[0].VerdictText}";
                return;
            }

            var folder = ChooseRecoveryFolder();
            if (folder == null)
            {
                return;
            }

            if (_deletedFiles.IsOnDrive(folder, drive))
            {
                StatusMessage = $"Choose a folder on another drive: saving to {drive} could overwrite the files being recovered.";
                return;
            }

            var ct = Begin($"Recovering {usable.Count} file(s) to {folder}...");
            var recovered = new List<DeletedFileRecovery>();
            var errors = new List<string>();
            try
            {
                foreach (var row in usable)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await _deletedFiles.RecoverAsync(drive, row.File, folder, ct);
                    if (result.Success)
                    {
                        recovered.Add(result);
                        row.RecoveredTo = result.Path;
                    }
                    else
                    {
                        errors.Add($"{row.Name}: {result.Error}");
                    }
                }

                var damaged = recovered.Count(r => r.Verdict != DeletedFileVerdict.Recoverable);
                var skipped = chosen.Count - usable.Count;
                StatusMessage = $"Recovered {recovered.Count} of {chosen.Count} file(s) to {folder}"
                    + (damaged > 0 ? $"; {damaged} may be damaged (parts were reused or erased)" : string.Empty)
                    + (skipped > 0 ? $"; {skipped} could not be recovered" : string.Empty)
                    + (errors.Count > 0 ? $"; {errors.Count} failed - {errors[0]}" : ".");
                LastRecoveryFolder = recovered.Count > 0 ? folder : LastRecoveryFolder;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = $"Cancelled after recovering {recovered.Count} file(s)";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Recovery failed: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(OpenRecoveryFolderCommand))]
        private string? _lastRecoveryFolder;

        private bool HasRecoveryFolder() => LastRecoveryFolder != null;

        [RelayCommand(CanExecute = nameof(HasRecoveryFolder))]
        private void OpenRecoveryFolder()
        {
            if (LastRecoveryFolder == null || !Directory.Exists(LastRecoveryFolder))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{LastRecoveryFolder}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not open Explorer: {ex.Message}";
            }
        }
    }

    public partial class DeletedRow : ObservableObject
    {
        public DeletedRow(DeletedFile file) => File = file;

        public DeletedFile File { get; }

        [ObservableProperty]
        private bool _isSelected;

        [ObservableProperty]
        private string? _recoveredTo;

        public string Name => File.Name;

        public string WasIn => File.FolderKnown
            ? (Path.GetDirectoryName(File.Path) ?? string.Empty) + (File.FolderDeleted ? "  (folder deleted too)" : string.Empty)
            : "Unknown folder (its entry was reused)";

        public DateTime? Modified => File.Modified;

        public string SizeText => ForensicsViewModel.FormatBytes(File.Size);

        public string VerdictText => File.Verdict switch
        {
            DeletedFileVerdict.Recoverable => "Recoverable",
            DeletedFileVerdict.Partial => "Partly recoverable",
            DeletedFileVerdict.Overwritten => "Overwritten",
            DeletedFileVerdict.Erased => "Erased by the drive",
            _ => "Cannot recover",
        };

        public string Detail => File.Reason
            ?? (File.Verdict == DeletedFileVerdict.Partial && File.TotalClusters > 0
                ? $"{File.ReusedClusters:N0} of {File.TotalClusters:N0} clusters now hold other files"
                : File.Verdict == DeletedFileVerdict.Overwritten ? "Its space now holds other files" : string.Empty);
    }
}
