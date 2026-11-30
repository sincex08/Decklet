using System.IO;
using System.Text.Json;
using Decklet.Contracts;

namespace Decklet.Plugins.Clipboard;

/// <summary>Persisted configuration for the Clipboard plugin (camelCase JSON).</summary>
internal sealed class ClipboardSettings
{
    public int MaxLength { get; set; } = 500;
}

/// <summary>Loads/saves settings.json beside the plugin or under %APPDATA%.</summary>
internal static class ClipboardSettingsStore
{
    internal const string PluginId = "decklet.clipboard";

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

    internal static ClipboardSettings Load()
    {
        foreach (var path in new[] { LocalSettingsPath, AppDataSettingsPath })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var settings = JsonSerializer.Deserialize<ClipboardSettings>(
                    File.ReadAllText(path), JsonOptions);
                if (settings is not null)
                {
                    if (settings.MaxLength <= 0)
                        settings.MaxLength = 500;
                    return settings;
                }
            }
            catch (Exception)
            {
                // A corrupt settings file must not prevent the action from running.
            }
        }
        return new ClipboardSettings();
    }

    internal static void Save(ClipboardSettings settings)
    {
        var path = AppDataSettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(settings, JsonOptions));
    }
}

/// <summary>Panel action that reads the clipboard and shows its text in a notification.</summary>
public sealed class ClipboardAction : IActionProvider
{
    private readonly IHostServices _host;

    public ClipboardAction(IHostServices host) => _host = host;

    public ActionDescriptor Descriptor { get; } = new()
    {
        TypeId = "decklet.clipboard.read",
        DisplayName = "读取剪贴板",
        Icon = "📋",
        Description = "查看并复制当前剪贴板文本"
    };

    public async Task<ExecutionResult> ExecuteAsync(ActionContext context)
    {
        try
        {
            var text = context.Services.GetClipboard();
            if (text is null)
            {
                _host.Logger.Warn("Clipboard: clipboard does not contain text.");
                return ExecutionResult.Fail("剪贴板中没有文本内容。");
            }

            var maxLength = ClipboardSettingsStore.Load().MaxLength;
            if (maxLength <= 0) maxLength = 500;
            var display = text.Length <= maxLength
                ? text
                : text[..maxLength] + $"…（已截断，共 {text.Length} 字符）";

            await context.Services.ShowNotificationAsync("剪贴板内容", display);
            _host.Logger.Info($"Clipboard: showed {Math.Min(text.Length, maxLength)} characters.");
            return ExecutionResult.Ok("已读取剪贴板内容。");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Clipboard: failed to read clipboard", ex);
            return ExecutionResult.Fail(ex.Message);
        }
    }
}
