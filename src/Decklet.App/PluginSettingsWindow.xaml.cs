using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;
using Decklet.Core;

// The project also references WinForms (clipboard helpers); pin the WPF types here.
using MessageBox = System.Windows.MessageBox;

namespace Decklet.App;

/// <summary>
/// A standalone management window for a single plugin. The window is only a shell: the
/// plugin supplies the entire visual tree through <see cref="IPluginSettingsViewProvider"/>.
/// Plugins that do not implement the interface get a friendly placeholder.
/// </summary>
public sealed partial class PluginSettingsWindow : Window
{
    private readonly IDeckletPlugin _plugin;

    /// <summary>The plugin-provided settings view (or fallback content) the host may inspect after close.</summary>
    public object? SettingsContent => ViewHost.Content;

    public PluginSettingsWindow(string pluginName, IDeckletPlugin plugin, IHostServices hostServices)
    {
        _plugin = plugin;
        Title = $"{pluginName} · 设置";

        // Fixed-step wheel scrolling, consistent with the main settings window.
        Controls.WheelStepScroll.Attach(this);

        InitializeComponent();
        TitleText.Text = $"{pluginName} · 设置";

        try
        {
            if (plugin is IPluginSettingsViewProvider viewProvider)
            {
                var view = viewProvider.CreateSettingsView(hostServices);
                if (view is not null)
                {
                    ViewHost.Content = view;
                    return;
                }
            }

            ViewHost.Content = new TextBlock
            {
                Text = "该插件没有可配置项。",
                FontSize = 14,
                // Resource brushes (set right after) so both placeholders follow the
                // live theme — Brushes.Gray was a fixed mid-grey, OrangeRed off-palette.
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            };
            ((TextBlock)ViewHost.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        catch (Exception ex)
        {
            Log.Error($"Plugin '{pluginName}' failed to create its settings view.", ex);
            ViewHost.Content = new TextBlock
            {
                Text = $"插件设置界面加载失败：{ex.Message}",
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            };
            ((TextBlock)ViewHost.Content).SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        }
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Intercept every close path (✕ button, Alt+F4, owner close): if the plugin view
    /// reports unsaved edits, confirm before discarding them. Saving stays an explicit
    /// plugin action — the shell never guesses the plugin's persistence semantics.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        if (ViewHost.Content is IPluginSettingsDirtyState { IsDirty: true })
        {
            // The closing window cannot own the dialog (WPF rejects an Owner that is
            // closing), so hand it our own still-open owner — the settings window —
            // instead of letting it drop to the middle of the screen.
            var keepEditing = !Controls.ThemedMessageBox.Confirm(
                Owner,
                "未保存的修改",
                "有未保存的修改，确定不保存直接关闭吗？",
                confirmText: "不保存",
                cancelText: "继续编辑",
                danger: true);
            if (keepEditing)
            {
                e.Cancel = true;
            }
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            const int DwmWindowCornerPreference = 33;
            const int DwmWindowCornerRound = 2;
            var preference = DwmWindowCornerRound;
            DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // Rounded corners are cosmetic.
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
