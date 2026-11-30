using System.Windows;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.Clipboard;

/// <summary>Entry point of the Clipboard plugin; also provides its own management UI.</summary>
public sealed class ClipboardPlugin : IDeckletPlugin, IPluginSettingsViewProvider
{
    public PluginMetadata Metadata { get; } = new(
        Id: "decklet.clipboard",
        Name: "剪贴板工具",
        Version: "1.0.0",
        Author: "Decklet",
        Description: "查看并复制当前剪贴板文本",
        MinHostVersion: "1.0.0",
        Permissions: ["clipboard.access"]);

    public void Initialize(IPluginContext context)
        => context.RegisterAction(new ClipboardAction(context.Host));

    public UIElement CreateSettingsView(IHostServices host) => new ClipboardSettingsView(host);
}
