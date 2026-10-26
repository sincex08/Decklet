using System.Runtime.InteropServices;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

public readonly record struct RectDip(double Left, double Top, double Width, double Height);
public readonly record struct PointDip(double X, double Y);

/// <summary>
/// 光标位置与其所在显示器工作区，统一换算为 DIP（96 基准），
/// 供 WPF 面板在 PerMonitorV2 下定位（ADR D9）。
/// </summary>
public static class ScreenInfo
{
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    public static bool GetCursorWorkArea(out PointDip cursor, out RectDip workArea)
    {
        cursor = default;
        workArea = default;

        if (!NativeMethods.GetCursorPos(out var pt))
            return false;

        var mon = NativeMethods.MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero)
            return false;

        uint dpi = 96;
        if (NativeMethods.GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
            dpi = dpiX;
        var scale = 96.0 / dpi;   // 设备像素 → DIP

        var mi = new NativeMethods.MONITORINFO();
        mi.cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>();
        if (!NativeMethods.GetMonitorInfo(mon, ref mi))
            return false;

        var rc = mi.rcWork;
        cursor = new PointDip(pt.X * scale, pt.Y * scale);
        workArea = new RectDip(
            rc.Left * scale, rc.Top * scale,
            (rc.Right - rc.Left) * scale, (rc.Bottom - rc.Top) * scale);
        return true;
    }
}
