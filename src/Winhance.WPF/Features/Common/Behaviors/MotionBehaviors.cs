using System;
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
