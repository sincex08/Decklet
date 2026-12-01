namespace Decklet.Contracts;

/// <summary>Visual settings of the Decklet action panel.</summary>
public sealed class PanelSettings
{
    /// <summary>Number of columns of action buttons on the panel.</summary>
    public int Columns { get; set; } = 6;

    /// <summary>Edge length of one action button, in device-independent pixels.</summary>
    public int ButtonSize { get; set; } = 80;

    /// <summary>Opacity of the panel window (0.0 – 1.0).</summary>
    public double Opacity { get; set; } = 0.97;

    /// <summary>
    /// When true the panel opens at the mouse cursor; when false it opens
    /// centered in the monitor's work area.
    /// </summary>
    public bool FollowMouse { get; set; } = true;

    /// <summary>
    /// Global panel button order: a full sequence of action TypeIds. Actions not listed
    /// (newly installed plugins) are appended after the listed ones in TypeId order; ids
    /// of actions that no longer exist are ignored. The position of a slot decides the
    /// number-key shortcut (slots 1-9 map to keys 1-9).
    /// </summary>
    public List<string> SlotOrder { get; set; } = new();
}
