namespace Decklet.Contracts;

/// <summary>Selectable UI theme.</summary>
public enum AppTheme
{
    /// <summary>Follow the Windows app theme (light / dark), re-resolved at startup.</summary>
    System = 0,

    /// <summary>Always light.</summary>
    Light = 1,

    /// <summary>Always dark.</summary>
    Dark = 2,
}
