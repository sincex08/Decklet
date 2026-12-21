using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace Decklet.App.Controls;

/// <summary>
/// 轻量置顶 Toast：无边框、不抢焦点、不模态，点击任意处即关，超时自动消失。
/// 用于面板动作失败等“用户正盯着屏幕、必须看清”的即时反馈。单例复用，
/// 重复弹出时刷新内容并重置计时，不叠加窗口。必须在使用方确保 UI 线程调用。
/// </summary>
public sealed class ToastWindow : Window
{
    private static ToastWindow? _current;

    private readonly TextBlock _titleText;
    private readonly TextBlock _messageText;
    private readonly Border _card;
    private readonly DispatcherTimer _autoClose;

    private static readonly Brush ErrorBorder = Make(0xD9, 0x53, 0x4F);
    private static readonly Brush InfoBorder = Make(0x4F, 0x8C, 0xD9);
    private static readonly Brush CardBack = Make(0x25, 0x25, 0x28);
    private static readonly Brush BodyText = Make(0xE8, 0xE8, 0xE8);

    private static SolidColorBrush Make(byte r, byte g, byte b)
        => new(Color.FromRgb(r, g, b));

    public static void Show(string title, string message, bool error = true)
    {
        if (_current is null || !_current.IsLoaded)
        {
            _current?.Close();
            _current = new ToastWindow();
        }

        _current.Display(title, message, error);
    }

    private ToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height; // 宽度固定，方便计算底部居中位置
        Width = 480;
        MouseDown += (_, _) => Close();

        _titleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 6),
        };
        _messageText = new TextBlock
        {
            FontSize = 13,
            Foreground = BodyText,
            TextWrapping = TextWrapping.Wrap,
        };
        var stack = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        stack.Children.Add(_titleText);
        stack.Children.Add(_messageText);

        _card = new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(10),
            Background = CardBack,
            BorderBrush = ErrorBorder,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.45 },
        };
        Content = _card;

        _autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _autoClose.Tick += (_, _) => Close();
    }

    private void Display(string title, string message, bool error)
    {
        _titleText.Text = title;
        _messageText.Text = string.IsNullOrWhiteSpace(message) ? "（无详情）" : message;
        _card.BorderBrush = error ? ErrorBorder : InfoBorder;

        _autoClose.Stop();
        _autoClose.Start();

        Show();
        // SizeToContent 需要一次布局后才知道实际高度，取工作区底部居中放置。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(PositionAtBottomCenter));
    }

    private void PositionAtBottomCenter()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        Top = Math.Max(workArea.Top, workArea.Bottom - ActualHeight - 24);
    }
}
