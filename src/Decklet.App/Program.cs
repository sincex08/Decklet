using System;
using System.Threading;
using Decklet.Core;
using Decklet.Platform;

namespace Decklet.App;

/// <summary>
/// Process entry point. Handles three launch modes:
///   1. <c>--watchdog-check</c> 鈥?invoked by the scheduled watchdog task; restarts the
///      app if no other instance owns the single-instance mutex.
///   2. Normal 鈥?acquires the single-instance mutex, then hands off to the WPF
///      <see cref="App"/> which runs the message loop.
/// </summary>
internal static class Program
{
    private const string SingleInstanceMutexName = @"Global\Decklet_SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        // Enable per-monitor DPI awareness before any window exists. This has to be done
        // programmatically rather than via app.manifest: embedding a manifest that
        // references Microsoft.Windows.Common-Controls into a single-file publish makes
        // the loader fail with "side-by-side configuration is incorrect".
        DpiAwareness.EnablePerMonitorV2();

        // Runtime pre-check (publish builds only)
#if PUBLISH_RUNTIME_CHECK
        if (!RuntimeGuard.IsRuntimeInstalled())
        {
            RuntimeGuard.ShowMissingRuntimeDialog();
            return 1;
        }
#endif

        // Bootstrap logging before anything else so we can record startup failures.
        var dataDir = DataPaths.Resolve();
        Log.Init(dataDir);

        // Watchdog check mode: if another instance owns the mutex, exit quietly;
        // otherwise start a new instance silently.
        if (args is not null && args.Length > 0 &&
            string.Equals(args[0], "--watchdog-check", StringComparison.OrdinalIgnoreCase))
        {
            WatchdogCheck();
            return 0;
        }

        // Single-instance gate.
        var mutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // Another instance is already running 鈥?bring it to attention and exit.
            Log.Info("Another Decklet instance is already running; exiting.");
            NativeNotify.ShowInfo("Decklet", "Decklet is already running.");
            mutex.Dispose();
            return 0;
        }

        try
        {
            var app = new App();
            app.InitializeComponent();
            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("Fatal startup exception", ex);
            return 1;
        }
        finally
        {
            // Keep the mutex alive for the lifetime of the process.
            GC.KeepAlive(mutex);
            mutex.Dispose();
        }
    }

    /// <summary>
    /// Invoked by the scheduled watchdog task. If we can acquire the single-instance
    /// mutex it means the main instance is gone, so we start a new one.
    /// </summary>
    private static void WatchdogCheck()
    {
        using var mutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // Main instance is alive 鈥?nothing to do.
            return;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            Log.Warn("WatchdogCheck: could not determine exe path.");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            Log.Info("WatchdogCheck: started new instance.");
        }
        catch (Exception ex)
        {
            Log.Error("WatchdogCheck: failed to start instance.", ex);
        }
    }
}

/// <summary>
/// Minimal helper used before the WPF application is up. Uses a plain message box
/// via WinForms (Platform already pulls it in) so we don't need to spin up WPF.
/// </summary>
internal static class NativeNotify
{
    public static void ShowInfo(string title, string message)
    {
        try
        {
            System.Windows.Forms.MessageBox.Show(
                text: message,
                caption: title,
                buttons: System.Windows.Forms.MessageBoxButtons.OK,
                icon: System.Windows.Forms.MessageBoxIcon.Information);
        }
        catch
        {
            // Never crash on a notification.
        }
    }
}

