using System.Windows;

namespace Decklet.Contracts.Wpf;

/// <summary>
/// Optional WPF extension contract. A plugin implements this on the same class as
/// <see cref="Decklet.Contracts.IDeckletPlugin"/> to contribute its own management UI.
/// The host shows this view inside a standalone window when the user clicks the plugin's
/// card in "插件管理". There is no fixed form: the plugin owns the entire visual tree and
/// persists its own configuration via <see cref="Decklet.Contracts.IHostServices"/>.
/// </summary>
/// <remarks>
/// Keep this in a separate assembly so headless plugins and the Platform/Core layers do
/// not need a WPF reference. The host app references both contract assemblies.
/// </remarks>
public interface IPluginSettingsViewProvider
{
    /// <summary>
    /// Create the root element of the plugin's management view. Called fresh each time the
    /// user opens the window; <paramref name="host"/> gives access to host services.
    /// </summary>
    UIElement CreateSettingsView(Decklet.Contracts.IHostServices host);
}
