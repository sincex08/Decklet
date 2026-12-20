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
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Decklet.App.Controls;
using Decklet.App.Services;
using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.App;

/// <summary>
/// Transparent, borderless popup panel shown near the cursor (or centred). Displays
/// one grid slot per enabled plugin <see cref="IActionProvider"/>. Keyboard shortcuts:
/// Esc closes, 1–9 select directly, arrow keys navigate, Enter executes the focused
/// slot. The title bar has an explicit close button; blank areas drag the window.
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
    private readonly long _shownAt = Environment.TickCount64;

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

        ApplyBackgroundOpacity();
        BuildSlots();
        PositionNearCursor();

        // Whenever the panel gains activation (after ForceForeground, or on the user's
        // first click when the foreground lock won), park keyboard focus on the first
        // slot so Enter / arrows work immediately instead of needing a second click.
        Activated += OnPanelActivated;

        // Launcher-style dismissal: clicking anywhere else (another app, the tray,
        // the desktop) closes the panel instead of leaving a topmost strip on screen.
        Deactivated += OnPanelDeactivated;
    }

    /// <summary>
    /// True once a close was triggered by losing activation (as opposed to Esc, the
    /// ✕ button or an action). PanelService reads it to keep tray clicks toggling.
    /// </summary>
    public bool ClosedByDeactivation { get; private set; }

    private void OnPanelDeactivated(object? sender, EventArgs e)
    {
        // Action execution restores the previous foreground window on purpose, and
        // ForceForeground's AttachThreadInput can churn activation right after Show;
        // neither is a dismissal.
        if (_closing || Environment.TickCount64 - _shownAt < 300)
        {
            return;
        }

        ClosedByDeactivation = true;
        Close();
    }

    private void OnPanelActivated(object? sender, EventArgs e)
    {
        if (_closing || _focusedIndex >= 0 || _slotButtons.Count == 0) return;
        _slotButtons[0].Focus();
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
                ? "未知"
                : _foreground.ProcessName;

            // When the panel is invoked while Decklet itself is the foreground process
            // (e.g. right after a tray click), the title would read "Decklet Decklet".
            // Suppress the redundant process label in that case.
            if (string.Equals(process, "Decklet", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            // The title used to append the active Explorer directory via
            // ResolveEffectiveDirectory(), which spawns powershell.exe and waits up to
            // 2 seconds. When the panel was opened from the tray, Explorer is the
            // foreground process, so this ran on the UI thread and delayed the panel
            // by ~1.5-2s (the hotkey path, with a normal app in front, skipped it).
            // That cosmetic detail is not worth the stall — show only the process name.
            return process;
        }
    }

    public Visibility ProcessInfoVisibility
        => string.IsNullOrEmpty(ProcessInfo) ? Visibility.Collapsed : Visibility.Visible;

    public int Columns => Math.Max(1, _panelSettings.Columns);

    public double PanelOpacity
    {
        get
        {
            var o = _panelSettings.Opacity;
            // Match the settings slider's floor (OpacitySlider Minimum=0.4). The old 0.1
            // floor let a corrupted config render a ghost panel the user couldn't read.
            if (o < 0.4) o = 0.4;
            if (o > 1.0) o = 1.0;
            return o;
        }
    }

    // Transparency must affect only the backdrop — binding the root Border's Opacity
    // faded title/slot text too and destroyed contrast at low settings. We clone the
    // panel background brush (window is AllowsTransparency, so brush opacity really
    // shows the desktop through) and scale the drop shadow to match.
    private void ApplyBackgroundOpacity()
    {
        var opacity = PanelOpacity;
        if (opacity >= 1.0) return;

        if (TryFindResource("PanelBackgroundBrush") is System.Windows.Media.Brush sourceBrush)
        {
            var faded = sourceBrush.Clone();
            faded.Opacity = opacity;
            RootBorder.Background = faded;
        }

        if (RootBorder.Effect is DropShadowEffect shadow)
            shadow.Opacity = 0.22 * opacity;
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
                // Slot labels can be ellipsised at small button sizes (48px fits ~3 CJK
                // chars), so the tooltip must always carry the full name, not just the
                // plugin-supplied description.
                ToolTip = string.IsNullOrWhiteSpace(descriptor.Description)
                    ? descriptor.DisplayName
                    : $"{descriptor.DisplayName}\n{descriptor.Description}",
            };
            slot.Click += OnSlotClick;
            // Keep _focusedIndex in step with the real keyboard focus: Tab / Shift+Tab
            // and mouse clicks all move focus without going through MoveFocus().
            slot.GotKeyboardFocus += OnSlotGotKeyboardFocus;
            // The visual tree is a custom template, so the WPF automation peer has no
            // text to report. Give it the action name for screen readers and UI tests.
            System.Windows.Automation.AutomationProperties.SetName(slot, descriptor.DisplayName);
            _slotButtons.Add(slot);
            SlotsGrid.Children.Add(slot);
        }

        // Ensure at least one row worth of columns so UniformGrid lays out correctly.
        SlotsGrid.Columns = columns;
    }

    private void OnSlotGotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        var index = _slotButtons.IndexOf((SlotButton)sender);
        if (index >= 0) _focusedIndex = index;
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
            // A burst toggle can close this window before the queued position callback
            // runs; touching Opacity on a closing window throws (seen 2026-12-01 09:23).
            if (_closing)
            {
                return;
            }

            try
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

                int left;
                int top;
                if (_panelSettings.FollowMouse)
                {
                    left = pt.X;
                    top = pt.Y;
                }
                else
                {
                    // Fixed mode: centered in the monitor's work area.
                    left = workArea.Left + ((workArea.Right - workArea.Left) - width) / 2;
                    top = workArea.Top + ((workArea.Bottom - workArea.Top) - height) / 2;
                }

                if (left + width > workArea.Right) left = workArea.Right - width;
                if (left < workArea.Left) left = workArea.Left;
                if (top + height > workArea.Bottom) top = workArea.Bottom - height;
                if (top < workArea.Top) top = workArea.Top;

                SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

                Log.Info($"PanelWindow: positioned at ({left},{top}) {width}x{height} " +
                         $"(cursor {pt.X},{pt.Y}, work {workArea.Left},{workArea.Top}-{workArea.Right},{workArea.Bottom}).");
            }
            finally
            {
                // The window starts at Opacity 0 (see XAML) so the first visible frame is
                // already at its final position — otherwise it flashes at the default
                // position for one frame before SetWindowPos moves it.
                Opacity = 1;
            }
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
        // Single latch for every close path (close button, Esc, slot action).
        _closing = true;
        base.OnClosing(e);
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Empty areas (padding, title row) DRAG the window. Slot buttons and the
        // close button bubble mouse-down up to this handler too, so walk the visual
        // tree and leave those to their own Click handling.
        if (e.OriginalSource is not Visual source) return;

        var node = source;
        while (node is not null && !ReferenceEquals(node, RootBorder))
        {
            if (node is SlotButton || node is System.Windows.Controls.Primitives.ButtonBase) return;
            node = VisualTreeHelper.GetParent(node) as Visual;
        }

        try
        {
            DragMove();
            e.Handled = true;
        }
        catch (InvalidOperationException)
        {
            // DragMove throws when the left button is no longer pressed (e.g. a
            // synthetic activation click) — safe to ignore.
        }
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
                // Ctrl+1 / Alt+1 / Win+1 belong to the foreground app's habits, not
                // to the panel — only bare digits launch slots.
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
                    break;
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
                MoveFocus(-1, wrap: true);
                break;
            case Key.Right:
                e.Handled = true;
                MoveFocus(+1, wrap: true);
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
                // Focus may have moved to the ✕ button (Tab) — _focusedIndex still
                // names the last slot, so a window-level Enter here must not launch it.
                if (Keyboard.FocusedElement is SlotButton
                    && _focusedIndex >= 0
                    && _focusedIndex < _slotButtons.Count)
                {
                    e.Handled = true;
                    ExecuteAndClose(_providers[_focusedIndex]);
                }
                break;
        }
    }

    private void MoveFocus(int delta, bool wrap = false)
    {
        if (_slotButtons.Count == 0) return;

        int next = _focusedIndex + delta;
        if (next < 0) next = wrap ? _slotButtons.Count - 1 : 0;
        if (next >= _slotButtons.Count) next = wrap ? 0 : _slotButtons.Count - 1;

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
    /// The panel is shown from a WM_HOTKEY handler or a tray click, so Decklet is
    /// usually not the foreground process and Windows' foreground lock silently
    /// ignores a plain Activate()/SetForegroundWindow(). Attaching to the current
    /// foreground thread's input queue lifts that restriction.
    /// Best effort, SINGLE synchronous attempt: attaching couples our input queue
    /// with the foreground thread's — and on the tray path that thread is Explorer,
    /// which is busy right after a tray click. A delayed detach (~150ms, tried on
    /// 2026-12-01 to fix a permission-revert race) stalled the whole UI thread for
    /// seconds there, and six retries made it worse. Without focus the panel is
    /// still fully usable by mouse (and the close button / drag work); keyboard
    /// shortcuts engage once the user clicks the panel once.
    /// </remarks>
    public void ForceForeground()
    {
        if (TryTakeForeground())
        {
            return;
        }

        Log.Info("PanelWindow: shown without keyboard focus (foreground lock); click the panel once to enable shortcuts.");
    }

    private bool TryTakeForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var foreground = GetForegroundWindow();
        if (foreground == hwnd)
        {
            return true;
        }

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
            // Detach synchronously. Windows re-validates the foreground permission
            // while processing the activation messages, and an immediate detach can
            // let the grant revert — but keeping the threads attached any longer
            // couples our message processing to the foreground thread (Explorer on
            // the tray path), which stalled panel display for seconds. Focus is
            // deliberately best-effort; usability never depends on it.
            if (attached)
            {
                AttachThreadInput(thisThread, foregroundThread, false);
            }
        }

        return GetForegroundWindow() == hwnd;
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
