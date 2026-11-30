namespace Decklet.Contracts;

/// <summary>
/// Static metadata describing a Decklet plugin. Returned by <see cref="IDeckletPlugin.Metadata"/>.
/// </summary>
/// <param name="Id">
/// Unique, stable identifier for the plugin. Use reverse-domain style, e.g. <c>"com.example.terminal"</c>.
/// </param>
/// <param name="Name">Human-readable plugin name shown in the UI.</param>
/// <param name="Version">Plugin version, e.g. <c>"1.0.0"</c>.</param>
/// <param name="Author">Optional author name or contact.</param>
/// <param name="Description">Optional short description of what the plugin provides.</param>
/// <param name="MinHostVersion">
/// Minimum Decklet host version required, e.g. <c>"0.1.0"</c>. The host refuses to load
/// plugins whose <see cref="MinHostVersion"/> is greater than the running host version.
/// </param>
/// <param name="Permissions">
/// Permissions the plugin requests. Recognised values include
/// <c>"process.start"</c>, <c>"keyboard.inject"</c>, <c>"shell.execute"</c>,
/// <c>"clipboard.access"</c>, and <c>"ui.dialog"</c>. The host may prompt the user before granting.
/// </param>
public sealed record PluginMetadata(
    string Id,
    string Name,
    string Version,
    string? Author,
    string? Description,
    string MinHostVersion,
    string[] Permissions);
