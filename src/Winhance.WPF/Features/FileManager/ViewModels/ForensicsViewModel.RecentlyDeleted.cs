using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Forensics > Deleted files > Recently deleted (Z8): the files deleted in the last days, found by the automatic
    /// check (<see cref="IDeletedFileWatch"/>), newest first, recovered with the same Recover To... button.
    /// </summary>
    public partial class ForensicsViewModel
    {
        private IDeletedFileWatch? _deletedWatch;

        /// <summary>Files deleted in the last days, from the automatic check.</summary>
        public ObservableCollection<DeletedRow> RecentDeletedItems { get; } = new();

        /// <summary>Gets whether the automatic check exists (the list is shown only then).</summary>
        public bool HasDeletedWatch => _deletedWatch != null;

        /// <summary>Gets or sets whether the automatic check runs and its list is shown (on by default, saved).</summary>
        [ObservableProperty]
        private bool _showRecentlyDeleted = true;

        [ObservableProperty]
        private DeletedRow? _selectedRecentDeletedItem;

        /// <summary>When the drives were last checked, as text; empty before the first check.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsRecentNeverChecked))]
        [NotifyPropertyChangedFor(nameof(IsRecentEmpty))]
        private string _recentChecked = string.Empty;

        /// <summary>Drives the last check could not read, with the reason; empty when all were read.</summary>
        [ObservableProperty]
        private string _recentProblems = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsRecentEmpty))]
        private int _recentCount;

        public bool IsRecentNeverChecked => RecentChecked.Length == 0;

        /// <summary>Gets whether the last check found nothing deleted in the last days.</summary>
        public bool IsRecentEmpty => RecentChecked.Length > 0 && RecentCount == 0;

        private void AttachDeletedWatch(IDeletedFileWatch? watch)
        {
            if (watch == null)
            {
                return;
            }

            _deletedWatch = watch;
            LoadRecentlyDeleted(); // also takes the saved on/off switch
            watch.Changed += (_, _) => LoadRecentlyDeleted();
        }

        partial void OnShowRecentlyDeletedChanged(bool value)
        {
            if (!value)
            {
                // A hidden list keeps no ticks: Recover To... must not copy files nobody can see.
                lock (_sync)
                {
                    foreach (var row in RecentDeletedItems)
                    {
                        row.IsSelected = false;
                    }
                }

                SelectedRecentDeletedItem = null;
            }

            if (_deletedWatch != null && _deletedWatch.AutoCheck != value)
            {
                _deletedWatch.AutoCheck = value;
            }
        }

        /// <summary>
        /// Shows the last result of the automatic check. Rows already listed keep their tick and their "Recovered"
        /// state, so a refresh while the user is choosing files changes nothing they did.
        /// </summary>
        internal void LoadRecentlyDeleted()
        {
            if (_deletedWatch == null)
            {
                return;
            }

            var list = _deletedWatch.Current;
            lock (_sync)
            {
                var kept = RecentDeletedItems.GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
                RecentDeletedItems.Clear();
                foreach (var f in list.Files)
                {
                    if (!kept.TryGetValue(Key(f.Drive, f.File), out var row))
                    {
                        RecentDeletedItems.Add(new DeletedRow(f.File) { Drive = f.Drive });
                    }
                    else if (row.File == f.File)
                    {
                        RecentDeletedItems.Add(row);
                    }
                    else
                    {
                        // The same file with new scan details (e.g. a cluster reused since): its tick and recovered
                        // state stay, so a recovered file cannot be recovered again.
                        RecentDeletedItems.Add(new DeletedRow(f.File)
                        {
                            Drive = f.Drive,
                            IsSelected = row.IsSelected,
                            RecoveredTo = row.RecoveredTo,
                            RecoveredVerdict = row.RecoveredVerdict,
                        });
                    }
                }
            }

            RecentCount = list.Files.Count;
            RecentChecked = list.Checked is { } c ? c.ToString("g", System.Globalization.CultureInfo.CurrentCulture) : string.Empty;
            RecentProblems = list.Problems.Count == 0 ? string.Empty : "Not checked: " + string.Join("; ", list.Problems);
            if (ShowRecentlyDeleted != _deletedWatch.AutoCheck)
            {
                ShowRecentlyDeleted = _deletedWatch.AutoCheck;
            }
        }

        private static string Key(DeletedRow row) => Key(row.Drive ?? string.Empty, row.File);

        private static string Key(string drive, DeletedFile file) =>
            $"{drive.ToUpperInvariant()}|{(file.FoundBySignature ? "found:" : string.Empty)}{file.Record}|{file.Seq}";
    }
}
