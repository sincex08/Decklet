namespace Decklet.Core;

public sealed record HotkeyCombo(List<string> Modifiers, string Key);

public static class HotkeyParser
{
    private static readonly HashSet<string> ValidModifiers = new(StringComparer.OrdinalIgnoreCase)
    { "Ctrl", "Alt", "Shift", "Win" };

    public static bool TryParse(string text, out HotkeyCombo? combo)
    {
        combo = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 1) return false;

        var modifiers = new List<string>();
        string? key = null;

        foreach (var part in parts)
        {
            if (ValidModifiers.Contains(part))
            {
                var canonical = part.ToLowerInvariant() switch
                {
                    "ctrl" => "Ctrl",
                    "alt" => "Alt",
                    "shift" => "Shift",
                    "win" => "Win",
                    _ => part
                };
                if (!modifiers.Contains(canonical))
                    modifiers.Add(canonical);
            }
            else
            {
                if (key is not null) return false; // more than one non-modifier key
                key = part;
            }
        }

        if (key is null) return false;
        combo = new HotkeyCombo(modifiers, key);
        return true;
    }
}
