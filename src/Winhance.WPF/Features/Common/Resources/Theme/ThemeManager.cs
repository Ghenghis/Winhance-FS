using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.WPF.Properties;

namespace Winhance.WPF.Features.Common.Resources.Theme
{
    public partial class ThemeManager : ObservableObject, IThemeManager, IDisposable
    {
        private bool _isDarkTheme = true;

        public bool IsDarkTheme
        {
            get => _isDarkTheme;
            set
            {
                if (_isDarkTheme != value)
                {
                    _isDarkTheme = value;
                    OnPropertyChanged(nameof(IsDarkTheme));
                    Application.Current.Resources["IsDarkTheme"] = _isDarkTheme;
                }
            }
        }

        /// <summary>Gets the colour scheme in use (2.1); Classic until the user picks another.</summary>
        public AccentScheme Scheme { get; private set; } = AccentSchemes.Find(null);

        /// <inheritdoc />
        public void SetScheme(string schemeId)
        {
            var scheme = AccentSchemes.Find(schemeId);
            if (scheme == Scheme)
            {
                return;
            }

            Scheme = scheme;
            OnPropertyChanged(nameof(Scheme));
            ApplyTheme();
            try
            {
                Settings.Default.AccentScheme = scheme.Id;
                Settings.Default.Save();
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to save the colour scheme: {ex.Message}");
            }
        }

        /// <inheritdoc />
        public ColorCoding ColorCoding { get; private set; } = ColorCoding.Color;

        /// <inheritdoc />
        public void SetColorCoding(ColorCoding coding)
        {
            if (coding == ColorCoding)
            {
                return;
            }

            ColorCoding = coding;
            OnPropertyChanged(nameof(ColorCoding));
            ApplyTheme();
            try
            {
                Settings.Default.ColorCoding = ColorCatalog.IdOf(coding);
                Settings.Default.Save();
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to save the colour coding: {ex.Message}");
            }
        }

        private readonly INavigationService _navigationService;
        private readonly IWindowsThemeQueryService _windowsThemeQueryService;

        /// <summary>The dark base (2.0 dark theme). Accent-coloured parts come from the scheme (<see cref="AccentSchemes"/>).</summary>
        internal static readonly Dictionary<string, Color> DarkThemeColors = new()
        {
            { "PrimaryTextColor", Color.FromRgb(255, 255, 255) },
            { "SecondaryTextColor", Color.FromRgb(170, 170, 170) },
            { "TertiaryTextColor", Color.FromRgb(128, 128, 128) },
            { "HelpIconColor", Color.FromRgb(255, 255, 255) },
            { "TooltipBackgroundColor", Color.FromRgb(43, 45, 48) },
            { "TooltipForegroundColor", Color.FromRgb(255, 255, 255) },
            { "ControlForegroundColor", Color.FromRgb(255, 255, 255) },
            { "ControlFillColor", Color.FromRgb(255, 255, 255) },
            { "ToggleKnobColor", Color.FromRgb(255, 255, 255) },
            { "ContentSectionBorderColor", Color.FromRgb(31, 32, 34) },
            { "MainContainerBorderColor", Color.FromRgb(43, 45, 48) },
            { "SettingsItemBackgroundColor", Color.FromRgb(37, 38, 40) },
            { "PrimaryButtonForegroundColor", Color.FromRgb(255, 255, 255) },
            { "ButtonDisabledForegroundColor", Color.FromRgb(153, 163, 164) },
            { "ButtonDisabledBorderColor", Color.FromRgb(43, 45, 48) },
            { "NavigationButtonBackgroundColor", Color.FromRgb(31, 32, 34) },
            { "NavigationButtonForegroundColor", Color.FromRgb(255, 255, 255) },
            { "SliderTrackColor", Color.FromRgb(64, 64, 64) },
            { "BackgroundColor", Color.FromRgb(32, 32, 32) },
            { "ContentSectionBackgroundColor", Color.FromRgb(31, 32, 34) },
            { "ElevatedBackgroundColor", Color.FromRgb(60, 60, 60) },
            { "CardBackgroundColor", Color.FromRgb(37, 38, 40) },
            { "SubtleBorderColor", Color.FromRgb(62, 64, 68) },
        };

