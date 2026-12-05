using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Lays its children out side by side, each as wide as its <see cref="WeightProperty"/> share of the panel
    /// (the segments of a drive bar). Children with a share too small to see get no width.
    /// </summary>
    public sealed class ProportionPanel : Panel
    {
        public static readonly DependencyProperty WeightProperty = DependencyProperty.RegisterAttached(
            "Weight",
            typeof(double),
            typeof(ProportionPanel),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

        /// <summary>How much of the bar is drawn, 0 to 1: animated from 0 when the segments change, so the bar grows in.</summary>
        public static readonly DependencyProperty RevealProperty = DependencyProperty.Register(
            nameof(Reveal),
            typeof(double),
            typeof(ProportionPanel),
            new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsArrange));

        public double Reveal
        {
            get => (double)GetValue(RevealProperty);
            set => SetValue(RevealProperty, value);
        }

        public static double GetWeight(DependencyObject element) => (double)element.GetValue(WeightProperty);

        public static void SetWeight(DependencyObject element, double value) => element.SetValue(WeightProperty, value);

        /// <summary>The widths of the segments for the given weights in a panel of <paramref name="width"/>.</summary>
        internal static double[] Widths(double[] weights, double width)
        {
            var result = new double[weights.Length];
            var total = 0d;
            foreach (var w in weights)
            {
                total += Clean(w);
            }

            if (total <= 0 || double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
            {
                return result;
            }

            for (var i = 0; i < weights.Length; i++)
            {
                result[i] = width * Clean(weights[i]) / total;
            }

            return result;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
            var widths = Widths(Weights(), width);
            var height = 0d;
            for (var i = 0; i < InternalChildren.Count; i++)
            {
                var child = InternalChildren[i];
                child.Measure(new Size(widths[i], availableSize.Height));
                height = Math.Max(height, child.DesiredSize.Height);
            }

            return new Size(width, double.IsInfinity(availableSize.Height) ? height : Math.Min(height, availableSize.Height));
        }

        protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
        {
            base.OnVisualChildrenChanged(visualAdded, visualRemoved);
            Motion.Grow(this, RevealProperty);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var widths = Widths(Weights(), finalSize.Width * Math.Clamp(Reveal, 0, 1));
            var x = 0d;
            for (var i = 0; i < InternalChildren.Count; i++)
            {
                InternalChildren[i].Arrange(new Rect(x, 0, widths[i], finalSize.Height));
                x += widths[i];
            }

            return finalSize;
        }

        private static double Clean(double w) => double.IsNaN(w) || double.IsInfinity(w) || w < 0 ? 0 : w;

        private double[] Weights()
        {
            var weights = new double[InternalChildren.Count];
            for (var i = 0; i < weights.Length; i++)
            {
                weights[i] = GetWeight(InternalChildren[i]);
            }

            return weights;
        }
    }
}
