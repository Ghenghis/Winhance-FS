using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// 2.0 (plan C6): shows text parts in a TextBlock with the matched words marked (bold on a marker colour), so a
    /// result shows why it matched.
    /// </summary>
    public static class HighlightText
    {
        public static readonly DependencyProperty PartsProperty = DependencyProperty.RegisterAttached(
            "Parts",
            typeof(IReadOnlyList<TextPart>),
            typeof(HighlightText),
            new PropertyMetadata(null, OnPartsChanged));

        /// <summary>A marker colour that reads on light, dark and selected (accent) rows.</summary>
        private static readonly Brush Marker = Frozen(Color.FromArgb(0x66, 0xFF, 0xC8, 0x2E));

        public static IReadOnlyList<TextPart>? GetParts(DependencyObject element) => (IReadOnlyList<TextPart>?)element.GetValue(PartsProperty);

        public static void SetParts(DependencyObject element, IReadOnlyList<TextPart>? value) => element.SetValue(PartsProperty, value);

        private static void OnPartsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock block)
            {
                return;
            }

            block.Inlines.Clear();
            if (e.NewValue is not IReadOnlyList<TextPart> parts)
            {
                return;
            }

            foreach (var part in parts)
            {
                var run = new Run(part.Text);
                if (part.IsMatch)
                {
                    run.FontWeight = FontWeights.Bold;
                    run.Background = Marker;
                }

                block.Inlines.Add(run);
            }
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
