using System.Windows;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.ViewIp;

/// <summary>Entry point of the ViewIp plugin; also provides its own management UI.</summary>
public sealed class ViewIpPlugin : IDeckletPlugin, IPluginSettingsViewProvider
{
    public PluginMetadata Metadata { get; } = new(
        Id: "decklet.viewip",
        Name: "查看本机 IP",
        Version: "1.0.1",
        Author: "Decklet",
        Description: "在一个终端窗口里查看本机网络配置",
        MinHostVersion: "1.0.0",
        Permissions: ["process.start", "shell.execute"]);

    private IHostServices? _host;

    public void Initialize(IPluginContext context)
    {
        _host = context.Host;
        context.RegisterAction(new ViewIpAction(context.Host));
    }

    public UIElement CreateSettingsView(IHostServices host) => new ViewIpSettingsView(host);
}
