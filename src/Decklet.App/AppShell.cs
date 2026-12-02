using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Controls;
using Decklet.App.Services;
using Decklet.Core;

// WinForms still ships its own (obsolete) ContextMenu/MenuItem — pin the WPF ones.
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Style = System.Windows.Style;

namespace Decklet.App;

/// <summary>
/// Owns the global hotkey and the system-tray icon.
///
/// The tray icon uses <see cref="NotifyIcon"/> (the officially supported wrapper around
/// Shell_NotifyIcon) rather than hand-rolled P/Invoke: our hand-rolled version returned
/// TRUE from NIM_ADD while the shell never registered the icon, and NIM_QUERY /
/// Shell_NotifyIconGetRect both failed. NotifyIcon handles the struct layout, the
/// NIM_SETVERSION handshake and the DPI-correct icon selection for us.
///
/// The icon itself comes from the assembly's embedded resource, so it also works in a
/// single-file publish (where the exe carries no extractable RT_ICON entries).
///
/// A separate message-only Win32 window still exists purely to receive WM_HOTKEY.
/// </summary>
internal sealed class AppShell : IDisposable
{
    private const string ClassName = "DeckletAppShellWindow";
    private const int HotkeyId = 0xB001;

    private IntPtr _hwnd;
    private IntPtr _hInstance;
    private readonly WndProcDelegate _wndProc;   // rooted so the delegate survives GC
    private readonly PanelService _panelService;

    private NotifyIcon? _tray;
    private ContextMenu? _trayMenu;
    private Icon? _icon;

    public event Action? HotkeyPressed;
    public event Action? SettingsRequested;
    public event Action? ReloadRequested;
    public event Action? ExitRequested;

    public AppShell(PanelService panelService)
    {
        _panelService = panelService;
        _wndProc = WndProc;
    }

    // ── Win32 interop (hotkey window only) ────────────────────────────────────

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public void Initialize()
    {
        CreateMessageWindow();
        CreateTrayIcon();
        RegisterConfiguredHotkey();

        // Listen for hotkey changes so the settings UI can re-register.
        _panelService.HotkeyChanged += (_, hotkeyText) => RegisterHotkey(hotkeyText);

        Log.Info($"AppShell: initialized, window=0x{(long)_hwnd:X}");
    }

    private void CreateMessageWindow()
    {
        _hInstance = GetModuleHandle(null);

        var wcex = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hInstance,
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wcex);

        _hwnd = CreateWindowEx(
            0, ClassName, string.Empty, 0,
            0, 0, 0, 0,
            new IntPtr(-3),   // HWND_MESSAGE
            IntPtr.Zero, _hInstance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
    }

    // ── Tray icon ─────────────────────────────────────────────────────────────

    private void CreateTrayIcon()
    {
        _icon = LoadAppIcon();

        _trayMenu = BuildMenu();

        _tray = new NotifyIcon
        {
            Icon = _icon,
            Text = "Decklet",              // max 63 chars for NotifyIcon
            Visible = true,
        };

        _tray.MouseClick += OnTrayMouseClick;
        // NOTE: no DoubleClick handler — a tray double-click also fires MouseClick twice,
        // so handling both used to run Toggle() three times within milliseconds and race
        // the WPF window teardown (NullReferenceException seen on 2026-12-01).

        Log.Info($"AppShell: NotifyIcon visible={_tray.Visible}, iconSize={( _icon is null ? "null" : $"{_icon.Width}x{_icon.Height}" )}");
    }

