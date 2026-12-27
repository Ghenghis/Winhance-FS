using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Winhance.PageCheck;

/// <summary>Finds what a person would trip over in a page that has been laid out.</summary>
internal static class PageInspector
{
    /// <summary>Normal text needs 4.5:1, large or bold text 3:1 (WCAG 2.2, 1.4.3).</summary>
    private const double Readable = 4.5;
    private const double ReadableLarge = 3.0;

    /// <summary>The smallest target a pointer can hit reliably (WCAG 2.2, 2.5.8).</summary>
    private const double SmallestTarget = 24;

    public static IEnumerable<string> Inspect(FrameworkElement root, Color windowBackground)
    {
        var texts = new List<(TextBlock Block, Rect Bounds)>();
        foreach (var element in Visible(root))
        {
            if (element is TextBlock { Text.Length: > 0 } text)
            {
                texts.Add((text, SeenIn(root, text)));
                foreach (var problem in InspectText(text, windowBackground))
                {
                    yield return problem;
                }
            }

            if (element is ButtonBase or TextBoxBase or ComboBox or PasswordBox or Slider or ItemsControl { IsTabStop: true, Focusable: true } && element.TemplatedParent is not Control)
            {
                foreach (var problem in InspectControl((Control)element, root))
                {
                    yield return problem;
                }
            }

            if (element is ScrollViewer { ComputedHorizontalScrollBarVisibility: Visibility.Visible } wide)
            {
                yield return $"scrolls sideways by {wide.ScrollableWidth:0} px";
            }
        }

        for (var i = 0; i < texts.Count; i++)
        {
            for (var j = i + 1; j < texts.Count; j++)
            {
                var both = Rect.Intersect(texts[i].Bounds, texts[j].Bounds);
                if (!both.IsEmpty && both.Width > 2 && both.Height > 4)
                {
                    yield return $"text on top of text: '{Short(texts[i].Block.Text)}' and '{Short(texts[j].Block.Text)}'";
                }
            }
        }
    }

    /// <summary>How far the page scrolls down below what fits.</summary>
    public static double Below(DependencyObject root) =>
        Visible(root).OfType<ScrollViewer>().Select(s => s.ScrollableHeight).DefaultIfEmpty(0).Max();

    private static IEnumerable<string> InspectText(TextBlock text, Color windowBackground)
    {
        if (text.Text.StartsWith("[FM", StringComparison.Ordinal) || text.Text.Contains("{0", StringComparison.Ordinal))
        {
            yield return $"text missing from en.json, or not filled in: {Short(text.Text)}";
        }

        if (new[] { "Winhance.WPF.", "Winhance.Core.", "Winhance.Infrastructure.", "System." }.Any(n => text.Text.StartsWith(n, StringComparison.Ordinal)))
        {
            yield return $"a type name instead of a text: {Short(text.Text)}";
        }

        if (LayoutInformation.GetLayoutClip(text) is { } clip && (clip.Bounds.Width + 1 < text.ActualWidth || clip.Bounds.Height + 1 < text.ActualHeight))
        {
            yield return $"cut off: '{Short(text.Text)}'";
        }
        else if (text.TextTrimming != TextTrimming.None && text.TextWrapping == TextWrapping.NoWrap && WidthOf(text) > text.ActualWidth + 1 && !HasToolTip(text) && !IsInDropDown(text))
        {
            yield return $"shortened with no way to read the rest: '{Short(text.Text)}'";
        }

        if (text.IsEnabled && text.Foreground is SolidColorBrush ink)
        {
            var paper = BackgroundOf(text, windowBackground);
            var ratio = Contrast(Over(WithOpacity(ink), paper), paper);
            var large = text.FontSize >= 24 || (text.FontSize >= 18.5 && text.FontWeight >= FontWeights.Bold);
            if (ratio < (large ? ReadableLarge : Readable))
            {
                yield return $"hard to read, {ratio:0.0}:1 ({Over(WithOpacity(ink), paper)} on {paper}): '{Short(text.Text)}'";
            }
        }
    }

