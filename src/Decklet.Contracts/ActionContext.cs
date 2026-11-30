namespace Decklet.Contracts;

/// <summary>
/// Context passed to <see cref="IActionProvider.ExecuteAsync"/> for one panel click.
/// Decklet no longer has user-defined action instances or scenes, so this is deliberately
/// small: the foreground snapshot, host services and a cancellation token.
/// </summary>
public sealed class ActionContext
{
    /// <summary>Snapshot of the foreground window when the button was pressed.</summary>
    public required ForegroundInfo Foreground { get; init; }

    /// <summary>Host services (dialogs, clipboard, notifications, path resolution).</summary>
    public required IHostServices Services { get; init; }

    /// <summary>Cancellation token signalled when the host shuts down.</summary>
    public CancellationToken CancellationToken { get; init; }
}
