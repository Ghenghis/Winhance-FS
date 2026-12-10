using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// 2.1 (plan Z6): the "New downloads you already have" section. Duplicate watch fills it by itself; each row can
    /// be opened, shown in its folder (the download or the existing copy) and dismissed. Nothing here deletes a file.
    /// </summary>
    public partial class DuplicateFinderViewModel
    {
        private readonly IDuplicateWatchService? _watch;
        private int _knownGeneration;

        public DuplicateFinderViewModel(IDuplicateFinderService? finder, IDuplicateWatchService? watch)
            : this(finder)
        {
            _watch = watch;
            if (watch != null)
            {
                watch.Changed += (_, _) => RefreshKnownDownloads();
                _ = Task.Run(RefreshKnownDownloads); // reading the list checks the files are still there
            }
        }

        /// <summary>Gets the downloads found to be copies of files already on the PC, newest first.</summary>
        public ObservableCollection<KnownDownloadRow> KnownDownloads { get; } = new();

        /// <summary>Gets a value indicating whether the section is shown (only when it has rows).</summary>
        public bool HasKnownDownloads => KnownDownloads.Count > 0;

        /// <summary>Gets or sets how list updates reach the UI thread (tests run them at once).</summary>
        internal Action<Action> DispatchToUi { get; set; } = action =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        };

        /// <summary>Gets or sets how a file is opened or shown in Explorer (tests replace them).</summary>
        internal Action<string> OpenFile { get; set; } = path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

        internal Func<string, bool> ShowInExplorer { get; set; } = Winhance.WPF.Features.Common.Utilities.Explorer.Select;

        /// <summary>Reads the list again (any thread) and shows it.</summary>
        internal void RefreshKnownDownloads()
        {
            // A newer read (e.g. after a dismissal) wins over an older one that reaches the UI thread later.
            var generation = System.Threading.Interlocked.Increment(ref _knownGeneration);
            IReadOnlyList<DuplicateDownload> found;
            try
            {
                found = _watch?.GetFound() ?? Array.Empty<DuplicateDownload>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return;
            }

            DispatchToUi(() =>
            {
                if (generation != System.Threading.Volatile.Read(ref _knownGeneration))
                {
                    return;
                }

                KnownDownloads.Clear();
                foreach (var item in found)
                {
                    KnownDownloads.Add(new KnownDownloadRow(item));
                }

                OnPropertyChanged(nameof(HasKnownDownloads));
            });
        }

        [RelayCommand]
        private void OpenDownload(KnownDownloadRow? row)
        {
            if (row == null || !File.Exists(row.Path))
            {
                StatusMessage = row == null ? StatusMessage : $"No longer there: {row.Path}";
                return;
            }

            try
            {
                OpenFile(row.Path);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                StatusMessage = $"Could not open {row.Name}: {ex.Message}";
            }
        }

        [RelayCommand]
        private void ShowDownload(KnownDownloadRow? row) => Show(row?.Path);

        [RelayCommand]
        private void ShowCopy(KnownDownloadRow? row) => Show(row?.CopyPath);

        /// <summary>Hides the row for good; the files stay as they are.</summary>
        [RelayCommand]
        private void DismissDownload(KnownDownloadRow? row)
        {
            if (row == null)
            {
                return;
            }

            KnownDownloads.Remove(row);
            OnPropertyChanged(nameof(HasKnownDownloads));
            _watch?.Dismiss(row.Path);
        }

        private void Show(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            try
            {
                if (!ShowInExplorer(path))
                {
                    StatusMessage = $"No longer there: {path}";
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                StatusMessage = $"Could not open Explorer: {ex.Message}";
            }
        }
    }

    /// <summary>One download that is an exact copy of a file already on the PC.</summary>
    public sealed class KnownDownloadRow
    {
        public KnownDownloadRow(DuplicateDownload item)
        {
            Item = item;
        }

        public DuplicateDownload Item { get; }

        public string Path => Item.Path;

        public string Name => System.IO.Path.GetFileName(Item.Path);

        /// <summary>Gets the existing copy shown first.</summary>
        public string CopyPath => Item.Copies.Count > 0 ? Item.Copies[0] : string.Empty;

        /// <summary>Gets the first copy, with "(+2)" when there are more.</summary>
        public string CopiesText => Item.Copies.Count > 1 ? $"{CopyPath}  (+{Item.Copies.Count - 1})" : CopyPath;

        /// <summary>Gets every copy, one per line (tooltip).</summary>
        public string AllCopies => string.Join(Environment.NewLine, Item.Copies);

        public string SizeText => DuplicateFinderViewModel.FormatBytes(Item.Size);

        public DateTime Found => Item.FoundUtc.ToLocalTime();
    }
}
