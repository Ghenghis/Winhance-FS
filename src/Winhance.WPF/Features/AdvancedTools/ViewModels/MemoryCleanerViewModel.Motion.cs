using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>
/// Colour and motion for the Memory Cleaner (plan C15): the memory bar is live (its segments glide to new sizes at
/// each refresh and grow in when the map is redrawn), long operations show a progress bar, lists show memory as bars.
/// </summary>
public partial class MemoryCleanerViewModel
{
    private static readonly string[] SegmentNames = { "In use", "Modified", "Standby (cache)", "Free" };

    private static readonly Brush[] SegmentFills =
    {
        Gradient("#3B82F6", "#6366F1"),
        Gradient("#F59E0B", "#F97316"),
        Gradient("#14B8A6", "#22D3EE"),
        Gradient("#94A3B8", "#CBD5E1"),
    };

    /// <summary>The memory bar: in use, modified, standby, free. Same objects between refreshes, so sizes glide.</summary>
    public ObservableCollection<BarSegment> Segments { get; } = new();

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _showProgress;

    [ObservableProperty]
    private bool _progressIndeterminate;

    /// <summary>Reads the memory now and draws the bar again (it grows in).</summary>
    [RelayCommand]
    public void RefreshMemoryMap()
    {
        Segments.Clear();
        RefreshSnapshot();
        UpdateSegments();
    }

    private void UpdateSegments()
    {
        var shares = BarShares;
        var texts = new[] { InUseText, ModifiedText, StandbyText, FreeText };
        if (Segments.Count != shares.Length)
        {
            Segments.Clear();
            for (var i = 0; i < shares.Length; i++)
            {
                Segments.Add(new BarSegment(SegmentNames[i], SegmentFills[i]) { Share = shares[i], Text = $"{SegmentNames[i]}: {texts[i]}" });
            }

            return;
        }

        for (var i = 0; i < shares.Length; i++)
        {
            Segments[i].Share = shares[i];
            Segments[i].Text = $"{SegmentNames[i]}: {texts[i]}";
        }
    }

    private void StartProgress(int total)
    {
        ProgressIndeterminate = total <= 0;
        ProgressValue = 0;
        ShowProgress = true;
    }

    private void StepProgress(int done, int total)
    {
        if (total > 0)
        {
            ProgressValue = 100.0 * done / total;
        }
    }

    private void EndProgress()
    {
        ShowProgress = false;
        ProgressIndeterminate = false;
        ProgressValue = 0;
    }

    private static Brush Gradient(string from, string to)
    {
        var brush = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(from),
            (Color)ColorConverter.ConvertFromString(to),
            new Point(0, 0),
            new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>A memory bar as two star columns (filled share, rest): drawn without animation, cheap in long lists.</summary>
    public static (GridLength Fill, GridLength Remaining) Bar(double share)
    {
        share = double.IsNaN(share) ? 0 : System.Math.Clamp(share, 0, 1);
        return (new GridLength(share, GridUnitType.Star), new GridLength(1 - share, GridUnitType.Star));
    }
}

public partial class BarSegment : ObservableObject
{
    public BarSegment(string name, Brush fill)
    {
        Name = name;
        Fill = fill;
    }

    public string Name { get; }

    public Brush Fill { get; }

    [ObservableProperty]
    private double _share;

    [ObservableProperty]
    private string _text = string.Empty;

    /// <summary>What UI Automation reads for the part (its name and size).</summary>
    public override string ToString() => Text;
}
