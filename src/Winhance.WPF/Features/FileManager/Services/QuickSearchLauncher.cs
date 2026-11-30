using System;
using Winhance.WPF.Features.FileManager.ViewModels;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Services
{
    /// <summary>
    /// Owns the one quick-search window: the global hotkey toggles it, and a saved search in Quick Access opens it
    /// with its query. The window is created on first use and reused (Esc only hides it); after Alt+F4 closes it, the
    /// next use creates a new one.
    /// </summary>
    public static class QuickSearchLauncher
    {
        private static Func<QuickSearchWindow>? _create;
        private static QuickSearchWindow? _window;

        /// <summary>Sets how the window is created (the app does this at start-up).</summary>
        public static void Configure(Func<QuickSearchWindow> create) => _create = create;

        /// <summary>Hides the window when it is shown, shows it otherwise.</summary>
        public static void Toggle()
        {
            var window = Window();
            if (window == null)
            {
                return;
            }

            if (window.IsVisible)
            {
                window.Hide();
            }
            else
            {
                window.ShowAndFocus();
            }
        }

        /// <summary>Shows the window with <paramref name="query"/> in its box (results follow as usual).</summary>
        public static void Show(string query)
        {
            var window = Window();
            if (window == null)
            {
                return;
            }

            if (window.DataContext is QuickSearchViewModel vm)
            {
                vm.Query = query;
            }

            window.ShowAndFocus();
        }

        /// <summary>Closes the window (at exit).</summary>
        public static void Close()
        {
            _window?.Close();
            _window = null;
        }

        private static QuickSearchWindow? Window()
        {
            if (_window == null && _create != null)
            {
                var window = _create();
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_window, window))
                    {
                        _window = null;
                    }
                };
                _window = window;
            }

            return _window;
        }
    }
}
