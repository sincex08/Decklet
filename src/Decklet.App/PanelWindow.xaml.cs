using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Decklet.App.Services;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Core.Parsing;
using Decklet.Platform;
using Decklet.Platform.Win32;

namespace Decklet.App;

public partial class PanelWindow : Window
{
    private readonly PanelService _service;
    private List<SlotVm> _slots = new();

    private static readonly Brush PickerNumberBrush = new SolidColorBrush(Color.FromRgb(0x97, 0xA0, 0xB4));
    private static readonly Brush PickerCommandBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xED, 0xF5));
    private static readonly Brush PickerFileBrush = new SolidColorBrush(Color.FromRgb(0x82, 0x8A, 0x9C));

    private List<TerminalRule> _pickerRules = new();
    private Action<TerminalRule>? _onPick;

    public PanelWindow(PanelService service)
    {
        _service = service;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    /// <summary>提前创建窗口句柄（保持隐藏），供热键注册使用。</summary>
    public IntPtr EnsureHandle() => new WindowInteropHelper(this).EnsureHandle();

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        // 不出现在 Alt+Tab 列表
        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        _ = NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TOOLWINDOW);

        // EnsureHandle() 预创建句柄时 PresentationSource.FromVisual 尚为 null，
        // 必须用 FromHwnd 取消息源，否则热键消息钩子装不上
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == App.HotkeyMessageId)
        {
            handled = true;
            _ = Dispatcher.BeginInvoke(() => _service.Toggle());
        }
        return IntPtr.Zero;
    }

    internal void ShowScene(Scene? scene, AppConfig config, ForegroundInfo fg)
    {
        ResetPicker();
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
        NoticeText.Visibility = Visibility.Collapsed;

        SlotsGrid.Columns = Math.Max(1, config.Settings.Panel.Columns);
        SlotsGrid.Children.Clear();
        foreach (var vm in _slots)
        {
            var button = new Button
            {
                Style = (Style)Resources["SlotButtonStyle"],
                Width = config.Settings.Panel.ButtonSize,
                Height = config.Settings.Panel.ButtonSize,
                Margin = new Thickness(3),
                DataContext = vm,
                ToolTip = vm.Tooltip,
            };
            button.Click += OnSlotClick;
            SlotsGrid.Children.Add(button);
        }
        EmptyHint.Visibility = _slots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Show() 后的首帧合成的是滞留旧画面（上次场景，全透明度），且发生在新位置；
        // 先停到屏外显示（滞留帧合成在屏外不可见），等新内容渲染完再移回光标处
        Opacity = 0;
        Left = -32000;
        Top = -32000;
        Show();
        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            UpdateLayout();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!IsVisible) return;
                PositionAtCursor();
                Opacity = config.Settings.Panel.Opacity;
                if (SlotsGrid.Children.Count > 0)
                    ((UIElement)SlotsGrid.Children[0]).Focus();
            });
        });
    }

    /// <summary>资源管理器前台时异步补上"当前生效目录"（Shell COM 解析较慢，不阻塞面板弹出）。</summary>
    internal void ShowEffectiveDirectory(string? dir) =>
        DirText.Text = string.IsNullOrEmpty(dir) ? "" : "· " + dir;

    /// <summary>面板内联提示（如 openTerminal 无匹配）；托盘气泡易被系统通知设置拦截，反馈放在用户眼前。</summary>
    internal void ShowNotice(string message)
    {
        NoticeText.Text = message;
        NoticeText.Visibility = Visibility.Visible;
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

        SlotsGrid.Columns = 1;
        SlotsGrid.Children.Clear();
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock
            {
                Text = (i + 1).ToString(), FontSize = 10, Foreground = PickerNumberBrush,
                Width = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0)
            });
            content.Children.Add(new TextBlock
            {
                Text = rule.Command, Foreground = PickerCommandBrush, MaxWidth = 360,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = rule.DetectFile, FontSize = 10, Foreground = PickerFileBrush,
                Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center
            });

            var button = new Button
            {
                Style = (Style)Resources["PickerButtonStyle"],
                Content = content,
                Tag = rule,
                ToolTip = $"{rule.DetectFile} → {rule.Command}",
            };
            button.Click += OnSlotClick;
            SlotsGrid.Children.Add(button);
        }
        EmptyHint.Visibility = Visibility.Collapsed;
        if (SlotsGrid.Children.Count > 0)
            ((UIElement)SlotsGrid.Children[0]).Focus();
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

    private void PositionAtCursor()
    {
        if (!ScreenInfo.GetCursorWorkArea(out var cursor, out var work))
            return;

        var w = ActualWidth;
        var h = ActualHeight;
        var x = cursor.X + 14;
        var y = cursor.Y + 14;

        if (x + w > work.Left + work.Width) x = work.Left + work.Width - w;
        if (y + h > work.Top + work.Height) y = work.Top + work.Height - h;
        if (x < work.Left) x = work.Left;
        if (y < work.Top) y = work.Top;

        Left = x;
        Top = y;
    }

    private void OnSlotClick(object sender, RoutedEventArgs e)
    {
        if (_onPick is not null)
        {
            if (((FrameworkElement)sender).Tag is TerminalRule rule)
                Pick(rule);
            return;
        }
        if (((FrameworkElement)sender).DataContext is SlotVm { Action: { } def })
            _service.ExecuteAction(def);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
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
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible)
            Hide();
    }
}
