using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Decklet.Contracts;
using Decklet.Core;
using Decklet.Platform;

namespace Decklet.App.Services;

/// <summary>
/// Orchestrates the action panel in v2. There is no scene / action-instance / composite
/// model any more: every enabled <see cref="IActionProvider"/> contributed by a plugin is
/// one button on the panel. Clicking a button calls the provider directly.
/// </summary>
public sealed class PanelService
{
    private readonly ConfigStore _configStore;
    private readonly PluginHost _pluginHost;
    private readonly IHostServices _hostServices;
    private readonly List<IActionProvider> _externalProviders = new();

    private Settings? _config;
    private PanelWindow? _panel;
    private long _deactivatedCloseAt;
    private ForegroundInfo _lastForeground = new(IntPtr.Zero, string.Empty, string.Empty, false);

    /// <summary>Raised when the user changes the hotkey in settings so AppShell can re-register.</summary>
    public event EventHandler<string>? HotkeyChanged;

    /// <summary>插件更新协调器（检查 / 安装 / 缓存上次结果）；设置页经此访问。由 App 注入，可空。</summary>
    public PluginUpdateCoordinator? PluginUpdates { get; private set; }

    /// <summary>由 App 在启动时注入插件更新协调器；为 null 时设置页不显示在线插件区域。</summary>
    public void AttachPluginUpdates(PluginUpdateCoordinator coordinator)
        => PluginUpdates = coordinator;

    /// <summary>主程序更新协调器（检查 / 下载 / 启动安装包）；设置页经此访问。由 App 注入，可空。</summary>
    public HostUpdateCoordinator? HostUpdates { get; private set; }

    /// <summary>由 App 在启动时注入主程序更新协调器；为 null 时设置页隐藏「软件更新」卡片。</summary>
    public void AttachHostUpdates(HostUpdateCoordinator coordinator)
        => HostUpdates = coordinator;

    /// <summary>
    /// Set by AppShell to route <see cref="IHostServices.ShowNotificationAsync"/> to the
    /// tray balloon instead of a modal dialog. Signature: (title, message, onClick).
    /// Must be invoked on the UI thread.
    /// </summary>
    public Action<string, string, Action?>? BalloonNotifier
    {
        get => _balloonNotifier;
        set
        {
            _balloonNotifier = value;
            if (value is not null)
                FlushPendingNotifications(value);
        }
    }

    private Action<string, string, Action?>? _balloonNotifier;
    private readonly List<(string Title, string Message, Action? OnClick)> _pendingNotifications = new();

    /// <summary>
    /// Background services start while plugins load, before the tray shell exists. Keep
    /// their early notifications (e.g. a Bluetooth start failure) until AppShell installs
    /// the balloon notifier so they surface as a balloon rather than a modal dialog.
    /// Runs on the UI thread.
    /// </summary>
    private void FlushPendingNotifications(Action<string, string, Action?> notifier)
    {
        if (_pendingNotifications.Count == 0)
            return;
        var pending = _pendingNotifications.ToArray();
        _pendingNotifications.Clear();
        foreach (var (title, message, onClick) in pending)
            InvokeNotifier(notifier, title, message, onClick);
    }

    /// <summary>Raised when the user clicks a notification belonging to a plugin.</summary>
    public event EventHandler<string>? PluginSettingsRequested;

    internal void RequestPluginSettings(string pluginId)
        => PluginSettingsRequested?.Invoke(this, pluginId);

    public PanelService(ConfigStore configStore, PluginHost pluginHost)
    {
        _configStore = configStore;
        _pluginHost = pluginHost;
        _hostServices = new AppHostServices(this);
    }

    /// <summary>
    /// Host services for one plugin: logs under the plugin's scope, exposes the real data
    /// directory, and makes notification clicks open that plugin's settings window.
    /// </summary>
    public IHostServices CreatePluginHostServices(string pluginId, IDeckletLogger? logger = null)
        => new AppHostServices(this, pluginId, logger ?? new DeckletLoggerAdapter());

    /// <summary>Currently configured hotkey string (e.g. <c>"Ctrl+Shift+Space"</c>).</summary>
    public string CurrentHotkeyText => CurrentConfig.Hotkey;

    /// <summary>
    /// Current settings snapshot. Loads from disk on first access so callers such as the
    /// settings window never see a null config when they run before the panel has been
    /// opened for the first time.
    /// </summary>
    public Settings CurrentConfig
    {
        get
        {
            if (_config is null)
            {
                Reload();
            }

            return _config!;
        }
    }

