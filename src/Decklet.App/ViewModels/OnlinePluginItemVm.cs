using System.ComponentModel;
using System.Windows;
using Decklet.Platform;

namespace Decklet.App.ViewModels;

/// <summary>
/// One row of the "在线插件" card: a release from the update index that is either not
/// installed (→ 安装) or installed with a newer version available (→ 更新). The index
/// carries only id/version/name/description, so that is all the row can show.
/// </summary>
public sealed class OnlinePluginItemVm : INotifyPropertyChanged
{
    public OnlinePluginItemVm(PluginReleaseInfo release, string? installedVersion, bool compatible)
    {
        Release = release;
        Id = release.Id;
        InstalledVersion = installedVersion;
        Name = string.IsNullOrWhiteSpace(release.Name) ? release.Id : release.Name!;
        Version = release.Version;
        Description = string.IsNullOrWhiteSpace(release.Description)
            ? "这个插件没有提供描述。"
            : release.Description!;
        IsCompatible = compatible;
    }

    public PluginReleaseInfo Release { get; }

    public string Id { get; }

    /// <summary>Version on disk when the plugin is installed; null when it is not.</summary>
    public string? InstalledVersion { get; }

    public bool IsInstalled => InstalledVersion is not null;

    public Visibility InstalledVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;

    public string Name { get; }

    public string Version { get; }

    public string Description { get; }

    /// <summary>False when the release needs a newer host; the button becomes a hint.</summary>
    public bool IsCompatible { get; }

    public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name.Substring(0, 1).ToUpperInvariant();

    public string ActionText => IsInstalled ? $"更新 → {Version}" : "安装";

    public string HintText => IsCompatible
        ? (InstalledVersion is null ? SizeText : $"{InstalledVersion} → {Version} · {SizeText}")
        : $"需要 Decklet ≥ {Release.MinHostVersion}";

    private string SizeText => Release.Size > 0
        ? $"{Release.Size / 1024.0:0.#} KB"
        : "大小未知";

    public string? Notes => Release.Notes;

    public Visibility NotesVisibility => string.IsNullOrWhiteSpace(Notes) ? Visibility.Collapsed : Visibility.Visible;

    private bool _isBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanAct));
            OnPropertyChanged(nameof(BusyTextVisibility));
            OnPropertyChanged(nameof(ActionText));
        }
    }

    private int _progress;

    public int Progress
    {
        get => _progress;
        set
        {
            if (_progress == value) return;
            _progress = value;
            OnPropertyChanged(nameof(Progress));
            OnPropertyChanged(nameof(BusyText));
        }
    }

    public bool CanAct => IsCompatible && !IsBusy;

    public Visibility BusyTextVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    public string BusyText => IsInstalled ? $"更新中 {Progress}%" : $"下载中 {Progress}%";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
