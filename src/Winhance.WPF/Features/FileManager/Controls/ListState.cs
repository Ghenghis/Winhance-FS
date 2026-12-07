using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MahApps.Metro.IconPacks;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Plan C5: what an empty list says, the same way on every page. Put it over the list (same grid cell); it hides
    /// while the list has rows. Otherwise it shows one of, in this order:
    /// working (a flowing bar and <see cref="BusyText"/>), needs Administrator (<see cref="AdminText"/>), an error
    /// (<see cref="ErrorText"/>), nothing found after a run (<see cref="NoneFoundText"/>), or the first-time hint
    /// (<see cref="EmptyText"/>). Screen readers hear each change (a polite live region).
    /// </summary>
    public sealed class ListState : Border
    {
        public static readonly DependencyProperty CountProperty = Register(nameof(Count), typeof(int), 0);

        public static readonly DependencyProperty IsBusyProperty = Register(nameof(IsBusy), typeof(bool), false);

        public static readonly DependencyProperty BusyTextProperty = Register(nameof(BusyText), typeof(string), "Working...");

        public static readonly DependencyProperty EmptyTextProperty = Register(nameof(EmptyText), typeof(string), string.Empty);

        public static readonly DependencyProperty NoneFoundTextProperty = Register(nameof(NoneFoundText), typeof(string), null);

        public static readonly DependencyProperty ErrorTextProperty = Register(nameof(ErrorText), typeof(string), null);

        public static readonly DependencyProperty AdminTextProperty = Register(nameof(AdminText), typeof(string), null);

        public static readonly DependencyProperty IsAdministratorProperty = Register(nameof(IsAdministrator), typeof(bool), true);

        public static readonly DependencyProperty IconProperty = Register(nameof(Icon), typeof(PackIconMaterialKind), PackIconMaterialKind.FileSearchOutline);

        private readonly PackIconMaterial _icon = new() { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly ProgressBar _bar = new() { IsIndeterminate = true, Width = 240, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 6) };
        private readonly TextBlock _text = new() { FontSize = 15, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 560 };

        // Set when a run that this list showed has ended, so an empty list then means "none found".
        private bool _ran;

        // The list it covers is short (a small window): the text only, no icon.
        private bool _short;

        public ListState()
        {
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            IsHitTestVisible = false;
            _icon.SetResourceReference(Control.ForegroundProperty, "SubTextColor");
            _text.SetResourceReference(TextBlock.ForegroundProperty, "SubTextColor");
            AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(this, "ListState");
            var panel = new StackPanel();
            panel.Children.Add(_icon);
            panel.Children.Add(_bar);
            panel.Children.Add(_text);
            Child = panel;
            Loaded += (_, _) =>
            {
                if (Parent is FrameworkElement area)
                {
                    area.SizeChanged += (_, e) =>
                    {
                        var isShort = e.NewSize.Height < 170;
                        if (isShort != _short)
                        {
                            _short = isShort;
                            Update();
                        }
                    };
                }
            };
            Update();
        }

        /// <summary>Gets or sets the list's row count; the overlay shows only at 0.</summary>
        public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }

        public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

        public string BusyText { get => (string)GetValue(BusyTextProperty); set => SetValue(BusyTextProperty, value); }

        public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

        public string? NoneFoundText { get => (string?)GetValue(NoneFoundTextProperty); set => SetValue(NoneFoundTextProperty, value); }

        public string? ErrorText { get => (string?)GetValue(ErrorTextProperty); set => SetValue(ErrorTextProperty, value); }

        /// <summary>Gets or sets what to say when this list needs Administrator rights and Winhance has none.</summary>
        public string? AdminText { get => (string?)GetValue(AdminTextProperty); set => SetValue(AdminTextProperty, value); }

        public bool IsAdministrator { get => (bool)GetValue(IsAdministratorProperty); set => SetValue(IsAdministratorProperty, value); }

        public PackIconMaterialKind Icon { get => (PackIconMaterialKind)GetValue(IconProperty); set => SetValue(IconProperty, value); }

        /// <summary>Gets the state shown now (for tests and UI checks): Hidden, Busy, Admin, Error, NoneFound or Empty.</summary>
        public string State { get; private set; } = "Empty";

        /// <summary>Gets the text shown now.</summary>
        public string Text => _text.Text;

        private static DependencyProperty Register(string name, System.Type type, object? value) =>
            DependencyProperty.Register(name, type, typeof(ListState), new PropertyMetadata(value, OnChanged));

        private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var s = (ListState)d;
            if (e.Property == IsBusyProperty && e.OldValue is true && e.NewValue is false && s.IsVisible)
            {
                s._ran = true;
            }

            s.Update();
        }

        private void Update()
        {
            if (Count > 0)
            {
                State = "Hidden";
                Visibility = Visibility.Collapsed;
                return;
            }

            Visibility = Visibility.Visible;
            var (state, icon, text) =
                IsBusy ? ("Busy", (PackIconMaterialKind?)null, BusyText)
                : !IsAdministrator && !string.IsNullOrEmpty(AdminText) ? ("Admin", PackIconMaterialKind.ShieldAccountOutline, AdminText)
                : !string.IsNullOrEmpty(ErrorText) ? ("Error", PackIconMaterialKind.AlertCircleOutline, ErrorText)
                : _ran && !string.IsNullOrEmpty(NoneFoundText) ? ("NoneFound", PackIconMaterialKind.CheckCircleOutline, NoneFoundText)
                : ("Empty", Icon, EmptyText);
            State = state;
            _icon.Visibility = icon == null || _short ? Visibility.Collapsed : Visibility.Visible;
            _text.Margin = new Thickness(0, _short ? 0 : 12, 0, 0); // plan C4: a short list area keeps the whole text
            if (icon is { } kind)
            {
                _icon.Kind = kind;
            }

            _bar.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
            _text.Text = text ?? string.Empty;
            var changed = AutomationProperties.GetName(this) != _text.Text;
            AutomationProperties.SetName(this, _text.Text);
            if (changed && IsVisible)
            {
                Winhance.WPF.Features.Common.Controls.LiveText.Announce(_text);
            }
        }
    }
}
