using System;
using System.Globalization;
using System.Windows.Data;

namespace Winhance.WPF.Features.FileManager.Converters
{
    /// <summary>
    /// Converts progress percentage to width.
    /// </summary>
    public class ProgressToWidthConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length >= 2 && values[0] is double progress && values[1] is double totalWidth)
            {
                return (progress / 100.0) * totalWidth;
            }
            return 0.0;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            var results = new object[targetTypes.Length];
            Array.Fill(results, Binding.DoNothing);
            return results;
        }
    }

    /// <summary>
    /// A share of a height, at most a cap: with the parameter "0.25;220" a panel gets a quarter of the page's height and
    /// never more than 220. Panels stacked above a list share the page this way, so the list keeps room in a small window.
    /// </summary>
    public class ShareOfHeightConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var parts = (parameter as string ?? "1").Split(';');
            var share = double.Parse(parts[0], CultureInfo.InvariantCulture);
            var cap = parts.Length > 1 ? double.Parse(parts[1], CultureInfo.InvariantCulture) : double.PositiveInfinity;
            return value is double height && height > 0 && !double.IsInfinity(height) ? Math.Min(cap, height * share) : cap;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
