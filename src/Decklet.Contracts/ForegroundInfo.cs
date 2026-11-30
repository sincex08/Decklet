namespace Decklet.Contracts;

/// <summary>Snapshot of the foreground window captured when a panel button is pressed.</summary>
/// <param name="Hwnd">Native window handle of the foreground window.</param>
/// <param name="ProcessName">Owning process name without extension (e.g. <c>"explorer"</c>).</param>
/// <param name="WindowTitle">Title text of the foreground window.</param>
/// <param name="IsUwp">Whether the process is a UWP / MSIX-packaged app.</param>
public sealed record ForegroundInfo(
    IntPtr Hwnd,
    string ProcessName,
    string WindowTitle,
    bool IsUwp);
