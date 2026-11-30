using System;
using System.Windows;
using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.App.Theming;

/// <summary>
/// Swaps the Decklet palette (Themes/Light.xaml ↔ Themes/Dark.xaml) and keeps the
/// WPF-UI control theme in sync. "System" follows the Windows app theme.
///
/// The palette lives in its own ResourceDictionary so the settings window and the
/// floating panel always agree on colours, regardless of the OS accent.
/// </summary>
public static class ThemeManager
{
    private const string DarkUri = "Themes/Dark.xaml";
    private const string LightUri = "Themes/Light.xaml";

    /// <summary>Theme currently applied (never <see cref="AppTheme.System"/>).</summary>
    public static AppTheme Current { get; private set; } = AppTheme.Dark;

    /// <summary>
    /// Applies <paramref name="theme"/>, resolving <see cref="AppTheme.System"/> to the
    /// Windows app theme first. Failures are logged, never thrown: a theme glitch must
    /// not keep the user out of the app.
    /// </summary>
    public static void Apply(AppTheme theme)
    {
        try
        {
            var resolved = theme == AppTheme.System ? DetectSystemTheme() : theme;
            Current = resolved;

            var uri = new Uri(resolved == AppTheme.Light ? LightUri : DarkUri, UriKind.Relative);
            var palette = new ResourceDictionary { Source = uri };

            var app = System.Windows.Application.Current;
            if (app is null) return;

            // Replace the previous palette dictionary instead of stacking them, otherwise
            // the last merged dictionary wins forever and switching back has no effect.
            var merged = app.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var source = merged[i].Source?.OriginalString;
                if (source is not null &&
                    (source.EndsWith(DarkUri, StringComparison.OrdinalIgnoreCase) ||
                     source.EndsWith(LightUri, StringComparison.OrdinalIgnoreCase)))
                {
                    merged.RemoveAt(i);
                }
            }

            merged.Insert(0, palette);

            // Keep WPF-UI's own control brushes consistent with our palette.
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(
                resolved == AppTheme.Light
                    ? Wpf.Ui.Appearance.ApplicationTheme.Light
                    : Wpf.Ui.Appearance.ApplicationTheme.Dark);

            Log.Info($"Theme applied: {resolved}");
        }
        catch (Exception ex)
        {
            Log.Error("Failed to apply theme.", ex);
        }
    }

    private static AppTheme DetectSystemTheme()
    {
        try
        {
            var system = Wpf.Ui.Appearance.ApplicationThemeManager.GetSystemTheme();
            return system == Wpf.Ui.Appearance.SystemTheme.Light ? AppTheme.Light : AppTheme.Dark;
        }
        catch
        {
            return AppTheme.Dark;
        }
    }
}
