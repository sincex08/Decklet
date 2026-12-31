using System;
using System.IO;
using System.Linq;
using System.Windows;
using Decklet.App.Services;
using Decklet.App.Theming;
using Decklet.Contracts;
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
    private Services.PluginUpdateCoordinator? _pluginUpdates;
    private Services.HostUpdateCoordinator? _hostUpdates;
    private ConfigStore? _configStore;
    private PluginHost? _pluginHost;
    private PanelService? _panelService;
    private SettingsWindow? _settingsWindow;
    private DateTime _lastErrorBalloonAt = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Last-resort global handler — log and swallow so we never hard-crash.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled AppDomain exception", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled dispatcher exception", args.Exception);
            // Swallowing keeps the app alive, but the user must still learn that
            // something went wrong — throttled so a repeating fault cannot spam the tray.
            args.Handled = true;
            if (DateTime.UtcNow - _lastErrorBalloonAt > TimeSpan.FromSeconds(10))
            {
                _lastErrorBalloonAt = DateTime.UtcNow;
                var message = args.Exception.Message;
                _shell?.ShowBalloonTip("Decklet 发生错误",
                    $"操作未能完成：{(message.Length > 120 ? message[..120] + "…" : message)}（详情见日志）");
            }
        };

        var dataDir = DataPaths.Resolve();
        Log.Init(dataDir);
        Log.Info($"Decklet starting. Data dir: {dataDir}");

        _configStore = new ConfigStore(dataDir);

        // All plugins are folders under <data>/plugins. PluginHost seeds the preinstalled
        // plugins (manifests marked defaultEnabled, such as Cliphopper, are switched on by
        // default) and the enabled.json file on first discovery — no built-ins here.
        var pluginsDir = Path.Combine(dataDir, "plugins");
        _pluginHost = new PluginHost(pluginsDir);
        // Panel orchestrator. Create it before loading plugins so their Initialize sees the
        // real host services (tray notifications that open the plugin's settings, data dir).
        _panelService = new PanelService(_configStore, _pluginHost);
        _pluginHost.HostServicesFactory =
            (pluginId, logger) => _panelService.CreatePluginHostServices(pluginId, logger);
        _panelService.PluginSettingsRequested += (_, pluginId) => OpenPluginSettings(pluginId);
        _pluginHost.DiscoverAndLoad();

        // Log what actually registered so a missing provider is obvious in the log file
        // instead of only surfacing as "no provider for action type" when a button is clicked.
        Log.Info($"Action providers available ({_pluginHost.ActionProviders.Count}): {string.Join(", ", _pluginHost.ActionProviders.Keys.OrderBy(k => k, StringComparer.Ordinal))}");

        // Plugin update feed: the settings page checks/installs on demand, and one silent
        // check runs a few seconds after startup (24 h cache in <data>/plugin-update-state.json).
        // DECKLET_PLUGIN_INDEX_URL points the updater at a different index (a local HTTP server
        // while testing a release); unset means the public repo's "plugins" release.
        var indexOverride = Environment.GetEnvironmentVariable("DECKLET_PLUGIN_INDEX_URL");
        _pluginUpdates = new PluginUpdateCoordinator(
            _pluginHost,
            Path.Combine(dataDir, "plugin-update-state.json"),
            indexUrl: Uri.TryCreate(indexOverride, UriKind.Absolute, out var overrideUri) ? overrideUri : null);
        _pluginUpdates.Changed += (_, _) => Dispatcher.BeginInvoke(new Action(() => _settingsWindow?.OnPluginUpdatesChanged()));
        _panelService.AttachPluginUpdates(_pluginUpdates);

        // Host update feed: GitHub "latest" release of the public repo. DECKLET_RELEASES_URL
        // points at another endpoint while testing (a local server serving a release document).
        var releasesOverride = Environment.GetEnvironmentVariable("DECKLET_RELEASES_URL");
        _hostUpdates = new Services.HostUpdateCoordinator(
            Path.Combine(dataDir, "host-update-state.json"),
            releasesUrl: Uri.TryCreate(releasesOverride, UriKind.Absolute, out var releasesUri) ? releasesUri : null,
            // Explicit: the coordinator lives in App but the service must compare against
            // the running Decklet, not against whatever assembly happens to default it.
            currentVersion: typeof(App).Assembly.GetName().Version);
        _hostUpdates.Changed += (_, _) => Dispatcher.BeginInvoke(new Action(() => _settingsWindow?.OnHostUpdatesChanged()));
        _hostUpdates.FoundUpdate += release => Dispatcher.BeginInvoke(new Action(() => OnHostUpdateFound(release)));
        _panelService.AttachHostUpdates(_hostUpdates);

        // Load config up-front so the settings window (and anything else touching
        // CurrentConfig) works before the panel has ever been opened.
        _panelService.Initialize();

        // Palette must be in place before any window is created.
        ThemeManager.Apply(_panelService.CurrentConfig.Theme);
        // "跟随系统" must also follow a theme change made while Decklet is running
        // (Windows quick-settings dark-mode toggle raises UserPreferenceChanged).
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Win32 shell: hotkey + tray icon
        _shell = new AppShell(_panelService);
        _shell.SettingsRequested += OnSettingsRequested;
        _shell.ReloadRequested += OnReloadRequested;
        _shell.ExitRequested += OnExitRequested;
        _shell.Initialize();

        Log.Info("Decklet started.");
        // One silent check per source after startup; both honour the 24 h caches written by
        // the previous run, so a machine that is restarted all day makes ~1 request/day each.
        if (_panelService.CurrentConfig.AutoCheckUpdates)
        {
            _pluginUpdates.StartBackgroundCheck(TimeSpan.FromSeconds(5), TimeSpan.FromHours(24));
            _hostUpdates.StartBackgroundCheck(TimeSpan.FromSeconds(8), TimeSpan.FromHours(24));
        }
    }

    private void OnSettingsRequested()
        => OpenSettings(panel: null);

    /// <summary>Balloon for a newer Decklet found by the background check; click opens the update card.</summary>
    private void OnHostUpdateFound(Platform.HostReleaseInfo release)
    {
        if (_settingsWindow is { IsVisible: true })
            return; // the settings page is already showing the update card
        _shell?.ShowBalloonTip("Decklet 有新版本", $"v{release.Version} 可以下载了，点击查看。",
            onClick: () => OpenSettings("General"));
    }

    /// <summary>
    /// Opens (or reuses) the settings window, optionally landing on a named panel:
    /// "General" / "Plugins".
    /// </summary>
    private void OpenSettings(string? panel)
    {
        if (_panelService is null)
        {
            Log.Warn("Settings requested before the panel service was ready — ignored.");
            return;
        }

        Log.Info("Opening settings window.");
        try
        {
            // The tray menu has no disabled state, so two quick clicks used to stack two
            // modal settings windows. Reuse the open one instead.
            if (_settingsWindow is { IsLoaded: true })
            {
                if (panel is not null)
                {
                    _settingsWindow.NavigateTo(panel);
                }
                _settingsWindow.Activate();
                return;
            }

            var window = new SettingsWindow(_panelService);
            _settingsWindow = window;
            if (panel is not null)
            {
                window.Loaded += (_, _) => window.NavigateTo(panel);
            }
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null;
            };
            Log.Info("Settings window created, showing modal.");
            window.ShowDialog();
            Log.Info("Settings window closed.");
        }
        catch (Exception ex)
        {
            Log.Error("Failed to open the settings window.", ex);
        }
    }

    /// <summary>
    /// Opens a plugin's own settings window (used by clicking a plugin notification).
    /// Reuses an open settings window; otherwise opens Settings and waits for it to load.
    /// </summary>
    private void OpenPluginSettings(string pluginId)
    {
        if (_panelService is null || string.IsNullOrWhiteSpace(pluginId))
            return;

        try
        {
            if (_settingsWindow is { IsLoaded: true })
            {
                _settingsWindow.Activate();
                _settingsWindow.OpenPluginSettings(pluginId);
                return;
            }

            var window = new SettingsWindow(_panelService);
            _settingsWindow = window;
            window.Loaded += (_, _) => window.OpenPluginSettings(pluginId);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null;
            };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to open settings for plugin '{pluginId}'.", ex);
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
                    _panelService.NotifyUser("重新加载失败",
                        t.Exception?.InnerException?.Message ?? "详情见日志。");
                    return;
                }

                _panelService.Reload();
                Log.Info("Reloaded plugins + config.");
                var pluginCount = _pluginHost.LoadedPlugins.Count;
                var errorCount = _pluginHost.LoadErrors.Count;
                var summary = $"已加载 {pluginCount} 个插件，面板共有 {_panelService.ActionProviders.Count} 个按钮";
                _panelService.NotifyUser("插件已重新加载",
                    errorCount > 0 ? $"{summary}，{errorCount} 个加载失败（见设置页）。" : $"{summary}。");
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
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            // Stop plugins (and their background services) while the shell is still able
            // to show notifications on the UI thread.
            _pluginHost?.Dispose();
            _shell?.Dispose();
            _pluginUpdates?.Dispose();
            _hostUpdates?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Exception during shutdown", ex);
        }
        base.OnExit(e);
    }

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.VisualStyle))
            return;
        if (_panelService?.CurrentConfig.Theme != AppTheme.System)
            return;

        Dispatcher.BeginInvoke(new Action(() => ThemeManager.Apply(AppTheme.System)));
    }

}
