using System.IO;
using System.Threading;
using System.Windows;
using Decklet.App.Services;
using Decklet.App.Tray;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Platform;

namespace Decklet.App;

public partial class App : Application
{
    public const int HotkeyMessageId = 0x4C4B;

    private Mutex? _singleInstance;
    private ConfigStore _store = null!;
    private PanelService _panel = null!;
    private TrayHost _tray = null!;
    private GlobalHotkey? _hotkey;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\Decklet.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Decklet 已在运行，请查看系统托盘。", "Decklet", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        InstallCrashGuards();

        var root = DataPaths.ResolveRoot();
        Log.Init(Path.Combine(root, "logs"));
        Log.Info($"Decklet v{typeof(App).Assembly.GetName().Version} 启动，数据目录 {root}");
        Autostart.FixPathIfEnabled(Environment.ProcessPath ?? "");

        _store = new ConfigStore(root);
        var config = _store.LoadAll();
        ApplyTheme(config.Settings.Theme);

        _panel = new PanelService(_store);
        _panel.HotkeyChanged += ReRegisterHotkey;
        _panel.Initialize(config);

        _tray = new TrayHost(
            exit: () => Shutdown(),
            showPanel: _panel.Toggle,
            reloadConfig: TrayReload,
            showSettings: ShowSettings,
            dataRoot: _store.Root);

        RegisterHotkey(config.Settings.Hotkey);
        Log.Info("启动完成");

        // 自测钩子（DECKLET_SELFTEST=settings）：启动后自动打开设置窗口，供无人值守冒烟验证
        if (Environment.GetEnvironmentVariable("DECKLET_SELFTEST") == "settings")
            Dispatcher.BeginInvoke(ShowSettings);
    }

    private SettingsWindow? _settingsWindow;

    private void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_store, OnSettingsSaved);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        else
        {
            _settingsWindow.RefreshFromStore();
        }
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnSettingsSaved()
    {
        _panel.ReloadFromDisk();   // 热键变化会经 HotkeyChanged 事件自动重注册
        ApplyTheme(_store.LoadAll().Settings.Theme);   // 主题保存后即时生效        Log.Info("设置界面保存：配置已重载");
    }

    // ───────────────────────── 主题 ─────────────────────────

    private ResourceDictionary? _themeDict;

    /// <summary>装配主题字典到 App 资源；设置窗口全部颜色走 DynamicResource，换主题即全局生效。</summary>
    private void ApplyTheme(string themeSetting)
    {
        var light = UiThemeParser.Parse(themeSetting) switch
        {
            UiTheme.Light => true,
            UiTheme.Dark => false,
            _ => SystemTheme.PrefersLight(),
        };
        var uri = new Uri($"pack://application:,,,/Decklet;component/Themes/{(light ? "Light" : "Dark")}.xaml");
        var dict = new ResourceDictionary { Source = uri };
        if (_themeDict is not null)
            Resources.MergedDictionaries.Remove(_themeDict);
        _themeDict = dict;
        Resources.MergedDictionaries.Add(dict);
        ValidateThemeKeys(dict);
        Log.Info($"主题已应用：{(light ? "浅色" : "深色")}（{UiThemeParser.Parse(themeSetting)}）");
    }

    /// <summary>键名打错时 DynamicResource 不报错只回退默认色，启动时校验把问题暴露在日志里。</summary>
    private static void ValidateThemeKeys(ResourceDictionary dict)
    {
        foreach (var key in RequiredThemeKeys)
            if (!dict.Contains(key))
                Log.Warn($"主题资源缺失: {key}");
    }

    private static readonly string[] RequiredThemeKeys =
    [
        "BgWindow", "BgInput", "BgPopup", "BgHover", "BgSelected",
        "BgButton", "BgButtonHover", "BgButtonPressed", "BgPrimary",
        "Border", "BorderAccent", "BorderValid", "BorderInvalid",
        "Text", "TextStrong", "TextLabel", "TextMuted", "TextHint", "TextTabHover"
    ];

    private void TrayReload()
    {
        _panel.ReloadFromDisk();
        _tray.Notify("Decklet", "配置已重新加载。");
        Log.Info("托盘触发：配置已重新加载");
    }

    private void RegisterHotkey(string text)
    {
        _hotkey?.Dispose();
        _hotkey = null;
        _hotkey = GlobalHotkey.TryRegister(_panel.WindowHandle, HotkeyMessageId, text);
        if (_hotkey is null)
            _tray.Notify("快捷键注册失败", $"「{text}」无法解析或被占用。请修改 settings.json 后在托盘菜单点\"重新加载配置\"。");
        else
            _panel.OnHotkeyRegistered(text);
    }

    private void ReRegisterHotkey(string text)
    {
        Log.Info($"检测到热键配置变化 → {text}");
        RegisterHotkey(text);
    }

    /// <summary>常驻工具的保命护栏（ADR D8）：UI 异常落日志不退出。</summary>
    private void InstallCrashGuards()
    {
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("UI 线程异常（已吞掉，进程保活）", ex.Exception);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            Log.Error("未处理异常", ex.ExceptionObject as Exception ?? new Exception(ex.ExceptionObject?.ToString() ?? "未知"));
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            Log.Error("后台任务异常", ex.Exception);
            ex.SetObserved();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _hotkey?.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch { /* 已释放/ abandonded 均可 */ }
        base.OnExit(e);
    }
}
