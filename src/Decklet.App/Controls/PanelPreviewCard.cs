using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Decklet.Contracts;
using Decklet.App.Services;

// The project also references WinForms; pin the WPF types.
using UserControl = System.Windows.Controls.UserControl;
using UniformGrid = System.Windows.Controls.Primitives.UniformGrid;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using Brushes = System.Windows.Media.Brushes;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using FontFamily = System.Windows.Media.FontFamily;
using Cursors = System.Windows.Input.Cursors;
using Application = System.Windows.Application;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Decklet.App.Controls;

/// <summary>
/// "面板预览" card for the plugins settings page: a faithful miniature of the real panel
/// window — same container (themed backdrop, rounded border, drop shadow, title row with
/// the close button), same UniformGrid layout and slot metrics (16px number badge on
/// slots 1-9, 21px icon, trimming label), and the same background-only opacity trick as
/// <see cref="Decklet.App.PanelWindow"/>. Column count, button size and opacity come
/// live from the working <see cref="PanelSettings"/> copy, so the appearance sliders on
/// the general page restyle this preview instantly.
///
/// Reordering happens against the WORKING copy's SlotOrder (not the saved config) —
/// dragging reflows the grid in real time and only reaches disk through the regular
/// footer 保存 button, so 取消 really cancels.
/// </summary>
public sealed class PanelPreviewCard : UserControl
{
    private readonly PanelService _panelService;
    private readonly PanelSettings _workingPanel;
    private readonly Action _notifyEdited;
    private readonly Border _panelFrame;
    private readonly DropShadowEffect _frameShadow;
    private readonly UniformGrid _slots;
    private readonly TextBlock _emptyText;

    public PanelPreviewCard(PanelService panelService, PanelSettings workingPanel, Action notifyEdited)
    {
        _panelService = panelService;
        _workingPanel = workingPanel;
        _notifyEdited = notifyEdited;

        // The real panel lays slots out in a UniformGrid (PanelWindow.xaml SlotsGrid);
        // mirroring it keeps the preview geometry identical, including live reflow.
        _slots = new UniformGrid { Margin = new Thickness(0) };
        _emptyText = new TextBlock
        {
            Text = "当前没有启用的插件动作。",
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = ThemedBrush("PanelSubtleBrush") ?? ThemedBrush("TextTertiaryBrush"),
        };

        // Title row mirrors the real panel: "Decklet" + subtle info + decorative ✕.
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = "Decklet",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemedBrush("PanelForegroundBrush"),
        };
        var subtitle = new TextBlock
        {
            Text = "面板预览",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = ThemedBrush("PanelSubtleBrush"),
        };
        Grid.SetColumn(title, 0);
        Grid.SetColumn(subtitle, 1);
        var closeButton = new Button
        {
            Content = "✕",
            FontSize = 12,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = TryFindStyle("GhostButton"),
            IsHitTestVisible = false, // decorative — the real close button lives on the panel
            ToolTip = "实际面板上的关闭按钮（Esc 也可关闭）",
        };
        Grid.SetColumn(closeButton, 2);
        titleRow.Children.Add(title);
        titleRow.Children.Add(subtitle);
        titleRow.Children.Add(closeButton);

        var content = new StackPanel();
        content.Children.Add(titleRow);
        content.Children.Add(_slots);
        content.Children.Add(_emptyText);

        // Container mirrors PanelWindow's RootBorder: themed backdrop, 1px border,
        // themed corner radius, 14px padding, drop shadow — sized to its content.
        _frameShadow = new DropShadowEffect
        {
            BlurRadius = 28,
            ShadowDepth = 6,
            Direction = 270,
            Opacity = 0.22,
            Color = Colors.Black,
        };
        _panelFrame = new Border
        {
            BorderBrush = ThemedBrush("PanelBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            CornerRadius = ThemedCornerRadius("PanelCornerRadius"),
            Effect = _frameShadow,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = content,
            Margin = new Thickness(0, 10, 4, 4),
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
            Text = "与实际面板同容器、同尺寸、同主题：列数 / 按钮大小 / 不透明度随「通用设置」实时变化；位置决定数字键 1–9 的快捷键映射。按住按钮拖到目标位即时重排（或选中后 Alt+←/→），随下方「保存」生效。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = ThemedBrush("TextTertiaryBrush"),
        });
        root.Children.Add(_panelFrame);

