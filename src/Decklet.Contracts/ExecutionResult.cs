namespace Decklet.Contracts;

/// <summary>Result of running one panel action.</summary>
/// <param name="Success">Whether the action completed successfully.</param>
/// <param name="Message">Optional user-facing message (logged by the host).</param>
public sealed record ExecutionResult(bool Success, string? Message = null)
{
    /// <summary>Successful result with an optional message.</summary>
    public static ExecutionResult Ok(string? message = null) => new(true, message);

    /// <summary>Failed result with a user-facing message.</summary>
    public static ExecutionResult Fail(string message) => new(false, message);
}
