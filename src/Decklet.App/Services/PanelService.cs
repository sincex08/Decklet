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

    private Settings? _config;
    private PanelWindow? _panel;
    private ForegroundInfo _lastForeground = new(IntPtr.Zero, string.Empty, string.Empty, false);

    /// <summary>Raised when the user changes the hotkey in settings so AppShell can re-register.</summary>
    public event EventHandler<string>? HotkeyChanged;

    public PanelService(ConfigStore configStore, PluginHost pluginHost)
    {
        _configStore = configStore;
        _pluginHost = pluginHost;
        _hostServices = new AppHostServices();
    }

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

    /// <summary>Enabled plugin action providers, one per panel button.</summary>
    public IReadOnlyDictionary<string, IActionProvider> ActionProviders => _pluginHost.ActionProviders;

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
        return _pluginHost.ActionProviders.Values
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
            }
            else if (!string.IsNullOrEmpty(result.Message))
            {
                Log.Info($"Action '{name}': {result.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Action '{name}' threw exception.", ex);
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

    // ── IHostServices implementation ──────────────────────────────────────────

    /// <summary>
    /// Host services handed to plugins. Reuses Core's <see cref="Log"/> and a WinForms
    /// clipboard / prompt implementation (no WPF dependency so plugin calls are safe
    /// from any thread).
    /// </summary>
    private sealed class AppHostServices : IHostServices
    {
        public IDeckletLogger Logger => _logger;
        private static readonly IDeckletLogger _logger = new DeckletLoggerAdapter();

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
            return Task.Run(() =>
                System.Windows.Forms.MessageBox.Show(
                    message, title,
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Information,
                    System.Windows.Forms.MessageBoxDefaultButton.Button1,
                    System.Windows.Forms.MessageBoxOptions.DefaultDesktopOnly));
        }

        public Task<string?> ShowInputDialogAsync(string title, string? defaultValue = null)
        {
            return Task.Run(() =>
            {
                using var form = new System.Windows.Forms.Form
                {
                    Text = title,
                    Width = 440,
                    Height = 180,
                    StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
                    FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
                    MaximizeBox = false,
                    MinimizeBox = false,
                    ShowInTaskbar = false,
                };
                var textBox = new System.Windows.Forms.TextBox
                {
                    Left = 12, Top = 12, Width = 400, Text = defaultValue ?? string.Empty,
                };
                var ok = new System.Windows.Forms.Button
                {
                    Text = "OK", DialogResult = System.Windows.Forms.DialogResult.OK,
                    Left = 240, Top = 55, Width = 80,
                };
                var cancel = new System.Windows.Forms.Button
                {
                    Text = "取消", DialogResult = System.Windows.Forms.DialogResult.Cancel,
                    Left = 332, Top = 55, Width = 80,
                };
                form.Controls.Add(textBox);
                form.Controls.Add(ok);
                form.Controls.Add(cancel);
                form.AcceptButton = ok;
                form.CancelButton = cancel;
                return form.ShowDialog() == System.Windows.Forms.DialogResult.OK ? textBox.Text : null;
            });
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
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(2000);
            return string.IsNullOrEmpty(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }
}
