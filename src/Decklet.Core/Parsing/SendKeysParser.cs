namespace Decklet.Core.Parsing;

public sealed record KeyCombo(uint[] ModifierVks, uint VirtualKey);

/// <summary>
/// 解析 "Ctrl+Shift+T"、"Alt+Up" 形式的注入按键组合。
/// 与 HotkeyParser 的区别：允许无修饰键（如单独 F5），因为面板点击是显式触发不存在误触。
/// </summary>
public static class SendKeysParser
{
    private static readonly HashSet<uint> ModifierSet = new() { KeyMap.VK_CONTROL, KeyMap.VK_SHIFT, KeyMap.VK_MENU, KeyMap.VK_LWIN };

    public static bool TryParse(string? text, out KeyCombo combo)
    {
        combo = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<uint>();
        uint key = 0;

        foreach (var raw in parts)
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods.Add(KeyMap.VK_CONTROL); continue;
                case "shift": mods.Add(KeyMap.VK_SHIFT); continue;
                case "alt": mods.Add(KeyMap.VK_MENU); continue;
                case "win" or "windows": mods.Add(KeyMap.VK_LWIN); continue;
            }

            if (key != 0) return false;               // 不允许两个主键
            if (!KeyMap.TryGet(raw, out key)) return false;
        }

        if (key == 0 || ModifierSet.Contains(key))    // 只有修饰键不行
            return false;

        combo = new KeyCombo(mods.Distinct().ToArray(), key);
        return true;
    }
}
