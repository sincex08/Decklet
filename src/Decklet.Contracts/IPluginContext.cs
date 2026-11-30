namespace Decklet.Contracts;

/// <summary>Registration surface given to a plugin during <see cref="IDeckletPlugin.Initialize"/>.</summary>
public interface IPluginContext
{
    /// <summary>Register a panel action. One provider = one panel button.</summary>
    void RegisterAction(IActionProvider provider);

    /// <summary>Logger scoped to this plugin.</summary>
    IDeckletLogger Logger { get; }

    /// <summary>Host services (dialogs, clipboard, notifications, path resolution).</summary>
    IHostServices Host { get; }
}
