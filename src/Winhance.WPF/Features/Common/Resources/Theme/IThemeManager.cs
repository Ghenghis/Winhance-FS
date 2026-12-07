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
    }
}