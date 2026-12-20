using System.IO;
using System.Text.Json;

namespace Decklet.Plugins.RunCmd;

/// <summary>One user-configured "run a command in a directory" panel button.</summary>
public sealed class CommandEntry
{
    /// <summary>Stable identifier (GUID, "N" format). Drives the panel action TypeId.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Panel button label, e.g. "启动 nginx".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Emoji shown on the panel button.</summary>
    public string Icon { get; set; } = "🚀";

    /// <summary>Working directory the command runs in. Required.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>"cmd" or "powershell".</summary>
    public string Shell { get; set; } = "cmd";

    /// <summary>Command text passed through to the shell, e.g. "start /b nginx".</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>true �?keep the terminal open after the command finishes (/k, -NoExit).</summary>
    public bool KeepOpen { get; set; } = true;

    /// <summary>true �?launch elevated (UAC prompt).</summary>
    public bool Elevated { get; set; }
}

/// <summary>
/// Persists the plugin's command list as
/// <c>%APPDATA%\Decklet\plugins\decklet.runcmd\commands.json</c> (same convention as the
/// other plugins' settings.json). Uninstalling the plugin removes the config with it.
/// </summary>
public static class CommandStore
{
    private const string PluginDirName = "decklet.runcmd";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string AppDataSettingsPath
    {
        get
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "Decklet", "plugins", PluginDirName, "commands.json");
        }
    }

    /// <summary>
    /// Loads the list. A missing file yields the seed example (a neutral example) so a
    /// fresh install shows a working, editable sample; a corrupt file falls back to empty.
    /// </summary>
    public static List<CommandEntry> Load()
    {
        var path = AppDataSettingsPath;
        try
        {
            if (!File.Exists(path))
            {
                return [SeedEntry()];
            }

            var json = File.ReadAllText(path);
            var entries = JsonSerializer.Deserialize<List<CommandEntry>>(json, JsonOptions);
            return entries ?? [];
        }
        catch (Exception)
        {
            // Returning [] used to silently REPLACE the user's command list with the seed
            // on the next save. Park the unreadable file next to itself instead so it can
            // be recovered by hand.
            TryParkCorruptFile(path);
            return [];
        }
    }

    private static void TryParkCorruptFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
        }
        catch
        {
            // Nothing more we can do; the original stays in place.
        }
    }

    public static void Save(IReadOnlyList<CommandEntry> entries)
    {
        var path = AppDataSettingsPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(entries, JsonOptions));
    }

    /// <summary>The sample shipped on first run �?a harmless placeholder to edit.</summary>
    public static CommandEntry SeedEntry() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "示例命令",
        Icon = "🟢",
        Directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Shell = "cmd",
        Command = "echo hello from Decklet",
        KeepOpen = true,
        Elevated = false,
    };
}
