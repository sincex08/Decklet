using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Decklet.Contracts.Wpf;

/// <summary>
/// Small factory for themed WPF controls used inside plugin management views.
/// Every element references the host application's theme resources
/// (<c>DynamicResource</c>), so plugin views automatically follow the host's
/// light/dark theme and typography instead of hard-coding colors or fonts.
/// </summary>
/// <remarks>
/// Resource keys resolved here are defined by the host (Decklet.App):
/// <list type="bullet">
/// <item><c>AppFontFamily</c>, <c>FontSizeCaption</c> (12), <c>FontSizeBody</c> (13)</item>
/// <item>Brushes: <c>TextPrimaryBrush</c>, <c>TextSecondaryBrush</c>, <c>TextTertiaryBrush</c>,
/// <c>AccentBrush</c>, <c>AccentSoftBrush</c>, <c>SuccessBrush</c>, <c>DangerBrush</c>,
/// <c>InputBackgroundBrush</c>, <c>InputStrokeBrush</c>, <c>CardBackgroundBrush</c>, <c>CardStrokeBrush</c></item>
/// </list>
/// Resolution works only while the view is attached to the host's visual tree — which is
/// always the case, because the host places the view inside its settings window.
/// </remarks>
public static class PluginViewTheme
{
    // ── Layout ────────────────────────────────────────────────────────────────

    /// <summary>Root container for a plugin management view.</summary>
    public static StackPanel Root()
        => new() { Margin = new Thickness(4) };

    /// <summary>Section spacing stack (vertical), used to group related rows.</summary>
    public static StackPanel Section(Thickness? margin = null)
        => new() { Margin = margin ?? new Thickness(0, 0, 0, 14) };

    // ── Text ──────────────────────────────────────────────────────────────────

    /// <summary>Field label (primary text, body size).</summary>
    public static TextBlock Label(string text, Thickness? margin = null)
    {
        var tb = new TextBlock { Text = text, Margin = margin ?? new Thickness(0, 0, 0, 4) };
        tb.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        tb.SetResourceReference(TextElement.FontSizeProperty, "FontSizeBody");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        return tb;
    }

    /// <summary>Secondary hint line under a label.</summary>
    public static TextBlock Hint(string text, Thickness? margin = null)
    {
        var tb = new TextBlock { Text = text, Margin = margin ?? new Thickness(0, 0, 0, 4) };
        tb.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        tb.SetResourceReference(TextElement.FontSizeProperty, "FontSizeCaption");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        return tb;
    }

    /// <summary>Transient result line after Save (success or failure message).</summary>
    public static TextBlock StatusHint()
    {
        var tb = new TextBlock { Text = string.Empty, Margin = new Thickness(0, 10, 0, 0) };
        tb.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        tb.SetResourceReference(TextElement.FontSizeProperty, "FontSizeCaption");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
        return tb;
    }

    /// <summary>Sets a status hint's text and semantic color.</summary>
    public static void SetStatus(TextBlock hint, string message, bool isError)
    {
        hint.Text = message;
        hint.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "DangerBrush" : "SuccessBrush");
    }

    // ── Inputs ────────────────────────────────────────────────────────────────

    /// <summary>Single-line text input skinned with the host's input colors.</summary>
    public static TextBox Input(string text, double width, Thickness? margin = null)
    {
        var box = new TextBox
        {
            Text = text,
            Width = width,
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = margin ?? new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
        };
        box.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        box.SetResourceReference(TextElement.FontSizeProperty, "FontSizeCaption");
        box.SetResourceReference(TextBox.BackgroundProperty, "InputBackgroundBrush");
        box.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        box.SetResourceReference(TextBox.BorderBrushProperty, "InputStrokeBrush");
        return box;
    }

    /// <summary>Check row with themed label text.</summary>
    public static CheckBox Check(string text, bool isChecked, Thickness? margin = null)
    {
        var check = new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            Margin = margin ?? new Thickness(0, 0, 0, 16),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        check.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        check.SetResourceReference(TextElement.FontSizeProperty, "FontSizeCaption");
        check.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        return check;
    }

    // ── Buttons ───────────────────────────────────────────────────────────────

    /// <summary>Primary action button (accent background, host-standard shape).</summary>
    public static Button PrimaryButton(string text, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text,
            Width = 96,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = margin ?? new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        button.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
        button.SetResourceReference(TextElement.FontSizeProperty, "FontSizeCaption");
        button.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
        button.SetResourceReference(Button.ForegroundProperty, "AccentForegroundBrush");
        return button;
    }
}