    /// <summary>
    /// Every enabled panel button's provider: plugin actions plus App-embedded external
    /// actions (<see cref="RegisterExternalAction"/>), unordered snapshot. Callers that
    /// need panel order use <see cref="GetOrderedProviders"/>.
    /// </summary>
    public IReadOnlyList<IActionProvider> ActionProviders
    {
        get
        {
            // A background reload swaps the plugin provider set while the UI stays
            // responsive; enumeration can throw for an instant. Treat that as "no actions"
            // — the next read sees the rebuilt set.
            try
            {
                return _pluginHost.ActionProviders.Values.Concat(_externalProviders).ToList();
            }
            catch (InvalidOperationException)
            {
                Log.Warn("PanelService: provider set changed during read (reload in progress).");
                return [];
            }
        }
    }

    /// <summary>
    /// Registers a panel action contributed by an App-embedded module (not a plugin
    /// assembly). Registered actions persist across <see cref="ReloadPlugins"/> and are
    /// ordered together with plugin actions.
    /// </summary>
    public void RegisterExternalAction(IActionProvider provider)
    {
        var typeId = provider.Descriptor?.TypeId;
        if (string.IsNullOrWhiteSpace(typeId))
        {
            Log.Warn("PanelService: external action has no TypeId; ignored.");
            return;
        }

        if (_externalProviders.Any(p =>
                string.Equals(p.Descriptor.TypeId, typeId, StringComparison.Ordinal)))
        {
            Log.Warn($"PanelService: duplicate external action TypeId '{typeId}' ignored.");
            return;
        }

        _externalProviders.Add(provider);
        Log.Info($"PanelService: external action '{typeId}' registered.");
    }

    /// <summary>ConfigStore reference, exposed for the settings window.</summary>
    public ConfigStore ConfigStore => _configStore;

    /// <summary>Host services handed to plugin-owned settings views.</summary>
    public IHostServices HostServices => _hostServices;

    // ── Plugin management (settings window "插件管理" page) ────────────────────

    /// <summary>Plugins currently loaded (enabled and disabled).</summary>
    public IReadOnlyList<PluginInfo> LoadedPlugins => _pluginHost.LoadedPlugins;

    /// <summary>Plugin folders that failed to load, with the reason.</summary>
    public IReadOnlyList<PluginLoadError> PluginLoadErrors => _pluginHost.LoadErrors;

    /// <summary>Folder scanned for third-party plugins.</summary>
    public string PluginsRootDir => _pluginHost.PluginsRootDir;

    /// <summary>Whether a plugin is enabled (enabled plugins contribute panel buttons).</summary>
    public bool IsPluginEnabled(string pluginId) => _pluginHost.IsPluginEnabled(pluginId);

    /// <summary>Action-provider count for the plugin card badge.</summary>
    public int GetPluginActionCount(string pluginId) => _pluginHost.GetActionCount(pluginId);

    /// <summary>Enable or disable a plugin; disabled plugins stay imported but contribute no buttons.</summary>
    public PluginOperationResult SetPluginEnabled(string pluginId, bool enabled)
    {
        var result = _pluginHost.SetPluginEnabled(pluginId, enabled);
        return result;
    }

    /// <summary>Gets the plugin instance so the settings window can open its own management view.</summary>
    public bool TryGetPluginInstance(string pluginId, out IDeckletPlugin instance)
        => _pluginHost.TryGetPluginInstance(pluginId, out instance);

    /// <summary>Installs a plugin from a folder on disk. Returns a user-facing outcome.</summary>
    public PluginOperationResult InstallPluginFromFolder(string sourceFolder)
    {
        var result = _pluginHost.InstallFromFolder(sourceFolder);
        if (result.Success) Reload();
        return result;
    }

    /// <summary>Installs a plugin from a <c>.zip</c> archive. Returns a user-facing outcome.</summary>
    public PluginOperationResult InstallPluginFromArchive(string archivePath)
    {
        var result = _pluginHost.InstallFromArchive(archivePath);
        if (result.Success) Reload();
        return result;
    }

    /// <summary>Removes a plugin from disk.</summary>
    public PluginOperationResult UninstallPlugin(string pluginId)
    {
        var result = _pluginHost.Uninstall(pluginId);
        if (result.Success) Reload();
        return result;
    }

    /// <summary>
    /// Re-scans the plugin directory and re-registers every plugin. Called after a
    /// plugin's settings window closes, because its configuration (and therefore the set
    /// of panel buttons it contributes) may have changed.
    /// </summary>
    public void ReloadPlugins() => _pluginHost.Reload();

