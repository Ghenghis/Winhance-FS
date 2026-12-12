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
            "USB sticks and memory cards, and right after a delete. Recovered files are saved to a different drive. Recover while " +
            "the drive is idle: on a drive in use, another program can briefly reuse freed space during the copy, and a copy that " +
            "looks complete can then hold some of its data.";

        private string _deletedSummary = string.Empty;

        /// <summary>The drive whose scan produced <see cref="DeletedItems"/>; recovery reads from this drive.</summary>
        private string? _deletedScanDrive;

        public ObservableCollection<DeletedRow> DeletedItems { get; } = new();

        /// <summary>Posts a notice when work finishes (plan C12; set by the File Manager).</summary>
        public Action<Winhance.Core.Features.Common.Interfaces.Notice>? Notify { get; set; }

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
        [NotifyPropertyChangedFor(nameof(IsDeletedNoteJustTheIntro))]
        private string _deletedNote = DeletedIntro;

        /// <summary>
        /// The note is only the general introduction (no TRIM finding, no left-behind copy): the view lets it step
        /// aside on a short window. A note with a finding or a file to delete always stays visible.
        /// </summary>
        public bool IsDeletedNoteJustTheIntro => DeletedNote == DeletedIntro;

        /// <summary>Disk image files opened with Open Disk Image (plan D5): listed with the drives until the app closes.</summary>
        private readonly List<string> _diskImages = new();

        /// <summary>Disk image chooser; tests replace it.</summary>
        internal Func<string?> ChooseDiskImage { get; set; } = () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Open a disk image of a memory card or USB stick (FAT32 or exFAT)",
                Filter = "Disk images (*.img;*.dd;*.raw;*.bin;*.ima)|*.img;*.dd;*.raw;*.bin;*.ima|All files (*.*)|*.*",
                CheckFileExists = true,
            };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        };

        /// <summary>Folder chooser; tests replace it.</summary>
        internal Func<string?> ChooseRecoveryFolder { get; set; } = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Save the recovered files in this folder (on another drive)" };
            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        };

        public bool CanUseDeletedFiles => _deletedFiles != null;

        /// <summary>Shows one section ("Streams", "Content", "Versions", "Recycle", "Deleted" or "Tripwire"), as its tab does.</summary>
        public void ShowSection(string section)
        {
            IsStreamsSection = section == "Streams";
            IsContentSection = section == "Content";
            IsVersionsSection = section == "Versions";
            IsRecycleSection = section == "Recycle";
            IsDeletedSection = section == "Deleted";
            IsTripwireSection = section == "Tripwire";
        }

        partial void OnIsDeletedSectionChanged(bool value)
        {
            if (!value)
            {
                return;
            }

            Summary = _deletedSummary;
            LoadDeletedDrives(); // on every visit, so a drive attached since the last one can be chosen
        }

        /// <summary>Refreshes the drive list in place, keeping the chosen drive while it is still available.</summary>
        internal void LoadDeletedDrives()
        {
            var drives = (_deletedFiles?.ScannableDrives() ?? Array.Empty<string>()).Concat(_diskImages).ToList();
            foreach (var gone in DeletedDrives.Where(d => !drives.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                DeletedDrives.Remove(gone);
            }

            for (var i = 0; i < drives.Count; i++)
            {
                if (!DeletedDrives.Contains(drives[i], StringComparer.OrdinalIgnoreCase))
                {
                    DeletedDrives.Insert(Math.Min(i, DeletedDrives.Count), drives[i]);
                }
            }

            if (SelectedDeletedDrive == null || !DeletedDrives.Contains(SelectedDeletedDrive, StringComparer.OrdinalIgnoreCase))
            {
                SelectedDeletedDrive = DeletedDrives.FirstOrDefault();
            }
        }

        partial void OnSelectedDeletedDriveChanged(string? value)
        {
            // The rows belong to the scanned drive; recovering them from another drive could copy the wrong file.
            if (_deletedScanDrive != null && !string.Equals(_deletedScanDrive, value, StringComparison.OrdinalIgnoreCase))
            {
                DeletedItems.Clear();
                _deletedScanDrive = null;
                SetDeletedSummary(string.Empty);
            }
        }

        /// <summary>Keeps the Deleted Files summary, and shows it only while that section is visible.</summary>
        private void SetDeletedSummary(string summary)
        {
            _deletedSummary = summary;
            if (IsDeletedSection)
            {
                Summary = summary;
            }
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
            var scanning = true;
            try
            {
                DeletedItems.Clear();
                _deletedScanDrive = null;
                SetDeletedSummary(string.Empty); // the old count no longer describes the (empty) list
                var progress = new Progress<long>(n =>
                {
                    if (scanning && IsCurrent(ct))
                    {
                        StatusMessage = $"Reading the file table of {drive}: {n:N0} entries...";
                    }
                });
                var options = new DeletedFileScanOptions { Query = DeletedQuery.Trim(), Limit = 2000, IncludeOverwritten = IncludeOverwritten };
                var scan = await _deletedFiles.ScanAsync(drive, options, progress, ct);
                scanning = false;
                if (!IsCurrent(ct))
                {
                    return; // a newer operation owns the status and the list
                }

                if (!string.Equals(SelectedDeletedDrive, drive, StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = $"The drive was changed while {drive} was being read. Click Find Deleted Files to scan {SelectedDeletedDrive}.";
                    return;
                }

                if (!scan.Success)
                {
                    SetDeletedSummary(string.Empty);
                    StatusMessage = $"Could not read {drive}: {scan.Error}";
                    return;
                }

                foreach (var file in scan.Files)
                {
                    DeletedItems.Add(new DeletedRow(file));
                }

                _deletedScanDrive = drive;
                var recoverable = scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Recoverable);
                var erased = scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Erased);
                SetDeletedSummary($"{Plural(scan.Total, "deleted file")} · {recoverable:N0} recoverable");
                StatusMessage = scan.Total == 0
                    ? $"No deleted files{(DeletedQuery.Length > 0 ? $" matching \"{DeletedQuery.Trim()}\"" : string.Empty)} are left in the file table of {scan.Drive}."
                    : $"{scan.Total:N0} deleted file(s){(scan.Truncated ? $", newest {scan.Files.Count:N0} shown" : string.Empty)}: " +
                      $"{recoverable:N0} recoverable, {scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Partial):N0} partly. " +
                      (erased > 0 ? $"{erased:N0} erased by the drive. " : string.Empty) + "Tick files and click Recover To...";
                DeletedNote = WithLeftCopy(erased > 0 && erased * 2 >= scan.Files.Count
                    ? $"Most files here were erased by the drive after deletion (TRIM, normal on SSDs). {DeletedIntro}"
                    : DeletedIntro);
            }
            catch (OperationCanceledException)
            {
                if (IsCurrent(ct))
                {
                    StatusMessage = "Cancelled";
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(ct))
                {
                    SetDeletedSummary(string.Empty);
                    StatusMessage = $"Could not read the file table: {ex.Message}";
                }
            }
            finally
            {
                scanning = false;
                End(ct);
            }
        }

        /// <summary>Plan D5: adds a disk image file (a copy of a card) to the drive list and chooses it.</summary>
        [RelayCommand]
        private void OpenDiskImage()
        {
            if (_deletedFiles == null)
            {
                return;
            }

            IsDeletedSection = true;
            var path = ChooseDiskImage();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            if (!_diskImages.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _diskImages.Add(path);
            }

            LoadDeletedDrives();
            SelectedDeletedDrive = DeletedDrives.FirstOrDefault(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase));
            StatusMessage = $"Opened {Path.GetFileName(path)}. Click Find Deleted Files, or Find By File Type for files whose entries are gone.";
        }

        /// <summary>
        /// Plan D6: searches the drive's free space for photos, documents and videos by their signature, for deleted files
        /// whose entries are gone. Slow on a large drive (every free cluster is read), so it runs at background priority
        /// and can be cancelled.
        /// </summary>
        [RelayCommand]
        private async Task FindBySignatureAsync()
        {
            if (_deletedFiles == null)
            {
                return;
            }

            IsDeletedSection = true;
            var drive = SelectedDeletedDrive;
            if (string.IsNullOrWhiteSpace(drive))
            {
                StatusMessage = "Choose a drive to search";
                return;
            }

            var ct = Begin($"Searching the free space of {drive} for photos, documents and videos...");
            var searching = true;
            try
            {
                DeletedItems.Clear();
                _deletedScanDrive = null;
                SetDeletedSummary(string.Empty);
                var progress = new Progress<long>(n =>
                {
                    if (searching && IsCurrent(ct))
                    {
                        StatusMessage = $"Searching the free space of {drive} by file type: {FormatBytes(n)} read...";
                    }
                });
                var scan = await _deletedFiles.FindBySignatureAsync(drive, 2000, progress, ct);
                searching = false;
                if (!IsCurrent(ct))
                {
                    return;
                }

                if (!string.Equals(SelectedDeletedDrive, drive, StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = $"The drive was changed while {drive} was being searched. Click Find By File Type to search {SelectedDeletedDrive}.";
                    return;
                }

                if (!scan.Success)
                {
                    StatusMessage = $"Could not search {drive}: {scan.Error}";
                    return;
                }

                foreach (var file in scan.Files)
                {
                    DeletedItems.Add(new DeletedRow(file));
                }

                _deletedScanDrive = drive;
                var recoverable = scan.Files.Count(f => f.Verdict == DeletedFileVerdict.Recoverable);
                SetDeletedSummary($"{Plural(scan.Total, "file")} found by type · {recoverable:N0} recoverable");
                StatusMessage = scan.Total == 0
                    ? $"No photos, documents or videos were found in the free space of {scan.Drive} ({FormatBytes(scan.BytesSearched)} searched)."
                    : $"{scan.Total:N0} file(s) found by type in {FormatBytes(scan.BytesSearched)} of free space{(scan.Truncated ? $", first {scan.Files.Count:N0} shown" : string.Empty)}: " +
                      $"{recoverable:N0} recoverable. Their names say where they were found. Tick files and click Recover To...";
            }
            catch (OperationCanceledException)
            {
                if (IsCurrent(ct))
                {
                    StatusMessage = "Cancelled";
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(ct))
                {
                    StatusMessage = $"Could not search the drive: {ex.Message}";
                }
            }
            finally
            {
                searching = false;
                End(ct);
            }
        }

        private List<DeletedRow> ChosenDeletedItems()
        {
            // files already saved are left out, so clicking Recover To... again cannot save a second copy; ticks count
            // in both lists (the scan's and the recently deleted one, when it is shown); a file ticked in both counts once
            var ticked = DeletedRows().Where(r => r.IsSelected && r.RecoveredTo == null)
                .GroupBy(RowKey, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (ticked.Count > 0)
            {
                return ticked;
            }

            // Without ticks: the row selected last, in whichever list that was.
            DeletedRow? scanRow = SelectedDeletedItem, recentRow = ShowRecentlyDeleted ? SelectedRecentDeletedItem : null;
            var focused = _recentFocused ? recentRow ?? scanRow : scanRow ?? recentRow;
            return focused is { RecoveredTo: null } ? new List<DeletedRow> { focused } : ticked;
        }

        /// <summary>Whether any row is ticked, in either list.</summary>
        private bool AnyDeletedTicked() => DeletedRows().Any(r => r.IsSelected);

        /// <summary>The rows of both lists (the recently deleted one only when it is shown), read under the lock the
        /// background updates of the recent list take.</summary>
        private List<DeletedRow> DeletedRows()
        {
            lock (_sync)
            {
                return ShowRecentlyDeleted ? DeletedItems.Concat(RecentDeletedItems).ToList() : DeletedItems.ToList();
            }
        }

        /// <summary>Which deleted file a row is: its drive, record and sequence (the same file can be in both lists).</summary>
        private string RowKey(DeletedRow row) => Key(row.Drive ?? _deletedScanDrive ?? string.Empty, row.File);

        /// <summary>Whether the row selected last is in the recently deleted list.</summary>
        private bool _recentFocused;

        partial void OnSelectedDeletedItemChanged(DeletedRow? value)
        {
            if (value != null)
            {
                _recentFocused = false;
            }
        }

        partial void OnSelectedRecentDeletedItemChanged(DeletedRow? value)
        {
            if (value != null)
            {
                _recentFocused = true;
            }
        }

        /// <summary>A copy left behind by a recovery that a newer operation superseded; shown in the note until the next recovery.</summary>
        private string? _leftCopy;

        private string WithLeftCopy(string note) => _leftCopy == null ? note : $"A cancelled recovery left a file behind - {_leftCopy}. {note}";

        /// <summary>An error that says an incomplete copy is still in the destination (it names the file to delete).</summary>
        internal static bool LeftACopy(string error) => error.Contains("could not be removed", StringComparison.Ordinal);

        /// <summary>The error the status shows: a copy left behind comes before any other failure.</summary>
        internal static string FirstToShow(IReadOnlyList<string> errors) => errors.FirstOrDefault(LeftACopy) ?? errors[0];

        [RelayCommand]
        private async Task RecoverDeletedAsync()
        {
            if (_deletedFiles == null)
            {
                return;
            }

            var chosen = ChosenDeletedItems();
            var scanDrive = _deletedScanDrive; // the drive the scan's rows came from, not whatever the picker shows now
            string? DriveOf(DeletedRow row) => row.Drive ?? scanDrive; // a recently deleted row knows its own drive
            if (chosen.Count == 0 || chosen.Any(r => DriveOf(r) == null))
            {
                StatusMessage = (SelectedDeletedItem ?? SelectedRecentDeletedItem)?.RecoveredTo is { } saved && !AnyDeletedTicked()
                    ? $"Already recovered to {saved}"
                    : "Tick the files to recover first";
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

            var sameDrive = usable.Select(r => DriveOf(r)!).Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(d => _deletedFiles.IsOnDrive(folder, d));
            if (sameDrive != null)
            {
                StatusMessage = $"Choose a folder on another drive: saving to {sameDrive} could overwrite the files being recovered.";
                return;
            }

            var ct = Begin($"Recovering {usable.Count} file(s) to {folder}...");
            var recovered = new List<DeletedFileRecovery>();
            var errors = new List<string>();
            var started = System.Diagnostics.Stopwatch.StartNew();
            string? summary = null;
            _leftCopy = null;
            try
            {
                foreach (var row in usable)
                {
                    ct.ThrowIfCancellationRequested();
                    var drive = DriveOf(row)!;
                    var key = Key(drive, row.File); // taken now: the scan's drive may change while the copy runs
                    var result = await _deletedFiles.RecoverAsync(drive, row.File, folder, ct);
                    if (result.Success)
                    {
                        recovered.Add(result);
                        // The same file in the other list shows it too (shown or hidden), so it cannot be recovered a
                        // second time there. Under the lock the list's background refresh takes, so a row it replaces
                        // meanwhile is either marked here or takes the marks over.
                        lock (_sync)
                        {
                            foreach (var twin in DeletedItems.Select(r => (Row: r, Drive: scanDrive))
                                .Concat(RecentDeletedItems.Select(r => (Row: r, Drive: r.Drive)))
                                .Where(t => t.Row == row || string.Equals(Key(t.Row.Drive ?? t.Drive ?? string.Empty, t.Row.File), key, StringComparison.OrdinalIgnoreCase))
                                .Select(t => t.Row)
                                .Append(row)
                                .Distinct())
                            {
                                twin.RecoveredVerdict = result.Verdict;
                                twin.RecoveredTo = result.Path;
                                twin.IsSelected = false; // retrying the same selection must not save it twice
                            }
                        }

                        LastRecoveryFolder = folder;
                    }
                    else
                    {
                        errors.Add($"{row.Name}: {result.Error}");
                    }
                }

                if (!IsCurrent(ct))
                {
                    return; // a newer operation owns the status; the rows still show what was recovered
                }

                var damaged = recovered.Count(r => r.Verdict != DeletedFileVerdict.Recoverable);
                var skipped = chosen.Count - usable.Count;
                var unlocked = recovered.Count(r => !r.DriveLocked);
                StatusMessage = $"Recovered {recovered.Count} of {chosen.Count} file(s) to {folder}"
                    + (damaged > 0 ? $"; {damaged} may be damaged (parts were reused or erased)" : string.Empty)
                    + (recovered.Count > 0 && unlocked == 0 ? "; the drive was locked during the copy, so nothing else changed it" : string.Empty)
                    + (unlocked > 0 ? $"; {unlocked} copied while the drive was in use: check them, as space freed during the copy could hold other data" : string.Empty)
                    + (skipped > 0 ? $"; {skipped} could not be recovered" : string.Empty)
                    + (errors.Count > 0 ? $"; {errors.Count} failed - {FirstToShow(errors)}" : ".");
                summary = StatusMessage;
            }
            catch (OperationCanceledException)
            {
                if (IsCurrent(ct))
                {
                    // A copy the engine could not remove is named, so the user can delete it.
                    StatusMessage = $"Cancelled after recovering {recovered.Count} file(s)"
                        + (errors.Any(LeftACopy) ? $". {FirstToShow(errors)}" : string.Empty);
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(ct))
                {
                    StatusMessage = $"Recovery failed: {ex.Message}";
                }
            }
            finally
            {
                // A newer operation (a scan started meanwhile) owns the status line. A copy the engine could not
                // remove must still be named, so it goes into the note, which the newer operation keeps.
                if (!IsCurrent(ct) && errors.Any(LeftACopy))
                {
                    _leftCopy = FirstToShow(errors);
                    DeletedNote = WithLeftCopy(DeletedIntro);
                }

                // What was recovered is noted once, also after a cancel or a newer operation (the weekly report
                // counts these notices); the status line is left to whoever owns it.
                if (recovered.Count > 0)
                {
                    Notify?.Invoke(new Winhance.Core.Features.Common.Interfaces.Notice(
                        Winhance.Core.Features.Common.Interfaces.NoticeKind.FilesRecovered,
                        "Deleted files recovered",
                        summary ?? $"Recovered {recovered.Count} of {chosen.Count} file(s) to {folder} before the recovery was stopped.",
                        started.Elapsed)
                    {
                        OpenPath = folder,
                        Items = recovered.Count, // for the weekly report (Z14)
                        Bytes = recovered.Sum(r => r.Bytes),
                    });
                }

                End(ct);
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

    public partial class DeletedRow : ObservableObject, IListedFile
    {
        public DeletedRow(DeletedFile file) => File = file;

        /// <summary>Gets the drive the file was deleted from, for rows of the recently deleted list (each knows its own
        /// drive); null for rows of a scan, which come from the scanned drive.</summary>
        public string? Drive { get; init; }

        /// <summary>When the file was deleted, or "Time unknown" when neither the drive's change journal nor the
        /// activity log knows.</summary>
        public string DeletedText => File.Deleted is { } t ? t.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "Time unknown";

        public string ListedPath => File.Path;

        /// <summary>Gets what a screen reader says for this row: the file and whether it can come back.</summary>
        public string AccessibleName => $"{Name}, {StatusText}";

        /// <summary>Gets the recovered copy once there is one; before that, nothing to open.</summary>
        public string? OpenablePath => RecoveredTo;

        public DeletedFile File { get; }

        [ObservableProperty]
        private bool _isSelected;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StatusText))]
        [NotifyPropertyChangedFor(nameof(Detail))]
        private string? _recoveredTo;

        /// <summary>How complete the saved copy is (set with <see cref="RecoveredTo"/>).</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StatusText))]
        [NotifyPropertyChangedFor(nameof(Detail))]
        private DeletedFileVerdict? _recoveredVerdict;

        private bool CopyMayBeDamaged => RecoveredVerdict is { } v && v != DeletedFileVerdict.Recoverable;

        public string Name => File.Name;

        public string WasIn => File.FoundBySignature
            ? $"Found in free space by its type ({File.Kind?.ToUpperInvariant() ?? "file"}); its folder and name are gone"
            : File.FolderKnown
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

        /// <summary>The verdict, or "Recovered" once this file has been saved.</summary>
        public string StatusText => RecoveredTo == null ? VerdictText : CopyMayBeDamaged ? "Recovered, may be damaged" : "Recovered";

        public string Detail => RecoveredTo != null
            ? $"Saved as {RecoveredTo}" + (CopyMayBeDamaged ? " - parts were reused or erased; check the copy" : string.Empty)
            : File.Reason
            ?? (File.Verdict == DeletedFileVerdict.Partial && File.TotalClusters > 0
                ? $"{File.ReusedClusters:N0} of {File.TotalClusters:N0} clusters now hold other files"
                : File.Verdict == DeletedFileVerdict.Overwritten ? "Its space now holds other files" : string.Empty);
    }
}
