using System;
using System.Threading;
using Decklet.Core;

namespace Decklet.App;

/// <summary>
/// Process entry point. Acquires the single-instance mutex and hands off to the WPF <see cref="App"/>.
/// </summary>
internal static class Program
{
    /// <summary>
    /// DECKLET_INSTANCE=&lt;suffix&gt; runs a development build next to an installed Decklet
    /// under its own single-instance mutex (pair it with DECKLET_DATA so the two do not
    /// share settings). Unset means the one production mutex.
    /// </summary>
    private static readonly string InstanceSuffix = Environment.GetEnvironmentVariable("DECKLET_INSTANCE") ?? "";

    private static readonly string SingleInstanceMutexName =
        InstanceSuffix.Length > 0 ? $@"Global\Decklet_SingleInstance_{InstanceSuffix}" : @"Global\Decklet_SingleInstance";

    /// <summary>
    /// The cross-process signals (see <see cref="AppShell"/>) get the same suffix, so a
    /// development instance's <c>--settings</c>/<c>--exit</c> never reaches the installed
    /// Decklet running next to it (and the other way round).
    /// </summary>
    internal static string SignalName(string name) =>
        InstanceSuffix.Length > 0 ? $"{name}_{InstanceSuffix}" : name;

    [STAThread]
    private static int Main(string[] args)
    {
        // Enable per-monitor DPI awareness before any window exists. This has to be done
        // programmatically rather than via app.manifest: embedding a manifest that
        // references Microsoft.Windows.Common-Controls into a single-file publish makes
        // the loader fail with "side-by-side configuration is incorrect".
        DpiAwareness.EnablePerMonitorV2();

        // Bootstrap logging before anything else so we can record startup failures.
        var dataDir = DataPaths.Resolve();
        Log.Init(dataDir);

        // Single-instance gate.
        var mutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            var wantSettings = args.Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
            var wantExit = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
            Log.Info($"Another Decklet instance is already running; exiting (settings={(wantSettings ? 1 : 0)}, exit={(wantExit ? 1 : 0)}).");
            var signalName = wantExit ? AppShell.ExitSignalName
                : wantSettings ? AppShell.SettingsSignalName
                : AppShell.ActivateSignalName;
            var signaled = SignalRunningInstance(signalName);
            if (!signaled && !wantExit)
            {
                NativeNotify.ShowInfo("Decklet", "Decklet 已在运行。");
            }

            if (wantExit && signaled)
            {
                // The uninstaller runs us with "waituntilterminated": block until the
                // running instance has actually released the mutex (max 10 s), so the
                // files it locks are free by the time we return.
                try
                {
                    mutex.WaitOne(TimeSpan.FromSeconds(10));
                }
                catch (AbandonedMutexException)
                {
                    // The other process exited without releasing cleanly — it is gone all the same.
                }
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
