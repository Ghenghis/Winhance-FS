using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Winhance.WPF.Features.Common.Behaviors;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Plan C14: shows the page of the current tab, building each page only the first time it is shown. Switching back
    /// to a tab shows its page as it was (scroll position, typed text) instead of building it again, which froze the
    /// window for 100-250 ms on every switch. Pages are found by their DataTemplates in this host's resources.
    /// </summary>
    public sealed class CachedViewHost : Grid
    {
        public static readonly DependencyProperty CurrentProperty = DependencyProperty.Register(
            nameof(Current), typeof(object), typeof(CachedViewHost), new PropertyMetadata(null, (d, _) => ((CachedViewHost)d).Show()));

        private readonly Dictionary<object, ContentPresenter> _pages = new(ReferenceEqualityComparer.Instance);

        /// <summary>Gets or sets the view model whose page is shown.</summary>
        public object? Current
        {
            get => GetValue(CurrentProperty);
            set => SetValue(CurrentProperty, value);
        }

        /// <summary>Gets the number of pages built so far (for tests).</summary>
        public int Built => _pages.Count;

        /// <summary>
        /// Screen readers and UI Automation see only the page on screen. WPF would otherwise list every kept page
        /// (marked off-screen), which clutters what a reader can move through and slows every lookup.
        /// </summary>
        protected override AutomationPeer OnCreateAutomationPeer() => new HostPeer(this);

        private void Show()
        {
            var current = Current;
            if (current != null && !_pages.ContainsKey(current))
            {
                var page = new ContentPresenter { Content = current, Visibility = Visibility.Collapsed };
                MotionBehaviors.SetSlideInWhenShown(page, true); // the same fade and slide as before
                _pages[current] = page;
                Children.Add(page);
            }

            foreach (var (model, page) in _pages)
            {
                page.Visibility = ReferenceEquals(model, current) ? Visibility.Visible : Visibility.Collapsed;
            }

            (UIElementAutomationPeer.FromElement(this) as HostPeer)?.ResetChildrenCache();
        }

        private sealed class HostPeer : FrameworkElementAutomationPeer
        {
            public HostPeer(CachedViewHost owner)
                : base(owner)
            {
            }

            protected override bool IsControlElementCore() => false;

            protected override bool IsContentElementCore() => false;

            protected override List<AutomationPeer>? GetChildrenCore()
            {
                var shown = ((CachedViewHost)Owner).Children.OfType<FrameworkElement>().FirstOrDefault(c => c.Visibility == Visibility.Visible);
                return shown == null ? null : new FrameworkElementAutomationPeer(shown).GetChildren();
            }
        }
    }
}