    /// <summary>
    /// Panel button order: the ids listed in <see cref="PanelSettings.SlotOrder"/> come
    /// first (in that order), then any actions the user has not ordered yet — newly
    /// installed plugins — in TypeId order. Slot position decides the number-key
    /// shortcut (slots 1-9 map to keys 1-9). Also drives the settings preview card so it
    /// always matches what the panel will show.
    /// </summary>
    public List<IActionProvider> GetOrderedProviders()
    {
        var order = CurrentConfig.Panel.SlotOrder;

        return ActionProviders
            .OrderBy(p =>
            {
                var index = order.IndexOf(p.Descriptor.TypeId);
                return index >= 0 ? index : int.MaxValue;
            })
            .ThenBy(p => p.Descriptor.TypeId, StringComparer.Ordinal)
            .ToList();
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public void Initialize()
    {
        Reload();
    }

    /// <summary>Reloads settings from disk. Plugins are reloaded separately via the tray menu.</summary>
    public void Reload()
    {
        _config = _configStore.LoadSettings();
        Log.Info("PanelService: config loaded.");
    }

    // ── Panel toggle (hotkey handler) ─────────────────────────────────────────

    /// <summary>
    /// Makes the panel visible without ever closing an already-open one. Used by
    /// paths where the user asked for the panel explicitly (second launch, tray),
    /// as opposed to the hotkey's toggle semantics.
    /// </summary>
    public void Show()
    {
        // A tray click while the panel is open deactivates (and thereby closes) the
        // panel BEFORE this call arrives, so a plain Toggle() would re-open it and
        // the tray would lose its toggle semantics. Treat a just-collapsed panel as
        // "was visible" and do nothing.
        if (_deactivatedCloseAt > 0 && Environment.TickCount64 - _deactivatedCloseAt < 600)
        {
            _deactivatedCloseAt = 0;
            return;
        }

        if (_panel is not null && _panel.IsVisible)
        {
            try
            {
                _panel.ForceForeground();
            }
            catch (Exception ex)
            {
                Log.Warn($"PanelService: could not re-foreground the open panel: {ex.Message}");
            }
            return;
        }

        Toggle();
    }

    public void Toggle()
    {
        if (_panel is not null && _panel.IsVisible)
        {
            var closing = _panel;
            _panel = null;
            try
            {
                closing.Close();
            }
            catch (Exception ex)
            {
                // WPF windows may already be mid-teardown when toggles arrive in a burst.
                Log.Error("PanelService: failed to close the panel.", ex);
            }
            return;
        }

        // Refresh settings each time so edits in the settings window take effect.
        Reload();

        var providers = GetOrderedProviders();
        if (providers.Count == 0)
        {
            Log.Warn("PanelService: no enabled plugin actions to show.");
            NotifyUser("Decklet", "面板没有可显示的按钮：请在「设置 → 插件」中启用至少一个插件。");
            return;
        }

        _lastForeground = ForegroundCapture.Get();

        // Show panel near cursor. The panel renders one button per provider.
        var opening = new PanelWindow(this, providers, _lastForeground, CurrentConfig.Panel);
        opening.ActionExecuted += OnPanelActionExecuted;
        // Only null the field when THIS window closes. Without the identity guard, a
        // stale window's delayed Closed event would null the field that already points
        // at a freshly opened panel (burst-toggle race).
        opening.Closed += (sender, _) =>
        {
            if (ReferenceEquals(_panel, sender))
            {
                _panel = null;
            }
            if (sender is PanelWindow { ClosedByDeactivation: true })
            {
                _deactivatedCloseAt = Environment.TickCount64;
            }
        };
        _panel = opening;
        try
        {
            opening.Show();

            // Decklet is not the foreground process when opened via hotkey or tray, and
            // Windows' foreground lock would leave the panel visible but unfocused — which
            // breaks the 1-9 / arrow / Enter / Esc shortcuts. ForceForeground lifts the
            // lock. (The earlier tray delay came from a synchronous powershell call in
            // ProcessInfo, now removed — not from this focus grab.)
            opening.ForceForeground();
        }
        catch (Exception ex)
        {
            Log.Error("PanelService: failed to show the panel.", ex);
            try
            {
                opening.Close();
            }
            catch
            {
                // Window may already be dead; nothing further to do.
            }
            if (ReferenceEquals(_panel, opening))
            {
                _panel = null;
            }
        }
    }

    private void OnPanelActionExecuted(IActionProvider provider)
    {
        // The panel closes itself before invoking this.
        _ = ExecuteActionAsync(provider);
    }

    // ── Action dispatch ───────────────────────────────────────────────────────

    public async Task ExecuteActionAsync(IActionProvider provider, CancellationToken ct = default)
    {
        var name = provider.Descriptor.DisplayName;
        try
        {
            var context = new ActionContext
            {
                Foreground = _lastForeground,
                Services = _hostServices,
                CancellationToken = ct,
            };
            var result = await provider.ExecuteAsync(context).ConfigureAwait(false);

            if (!result.Success)
            {
                Log.Warn($"Action '{name}' failed: {result.Message}");
                ShowActionFailure(name, string.IsNullOrWhiteSpace(result.Message)
                    ? "执行失败，详情见日志。"
                    : result.Message);
            }
            else if (!string.IsNullOrEmpty(result.Message))
            {
                Log.Info($"Action '{name}': {result.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Action '{name}' threw exception.", ex);
            ShowActionFailure(name, $"执行出错：{ex.Message}");
        }
    }

    /// <summary>
    /// 用户刚触发的动作失败：托盘气泡短促且常被下一条顶掉、模态对话框无属主会锁死
    /// 全部窗口且被置顶面板遮挡（两个方案都实测翻车）；改用置顶 Toast 呈现。
    /// 异步续体可能不在 UI 线程，统一经 Dispatcher 展示。
    /// </summary>
    private void ShowActionFailure(string action, string message)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        void Show()
        {
            try
            {
                Controls.ToastWindow.Show(action, message, error: true);
            }
            catch (Exception ex)
            {
                Log.Error("PanelService: failure toast failed.", ex);
            }
        }

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Show();
            return;
        }

        dispatcher.BeginInvoke(new Action(Show));
    }

