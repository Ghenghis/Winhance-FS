# Theming (retired page)

This page described a "Borg Theme Studio" with a click-to-change screen, as designed in January 2026. That screen
is not in the app.

What exists in the code is a service without a screen: `IThemeStudioService` in `src/Winhance.Core` and
`ThemeStudioService` in `src/Winhance.Infrastructure`. No view or view model in `src/Winhance.WPF` uses it.

The app's own Settings page is shown in the [README](../README.md#every-page-in-pictures). The old page is in the git
history.