    /// <summary>
    /// Builds the tray right-click menu as a WPF ContextMenu styled with the app's
    /// theme resources (TrayContextMenu / TrayMenuItem in Themes/Controls.xaml) so it
    /// follows light/dark like every other surface — the old WinForms ContextMenuStrip
    /// was permanently white regardless of theme.
    /// </summary>
    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu { Style = TrayStyle("TrayContextMenu") };
        menu.Items.Add(TrayItem("⚙", "设置...", () => SettingsRequested?.Invoke()));
        menu.Items.Add(TrayItem("🔄", "重新加载", () => ReloadRequested?.Invoke()));
        menu.Items.Add(new Separator { Style = TrayStyle("TrayMenuSeparator") });
        menu.Items.Add(TrayItem("⏻", "退出", () => ExitRequested?.Invoke()));
        return menu;
    }

    private MenuItem TrayItem(string icon, string header, Action action)
    {
        var item = new MenuItem { Header = header, Tag = icon, Style = TrayStyle("TrayMenuItem") };
        System.Windows.Automation.AutomationProperties.SetName(item, header);
        item.Click += (_, _) =>
        {
            // Drop the low-level mouse hook BEFORE the action runs. A LL-hook callback
            // must return immediately; if the action blocks this (UI) thread — the
            // plugin reload easily takes seconds — every system-wide mouse move stalls
            // on the hook and the pointer janks across the whole desktop.
            _trayMenu!.Closed -= OnTrayMenuClosed;
            RemoveOutsideClickGuard();
            action();
        };
        return item;
    }

    private static Style? TrayStyle(string key)
        => System.Windows.Application.Current?.TryFindResource(key) as Style;

    private void OnTrayMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            // Grab focus so Esc / 1-9 work on the tray-opened panel too. The earlier
            // 1.5-2s tray delay was NOT the focus grab — it was ProcessInfo calling
            // ResolveEffectiveDirectory(), which spawned powershell.exe and waited up
            // to 2s whenever Explorer was in the foreground. That call is gone now, so
            // focus grabbing is fast on this path as well.
            Dispatch(() => _panelService.Toggle());
        }
        else if (e.Button == MouseButtons.Right)
        {
            Dispatch(OpenTrayMenu);
        }
    }

    private void OpenTrayMenu()
    {
        _trayMenu ??= BuildMenu();

        // Second right-click while open (or right-click right after an outside-click
        // close): toggle it away instead of reopening.
        if (_trayMenu.IsOpen)
        {
            _trayMenu.IsOpen = false;
            return;
        }

        if ((DateTime.UtcNow - _menuClosedAtUtc).TotalMilliseconds < 400)
        {
            // The outside-click guard just closed the menu because the user clicked the
            // tray icon again; the same right-click now reaches us as MouseClick. Don't
            // bounce the menu straight back open.
            return;
        }

        _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _trayMenu.IsOpen = true;
        _trayMenu.Closed += OnTrayMenuClosed;
        InstallOutsideClickGuard();
    }

    private void OnTrayMenuClosed(object? sender, System.Windows.RoutedEventArgs e)
    {
        _trayMenu!.Closed -= OnTrayMenuClosed;
        RemoveOutsideClickGuard();
    }

    // ── Outside-click guard for the tray menu ─────────────────────────────────
    //
    // A ContextMenu opened programmatically (no placement target, no owner window)
    // only auto-closes on clicks that WPF's own capture machinery sees; clicks into
    // other applications' windows (taskbar, IDE, browser) never reach it, so the menu
    // used to stay open until an item was chosen. While the menu is open we install a
    // low-level mouse hook and close it ourselves on any button-down outside its
    // bounds — the same contract every native context menu honours.

    private IntPtr _mouseHook;
    private HOOKPROC? _mouseHookProc;
    private DateTime _menuClosedAtUtc = DateTime.MinValue;

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;

    private delegate IntPtr HOOKPROC(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HOOKPROC lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    private void InstallOutsideClickGuard()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            return;
        }

        _mouseHookProc = TrayMenuMouseHook;
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookProc, GetModuleHandle(null), 0);
        if (_mouseHook == IntPtr.Zero)
        {
            Log.Warn("AppShell: could not install tray menu outside-click guard.");
        }
    }

    private void RemoveOutsideClickGuard()
    {
        if (_mouseHook == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
        _mouseHookProc = null;
    }

    private IntPtr TrayMenuMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var message = wParam.ToInt32();
            if (message is WM_LBUTTONDOWN or WM_RBUTTONDOWN)
            {
                var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                Dispatch(() =>
                {
                    if (_trayMenu is not { IsOpen: true })
                    {
                        return;
                    }

                    if (!IsPointOverTrayMenu(info.X, info.Y))
                    {
                        _menuClosedAtUtc = DateTime.UtcNow;
                        _trayMenu.IsOpen = false;
                    }
                });
            }
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private bool IsPointOverTrayMenu(int x, int y)
    {
        if (_trayMenu is null)
        {
            return false;
        }

        var source = System.Windows.PresentationSource.FromVisual(_trayMenu);
        if (source?.CompositionTarget is null)
        {
            return false;
        }

        var topLeft = _trayMenu.PointToScreen(new System.Windows.Point(0, 0));
        var scale = source.CompositionTarget.TransformToDevice;
        var width = _trayMenu.ActualWidth * scale.M11;
        var height = _trayMenu.ActualHeight * scale.M22;
        return x >= topLeft.X && x <= topLeft.X + width
            && y >= topLeft.Y && y <= topLeft.Y + height;
    }

    /// <summary>
    /// Loads the tray icon from the embedded WPF resource, falling back to a file next
    /// to the exe and finally to the stock application icon.
    /// </summary>
    private static Icon? LoadAppIcon()
    {
        // 1) Embedded pack resource — survives single-file publish.
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/decklet.ico");
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is { } stream)
            {
                using (stream)
                {
                    var icon = new Icon(stream, SystemInformation.SmallIconSize);
                    Log.Info($"AppShell: tray icon from embedded resource ({icon.Width}x{icon.Height}).");
                    return icon;
                }
            }
            Log.Warn("AppShell: embedded icon resource not found.");
        }
        catch (Exception ex)
        {
            Log.Warn($"AppShell: embedded icon load failed: {ex.Message}");
        }

        // 2) Loose .ico next to the exe.
        try
        {
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            var path = Path.Combine(exeDir, "decklet.ico");
            if (File.Exists(path))
            {
                var icon = new Icon(path, SystemInformation.SmallIconSize);
                Log.Info($"AppShell: tray icon from file {path} ({icon.Width}x{icon.Height}).");
                return icon;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"AppShell: file icon load failed: {ex.Message}");
        }

        // 3) Stock fallback.
        Log.Warn("AppShell: falling back to SystemIcons.Application.");
        return (Icon)SystemIcons.Application.Clone();
    }

    // ── Hotkey ────────────────────────────────────────────────────────────────

    public void RegisterConfiguredHotkey()
    {
        RegisterHotkey(_panelService.CurrentHotkeyText);
    }

    private void RegisterHotkey(string hotkeyText)
    {
        UnregisterHotKey(_hwnd, HotkeyId);

        if (!HotkeyParser.TryParse(hotkeyText, out var combo) || combo is null)
        {
            Log.Warn($"AppShell: could not parse hotkey '{hotkeyText}'.");
            return;
        }

        uint modifiers = 0;
        foreach (var mod in combo.Modifiers)
        {
            switch (mod.ToLowerInvariant())
            {
                case "ctrl": modifiers |= 0x0002; break;
                case "shift": modifiers |= 0x0004; break;
                case "alt": modifiers |= 0x0001; break;
                case "win": modifiers |= 0x0008; break;
            }
        }

        if (!KeyMap.TryGet(combo.Key, out var vk) || vk == 0)
        {
            Log.Warn($"AppShell: unknown hotkey key '{combo.Key}'.");
            return;
        }

        if (!RegisterHotKey(_hwnd, HotkeyId, modifiers, (uint)vk))
        {
            Log.Error($"AppShell: RegisterHotKey failed for '{hotkeyText}'.", null);
        }
        else
        {
            Log.Info($"AppShell: hotkey registered: {hotkeyText}");
        }
    }

    // ── Message loop ──────────────────────────────────────────────────────────

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x0312 && (int)wParam == HotkeyId)   // WM_HOTKEY
        {
            Dispatch(() =>
            {
                HotkeyPressed?.Invoke();
                _panelService.Toggle();
            });
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>Runs an action on the WPF UI thread.</summary>
    private static void Dispatch(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    // ── Teardown ──────────────────────────────────────────────────────────────

    public void Dispose()
    {
        try
        {
            UnregisterHotKey(_hwnd, HotkeyId);

            if (_tray is not null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }

            _trayMenu = null;
            RemoveOutsideClickGuard();

            _icon?.Dispose();
            _icon = null;

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Log.Error("AppShell.Dispose failed.", ex);
        }
        GC.KeepAlive(_wndProc);
    }
}
