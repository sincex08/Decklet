using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Decklet.App.Services;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Platform;

namespace Decklet.App;

public partial class App : Application
{
    public const int HotkeyMessageId = 0x4C4B;

    public App()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private Mutex? _singleInstance;
    private ConfigStore _store = null!;
    private PanelService _panel = null!;
    private NativeShell _shell = null!;
    private GlobalHotkey? _hotkey;
    private string _hotkeyText = "";

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        _singleInstance = new Mutex(true, @"Local\Decklet.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            Decklet.Platform.Win32.NativeMethods.MessageBox(IntPtr.Zero,
                "Decklet 已在运行，请查看系统托盘。", "Decklet", 0x40);
            desktop.Shutdown();
            return;
        }
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) => Teardown();

        InstallCrashGuards();

        var root = DataPaths.ResolveRoot();
        Log.Init(Path.Combine(root, "logs"));
        Log.Info($"Decklet v{typeof(App).Assembly.GetName().Version} 启动，数据目录 {root}");
        Autostart.FixPathIfEnabled(Environment.ProcessPath ?? "");

        _store = new ConfigStore(root);
        var config = _store.LoadAll();
        ApplyTheme(config.Settings.Theme);

        // 原生消息窗口：热键/托盘宿主（框架无关）
        _shell = new NativeShell();
        _shell.Hotkey += id => { if (id == HotkeyMessageId) Dispatcher.UIThread.Post(() => _panel.Toggle()); };
        _shell.TrayActivated += () => Dispatcher.UIThread.Post(() => _panel.Toggle());
        _shell.TrayRightClick += () => Dispatcher.UIThread.Post(_shell.ShowMenu);
        _shell.MenuCommand += OnTrayMenu;
        _shell.SetMenu("设置…", "显示面板", "打开数据文件夹", "重新加载配置", null, "退出", "彻底退出（含看门狗）");
        _shell.SetTray(TrayIconFactory.CreateIco(), "Decklet 快板");

        _panel = new PanelService(_store);
        _panel.Initialize(config);
        _panel.HotkeyChanged += text => Dispatcher.UIThread.Post(() => RegisterHotkey(text));

        RegisterHotkey(config.Settings.Hotkey);
        Log.Info("启动完成");

        if (Environment.GetEnvironmentVariable("DECKLET_SELFTEST") == "settings")
            Dispatcher.UIThread.Post(ShowSettings);

        // 自测钩子：解析当前前台资源管理器目录并落日志（Shell COM 链路验证）
        if (Environment.GetEnvironmentVariable("DECKLET_SELFTEST") == "dir")
        {
            var fg = Foreground.Get();
            Log.Info($"自测 dir：前台 {fg.ProcessName} hwnd={fg.Hwnd}");
            Log.Info($"自测 dir：前台解析 {ExplorerDirectory.GetForegroundFolder(fg.Hwnd) ?? "(null)"}");
            var found = 0;
            _ = Decklet.Platform.Win32.NativeMethods.EnumWindows((h, _) =>
            {
                var sb = new System.Text.StringBuilder(64);
                _ = Decklet.Platform.Win32.NativeMethods.GetClassName(h, sb, 64);
                if (sb.ToString() is not ("CabinetWClass" or "ExploreWClass")) return true;
                found++;
                Log.Info($"自测 dir：窗口 {h}（{sb}）→ {ExplorerDirectory.GetForegroundFolder(h) ?? "(null)"}");
                return true;
            }, IntPtr.Zero);
            Log.Info($"自测 dir：资源管理器窗口数 {found}");
            // Pulse 适配器自测：找到 Pulse 主窗口直接解析
            _ = Decklet.Platform.Win32.NativeMethods.EnumWindows((h, _) =>
            {
                var proc = Decklet.Platform.FolderSource.GetProcessName(h);
                if (!string.Equals(proc, "pulse", StringComparison.OrdinalIgnoreCase)) return true;
                var sb = new System.Text.StringBuilder(256);
                _ = Decklet.Platform.Win32.NativeMethods.GetWindowText(h, sb, 256);
                if (sb.Length == 0) return true;   // 跳过隐藏的辅助窗口
                Log.Info($"自测 dir：Pulse 窗口 {h}（{sb}）→ {Decklet.Platform.FolderSource.GetForegroundFolder(h) ?? "(null)"}");
                return true;
            }, IntPtr.Zero);
        }

        // 自测钩子：激活一个资源管理器窗口后伪造热键消息，端到端验证面板目录回填
        if (Environment.GetEnvironmentVariable("DECKLET_SELFTEST") == "panel")
        {
            var firstExplorer = IntPtr.Zero;
            _ = Decklet.Platform.Win32.NativeMethods.EnumWindows((h, _) =>
            {
                var sb = new System.Text.StringBuilder(64);
                _ = Decklet.Platform.Win32.NativeMethods.GetClassName(h, sb, 64);
                if (sb.ToString() is not ("CabinetWClass" or "ExploreWClass")) return true;
                firstExplorer = h;
                return false;
            }, IntPtr.Zero);
            if (firstExplorer != IntPtr.Zero)
            {
                Decklet.Platform.Win32.NativeMethods.SwitchToThisWindow(firstExplorer, false);
                Thread.Sleep(400);
            }
            Log.Info($"自测 panel：激活资源管理器 {firstExplorer}");
            Dispatcher.UIThread.Post(() => _panel.Toggle(firstExplorer), DispatcherPriority.Background);
        }
    }

    private void OnTrayMenu(int index)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (index)
            {
                case 0: ShowSettings(); break;
                case 1: _panel.Toggle(); break;
                case 2: OpenFolder(_store.Root); break;
                case 3:
                    _panel.ReloadFromDisk();
                    _shell.Notify("Decklet", "配置已重新加载。");
                    Log.Info("托盘触发：配置已重新加载");
                    break;
                case 5: ShutdownApp(); break;
                case 6:
                    // 彻底退出：关掉看门狗再退，否则一分钟内会被计划任务拉回来
                    if (Watchdog.IsEnabled())
                    {
                        Watchdog.SetEnabled(false, Environment.ProcessPath ?? "");
                        Log.Info("托盘：彻底退出（看门狗已关闭）");
                    }
                    ShutdownApp();
                    break;
            }
        });
    }

    private static void OpenFolder(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("打开数据文件夹失败", ex); }
    }

    private void ShutdownApp()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void Teardown()
    {
        _hotkey?.Dispose();
        _shell.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch { /* 已释放/abandoned 均可 */ }
    }

    // ───────────────────────── 热键 ─────────────────────────

    private void RegisterHotkey(string text)
    {
        _hotkey?.Dispose();
        _hotkey = null;
        _hotkey = GlobalHotkey.TryRegister(_shell.Hwnd, HotkeyMessageId, text);
        if (_hotkey is null)
            Decklet.Platform.Win32.NativeMethods.MessageBox(IntPtr.Zero,
                $"快捷键「{text}」无法解析或被占用。请在设置中修改热键。", "Decklet 快板", 0x30);
        else
        {
            _hotkeyText = text;
            _panel.OnHotkeyRegistered(text);
        }
    }

    /// <summary>设置窗口打开期间暂停全局热键（捕获框内按下当前组合键会直接触发面板，导致改不回来）。</summary>
    internal void SuspendHotkey()
    {
        _hotkey?.Dispose();
        _hotkey = null;
        Log.Info("全局热键已暂停（设置窗口打开）");
    }

    internal void ResumeHotkey() => RegisterHotkey(_hotkeyText);

    // ───────────────────────── 设置窗口 ─────────────────────────

    private SettingsWindow? _settingsWindow;

    internal void ShowSettings()
    {
        SuspendHotkey();
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_store, OnSettingsSaved, OnSettingsClosed);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        else
        {
            _settingsWindow.RefreshFromStore();
            _settingsWindow.Activate();
        }
    }

    private void OnSettingsSaved()
    {
        _panel.ReloadFromDisk();   // 热键变化经 HotkeyChanged 自动重注册
        ApplyTheme(_store.LoadAll().Settings.Theme);
        Log.Info("设置界面保存：配置已重载");
    }

    private void OnSettingsClosed()
    {
        // 关闭即恢复热键（保存过的热键文本已在 ReloadFromDisk→HotkeyChanged 更新）
        Dispatcher.UIThread.Post(() =>
        {
            var current = _store.LoadAll().Settings.Hotkey;
            if (!string.Equals(current, _hotkeyText, StringComparison.OrdinalIgnoreCase))
                _hotkeyText = current;
            ResumeHotkey();
        });
    }

    // ───────────────────────── 主题 ─────────────────────────

    private void ApplyTheme(string themeSetting)
    {
        RequestedThemeVariant = UiThemeParser.Parse(themeSetting) switch
        {
            UiTheme.Light => ThemeVariant.Light,
            UiTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,   // 跟随系统
        };
        Log.Info($"主题已应用：{RequestedThemeVariant}");
    }

    /// <summary>常驻工具的保命护栏（ADR D8）：UI 异常落日志不退出，后台异常不崩进程。</summary>
    private static void InstallCrashGuards()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error("UI 线程异常（已吞掉，进程保活）", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Error("未处理异常", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "未知"));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("后台任务异常", e.Exception);
            e.SetObserved();
        };
    }
}
