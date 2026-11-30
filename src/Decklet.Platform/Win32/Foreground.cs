using System.Diagnostics;
using System.Text;
using Decklet.Contracts;

namespace Decklet.Platform.Win32;

/// <summary>
/// Retrieves information about the currently focused window.
/// </summary>
internal static class Foreground
{
    internal static ForegroundInfo Get()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return new ForegroundInfo(IntPtr.Zero, string.Empty, string.Empty, false);
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var processName = GetProcessName(pid);
        var windowTitle = GetWindowText(hwnd);
        var isUwp = false;

        // UWP apps host inside ApplicationFrameHost — find the real process
        if (processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var realHwnd = FindUwpChildWindow(hwnd);
            if (realHwnd != IntPtr.Zero)
            {
                hwnd = realHwnd;
                NativeMethods.GetWindowThreadProcessId(hwnd, out var uwpPid);
                processName = GetProcessName(uwpPid);
                windowTitle = GetWindowText(hwnd);
                isUwp = true;
            }
        }

        return new ForegroundInfo(hwnd, processName, windowTitle, isUwp);
    }

    private static IntPtr FindUwpChildWindow(IntPtr parentHwnd)
    {
        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumChildWindows(parentHwnd, (childHwnd, _) =>
        {
            var className = GetClassName(childHwnd);
            // UWP content windows use "Windows.UI.Core.CoreWindow"
            if (className.Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
            {
                found = childHwnd;
                return false; // stop enumeration
            }
            return true; // continue
        }, IntPtr.Zero);
        return found;
    }

    private static string GetProcessName(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string GetWindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
