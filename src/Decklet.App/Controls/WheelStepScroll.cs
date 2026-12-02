using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Runtime.CompilerServices;

namespace Decklet.App.Controls;

/// <summary>
/// Normalizes mouse-wheel scrolling inside a window to a fixed pixel step per notch
/// (120 delta). Without this, WPF honors the system "lines per wheel notch" setting and
/// high-resolution touchpads fire many small deltas, so the settings pages scrolled far
/// too fast for comfort (user feedback 2026-12-01). One notch = one fixed step, extra
/// delta accumulates, and the steps stay discrete instead of whooshing past.
/// </summary>
public static class WheelStepScroll
{
    private const double DeltaPerNotch = 120;
    private const double PixelsPerNotch = 60;

    private sealed class Accumulator
    {
        public double Value;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, Accumulator> Accumulators = new();

    /// <summary>Attach to a Window or any UIElement that hosts ScrollViewers.</summary>
    public static void Attach(UIElement element)
    {
        element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject node)
        {
            return;
        }

        var viewer = FindScrollViewer(node);
        if (viewer is null || viewer.ScrollableHeight <= 0.5)
        {
            return; // nothing scrollable under the pointer — let the event pass
        }

        var accumulator = Accumulators.GetOrCreateValue(viewer);
        accumulator.Value += e.Delta;
        while (accumulator.Value >= DeltaPerNotch)
        {
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - PixelsPerNotch);
            accumulator.Value -= DeltaPerNotch;
        }
        while (accumulator.Value <= -DeltaPerNotch)
        {
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + PixelsPerNotch);
            accumulator.Value += DeltaPerNotch;
        }

        e.Handled = true;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject node)
    {
        while (node is not null)
        {
            if (node is ScrollViewer viewer)
            {
                return viewer;
            }

            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : System.Windows.LogicalTreeHelper.GetParent(node);
        }

        return null;
    }
}
