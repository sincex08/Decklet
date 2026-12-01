using System.ComponentModel;
using Decklet.Platform;

namespace Decklet.App.ViewModels;

/// <summary>
/// One plugin card in the v2 "插件管理" page. Only the short metadata the card shows is
/// kept: name, description, version, author — plus an action-count badge and the
/// enabled state that drives the toggle switch. Implements INotifyPropertyChanged so
/// toggling the switch updates the card (opacity, disabled chip, checkbox) in place
/// instead of requiring a full list rebuild (which made every switch flash).
/// </summary>
public sealed class PluginItemVm : INotifyPropertyChanged
{
    public PluginItemVm(PluginInfo info, bool isEnabled, int actionCount)
    {
        Info = info;
        Id = info.Id;
        Name = string.IsNullOrWhiteSpace(info.Name) ? info.Id : info.Name;
        Version = string.IsNullOrWhiteSpace(info.Version) ? "—" : info.Version;
        Author = string.IsNullOrWhiteSpace(info.Author) ? "未知作者" : info.Author!;
        Description = string.IsNullOrWhiteSpace(info.Description)
            ? "这个插件没有提供描述。"
            : info.Description!;
        _isEnabled = isEnabled;
        ActionCount = actionCount;
    }

    public PluginInfo Info { get; }

    public string Id { get; }

    public string Name { get; }

    public string Version { get; }

    public string Author { get; }

    public string Description { get; }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            OnPropertyChanged(nameof(IsEnabled));
            OnPropertyChanged(nameof(ContentOpacity));
        }
    }

    public int ActionCount { get; }

    public string ActionCountText => $"{ActionCount} 个动作";

    /// <summary>Name/description/avatar fade when disabled; the toggle itself stays legible.</summary>
    public double ContentOpacity => IsEnabled ? 1.0 : 0.6;

    public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name.Substring(0, 1).ToUpperInvariant();

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>One row in the "加载失败的插件" summary card.</summary>
public sealed class PluginErrorItemVm
{
    public PluginErrorItemVm(PluginLoadError error)
    {
        PluginId = string.IsNullOrWhiteSpace(error.PluginId) ? "(未知)" : error.PluginId;
        Path = error.Path;
        Error = error.Error;
    }

    public string PluginId { get; }

    public string Path { get; }

    public string Error { get; }
}
