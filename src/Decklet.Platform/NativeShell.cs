using System.Runtime.InteropServices;
using Decklet.Core.Logging;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// 原生消息窗口 + 托盘图标（Shell_NotifyIcon），框架无关的 App 宿主：
/// 全局热键 WM_HOTKEY 与托盘回调都派发到这里的 HWND，UI 框架只订阅事件。
/// 必须在主线程创建并让主线程跑标准消息泵（Avalonia/Win32 桌面循环均满足）。
/// </summary>
public sealed class NativeShell : IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_DESTROY = 0x0002;

    private static readonly NativeMethods.WndProcDelegate Proc = WndProc;
    private static NativeShell? _instance;

    private readonly IntPtr _hwnd;
    private readonly IntPtr _hMenu = IntPtr.Zero;
    private IntPtr _hTrayIcon = IntPtr.Zero;
    private bool _trayAdded;

    /// <summary>热键消息（wParam=热键 id）。</summary>
    public event Action<int>? Hotkey;

    /// <summary>托盘右键菜单命令（索引与 ShowMenu 时传入的 items 对应）。</summary>
    public event Action<int>? MenuCommand;

    /// <summary>托盘图标双击。</summary>
    public event Action? TrayActivated;

    /// <summary>托盘图标右键（由宿主在 UI 线程回调 ShowMenu，避免在原生消息回调里嵌套消息泵）。</summary>
    public event Action? TrayRightClick;

    public IntPtr Hwnd => _hwnd;

    public NativeShell()
    {
        if (_instance is not null)
            throw new InvalidOperationException("NativeShell 应全局单例");
        _instance = this;

        var hInstance = NativeMethods.GetModuleHandle(null);
        var wc = new NativeMethods.WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
            hInstance = hInstance,
            lpszClassName = "DeckletNativeShell",
        };
        NativeMethods.RegisterClass(ref wc);

        // HWND_MESSAGE 消息专用窗口：不可见、不收输入，只收热键/托盘消息
        _hwnd = NativeMethods.CreateWindowEx(0, "DeckletNativeShell", "", 0,
            0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("原生消息窗口创建失败");
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var self = _instance;
        if (self is null) return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);

        switch (msg)
        {
            case WM_HOTKEY:
                self.Hotkey?.Invoke(wParam.ToInt32());
                return IntPtr.Zero;
            case NativeMethods.WM_APP_TRAY:
                var low = (int)(lParam.ToInt64() & 0xFFFF);
                if (low == (int)NativeMethods.WM_RBUTTONUP) self.TrayRightClick?.Invoke();
                else if (low == (int)NativeMethods.WM_LBUTTONDBLCLK) self.TrayActivated?.Invoke();
                return IntPtr.Zero;
            case WM_DESTROY:
                return IntPtr.Zero;
            default:
                return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    // ───────────────────────── 托盘 ─────────────────────────

    /// <summary>添加/更新托盘图标（icoBytes 为完整 ICO 文件字节）。</summary>
    public void SetTray(byte[] icoBytes, string tooltip)
    {
        var old = _hTrayIcon;
        // CreateIconFromResource 对该 ICO 在本机返回空句柄（Win32=0），统一走文件加载，最稳
        try
        {
            var icoPath = Path.Combine(Path.GetTempPath(), "decklet-tray.ico");
            File.WriteAllBytes(icoPath, icoBytes);
            _hTrayIcon = NativeMethods.LoadImage(IntPtr.Zero, icoPath, NativeMethods.IMAGE_ICON,
                32, 32, NativeMethods.LR_LOADFROMFILE);
            if (_hTrayIcon == IntPtr.Zero)
                Log.Error($"托盘图标加载失败（Win32={Marshal.GetLastWin32Error()}）");
        }
        catch (Exception ex)
        {
            Log.Error("托盘图标文件写入失败", ex);
        }
        var data = TrayData(NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP, tooltip);
        _ = NativeMethods.Shell_NotifyIcon(_trayAdded ? 0x01u : 0x00u, ref data);   // NIM_MODIFY / NIM_ADD
        _trayAdded = true;
        if (old != IntPtr.Zero) NativeMethods.DestroyIcon(old);
    }

    /// <summary>托盘气泡（系统通知设置可能拦截，仅作辅助提示）。</summary>
    public void Notify(string title, string message)
    {
        if (!_trayAdded) return;
        var data = TrayData(NativeMethods.NIF_INFO, "");
        data.szInfoTitle = title;
        data.szInfo = message;
        data.dwInfoFlags = NativeMethods.NIIF_INFO;
        _ = NativeMethods.Shell_NotifyIcon(0x01u, ref data);
    }

    private NativeMethods.NOTIFYICONDATA TrayData(uint flags, string tip)
    {
        var data = new NativeMethods.NOTIFYICONDATA
        {
            hWnd = _hwnd,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = NativeMethods.WM_APP_TRAY,
            hIcon = _hTrayIcon,
            szTip = tip.Length > 127 ? tip[..127] : tip,
        };
        data.cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>();
        return data;
    }

    // ───────────────────────── 菜单 ─────────────────────────

    private string[] _menuItems = [];

    /// <summary>注册托盘右键菜单项（null = 分隔线）。</summary>
    public void SetMenu(params string?[] items) => _menuItems = items;

    /// <summary>弹出托盘右键菜单（须在 UI 线程调用，宿主经 TrayRightClick 事件调度过来）。</summary>
    public void ShowMenu()
    {
        if (_menuItems.Length == 0) return;
        var menu = NativeMethods.CreatePopupMenu();
        var ids = new List<int>();
        for (var i = 0; i < _menuItems.Length; i++)
        {
            if (_menuItems[i] is null)
            {
                _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, 0, null);
            }
            else
            {
                ids.Add(i);
                _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (nuint)(ids.Count - 1), _menuItems[i]);
            }
        }

        _ = NativeMethods.GetCursorPos(out var pt);
        _ = NativeMethods.SetForegroundWindow(_hwnd);   // 托盘菜单知名坑：必须先激活窗口，否则点外面菜单不消失
        var cmd = NativeMethods.TrackPopupMenu(menu,
            NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON,
            pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        _ = NativeMethods.PostMessage(_hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero);   // WM_NULL 让菜单立即收尾
        _ = NativeMethods.DestroyMenu(menu);

        if (cmd >= 0 && cmd < ids.Count)
            MenuCommand?.Invoke(ids[cmd]);
    }

    public void Dispose()
    {
        if (_trayAdded)
        {
            var data = new NativeMethods.NOTIFYICONDATA { hWnd = _hwnd, uID = 1 };
            data.cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>();
            _ = NativeMethods.Shell_NotifyIcon(0x02u, ref data);   // NIM_DELETE
            _trayAdded = false;
        }
        if (_hTrayIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_hTrayIcon);
        if (_hwnd != IntPtr.Zero) _ = NativeMethods.DestroyWindow(_hwnd);
        _instance = null;
    }
}
