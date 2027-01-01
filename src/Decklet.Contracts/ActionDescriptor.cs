namespace Decklet.Contracts;

/// <summary>
/// Static descriptor of one panel action contributed by a plugin.
/// One <see cref="IActionProvider"/> is one button on the Decklet panel — there is no
/// host-side action instance, parameter form or scene model any more. A plugin that needs
/// configuration renders its own management view (see <c>Decklet.Contracts.Wpf</c>).
/// </summary>
public sealed class ActionDescriptor
{
    /// <summary>
    /// Unique, dot-namespaced identifier (e.g. <c>"decklet.runcmd.&lt;entry-id&gt;"</c>).
    /// Prefix it with the plugin id to avoid collisions.
    /// </summary>
    public required string TypeId { get; init; }

    /// <summary>Short label shown on the panel button.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Emoji or short text shown above the label. Falls back to a default icon.</summary>
    public string? Icon { get; init; }

    /// <summary>One-line description shown as a tooltip.</summary>
    public string? Description { get; init; }
}
