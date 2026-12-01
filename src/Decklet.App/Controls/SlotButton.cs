using System.Windows;
using System.Windows.Controls;

namespace Decklet.App.Controls;

/// <summary>
/// A single action slot on the popup panel. Shows an icon, a name, and a number
/// badge (1–9) for keyboard-driven selection. Purely presentational — the panel
/// window wires up click / keyboard events.
/// </summary>
public class SlotButton : System.Windows.Controls.Button
{
    static SlotButton()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(SlotButton),
            new FrameworkPropertyMetadata(typeof(SlotButton)));
    }

    /// <summary>The emoji / glyph shown on the slot.</summary>
    public string Icon
    {
        get => (string)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(
            nameof(Icon), typeof(string), typeof(SlotButton),
            new PropertyMetadata(string.Empty));

    /// <summary>The action display name.</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(
            nameof(Label), typeof(string), typeof(SlotButton),
            new PropertyMetadata(string.Empty));

    /// <summary>1-based keyboard shortcut index. 0 means "no badge".</summary>
    public int Index
    {
        get => (int)GetValue(IndexProperty);
        set => SetValue(IndexProperty, value);
    }

    public static readonly DependencyProperty IndexProperty =
        DependencyProperty.Register(
            nameof(Index), typeof(int), typeof(SlotButton),
            new PropertyMetadata(0));

    /// <summary>Edge length of the square slot, in DIPs.</summary>
    public double SlotSize
    {
        get => (double)GetValue(SlotSizeProperty);
        set => SetValue(SlotSizeProperty, value);
    }

    public static readonly DependencyProperty SlotSizeProperty =
        DependencyProperty.Register(
            nameof(SlotSize), typeof(double), typeof(SlotButton),
            new PropertyMetadata(80.0, OnSlotSizeChanged));

    /// <summary>Template parts.</summary>
    private System.Windows.Controls.TextBlock? _label;

    /// <summary>
    /// Labels long enough to wrap get two lines; short ones stay single-line so the
    /// panel keeps an even rhythm. ≥64 DIP slots have room for a second line, smaller
    /// ones (dense grids) keep one truncated line.
    /// </summary>
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _label = GetTemplateChild("PART_Label") as System.Windows.Controls.TextBlock;
        ApplyLabelWrapping();
    }

    private static void OnSlotSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SlotButton slot)
        {
            slot.ApplyLabelWrapping();
        }
    }

    private void ApplyLabelWrapping()
    {
        if (_label is not null)
        {
            _label.TextWrapping = SlotSize >= 64
                ? TextWrapping.Wrap
                : TextWrapping.NoWrap;
        }
    }
}
