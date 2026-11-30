namespace Decklet.Contracts;

/// <summary>
/// Marker interface implemented by the host's logger so plugins can write to the host log.
/// </summary>
public interface IDeckletLogger
{
    /// <summary>Write an informational message.</summary>
    void Info(string message);

    /// <summary>Write a warning message.</summary>
    void Warn(string message);

    /// <summary>Write an error message, optionally with the related exception.</summary>
    void Error(string message, Exception? exception = null);
}
