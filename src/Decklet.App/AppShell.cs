using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Decklet.App.Services;
using Decklet.Core;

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
    private ContextMenuStrip? _menu;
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

        _menu = BuildMenu();

        _tray = new NotifyIcon
        {
            Icon = _icon,
            Text = "Decklet",              // max 63 chars for NotifyIcon
            Visible = true,
            ContextMenuStrip = _menu,
        };

        _tray.MouseClick += OnTrayMouseClick;
        // NOTE: no DoubleClick handler — a tray double-click also fires MouseClick twice,
        // so handling both used to run Toggle() three times within milliseconds and race
        // the WPF window teardown (NullReferenceException seen on 2026-12-01).

        Log.Info($"AppShell: NotifyIcon visible={_tray.Visible}, iconSize={( _icon is null ? "null" : $"{_icon.Width}x{_icon.Height}" )}");
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            Font = new Font("Microsoft YaHei UI", 9F),
        };

        var settings = new ToolStripMenuItem("设置...") { Padding = new Padding(0, 4, 0, 4) };
        settings.Click += (_, _) => Dispatch(() => SettingsRequested?.Invoke());

        var reload = new ToolStripMenuItem("重新加载") { Padding = new Padding(0, 4, 0, 4) };
        reload.Click += (_, _) => Dispatch(() => ReloadRequested?.Invoke());

        var exit = new ToolStripMenuItem("退出") { Padding = new Padding(0, 4, 0, 4) };
        exit.Click += (_, _) => Dispatch(() => ExitRequested?.Invoke());

        menu.Items.Add(settings);
        menu.Items.Add(reload);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exit);

        return menu;
    }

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

            _menu?.Dispose();
            _menu = null;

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
