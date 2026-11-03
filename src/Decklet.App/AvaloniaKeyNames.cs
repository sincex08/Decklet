using Avalonia.Input;

namespace Decklet.App;

/// <summary>热键捕获：Avalonia Key → HotkeyParser 认识的键名（与 README 示例一致）。</summary>
internal static class AvaloniaKeyNames
{
    public static string? ToName(Key key)
    {
        if (key is >= Key.D0 and <= Key.D9) return ((int)key - (int)Key.D0).ToString();
        if (key is >= Key.A and <= Key.Z) return key.ToString();
        if (key is >= Key.F1 and <= Key.F12) return key.ToString();
        return key switch
        {
            Key.OemSemicolon => ";",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemBackslash => "\\",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemTilde => "`",
            Key.Space => "Space",
            Key.Tab => "Tab",
            _ => null,
        };
    }

    public static bool IsModifier(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System or Key.Escape;
}
