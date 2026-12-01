namespace Decklet.Contracts.Wpf;

/// <summary>
/// Optional interface for plugin settings views that track unsaved edits. When the host
/// closes the plugin's settings window and the view reports pending changes, the host
/// asks the user to confirm before discarding them.
/// </summary>
public interface IPluginSettingsDirtyState
{
    /// <summary>True when the view holds edits that have not been persisted yet.</summary>
    bool IsDirty { get; }
}
