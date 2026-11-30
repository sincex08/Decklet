using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Decklet.App.Controls;
using Decklet.App.Services;
using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.App;

/// <summary>
/// Transparent, borderless popup panel shown near the cursor. Displays one grid slot
/// per enabled plugin <see cref="IActionProvider"/>. Keyboard shortcuts: Esc closes,
/// 1–9 select directly, arrow keys navigate, Enter executes the focused slot.
/// Clicking anywhere outside the window (Deactivated) closes it.
/// </summary>
public partial class PanelWindow : Window, INotifyPropertyChanged
{
    private readonly PanelService _panelService;
    private readonly ForegroundInfo _foreground;
    private readonly List<IActionProvider> _providers;
    private readonly PanelSettings _panelSettings;

    private readonly List<SlotButton> _slotButtons = new();
    private int _focusedIndex = -1;
    private bool _closing;

    public event Action<IActionProvider>? ActionExecuted;

    public PanelWindow(
        PanelService panelService,
        List<IActionProvider> providers,
        ForegroundInfo foreground,
        PanelSettings panelSettings)
    {
        _panelService = panelService;
        _providers = providers;
        _foreground = foreground;
        _panelSettings = panelSettings;

        InitializeComponent();
        DataContext = this;

        BuildSlots();
        PositionNearCursor();
    }

    // ── INotifyPropertyChanged (simple, no framework) ─────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ── Bindable properties ───────────────────────────────────────────────────

    public string SceneName => "Decklet";

    public string ProcessInfo
    {
        get
        {
            var process = string.IsNullOrEmpty(_foreground.ProcessName)
                ? "Unknown"
                : _foreground.ProcessName;
            var dir = _panelService.ResolveEffectiveDirectory(_foreground);
            return string.IsNullOrEmpty(dir) ? process : $"{process}  ·  {dir}";
        }
    }

    public int Columns => Math.Max(1, _panelSettings.Columns);

    public double PanelOpacity
    {
        get
        {
            var o = _panelSettings.Opacity;
            if (o < 0.1) o = 0.1;
            if (o > 1.0) o = 1.0;
            return o;
        }
    }

    // ── Slot construction ─────────────────────────────────────────────────────

    private void BuildSlots()
    {
        SlotsGrid.Children.Clear();
        _slotButtons.Clear();

        var columns = Columns;
        var buttonSize = Math.Max(40, _panelSettings.ButtonSize);

        for (int i = 0; i < _providers.Count; i++)
        {
            var provider = _providers[i];
            var descriptor = provider.Descriptor;
            var slot = new SlotButton
            {
                Icon = descriptor.Icon ?? "⚡",
                Label = descriptor.DisplayName,
                Index = (i < 9) ? i + 1 : 0,
                SlotSize = buttonSize,
                Tag = provider,
                ToolTip = descriptor.Description,
            };
            slot.Click += OnSlotClick;
            // The visual tree is a custom template, so the WPF automation peer has no
            // text to report. Give it the action name for screen readers and UI tests.
            System.Windows.Automation.AutomationProperties.SetName(slot, descriptor.DisplayName);
            _slotButtons.Add(slot);
            SlotsGrid.Children.Add(slot);
        }

        // Ensure at least one row worth of columns so UniformGrid lays out correctly.
        SlotsGrid.Columns = columns;
    }

    // ── Positioning ───────────────────────────────────────────────────────────

