using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// Editable view-model behind one command card. Property changes flow straight from the
/// bound inputs, and <see cref="ToEntry"/> produces the persisted shape on save.
/// </summary>
public sealed class RunCmdEntryModel : INotifyPropertyChanged
{
    private static readonly string[] SupportedShells = { "cmd", "powershell" };

    private string _icon;
    private string _name;
    private string _directory;
    private string _shell;
    private string _command;
    private bool _keepOpen;
    private bool _elevated;
    private bool _canMoveUp;
    private bool _canMoveDown;
    private int _displayIndex;

    public RunCmdEntryModel(CommandEntry entry)
    {
        Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id;
        _icon = entry.Icon ?? string.Empty;
        _name = entry.Name ?? string.Empty;
        _directory = entry.Directory ?? string.Empty;
        _shell = SupportedShells.FirstOrDefault(
                     s => string.Equals(s, entry.Shell, StringComparison.OrdinalIgnoreCase))
                 ?? SupportedShells[0];
        _command = entry.Command ?? string.Empty;
        _keepOpen = entry.KeepOpen;
        _elevated = entry.Elevated;
    }

    public string Id { get; }

    public string Icon
    {
        get => _icon;
        set
        {
            var next = value ?? string.Empty;
            if (_icon == next)
                return;
            _icon = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IconPreview));
        }
    }

    /// <summary>The symbol shown on the panel button; blank input falls back to the default rocket.</summary>
    public string IconPreview => string.IsNullOrWhiteSpace(Icon) ? "🚀" : Icon;

    public string Name
    {
        get => _name;
        set => Set(ref _name, value ?? string.Empty);
    }

    public string Directory
    {
        get => _directory;
        set => Set(ref _directory, value ?? string.Empty);
    }

    public string Shell
    {
        get => _shell;
        set => Set(ref _shell, value ?? SupportedShells[0]);
    }

    public string Command
    {
        get => _command;
        set => Set(ref _command, value ?? string.Empty);
    }

    public bool KeepOpen
    {
        get => _keepOpen;
        set => Set(ref _keepOpen, value);
    }

    public bool Elevated
    {
        get => _elevated;
        set => Set(ref _elevated, value);
    }

    public bool CanMoveUp
    {
        get => _canMoveUp;
        set => Set(ref _canMoveUp, value);
    }

    public bool CanMoveDown
    {
        get => _canMoveDown;
        set => Set(ref _canMoveDown, value);
    }

    /// <summary>One-based position in the list, refreshed by the view after add/remove/move.</summary>
    public int DisplayIndex
    {
        get => _displayIndex;
        set
        {
            if (Set(ref _displayIndex, value))
                OnPropertyChanged(nameof(Title));
        }
    }

    public string Title => $"命令 {DisplayIndex}";

    public event PropertyChangedEventHandler? PropertyChanged;

    public CommandEntry ToEntry() => new()
    {
        Id = Id,
        Icon = Icon.Trim(),
        Name = Name.Trim(),
        Directory = Directory.Trim(),
        Shell = SupportedShells.Contains(Shell, StringComparer.Ordinal) ? Shell : SupportedShells[0],
        Command = Command.Trim(),
        KeepOpen = KeepOpen,
        Elevated = Elevated,
    };

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
