namespace Decklet.Core.Models;

/// <summary>设置界面主题模式。跟随系统时按注册表 AppsUseLightTheme 决定。</summary>
public enum UiTheme
{
    System,
    Dark,
    Light
}

public static class UiThemeParser
{
    /// <summary>解析 settings.json 的 theme 值；未知值回落 System（跟随系统）。</summary>
    public static UiTheme Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "dark" => UiTheme.Dark,
        "light" => UiTheme.Light,
        _ => UiTheme.System,
    };

    public static string ToText(UiTheme mode) => mode switch
    {
        UiTheme.Dark => "dark",
        UiTheme.Light => "light",
        _ => "system",
    };
}
