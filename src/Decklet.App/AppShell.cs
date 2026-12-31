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
    /// <summary>
    /// Signalled by a second Decklet instance (see <see cref="Program"/>) so this instance
    /// can tell the user it is already running, instead of the second instance parking a
    /// modal "already running" message box on screen.
    /// </summary>
    public static readonly string ActivateSignalName = Program.SignalName(@"Global\Decklet_ActivateSignal");
    /// <summary>Second instance launched with <c>--settings</c> sets this to open the settings window.</summary>
    public static readonly string SettingsSignalName = Program.SignalName(@"Global\Decklet_SettingsSignal");
    /// <summary>Second instance launched with <c>--exit</c> sets this to shut the app down (used by the uninstaller).</summary>
    public static readonly string ExitSignalName = Program.SignalName(@"Global\Decklet_ExitSignal");

    private IntPtr _hwnd;
    private IntPtr _hInstance;
    private readonly WndProcDelegate _wndProc;   // rooted so the delegate survives GC
    private readonly PanelService _panelService;
    private EventWaitHandle? _activateSignal;
    private RegisteredWaitHandle? _activateRegistration;
    private EventWaitHandle? _settingsSignal;
    private RegisteredWaitHandle? _settingsRegistration;
    private EventWaitHandle? _exitSignal;
    private RegisteredWaitHandle? _exitRegistration;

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
        ListenForSecondInstance();
        RegisterConfiguredHotkey();

        // Listen for hotkey changes so the settings UI can re-register.
        _panelService.HotkeyChanged += (_, hotkeyText) => TryRegisterHotkey(hotkeyText, report: true);
        // Lets the settings window probe a new combination before persisting it.
        _panelService.HotkeyValidator = text => TryRegisterHotkey(text, report: false);

        // Route plugin notifications to the tray balloon (non-modal) instead of a dialog.
        _panelService.BalloonNotifier = (title, message, onClick) => ShowBalloonTip(title, message, onClick);

        Log.Info($"AppShell: initialized, window=0x{(long)_hwnd:X}");

        // A first launch with --settings opens the window once the shell is wired up
        // (the subscriber attaches right after this constructor returns).
        if (Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                () => SettingsRequested?.Invoke(),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    private void ListenForSecondInstance()
    {
        try
        {
            _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignalName);
            _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateSignal,
                (_, _) => Dispatch(() =>
                {
                    Log.Info("AppShell: a second instance asked for attention.");
                    // The user double-clicked the app expecting it to appear — open the
                    // panel (or bring the existing one forward) instead of just hinting.
                    _panelService.Show();
                }),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            // Purely cosmetic channel; single-instance gating itself lives in Program.Main.
            Log.Warn($"AppShell: could not listen for second instances: {ex.Message}");
        }

        try
        {
            _settingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsSignalName);
            _settingsRegistration = ThreadPool.RegisterWaitForSingleObject(
                _settingsSignal,
                (_, _) => Dispatch(() =>
                {
                    Log.Info("AppShell: a second instance asked for the settings window.");
                    SettingsRequested?.Invoke();
                }),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"AppShell: could not listen for --settings requests: {ex.Message}");
        }

        try
        {
            _exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName);
            _exitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _exitSignal,
                (_, _) => Dispatch(() =>
                {
                    Log.Info("AppShell: a second instance asked us to exit (--exit).");
                    ExitRequested?.Invoke();
                }),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"AppShell: could not listen for --exit requests: {ex.Message}");
        }
    }

    /// <summary>
    /// Shows a transient tray balloon. Must run on the UI thread (NotifyIcon is not
    /// thread-safe); safe to call when the tray icon has not been created yet.
    /// <paramref name="onClick"/> runs once if the user clicks the balloon (Windows
    /// shows balloons as toast notifications, which are clickable).
    /// </summary>
    public void ShowBalloonTip(string title, string message, Action? onClick = null)
    {
        var tray = _tray;
        if (tray is null)
            return;

        try
        {
            _balloonClickAction = onClick;
            tray.BalloonTipTitle = string.IsNullOrWhiteSpace(title) ? "Decklet" : title;
            // NotifyIcon.ShowBalloonTip throws ArgumentException when the text is
            // empty, so fall back to the title text for empty messages.
            tray.BalloonTipText = string.IsNullOrWhiteSpace(message) ? tray.BalloonTipTitle : message;
            tray.ShowBalloonTip(6000);
        }
        catch (Exception ex)
        {
            Log.Error("AppShell: failed to show balloon tip.", ex);
        }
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
        _tray.BalloonTipClicked += OnBalloonTipClicked;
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

    private Action? _balloonClickAction;

    private void OnBalloonTipClicked(object? sender, EventArgs e)
    {
        // BalloonTipClicked arrives on the WinForms thread == the WPF UI thread here,
        // but keep the same dispatch path as every other tray handler.
        Dispatch(() =>
        {
            var action = _balloonClickAction;
            _balloonClickAction = null; // one click, one action — never replay a stale one
            action?.Invoke();
        });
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
        if (TryRegisterHotkey(_panelService.CurrentHotkeyText, report: true) || _hotkeyFailureSettingsOpened)
        {
            return;
        }

        // A balloon is easy to miss (Focus Assist suppresses it) and the user's only
        // remedy is the 通用 settings page — open it for them, once per session, after
        // startup has finished.
        _hotkeyFailureSettingsOpened = true;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(
            () => SettingsRequested?.Invoke(),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private bool _hotkeyFailureSettingsOpened;
    private string? _registeredHotkeyText;

    /// <summary>
    /// Registers <paramref name="hotkeyText"/> as the global hotkey. On failure the
    /// previously registered combination is put back so the user never ends up with no
    /// working hotkey; returns whether the requested one took effect.
    /// </summary>
    private bool TryRegisterHotkey(string hotkeyText, bool report)
    {
        UnregisterHotKey(_hwnd, HotkeyId);
        var previous = _registeredHotkeyText;

        if (RegisterHotkeyCore(hotkeyText))
        {
            _registeredHotkeyText = hotkeyText;
            return true;
        }

        if (previous is not null
            && !string.Equals(previous, hotkeyText, StringComparison.OrdinalIgnoreCase)
            && RegisterHotkeyCore(previous))
        {
            Log.Info($"AppShell: previous hotkey '{previous}' restored.");
            if (report)
            {
                ReportHotkeyFailure(hotkeyText, "无法注册（已保留原热键）");
            }
            return false;
        }

        _registeredHotkeyText = null;
        if (report)
        {
            ReportHotkeyFailure(hotkeyText, "已被其他程序占用或无法注册");
        }
        return false;
    }

    /// <summary>Parses and registers one combination; no balloons, no fallback.</summary>
    private bool RegisterHotkeyCore(string hotkeyText)
    {
        if (!HotkeyParser.TryParse(hotkeyText, out var combo) || combo is null)
        {
            Log.Warn($"AppShell: could not parse hotkey '{hotkeyText}'.");
            return false;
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
            return false;
        }

        if (!RegisterHotKey(_hwnd, HotkeyId, modifiers, (uint)vk))
        {
            var error = Marshal.GetLastWin32Error();
            Log.Error($"AppShell: RegisterHotKey failed for '{hotkeyText}' (Win32 error {error}).", null);
            return false;
        }

        Log.Info($"AppShell: hotkey registered: {hotkeyText}");
        return true;
    }

    private void ReportHotkeyFailure(string hotkeyText, string reason)
    {
        // Without this the panel simply never opened and the user had no idea why.
        ShowBalloonTip("Decklet 热键不可用",
            $"热键 {hotkeyText} {reason}。请在「设置 → 通用」中更换热键。");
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
            _activateRegistration?.Unregister(null);
            _activateRegistration = null;
            _activateSignal?.Dispose();
            _activateSignal = null;
            _settingsRegistration?.Unregister(null);
            _settingsRegistration = null;
            _settingsSignal?.Dispose();
            _settingsSignal = null;
            _exitRegistration?.Unregister(null);
            _exitRegistration = null;
            _exitSignal?.Dispose();
            _exitSignal = null;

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
