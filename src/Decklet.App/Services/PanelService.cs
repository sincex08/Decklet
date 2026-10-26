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

    public IntPtr WindowHandle => _window?.EnsureHandle() ?? IntPtr.Zero;

    public void Initialize(AppConfig config)
    {
        _config = config;
        _window = new PanelWindow(this);
        _ = _window.EnsureHandle();
    }

    public void Toggle()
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
        _lastForeground = fg.Hwnd;
        var scene = SceneMatcher.Match(_config.Scenes.Scenes, fg.ProcessName);
        Log.Info($"唤起面板：前台 {fg.ProcessName} → 场景 {scene?.Id ?? "(未匹配)"}");
        w.ShowScene(scene, _config, fg);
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
        var prev = _lastForeground;
        Log.Info($"执行动作 [{action.Id}] {action.Name}");
        try { _window?.Hide(); } catch { /* 隐藏失败不阻断执行 */ }
        Task.Run(() => _executor.Execute(action, prev));
    }
}
