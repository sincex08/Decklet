using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.Platform;

/// <summary>
/// Concrete <see cref="IPluginContext"/> passed to each plugin during
/// <see cref="IDeckletPlugin.Initialize"/>. Bridges the plugin into the
/// host's <see cref="PluginHost"/> and Core services.
/// </summary>
internal sealed class PluginContext : IPluginContext
{
    private readonly PluginMetadata _meta;
    private readonly PluginHost     _host;
    private readonly IDeckletLogger _logger;
    private readonly IHostServices  _services;
    private readonly List<IActionProvider> _providers;

    internal PluginContext(PluginMetadata meta, PluginHost host, List<IActionProvider> providers)
    {
        _meta      = meta;
        _host      = host;
        _providers = providers;
        _logger    = new PluginLogger(meta.Id);
        _services  = host.CreateHostServices(meta.Id, _logger);
    }

    public IDeckletLogger Logger  => _logger;
    public IHostServices  Host    => _services;

    public void RegisterAction(IActionProvider provider)
    {
        // Capture into this plugin's own list so the host can filter by enabled state
        // without retaining a provider whose load context may later be unloaded.
        _host.RegisterActionProvider(provider, _meta.Id, _providers);
    }

    // ── Scoped logger ───────────────────────────────────────────────────────

    private sealed class PluginLogger : IDeckletLogger
    {
        private readonly string _prefix;

        internal PluginLogger(string pluginId) => _prefix = $"[{pluginId}]";

        public void Info (string message)        => Log.Info ($"{_prefix} {message}");
        public void Warn (string message)        => Log.Warn ($"{_prefix} {message}");
        public void Error(string message, Exception? ex = null)
            => Log.Error($"{_prefix} {message}", ex);
    }
}
