using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Decklet.App.Services;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Core.Parsing;
using Decklet.Platform;
using Decklet.Platform.Win32;

namespace Decklet.App;

/// <summary>
/// 唤起面板：场景卡组 / openTerminal 选择页双模式。深色浮层不随主题（瞬时出现，深色对比最稳）。
/// 闪影对策（ADR D9）：先停屏外显示，新内容渲染完成后定位到光标处再现身。
/// </summary>
public partial class PanelWindow : Window
{
    private readonly PanelService _service;
    private List<SlotVm> _slots = new();
    private double _targetOpacity = 0.97;

    private List<TerminalRule> _pickerRules = new();
    private Action<TerminalRule>? _onPick;

    public PanelWindow(PanelService service)
    {
        _service = service;
        InitializeComponent();

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => { if (IsVisible) Hide(); };
        Opened += (_, _) =>
        {
            // 不出现在 Alt+Tab 列表
            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            _ = NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_TOOLWINDOW);
        };
    }

    internal void ShowScene(Scene? scene, AppConfig config, ForegroundInfo fg)
    {
        ResetPicker();
        HintText.Text = "Esc 关闭 · 数字键直选";
        var actions = config.Actions;
        var ids = scene?.Actions ?? new List<string>();

        _slots = new List<SlotVm>(ids.Count);
        foreach (var id in ids)
        {
            if (actions.TryGetValue(id, out var def))
                _slots.Add(new SlotVm(_slots.Count + 1, def));
            else
                Log.Warn($"场景 {scene?.Id} 引用了不存在的动作: {id}");
        }

        SceneNameText.Text = scene?.Name is { Length: > 0 } name ? name : "全局";
        ProcText.Text = fg.ProcessName.Length > 0 ? "· " + fg.ProcessName : "";
        DirText.Text = "";
        NoticeText.Text = "";
        NoticeText.IsVisible = false;

        SlotsGrid.Columns = Math.Max(1, config.Settings.Panel.Columns);
        SlotsGrid.Children.Clear();
        foreach (var vm in _slots)
        {
            var button = new Button
            {
                Classes = { "slot" },
                Width = config.Settings.Panel.ButtonSize,
                Height = config.Settings.Panel.ButtonSize,
                DataContext = vm,
            };
            ToolTip.SetTip(button, vm.Tooltip);
            button.Click += OnSlotClick;
            SlotsGrid.Children.Add(button);
        }
        EmptyHint.IsVisible = _slots.Count == 0;

        _targetOpacity = config.Settings.Panel.Opacity;
        BeginShow();
        if (SlotsGrid.Children.Count > 0)
            SlotsGrid.Children[0].Focus();
    }

    /// <summary>openTerminal 多条命中：面板原地切换为指令选择页（数字键/点击/方向键+回车）。</summary>
    internal void ShowCommandPicker(string directory, List<TerminalRule> rules, Action<TerminalRule> onPick)
    {
        _pickerRules = rules;
        _onPick = onPick;
        _slots = new List<SlotVm>();

        var name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar));
        SceneNameText.Text = "选择要运行的指令";
        ProcText.Text = "· " + (string.IsNullOrEmpty(name) ? directory : name);
        DirText.Text = "";
        HintText.Text = "Esc 取消 · 数字键直选";
        NoticeText.IsVisible = false;

        SlotsGrid.Columns = 1;
        SlotsGrid.Children.Clear();
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = (i + 1).ToString(), FontSize = 10, Foreground = Brush.Parse("#97A0B4"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            content.Children.Add(new TextBlock
            {
                Text = rule.Command, Foreground = Brush.Parse("#EAEDF5"), MaxWidth = 360,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            });
            content.Children.Add(new TextBlock
            {
                Text = rule.DetectFile, FontSize = 10, Foreground = Brush.Parse("#828A9C"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var button = new Button
            {
                Classes = { "picker" },
                Content = content,
                Tag = rule,
            };
            ToolTip.SetTip(button, $"{rule.DetectFile} → {rule.Command}");
            button.Click += OnSlotClick;
            SlotsGrid.Children.Add(button);
        }
        EmptyHint.IsVisible = false;
        BeginShow();
        if (SlotsGrid.Children.Count > 0)
            SlotsGrid.Children[0].Focus();
    }

    /// <summary>资源管理器前台时异步补上"当前生效目录"（Shell COM 解析较慢，不阻塞面板弹出）。</summary>
    internal void ShowEffectiveDirectory(string? dir)
    {
        DirText.Text = string.IsNullOrEmpty(dir) ? "" : "· " + dir;
        Log.Info($"面板目录回填: {dir ?? "(null)"}");
    }

    /// <summary>面板内联提示（如 openTerminal 无匹配）；托盘气泡易被系统通知设置拦截，反馈放在用户眼前。</summary>
    internal void ShowNotice(string message)
    {
        NoticeText.Text = message;
        NoticeText.IsVisible = true;
    }

    private void ResetPicker()
    {
        _onPick = null;
        _pickerRules = new List<TerminalRule>();
    }

    private void Pick(TerminalRule rule)
    {
        var callback = _onPick;
        ResetPicker();
        Hide();
        callback?.Invoke(rule);
    }

    // ───────────────────────── 显示时序 ─────────────────────────

    /// <summary>先屏外显示（滞留帧合成在屏外不可见），新内容渲染完再移到光标处并恢复不透明度。</summary>
    private void BeginShow()
    {
        Opacity = 0;
        Position = new PixelPoint(-32000, -32000);
        Show();
        Activate();
        Dispatcher.UIThread.Post(() =>
            Dispatcher.UIThread.Post(FinishShow, DispatcherPriority.Background),
            DispatcherPriority.Render);
    }

    private void FinishShow()
    {
        if (!IsVisible) return;
        PositionAtCursor();
        Opacity = _targetOpacity;
    }

    /// <summary>定位到光标所在显示器工作区并钳制（ScreenInfo 输出 DIP，×RenderScaling 转物理像素）。</summary>
    private void PositionAtCursor()
    {
        if (!ScreenInfo.GetCursorWorkArea(out var cursor, out var work))
            return;

        var scale = RenderScaling;
        var w = Bounds.Width * scale;
        var h = Bounds.Height * scale;
        var x = cursor.X * scale + 14;
        var y = cursor.Y * scale + 14;
        var left = work.Left * scale;
        var top = work.Top * scale;
        var right = (work.Left + work.Width) * scale;
        var bottom = (work.Top + work.Height) * scale;

        if (x + w > right) x = right - w;
        if (y + h > bottom) y = bottom - h;
        if (x < left) x = left;
        if (y < top) y = top;

        Position = new PixelPoint((int)x, (int)y);
    }

    // ───────────────────────── 交互 ─────────────────────────

    private void OnSlotClick(object? sender, RoutedEventArgs e)
    {
        if (_onPick is not null)
        {
            if (sender is Button { Tag: TerminalRule rule })
                Pick(rule);
            return;
        }
        if (sender is Button { DataContext: SlotVm { Action: { } def } })
            _service.ExecuteAction(def);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ResetPicker();
            Hide();
            e.Handled = true;
            return;
        }

        if (e.Key is >= Key.D1 and <= Key.D9)
        {
            var idx = (int)e.Key - (int)Key.D1;
            e.Handled = true;
            if (_onPick is not null)
            {
                if (idx < _pickerRules.Count)
                    Pick(_pickerRules[idx]);
                return;
            }
            if (idx < _slots.Count && _slots[idx].Action is { } def)
                _service.ExecuteAction(def);
            return;
        }

        // 回车执行当前焦点按钮（方向键移动焦点由键盘导航默认提供）
        if (e.Key is Key.Enter or Key.Space)
        {
            if (this.GetLogicalDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsKeyboardFocusWithin) is { } focused)
            {
                focused.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, focused));
                e.Handled = true;
            }
        }
    }
}
