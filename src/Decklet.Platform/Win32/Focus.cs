namespace Decklet.Platform.Win32;

/// <summary>
/// Helpers for restoring foreground focus to a window, even across
/// different process threads.
/// </summary>
internal static class Focus
{
    /// <summary>
    /// Brings <paramref name="hwnd"/> to the foreground.
    /// Falls back to AttachThreadInput trick when SetForegroundWindow
    /// alone fails (Windows restricts cross-process foreground changes).
    /// </summary>
    internal static void Restore(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return;

        // Fast path
        if (NativeMethods.SetForegroundWindow(hwnd))
            return;

        // Slow path: attach our input queue to the target thread
        var foregroundHwnd = NativeMethods.GetForegroundWindow();
        var targetThread   = NativeMethods.GetWindowThreadProcessId(hwnd, out _);
        var currentThread  = NativeMethods.GetCurrentThreadId();

        uint foregroundThread = 0;
        if (foregroundHwnd != IntPtr.Zero)
        {
            NativeMethods.GetWindowThreadProcessId(foregroundHwnd, out _); // out var not needed for thread id
            foregroundThread = GetThreadId(foregroundHwnd);
        }

        var attached = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
            }

            if (targetThread != 0 && targetThread != currentThread)
            {
                NativeMethods.AttachThreadInput(currentThread, targetThread, true);
            }

            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }
            if (targetThread != 0 && targetThread != currentThread)
            {
                NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            }
            // Suppress unused-var warning if 'attached' was never consumed
            _ = attached;
        }
    }

    private static uint GetThreadId(IntPtr hwnd)
    {
        return NativeMethods.GetWindowThreadProcessId(hwnd, out _);
    }
}
