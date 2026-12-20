using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

// The project also references WinForms; pin the WPF types.
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FrameworkElement = System.Windows.FrameworkElement;
using TextBox = System.Windows.Controls.TextBox;
using Application = System.Windows.Application;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using FontFamily = System.Windows.Media.FontFamily;

namespace Decklet.App.Controls;

/// <summary>
/// Themed replacement for the classic gray MessageBox: a small card dialog using the
/// app's resource brushes (follows light/dark automatically), an accent confirm button,
/// a Ghost cancel button and correct Enter/Esc semantics. Corners are rounded through
/// DWM, matching the settings windows.
/// </summary>
public static class ThemedMessageBox
{
    /// <summary>Two-button confirmation. True when the user pressed the confirm button.</summary>
    public static bool Confirm(
        Window? owner,
        string title,
        string message,
        string confirmText = "确定",
        string cancelText = "取消",
        bool danger = false)
    {
        var confirm = MakeButton(confirmText, primary: true);
        var cancel = MakeButton(cancelText, primary: false);
        cancel.IsCancel = true;
        // A destructive dialog (卸载 / 忘记设备 / 不保存) must not fire on a reflexive
        // Enter: the safe button takes the default, Esc still cancels.
        if (danger)
        {
            cancel.IsDefault = true;
        }
        else
        {
            confirm.IsDefault = true;
        }

        var window = BuildWindow(owner, title, message, icon: danger ? "⚠" : "ℹ",
            iconIsDanger: danger, buttons: new[] { cancel, confirm });
        confirm.Click += (_, _) => window.DialogResult = true;
        window.ShowDialog();
        return window.DialogResult == true;
    }

    /// <summary>Single-button acknowledgement. Esc or Enter both dismiss it.</summary>
    public static void Inform(Window? owner, string title, string message, bool error = false)
    {
        var ok = MakeButton("知道了", primary: !error);
        ok.IsDefault = true;
        ok.IsCancel = true;

        var window = BuildWindow(owner, title, message, icon: error ? "✕" : "ℹ",
            iconIsDanger: error, buttons: new[] { ok });
        ok.Click += (_, _) => window.Close();
        window.ShowDialog();
    }

    // ── Construction helpers ──────────────────────────────────────────────────

    private static Window BuildWindow(
        Window? owner, string title, string message,
        string icon, bool iconIsDanger, FrameworkElement[] buttons)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is not null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            Background = ThemedBrush("PageBackgroundBrush") ?? Brushes.White,
            FontFamily = ThemedFont(),
            FontSize = 13,
            UseLayoutRounding = true,
            Content = BuildContent(title, message, icon, iconIsDanger, buttons),
        };

        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                const int DwmWindowCornerPreference = 33;
                const int DwmWindowCornerRound = 2;
                var preference = DwmWindowCornerRound;
                DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref preference, sizeof(int));
            }
            catch
            {
                // Best effort — square corners on old Windows are fine.
            }
        };

        if (owner is not null)
        {
            window.Owner = owner;
        }

        return window;
    }

    private static UIElement BuildContent(
        string title, string message, string icon, bool iconIsDanger, FrameworkElement[] buttons)
    {
        var stack = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };

        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Background = ThemedBrush(iconIsDanger ? "DangerSoftBrush" : "AccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = icon,
                FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemedBrush(iconIsDanger ? "DangerBrush" : "AccentHoverBrush"),
            },
        });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemedBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        });
        stack.Children.Add(header);

        stack.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemedBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 12, 0, 0),
        });

        var row = new Grid { Margin = new Thickness(0, 20, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < buttons.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(buttons[i], i + 1);
            if (i > 0)
            {
                buttons[i].Margin = new Thickness(8, 0, 0, 0);
            }
            row.Children.Add(buttons[i]);
        }
        stack.Children.Add(row);

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = ThemedBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Child = stack,
        };
    }

    private static Button MakeButton(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            Style = Application.Current?.TryFindResource(primary ? "PrimaryButton" : "GhostButton") as Style,
            MinWidth = 84,
            Height = 32,
        };
        return button;
    }

    private static Brush? ThemedBrush(string key) => Application.Current?.TryFindResource(key) as Brush;

    private static FontFamily ThemedFont()
        => Application.Current?.TryFindResource("AppFontFamily") as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>
/// Themed single-line input dialog replacing the old WinForms <c>Form</c>-based one —
/// same card look as <see cref="ThemedMessageBox"/>, Enter confirms, Esc cancels.
/// </summary>
public static class ThemedInputDialog
{
    public static string? Show(Window? owner, string title, string? defaultValue)
    {
        var input = new TextBox
        {
            Height = 32,
            Padding = new Thickness(10, 6, 10, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ThemedBrush("InputBackgroundBrush"),
            BorderBrush = ThemedBrush("InputStrokeBrush"),
            Foreground = ThemedBrush("TextPrimaryBrush"),
            CaretBrush = ThemedBrush("TextPrimaryBrush"),
            FontSize = 13,
            Text = defaultValue ?? string.Empty,
        };

        var confirm = MakeButton("确定", primary: true);
        confirm.IsDefault = true;

        var cancel = MakeButton("取消", primary: false);
        cancel.IsCancel = true;

        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is not null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            Background = ThemedBrush("PageBackgroundBrush") ?? Brushes.White,
            FontFamily = ThemedFont(),
            FontSize = 13,
            UseLayoutRounding = true,
        };

        var stack = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemedBrush("TextPrimaryBrush"),
        });
        stack.Children.Add(input);
        input.Margin = new Thickness(0, 14, 0, 0);

        var row = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(cancel, 1);
        cancel.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(confirm, 2);
        row.Children.Add(cancel);
        row.Children.Add(confirm);
        stack.Children.Add(row);

        window.Content = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = ThemedBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Child = stack,
        };

        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                const int DwmWindowCornerPreference = 33;
                const int DwmWindowCornerRound = 2;
                var preference = DwmWindowCornerRound;
                DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref preference, sizeof(int));
            }
            catch
            {
                // Best effort.
            }
        };

        if (owner is not null)
        {
            window.Owner = owner;
        }

        confirm.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        window.ShowDialog();
        return window.DialogResult == true ? input.Text : null;
    }

    private static Button MakeButton(string text, bool primary) => new()
    {
        Content = text,
        Style = Application.Current?.TryFindResource(primary ? "PrimaryButton" : "GhostButton") as Style,
        MinWidth = 84,
        Height = 32,
    };

    private static Brush? ThemedBrush(string key) => Application.Current?.TryFindResource(key) as Brush;

    private static FontFamily ThemedFont()
        => Application.Current?.TryFindResource("AppFontFamily") as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
