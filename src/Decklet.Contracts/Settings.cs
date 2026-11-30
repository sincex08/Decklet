namespace Decklet.Contracts;

/// <summary>Application-level settings for the Decklet host.</summary>
public sealed class Settings
{
    /// <summary>Global hotkey that toggles the panel. Format: modifiers + key, e.g. <c>"Ctrl+;"</c>.</summary>
    public string Hotkey { get; set; } = "Ctrl+;";

    /// <summary>UI theme.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Visual settings of the action panel.</summary>
    public PanelSettings Panel { get; set; } = new();
}
