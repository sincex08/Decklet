using System.Windows;
using System.Windows.Controls;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.Clock;

/// <summary>Management view for the Clock plugin: custom time format.</summary>
/// <remarks>
/// Built entirely from <see cref="PluginViewTheme"/> factories so the view follows the
/// host theme. No in-view title: the host window already shows "时间助手 · 设置".
/// </remarks>
public sealed class ClockSettingsView : UserControl, IPluginSettingsDirtyState
{
    private readonly IHostServices _host;
    private readonly TextBox _formatBox;
    private readonly TextBlock _savedHint;
    private string _loadedFormat;

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    public ClockSettingsView(IHostServices host)
    {
        _host = host;
        var settings = ClockSettingsStore.Load();

        var root = PluginViewTheme.Root();
        var section = PluginViewTheme.Section();

        section.Children.Add(PluginViewTheme.Label("时间格式（.NET 日期时间格式字符串）"));
        section.Children.Add(_formatBox = PluginViewTheme.Input(settings.Format, 260));
        section.Children.Add(PluginViewTheme.Hint("示例：yyyy-MM-dd HH:mm:ss"));
        _loadedFormat = settings.Format;
        _formatBox.TextChanged += (_, _) => IsDirty = _formatBox.Text != _loadedFormat;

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
            var format = _formatBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(format))
            {
                _formatBox.Focus();
                PluginViewTheme.SetStatus(_savedHint, "格式不能为空。", isError: true);
                return;
            }

            // ClockAction renders with DateTime.Now.ToString(format); a bad pattern
            // would throw there on every press — prove it here instead.
            try
            {
                _ = DateTime.Now.ToString(format);
            }
            catch (FormatException)
            {
                _formatBox.Focus();
                _formatBox.SelectAll();
                PluginViewTheme.SetStatus(_savedHint, "格式无效：请检查引号、冒号与转义（如 HH:mm）。", isError: true);
                return;
            }

            ClockSettingsStore.Save(new ClockSettings { Format = format });
            _loadedFormat = format;
            IsDirty = false;
            PluginViewTheme.SetStatus(_savedHint, "已保存。", isError: false);
            _host.Logger.Info("Clock: settings saved.");
        }
        catch (Exception ex)
        {
            PluginViewTheme.SetStatus(_savedHint, "保存失败：" + ex.Message, isError: true);
            _host.Logger.Error("Clock: failed to save settings", ex);
        }
    }
}
