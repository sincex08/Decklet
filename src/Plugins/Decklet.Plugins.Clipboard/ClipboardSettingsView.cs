using System.Windows;
using System.Windows.Controls;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.Clipboard;

/// <summary>Management view for the Clipboard plugin: maximum preview length.</summary>
/// <remarks>
/// Built entirely from <see cref="PluginViewTheme"/> factories so the view follows the
/// host theme. No in-view title: the host window already shows "剪贴板工具 · 设置".
/// </remarks>
public sealed class ClipboardSettingsView : UserControl, IPluginSettingsDirtyState
{
    private readonly IHostServices _host;
    private readonly TextBox _maxLengthBox;
    private readonly TextBlock _savedHint;
    private string _loadedMaxLength;

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    public ClipboardSettingsView(IHostServices host)
    {
        _host = host;
        var settings = ClipboardSettingsStore.Load();

        var root = PluginViewTheme.Root();
        var section = PluginViewTheme.Section();

        section.Children.Add(PluginViewTheme.Label("通知中最多显示的字符数"));
        section.Children.Add(_maxLengthBox = PluginViewTheme.Input(
            settings.MaxLength.ToString(), 120));
        section.Children.Add(PluginViewTheme.Hint("正整数；超长内容会截断并加省略号。"));
        _loadedMaxLength = _maxLengthBox.Text;
        _maxLengthBox.TextChanged += (_, _) => IsDirty = _maxLengthBox.Text != _loadedMaxLength;

        root.Children.Add(section);

        var saveButton = PluginViewTheme.PrimaryButton("保存");
        saveButton.Click += OnSave;
        root.Children.Add(saveButton);

        _savedHint = PluginViewTheme.StatusHint();
        root.Children.Add(_savedHint);

        Content = root;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(_maxLengthBox.Text.Trim(), out var maxLength) || maxLength <= 0)
            {
                _maxLengthBox.Focus();
                _maxLengthBox.SelectAll();
                PluginViewTheme.SetStatus(_savedHint, "请输入大于 0 的整数。", isError: true);
                return;
            }

            ClipboardSettingsStore.Save(new ClipboardSettings { MaxLength = maxLength });
            _loadedMaxLength = _maxLengthBox.Text;
            IsDirty = false;
            PluginViewTheme.SetStatus(_savedHint, "已保存。", isError: false);
            _host.Logger.Info("Clipboard: settings saved.");
        }
        catch (Exception ex)
        {
            PluginViewTheme.SetStatus(_savedHint, "保存失败：" + ex.Message, isError: true);
            _host.Logger.Error("Clipboard: failed to save settings", ex);
        }
    }
}
