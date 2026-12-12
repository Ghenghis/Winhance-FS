using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>One piece of a file: where it lies on the volume and how long it is.</summary>
public sealed record FilePieceRow(int Number, long Offset, long Length)
{
    public string Text => string.Format(
        CultureInfo.CurrentCulture,
        DriveAtlasViewModel.T("FM_Pieces_Row", "Piece {0}: {1} at {2} into the volume"),
        Number,
        FileItemViewModel.FormatBytes(Length),
        FileItemViewModel.FormatBytes(Offset));

    public override string ToString() => Text;
}

/// <summary>
/// Physical view (plan H12, read-only): for one file, how many pieces it is in and a strip of the volume showing where
/// they lie. A hard disk reads a file in many pieces more slowly; an SSD does not care. Nothing is moved.
/// </summary>
public sealed partial class AtlasPiecesViewModel : ObservableObject
{
    /// <summary>Cells in the strip of the volume.</summary>
    public const int Cells = 160;

    private static readonly Brush PieceBrush = Frozen("#4C8DF6");

    private readonly IFileExtentReader? _reader;

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _hasMap;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_Pieces_Intro", "Choose a file to see where its pieces lie on the drive and how fragmented it is. Read-only.");

    [ObservableProperty]
    private IReadOnlyList<MeterPart> _strip = Array.Empty<MeterPart>();

    public AtlasPiecesViewModel(IFileExtentReader? reader)
    {
        _reader = reader;
    }

    public ObservableCollection<FilePieceRow> Pieces { get; } = new();

    /// <summary>Asks for a file (replaced in tests); null when nothing was chosen.</summary>
    internal Func<string?> PickFile { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true, Title = DriveAtlasViewModel.T("FM_Pieces_PickTitle", "Choose a file") };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (PickFile() is { } path)
        {
            FilePath = path;
            await ReadAsync();
        }
    }

    [RelayCommand]
    private async Task ReadAsync()
    {
        var path = FilePath.Trim().Trim('"');
        if (_reader == null || path.Length == 0)
        {
            Status = _reader == null
                ? DriveAtlasViewModel.T("FM_Pieces_NoService", "The physical view is not available.")
                : DriveAtlasViewModel.T("FM_Pieces_ChooseFirst", "Choose a file first.");
            return;
        }

        IsBusy = true;
        try
        {
            Show(await _reader.ReadAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            HasMap = false;
            Pieces.Clear();
            Strip = Array.Empty<MeterPart>();
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal void Show(FileExtentMap map)
    {
        Pieces.Clear();
        var number = 0;
        foreach (var (lcn, clusters) in Merged(map.Extents))
        {
            Pieces.Add(new FilePieceRow(++number, lcn * map.ClusterSize, clusters * map.ClusterSize));
        }

        Strip = StripOf(map, Cells);
        HasMap = true;
        Summary = map.Pieces switch
        {
            0 => DriveAtlasViewModel.T("FM_Pieces_None", "No pieces of its own"),
            1 => DriveAtlasViewModel.T("FM_Pieces_One", "In one piece: not fragmented"),
            var n => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Pieces_Many", "In {0} pieces: fragmented"), n),
        };
        Detail = string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_Pieces_Detail", "{0}; {1} run(s) as Windows lists them; clusters of {2}; {3}."),
            FileItemViewModel.FormatBytes(map.FileSize),
            map.Extents.Count,
            FileItemViewModel.FormatBytes(map.ClusterSize),
            map.FileSystem)
            + " " + (map.IsSsd switch
            {
                true => DriveAtlasViewModel.T("FM_Pieces_Ssd", "This drive is an SSD: pieces do not slow it, and it should not be defragmented."),
                false => DriveAtlasViewModel.T("FM_Pieces_Hdd", "This drive is a hard disk: a file in many pieces is read more slowly."),
                _ => string.Empty,
            });
        Status = map.Note ?? map.Path;
    }

    /// <summary>Runs that follow each other on the volume joined into pieces (holes left out): (start cluster, clusters).</summary>
    internal static IReadOnlyList<(long Lcn, long Clusters)> Merged(IReadOnlyList<FileExtent> extents)
    {
        var pieces = new List<(long Lcn, long Clusters)>();
        foreach (var e in extents.Where(e => e.Lcn >= 0 && e.Clusters > 0))
        {
            if (pieces.Count > 0 && pieces[^1].Lcn + pieces[^1].Clusters == e.Lcn)
            {
                pieces[^1] = (pieces[^1].Lcn, pieces[^1].Clusters + e.Clusters);
            }
            else
            {
                pieces.Add((e.Lcn, e.Clusters));
            }
        }

        return pieces;
    }

    /// <summary>The volume in <paramref name="cells"/> cells, a cell coloured where a piece lies, as runs of cells for a
    /// proportion panel (runs of the same state joined).</summary>
    internal static IReadOnlyList<MeterPart> StripOf(FileExtentMap map, int cells)
    {
        if (map.VolumeClusters <= 0 || cells <= 0)
        {
            return Array.Empty<MeterPart>();
        }

        var marked = new bool[cells];
        foreach (var (lcn, clusters) in Merged(map.Extents))
        {
            var first = (int)Math.Clamp(lcn * cells / map.VolumeClusters, 0, cells - 1);
            var last = (int)Math.Clamp((lcn + clusters - 1) * cells / map.VolumeClusters, 0, cells - 1);
            for (var c = first; c <= last; c++)
            {
                marked[c] = true;
            }
        }

        var parts = new List<MeterPart>();
        var start = 0;
        for (var c = 1; c <= cells; c++)
        {
            if (c == cells || marked[c] != marked[start])
            {
                var run = c - start;
                parts.Add(new MeterPart(
                    (double)run / cells,
                    marked[start] ? PieceBrush : Brushes.Transparent,
                    marked[start]
                        ? DriveAtlasViewModel.T("FM_Pieces_StripPiece", "part of the file")
                        : DriveAtlasViewModel.T("FM_Pieces_StripOther", "other data or free space")));
                start = c;
            }
        }

        return parts;
    }

    private static Brush Frozen(string color)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        b.Freeze();
        return b;
    }
}
