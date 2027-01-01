using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// One configured command: what the panel button shows and what is run in which directory.
/// </summary>
public sealed class CommandEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = "🚀";
    public string Directory { get; set; } = string.Empty;
    public string Shell { get; set; } = "cmd";
    public string Command { get; set; } = string.Empty;
    public bool KeepOpen { get; set; } = true;
    public bool Elevated { get; set; }
}

/// <summary>
/// Persists the command list to %APPDATA%\Decklet\plugins\decklet.runcmd\commands.json.
/// A missing file starts with one useful default (view this machine's IP configuration).
/// </summary>
public static class CommandStore
{
    private const string LegacySeedName = "示例命令";
    private const string LegacySeedCommand = "echo hello from Decklet";

    public static string SettingsDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Decklet", "plugins", "decklet.runcmd");

    public static string SettingsPath { get; } = Path.Combine(SettingsDirectory, "commands.json");

    public static List<CommandEntry> Load()
    {
        if (!File.Exists(SettingsPath))
            return new List<CommandEntry> { SeedEntry() };

        try
        {
            var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            var entries = JsonSerializer.Deserialize(json, CommandJsonContext.Default.ListCommandEntry);
            if (entries is null)
                return new List<CommandEntry>();

            // The very first seed was a meaningless demo. Treat an untouched copy of it as
            // "not configured yet" so updating users get the useful default instead.
            if (entries.Count == 1
                && string.Equals(entries[0].Name, LegacySeedName, StringComparison.Ordinal)
                && string.Equals(entries[0].Command, LegacySeedCommand, StringComparison.Ordinal))
            {
                return new List<CommandEntry> { SeedEntry() };
            }

            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            TryParkCorruptFile();
            return new List<CommandEntry>();
        }
    }

    public static void Save(IReadOnlyList<CommandEntry> entries)
    {
        Directory.CreateDirectory(SettingsDirectory);
        var json = JsonSerializer.Serialize(entries.ToList(), CommandJsonContext.Default.ListCommandEntry);
        File.WriteAllText(SettingsPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>The default command for a fresh install: show this machine's IP configuration.</summary>
    public static CommandEntry SeedEntry() => new()
    {
        Name = "查看本机 IP",
        Icon = "🌐",
        Directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Shell = "cmd",
        Command = "ipconfig /all",
        KeepOpen = true,
        Elevated = false,
    };

    private static void TryParkCorruptFile()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return;
            var parked = Path.Combine(
                SettingsDirectory,
                $"commands.json.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Move(SettingsPath, parked, overwrite: true);
        }
        catch
        {
            // Best effort only; loading already fell back to an empty list.
        }
    }
}

/// <summary>
/// Source-generated (reflection-free) serialization for the command list. Reflective
/// System.Text.Json caches its metadata in process-wide tables, which keeps a collectible
/// plugin load context alive and the old DLL locked after an update; typed metadata generated
/// here carries no such root.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(List<CommandEntry>))]
internal partial class CommandJsonContext : JsonSerializerContext
{
}
