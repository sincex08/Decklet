using System;
using System.IO;
using System.Linq;
using System.Windows;
using Decklet.App.Services;
using Decklet.App.Theming;
using Decklet.Core;
using Decklet.Platform;

namespace Decklet.App;

/// <summary>
/// WPF application bootstrap. Wires together Core (config, log), Platform (plugins)
/// and the App-layer UI (panel + settings). The actual Win32 hotkey / tray icon live
/// in <see cref="AppShell"/>, a tiny message-only window, so we don't depend on
/// Platform's internal NativeShell.
/// </summary>
public partial class App : System.Windows.Application
{
    private AppShell? _shell;
    private ConfigStore? _configStore;
    private PluginHost? _pluginHost;
    private PanelService? _panelService;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Last-resort global handler — log and swallow so we never hard-crash.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled AppDomain exception", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled dispatcher exception", args.Exception);
            args.Handled = true;
        };

        var dataDir = DataPaths.Resolve();
        Log.Init(dataDir);
        Log.Info($"Decklet starting. Data dir: {dataDir}");

        _configStore = new ConfigStore(dataDir);

        // All plugins are folders under <data>/plugins. PluginHost seeds the three
        // preinstalled plugins (viewip enabled, clock + clipboard disabled) and the
        // enabled.json file on first discovery — no built-ins are registered here.
        var pluginsDir = Path.Combine(dataDir, "plugins");
        _pluginHost = new PluginHost(pluginsDir);
        _pluginHost.DiscoverAndLoad();

        // Log what actually registered so a missing provider is obvious in the log file
        // instead of only surfacing as "no provider for action type" when a button is clicked.
        Log.Info($"Action providers available ({_pluginHost.ActionProviders.Count}): {string.Join(", ", _pluginHost.ActionProviders.Keys.OrderBy(k => k, StringComparer.Ordinal))}");

        // Panel orchestrator
        _panelService = new PanelService(_configStore, _pluginHost);

        // Load config up-front so the settings window (and anything else touching
        // CurrentConfig) works before the panel has ever been opened.
        _panelService.Initialize();

        // Palette must be in place before any window is created.
        ThemeManager.Apply(_panelService.CurrentConfig.Theme);

        // Win32 shell: hotkey + tray icon
        _shell = new AppShell(_panelService);
        _shell.SettingsRequested += OnSettingsRequested;
        _shell.ReloadRequested += OnReloadRequested;
        _shell.ExitRequested += OnExitRequested;
        _shell.Initialize();

        Log.Info("Decklet started.");
    }

    private void OnSettingsRequested()
    {
        if (_panelService is null)
        {
            Log.Warn("Settings requested before the panel service was ready — ignored.");
            return;
        }

        Log.Info("Opening settings window.");
        try
        {
            var window = new SettingsWindow(_panelService);
            Log.Info("Settings window created, showing modal.");
            window.ShowDialog();
            Log.Info("Settings window closed.");
        }
        catch (Exception ex)
        {
            Log.Error("Failed to open the settings window.", ex);
        }
    }

    private bool _reloadingPlugins;

    private void OnReloadRequested()
    {
        // PluginHost.Reload() unloads collectible ALCs and forces several full GC
        // rounds — seconds of work. Never run that on the UI thread: it freezes the
        // whole app and (with the tray menu's low-level mouse hook active) janks the
        // system-wide pointer. Background it, then refresh config on the dispatcher.
        if (_pluginHost is null || _panelService is null)
        {
            return;
        }

        if (_reloadingPlugins)
        {
            Log.Info("Reload already in progress — ignored.");
            return;
        }

        _reloadingPlugins = true;
        Log.Info("Reloading plugins…");
        Task.Run(() => _pluginHost.Reload())
            .ContinueWith(t =>
            {
                _reloadingPlugins = false;
                if (t.IsFaulted)
                {
                    Log.Error("Reload failed.", t.Exception);
                    return;
                }

                _panelService.Reload();
                Log.Info("Reloaded plugins + config.");
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnExitRequested()
    {
        Log.Info("Exit requested via tray.");
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _shell?.Dispose();
            _pluginHost?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Exception during shutdown", ex);
        }
        base.OnExit(e);
    }
}
