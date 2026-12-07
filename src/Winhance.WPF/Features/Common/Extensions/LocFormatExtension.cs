using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;
using Winhance.WPF.Features.Common.Services;

namespace Winhance.WPF.Features.Common.Extensions
{
    /// <summary>
    /// Plan C9: a bound value placed in a localized sentence, for example
    /// <c>Text="{loc:LocFormat FM_Drive_Label, Path=Name}"</c> with <c>"FM_Drive_Label": "Drive {0}"</c> in the language
    /// file. It replaces <c>StringFormat='Drive {0}'</c>, which cannot be translated. The text follows a language change.
    /// </summary>
    [MarkupExtensionReturnType(typeof(string))]
    public class LocFormatExtension : MarkupExtension
    {
        public LocFormatExtension()
        {
        }

        public LocFormatExtension(string key)
        {
            Key = key;
        }

        /// <summary>Gets or sets the key of the format text in the language file.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>Gets or sets the path of the bound value (empty for the data item itself).</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>Gets or sets the key of the text shown when the value is empty (null).</summary>
        public string NullKey { get; set; } = string.Empty;

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var binding = new MultiBinding { Converter = FormatConverter.Instance, Mode = BindingMode.OneWay };
            binding.Bindings.Add(string.IsNullOrEmpty(Path) ? new Binding() : new Binding(Path));
            binding.Bindings.Add(new Binding($"[{Key}]") { Source = LocalizationManager.Instance, Mode = BindingMode.OneWay });
            if (!string.IsNullOrEmpty(NullKey))
            {
                binding.Bindings.Add(new Binding($"[{NullKey}]") { Source = LocalizationManager.Instance, Mode = BindingMode.OneWay });
            }
            return binding.ProvideValue(serviceProvider);
        }

        /// <summary>Formats the first value with the format text in the second.</summary>
        public sealed class FormatConverter : IMultiValueConverter
        {
            public static readonly FormatConverter Instance = new();

            public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
            {
                var format = values.Length > 1 ? values[1] as string : null;
                var value = values.Length > 0 ? values[0] : null;
                if ((value == null || value == System.Windows.DependencyProperty.UnsetValue) && values.Length > 2 && values[2] is string empty)
                {
                    return empty;
                }
                if (string.IsNullOrEmpty(format))
                {
                    return value?.ToString() ?? string.Empty;
                }

                try
                {
                    return string.Format(CultureInfo.CurrentCulture, format, value);
                }
                catch (FormatException)
                {
                    return value?.ToString() ?? string.Empty;
                }
            }

            public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }
    }
}