    private void PositionNearCursor()
    {
        // Position with SetWindowPos in PHYSICAL pixels instead of assigning
        // Window.Left/Top in DIPs. Mixing the two coordinate spaces is what put the
        // panel off-screen at 150% scaling: LayoutTransform / TransformFromDevice is
        // unavailable before the first render, so the DIP conversion silently
        // degenerated to identity while the cursor and work area were physical.
        GetCursorPos(out var pt);

        Dispatcher.BeginInvoke(new Action(() =>
        {
            // With SizeToContent the first pass can still report zeros. Force layout so
            // the measured size is real before clamping.
            UpdateLayout();

            var screen = System.Windows.Forms.Screen.FromPoint(
                new System.Drawing.Point(pt.X, pt.Y));
            var workArea = screen.WorkingArea; // physical pixels

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                Log.Warn("PanelWindow: no HWND yet, skipping positioning.");
                return;
            }

            // Ask the OS for the real pixel size instead of converting WPF's DIP size:
            // the DIP→device matrix is not available before the first render, and
            // guessing it silently falls back to identity at 150% scaling.
            if (!GetWindowRect(hwnd, out var rect))
            {
                Log.Warn("PanelWindow: GetWindowRect failed, skipping positioning.");
                return;
            }

            int width = Math.Max(1, rect.Right - rect.Left);
            int height = Math.Max(1, rect.Bottom - rect.Top);

            int left = pt.X;
            int top = pt.Y;

            if (left + width > workArea.Right) left = workArea.Right - width;
            if (left < workArea.Left) left = workArea.Left;
            if (top + height > workArea.Bottom) top = workArea.Bottom - height;
            if (top < workArea.Top) top = workArea.Top;

            SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

            Log.Info($"PanelWindow: positioned at ({left},{top}) {width}x{height} " +
                     $"(cursor {pt.X},{pt.Y}, work {workArea.Left},{workArea.Top}-{workArea.Right},{workArea.Bottom}).");
        }), DispatcherPriority.Loaded);
    }

    // ── Event handlers ────────────────────────────────────────────────────────

    private void OnSlotClick(object sender, RoutedEventArgs e)
    {
        if (sender is SlotButton slot && slot.Tag is IActionProvider provider)
        {
            ExecuteAndClose(provider);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Any close path (button, Esc, Deactivated, empty-area click) goes through here,
        // so this is the one reliable place to latch the state used by OnDeactivated.
        _closing = true;
        base.OnClosing(e);
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // Deactivated can fire again while the window is already closing (e.g. when
        // ExecuteAndClose closed us and the focus returns to the previous window).
        // Calling Close() at that point throws InvalidOperationException.
        if (_closing) return;
        Close();
    }

    private void OnBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Click on empty padding area → close.
        if (e.OriginalSource == RootBorder)
            Close();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                break;

            case Key.D1: case Key.D2: case Key.D3:
            case Key.D4: case Key.D5: case Key.D6:
            case Key.D7: case Key.D8: case Key.D9:
            {
                int idx = (int)e.Key - (int)Key.D1;
                if (idx < _slotButtons.Count)
                {
                    e.Handled = true;
                    ExecuteAndClose(_providers[idx]);
                }
                break;
            }

            case Key.Left:
                e.Handled = true;
                MoveFocus(-1);
                break;
            case Key.Right:
                e.Handled = true;
                MoveFocus(+1);
                break;
            case Key.Up:
                e.Handled = true;
                MoveFocus(-Columns);
                break;
            case Key.Down:
                e.Handled = true;
                MoveFocus(+Columns);
                break;

            case Key.Enter:
            case Key.Space:
                if (_focusedIndex >= 0 && _focusedIndex < _slotButtons.Count)
                {
                    e.Handled = true;
                    ExecuteAndClose(_providers[_focusedIndex]);
                }
                break;
        }
    }

    private void MoveFocus(int delta)
    {
        if (_slotButtons.Count == 0) return;

        int next = _focusedIndex + delta;
        if (next < 0) next = 0;
        if (next >= _slotButtons.Count) next = _slotButtons.Count - 1;

        _focusedIndex = next;
        _slotButtons[next].Focus();
    }

    private void ExecuteAndClose(IActionProvider provider)
    {
        // Raise the event before closing so subscribers can execute the action.
        _closing = true;
        ActionExecuted?.Invoke(provider);
        Close();
    }

    /// <summary>
    /// Brings the panel to the foreground and gives it keyboard focus.
    /// </summary>
    /// <remarks>
    /// The panel is shown from a WM_HOTKEY handler, so Decklet is not the foreground
    /// process. Windows' foreground lock then silently ignores a plain Activate() or
    /// SetForegroundWindow() call, leaving our window visible but without focus — which
    /// kills the 1-9 / arrow / Enter / Esc shortcuts that are the main way to use it.
    /// Attaching to the current foreground thread's input queue lifts that restriction
    /// for the duration of the call.
    /// </remarks>
    public void ForceForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero
            ? 0
            : GetWindowThreadProcessId(foreground, out _);

        uint thisThread = GetCurrentThreadId();
        bool attached = false;

        try
        {
            if (foregroundThread != 0 && foregroundThread != thisThread)
            {
                attached = AttachThreadInput(thisThread, foregroundThread, true);
            }

            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            SetFocus(hwnd);

            Activate();
            Focus();
        }
        catch (Exception ex)
        {
            Log.Warn($"PanelWindow: could not take foreground focus ({ex.Message})");
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(thisThread, foregroundThread, false);
            }
        }
    }

    // ── Win32 ─────────────────────────────────────────────────────────────────

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
