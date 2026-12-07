using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Winhance.WPF.Features.Common.Controls
{
    /// <summary>
    /// Plan C3: status lines a screen reader reads out when they change ("Found 3 duplicates", "Indexed 21 items").
    /// <c>LiveText.IsPolite="True"</c> on a TextBlock marks it a polite live region and tells the reader each time
    /// its text changes (WPF does not do the second part by itself). Polite: it waits until the reader is quiet.
    /// </summary>
    public static class LiveText
    {
        public static readonly DependencyProperty IsPoliteProperty = DependencyProperty.RegisterAttached(
            "IsPolite", typeof(bool), typeof(LiveText), new PropertyMetadata(false, OnChanged));

        private static readonly DependencyPropertyDescriptor TextDescriptor =
            DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

        public static bool GetIsPolite(DependencyObject d) => (bool)d.GetValue(IsPoliteProperty);

        public static void SetIsPolite(DependencyObject d, bool value) => d.SetValue(IsPoliteProperty, value);

        /// <summary>Tells a screen reader that an element's text changed (for elements that are live regions).</summary>
        public static void Announce(UIElement element)
        {
            if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            {
                return;
            }

            var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock text)
            {
                return;
            }

            if (e.NewValue is true)
            {
                AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
                TextDescriptor.AddValueChanged(text, OnTextChanged);
            }
            else
            {
                TextDescriptor.RemoveValueChanged(text, OnTextChanged);
            }
        }

        private static void OnTextChanged(object? sender, EventArgs e)
        {
            if (sender is TextBlock { IsVisible: true } text && !string.IsNullOrWhiteSpace(text.Text))
            {
                Announce(text);
            }
        }
    }
}
