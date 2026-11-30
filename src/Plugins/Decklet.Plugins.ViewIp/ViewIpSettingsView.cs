using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Decklet.Contracts;

namespace Decklet.Plugins.ViewIp;

/// <summary>Management view for the ViewIp plugin: terminal command and window behaviour.</summary>
public sealed class ViewIpSettingsView : UserControl
{
    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x5B, 0x8D, 0xEF));
    private readonly IHostServices _host;
    private readonly TextBox _commandBox;
    private readonly CheckBox _keepOpenBox;
    private readonly TextBlock _savedHint;

    public ViewIpSettingsView(IHostServices host)
    {
        _host = host;

        var settings = ViewIpSettingsStore.Load();

        var root = new StackPanel { Margin = new Thickness(12) };

        root.Children.Add(new TextBlock
        {
            Text = "查看本机 IP 设置",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12),
            Foreground = AccentBrush
        });

        root.Children.Add(new TextBlock
        {
            Text = "终端命令：",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        });

        _commandBox = new TextBox
        {
            Text = settings.Command,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 12),
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = 30
        };
        root.Children.Add(_commandBox);

        _keepOpenBox = new CheckBox
        {
            Content = "保留终端窗口",
            IsChecked = settings.KeepOpen,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 16)
        };
        root.Children.Add(_keepOpenBox);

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
            var command = _commandBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(command))
            {
                _savedHint.Text = "命令不能为空。";
                return;
            }

            ViewIpSettingsStore.Save(new ViewIpSettings
            {
                Command = command,
                KeepOpen = _keepOpenBox.IsChecked ?? false
            });
            _savedHint.Text = "已保存。";
            _host.Logger.Info("ViewIp: settings saved.");
        }
        catch (Exception ex)
        {
            _savedHint.Text = "保存失败：" + ex.Message;
            _host.Logger.Error("ViewIp: failed to save settings", ex);
        }
    }
}