    /// <summary>
    /// Non-blocking user feedback for things the user just triggered (a failed action,
    /// an empty panel). Prefers the tray balloon; falls back to the log so nothing is
    /// ever silently swallowed. Safe from any thread.
    /// </summary>
    public void NotifyUser(string title, string message)
    {
        var notifier = BalloonNotifier;
        if (notifier is null)
        {
            Log.Info($"NotifyUser (no balloon): {title} — {message}");
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            InvokeNotifier(notifier, title, message, null);
            return;
        }

        dispatcher.BeginInvoke(new Action(() => InvokeNotifier(notifier, title, message, null)));
    }

    private static void InvokeNotifier(
        Action<string, string, Action?> notifier, string title, string message, Action? onClick)
    {
        try
        {
            notifier(title, message, onClick);
        }
        catch (Exception ex)
        {
            Log.Error("PanelService: balloon notifier failed.", ex);
        }
    }

    // ── Helpers used by plugins / UI ──────────────────────────────────────────

    /// <summary>
    /// Returns the directory the user is most likely working in for the given foreground
    /// window. Currently handles Windows Explorer; returns <see langword="null"/> otherwise.
    /// </summary>
    public string? ResolveEffectiveDirectory(ForegroundInfo foreground)
    {
        if (foreground.Hwnd == IntPtr.Zero)
            return null;

        if (!string.Equals(foreground.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
            return null;

        return ExplorerDirectoryReader.GetExplorerDirectory(foreground.Hwnd);
    }

    /// <summary>Notifies the service (and AppShell) that the hotkey string changed.</summary>
    public void NotifyHotkeyChanged(string newHotkey)
    {
        HotkeyChanged?.Invoke(this, newHotkey);
    }

    /// <summary>
    /// Tries to register <paramref name="hotkeyText"/> as the global hotkey right now
    /// (restoring the previous one on failure) and reports whether it took effect.
    /// Lets the settings window reject a conflicting combination before saving it.
    /// Installed by AppShell; null in tests / before the shell exists.
    /// </summary>
    public Func<string, bool>? HotkeyValidator { get; set; }

    // ── IHostServices implementation ──────────────────────────────────────────

    /// <summary>
    /// Host services handed to plugins. Reuses Core's <see cref="Log"/> and a WinForms
    /// clipboard / prompt implementation (no WPF dependency so plugin calls are safe
    /// from any thread).
    /// </summary>
    private sealed class AppHostServices : IHostServices, IPluginHostEnvironment
    {
        private readonly PanelService _owner;
        private readonly string? _pluginId;
        private readonly IDeckletLogger _logger;

        public AppHostServices(PanelService owner, string? pluginId = null, IDeckletLogger? logger = null)
        {
            _owner = owner;
            _pluginId = pluginId;
            _logger = logger ?? new DeckletLoggerAdapter();
        }

        public IDeckletLogger Logger => _logger;

        public string DataDirectory => DataPaths.Resolve();

        public Version HostVersion => PluginHost.HostVersion;

        public void SetClipboard(string text)
        {
            RunSta(() => System.Windows.Forms.Clipboard.SetText(text));
        }

        public string? GetClipboard()
        {
            string? result = null;
            RunSta(() =>
            {
                if (System.Windows.Forms.Clipboard.ContainsText())
                    result = System.Windows.Forms.Clipboard.GetText();
            });
            return result;
        }

        public string ResolvePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            var expanded = Environment.ExpandEnvironmentVariables(path);

            // A bare file name such as "notepad.exe" is a PATH lookup, not a path relative
            // to the data folder. Turning it into an absolute path here made Process.Start
            // look for <app dir>\\notepad.exe and fail with Win32 error 2.
            if (!expanded.Contains(Path.DirectorySeparatorChar)
                && !expanded.Contains(Path.AltDirectorySeparatorChar))
            {
                return expanded;
            }

            return Path.IsPathRooted(expanded) ? Path.GetFullPath(expanded) : Path.GetFullPath(expanded);
        }

        public Task ShowNotificationAsync(string title, string message)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return Task.CompletedTask;
            }

            // Prefer the tray balloon (non-modal, theme-consistent). Before AppShell has
            // installed its notifier, queue for delivery once the tray is ready.
            return dispatcher.InvokeAsync(() =>
            {
                var notifier = _owner.BalloonNotifier;
                if (notifier is not null)
                {
                    Action? onClick = _pluginId is null
                        ? null
                        : () => _owner.RequestPluginSettings(_pluginId);
                    InvokeNotifier(notifier, title, message, onClick);
                    return;
                }

                Action? pendingClick = _pluginId is null
                    ? null
                    : () => _owner.RequestPluginSettings(_pluginId);
                _owner._pendingNotifications.Add((title, message, pendingClick));
            }).Task;
        }

