using System.Windows;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// Entry point of the RunCmd plugin. Each configured command entry becomes one panel
/// button; the plugin also provides its own management UI (entry list editor).
/// </summary>
public sealed class RunCmdPlugin : IDeckletPlugin, IPluginSettingsViewProvider
{
    public PluginMetadata Metadata { get; } = new(
        Id: "decklet.runcmd",
        Name: "目录命令",
        Version: "1.0.0",
        Author: "Decklet",
        Description: "在配置好的目录里执行预设命令（如启动 nginx），支持 cmd / PowerShell、保持打开与提权",
        MinHostVersion: "1.0.0",
        Permissions: ["process.start", "shell.execute"]);

    public void Initialize(IPluginContext context)
    {
        foreach (var entry in CommandStore.Load())
        {
            context.RegisterAction(new RunCmdProvider(entry));
        }
    }

    public UIElement CreateSettingsView(IHostServices host) => new RunCmdSettingsView();
}
