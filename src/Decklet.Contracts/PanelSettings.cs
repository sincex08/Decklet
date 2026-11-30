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
}
