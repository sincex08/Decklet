using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Decklet.Contracts;

namespace Decklet.Plugins.ViewIp;

/// <summary>Persisted configuration for the ViewIp plugin (camelCase JSON).</summary>
internal sealed class ViewIpSettings
{
    public string Command { get; set; } = "ipconfig /all";
    public bool KeepOpen { get; set; } = true;
}

/// <summary>Loads/saves settings.json beside the plugin or under %APPDATA%.</summary>
internal static class ViewIpSettingsStore
{
    internal const string PluginId = "decklet.viewip";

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

    internal static ViewIpSettings Load()
    {
        // The plugin's own folder wins; the roaming profile is the user-configured fallback.
        foreach (var path in new[] { LocalSettingsPath, AppDataSettingsPath })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var settings = JsonSerializer.Deserialize<ViewIpSettings>(
                    File.ReadAllText(path), JsonOptions);
                if (settings is not null)
                {
                    if (string.IsNullOrWhiteSpace(settings.Command))
                        settings.Command = "ipconfig /all";
                    return settings;
                }
            }
            catch (Exception)
            {
                // A corrupt settings file must not prevent the action from running.
            }
        }
        return new ViewIpSettings();
    }

    internal static void Save(ViewIpSettings settings)
    {
        var path = AppDataSettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(settings, JsonOptions));
    }
}

/// <summary>Panel action that opens a terminal showing the machine's network configuration.</summary>
public sealed class ViewIpAction : IActionProvider
{
    private readonly IHostServices _host;

    public ViewIpAction(IHostServices host) => _host = host;

    public ActionDescriptor Descriptor { get; } = new()
    {
        TypeId = "decklet.viewip.show",
        DisplayName = "查看本机IP",
        Icon = "🌐",
        Description = "运行 ipconfig 查看本机网络配置"
    };

    public Task<ExecutionResult> ExecuteAsync(ActionContext context)
    {
        try
        {
            var settings = ViewIpSettingsStore.Load();
            var command = string.IsNullOrWhiteSpace(settings.Command)
                ? "ipconfig /all"
                : settings.Command;
            var switchFlag = settings.KeepOpen ? "/k" : "/c";

            _host.Logger.Info($"ViewIp: starting cmd.exe {switchFlag} {command}");

            Process.Start(new ProcessStartInfo("cmd.exe")
            {
                Arguments = $"{switchFlag} {command}",
                UseShellExecute = true
            });

            return Task.FromResult(ExecutionResult.Ok("已打开 ipconfig 终端。"));
        }
        catch (Exception ex)
        {
            _host.Logger.Error("ViewIp: failed to start terminal", ex);
            return Task.FromResult(ExecutionResult.Fail(ex.Message));
        }
    }
}
