using System.Text.Json;
using Decklet.Contracts;

namespace Decklet.Platform;

/// <summary>
/// The on-disk shape of <c>plugin.json</c>. Extends <see cref="PluginMetadata"/> with
/// <see cref="Entry"/>, which names the plugin assembly inside the plugin folder.
/// </summary>
internal sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string? Author { get; set; }
    public string? Description { get; set; }
    public string MinHostVersion { get; set; } = "";
    public string[]? Permissions { get; set; }

    /// <summary>
    /// When true, a seed copy installed for the first time is added to enabled.json.
    /// Existing enabled.json is extended, so upgrading an installed Decklet ships the
    /// feature enabled without overriding a user's later decision to disable it.
    /// </summary>
    public bool DefaultEnabled { get; set; }

    /// <summary>
    /// File name of the plugin assembly (e.g. <c>"Decklet.Plugins.Core.dll"</c>).
    /// Optional — when omitted the host guesses, preferring a dll whose name is not a
    /// well-known host assembly.
    /// </summary>
    public string? Entry { get; set; }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    internal PluginMetadata ToMetadata() => new(
        Id,
        Name,
        Version,
        Author,
        Description,
        MinHostVersion,
        Permissions ?? Array.Empty<string>());
}
