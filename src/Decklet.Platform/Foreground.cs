using System.Diagnostics;
using System.Text;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

public sealed record ForegroundInfo(IntPtr Hwnd, string ProcessName, string? ProcessPath, bool IsUwp);

/// <summary>
/// 获取前台窗口及其进程。UWP 应用窗口宿主是 ApplicationFrameHost，
/// 需要枚举子窗口（Windows.UI.Core.CoreWindow）拿真实应用进程。
/// </summary>
public static class Foreground
{
    public static ForegroundInfo Get()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return new ForegroundInfo(hwnd, "", null, false);

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var (name, path) = GetProcessNameAndPath(pid);

        if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var uwp = ResolveUwpProcess(hwnd);
            if (uwp.name.Length > 0)
                return new ForegroundInfo(hwnd, uwp.name, uwp.path, true);
            return new ForegroundInfo(hwnd, name, path, true);
        }

        return new ForegroundInfo(hwnd, name, path, false);
    }

    private static (string name, string? path) ResolveUwpProcess(IntPtr frameHwnd)
    {
        IntPtr coreHwnd = IntPtr.Zero;
        uint corePid = 0;

        NativeMethods.EnumChildWindows(frameHwnd, (child, lparam) =>
        {
            var sb = new StringBuilder(256);
            _ = NativeMethods.GetClassName(child, sb, 256);
            if (sb.ToString() == "Windows.UI.Core.CoreWindow")
            {
                coreHwnd = child;
                _ = NativeMethods.GetWindowThreadProcessId(child, out corePid);
                return false;   // 找到即停
            }
            return true;
        }, IntPtr.Zero);

        if (coreHwnd == IntPtr.Zero || corePid == 0)
            return ("", null);

        return GetProcessNameAndPath(corePid);
    }

    private static (string name, string? path) GetProcessNameAndPath(uint pid)
    {
        try
        {
            var proc = Process.GetProcessById((int)pid);
            string? path = null;
            try { path = proc.MainModule?.FileName; }
            catch { /* 提权进程读不到路径，仅用进程名匹配即可 */ }
            return (proc.ProcessName, path);
        }
        catch
        {
            return ("", null);
        }
    }
}
