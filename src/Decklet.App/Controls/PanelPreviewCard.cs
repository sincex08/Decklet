using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Decklet.Contracts;
using Decklet.App.Services;

// The project also references WinForms; pin the WPF types.
using UserControl = System.Windows.Controls.UserControl;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using FontFamily = System.Windows.Media.FontFamily;
using Cursors = System.Windows.Input.Cursors;
using Application = System.Windows.Application;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Decklet.App.Controls;

/// <summary>
/// "面板预览" card for the plugins settings page: renders a live snapshot of the panel
/// buttons in their current order (position = number-key shortcut for slots 1-9) and
/// lets the user reorder them — by dragging a button onto another, or with Alt+Left /
/// Alt+Right on a focused slot. The order lives in <see cref="PanelSettings.SlotOrder"/>
/// (the settings window's working copy) and reaches disk through the regular footer
/// 保存 button, so 取消 really cancels.
/// </summary>
public sealed class PanelPreviewCard : UserControl
{
    private const double SlotSize = 64;

    private readonly PanelService _panelService;
    private readonly PanelSettings _workingPanel;
    private readonly Action _notifyEdited;
    private readonly WrapPanel _slots;

    public PanelPreviewCard(PanelService panelService, PanelSettings workingPanel, Action notifyEdited)
    {
        _panelService = panelService;
        _workingPanel = workingPanel;
        _notifyEdited = notifyEdited;

        _slots = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemHeight = SlotSize + 8,
            ItemWidth = SlotSize + 8,
            Margin = new Thickness(0, 10, 0, 2),
        };

        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text = "面板预览",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemedBrush("TextPrimaryBrush"),
        });
        root.Children.Add(new TextBlock
        {
            Text = "面板按钮的当前顺序。位置决定数字键 1–9 的快捷键映射——拖动按钮调整顺序（或选中后 Alt+←/→），随下方「保存」生效。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = ThemedBrush("TextTertiaryBrush"),
        });
        root.Children.Add(_slots);

        Content = new Border
        {
            Style = TryFindStyle("FlatCard"),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 18),
            Child = root,
        };

        Refresh();
    }

    /// <summary>Rebuild the snapshot. Call when plugins change or panel size changes.</summary>
    public void Refresh()
    {
        _slots.Children.Clear();
        var providers = _panelService.GetOrderedProviders();
        for (var i = 0; i < providers.Count; i++)
        {
            _slots.Children.Add(BuildSlot(providers[i], i, providers.Count));
        }

        if (providers.Count == 0)
        {
            _slots.Children.Add(new TextBlock
            {
                Text = "当前没有启用的插件动作。",
                FontSize = 12,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = ThemedBrush("TextTertiaryBrush"),
            });
        }
    }

    // ── Slot visuals ──────────────────────────────────────────────────────────

    private Border BuildSlot(IActionProvider provider, int index, int count)
    {
        var descriptor = provider.Descriptor;

        var icon = new TextBlock
        {
            Text = descriptor.Icon ?? "🧩",
            FontSize = 21,
            HorizontalAlignment = HorizontalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol, Segoe UI"),
        };

        var label = new TextBlock
        {
            Text = descriptor.DisplayName,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxHeight = 28,
            LineHeight = 13,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = ThemedBrush("TextPrimaryBrush"),
        };

        var badge = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = ThemedBrush("AccentSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = (index + 1).ToString(),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemedBrush("AccentHoverBrush") ?? ThemedBrush("AccentBrush"),
            },
        };

        var grid = new Grid { Margin = new Thickness(6, 4, 6, 2) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(icon, 0);
        Grid.SetRow(label, 1);
        grid.Children.Add(icon);
        grid.Children.Add(label);

        var slot = new Border
        {
            Width = SlotSize,
            Height = SlotSize,
            CornerRadius = new CornerRadius(8),
            Background = ThemedBrush("PanelSlotBrush") ?? ThemedBrush("InputBackgroundBrush"),
            BorderBrush = ThemedBrush("PanelBorderBrush") ?? ThemedBrush("CardStrokeBrush"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 2, 4, 2),
            Child = new Grid(),
            Cursor = Cursors.Hand,
            Focusable = true,
            FocusVisualStyle = TryFindStyle("RoundedFocusVisual"),
            Tag = index,
            ToolTip = $"{index + 1}. {descriptor.DisplayName}\n拖动到其他按钮上可调整顺序",
        };
        ((Grid)slot.Child).Children.Add(grid);
        ((Grid)slot.Child).Children.Add(badge);

        slot.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            BeginDrag(slot, index);
            e.Handled = true;
        };
        slot.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Alt)
            {
                return;
            }

            if (e.Key == Key.Left)
            {
                MoveSlot(index, index - 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Right)
            {
                MoveSlot(index, index + 1);
                e.Handled = true;
            }
        };

        return slot;
    }

    private static Style? TryFindStyle(string key) => Application.Current?.TryFindResource(key) as Style;

    private static Brush? ThemedBrush(string key) => Application.Current?.TryFindResource(key) as Brush;

    // ── Drag / reorder ────────────────────────────────────────────────────────

    private Border? _dragSource;
    private Border? _dragTarget;
    private Point _dragStart;
    private bool _dragging;

    private void BeginDrag(Border slot, int index)
    {
        _dragSource = slot;
        _dragTarget = null;
        _dragStart = Mouse.GetPosition(_slots);
        _dragging = false;
        slot.MouseMove += OnDragMove;
        slot.MouseUp += OnDragEnd;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_dragSource is null || e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }

        var position = Mouse.GetPosition(_slots);
        if (!_dragging)
        {
            var delta = position - _dragStart;
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6)
            {
                return;
            }

            _dragging = true;
            _dragSource.Opacity = 0.45;
            _dragSource.CaptureMouse();
        }

        var target = HitTestSlot(position);
        if (!ReferenceEquals(target, _dragTarget))
        {
            SetTargetHighlight(_dragTarget, active: false);
            SetTargetHighlight(target, active: true);
            _dragTarget = target;
        }
    }

    private void OnDragEnd(object sender, MouseEventArgs e) => FinishDrag();

    private void FinishDrag()
    {
        if (_dragSource is null)
        {
            return;
        }

        var source = _dragSource;
        var target = _dragTarget;

        source.MouseMove -= OnDragMove;
        source.MouseUp -= OnDragEnd;
        source.Opacity = 1d;
        if (source.IsMouseCaptured)
        {
            source.ReleaseMouseCapture();
        }

        SetTargetHighlight(target, active: false);

        if (_dragging && target is not null && !ReferenceEquals(source, target))
        {
            var from = (int)source.Tag;
            var to = (int)target.Tag;
            MoveSlot(from, to);
        }
        else if (_dragging)
        {
            // No valid target: repaint to clear the half-transparent state cleanly.
            Refresh();
        }

        _dragSource = null;
        _dragTarget = null;
        _dragging = false;
    }

    private Border? HitTestSlot(Point position)
    {
        foreach (var child in _slots.Children)
        {
            if (child is Border slot && IsOver(slot, position))
            {
                return slot;
            }
        }

        return null;
    }

    private bool IsOver(Border slot, Point position)
    {
        // Translate the slot origin into the wrap panel's coordinate space — the same
        // space Mouse.GetPosition(_slots) reports during the drag.
        var topLeft = slot.TranslatePoint(new Point(0, 0), _slots);
        return position.X >= topLeft.X && position.X <= topLeft.X + slot.ActualWidth
            && position.Y >= topLeft.Y && position.Y <= topLeft.Y + slot.ActualHeight;
    }

    private static void SetTargetHighlight(Border? slot, bool active)
    {
        if (slot is null)
        {
            return;
        }

        slot.BorderBrush = active
            ? ThemedBrush("AccentBrush")!
            : ThemedBrush("PanelBorderBrush") ?? ThemedBrush("CardStrokeBrush")!;
        slot.BorderThickness = new Thickness(active ? 2 : 1);
    }

    /// <summary>Move the slot at <paramref name="from"/> to <paramref name="to"/> (clamped) and persist to the working copy.</summary>
    private void MoveSlot(int from, int to)
    {
        var providers = _panelService.GetOrderedProviders();
        var count = providers.Count;
        if (from < 0 || from >= count || to < 0 || to >= count || from == to)
        {
            return;
        }

        var typeIds = providers.Select(p => p.Descriptor.TypeId).ToList();
        var moved = typeIds[from];
        typeIds.RemoveAt(from);
        typeIds.Insert(to, moved);

        // Keep unspecified actions (if any) at the tail: rebuild the full physical order
        // as the authoritative SlotOrder so the saved list stays a complete sequence.
        _workingPanel.SlotOrder = typeIds;
        _notifyEdited();
        Refresh();

        // Move keyboard focus to the moved slot so Alt+arrows keep working in place.
        if (to < _slots.Children.Count && _slots.Children[to] is Border slot)
        {
            slot.Focus();
        }
    }
}