        public Task<string?> ShowInputDialogAsync(string title, string? defaultValue = null)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return Task.FromResult<string?>(null);
            }

            return dispatcher.InvokeAsync(() =>
                Decklet.App.Controls.ThemedInputDialog.Show(null, title, defaultValue)).Task;
        }

        private static void RunSta(Action action)
        {
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { Log.Error("Clipboard STA op failed.", ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
    }
}

/// <summary>Adapts the static <see cref="Log"/> class to <see cref="IDeckletLogger"/>.</summary>
internal sealed class DeckletLoggerAdapter : IDeckletLogger
{
    public void Info(string message) => Log.Info(message);
    public void Warn(string message) => Log.Warn(message);
    public void Error(string message, Exception? exception = null) => Log.Error(message, exception);
}

/// <summary>
/// Captures the foreground window. Platform's <c>Foreground</c> class is internal,
/// so the App keeps a minimal copy using the same Win32 calls.
/// </summary>
internal static class ForegroundCapture
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public static ForegroundInfo Get()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return new ForegroundInfo(IntPtr.Zero, string.Empty, string.Empty, false);

        GetWindowThreadProcessId(hwnd, out var pid);
        string processName;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            processName = proc.ProcessName ?? string.Empty;
        }
        catch
        {
            processName = string.Empty;
        }

        return new ForegroundInfo(hwnd, processName, string.Empty, false);
    }
}

/// <summary>
/// Reads the active directory of a Windows Explorer window via the Shell
/// <c>IShellWindows</c> COM API. Returns <see langword="null"/> when not available.
/// </summary>
internal static class ExplorerDirectoryReader
{
    public static string? GetExplorerDirectory(IntPtr hwnd)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \""
                    + "$shell = New-Object -ComObject Shell.Application; "
                    + "$w = $shell.Windows() | Where-Object { $_.HWND -eq " + hwnd.ToInt64() + " }; "
                    + "if ($w) { $w.Document.Folder.Self.Path }\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return null;
            // Drain both pipes concurrently: a blocking ReadToEnd() on stdout alone
            // deadlocks once the stderr pipe's buffer fills, and it never times out.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch { /* already gone */ }
                return null;
            }
            Task.WaitAll(stdout, stderr);
            var output = stdout.Result.Trim();
            return string.IsNullOrEmpty(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }
}
