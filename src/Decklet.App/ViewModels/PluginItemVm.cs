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

    /// <summary>Display text for the update button: "更新 → 1.0.2".</summary>
    public string UpdateButtonText => $"更新 → {LatestVersion}";

    private string? _latestVersion;

    /// <summary>Newest published version when it is newer than <see cref="Version"/>; null when up to date.</summary>
    public string? LatestVersion
    {
        get => _latestVersion;
        private set
        {
            if (_latestVersion == value) return;
            _latestVersion = value;
            OnPropertyChanged(nameof(LatestVersion));
            OnPropertyChanged(nameof(HasUpdate));
            OnPropertyChanged(nameof(UpdateVisibility));
            OnPropertyChanged(nameof(UpdateBadgeVisibility));
            OnPropertyChanged(nameof(UpdateButtonText));
        }
    }

    private bool _isIncompatible;

    /// <summary>A newer release exists but needs a newer Decklet — shown as a hint, no button.</summary>
    public bool IsIncompatible
    {
        get => _isIncompatible;
        private set
        {
            if (_isIncompatible == value) return;
            _isIncompatible = value;
            OnPropertyChanged(nameof(IsIncompatible));
            OnPropertyChanged(nameof(IncompatibleText));
            OnPropertyChanged(nameof(UpdateBadgeVisibility));
            OnPropertyChanged(nameof(UpdateVisibility));
        }
    }

    private bool _isUpdating;

    public bool IsUpdating
    {
        get => _isUpdating;
        set
        {
            if (_isUpdating == value) return;
            _isUpdating = value;
            OnPropertyChanged(nameof(IsUpdating));
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanUpdate));
        }
    }

    private int _updateProgress;

    /// <summary>Download progress 0–100 while <see cref="IsUpdating"/>.</summary>
    public int UpdateProgress
    {
        get => _updateProgress;
        set
        {
            if (_updateProgress == value) return;
            _updateProgress = value;
            OnPropertyChanged(nameof(UpdateProgress));
            OnPropertyChanged(nameof(UpdateProgressText));
        }
    }

    public string UpdateProgressText => $"下载中 {UpdateProgress}%";

    public bool HasUpdate => LatestVersion is not null && !IsIncompatible;

    /// <summary>The update button is clickable only when an update exists and none is running.</summary>
    public bool CanUpdate => HasUpdate && !IsUpdating;

    public System.Windows.Visibility UpdateVisibility
        => HasUpdate ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public System.Windows.Visibility UpdateBadgeVisibility
        => LatestVersion is not null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <summary>Card actions (uninstall / toggle) are disabled while an update installs.</summary>
    public bool IsBusy => IsUpdating;

    public string IncompatibleText => $"新版本 {LatestVersion} 需要更新 Decklet";

    /// <summary>Sets the update state from the coordinator; null clears it.</summary>
    public void SetUpdateState(string? latestVersion, bool incompatible)
    {
        IsIncompatible = incompatible;
        LatestVersion = latestVersion;
    }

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
