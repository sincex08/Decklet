namespace Decklet.Contracts;

/// <summary>
/// Optional host capabilities beyond <see cref="IHostServices"/> that plugins can obtain
/// by casting <see cref="IPluginContext.Host"/>. Kept separate so older hosts remain
/// compatible with plugins that only use <see cref="IHostServices"/>.
/// </summary>
public interface IPluginHostEnvironment
{
    /// <summary>Absolute folder where the host keeps Decklet's per-user data.</summary>
    string DataDirectory { get; }

    /// <summary>Version of the Decklet host process that loaded the plugin.</summary>
    Version HostVersion { get; }
}
