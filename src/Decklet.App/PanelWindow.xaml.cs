using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Decklet.App.Services;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Platform;
using Decklet.Platform.Win32;

namespace Decklet.App;

public partial class PanelWindow : Window
{
    private readonly PanelService _service;
    private List<SlotVm> _slots = new();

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
        if (((FrameworkElement)sender).DataContext is SlotVm { Action: { } def })
            _service.ExecuteAction(def);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }

        if (e.Key is >= Key.D1 and <= Key.D9)
        {
            var idx = (int)e.Key - (int)Key.D1;
            if (idx < _slots.Count && _slots[idx].Action is { } def)
            {
                e.Handled = true;
                _service.ExecuteAction(def);
            }
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible)
            Hide();
    }
}
