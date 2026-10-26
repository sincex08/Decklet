using Decklet.Core.Logging;
using Decklet.Core.Parsing;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// 基于 RegisterHotKey 的全局快捷键。注册到指定窗口句柄；
/// WM_HOTKEY 由句柄拥有者（App 层的隐藏面板窗口）接收并分派。
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly int _id;

    private GlobalHotkey(IntPtr hwnd, int id)
    {
        _hwnd = hwnd;
        _id = id;
    }

    /// <summary>失败（格式非法或被占用）返回 null 并写日志，绝不抛异常。</summary>
    public static GlobalHotkey? TryRegister(IntPtr hwnd, int id, string hotkeyText)
    {
        if (!HotkeyParser.TryParse(hotkeyText, out var hk))
        {
            Log.Error($"快捷键格式无法解析: \"{hotkeyText}\"（示例: Ctrl+; ）");
            return null;
        }
        if (!NativeMethods.RegisterHotKey(hwnd, id, hk.Modifiers, hk.VirtualKey))
        {
            Log.Error($"快捷键注册失败（可能被其他程序占用）: \"{hotkeyText}\"");
            return null;
        }
        return new GlobalHotkey(hwnd, id);
    }

    public void Dispose()
    {
        try { _ = NativeMethods.UnregisterHotKey(_hwnd, _id); }
        catch { /* 进程退出路径上尽力而为 */ }
    }
}
