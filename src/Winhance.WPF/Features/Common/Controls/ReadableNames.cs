using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace Winhance.WPF.Features.Common.Controls
{
    /// <summary>
    /// Plan C3: a screen reader reads a list row by its name. A row whose data has no name reads out its .NET type
    /// ("Winhance.WPF...FileItemViewModel"). <see cref="Register"/> gives every list row, tree row and combo-box item
    /// in the app a readable name from its data (its <c>AccessibleName</c>, its own <c>ToString</c>, or its name,
    /// title, label, text or path), unless the row already has one.
    /// </summary>
    public static class ReadableNames
    {
        private static readonly string[] Candidates = { "AccessibleName", "DisplayName", "Name", "Title", "Label", "Header", "Text", "Category", "Path", "FullPath", "Description" };
        private static readonly ConcurrentDictionary<Type, Func<object, string?>> Readers = new();
        private static bool _registered;

        /// <summary>Call once at start-up (on the UI thread).</summary>
        public static void Register()
        {
            if (_registered)
            {
                return;
            }

            _registered = true;
            // Not Loaded: WPF raises Loaded only on elements with a handler of their own. Every row is sized on its
            // first layout, so SizeChanged reaches each one (a recycled row keeps its binding to the new data).
            EventManager.RegisterClassHandler(typeof(ListBoxItem), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnShown));
            EventManager.RegisterClassHandler(typeof(TreeViewItem), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnShown));
            EventManager.RegisterClassHandler(typeof(ContentPresenter), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnItemShown));
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Primitives.ButtonBase), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnButtonShown));
            EventManager.RegisterClassHandler(typeof(ComboBox), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnFieldShown));
            EventManager.RegisterClassHandler(typeof(TextBox), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnFieldShown));
            EventManager.RegisterClassHandler(typeof(UserControl), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnSectionShown));
            EventManager.RegisterClassHandler(typeof(ItemsControl), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(OnListShown));
        }

        private static void OnShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is not FrameworkElement item || !HasNoName(item))
            {
                return;
            }

            // Only rows made for data items (not items written in XAML, whose DataContext is the page).
            var data = item is HeaderedItemsControl h ? h.Header : (item as ContentControl)?.Content;
            if (data is null or UIElement or string || !ReferenceEquals(item.DataContext, data))
            {
                return;
            }

            // Bound to the row's data, so a recycled row is renamed with its new data.
            item.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
        }

        // Rows of a plain ItemsControl: their container is a ContentPresenter.
        private static void OnItemShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is ContentPresenter cp && HasNoName(cp)
                && cp.Content is { } data && data is not (UIElement or string) && ReferenceEquals(cp.DataContext, data)
                && ItemsControl.ItemsControlFromItemContainer(cp) != null)
            {
                cp.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
            }
        }

        // Icon-only buttons are named by their tooltip; a bare check box in a row by the row's data.
        private static void OnButtonShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Primitives.ButtonBase b || !HasNoName(b)
                || b.Content is string { Length: > 0 } || b.Content is TextBlock || b is System.Windows.Controls.Primitives.RepeatButton)
            {
                return;
            }

            if (b.ToolTip is string or TextBlock)
            {
                b.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(FrameworkElement.ToolTip)) { Source = b, Converter = TipConverter.Instance });
            }
            else if (b.Content is null or string or System.Windows.Media.Visual && b.DataContext is { } data && data is not string && IsRowData(b, data))
            {
                b.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
            }
        }

        // A page section that is itself an item of a list (Optimize and Customize list their sections as views).
        private static void OnSectionShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is UserControl uc && HasNoName(uc)
                && ItemsControl.ItemsControlFromItemContainer(uc) != null && uc.DataContext is { } data && NameOf(data).Length > 0)
            {
                uc.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
            }
        }

        // A plain list (not a selectable one) with no name is named after what it shows, such as a section's settings.
        private static void OnListShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is ItemsControl list and not System.Windows.Controls.Primitives.Selector and not TreeView and not System.Windows.Controls.Primitives.MenuBase
                && list.GetType() == typeof(ItemsControl) && HasNoName(list)
                && list.DataContext is { } data && data is not string && NameOf(data).Length > 0)
            {
                list.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
            }
        }

        // A field in a list row with no name of its own is named after the row ("Xbox Live Game Save, combo box").
        private static void OnFieldShown(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement f && HasNoName(f)
                && f.TemplatedParent is not ComboBox && f.DataContext is { } data && data is not string && IsRowData(f, data))
            {
                f.SetBinding(AutomationProperties.NameProperty, new Binding { Converter = NameConverter.Instance });
            }
        }

        // The element's data is a row's, not its page's: the nearest page (UserControl or Page) above it has other data.
        private static bool IsRowData(DependencyObject d, object data)
        {
            for (var p = System.Windows.Media.VisualTreeHelper.GetParent(d); p != null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
            {
                if (p is UserControl or Page or Window)
                {
                    return !ReferenceEquals(((FrameworkElement)p).DataContext, data) && NameOf(data).Length > 0;
                }
            }

            return false;
        }

        // No name from anywhere: not set on the element, nor by its template or a style (those are not "local" values).
        private static bool HasNoName(DependencyObject d) =>
            DependencyPropertyHelper.GetValueSource(d, AutomationProperties.NameProperty).BaseValueSource == BaseValueSource.Default;

        /// <summary>The readable name of a row's data; empty when it has none (the reader then reads its content).</summary>
        public static string NameOf(object? data)
        {
            if (data is null)
            {
                return string.Empty;
            }

            if (data is string s)
            {
                return s;
            }

            return Readers.GetOrAdd(data.GetType(), Reader)(data) ?? string.Empty;
        }

        private static Func<object, string?> Reader(Type type)
        {
            foreach (var name in Candidates)
            {
                var p = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.GetIndexParameters().Length == 0 && (p.PropertyType == typeof(string) || name == "AccessibleName"))
                {
                    if (name == "AccessibleName" || !OverridesToString(type))
                    {
                        return o => p.GetValue(o)?.ToString();
                    }
                }
            }

            if (OverridesToString(type))
            {
                return o => o.ToString();
            }

            // Last resort: the first text the row has.
            var texts = Array.FindAll(type.GetProperties(BindingFlags.Public | BindingFlags.Instance), p => p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0);
            return o =>
            {
                foreach (var p in texts)
                {
                    if (p.GetValue(o) is string { Length: > 0 } t)
                    {
                        return t;
                    }
                }

                return null;
            };
        }

        // Records and classes with their own ToString read well; the default one returns the type name.
        private static bool OverridesToString(Type type)
        {
            var m = type.GetMethod(nameof(ToString), Type.EmptyTypes);
            return m != null && m.DeclaringType != typeof(object) && m.DeclaringType != typeof(ValueType)
                && !type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
                && !IsRecord(type);
        }

        private static bool IsRecord(Type type) => type.GetMethod("<Clone>$") != null;

        private sealed class TipConverter : IValueConverter
        {
            public static readonly TipConverter Instance = new();

            public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
                value switch { string t => t, TextBlock tb => tb.Text, _ => string.Empty };

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
        }

        private sealed class NameConverter : IValueConverter
        {
            public static readonly NameConverter Instance = new();

            public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => NameOf(value);

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
        }
    }
}
