using System;

namespace Winhance.WPF.Features.Common.Resources.Theme
{
    public interface IThemeManager : IDisposable
    {
        bool IsDarkTheme { get; set; }
        void ToggleTheme();
        void ApplyTheme();
        void LoadThemePreference();

        /// <summary>Gets a value indicating whether the theme follows Windows (no theme picked in Winhance).</summary>
        bool FollowsWindows { get; }

        /// <summary>Follows the Windows light or dark setting again, now and whenever it changes (plan C10).</summary>
        void FollowWindows();

        /// <summary>Gets the colour scheme in use (2.1).</summary>
        AccentScheme Scheme { get; }

        /// <summary>Uses the colour scheme <paramref name="schemeId"/> now and after a restart; unknown ids give Classic.</summary>
        void SetScheme(string schemeId);

        /// <summary>Gets how strongly the areas are coloured (2.3.2: Stock, Dark or Color).</summary>
        ColorCoding ColorCoding { get; }

        /// <summary>Uses <paramref name="coding"/> now and after a restart.</summary>
        void SetColorCoding(ColorCoding coding);
    }
}