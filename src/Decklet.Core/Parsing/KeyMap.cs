namespace Decklet.Core.Parsing;

/// <summary>
/// 按键名 → Windows 虚拟键码（常用子集）。
/// 字母/数字/F1-F12/小键盘在静态构造中动态注册。
/// </summary>
public static class KeyMap
{
    public const uint VK_CONTROL = 0x11;
    public const uint VK_SHIFT = 0x10;
    public const uint VK_MENU = 0x12;   // Alt
    public const uint VK_LWIN = 0x5B;

    private static readonly Dictionary<string, uint> Map =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["space"] = 0x20,
            ["tab"] = 0x09,
            ["enter"] = 0x0D,
            ["esc"] = 0x1B,
            ["backspace"] = 0x08,
            ["delete"] = 0x2E,
            ["insert"] = 0x2D,
            ["up"] = 0x26,
            ["down"] = 0x28,
            ["left"] = 0x25,
            ["right"] = 0x27,
            ["home"] = 0x24,
            ["end"] = 0x23,
            ["pageup"] = 0x21,
            ["pagedown"] = 0x22,
            [";"] = 0xBA,
            ["`"] = 0xC0,
            ["-"] = 0xBD,
            ["="] = 0xBB,
            ["["] = 0xDB,
            ["]"] = 0xDD,
            ["\\"] = 0xDC,
            [","] = 0xBC,
            ["."] = 0xBE,
            ["/"] = 0xBF,
            ["'"] = 0xDE,
            ["capslock"] = 0x14,
            ["numlock"] = 0x90,
        };

    static KeyMap()
    {
        for (var c = 'A'; c <= 'Z'; c++)
            Map[c.ToString()] = (uint)(0x41 + (c - 'A'));
        for (var d = '0'; d <= '9'; d++)
            Map[d.ToString()] = (uint)(0x30 + (d - '0'));
        for (var i = 1; i <= 12; i++)
            Map["F" + i] = (uint)(0x70 + i - 1);
        Map["num0"] = 0x60;
        for (var i = 1; i <= 9; i++)
            Map["num" + i] = (uint)(0x60 + i);
    }

    public static bool TryGet(string name, out uint vk)
    {
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z') { vk = (uint)(0x41 + (c - 'A')); return true; }
            if (c is >= '0' and <= '9') { vk = (uint)(0x30 + (c - '0')); return true; }
        }
        return Map.TryGetValue(name, out vk);
    }
}
