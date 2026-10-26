using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// 把输入焦点还给面板唤起前的窗口。SetForegroundWindow 有前台权限限制，
/// 失败时用 AttachThreadInput 兜底（面板刚隐藏，通常首次调用即成功）。
/// </summary>
public static class Focus
{
    public static void Restore(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (NativeMethods.SetForegroundWindow(hwnd)) return;

        var thisTid = NativeMethods.GetCurrentThreadId();
        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var targetTid);
        var fg = NativeMethods.GetForegroundWindow();
        var fgTid = fg == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(fg, out _);
        if (targetTid == 0) return;

        var attached1 = fgTid != 0 && NativeMethods.AttachThreadInput(thisTid, fgTid, true);
        var attached2 = NativeMethods.AttachThreadInput(thisTid, targetTid, true);
        try { _ = NativeMethods.SetForegroundWindow(hwnd); }
        finally
        {
            if (attached2) _ = NativeMethods.AttachThreadInput(thisTid, targetTid, false);
            if (attached1) _ = NativeMethods.AttachThreadInput(thisTid, fgTid, false);
        }
    }
}
