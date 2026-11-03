using Avalonia.Controls;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;

namespace Decklet.App;

/// <summary>Avalonia 无内置 MessageBox：极简模态对话框，返回被点按钮的索引。在 UI 线程 await。</summary>
internal static class Dialogs
{
    public static Task<int> Show(Window owner, string text, params string[] buttons)
    {
        var dialog = new Window
        {
            Title = "Decklet",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            MinWidth = 360,
            MaxWidth = 520,
        };

        var tcs = new TaskCompletionSource<int>();
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 16 };
        panel.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap,
            FontSize = 13, LineHeight = 20,
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var btn = new Button
            {
                Content = buttons[i],
                MinWidth = 88,
                Padding = new Thickness(14, 7, 14, 7),
                FontSize = 13,
            };
            if (i == 0)
                btn.Classes.Add("accent");
            btn.Click += (_, _) =>
            {
                tcs.TrySetResult(index);
                dialog.Close();
            };
            row.Children.Add(btn);
        }
        panel.Children.Add(row);
        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(-1);

        if (buttons.Length == 1)
        {
            // 单按钮（信息框）：Esc/回车即可关
            dialog.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key is Avalonia.Input.Key.Escape or Avalonia.Input.Key.Enter)
                {
                    tcs.TrySetResult(0);
                    dialog.Close();
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }

        dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