        /// <summary>The light base (2.0 light theme). Accent-coloured parts come from the scheme (<see cref="AccentSchemes"/>).</summary>
        internal static readonly Dictionary<string, Color> LightThemeColors = new()
        {
            { "PrimaryTextColor", Color.FromRgb(32, 33, 36) },
            { "SecondaryTextColor", Color.FromRgb(102, 102, 102) },
            { "TertiaryTextColor", Color.FromRgb(153, 153, 153) },
            { "HelpIconColor", Color.FromRgb(32, 33, 36) },
            { "TooltipBackgroundColor", Color.FromRgb(255, 255, 255) },
            { "TooltipForegroundColor", Color.FromRgb(32, 33, 36) },
            { "ControlForegroundColor", Color.FromRgb(32, 33, 36) },
            { "ControlFillColor", Color.FromRgb(66, 66, 66) },
            { "ToggleKnobColor", Color.FromRgb(255, 255, 255) },
            { "ContentSectionBorderColor", Color.FromRgb(234, 236, 242) },
            { "MainContainerBorderColor", Color.FromRgb(255, 255, 255) },
            { "SettingsItemBackgroundColor", Color.FromRgb(255, 255, 255) },
            { "PrimaryButtonForegroundColor", Color.FromRgb(32, 33, 36) },
            { "ButtonDisabledForegroundColor", Color.FromRgb(204, 204, 204) },
            { "ButtonDisabledBorderColor", Color.FromRgb(238, 238, 238) },
            { "NavigationButtonBackgroundColor", Color.FromRgb(246, 248, 252) },
            { "NavigationButtonForegroundColor", Color.FromRgb(32, 33, 36) },
            { "SliderTrackColor", Color.FromRgb(204, 204, 204) },
            { "BackgroundColor", Color.FromRgb(246, 248, 252) },
            { "ContentSectionBackgroundColor", Color.FromRgb(234, 236, 242) },
            { "ElevatedBackgroundColor", Color.FromRgb(224, 224, 224) },
            { "CardBackgroundColor", Color.FromRgb(246, 248, 252) },
            { "SubtleBorderColor", Color.FromRgb(214, 218, 226) },
        };

        private readonly ILogService? _logService;

        public ThemeManager(INavigationService navigationService, IWindowsThemeQueryService windowsThemeQueryService, ILogService? logService = null)
        {
            _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
            _windowsThemeQueryService = windowsThemeQueryService ?? throw new ArgumentNullException(nameof(windowsThemeQueryService));
            _logService = logService;

            LoadThemePreference();
            ApplyTheme();

            // Plan C10: follow Windows while the user has not picked a theme here, and pick up a new accent colour.
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnWindowsPreferenceChanged;
        }

