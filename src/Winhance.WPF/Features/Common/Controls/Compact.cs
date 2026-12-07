using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Winhance.WPF.Features.Common.Controls
{
    /// <summary>
    /// Plan C4: on a short window (high display scaling, small laptop screens) secondary lines step aside so lists keep
    /// their room. <c>Compact.HideBelowHeight="560"</c> collapses an element while the page it is on (its nearest
    /// UserControl) is shorter than that many pixels, and shows it again when the page grows.
    /// </summary>
    public static class Compact
    {
        public static readonly DependencyProperty HideBelowHeightProperty = DependencyProperty.RegisterAttached(
            "HideBelowHeight", typeof(double), typeof(Compact), new PropertyMetadata(0.0, OnChanged));

        /// <summary>Collapses the element while its page is narrower than this many pixels.</summary>
        public static readonly DependencyProperty HideBelowWidthProperty = DependencyProperty.RegisterAttached(
            "HideBelowWidth", typeof(double), typeof(Compact), new PropertyMetadata(0.0, OnChanged));

        private static readonly DependencyProperty PageProperty = DependencyProperty.RegisterAttached(
            "Page", typeof(FrameworkElement), typeof(Compact), new PropertyMetadata(null));

        public static double GetHideBelowHeight(DependencyObject d) => (double)d.GetValue(HideBelowHeightProperty);

        public static void SetHideBelowHeight(DependencyObject d, double value) => d.SetValue(HideBelowHeightProperty, value);

        public static double GetHideBelowWidth(DependencyObject d) => (double)d.GetValue(HideBelowWidthProperty);

        public static void SetHideBelowWidth(DependencyObject d, double value) => d.SetValue(HideBelowWidthProperty, value);

        /// <summary>Whether a page of this height hides an element with this threshold.</summary>
        public static bool Hides(double pageHeight, double threshold) => threshold > 0 && pageHeight > 0 && pageHeight < threshold;

        private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement fe)
            {
                fe.Loaded -= OnLoaded;
                fe.Loaded += OnLoaded;
                if (fe.IsLoaded)
                {
                    OnLoaded(fe, new RoutedEventArgs());
                }
            }
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            var fe = (FrameworkElement)sender;
            if (fe.GetValue(PageProperty) is FrameworkElement)
            {
                return;
            }

            FrameworkElement? page = null;
            for (var p = VisualTreeHelper.GetParent(fe); p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is UserControl uc)
                {
                    page = uc;
                    break;
                }
            }

            if (page == null)
            {
                return;
            }

            fe.SetValue(PageProperty, page);
            void Apply() => fe.Visibility = Hides(page.ActualHeight, GetHideBelowHeight(fe)) || Hides(page.ActualWidth, GetHideBelowWidth(fe))
                ? Visibility.Collapsed : Visibility.Visible;
            page.SizeChanged += (_, _) => Apply();
            Apply();
        }
    }
}
