using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Winhance.WPF.Features.Common.Behaviors;

namespace Winhance.WPF.Features.AdvancedTools.Controls
{
    /// <summary>
    /// Live memory bar (plan C15): each segment's width follows its share of the bar. A new segment grows in from zero;
    /// a share that changes (every refresh of the memory map) glides to its new width; a resize snaps. All motion is
    /// skipped when Windows' animation effects are off.
    /// </summary>
    public static class MemoryBarMotion
    {
        public static readonly DependencyProperty ShareProperty = DependencyProperty.RegisterAttached(
            "Share", typeof(double), typeof(MemoryBarMotion), new PropertyMetadata(0d, OnShareChanged));

        public static double GetShare(DependencyObject d) => (double)d.GetValue(ShareProperty);

        public static void SetShare(DependencyObject d, double value) => d.SetValue(ShareProperty, value);

        private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
            "Hooked", typeof(ItemsControl), typeof(MemoryBarMotion));

        private static void OnShareChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement segment)
            {
                return;
            }

            if (!segment.IsLoaded)
            {
                segment.Loaded -= Segment_Loaded;
                segment.Loaded += Segment_Loaded;
                return;
            }

            Resize(segment, animate: true, fromZero: false);
        }

        // A segment that appears grows in from nothing, and follows the bar's width from then on.
        private static void Segment_Loaded(object sender, RoutedEventArgs e)
        {
            var segment = (FrameworkElement)sender;
            segment.Loaded -= Segment_Loaded;
            if (FindBar(segment) is { } bar && segment.GetValue(HookedProperty) == null)
            {
                SizeChangedEventHandler resized = (_, _) => Resize(segment, animate: false, fromZero: false);
                bar.SizeChanged += resized;
                segment.SetValue(HookedProperty, bar);
                segment.Unloaded += (_, _) =>
                {
                    bar.SizeChanged -= resized;
                    segment.ClearValue(HookedProperty);
                };
            }

            Resize(segment, animate: true, fromZero: true);
        }

        private static void Resize(FrameworkElement segment, bool animate, bool fromZero)
        {
            if (FindBar(segment) is not { } bar || bar.ActualWidth <= 0)
            {
                return;
            }

            var target = Math.Max(0, GetShare(segment) * bar.ActualWidth);
            if (!animate || !MotionBehaviors.Enabled())
            {
                segment.BeginAnimation(FrameworkElement.WidthProperty, null);
                segment.Width = target;
                return;
            }

            var from = fromZero ? 0 : (double.IsNaN(segment.Width) ? segment.ActualWidth : segment.Width);
            var glide = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(fromZero ? 700 : 450))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            glide.Completed += (_, _) => segment.Width = target;
            segment.Width = target;
            segment.BeginAnimation(FrameworkElement.WidthProperty, glide);
        }

        private static ItemsControl? FindBar(DependencyObject start)
        {
            for (var node = VisualTreeHelper.GetParent(start); node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ItemsControl bar)
                {
                    return bar;
                }
            }

            return null;
        }
    }
}
