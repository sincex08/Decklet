namespace Decklet.Contracts;

/// <summary>
/// Optional interface for plugins that run a long-lived background service (a Bluetooth
/// listener, a file watcher, ...) instead of only contributing panel actions.
///
/// The host calls <see cref="StartAsync"/> after <see cref="IDeckletPlugin.Initialize"/>
/// when the plugin is enabled, and <see cref="StopAsync"/> before the plugin is disabled,
/// unloaded, or the host exits. Plugins implementing this interface are exempt from the
/// host's settings-save reload: their running state survives <c>PluginHost.Reload</c>,
/// which otherwise only reloads action-only plugins.
/// </summary>
public interface IDeckletBackgroundService
{
    /// <summary>
    /// Start the service. Called once per activation on a background thread; return when
    /// startup work that must block the host is done (listeners may kick off in-flight).
    /// </summary>
    Task StartAsync(CancellationToken stoppingToken);

    /// <summary>
    /// Stop the service. Must release sockets, timers and window hooks promptly; the host
    /// enforces a short timeout before considering the plugin unloadable.
    /// </summary>
    Task StopAsync();
}

/// <summary>
/// Optional synchronous last-chance hook called before a plugin assembly is unloaded or
/// the host exits. Implementations must return quickly and never throw.
/// </summary>
public interface IDeckletPluginShutdown
{
    /// <summary>Synchronous cleanup; best-effort, exceptions are swallowed by the host.</summary>
    void Shutdown();
}
