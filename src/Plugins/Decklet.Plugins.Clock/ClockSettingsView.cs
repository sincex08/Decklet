using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Decklet.Contracts;

namespace Decklet.Plugins.Clock;

/// <summary>Management view for the Clock plugin: custom time format.</summary>
public sealed class ClockSettingsView : UserControl
{
    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x5B, 0x8D, 0xEF));
    private readonly IHostServices _host;
    private readonly TextBox _formatBox;
    private readonly TextBlock _savedHint;

    public ClockSettingsView(IHostServices host)
    {
        _host = host;
        var settings = ClockSettingsStore.Load();

        var root = new StackPanel { Margin = new Thickness(12) };

        root.Children.Add(new TextBlock
        {
            Text = "时间助手设置",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12),
            Foreground = AccentBrush
        });

        root.Children.Add(new TextBlock
        {
            Text = "时间格式（.NET 日期时间格式字符串）：",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        });

        _formatBox = new TextBox
        {
            Text = settings.Format,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = 30
        };
        root.Children.Add(_formatBox);

        root.Children.Add(new TextBlock
        {
            Text = "示例：yyyy-MM-dd HH:mm:ss",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var saveButton = new Button
        {
            Content = "保存",
            Width = 90,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Background = AccentBrush,
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        saveButton.Click += OnSave;
        root.Children.Add(saveButton);

        _savedHint = new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Foreground = AccentBrush,
            Margin = new Thickness(0, 10, 0, 0)
        };
        root.Children.Add(_savedHint);

        Content = root;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 12;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var format = _formatBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(format))
            {
                _savedHint.Text = "格式不能为空。";
                return;
            }

            ClockSettingsStore.Save(new ClockSettings { Format = format });
            _savedHint.Text = "已保存。";
            _host.Logger.Info("Clock: settings saved.");
        }
        catch (Exception ex)
        {
            _savedHint.Text = "保存失败：" + ex.Message;
            _host.Logger.Error("Clock: failed to save settings", ex);
        }
    }
}