    private static IEnumerable<string> InspectControl(Control control, Visual root)
    {
        var name = UIElementAutomationPeer.CreatePeerForElement(control)?.GetName() ?? string.Empty;
        var what = $"{control.GetType().Name} '{Short(name)}'";
        if (string.IsNullOrWhiteSpace(name))
        {
            yield return $"a {control.GetType().Name} {(control.Name.Length > 0 ? control.Name + " " : string.Empty)}at {BoundsIn(root, control).TopLeft} has no name for a screen reader";
        }
        else if (name.Contains("Winhance.", StringComparison.Ordinal) || name.StartsWith("[FM", StringComparison.Ordinal))
        {
            yield return $"{what} reads a type or key name";
        }

        if (control is ButtonBase or TextBoxBase or ComboBox)
        {
            if (!control.IsTabStop || !control.Focusable)
            {
                yield return $"{what} cannot be reached with the keyboard";
            }

            // A radio button or check box counts with its label, which is part of it.
            if (control.ActualHeight < SmallestTarget && control is not ToggleButton)
            {
                yield return $"{what} is only {control.ActualHeight:0} px high";
            }
        }
    }

    private static IEnumerable<FrameworkElement> Visible(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: 0 })
        {
            yield break;
        }

        if (root is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } element)
        {
            yield return element;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in Visible(VisualTreeHelper.GetChild(root, i)))
            {
                yield return child;
            }
        }
    }

    private static Rect BoundsIn(Visual root, FrameworkElement element) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    /// <summary>The part of a text that is painted: what holds it may cut it.</summary>
    private static Rect SeenIn(Visual root, TextBlock text)
    {
        var seen = BoundsIn(root, text);
        for (DependencyObject? at = text; at is FrameworkElement element; at = VisualTreeHelper.GetParent(at))
        {
            if (LayoutInformation.GetLayoutClip(element) is { } clip)
            {
                seen.Intersect(element.TransformToAncestor(root).TransformBounds(clip.Bounds));
            }

            if (ReferenceEquals(at, root))
            {
                break;
            }
        }

        return seen;
    }

    /// <summary>A drop-down shows a long choice whole in its list.</summary>
    private static bool IsInDropDown(DependencyObject? element)
    {
        while (element is not (null or ComboBox))
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element != null;
    }

    private static double WidthOf(TextBlock text)
    {
        var probe = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontStyle = text.FontStyle, FontWeight = text.FontWeight, FontStretch = text.FontStretch };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static bool HasToolTip(DependencyObject? element)
    {
        for (; element != null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { ToolTip: not null })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>What is painted behind an element: every see-through layer over the first solid one.</summary>
    private static Color BackgroundOf(DependencyObject element, Color window)
    {
        var layers = new Stack<Color>();
        for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            var brush = parent switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                _ => null,
            };
            if (brush is SolidColorBrush solid && WithOpacity(solid) is { A: > 0 } color)
            {
                layers.Push(color);
                if (color.A == 255)
                {
                    break;
                }
            }
        }

        var paper = window;
        while (layers.TryPop(out var layer))
        {
            paper = Over(layer, paper);
        }

        return paper;
    }

    private static Color WithOpacity(SolidColorBrush brush) =>
        Color.FromArgb((byte)(brush.Color.A * brush.Opacity), brush.Color.R, brush.Color.G, brush.Color.B);

    private static Color Over(Color top, Color below)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(((a * top.A) + (b * (255 - top.A))) / 255.0);
        return Color.FromRgb(Mix(top.R, below.R), Mix(top.G, below.G), Mix(top.B, below.B));
    }

    private static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a) + 0.05, Luminance(b) + 0.05);
        return Math.Max(x, y) / Math.Min(x, y);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private static string Short(string text) => text.Length <= 70 ? text : text[..67] + "...";
}
