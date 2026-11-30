using Microsoft.Win32;

namespace Decklet.Platform.Win32;

/// <summary>
/// Reads the Windows system light/dark theme preference.
/// </summary>
internal static class SystemTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string ValueName      = "AppsUseLightTheme";

    /// <summary>
    /// Returns <see langword="true"/> if Windows is set to the light theme;
    /// <see langword="false"/> for dark theme (also the fallback on error).
    /// </summary>
    internal static bool IsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: false);
            if (key?.GetValue(ValueName) is int val)
                return val == 1;
        }
        catch
        {
            // Fall through to default
        }
        return false; // Default to dark theme
    }
}