        private void OnWindowsPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color or Microsoft.Win32.UserPreferenceCategory.VisualStyle))
            {
                return;
            }

            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!Settings.Default.ThemeSetByUser && ForcedTheme == null)
                    {
                        IsDarkTheme = _windowsThemeQueryService.IsDarkModeEnabled();
                    }

                    ApplyTheme();
                }
                catch (Exception ex)
                {
                    _logService?.LogWarning($"Failed to follow the Windows theme: {ex.Message}");
                }
            });
        }

        /// <inheritdoc />
        public bool FollowsWindows => !Settings.Default.ThemeSetByUser && ForcedTheme == null;

        /// <inheritdoc />
        public void FollowWindows()
        {
            try
            {
                Settings.Default.ThemeSetByUser = false;
                Settings.Default.Save();
                IsDarkTheme = _windowsThemeQueryService.IsDarkModeEnabled();
                ApplyTheme();
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to follow the Windows theme: {ex.Message}");
            }
        }

        public void ToggleTheme()
        {
            IsDarkTheme = !IsDarkTheme;
            ApplyTheme();
            SaveThemePreference();
        }

        public void ApplyTheme()
        {
            try
            {
                var themeColors = IsDarkTheme ? DarkThemeColors : LightThemeColors;

                // 2.1: accent-coloured parts come from the chosen scheme. Classic is 2.0: Winhance yellow on dark and,
                // plan C10, the Windows accent on light (darkened if needed so white text on it stays readable).
                var palette = AccentSchemes.Resolve(Scheme, IsDarkTheme, IsDarkTheme ? null : Winhance.WPF.Features.Common.Utilities.WindowsLook.AccentColor());
                var accent = palette.Accent;

                var brushes = new List<(string key, SolidColorBrush brush)>
                {
                    ("WindowBackground", new SolidColorBrush(Winhance.WPF.Features.Common.Utilities.WindowsLook.Background(themeColors["BackgroundColor"]))),
                    ("PrimaryTextColor", new SolidColorBrush(themeColors["PrimaryTextColor"])),
                    ("SecondaryTextColor", new SolidColorBrush(themeColors["SecondaryTextColor"])),
                    ("TertiaryTextColor", new SolidColorBrush(themeColors["TertiaryTextColor"])),
                    ("SubTextColor", new SolidColorBrush(themeColors["SecondaryTextColor"])),
                    ("HelpIconForeground", new SolidColorBrush(themeColors["HelpIconColor"])),
                    ("ContentSectionBackground", new SolidColorBrush(themeColors["ContentSectionBackgroundColor"])),
                    ("ElevatedBackground", new SolidColorBrush(themeColors["ElevatedBackgroundColor"])),
                    ("ContentSectionBorderBrush", new SolidColorBrush(themeColors["ContentSectionBorderColor"])),
                    ("MainContainerBorderBrush", new SolidColorBrush(themeColors["MainContainerBorderColor"])),
                    ("SettingsItemBackground", new SolidColorBrush(themeColors["SettingsItemBackgroundColor"])),
                    ("NavigationButtonBackground", new SolidColorBrush(themeColors["NavigationButtonBackgroundColor"])),
                    ("NavigationButtonForeground", new SolidColorBrush(themeColors["NavigationButtonForegroundColor"])),
                    ("ButtonBorderBrush", new SolidColorBrush(accent)),
                    ("ButtonHoverBackground", new SolidColorBrush(accent)),
                    ("ButtonHoverTextColor", new SolidColorBrush(palette.OnAccent)),
                    ("PrimaryButtonForeground", new SolidColorBrush(themeColors["PrimaryButtonForegroundColor"])),
                    ("ButtonDisabledForeground", new SolidColorBrush(themeColors["ButtonDisabledForegroundColor"])),
                    ("ButtonDisabledBorderBrush", new SolidColorBrush(themeColors["ButtonDisabledBorderColor"])),
                    ("ButtonDisabledHoverBackground", new SolidColorBrush(themeColors["ButtonDisabledBorderColor"])),
                    ("ButtonDisabledHoverForeground", new SolidColorBrush(themeColors["ButtonDisabledForegroundColor"])),
                    ("TooltipBackground", new SolidColorBrush(themeColors["TooltipBackgroundColor"])),
                    ("TooltipForeground", new SolidColorBrush(themeColors["TooltipForegroundColor"])),
                    ("TooltipBorderBrush", new SolidColorBrush(palette.TooltipBorder)),
                    ("ControlForeground", new SolidColorBrush(themeColors["ControlForegroundColor"])),
                    ("ControlFillColor", new SolidColorBrush(themeColors["ControlFillColor"])),
                    ("ControlBorderBrush", new SolidColorBrush(palette.Control)),
                    ("ToggleKnobBrush", new SolidColorBrush(themeColors["ToggleKnobColor"])),
                    ("ToggleKnobCheckedBrush", new SolidColorBrush(palette.Control)),
                    ("SliderTrackBackground", new SolidColorBrush(themeColors["SliderTrackColor"])),
                    ("SliderAccentColor", new SolidColorBrush(palette.Slider)),
                    ("TickBarForeground", new SolidColorBrush(themeColors["PrimaryTextColor"])),
                    ("ScrollBarThumbBrush", new SolidColorBrush(palette.Scroll)),
                    ("ScrollBarThumbHoverBrush", new SolidColorBrush(palette.ScrollHover)),
                    ("ScrollBarThumbPressedBrush", new SolidColorBrush(palette.ScrollPressed)),

                    // 2.0: keys the File Manager views use that the theme did not define (they fell back to nothing:
                    // no card shading, no accent on icons, no list selection colour).
                    ("AccentBrush", new SolidColorBrush(accent)),
                    // Plan C1: red for actions that delete, readable at 4.5:1 on each theme's background; white text on
                    // the filled (hover) red reads at 5:1.
                    ("DangerBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0xFF, 0x6B, 0x66) : Color.FromRgb(0xC4, 0x2B, 0x1C))),
                    ("DangerFillBrush", new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))),
                    // Plan C1: warning text (amber); the light theme's is darker so it reads at 4.5:1 on white and on a selected
                    // row's tint too (#B45309 gave 4.2:1 on the pink scheme's selected row; #92400E gives 5.9:1).
                    ("WarningTextBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0x92, 0x40, 0x0E))),
                    ("SuccessTextBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0x14, 0xB8, 0xA6) : Color.FromRgb(0x0F, 0x76, 0x6E))),
                    // The live readings at the bottom: one colour each, readable at 4.5:1 in both themes.
                    ("LoadCpuBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0x22, 0xD3, 0xEE) : Color.FromRgb(0x0E, 0x74, 0x90))),
                    ("LoadGpuBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0xA7, 0x8B, 0xFA) : Color.FromRgb(0x6D, 0x28, 0xD9))),
                    ("LoadMemoryBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0x34, 0xD3, 0x99) : Color.FromRgb(0x04, 0x78, 0x57))),
                    ("LoadDiskBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0xFB, 0xBF, 0x24) : Color.FromRgb(0x92, 0x40, 0x0E))),
                    ("LoadNetworkBrush", new SolidColorBrush(IsDarkTheme ? Color.FromRgb(0xF4, 0x72, 0xB6) : Color.FromRgb(0xBE, 0x18, 0x5D))),
                    ("CardBackground", new SolidColorBrush(themeColors["CardBackgroundColor"])),
                    ("BorderBrush", new SolidColorBrush(themeColors["SubtleBorderColor"])),
                    ("AccentColorLight", new SolidColorBrush(WithAlpha(accent, 0x1A))), // plan C1: light enough that grey text on a selected row reads at 4.5:1
                    ("PrimaryHueLightBrush", new SolidColorBrush(WithAlpha(accent, 0x1A))),
                };

                foreach (var (key, brush) in brushes)
                {
                    brush.Freeze();
                }

                var resources = Application.Current.Resources;

                resources.BeginInit();
                try
                {
                    foreach (var (key, brush) in brushes)
                    {
                        resources[key] = brush;
                    }

                    // 2.1: the progress bar gradient (MotionStyles.xaml) and the Memory Cleaner bars.
                    for (var i = 0; i < palette.Progress.Count; i++)
                    {
                        resources[$"ProgressColor{i + 1}"] = palette.Progress[i];
                    }
                }
                finally
                {
                    resources.EndInit();
                }

                // 2.3.2: feature, kind and status colours (docs/COLOURS.md), recoloured in place.
                ColorCatalog.Apply(IsDarkTheme, ColorCoding, accent, themeColors["PrimaryTextColor"], resources);

                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    NotifyWindowsOfThemeChange();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to apply theme: {ex.Message}");
            }
        }

        private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

        private void SaveThemePreference()
        {
            try
            {
                Settings.Default.ThemeSetByUser = true;
                Settings.Default.IsDarkTheme = IsDarkTheme;
                Settings.Default.Save();
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to save theme preference: {ex.Message}");
            }
        }

        /// <summary>Checks only: WINHANCE_THEME=light or dark starts the app in that theme (plan C1 contrast sweep).</summary>
        private static string? ForcedTheme => Environment.GetEnvironmentVariable("WINHANCE_THEME") is "light" or "dark" ? Environment.GetEnvironmentVariable("WINHANCE_THEME") : null;

        /// <summary>Checks only: WINHANCE_SCHEME=&lt;id&gt; starts the app in that colour scheme (2.1 screenshots).</summary>
        private static string? ForcedScheme => Environment.GetEnvironmentVariable("WINHANCE_SCHEME") is { Length: > 0 } id ? id : null;

        /// <summary>Checks only: WINHANCE_COLORS=stock, dark or color starts the app with that colour coding (2.3.2).</summary>
        private static string? ForcedColorCoding => Environment.GetEnvironmentVariable("WINHANCE_COLORS") is { Length: > 0 } id ? id : null;

        public void LoadThemePreference()
        {
            try
            {
                ColorCoding = ColorCatalog.Parse(ForcedColorCoding ?? Settings.Default.ColorCoding);
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to load the colour coding: {ex.Message}");
                ColorCoding = ColorCoding.Color;
            }

            try
            {
                Scheme = AccentSchemes.Find(ForcedScheme ?? Settings.Default.AccentScheme);
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to load the colour scheme: {ex.Message}");
                Scheme = AccentSchemes.Find(null);
            }

            try
            {
                if (ForcedTheme is { } forced)
                {
                    IsDarkTheme = forced == "dark";
                }
                else if (!Settings.Default.ThemeSetByUser)
                {
                    IsDarkTheme = _windowsThemeQueryService.IsDarkModeEnabled();
                }
                else
                {
                    IsDarkTheme = Settings.Default.IsDarkTheme;
                }
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to load theme preference: {ex.Message}");
                IsDarkTheme = true;
            }
        }

        public void Dispose()
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnWindowsPreferenceChanged;
        }

        public void ResetThemePreference()
        {
            try
            {
                Settings.Default.Reset();
                LoadThemePreference();
                ApplyTheme();
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to reset theme preference: {ex.Message}");
            }
        }

        private void NotifyWindowsOfThemeChange()
        {
            try
            {
                foreach (Window window in Application.Current.Windows)
                {
                    if (window is Winhance.WPF.Features.Common.Interfaces.IThemeAwareWindow themeAware)
                    {
                        window.Dispatcher.Invoke(() => themeAware.OnThemeChanged(IsDarkTheme));
                    }
                }
            }
            catch (Exception ex)
            {
                _logService?.LogWarning($"Failed to notify windows of theme change: {ex.Message}");
            }
        }
    }
}
