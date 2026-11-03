using System.Diagnostics;
using Decklet.Core.Logging;

namespace Decklet.Platform;

/// <summary>
/// 看门狗 = Windows 计划任务（每 1 分钟跑一次 Decklet.exe --watchdog-check，自检并拉起主进程）。
/// 免管理员、无额外常驻进程；恢复延迟最长约 1 分钟。
/// </summary>
public static class Watchdog
{
    private const string TaskName = "Decklet Watchdog";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\"")
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log.Error("看门狗状态查询失败", ex);
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string exePath)
    {
        try
        {
            var args = enabled
                ? $"/Create /TN \"{TaskName}\" /TR \"\\\"{exePath}\\\" --watchdog-check\" /SC MINUTE /MO 1 /F"
                : $"/Delete /TN \"{TaskName}\" /F";
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(10_000);
            if (enabled && p.HasExited && p.ExitCode == 0)
                Log.Info($"看门狗已启用（每分钟自检）：{stdout.Trim()}");
            else if (!enabled)
                Log.Info($"看门狗已停用（{p.ExitCode}）");
            else
                Log.Warn($"看门狗设置失败（{p.ExitCode}）：{stderr.Trim()}");
        }
        catch (Exception ex)
        {
            Log.Error("看门狗设置失败", ex);
        }
    }
}
