using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>One kind of file on a drive: a segment of the drive's bar and a chip in its legend.</summary>
    public sealed class AtlasKind
    {
        public AtlasKind(AtlasDrive drive, string kind, long size, long files, double share)
            : this(drive, kind, DriveAtlasViewModel.TitleOf(kind), DriveAtlasViewModel.BrushOf(kind), size, files, share)
        {
        }

        /// <summary>A legend entry with its own title and colour (plan H3: ages, copies, safe to clean).</summary>
        public AtlasKind(AtlasDrive drive, string kind, string title, Brush brush, long size, long files, double share)
        {
            Drive = drive;
            Kind = kind;
            Title = title;
            Size = size;
            Files = files;
            Share = share;
            Brush = brush;
        }

        public AtlasDrive Drive { get; }

        /// <summary>Gets the engine's name of the kind ("documents", "disk images", ...).</summary>
        public string Kind { get; }

        public string Title { get; }

        public long Size { get; }

        public long Files { get; }

        /// <summary>Gets this kind's part of the drive's indexed bytes, 0 to 1.</summary>
        public double Share { get; }

        public Brush Brush { get; }

        public string SizeText => FileItemViewModel.FormatBytes(Size);

        public string PercentText => Share >= 0.0995 ? $"{Share * 100:0}%" : Share >= 0.001 ? $"{Share * 100:0.#}%" : "<0.1%";

        public string FilesText => $"{Files:N0} file{(Files == 1 ? string.Empty : "s")}";

        /// <summary>Gets what a screen reader and the tooltip say.</summary>
        public string Tip => $"{Title}: {SizeText} ({PercentText})"
            + (Files > 0 ? $", {FilesText}" : string.Empty)
            + (Drive.Path.Length > 0 ? $" on {Drive.Path}" : string.Empty);

        public override string ToString() => Tip;
    }

    /// <summary>One file type (extension) on a drive.</summary>
    public sealed class AtlasType
    {
        public AtlasType(NexusTypeTotal type, long driveSize)
        {
            Type = type;
            Share = driveSize > 0 ? (double)type.Size / driveSize : 0;
            Brush = DriveAtlasViewModel.BrushOf(type.Kind);
        }

        public NexusTypeTotal Type { get; }

        public string Extension => Type.Extension;

        public string ExtensionText => Type.Extension.Length == 0 ? "(no extension)" : "." + Type.Extension;

        public string Kind => Type.Kind;

        public string KindTitle => DriveAtlasViewModel.TitleOf(Type.Kind);

        public Brush Brush { get; }

        public double Share { get; }

        public string SizeText => FileItemViewModel.FormatBytes(Type.Size);

        public string PercentText => Share >= 0.0995 ? $"{Share * 100:0}%" : Share >= 0.001 ? $"{Share * 100:0.#}%" : "<0.1%";

        public string FilesText => Type.Files.ToString("N0", CultureInfo.CurrentCulture);

        public string LargestText => FileItemViewModel.FormatBytes(Type.Largest);

        public string LargestPath => Type.LargestPath;

        public string NewestText => Type.NewestUtc is { } t ? t.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) : string.Empty;

        public override string ToString() => $"{ExtensionText}, {KindTitle}, {SizeText}, {FilesText} files";
    }

    /// <summary>An indexed drive or folder: its coloured bar, legend and file types.</summary>
    public sealed class AtlasDrive
    {
        public AtlasDrive(NexusKindScope scope, DriveSpace? space = null)
        {
            Scope = scope;
            Space = space;
            var all = scope.Kinds
                .Select(k => new AtlasKind(this, k.Kind, k.Size, k.Files, scope.Size > 0 ? (double)k.Size / scope.Size : 0))
                .ToList();
            // The legend lists what is there; the bar leaves out kinds too small to see.
            Legend = all.Where(k => k.Files > 0).OrderByDescending(k => k.Size).ToList();
            Bar = all.Where(k => k.Size > 0).ToList();
            Types = scope.Types.Select(t => new AtlasType(t, scope.Size)).ToList();
        }

        public NexusKindScope Scope { get; }

        public string Path => Scope.Path;

        public IReadOnlyList<AtlasKind> Bar { get; }

        public IReadOnlyList<AtlasKind> Legend { get; }

        public IReadOnlyList<AtlasType> Types { get; }

        /// <summary>How big the drive is and how much is free (null when the indexed place is not a drive Windows can measure).</summary>
        public DriveSpace? Space { get; }

        public bool HasMeter => Space is { Total: > 0 };

        /// <summary>The share of the drive in use, 0 to 1.</summary>
        public double UsedShare => HasMeter ? Math.Clamp((double)(Space!.Total - Space.Free) / Space.Total, 0, 1) : 0;

        public double FreeShare => HasMeter ? 1 - UsedShare : 0;

        /// <summary>Green while there is room, amber when the drive is getting full, red when it is nearly full.</summary>
        public Brush MeterBrush => DriveAtlasViewModel.FullnessBrush(UsedShare);

        public string MeterText => HasMeter
            ? $"{FileItemViewModel.FormatBytes(Space!.Total - Space.Free)} used of {FileItemViewModel.FormatBytes(Space.Total)} ({UsedShare:P0}) · {FileItemViewModel.FormatBytes(Space.Free)} free"
            : string.Empty;

        public string MeterName => $"Space used on {Path}";

        /// <summary>The meter's two parts: the used space, coloured by how full the drive is, then the free space.</summary>
        public IReadOnlyList<MeterPart> Meter => HasMeter
            ? new[] { new MeterPart(UsedShare, MeterBrush, MeterText), new MeterPart(FreeShare, System.Windows.Media.Brushes.Transparent, "Free") }
            : Array.Empty<MeterPart>();

        public string Summary =>
            $"{FileItemViewModel.FormatBytes(Scope.Size)} in {Scope.Files:N0} files · {Scope.TypeCount:N0} file types";

        public override string ToString() => $"{Path}: {Summary}";
    }

    /// <summary>One part of a fullness meter.</summary>
    public sealed record MeterPart(double Share, Brush Brush, string Name);

    /// <summary>The size of a drive and its free space, in bytes.</summary>
    public sealed record DriveSpace(long Total, long Free);

    /// <summary>
    /// Drive Atlas (2.0.0): what kinds of file take the space on every indexed drive, as a coloured bar per drive,
    /// and every file type with its size, count, largest and newest file. Read from the search index, so it is
    /// there at once and nothing is scanned. Nothing here changes a file.
    /// </summary>
    public sealed partial class DriveAtlasViewModel : ObservableObject
    {
        /// <summary>How many file types are read per drive (the rest are counted, not listed).</summary>
        public const int MaxTypes = 2000;

        private static readonly Dictionary<string, (string Title, string Color)> Kinds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["documents"] = ("Documents", "#4C8DF6"),
            ["pictures"] = ("Pictures", "#F2A93B"),
            ["video"] = ("Video", "#E5534B"),
            ["music"] = ("Music", "#C77DFF"),
            ["archives"] = ("Archives", "#B08968"),
            ["code"] = ("Code", "#3FB950"),
            ["apps"] = ("Apps", "#2BB3C0"),
            ["disk images"] = ("Disk images", "#8E7CF8"),
            ["data"] = ("Data", "#F778BA"),
            ["fonts"] = ("Fonts", "#D4C24A"),
            ["system"] = ("System", "#6E7C8C"),
            ["other"] = ("Other", "#9AA4AF"),
        };

        private static readonly Dictionary<string, Brush> Brushes = Kinds.ToDictionary(
            k => k.Key,
            k =>
            {
                Brush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(k.Value.Color));
                b.Freeze();
                return b;
            },
            StringComparer.OrdinalIgnoreCase);

        private readonly INexusIndexerService? _index;
        private int _load;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TypesTitle))]
        private AtlasDrive? _selectedDrive;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TypesTitle))]
        private AtlasKind? _selectedKind;

        [ObservableProperty]
        private AtlasType? _selectedType;

        [ObservableProperty]
        private bool _isBusy;

        [ObservableProperty]
        private string _status = "Shows what kinds of file take the space on your indexed drives, from the search index (no disk scan).";

        public DriveAtlasViewModel(INexusIndexerService? index)
        {
            _index = index;
            Dashboard = new AtlasDashboardViewModel(null);
        }

        public ObservableCollection<AtlasDrive> Drives { get; } = new();

        /// <summary>Gets the file types of the selected drive, of the selected kind when one is chosen.</summary>
        public ObservableCollection<AtlasType> Types { get; } = new();

        public string TypesTitle => SelectedDrive == null
            ? string.Empty
            : SelectedKind == null
                ? $"File types on {SelectedDrive.Path}"
                : $"{SelectedKind.Title} on {SelectedDrive.Path}";

        /// <summary>Shows a name search in the Search tab (set by the File Manager).</summary>
        public Action<string>? ShowInSearch { get; set; }

        /// <summary>Puts text on the clipboard (replaced in tests).</summary>
        internal Action<string> Copy { get; set; } = text => System.Windows.Clipboard.SetText(text);

        /// <summary>Reads the size and free space of the drive holding <paramref name="path"/> (replaced in tests).</summary>
        internal static Func<string, DriveSpace?> SpaceOf { get; set; } = path =>
        {
            try
            {
                var root = System.IO.Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root))
                {
                    return null;
                }

                var drive = new DriveInfo(root);
                return drive.IsReady ? new DriveSpace(drive.TotalSize, drive.AvailableFreeSpace) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        };

        /// <summary>The colour of a fullness meter: green below 75% used, amber below 90%, red from 90%.</summary>
        internal static Brush FullnessBrush(double usedShare) =>
            usedShare >= 0.9 ? FullBrush : usedShare >= 0.75 ? FillingBrush : RoomBrush;

        private static readonly Brush RoomBrush = Gradient("#34D399", "#10B981");
        private static readonly Brush FillingBrush = Gradient("#FBBF24", "#F59E0B");
        private static readonly Brush FullBrush = Gradient("#F87171", "#DC2626");

        private static Brush Gradient(string from, string to)
        {
            var brush = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(from), (Color)ColorConverter.ConvertFromString(to), 0);
            brush.Freeze();
            return brush;
        }

        internal static Brush BrushOf(string kind) => Brushes.TryGetValue(kind, out var b) ? b : Brushes["other"];

        internal static string TitleOf(string kind) => Kinds.TryGetValue(kind, out var k) ? k.Title : kind;

        /// <summary>Reads the kinds and types of every indexed drive (loads the saved index when needed).</summary>
        [RelayCommand]
        private async Task RefreshAsync()
        {
            var load = ++_load;
            if (_index is not { IsAvailable: true })
            {
                Status = _index?.UnavailableReason ?? "The search engine is not available.";
                return;
            }

            IsBusy = true;
            try
            {
                if (!_index.HasIndex)
                {
                    Status = "Loading the search index…";
                    await _index.LoadSavedIndexAsync();
                }

                if (!_index.HasIndex)
                {
                    Status = "There is no search index yet: build it in File Manager → Search, then come back.";
                    return;
                }

                var report = await _index.GetKindsAsync(null, MaxTypes);
                if (load != _load)
                {
                    return;
                }

                var keepDrive = SelectedDrive?.Path;
                var keepKind = SelectedKind?.Kind;
                Drives.Clear();
                foreach (var scope in report.Scopes.OrderByDescending(s => s.Size))
                {
                    Drives.Add(new AtlasDrive(scope, SpaceOf(scope.Path)));
                }

                SelectedDrive = Drives.FirstOrDefault(d => string.Equals(d.Path, keepDrive, StringComparison.OrdinalIgnoreCase)) ?? Drives.FirstOrDefault();
                SelectedKind = SelectedDrive?.Legend.FirstOrDefault(k => k.Kind == keepKind);
                FillTypes();
                var files = report.Scopes.Sum(s => s.Files);
                Status = Drives.Count == 0
                    ? "The search index has no drives or folders yet."
                    : $"{Drives.Count} indexed {(Drives.Count == 1 ? "place" : "places")}, {files:N0} files, read from the index in {report.Milliseconds} ms."
                      + (report.Complete ? string.Empty : " Some file sizes are not in the index yet, so totals are low.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                Status = ex is InvalidOperationException ? ex.Message : "The search engine (nexus_core.dll) is missing or out of date.";
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>Chooses a kind (a bar segment or legend chip); choosing it again shows all kinds.</summary>
        [RelayCommand]
        private void SelectKind(AtlasKind? kind)
        {
            if (kind == null)
            {
                return;
            }

            var same = ReferenceEquals(kind, SelectedKind);
            SelectedDrive = kind.Drive;
            SelectedKind = same ? null : kind;
            FillTypes();
        }

        /// <summary>Chooses a drive and shows all its kinds.</summary>
        [RelayCommand]
        private void SelectDrive(AtlasDrive? drive)
        {
            if (drive == null)
            {
                return;
            }

            SelectedDrive = drive;
            SelectedKind = null;
            FillTypes();
        }

        /// <summary>Lists the files of the selected type (or of the selected kind) in the Search tab.</summary>
        [RelayCommand]
        private void SearchFiles(AtlasType? type)
        {
            type ??= SelectedType;
            var query = type != null ? QueryFor(new[] { type }) : QueryFor(Types);
            if (query == null)
            {
                Status = "Choose a file type or a kind first. Files without an extension cannot be listed this way.";
                return;
            }

            ShowInSearch?.Invoke(query);
        }

        [RelayCommand]
        private void ShowLargest(AtlasType? type)
        {
            type ??= SelectedType;
            if (type == null || string.IsNullOrEmpty(type.LargestPath))
            {
                return;
            }

            try
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.Select(type.LargestPath);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                Status = $"Explorer could not be opened: {ex.Message}";
            }
        }

        /// <summary>Copies the shown file types as CSV (a few kilobytes, however large the drive).</summary>
        [RelayCommand]
        private void CopyCsv()
        {
            if (Types.Count == 0)
            {
                return;
            }

            Copy(Csv(Types));
            Status = $"Copied {Types.Count:N0} file type(s) as CSV.";
        }

        /// <summary>Asks where to save an export (suggested name and dialog filter; the path, or null when cancelled;
        /// replaced in tests).</summary>
        internal Func<string, string, string?> PickSaveFile { get; set; } = (suggested, filter) =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = suggested, Filter = filter, AddExtension = true };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        };

        /// <summary>A file name for an export of <paramref name="path"/>: <c>D-drive</c>, <c>Pictures</c>.</summary>
        internal static string ExportName(string path)
        {
            var trimmed = path.TrimEnd('\\');
            var name = trimmed.Length == 2 && trimmed[1] == ':'
                ? $"{trimmed[0]}-drive"
                : System.IO.Path.GetFileName(trimmed);
            var clean = new string(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            return clean.Length == 0 ? "catalog" : clean;
        }

        /// <summary>
        /// Plan H8: saves the selected drive (or folder) as one compressed catalog file that Search ("Import catalog")
        /// and the MCP server can open on this PC or another. About 13 bytes per file; nothing on the drive is read.
        /// </summary>
        [RelayCommand]
        private async Task ExportCatalogAsync()
        {
            var drive = SelectedDrive;
            if (drive == null || _index is not { HasIndex: true })
            {
                Status = "Choose a drive first.";
                return;
            }

            var file = PickSaveFile(ExportName(drive.Path) + ".wfscatalog", "Winhance-FS catalog (*.wfscatalog)|*.wfscatalog");
            if (string.IsNullOrWhiteSpace(file))
            {
                return;
            }

            IsBusy = true;
            try
            {
                Status = $"Exporting the catalog of {drive.Path}…";
                var done = await _index.ExportCatalogAsync(drive.Path, file);
                Status = $"Exported {done.Catalog.Files:N0} files and {done.Catalog.Folders:N0} folders of {drive.Path} to {done.File} " +
                         $"({FileItemViewModel.FormatBytes(done.Bytes)}). Import it in Search → Catalogued drives, or give it to the MCP server.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                Status = $"The catalog could not be exported: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Plan H8: writes path, size, modified and kind of every file on the selected drive (or folder) to a CSV file,
        /// streamed; gzip-compressed when the name ends in .gz. Never one row per file in memory or in a web page.
        /// </summary>
        [RelayCommand]
        private async Task ExportCsvAsync()
        {
            var drive = SelectedDrive;
            if (drive == null || _index is not { HasIndex: true })
            {
                Status = "Choose a drive first.";
                return;
            }

            var file = PickSaveFile(ExportName(drive.Path) + ".csv.gz", "Compressed CSV (*.csv.gz)|*.csv.gz|CSV (*.csv)|*.csv");
            if (string.IsNullOrWhiteSpace(file))
            {
                return;
            }

            IsBusy = true;
            try
            {
                Status = $"Exporting the files of {drive.Path}…";
                var gzip = file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
                // Progress reports are posted asynchronously; one queued before the export finished must not
                // overwrite the final message.
                var progressGate = new object();
                var finished = false;
                var progress = new Progress<long>(n =>
                {
                    lock (progressGate)
                    {
                        if (!finished)
                        {
                            Status = $"Exporting the files of {drive.Path}… {n:N0} entries";
                        }
                    }
                });
                NexusCsvExport done;
                try
                {
                    done = await _index.ExportCsvAsync(drive.Path, file, gzip, progress);
                }
                finally
                {
                    lock (progressGate)
                    {
                        finished = true;
                    }
                }

                Status = $"Exported {done.Rows:N0} files of {drive.Path} to {done.File} ({FileItemViewModel.FormatBytes(done.Bytes)}).";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                Status = $"The list could not be exported: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>The name search that lists the files of these types: <c>ext:jpg;png</c>, largest first.</summary>
        internal static string? QueryFor(IEnumerable<AtlasType> types)
        {
            var exts = types.Select(t => t.Extension).Where(e => e.Length > 0).Distinct().Take(60).ToList();
            return exts.Count == 0 ? null : "ext:" + string.Join(';', exts);
        }

        internal static string Csv(IEnumerable<AtlasType> types)
        {
            static string Cell(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            var sb = new StringBuilder("extension,kind,bytes,files,largest_bytes,largest_file,newest_utc\r\n");
            foreach (var t in types)
            {
                sb.Append(Cell(t.Extension)).Append(',').Append(Cell(t.Kind)).Append(',')
                    .Append(t.Type.Size.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(t.Type.Files.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(t.Type.Largest.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(Cell(t.LargestPath)).Append(',')
                    .Append(t.Type.NewestUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? string.Empty)
                    .Append("\r\n");
            }

            return sb.ToString();
        }

        private void FillTypes()
        {
            Types.Clear();
            if (SelectedDrive == null)
            {
                return;
            }

            foreach (var t in SelectedDrive.Types.Where(t => SelectedKind == null || t.Kind == SelectedKind.Kind))
            {
                Types.Add(t);
            }
        }
    }
}
