using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>One drive in Space watch: "C: fills in about 6 days at the current rate", "D: steady".</summary>
    public sealed class SpaceTrendRow
    {
        public SpaceTrendRow(DriveTrend trend)
        {
            Trend = trend;
        }

        public DriveTrend Trend { get; }

        public string Drive => Trend.Root.TrimEnd('\\');

        public string Text => DriveAtlasViewModel.TrendText(Trend);

        /// <summary>Gets a value indicating whether the drive fills within a month (shown in the warning colour).</summary>
        public bool IsWarning => Trend.State == SpaceTrendState.Filling && Trend.DaysToFull is <= 30;

        /// <summary>Gets what a screen reader and the tooltip say: the forecast, the rate and what is free.</summary>
        public string Tip => $"{Drive} {Text}. "
            + string.Format(
                CultureInfo.CurrentCulture,
                DriveAtlasViewModel.T("FM_SpaceWatch_TrendTip", "{0} free of {1}; used space changes {2} a day."),
                FileItemViewModel.FormatBytes(Trend.Free),
                FileItemViewModel.FormatBytes(Trend.Total),
                (Trend.BytesPerDay < 0 ? "-" : "+") + FileItemViewModel.FormatBytes((long)Math.Abs(Trend.BytesPerDay)));

        public override string ToString() => Tip;
    }

    /// <summary>A file that made a folder grow: shown, opened in Explorer, found in Search.</summary>
    public sealed class GrownFileRow
    {
        public GrownFileRow(GrownFile file)
        {
            File = file;
        }

        public GrownFile File { get; }

        public string Path => File.Path;

        public string Name => File.Name;

        public string SizeText => "+" + FileItemViewModel.FormatBytes(File.Grown);

        public string Tip => File.IsNew
            ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_SpaceWatch_NewFileTip", "{0}: new, {1}"), Path, FileItemViewModel.FormatBytes(File.Size))
            : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_SpaceWatch_GrownFileTip", "{0}: grew {1}, now {2}"), Path, FileItemViewModel.FormatBytes(File.Grown), FileItemViewModel.FormatBytes(File.Size));

        public override string ToString() => Tip;
    }

    /// <summary>A folder that grew fast today and its largest new or grown files.</summary>
    public sealed class GrewFastRow
    {
        public GrewFastRow(FolderGrowth growth)
        {
            Growth = growth;
            Files = growth.Files.Select(f => new GrownFileRow(f)).ToList();
        }

        public FolderGrowth Growth { get; }

        public string Folder => Growth.Folder;

        public string Text => string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_SpaceWatch_FolderGrew", "{0} grew {1}"),
            Growth.Folder,
            FileItemViewModel.FormatBytes(Growth.Grown));

        public IReadOnlyList<GrownFileRow> Files { get; }

        public override string ToString() => Text;
    }

    /// <summary>Space watch in the Drive Atlas (2.1, plan Z5, H11): forecasts per drive and folders that grew fast today.</summary>
    public sealed partial class DriveAtlasViewModel
    {
        private ISpaceWatchService? _watch;

        [ObservableProperty]
        private bool _hasSpaceWatch;

        [ObservableProperty]
        private bool _hasGrewFast;

        /// <summary>Gets or sets a value indicating whether folders can be named (the Activity log of live updates is there).</summary>
        [ObservableProperty]
        private bool _activityAvailable;

        public ObservableCollection<SpaceTrendRow> Trends { get; } = new();

        public ObservableCollection<GrewFastRow> GrewFast { get; } = new();

        /// <summary>Gets or sets the space watch whose results are shown (set by the File Manager).</summary>
        public ISpaceWatchService? Watch
        {
            get => _watch;
            set
            {
                if (_watch != null)
                {
                    _watch.Changed -= OnWatchChanged;
                }

                _watch = value;
                if (_watch != null)
                {
                    _watch.Changed += OnWatchChanged;
                }

                FillWatch();
            }
        }

        /// <summary>Opens a folder in the File Browser (set by the File Manager; Explorer when not set).</summary>
        public Action<string>? OpenInBrowser { get; set; }

        /// <summary>Gets or sets how work is moved to the UI thread (tests run it at once).</summary>
        internal Action<Action> Dispatch { get; set; } = a =>
        {
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess())
            {
                a();
            }
            else
            {
                d.BeginInvoke(a);
            }
        };

        /// <summary>Shows a file in Explorer and selects it (replaced in tests).</summary>
        internal Action<string> SelectInExplorer { get; set; } = path => Winhance.WPF.Features.Common.Utilities.Explorer.Select(path);

        /// <summary>"fills in about 6 days at the current rate", "steady", ...</summary>
        internal static string TrendText(DriveTrend trend) => trend.State switch
        {
            SpaceTrendState.Filling when trend.DaysToFull is < 1 => T("FM_SpaceWatch_FillsWithinADay", "fills within a day at the current rate"),
            SpaceTrendState.Filling when trend.DaysToFull is < 1.5 => T("FM_SpaceWatch_FillsInADay", "fills in about a day at the current rate"),
            SpaceTrendState.Filling => string.Format(CultureInfo.CurrentCulture, T("FM_SpaceWatch_FillsInDays", "fills in about {0} days at the current rate"), Math.Round(trend.DaysToFull ?? 0)),
            SpaceTrendState.Freeing => T("FM_SpaceWatch_Freeing", "freeing space"),
            SpaceTrendState.Steady => T("FM_SpaceWatch_Steady", "steady"),
            _ => T("FM_SpaceWatch_Learning", "learning: a forecast needs about a day of readings"),
        };

        /// <summary>Plan C9: text from the language file; the English text when no language is loaded (tests).</summary>
        internal static string T(string key, string english)
        {
            var text = Winhance.WPF.Features.Common.Services.LocalizationManager.Instance[key];
            return string.IsNullOrEmpty(text) || text.StartsWith('[') ? english : text;
        }

        private void OnWatchChanged(object? sender, EventArgs e) => Dispatch(FillWatch);

        /// <summary>Shows the watch's last report.</summary>
        internal void FillWatch()
        {
            var report = _watch?.Current ?? SpaceWatchReport.Empty;
            Trends.Clear();
            foreach (var t in report.Drives)
            {
                Trends.Add(new SpaceTrendRow(t));
            }

            GrewFast.Clear();
            foreach (var g in report.GrewFast)
            {
                GrewFast.Add(new GrewFastRow(g));
            }

            ActivityAvailable = report.ActivityAvailable;
            HasSpaceWatch = Trends.Count > 0;
            HasGrewFast = GrewFast.Count > 0;
        }

        /// <summary>Shows a grown file in Explorer.</summary>
        [RelayCommand]
        private void OpenGrownFile(GrownFileRow? file)
        {
            if (file == null)
            {
                return;
            }

            try
            {
                SelectInExplorer(file.Path);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                Status = $"Explorer could not be opened: {ex.Message}";
            }
        }

        /// <summary>Finds a grown file by name in the Search tab.</summary>
        [RelayCommand]
        private void FindGrownFile(GrownFileRow? file)
        {
            if (file != null && file.Name.Length > 0)
            {
                ShowInSearch?.Invoke(LiteralNameQuery(file.Name));
            }
        }

        /// <summary>
        /// A Search query for exactly this name, not read as query syntax: quoted, so its words are one term ("tax
        /// !draft.pdf" does not exclude "draft.pdf"); a name starting with "!" (which would exclude) as an anchored
        /// regular expression instead. File names cannot hold the other syntax characters (\ / * ? : ").
        /// </summary>
        internal static string LiteralNameQuery(string name)
        {
            if (!name.StartsWith('!'))
            {
                return $"\"{name}\"";
            }

            var escaped = new System.Text.StringBuilder();
            foreach (var c in name)
            {
                if (@"\.+*?()|[]{}^$#&-~".Contains(c, StringComparison.Ordinal))
                {
                    escaped.Append('\\');
                }

                escaped.Append(c);
            }

            return $"\"regex:^{escaped}$\"";
        }

        /// <summary>Opens a folder that grew fast in the File Browser.</summary>
        [RelayCommand]
        private void OpenGrewFolder(GrewFastRow? row)
        {
            if (row == null)
            {
                return;
            }

            if (OpenInBrowser != null)
            {
                OpenInBrowser(row.Folder);
                return;
            }

            try
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.OpenFolder(row.Folder);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                Status = $"Explorer could not be opened: {ex.Message}";
            }
        }
    }
}
