using System;
using System.Runtime.InteropServices;

namespace Decklet.App;

/// <summary>
/// Enables per-monitor DPI awareness at process start.
/// <para>
/// Doing this through app.manifest is not an option for Decklet: the manifest needs a
/// Microsoft.Windows.Common-Controls dependency for classic Win32 visual styles, and
/// embedding that dependency into a <c>PublishSingleFile</c> build makes the loader fail
/// with "side-by-side configuration is incorrect". Calling the Win32 API directly gives
/// the same DPI behaviour without any manifest at all.
/// </para>
/// <para>
/// Without this the whole app is bitmap-scaled by the compositor on displays that are not
/// at 100%, so the UI looks blurry and <c>GetWindowRect</c>/UI Automation coordinates no
/// longer agree with real pixels.
/// </para>
/// </summary>
internal static class DpiAwareness
{
    // Windows 10 1703+: DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
    private static readonly IntPtr PerMonitorV2 = new(-4);
    // Windows 8.1+: PROCESS_PER_MONITOR_DPI_AWARE
    private const int PerMonitorAware = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("shcore.dll", SetLastError = true)]
    private static extern int SetProcessDpiAwareness(int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDPIAware();

    /// <summary>
    /// Tries PerMonitorV2, then falls back to per-monitor, then to system DPI aware.
    /// Safe to call on any Windows version — every failure path is swallowed.
    /// </summary>
    public static void EnablePerMonitorV2()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(PerMonitorV2))
                return;
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }

        try
        {
            if (SetProcessDpiAwareness(PerMonitorAware) == 0 /* S_OK */)
                return;
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }

        try
        {
            SetProcessDPIAware();
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }
    }
}
