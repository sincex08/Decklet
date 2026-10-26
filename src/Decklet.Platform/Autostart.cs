using Decklet.Core.Data;
using Decklet.Core.Logging;
using Microsoft.Win32;

namespace Decklet.Platform;

/// <summary>
/// 开机自启：HKCU Run 键（免管理员）。注册表是唯一事实源，不写 settings.json；
/// 设置窗口保存时写入，启动时做路径校正。
/// </summary>
public static class Autostart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Decklet";

    public static bool IsEnabled(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return AutostartEntry.IsEnabledFor(key?.GetValue(ValueName) as string, exePath);
        }
        catch (Exception ex)
        {
            Log.Error("开机自启状态读取失败", ex);
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string exePath)
    {
        try
        {
            if (enabled && exePath.Length == 0)
            {
                Log.Warn("开机自启启用失败：无法确定当前程序路径");
                return;
            }
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                Log.Warn("开机自启：无法打开 HKCU Run 键");
                return;
            }
            if (enabled)
                key.SetValue(ValueName, AutostartEntry.Format(exePath));
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info($"开机自启已{(enabled ? "启用" : "禁用")}");
        }
        catch (Exception ex)
        {
            Log.Error("开机自启设置失败", ex);
        }
    }

    /// <summary>启动校正：已启用但注册表路径与当前 exe 不符（便携模式移动过程序）→ 静默改指向当前位置。</summary>
    public static void FixPathIfEnabled(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            var value = key.GetValue(ValueName) as string;
            if (value is null) return;                                  // 未启用
            if (AutostartEntry.IsEnabledFor(value, exePath)) return;    // 路径正确
            if (exePath.Length == 0) return;
            key.SetValue(ValueName, AutostartEntry.Format(exePath));
            Log.Info("开机自启：注册表路径已校正为当前程序位置");
        }
        catch (Exception ex)
        {
            Log.Error("开机自启路径校正失败", ex);
        }
    }
}
