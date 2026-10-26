using Decklet.Core.Logging;
using Microsoft.Win32;

namespace Decklet.Platform;

/// <summary>系统主题探测：注册表 AppsUseLightTheme（Win10/11 标准位置）。读取失败按深色处理。</summary>
public static class SystemTheme
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool PrefersLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue("AppsUseLightTheme") is int i && i != 0;
        }
        catch (Exception ex)
        {
            Log.Error("系统主题读取失败（按深色处理）", ex);
            return false;
        }
    }
}
