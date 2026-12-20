using System.Text.Json;
using Decklet.Contracts;

namespace Decklet.Core;

/// <summary>
/// Stores the application settings in a single settings.json file under <see cref="Root"/>.
/// Writes are atomic: content is written to a .tmp sibling and then moved into place.
/// </summary>
public sealed class ConfigStore
{
    public string Root { get; }
    public string SettingsFile { get; }

    public ConfigStore(string root)
    {
        Root = root;
        SettingsFile = Path.Combine(root, "settings.json");
        Directory.CreateDirectory(root);
    }

    /// <summary>
    /// Loads settings. On first run (missing file) the defaults are seeded and written to
    /// disk. A file that exists but cannot be parsed falls back to defaults in memory only —
    /// it is never overwritten, so the user can fix it by hand.
    /// </summary>
    public Settings LoadSettings()
    {
        if (File.Exists(SettingsFile))
            return LoadFile<Settings>(SettingsFile) ?? DefaultSettings();

        Log.Info($"ConfigStore: no settings file, seeding defaults to {SettingsFile}.");
        var seeded = DefaultSettings();
        SaveAtomic(SettingsFile, seeded);
        return seeded;
    }

    public void SaveSettings(Settings settings) => SaveAtomic(SettingsFile, settings);

    private static Settings DefaultSettings() => new()
    {
        Hotkey = "Ctrl+Shift+Space",
        Panel = new PanelSettings { Columns = 4, ButtonSize = 80, Opacity = 0.97 }
    };

    private static T? LoadFile<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, Json.Options);
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to load {path}", ex);
            return default;
        }
    }

    private static void SaveAtomic<T>(string path, T value)
    {
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(value, Json.Options);
        File.WriteAllText(temp, json);
        // Single replace call: the old delete-then-move pair left a moment with no
        // settings file at all, which a concurrent reader saw as "missing → re-seed".
        File.Move(temp, path, overwrite: true);
    }
}