        Content = new Border
        {
            Style = TryFindStyle("FlatCard"),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 18),
            Child = root,
        };

        // Drag lives on the card (not on individual slots): the slots are rebuilt on
        // every live reflow, so per-slot handlers would die mid-drag.
        MouseMove += OnRootMouseMove;
        MouseLeftButtonUp += OnRootMouseUp;
        LostMouseCapture += (_, _) => CleanupDrag();

        Refresh();
    }

    /// <summary>Slot edge length follows the live panel button size (same as the panel).</summary>
    private double SlotSize => Math.Max(48, _workingPanel.ButtonSize);

    /// <summary>
    /// Enabled providers ordered by the WORKING copy's SlotOrder (not the saved config —
    /// that is what the real panel reads after 保存). Unlisted actions fall back to
    /// TypeId order at the tail; ids of gone actions are ignored.
    /// </summary>
    private List<IActionProvider> GetWorkingProviders()
    {
        var order = _workingPanel.SlotOrder ?? new List<string>();
        return _panelService.ActionProviders.Values
            .OrderBy(p =>
            {
                var i = order.IndexOf(p.Descriptor.TypeId);
                return i >= 0 ? i : int.MaxValue;
            })
            .ThenBy(p => p.Descriptor.TypeId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Rebuild the snapshot. Call when plugins change or appearance changes.</summary>
    public void Refresh()
    {
        // Same trick as PanelWindow.ApplyBackgroundOpacity: fade the backdrop brush only,
        // so title/slot text keeps full contrast at low opacity settings.
        if (ThemedBrush("PanelBackgroundBrush") is { } backdrop)
        {
            var faded = backdrop.Clone();
            faded.Opacity = Math.Clamp(_workingPanel.Opacity, 0.4, 1.0);
            _panelFrame.Background = faded;
        }

        if (_panelFrame.Effect is DropShadowEffect shadow)
        {
            shadow.Opacity = 0.22 * Math.Clamp(_workingPanel.Opacity, 0.4, 1.0);
        }

        _slots.Columns = Math.Max(1, _workingPanel.Columns);
        _slots.Children.Clear();

        var providers = GetWorkingProviders();
        for (var i = 0; i < providers.Count; i++)
        {
            _slots.Children.Add(BuildSlot(providers[i], i));
        }

        var hasActions = providers.Count > 0;
        _slots.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        _emptyText.Visibility = hasActions ? Visibility.Collapsed : Visibility.Visible;

        if (_dragStarted)
        {
            ApplyDragVisual();
        }
    }

    // ── Slot visuals (mirrors the SlotButton template in PanelWindow.xaml) ────

    private Border BuildSlot(IActionProvider provider, int index)
    {
        var descriptor = provider.Descriptor;
        var size = SlotSize;
        var foreground = ThemedBrush("PanelForegroundBrush") ?? ThemedBrush("TextPrimaryBrush");

        var icon = new TextBlock
        {
            Text = descriptor.Icon ?? "🧩",
            FontSize = 21,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Foreground = foreground,
            FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol, Segoe UI"),
        };

        var label = new TextBlock
        {
            Text = descriptor.DisplayName,
            FontSize = 12,
            Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 30,
            Margin = new Thickness(0, 5, 0, 0),
            Foreground = foreground,
        };

        // Number badge only for slots 1-9 (keys 1-9 exist only there) — top-right,
        // exactly like the real panel.
        var badgeVisible = index < 9;
        var badge = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = ThemedBrush("AccentSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 5, 0),
            Visibility = badgeVisible ? Visibility.Visible : Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = (index + 1).ToString(),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemedBrush("AccentHoverBrush") ?? ThemedBrush("AccentBrush"),
            },
        };

        var slotContent = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
            Orientation = Orientation.Vertical,
        };
        slotContent.Children.Add(icon);
        slotContent.Children.Add(label);

        var slot = new Border
        {
            Width = size,
            Height = size,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(12),
            Background = ThemedBrush("PanelSlotBrush") ?? ThemedBrush("InputBackgroundBrush"),
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Child = new Grid(),
            Cursor = Cursors.Hand,
            Focusable = true,
            FocusVisualStyle = TryFindStyle("RoundedFocusVisual"),
            Tag = index,
            ToolTip = $"{index + 1}. {descriptor.DisplayName}\n按住拖到目标位即时重排",
        };
        ((Grid)slot.Child).Children.Add(slotContent);
        ((Grid)slot.Child).Children.Add(badge);

        slot.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || (int)slot.Tag >= SlotCount())
            {
                return;
            }

            // A mouse-down on a focusable Border does not focus it; take focus so the
            // Alt+arrow nudge and the focus ring continue from the dragged slot.
            slot.Focus();
            BeginDrag((int)slot.Tag);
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

    private int SlotCount() => GetWorkingProviders().Count;

    private static Style? TryFindStyle(string key) => Application.Current?.TryFindResource(key) as Style;

    private static Brush? ThemedBrush(string key) => Application.Current?.TryFindResource(key) as Brush;

    private static CornerRadius ThemedCornerRadius(string key)
        => Application.Current?.TryFindResource(key) is CornerRadius radius ? radius : new CornerRadius(14);

    // ── Drag with live reflow ─────────────────────────────────────────────────
    //
    // The dragged slot follows the pointer and the grid reflows around it in real time:
    // as soon as the pointer enters another slot, the dragged item moves there and the
    // grid repaints. The card (this UserControl) owns the mouse capture, because
    // Refresh() recreates the slot elements on every reflow.

    private int _dragIndex = -1;
    private bool _dragStarted;
    private bool _movedDuringDrag;
    private Point _dragStart;

    private void BeginDrag(int index)
    {
        _dragIndex = index;
        _dragStarted = false;
        _movedDuringDrag = false;
        _dragStart = Mouse.GetPosition(_slots);
        CaptureMouse();
    }

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        var position = Mouse.GetPosition(_slots);
        if (!_dragStarted)
        {
            var delta = position - _dragStart;
            if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5)
            {
                return;
            }

            _dragStarted = true;
            ApplyDragVisual();
            return;
        }

        var target = HitTestSlotIndex(position);
        if (target >= 0 && target != _dragIndex)
        {
            MoveSlot(_dragIndex, target, notify: false, focus: false);
            _movedDuringDrag = true;
            _dragIndex = target;
            ApplyDragVisual();
        }
    }

    private void OnRootMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        if (_dragStarted)
        {
            if (_movedDuringDrag)
            {
                _notifyEdited();
            }
            EndDrag();
        }
        else
        {
            // Plain click without movement: silently abandon the pending drag.
            CleanupDrag();
        }
    }

    private void ApplyDragVisual()
    {
        for (var i = 0; i < _slots.Children.Count; i++)
        {
            if (_slots.Children[i] is Border slot)
            {
                slot.Opacity = i == _dragIndex ? 0.4 : 1.0;
            }
        }
    }

    private void EndDrag()
    {
        if (_dragIndex < 0)
        {
            return;
        }

        CleanupDrag();
        Refresh(); // clear the half-transparent state cleanly
    }

    private void CleanupDrag()
    {
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
        _dragIndex = -1;
        _dragStarted = false;
        _movedDuringDrag = false;
    }

    private int HitTestSlotIndex(Point position)
    {
        for (var i = 0; i < _slots.Children.Count; i++)
        {
            if (_slots.Children[i] is Border slot && IsOver(slot, position))
            {
                return (int)slot.Tag;
            }
        }

        return -1;
    }

    private bool IsOver(Border slot, Point position)
    {
        // Translate the slot origin into the grid's coordinate space — the same space
        // Mouse.GetPosition(_slots) reports during the drag.
        var topLeft = slot.TranslatePoint(new Point(0, 0), _slots);
        return position.X >= topLeft.X && position.X <= topLeft.X + slot.ActualWidth
            && position.Y >= topLeft.Y && position.Y <= topLeft.Y + slot.ActualHeight;
    }

    /// <summary>Move the slot at <paramref name="from"/> to <paramref name="to"/> (clamped) and update the working copy.</summary>
    private void MoveSlot(int from, int to, bool notify = true, bool focus = true)
    {
        var providers = GetWorkingProviders();
        var count = providers.Count;
        if (from < 0 || from >= count || to < 0 || to >= count || from == to)
        {
            return;
        }

        var typeIds = providers.Select(p => p.Descriptor.TypeId).ToList();
        var moved = typeIds[from];
        typeIds.RemoveAt(from);
        typeIds.Insert(to, moved);

        // Write the full physical order as the authoritative SlotOrder so the saved
        // list stays a complete sequence (unlisted actions would otherwise drift).
        _workingPanel.SlotOrder = typeIds;
        if (notify)
        {
            _notifyEdited();
        }
        Refresh();

        if (focus && to < _slots.Children.Count && _slots.Children[to] is Border slot)
        {
            slot.Focus();
        }
    }
}
