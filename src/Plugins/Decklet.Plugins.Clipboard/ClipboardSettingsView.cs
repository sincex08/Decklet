using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Decklet.Contracts;

namespace Decklet.Plugins.Clipboard;

/// <summary>Management view for the Clipboard plugin: maximum preview length.</summary>
public sealed class ClipboardSettingsView : UserControl
{
    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x5B, 0x8D, 0xEF));
    private readonly IHostServices _host;
    private readonly TextBox _maxLengthBox;
    private readonly TextBlock _savedHint;

    public ClipboardSettingsView(IHostServices host)
    {
        _host = host;
        var settings = ClipboardSettingsStore.Load();

        var root = new StackPanel { Margin = new Thickness(12) };

        root.Children.Add(new TextBlock
        {
            Text = "剪贴板工具设置",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12),
            Foreground = AccentBrush
        });

        root.Children.Add(new TextBlock
        {
            Text = "通知中最多显示的字符数：",
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        });

        _maxLengthBox = new TextBox
        {
            Text = settings.MaxLength.ToString(),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 12,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 12),
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = 30,
            Width = 160,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        root.Children.Add(_maxLengthBox);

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
            if (!int.TryParse(_maxLengthBox.Text.Trim(), out var maxLength) || maxLength <= 0)
            {
                _savedHint.Text = "请输入大于 0 的整数。";
                return;
            }

            ClipboardSettingsStore.Save(new ClipboardSettings { MaxLength = maxLength });
            _savedHint.Text = "已保存。";
            _host.Logger.Info("Clipboard: settings saved.");
        }
        catch (Exception ex)
        {
            _savedHint.Text = "保存失败：" + ex.Message;
            _host.Logger.Error("Clipboard: failed to save settings", ex);
        }
    }
}
