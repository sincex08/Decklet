using System.Windows;
using System.Windows.Controls;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.ViewIp;

/// <summary>Management view for the ViewIp plugin: terminal command and window behaviour.</summary>
/// <remarks>
/// Built entirely from <see cref="PluginViewTheme"/> factories so the view follows the
/// host theme. No in-view title: the host window already shows "查看本机 IP · 设置".
/// </remarks>
public sealed class ViewIpSettingsView : UserControl, IPluginSettingsDirtyState
{
    private readonly IHostServices _host;
    private readonly TextBox _commandBox;
    private readonly CheckBox _keepOpenBox;
    private readonly TextBlock _savedHint;
    private string _loadedCommand;
    private bool _loadedKeepOpen;

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    public ViewIpSettingsView(IHostServices host)
    {
        _host = host;

        var settings = ViewIpSettingsStore.Load();

        var root = PluginViewTheme.Root();
        var section = PluginViewTheme.Section();

        section.Children.Add(PluginViewTheme.Label("终端命令"));
        section.Children.Add(_commandBox = PluginViewTheme.Input(settings.Command, 320));
        section.Children.Add(PluginViewTheme.Hint("在 cmd 中执行；执行前会还原前台窗口。"));
        section.Children.Add(_keepOpenBox = PluginViewTheme.Check("保留终端窗口", settings.KeepOpen));
        _loadedCommand = settings.Command;
        _loadedKeepOpen = settings.KeepOpen;
        _commandBox.TextChanged += (_, _) => UpdateDirty();
        _keepOpenBox.Checked += (_, _) => UpdateDirty();
        _keepOpenBox.Unchecked += (_, _) => UpdateDirty();

        root.Children.Add(section);

        var saveButton = PluginViewTheme.PrimaryButton("保存");
        saveButton.Click += OnSave;
        root.Children.Add(saveButton);

        _savedHint = PluginViewTheme.StatusHint();
        root.Children.Add(_savedHint);

        Content = root;
    }

    private void UpdateDirty() =>
        IsDirty = _commandBox.Text.Trim() != _loadedCommand || (_keepOpenBox.IsChecked ?? false) != _loadedKeepOpen;

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var command = _commandBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(command))
            {
                _commandBox.Focus();
                PluginViewTheme.SetStatus(_savedHint, "命令不能为空。", isError: true);
                return;
            }

            var keepOpen = _keepOpenBox.IsChecked ?? false;
            ViewIpSettingsStore.Save(new ViewIpSettings
            {
                Command = command,
                KeepOpen = keepOpen
            });
            _loadedCommand = command;
            _loadedKeepOpen = keepOpen;
            IsDirty = false;
            PluginViewTheme.SetStatus(_savedHint, "已保存。", isError: false);
            _host.Logger.Info("ViewIp: settings saved.");
        }
        catch (Exception ex)
        {
            PluginViewTheme.SetStatus(_savedHint, "保存失败：" + ex.Message, isError: true);
            _host.Logger.Error("ViewIp: failed to save settings", ex);
        }
    }
}
