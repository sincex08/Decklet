using Avalonia.Threading;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Matching;
using Decklet.Core.Models;
using Decklet.Platform;

namespace Decklet.App.Services;

/// <summary>
/// 面板编排：热键/托盘 → 重读配置 → 抓前台 → 场景匹配 → 显示卡组 → 派发执行。
/// </summary>
public sealed class PanelService
{
    private readonly ConfigStore _store;
    private readonly ActionExecutor _executor;
    private PanelWindow? _window;
    private AppConfig _config = null!;
    private IntPtr _lastForeground;
    private string _registeredHotkey = "";

    /// <summary>热键文本变化时通知宿主重注册（App 订阅）。</summary>
    public event Action<string>? HotkeyChanged;

    public PanelService(ConfigStore store)
    {
        _store = store;
        _executor = new ActionExecutor(store);
    }

    public void Initialize(AppConfig config)
    {
        _config = config;
        _window = new PanelWindow(this);
    }

    public void Toggle(IntPtr? foregroundOverride = null)
    {
        var w = _window;
        if (w is null) return;

        if (w.IsVisible)
        {
            w.Hide();
            return;
        }

        ReloadFromDisk();

        var fg = Foreground.Get();
        if (foregroundOverride is { } forced && forced != IntPtr.Zero)
            fg = new ForegroundInfo(forced, "explorer", null, false);   // 自测钩子用
        _lastForeground = fg.Hwnd;
        var scene = SceneMatcher.Match(_config.Scenes.Scenes, fg.ProcessName);
        Log.Info($"唤起面板：前台 {fg.ProcessName} → 场景 {scene?.Id ?? "(未匹配)"}");
        w.ShowScene(scene, _config, fg);
        ResolveEffectiveDirectory(fg);
    }

    private int _showGeneration;

    /// <summary>前台是文件管理器（资源管理器/Pulse）时异步解析当前目录，补显在面板标题栏（面板已先弹出，不阻塞）。</summary>
    private void ResolveEffectiveDirectory(ForegroundInfo fg)
    {
        var generation = ++_showGeneration;
        var w = _window;
        var hwnd = fg.Hwnd;
        var processName = fg.ProcessName;
        if (!string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(processName, "pulse", StringComparison.OrdinalIgnoreCase))
            return;
        Task.Run(() =>
        {
            var dir = FolderSource.GetForegroundFolder(hwnd);
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _showGeneration && w is { IsVisible: true })
                    w.ShowEffectiveDirectory(dir);
                else
                    Log.Info($"面板目录回填跳过：gen={generation}/{_showGeneration} visible={w?.IsVisible} dir={dir ?? "(null)"}");
            });
        });
    }

    /// <summary>重读磁盘配置；热键文本变化时触发重注册。</summary>
    public void ReloadFromDisk()
    {
        _config = _store.LoadAll();
        if (!string.Equals(_config.Settings.Hotkey, _registeredHotkey, StringComparison.OrdinalIgnoreCase))
            HotkeyChanged?.Invoke(_config.Settings.Hotkey);
    }

    public void OnHotkeyRegistered(string text) => _registeredHotkey = text;

    public void ExecuteAction(ActionDefinition action)
    {
        if (action.Type == ActionType.OpenTerminal)
        {
            ExecuteOpenTerminal(action);
            return;
        }

        var prev = _lastForeground;
        Log.Info($"执行动作 [{action.Id}] {action.Name}");
        try { _window?.Hide(); } catch { /* 隐藏失败不阻断执行 */ }
        Task.Run(() => _executor.Execute(action, prev));
    }

    /// <summary>openTerminal：后台解析目录与规则（Shell COM），再按 0/1/多命中分流。面板此时保持打开。</summary>
    private void ExecuteOpenTerminal(ActionDefinition action)
    {
        Log.Info($"解析 openTerminal [{action.Id}]");
        var fg = _lastForeground;
        Task.Run(() =>
        {
            var resolution = OpenTerminalResolver.Resolve(action, fg);
            Dispatcher.UIThread.Post(() => OnTerminalResolved(action, resolution));
        });
    }

    private void OnTerminalResolved(ActionDefinition action, TerminalResolution resolution)
    {
        var w = _window;
        if (w is null) return;

        if (resolution.Error is { } error)
        {
            Log.Warn($"openTerminal 未执行: {error}");
            w.ShowNotice(error);   // 面板内提示，气泡受系统通知设置影响不可靠
            return;                // 面板保持打开，可改选其他动作
        }

        if (resolution.Matches.Count == 1)
        {
            var rule = resolution.Matches[0];
            Log.Info($"openTerminal 唯一命中 [{action.Id}] {rule.DetectFile}");
            w.Hide();
            Task.Run(() => _executor.RunTerminal(action, resolution.Directory, rule));
            return;
        }

        Log.Info($"openTerminal 多条命中 [{action.Id}]：{string.Join("、", resolution.Matches.Select(m => m.DetectFile))}");
        w.ShowCommandPicker(resolution.Directory!, resolution.Matches,
            rule => Task.Run(() => _executor.RunTerminal(action, resolution.Directory, rule)));
    }
}
