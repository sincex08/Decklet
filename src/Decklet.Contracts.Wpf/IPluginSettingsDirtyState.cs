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

    /// <summary>
    /// True when the saved changes altered the set or order of panel buttons the plugin
    /// contributes (e.g. a command list gained or lost entries), so the host must reload
    /// its providers when the settings window closes. Plain configuration edits stay
    /// false — the host then skips the multi-second plugin reload entirely.
    /// </summary>
    bool RequiresHostReload => false;
}
