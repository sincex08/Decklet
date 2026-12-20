using System;
using System.Threading;
using Decklet.Core;

namespace Decklet.App;

/// <summary>
/// Process entry point. Acquires the single-instance mutex and hands off to the WPF <see cref="App"/>.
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

        // Single-instance gate.
        var mutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // Another instance is already running: nudge it (it shows a tray balloon)
            // and exit. `--settings` asks that instance to open its settings window
            // instead (Start-menu "Decklet 设置" shortcut / troubleshooting). Only fall
            // back to a message box if the running instance has not created its signal
            // yet (e.g. it is still starting up).
            var wantSettings = args.Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
            Log.Info($"Another Decklet instance is already running; exiting (settings={(wantSettings ? 1 : 0)}).");
            if (!SignalRunningInstance(wantSettings ? AppShell.SettingsSignalName : AppShell.ActivateSignalName))
            {
                NativeNotify.ShowInfo("Decklet", "Decklet 已在运行。");
            }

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

    private static bool SignalRunningInstance(string signalName)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (true)
            {
                if (EventWaitHandle.TryOpenExisting(signalName, out var signal))
                {
                    using (signal)
                    {
                        return signal.Set();
                    }
                }

                if (DateTime.UtcNow >= deadline) return false;
                Thread.Sleep(100);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not signal the running instance: {ex.Message}");
            return false;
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
