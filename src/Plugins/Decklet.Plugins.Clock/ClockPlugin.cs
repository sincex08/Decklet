using System.Windows;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.Clock;

/// <summary>Entry point of the Clock plugin; also provides its own management UI.</summary>
public sealed class ClockPlugin : IDeckletPlugin, IPluginSettingsViewProvider
{
    public PluginMetadata Metadata { get; } = new(
        Id: "decklet.clock",
        Name: "时间助手",
        Version: "1.0.0",
        Author: "Decklet",
        Description: "把当前时间复制到剪贴板",
        MinHostVersion: "1.0.0",
        Permissions: ["clipboard.access"]);

    public void Initialize(IPluginContext context)
        => context.RegisterAction(new ClockAction(context.Host));

    public UIElement CreateSettingsView(IHostServices host) => new ClockSettingsView(host);
}
