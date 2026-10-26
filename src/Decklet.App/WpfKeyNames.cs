using System.Windows.Input;

namespace Decklet.App;

/// <summary>WPF Key → KeyMap 键名（设置窗口的快捷键捕获用）。</summary>
internal static class WpfKeyNames
{
    public static string? ToName(Key k) => k switch
    {
        >= Key.A and <= Key.Z => k.ToString(),
        >= Key.D0 and <= Key.D9 => ((int)(k - Key.D0)).ToString(),
        >= Key.F1 and <= Key.F12 => k.ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "num" + (int)(k - Key.NumPad0),
        Key.Space => "space",
        Key.Escape => "esc",
        Key.Tab => "tab",
        Key.Enter => "enter",
        Key.Back => "backspace",
        Key.Delete => "delete",
        Key.Insert => "insert",
        Key.Up => "up",
        Key.Down => "down",
        Key.Left => "left",
        Key.Right => "right",
        Key.Home => "home",
        Key.End => "end",
        Key.PageUp => "pageup",
        Key.PageDown => "pagedown",
        Key.OemSemicolon => ";",
        Key.Oem3 => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemBackslash => "\\",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemQuotes => "'",
        Key.CapsLock => "capslock",
        Key.NumLock => "numlock",
        _ => null
    };
}
