using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Decklet.Platform.Win32;

/// <summary>
/// Framework-agnostic Win32 message window that hosts the system-tray icon
/// and the global hotkey. No WPF / WinForms dependency — pure user32.
/// </summary>
internal sealed class NativeShell : IDisposable
{
    // ── Tray menu item IDs ──────────────────────────────────────────────────
    private const uint MenuSettings = 1001;
    private const uint MenuReload   = 1002;
    private const uint MenuExit     = 1003;

    private const string ClassName  = "DeckletNativeShellWindow";

    private IntPtr _hwnd;
    private IntPtr _hInstance;
    private IntPtr _iconHandle;         // owned by caller; we do NOT destroy it here
    private uint   _trayIconId = 1;
    private bool   _trayAdded;
    private readonly WndProcDelegate _wndProcDelegate;   // keep alive
    private readonly Dictionary<uint, string> _menuIdMap = new();

    // ── Events ──────────────────────────────────────────────────────────────

    public event Action? HotkeyPressed;
    public event Action? TrayRightClicked;
    public event Action? TrayLeftClicked;
    public event Action<string>? TrayMenuItemClicked;

    // ── Construction ────────────────────────────────────────────────────────

    public NativeShell(IntPtr iconHandle)
    {
        _iconHandle = iconHandle;
        _wndProcDelegate = WndProc;
        _hInstance = NativeMethods.GetModuleHandle(null);
        CreateMessageWindow();
    }

    public IntPtr Handle => _hwnd;

    // ── Window creation ─────────────────────────────────────────────────────

    private void CreateMessageWindow()
    {
        var wcex = new NativeMethods.WNDCLASSEX
        {
            cbSize        = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            style         = 0,
            lpfnWndProc   = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            cbClsExtra    = 0,
            cbWndExtra    = 0,
            hInstance     = _hInstance,
            hIcon         = IntPtr.Zero,
            hCursor       = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszMenuName  = IntPtr.Zero,
            lpszClassName = ClassName,
            hIconSm       = IntPtr.Zero
        };

        NativeMethods.RegisterClassEx(ref wcex);

        _hwnd = NativeMethods.CreateWindowEx(
            0,                     // dwExStyle
            ClassName,
            string.Empty,
            0,                     // dwStyle  – message-only window
            0, 0, 0, 0,
            new IntPtr(-3),        // HWND_MESSAGE
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowEx failed. Win32 error: {Marshal.GetLastWin32Error()}");
        }
    }

    // ── Tray icon ───────────────────────────────────────────────────────────

    public void AddTrayIcon(string tip)
    {
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize           = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd             = _hwnd,
            uID              = _trayIconId,
            uFlags           = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon            = _iconHandle,
            szTip            = tip
        };

        if (!NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref data))
        {
            throw new InvalidOperationException("Shell_NotifyIcon NIM_ADD failed.");
        }

        _trayAdded = true;
    }

    public void UpdateTrayIcon(IntPtr newIconHandle, string? newTip = null)
    {
        _iconHandle = newIconHandle;
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize           = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd             = _hwnd,
            uID              = _trayIconId,
            uFlags           = NativeMethods.NIF_ICON,
            hIcon            = _iconHandle,
            szTip            = newTip ?? string.Empty
        };
        if (newTip != null)
            data.uFlags |= NativeMethods.NIF_TIP;

        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref data);
    }

    public void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd   = _hwnd,
            uID    = _trayIconId
        };
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref data);
        _trayAdded = false;
    }

    // ── Popup menu ──────────────────────────────────────────────────────────

    private void ShowTrayMenu()
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        _menuIdMap.Clear();

        AddMenuItem(menu, MenuSettings, "设置...");
        AddMenuItem(menu, MenuReload,   "重新加载配置");
        NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, IntPtr.Zero, null);
        AddMenuItem(menu, MenuExit,     "退出");

        // Position at cursor
        NativeMethods.GetCursorPos(out var pt);

        // Show menu; with TPM_RETURNCMD TrackPopupMenu returns the chosen item ID directly.
        var cmd = NativeMethods.TrackPopupMenu(
            menu,
            NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD,
            pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);

        NativeMethods.DestroyMenu(menu);

        // cmd is the chosen menu ID, or 0 if the menu was dismissed
        if (cmd != 0 && _menuIdMap.TryGetValue(cmd, out var itemId))
        {
            TrayMenuItemClicked?.Invoke(itemId);
        }
    }

    private void AddMenuItem(IntPtr menu, uint id, string text)
    {
        NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, new IntPtr(id), text);
        // We map the raw uint to a stable string so callers don't need to know Win32 IDs
        _menuIdMap[id] = id switch
        {
            MenuSettings => "settings",
            MenuReload   => "reload",
            MenuExit     => "exit",
            _            => id.ToString()
        };
    }

    // ── Hotkey ──────────────────────────────────────────────────────────────

    public bool RegisterHotkey(int id, uint modifiers, uint vk)
    {
        return NativeMethods.RegisterHotKey(_hwnd, id, modifiers, vk);
    }

    public bool UnregisterHotkey(int id)
    {
        return NativeMethods.UnregisterHotKey(_hwnd, id);
    }

    // ── Message pump ────────────────────────────────────────────────────────

    /// <summary>
    /// Runs a modal message loop until <see cref="Dispose"/> is called or
    /// WM_QUIT is received. Call from a dedicated thread.
    /// </summary>
    public void RunMessageLoop()
    {
        while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0))
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }
    }

    // ── Window procedure ────────────────────────────────────────────────────

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_HOTKEY:
                HotkeyPressed?.Invoke();
                return IntPtr.Zero;

            case NativeMethods.WM_TRAYICON:
                // lParam = mouse message
                switch ((uint)lParam)
                {
                    case 0x0202: // WM_LBUTTONUP
                        TrayLeftClicked?.Invoke();
                        break;
                    case 0x0204: // WM_RBUTTONUP
                        TrayRightClicked?.Invoke();
                        ShowTrayMenu();
                        break;
                    case 0x0205: // WM_RBUTTONDOWN – also show for consistency
                        break;
                }
                return IntPtr.Zero;

            case NativeMethods.WM_COMMAND:
                // Menu commands arrive here when TrackPopupMenu is used WITHOUT TPM_RETURNCMD.
                // We use TPM_RETURNCMD so this normally doesn't fire, but handle it anyway.
                var menuId = (uint)wParam & 0xFFFF;
                if (_menuIdMap.TryGetValue(menuId, out var itemId))
                {
                    TrayMenuItemClicked?.Invoke(itemId);
                }
                return IntPtr.Zero;

            case NativeMethods.WM_DESTROY:
                RemoveTrayIcon();
                NativeMethods.PostMessage(hwnd, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ── Cleanup ─────────────────────────────────────────────────────────────

    public void Dispose()
    {
        RemoveTrayIcon();

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        GC.KeepAlive(_wndProcDelegate);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
