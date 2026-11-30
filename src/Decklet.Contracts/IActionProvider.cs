namespace Decklet.Contracts;

/// <summary>
/// One button on the Decklet panel, contributed by a plugin. Register an instance for each
/// action you want to expose; the host renders a button from <see cref="Descriptor"/> and
/// calls <see cref="ExecuteAsync"/> when the user presses it.
/// </summary>
public interface IActionProvider
{
    /// <summary>Label / icon / tooltip of the panel button.</summary>
    ActionDescriptor Descriptor { get; }

    /// <summary>Run the action.</summary>
    Task<ExecutionResult> ExecuteAsync(ActionContext context);
}
