namespace Decklet.Contracts;

/// <summary>
/// The set of host capabilities exposed to plugins. Obtained via
/// <see cref="IPluginContext.Host"/> or <see cref="ActionContext.Services"/>.
/// </summary>
public interface IHostServices
{
    /// <summary>Logger that writes to the host's log.</summary>
    IDeckletLogger Logger { get; }

    /// <summary>
    /// Show a modal text-input dialog. Returns the entered text, or <c>null</c> if the user cancelled.
    /// </summary>
    Task<string?> ShowInputDialogAsync(string title, string? defaultValue = null);

    /// <summary>Show a non-modal notification toast.</summary>
    Task ShowNotificationAsync(string title, string message);

    /// <summary>Replace the clipboard contents with <paramref name="text"/>.</summary>
    void SetClipboard(string text);

    /// <summary>Return the current clipboard text, or <c>null</c> if it does not contain text.</summary>
    string? GetClipboard();

    /// <summary>
    /// Resolve <paramref name="path"/> to an absolute path: expand <c>%ENV%</c> variables and resolve
    /// relative paths against the working directory. Bare file names (no separator) are left
    /// unchanged so the OS can find them on <c>PATH</c>.
    /// </summary>
    string ResolvePath(string path);
}
