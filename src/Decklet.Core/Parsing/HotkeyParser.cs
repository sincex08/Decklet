namespace Decklet.Core.Parsing;

public sealed record Hotkey(uint Modifiers, uint VirtualKey, string Display);

/// <summary>
/// 解析 "Ctrl+;"、"Alt+Shift+P" 形式的全局快捷键。
/// 规则：至少一个修饰键 + 恰好一个主键。
/// </summary>
public static class HotkeyParser
{
    public const uint MOD_ALT = 0x1;
    public const uint MOD_CONTROL = 0x2;
    public const uint MOD_SHIFT = 0x4;
    public const uint MOD_WIN = 0x8;

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        uint mods = 0;
        uint vk = 0;

        for (var i = 0; i < parts.Length; i++)
        {
            var isLast = i == parts.Length - 1;
            var p = parts[i].ToLowerInvariant();

            switch (p)
            {
                case "ctrl" or "control":
                    if (isLast) return false;
                    mods |= MOD_CONTROL;
                    break;
                case "alt":
                    if (isLast) return false;
                    mods |= MOD_ALT;
                    break;
                case "shift":
                    if (isLast) return false;
                    mods |= MOD_SHIFT;
                    break;
                case "win" or "windows":
                    if (isLast) return false;
                    mods |= MOD_WIN;
                    break;
                default:
                    if (!isLast || vk != 0) return false;   // 修饰键必须在前，主键唯一
                    if (!KeyMap.TryGet(parts[i], out vk)) return false;
                    break;
            }
        }

        if (vk == 0 || mods == 0)
            return false;

        hotkey = new Hotkey(mods, vk, text.Trim());
        return true;
    }
}
