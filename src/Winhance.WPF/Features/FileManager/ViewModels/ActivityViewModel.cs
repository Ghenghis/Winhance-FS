using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// "What changed": files created, changed, renamed, moved or deleted on the live drives, newest first, with one
    /// click to open them, show them in their folder or open their folder in the File Browser.
    /// </summary>
    public partial class ActivityViewModel : ObservableObject, IDisposable, IFileListHost
    {
        public static readonly string[] Periods = { "Last hour", "Today", "Last 7 days", "Last 30 days" };

        public static readonly string[] KindFilters = { "Everything", "New files", "Changed", "Renamed or moved", "Deleted" };

        /// <summary>The place choice that shows every drive.</summary>
        public const string AllPlaces = "All drives";

        private readonly INexusIndexerService? _index;
        private readonly Timer? _timer;
        private IReadOnlyList<NexusActivity>? _shownEvents;
        private long _shownTotal = -1;
        private DateTime _shownDate;
        private int _refreshing;
        private int _refreshPending;

        public ActivityViewModel()
            : this(null)
        {
        }

        public ActivityViewModel(INexusIndexerService? index, bool autoRefresh = false)
        {
            _index = index;
            if (autoRefresh && index != null)
            {
                _timer = new Timer(_ => { if (IsActive) { _ = RefreshAsync(); } }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            }
        }

        public BulkObservableCollection<ActivityRow> Items { get; } = new();

        public IReadOnlyList<string> PeriodChoices => Periods;

        public IReadOnlyList<string> KindChoices => KindFilters;

        /// <summary>Gets where changes are shown from: all drives, each live drive, and a folder chosen in the File Browser.</summary>
        public ObservableCollection<string> PlaceChoices { get; } = new() { AllPlaces };

        /// <summary>Asks where to save a file (suggested name: chosen path, or null when cancelled; replaced in tests).</summary>
        internal Func<string, string?> PickSaveFile { get; set; } = suggested =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = suggested, Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv" };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        };

        /// <summary>Opens a folder in the File Browser (set by the File Manager).</summary>
        public Action<string>? OpenInBrowser { get; set; }

        void IFileListHost.SayStatus(string text) => StatusMessage = text;

        /// <summary>Runs on the UI thread (set by the view; tests run inline).</summary>
        internal Action<Action> Dispatch { get; set; } = a => a();

        internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

        internal Action<string> StartShell { get; set; } = target =>
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

        internal Action<string> ShowInExplorer { get; set; } = path => Winhance.WPF.Features.Common.Utilities.Explorer.Select(path);

        internal Action<string> SetClipboard { get; set; } = text => System.Windows.Clipboard.SetText(text);

        [ObservableProperty]
        private string _period = "Today";

        [ObservableProperty]
        private string _kindFilter = "Everything";

        [ObservableProperty]
        private string _filterText = string.Empty;

        /// <summary>Only changes on this drive or in this folder (<see cref="AllPlaces"/> for everywhere).</summary>
        [ObservableProperty]
        private string _place = AllPlaces;

        [ObservableProperty]
        private bool _myFilesOnly = true;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(ShowInFolderCommand), nameof(OpenFolderInBrowserCommand), nameof(CopyPathCommand))]
        private ActivityRow? _selected;

        [ObservableProperty]
        private string _summary = string.Empty;

        [ObservableProperty]
        private string _statusMessage = "Changes on live drives appear here as they happen.";

        /// <summary>The tab is on screen: refresh automatically.</summary>
        [ObservableProperty]
        private bool _isActive;

        partial void OnPeriodChanged(string value) => _ = RefreshAsync(force: true);

        partial void OnKindFilterChanged(string value) => _ = RefreshAsync(force: true);

        partial void OnFilterTextChanged(string value) => _ = RefreshAsync(force: true);

        partial void OnPlaceChanged(string value) => _ = RefreshAsync(force: true);

        /// <summary>Shows what changed in <paramref name="folder"/> (from the File Browser): all kinds, at least the last 7 days.</summary>
        public void ShowFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            if (!PlaceChoices.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                // one chosen folder at a time, after the drives
                foreach (var old in PlaceChoices.Where(p => p != AllPlaces && !IsDriveRoot(p)).ToList())
                {
                    PlaceChoices.Remove(old);
                }

                PlaceChoices.Add(folder);
            }

            KindFilter = KindFilters[0];
            FilterText = string.Empty;
            if (Period is "Last hour" or "Today")
            {
                Period = "Last 7 days";
            }

            Place = PlaceChoices.First(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsDriveRoot(string path) => path.Length is 2 or 3 && path[1] == ':';

        /// <summary>Adds each live drive to the place choices (they stay once seen).</summary>
        private void AddLiveDrives(NexusLiveStatus live)
        {
            foreach (var root in live.Roots.Where(r => r.Live).Select(r => r.Path))
            {
                if (!PlaceChoices.Contains(root, StringComparer.OrdinalIgnoreCase))
                {
                    var at = 1;
                    while (at < PlaceChoices.Count && IsDriveRoot(PlaceChoices[at]) && string.Compare(PlaceChoices[at], root, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        at++;
                    }

                    PlaceChoices.Insert(at, root);
                }
            }
        }

        partial void OnMyFilesOnlyChanged(bool value) => _ = RefreshAsync(force: true);

        partial void OnIsActiveChanged(bool value)
        {
            if (value)
            {
                _ = RefreshAsync(force: true);
            }
        }

        internal DateTime Since()
        {
            var now = Now();
            return Period switch
            {
                "Last hour" => now.AddHours(-1),
                "Last 7 days" => now.Date.AddDays(-6),
                "Last 30 days" => now.Date.AddDays(-29),
                _ => now.Date,
            };
        }

        internal IReadOnlyList<NexusActivityKind>? Kinds() => KindFilter switch
        {
            "New files" => new[] { NexusActivityKind.Created },
            "Changed" => new[] { NexusActivityKind.Modified },
            "Renamed or moved" => new[] { NexusActivityKind.Renamed, NexusActivityKind.Moved },
            "Deleted" => new[] { NexusActivityKind.Deleted },
            _ => null,
        };

        [RelayCommand]
        private Task Refresh() => RefreshAsync(force: true);

        /// <summary>
        /// Reloads the list. A forced request made while one is running (a filter change) runs right after it, with
        /// the latest filters. Unchanged results leave the list alone.
        /// </summary>
        public async Task RefreshAsync(bool force = false)
        {
            if (_index == null)
            {
                return;
            }

            if (force)
            {
                Interlocked.Exchange(ref _refreshPending, 1);
            }

            if (Interlocked.Exchange(ref _refreshing, 1) == 1)
            {
                return;
            }

            try
            {
                do
                {
                    var forced = Interlocked.Exchange(ref _refreshPending, 0) == 1;
                    await RefreshOnceAsync(force || forced).ConfigureAwait(false);
                    force = false;
                }
                while (Volatile.Read(ref _refreshPending) == 1);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }

            if (Volatile.Read(ref _refreshPending) == 1)
            {
                await RefreshAsync().ConfigureAwait(false); // requested just as the loop ended
            }
        }

        private string FilterKey() => $"{Period}|{KindFilter}|{FilterText.Trim()}|{MyFilesOnly}|{Place}";

        private async Task RefreshOnceAsync(bool force)
        {
            try
            {
                var filters = FilterKey();
                var query = new NexusActivityQuery
                {
                    Since = Since(),
                    Kinds = Kinds(),
                    Text = FilterText.Trim(),
                    Under = Place == AllPlaces ? string.Empty : Place,
                    MyFilesOnly = MyFilesOnly,
                    Limit = 2000,
                };
                var report = await _index!.GetActivityAsync(query).ConfigureAwait(false);
                var live = _index.GetLiveStatus();
                Dispatch(() =>
                {
                    if (filters != FilterKey())
                    {
                        return; // the filters changed meanwhile; the refresh they queued shows the right rows
                    }

                    // events are records, so this compares every shown row by value (size, old path, folder flag too)
                    // the rows' "When" text depends on today's date ("Yesterday 23:58"), so a new day rebuilds them too
                    var today = Now().Date;
                    if (force || today != _shownDate || report.Total != _shownTotal || _shownEvents == null || !report.Events.SequenceEqual(_shownEvents))
                    {
                        var keep = Selected?.Event;
                        var now = Now();

                        // Plan C14: usually only a few new changes arrived on top. Add just those (and drop what fell off
                        // the end); otherwise refill the list in one step. Never 2,000 single adds on the UI thread.
                        var added = !force && today == _shownDate ? NewOnTop(_shownEvents, report.Events) : -1;
                        if (added >= 0)
                        {
                            for (var i = added - 1; i >= 0; i--)
                            {
                                Items.Insert(0, new ActivityRow(report.Events[i], now));
                            }

                            while (Items.Count > report.Events.Count)
                            {
                                Items.RemoveAt(Items.Count - 1);
                            }
                        }
                        else
                        {
                            Items.ReplaceAll(report.Events.Select(e => new ActivityRow(e, now)));
                        }

                        Selected = keep == null ? null : Items.FirstOrDefault(r => r.Event == keep);
                        _shownEvents = report.Events;
                        _shownTotal = report.Total;
                        _shownDate = today;
                    }

                    AddLiveDrives(live);
                    Summary = report.Total == 0 ? string.Empty : Describe(report);
                    StatusMessage = Explain(report, live);
                });
            }
            catch (Exception ex)
            {
                Dispatch(() => StatusMessage = $"Could not read the activity: {ex.Message}");
            }
        }

        private static string Describe(NexusActivityReport report)
        {
            var counts = report.Events.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
            int N(NexusActivityKind k) => counts.TryGetValue(k, out var n) ? n : 0;
            var parts = new List<string>();
            void Add(int n, string what)
            {
                if (n > 0)
                {
                    parts.Add($"{n:N0} {what}");
                }
            }

            Add(N(NexusActivityKind.Created), "new");
            Add(N(NexusActivityKind.Modified), "changed");
            Add(N(NexusActivityKind.Renamed) + N(NexusActivityKind.Moved), "renamed or moved");
            Add(N(NexusActivityKind.Deleted), "deleted");
            return $"{report.Total:N0} change{(report.Total == 1 ? string.Empty : "s")}" + (parts.Count > 0 ? $" · {string.Join(", ", parts)}" : string.Empty)
                + (report.Total > report.Events.Count ? $" (newest {report.Events.Count:N0} shown)" : string.Empty);
        }

        internal string Explain(NexusActivityReport report, NexusLiveStatus live) =>
            ExplainFeed(report, live) + (Place == AllPlaces ? string.Empty : $" Showing {Place} only.");

        private string ExplainFeed(NexusActivityReport report, NexusLiveStatus live)
        {
            var liveRoots = live.Roots.Where(r => r.Live).Select(r => r.Path).ToList();
            if (!live.Running || liveRoots.Count == 0)
            {
                var why = live.Roots.FirstOrDefault(r => !r.Live)?.Reason;
                return "Live updates are off, so new changes are not recorded" + (why != null ? $": {why}" : ". Index a whole drive in the Search tab (as Administrator) to turn them on.");
            }

            var where = $"Watching {string.Join(", ", liveRoots)}";
            if (report.Total == 0)
            {
                return $"{where}. Nothing{(FilterText.Length > 0 || KindFilter != KindFilters[0] ? " matching" : string.Empty)} changed {Period.ToLowerInvariant()}" +
                       (MyFilesOnly ? " (system and program files are hidden)." : ".");
            }

            return $"{where}. Double-click to open; right-click for more." + (MyFilesOnly ? " System and program files are hidden." : string.Empty);
        }

        /// <summary>
        /// How many events at the top of <paramref name="next"/> are new, when the rest of it is the start of what is
        /// shown (the usual live update); -1 when the list changed in another way. Few enough to insert one by one.
        /// </summary>
        internal static int NewOnTop(IReadOnlyList<NexusActivity>? shown, IReadOnlyList<NexusActivity> next)
        {
            if (shown is not { Count: > 0 } || next.Count == 0)
            {
                return -1;
            }

            var k = 0;
            while (k < next.Count && k <= 50 && !Equals(next[k], shown[0]))
            {
                k++;
            }

            if (k > 50 || k == next.Count)
            {
                return -1;
            }

            for (var i = k; i < next.Count; i++)
            {
                if (i - k >= shown.Count || !Equals(next[i], shown[i - k]))
                {
                    return -1;
                }
            }

            return k;
        }

        private bool HasSelection() => Selected != null;

        private bool CanOpen() => Selected is { Exists: true };

        [RelayCommand(CanExecute = nameof(CanOpen))]
        private void Open()
        {
            Try(() => StartShell(Selected!.Event.Path), "open");
        }

        [RelayCommand(CanExecute = nameof(CanOpen))]
        private void ShowInFolder()
        {
            Try(() => ShowInExplorer(Selected!.Event.Path), "show it in its folder");
        }

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void OpenFolderInBrowser()
        {
            var folder = Selected?.FolderPath;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                StatusMessage = "That folder no longer exists";
                return;
            }

            OpenInBrowser?.Invoke(folder);
        }

        /// <summary>Saves the shown changes as CSV (time, change, path, old path, folder, size).</summary>
        [RelayCommand]
        private void SaveCsv()
        {
            if (Items.Count == 0)
            {
                StatusMessage = "There are no changes to save.";
                return;
            }

            var file = PickSaveFile($"activity-{Now():yyyy-MM-dd}.csv");
            if (string.IsNullOrEmpty(file))
            {
                return;
            }

            try
            {
                File.WriteAllText(file, Csv(Items.Select(r => r.Event)), new UTF8Encoding(true));
                StatusMessage = $"Saved {Items.Count:N0} change{(Items.Count == 1 ? string.Empty : "s")} to {file}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusMessage = $"Could not save the file: {ex.Message}";
            }
        }

        internal static string Csv(IEnumerable<NexusActivity> events)
        {
            static string Cell(string? s) => s is null ? string.Empty
                : s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            var sb = new StringBuilder("time,change,path,old_path,folder,bytes\r\n");
            foreach (var e in events)
            {
                sb.Append(e.Time.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                    .Append(e.Kind.ToString().ToLowerInvariant()).Append(',')
                    .Append(Cell(e.Path)).Append(',')
                    .Append(Cell(e.OldPath)).Append(',')
                    .Append(e.IsFolder ? "yes" : "no").Append(',')
                    .Append(e.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
            }

            return sb.ToString();
        }

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void CopyPath()
        {
            Try(() => SetClipboard(Selected!.Event.Path), "copy the path");
        }

        private void Try(Action action, string what)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not {what}: {ex.Message}";
            }
        }

        public void Dispose()
        {
            _timer?.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    public sealed class ActivityRow : IListedFile
    {
        public ActivityRow(NexusActivity e, DateTime now)
        {
            Event = e;
            When = e.Time.Date == now.Date ? e.Time.ToString("HH:mm")
                : e.Time.Date == now.Date.AddDays(-1) ? "Yesterday " + e.Time.ToString("HH:mm")
                : e.Time.ToString("yyyy-MM-dd HH:mm");
            Day = e.Time.Date == now.Date ? "Today"
                : e.Time.Date == now.Date.AddDays(-1) ? "Yesterday"
                : e.Time.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.CurrentCulture);
        }

        public NexusActivity Event { get; }

        public string ListedPath => Event.Path;

        /// <summary>Gets what a screen reader says for this row: the change, the file and when.</summary>
        public string AccessibleName => $"{What}: {Name}, {When}";

        public string? OpenablePath => Exists ? Event.Path : null;

        public string When { get; }

        /// <summary>Gets the day the list groups this change under: "Today", "Yesterday", or the weekday and date.</summary>
        public string Day { get; }

        public string What => Event.Kind switch
        {
            NexusActivityKind.Created => "New",
            NexusActivityKind.Modified => "Changed",
            NexusActivityKind.Renamed => "Renamed",
            NexusActivityKind.Moved => "Moved",
            _ => "Deleted",
        };

        public string Name => Event.Name;

        public string FolderPath => Path.GetDirectoryName(Event.Path) ?? string.Empty;

        public string Details => Event.Kind switch
        {
            NexusActivityKind.Renamed when Event.OldPath != null => "was " + Path.GetFileName(Event.OldPath),
            NexusActivityKind.Moved when Event.OldPath != null => "from " + (Path.GetDirectoryName(Event.OldPath) ?? Event.OldPath),
            _ => string.Empty,
        };

        public string SizeText => Event.IsFolder || (Event.Size == 0 && Event.Kind == NexusActivityKind.Deleted) ? string.Empty : ForensicsViewModel.FormatBytes(Event.Size);

        /// <summary>Still there under this path (checked when the row is made).</summary>
        public bool Exists => Event.Kind != NexusActivityKind.Deleted && (File.Exists(Event.Path) || Directory.Exists(Event.Path));
    }
}
