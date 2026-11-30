using System.IO;
using System.Text.Json;
using Decklet.Contracts;

namespace Decklet.Plugins.Clock;

/// <summary>Persisted configuration for the Clock plugin (camelCase JSON).</summary>
internal sealed class ClockSettings
{
    public string Format { get; set; } = "yyyy-MM-dd HH:mm:ss";
}

/// <summary>Loads/saves settings.json beside the plugin or under %APPDATA%.</summary>
internal static class ClockSettingsStore
{
    internal const string PluginId = "decklet.clock";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    internal static string LocalSettingsPath =>
        Path.Combine(AppContext.BaseDirectory, "plugins", PluginId, "settings.json");

    internal static string AppDataSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Decklet", "plugins", PluginId, "settings.json");

    internal static ClockSettings Load()
    {
        foreach (var path in new[] { LocalSettingsPath, AppDataSettingsPath })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var settings = JsonSerializer.Deserialize<ClockSettings>(
                    File.ReadAllText(path), JsonOptions);
                if (settings is not null)
                {
                    if (string.IsNullOrWhiteSpace(settings.Format))
                        settings.Format = "yyyy-MM-dd HH:mm:ss";
                    return settings;
                }
            }
            catch (Exception)
            {
                // A corrupt settings file must not prevent the action from running.
            }
        }
        return new ClockSettings();
    }

    internal static void Save(ClockSettings settings)
    {
        var path = AppDataSettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(settings, JsonOptions));
    }
}

/// <summary>Panel action that copies the current time to the clipboard.</summary>
public sealed class ClockAction : IActionProvider
{
    private readonly IHostServices _host;

    public ClockAction(IHostServices host) => _host = host;

    public ActionDescriptor Descriptor { get; } = new()
    {
        TypeId = "decklet.clock.copy",
        DisplayName = "复制当前时间",
        Icon = "🕐",
        Description = "把当前时间复制到剪贴板"
    };

    public Task<ExecutionResult> ExecuteAsync(ActionContext context)
    {
        try
        {
            var format = ClockSettingsStore.Load().Format;
            if (string.IsNullOrWhiteSpace(format))
                format = "yyyy-MM-dd HH:mm:ss";

            var text = DateTime.Now.ToString(format);
            context.Services.SetClipboard(text);
            _host.Logger.Info($"Clock: copied time '{text}' to clipboard.");
            return Task.FromResult(ExecutionResult.Ok($"已复制：{text}"));
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Clock: failed to copy time", ex);
            return Task.FromResult(ExecutionResult.Fail(ex.Message));
        }
    }
}
