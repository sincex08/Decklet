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
public sealed class ClockSettingsView : UserControl
{
    private readonly IHostServices _host;
    private readonly TextBox _formatBox;
    private readonly TextBlock _savedHint;

    public ClockSettingsView(IHostServices host)
    {
        _host = host;
        var settings = ClockSettingsStore.Load();

        var root = PluginViewTheme.Root();
        var section = PluginViewTheme.Section();

        section.Children.Add(PluginViewTheme.Label("时间格式（.NET 日期时间格式字符串）"));
        section.Children.Add(_formatBox = PluginViewTheme.Input(settings.Format, 260));
        section.Children.Add(PluginViewTheme.Hint("示例：yyyy-MM-dd HH:mm:ss"));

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
                PluginViewTheme.SetStatus(_savedHint, "格式不能为空。", isError: true);
                return;
            }

            ClockSettingsStore.Save(new ClockSettings { Format = format });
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
