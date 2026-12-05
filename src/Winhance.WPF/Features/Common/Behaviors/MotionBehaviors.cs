using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Winhance.WPF.Features.Common.Behaviors
{
    /// <summary>
    /// App-wide motion (plan C15), set from styles and views. Every effect is short and eased, and is skipped when
    /// Windows' "Animation effects" are off.
    /// </summary>
    public static class MotionBehaviors
    {
        /// <summary>Progress grows smoothly from its old value to its new one instead of jumping.</summary>
        public static readonly DependencyProperty SmoothProgressProperty = DependencyProperty.RegisterAttached(
            "SmoothProgress", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false, OnSmoothProgressChanged));

        /// <summary>New content fades in and slides up a little (tabs, sections, pages).</summary>
        public static readonly DependencyProperty SlideInOnChangeProperty = DependencyProperty.RegisterAttached(
            "SlideInOnChange", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false, OnSlideInChanged));

        /// <summary>The element fades in and slides up a little each time it is shown (sections switched by visibility).</summary>
        public static readonly DependencyProperty SlideInWhenShownProperty = DependencyProperty.RegisterAttached(
            "SlideInWhenShown", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false, OnSlideInWhenShownChanged));

        public static bool GetSlideInWhenShown(DependencyObject d) => (bool)d.GetValue(SlideInWhenShownProperty);

        public static void SetSlideInWhenShown(DependencyObject d, bool value) => d.SetValue(SlideInWhenShownProperty, value);

        private static void OnSlideInWhenShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement element)
            {
                element.IsVisibleChanged -= Element_IsVisibleChanged;
                if ((bool)e.NewValue)
                {
                    element.IsVisibleChanged += Element_IsVisibleChanged;
                }
            }
        }

        private static void Element_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
            {
                SlideIn((FrameworkElement)sender);
            }
        }

        /// <summary>Gets or sets a value indicating whether motion runs (tests turn it off; Windows' setting decides otherwise).</summary>
        internal static Func<bool> Enabled { get; set; } = () => SystemParameters.ClientAreaAnimation;

        public static bool GetSmoothProgress(DependencyObject d) => (bool)d.GetValue(SmoothProgressProperty);

        public static void SetSmoothProgress(DependencyObject d, bool value) => d.SetValue(SmoothProgressProperty, value);

        public static bool GetSlideInOnChange(DependencyObject d) => (bool)d.GetValue(SlideInOnChangeProperty);

        public static void SetSlideInOnChange(DependencyObject d, bool value) => d.SetValue(SlideInOnChangeProperty, value);

        /// <summary>The horizontal scale the indicator starts from when progress moves from <paramref name="from"/> to <paramref name="to"/> (1 = no motion).</summary>
        internal static double StartScale(double from, double to, double minimum)
        {
            var a = from - minimum;
            var b = to - minimum;
            return b > 0 && a >= 0 && a < b ? a / b : 1;
        }

        private static void OnSmoothProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ProgressBar bar)
            {
                return;
            }

            bar.ValueChanged -= Bar_ValueChanged;
            if ((bool)e.NewValue)
            {
                bar.ValueChanged += Bar_ValueChanged;
            }
        }

        private static void Bar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            var bar = (ProgressBar)sender;
            if (bar.IsIndeterminate || !bar.IsVisible || bar.Template?.FindName("PART_Indicator", bar) is not FrameworkElement indicator)
            {
                return;
            }

            var start = StartScale(e.OldValue, e.NewValue, bar.Minimum);
            if (start >= 1 || !Enabled())
            {
                return;
            }

            var scale = indicator.RenderTransform as ScaleTransform;
            if (scale == null || scale.IsFrozen)
            {
                scale = new ScaleTransform(1, 1);
                indicator.RenderTransform = scale;
                indicator.RenderTransformOrigin = new Point(0, 0.5);
            }

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(start, 1, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
        }

        private static void OnSlideInChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement host)
            {
                return;
            }

            var property = host is ContentPresenter ? ContentPresenter.ContentProperty : ContentControl.ContentProperty;
            var descriptor = DependencyPropertyDescriptor.FromProperty(property, host.GetType());
            if (descriptor == null)
            {
                return;
            }

            EventHandler changed = (_, _) => SlideIn(host);
            if ((bool)e.NewValue)
            {
                host.Loaded += (_, _) => descriptor.AddValueChanged(host, changed);
                host.Unloaded += (_, _) => descriptor.RemoveValueChanged(host, changed);
                if (host.IsLoaded)
                {
                    descriptor.AddValueChanged(host, changed);
                }
            }
        }

        /// <summary>
        /// Set on a list row (in its style): the row fades in and settles into place when its list has just been
        /// filled or added to, one row after another. Rows that only scroll into view do not move.
        /// </summary>
        public static readonly DependencyProperty ArriveWithListProperty = DependencyProperty.RegisterAttached(
            "ArriveWithList", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false, OnArriveWithListChanged));

        private static readonly DependencyProperty RowsStateProperty = DependencyProperty.RegisterAttached(
            "RowsState", typeof(RowsState), typeof(MotionBehaviors), new PropertyMetadata(null));

        private static readonly DependencyProperty ArrivedAtProperty = DependencyProperty.RegisterAttached(
            "ArrivedAt", typeof(long), typeof(MotionBehaviors), new PropertyMetadata(0L));

        /// <summary>How long after its list changed a row still counts as arriving, in milliseconds.</summary>
        internal const int ArrivalWindow = 600;

        /// <summary>The pause between one arriving row and the next, in milliseconds.</summary>
        internal const int RowStagger = 16;

        /// <summary>Rows past this one arrive together with it.</summary>
        internal const int MaxStaggeredRows = 24;

        public static bool GetArriveWithList(DependencyObject d) => (bool)d.GetValue(ArriveWithListProperty);

        public static void SetArriveWithList(DependencyObject d, bool value) => d.SetValue(ArriveWithListProperty, value);

        /// <summary>
        /// The delay before a row starts to arrive, or -1 when it does not move: its list changed
        /// <paramref name="sinceChange"/> ms ago and it is row number <paramref name="order"/> of this batch.
        /// </summary>
        internal static int RowDelay(long sinceChange, int order)
        {
            if (sinceChange < 0 || sinceChange > ArrivalWindow || order < 0)
            {
                return -1;
            }

            return Math.Min(order, MaxStaggeredRows) * RowStagger;
        }

        private static void OnArriveWithListChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement row)
            {
                return;
            }

            row.Loaded -= Row_Loaded;
            row.DataContextChanged -= Row_DataContextChanged;
            if ((bool)e.NewValue)
            {
                // Loaded covers a new row; DataContextChanged covers a recycled row given another item.
                row.Loaded += Row_Loaded;
                row.DataContextChanged += Row_DataContextChanged;
            }
        }

        private static void Row_Loaded(object sender, RoutedEventArgs e) => Arrive((FrameworkElement)sender);

        private static void Row_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue != null && ((FrameworkElement)sender).IsLoaded)
            {
                Arrive((FrameworkElement)sender);
            }
        }

        private static void Arrive(FrameworkElement row)
        {
            if (ItemsControl.ItemsControlFromItemContainer(row) is not { } list)
            {
                return;
            }

            var now = Environment.TickCount64;
            if (list.GetValue(RowsStateProperty) is not RowsState state)
            {
                // First row seen in this list: from here on, remember when its items change.
                state = new RowsState { Changed = now };
                list.SetValue(RowsStateProperty, state);
                ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) => state.Changed = Environment.TickCount64;
            }

            if (now - (long)row.GetValue(ArrivedAtProperty) < 100)
            {
                return;
            }

            if (now - state.LastRow > 80)
            {
                state.Order = 0;
            }

            var delay = RowDelay(now - state.Changed, state.Order);
            if (delay < 0 || !Enabled())
            {
                return;
            }

            state.Order++;
            state.LastRow = now;
            row.SetValue(ArrivedAtProperty, now);

            // Held at the start for the delay, then eased in; afterwards the row is back on its own values.
            var wait = TimeSpan.FromMilliseconds(delay);
            var end = TimeSpan.FromMilliseconds(delay + 320);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimationUsingKeyFrames { Duration = end, FillBehavior = FillBehavior.Stop };
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(wait)));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(end), ease));
            var drop = new DoubleAnimationUsingKeyFrames { Duration = end, FillBehavior = FillBehavior.Stop };
            drop.KeyFrames.Add(new DiscreteDoubleKeyFrame(12, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            drop.KeyFrames.Add(new DiscreteDoubleKeyFrame(12, KeyTime.FromTimeSpan(wait)));
            drop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(end), ease));

            var shift = new TranslateTransform();
            row.RenderTransform = shift;
            row.BeginAnimation(UIElement.OpacityProperty, fade);
            shift.BeginAnimation(TranslateTransform.YProperty, drop);
        }

        private sealed class RowsState
        {
            public long Changed { get; set; }

            public long LastRow { get; set; }

            public int Order { get; set; }
        }

        private static void SlideIn(FrameworkElement host)
        {
            if (!Enabled() || !host.IsVisible)
            {
                return;
            }

            var shift = new TranslateTransform(0, 14);
            host.RenderTransform = shift;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var time = TimeSpan.FromMilliseconds(260);
            host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, time) { EasingFunction = ease });
        }
    }
}
