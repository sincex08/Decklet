namespace Decklet.Contracts;

/// <summary>
/// Entry point of a Decklet plugin. The host discovers the implementation via
/// <c>Decklet.Contracts.IDeckletPlugin</c> in the plugin assembly and calls
/// <see cref="Initialize"/> once before any action is executed.
/// </summary>
public interface IDeckletPlugin
{
    /// <summary>Static metadata about this plugin.</summary>
    PluginMetadata Metadata { get; }

    /// <summary>
    /// Called once when the plugin is loaded. Use <paramref name="context"/> to register
    /// action providers and capture services the plugin needs at runtime.
    /// </summary>
    void Initialize(IPluginContext context);
}
