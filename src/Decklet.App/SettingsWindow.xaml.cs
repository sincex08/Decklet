using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Decklet.App.Services;
using Decklet.App.Theming;
using Decklet.App.ViewModels;
using Decklet.Contracts;
using Decklet.Core;
using Decklet.Platform;
using Microsoft.Win32;

using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using RadioButton = System.Windows.Controls.RadioButton;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace Decklet.App;

/// <summary>
/// The v2 settings dialog has exactly two pages: 通用设置 and 插件管理.
/// There are no scene/action pages — plugins contribute panel buttons directly.
/// </summary>
public sealed partial class SettingsWindow : Window, INotifyPropertyChanged
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Decklet";

    private readonly PanelService _panelService;
    private readonly ConfigStore _configStore;
    private Settings _settings;
    private Controls.PanelPreviewCard? _previewCard;
    private bool _suppressEvents;
    private bool? _pendingAutostart;

    public SettingsWindow(PanelService panelService)
    {
        _panelService = panelService;
        _configStore = panelService.ConfigStore;

        var src = panelService.CurrentConfig;
        _settings = new Settings
        {
            Hotkey = src.Hotkey,
            Theme = src.Theme,
            Panel = new PanelSettings
            {
                Columns = src.Panel.Columns,
                ButtonSize = src.Panel.ButtonSize,
                Opacity = src.Panel.Opacity,
                // Without copying this the toggle always initialized from the CLR default
                // (true), so a saved "off" rendered as "on" while positioning honoured the
                // real on-disk value — the exact inversion reported on 2026-12-01.
                FollowMouse = src.Panel.FollowMouse,
                SlotOrder = new List<string>(src.Panel.SlotOrder ?? new List<string>()),
            },
        };

        DataContext = this;
        InitializeComponent();
        InitializeUi();
    }

    /// <summary>
    /// Round the window corners through DWM instead of <c>AllowsTransparency</c>: a layered
    /// window would be invisible to UI Automation and to screen readers.
    /// </summary>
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
        catch (Exception ex)
        {
            Log.Warn($"SettingsWindow: could not apply rounded corners ({ex.Message}).");
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // ── Collections bound in XAML ─────────────────────────────────────────────

    public ObservableCollection<PluginItemVm> PluginItems { get; } = new();
    public ObservableCollection<PluginErrorItemVm> PluginErrors { get; } = new();

    public bool HasPluginErrors => PluginErrors.Count > 0;
    public bool HasNoPlugins => PluginItems.Count == 0;

    private string _statusText = string.Empty;
    private System.Windows.Threading.DispatcherTimer? _statusResetTimer;

    /// <summary>
    /// Transient status line: shows an operation result for a few seconds, then fades
    /// back to empty. A permanently resident "就绪" looked like an unacknowledged
    /// validation error (P2 fix) and pushed the footer into "something is wrong" mode.
    /// </summary>
    public string StatusText
    {
        get => _statusText;
        set
        {
            _statusText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusVisibility));

            _statusResetTimer ??= CreateStatusResetTimer();
            if (!string.IsNullOrEmpty(value))
            {
                _statusResetTimer.Stop();
                _statusResetTimer.Start();
            }
            else
            {
                _statusResetTimer.Stop();
            }
        }
    }

    /// <summary>Collapsed while the status line is empty.</summary>
    public System.Windows.Visibility StatusVisibility
        => string.IsNullOrEmpty(_statusText)
            ? System.Windows.Visibility.Collapsed
            : System.Windows.Visibility.Visible;

    private System.Windows.Threading.DispatcherTimer CreateStatusResetTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _statusText = string.Empty;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusVisibility));
        };
        return timer;
    }

    private string _hotkeyText = string.Empty;
    public string HotkeyText
    {
        get => _hotkeyText;
        set { _hotkeyText = value; OnPropertyChanged(); }
    }

    // Hotkey recorder affordance: while focused, show an inline hint instead of
    // the bare combo. The real combo is kept in HotkeyText (the saved value).
    private void OnHotkeyGotFocus(object sender, RoutedEventArgs e)
    {
        HotkeyTextBox.Text = "按下组合键，Esc 取消";
    }

    private void OnHotkeyLostFocus(object sender, RoutedEventArgs e)
    {
        HotkeyTextBox.Text = string.IsNullOrEmpty(HotkeyText) ? "—" : HotkeyText;
    }

    public double PanelColumns
    {
        get => Math.Round(ColumnsSlider.Value);
        set
        {
            ColumnsSlider.Value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PanelColumnsText));
        }
    }

    public string PanelColumnsText => $"{(int)Math.Round(PanelColumns)} 列";

    public double PanelButtonSize
    {
        get => Math.Round(ButtonSizeSlider.Value);
        set
        {
            ButtonSizeSlider.Value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PanelButtonSizeText));
        }
    }

    public string PanelButtonSizeText => $"{(int)Math.Round(PanelButtonSize)} px";

    public double PanelOpacity
    {
        get => Math.Round(OpacitySlider.Value, 2);
        set
        {
            OpacitySlider.Value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PanelOpacityText));
        }
    }

    public string PanelOpacityText => PanelOpacity.ToString("P0");

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ── Load / init ───────────────────────────────────────────────────────────

    private void InitializeUi()
    {
        _suppressEvents = true;

        HotkeyTextBox.Text = _settings.Hotkey;
        HotkeyText = _settings.Hotkey;
        ColumnsSlider.Value = _settings.Panel.Columns;
        ButtonSizeSlider.Value = _settings.Panel.ButtonSize;
        OpacitySlider.Value = _settings.Panel.Opacity;
        FollowMouseToggle.IsChecked = _settings.Panel.FollowMouse;
        ThemeComboBox.SelectedIndex = _settings.Theme switch
        {
            AppTheme.Light => 1,
            AppTheme.Dark => 2,
            _ => 0,
        };
        _pendingAutostart = IsAutostartRegistered();
        AutostartToggle.IsChecked = _pendingAutostart;

        ColumnsSlider.ValueChanged += OnSliderValueChanged;
        ButtonSizeSlider.ValueChanged += OnSliderValueChanged;
        OpacitySlider.ValueChanged += OnSliderValueChanged;

        // The *Text labels read the sliders, and they were evaluated when the DataContext
        // was set — before InitializeUi put the real values on the sliders. At that point
        // the sliders still held their XAML minimums, so the labels showed "2 列 / 48 px /
        // 40%" even though the saved settings were e.g. 4/80/0.97, and all three labels
        // only "caught up" together on the first ValueChanged (one click on any slider
        // looked like it changed all three values). Refresh them now that the real
        // values are loaded.
        OnPropertyChanged(nameof(PanelColumnsText));
        OnPropertyChanged(nameof(PanelButtonSizeText));
        OnPropertyChanged(nameof(PanelOpacityText));

        VersionText.Text = $"v{typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";
        PluginsPathText.Text = _panelService.PluginsRootDir;

        // Panel preview card: live snapshot of the panel buttons with drag/keyboard
        // reordering. It mutates the working copy's SlotOrder in place; the order reaches
        // disk through ApplyChanges → SaveSettings, so 取消 really cancels.
        _previewCard = new Controls.PanelPreviewCard(
            _panelService,
            _settings.Panel,
            () => StatusText = "面板顺序已调整，点击「保存」后生效。");
        if (PanelPreviewHost is not null)
        {
            PanelPreviewHost.Content = _previewCard;
        }
        ColumnsSlider.ValueChanged += (_, _) => _previewCard?.Refresh();

        RefreshPlugins();

        _suppressEvents = false;
        ShowPanel("General");
    }

    // ── Navigation ────────────────────────────────────────────────────────────

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
            ShowPanel(tag);
    }

    private void ShowPanel(string tag)
    {
        // Checked fires while XAML is still being parsed (NavGeneral has
        // IsChecked="True"), so the panel fields may not be assigned yet.
        if (GeneralPanel is null || PluginsPanel is null)
            return;

        GeneralPanel.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PluginsPanel.Visibility = tag == "Plugins" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "Plugins")
            RefreshPlugins();
    }

    // ── Window chrome ─────────────────────────────────────────────────────────

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ── General page ──────────────────────────────────────────────────────────

    private void OnSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        OnPropertyChanged(nameof(PanelColumnsText));
        OnPropertyChanged(nameof(PanelButtonSizeText));
        OnPropertyChanged(nameof(PanelOpacityText));
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = new List<string>();
        if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
            modifiers.Add("Ctrl");
        if (Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt))
            modifiers.Add("Alt");
        if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
            modifiers.Add("Shift");
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
            modifiers.Add("Win");

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        // Esc with no modifier cancels the recording instead of binding "Esc".
        if (key == Key.Escape && modifiers.Count == 0)
        {
            HotkeyTextBox.Text = string.IsNullOrEmpty(HotkeyText) ? "—" : HotkeyText;
            HotkeyTextBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            e.Handled = true;
            return;
        }

        var keyName = key switch
        {
            Key.Space => "Space",
            Key.OemSemicolon => ";",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemBackslash => "\\",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemTilde => "`",
            Key.Return => "Enter",
            Key.Escape => "Esc",
            Key.Prior => "PgUp",
            Key.Next => "PgDn",
            _ => key.ToString(),
        };

        modifiers.Add(keyName);
        var hotkey = string.Join("+", modifiers);
        HotkeyTextBox.Text = hotkey;
        HotkeyText = hotkey;
        e.Handled = true;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;

        var theme = ThemeComboBox.SelectedIndex switch
        {
            1 => AppTheme.Light,
            2 => AppTheme.Dark,
            _ => AppTheme.System,
        };

        _settings.Theme = theme;
        ThemeManager.Apply(theme);
        StatusText = theme switch
        {
            AppTheme.Light => "主题：浅色",
            AppTheme.Dark => "主题：深色",
            _ => "主题：跟随系统",
        };
    }

    private void OnAutostartToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;

        // Only stage the change here. The registry is the single source of truth and is
        // written in ApplyChanges, so that Cancel really cancels and Apply can report failure.
        _pendingAutostart = AutostartToggle.IsChecked == true;
        StatusText = _pendingAutostart == true ? "将在应用后启用开机启动" : "将在应用后取消开机启动";
    }

    /// <summary>
    /// The Run key is the only source of truth for autostart. A value counts as "enabled"
    /// only when it points at this executable, so a stale entry from an old install is not
    /// misreported as active.
    /// </summary>
    private static bool IsAutostartRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            if (key?.GetValue(RunValueName) is not string command)
                return false;

            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
                return false;

            var expected = $"\"{exe}\"";
            return string.Equals(command.Trim(), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Write the staged autostart choice to the registry. Call from ApplyChanges only.</summary>
    private void ApplyAutostart()
    {
        if (_pendingAutostart is null)
            return;

        var enable = _pendingAutostart.Value;
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key is null)
            throw new InvalidOperationException("无法打开开机启动注册表项（权限不足或被策略禁用）。");

        if (enable)
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
                throw new InvalidOperationException("无法获取程序路径，开机启动未设置。");
            key.SetValue(RunValueName, $"\"{exe}\"");
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }

        // Keep the checkbox and the staged value in sync with what is now on disk.
        _pendingAutostart = enable;
    }

    // ── Plugins page ──────────────────────────────────────────────────────────

    private void RefreshPlugins()
    {
        PluginItems.Clear();
        // Show by display name, not by plugin id — the id is a technical detail that can
        // be localized-agnostic while the name is what the user recognises.
        foreach (var info in _panelService.LoadedPlugins.OrderBy(p => p.Name, StringComparer.CurrentCulture))
        {
            PluginItems.Add(new PluginItemVm(
                info,
                _panelService.IsPluginEnabled(info.Id),
                _panelService.GetPluginActionCount(info.Id)));
        }

        PluginErrors.Clear();
        foreach (var error in _panelService.PluginLoadErrors)
            PluginErrors.Add(new PluginErrorItemVm(error));

        OnPropertyChanged(nameof(HasPluginErrors));
        OnPropertyChanged(nameof(HasNoPlugins));

        if (PluginsPathText is not null)
            PluginsPathText.Text = _panelService.PluginsRootDir;

        // The preview snapshot follows the enabled-plugin set (toggling a plugin changes
        // which buttons the panel will show).
        _previewCard?.Refresh();
    }

    private void OnPluginEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        if (sender is not CheckBox { Tag: string pluginId }) return;

        var enable = sender is CheckBox cb && cb.IsChecked == true;
        var result = _panelService.SetPluginEnabled(pluginId, enable);
        StatusText = result.Message;

        // Update the card's VM in place — no RefreshPlugins() rebuild (it flashed every switch).
        var vm = PluginItems.FirstOrDefault(p => p.Id == pluginId);
        if (vm is not null) vm.IsEnabled = enable;

        if (!result.Success)
        {
            MessageBox.Show(this, result.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (vm is not null) vm.IsEnabled = !enable; // revert card + checkbox via INPC
        }
    }

    private void OnPluginCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;

        // Ignore clicks originating from the enable toggle or the uninstall button — their
        // MouseLeftButtonDown bubbles up to the card and would otherwise open the settings view.
        var source = e.OriginalSource as System.Windows.DependencyObject;
        while (source is not null && !ReferenceEquals(source, sender))
        {
            if (source is CheckBox || source is Button)
                return;
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }

        if (sender is Border { Tag: string pluginId })
            OpenPluginSettings(pluginId);
    }

    // Keyboard parity: Enter/Space on a focused card opens the plugin's settings window,
    // so the card is reachable and operable without a mouse.
    private void OnPluginCardKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter && e.Key != Key.Space) return;
        if (sender is Border { Tag: string pluginId })
            OpenPluginSettings(pluginId);
        e.Handled = true;
    }

    private void OpenPluginSettings(string pluginId)
    {
        if (!_panelService.TryGetPluginInstance(pluginId, out var plugin))
        {
            StatusText = $"无法打开插件 {pluginId} 的设置。";
            return;
        }

        var name = LoadedPluginName(pluginId);
        try
        {
            var window = new PluginSettingsWindow(name, plugin, _panelService.HostServices);
            window.Owner = this;
            window.ShowDialog();
            // The plugin may have changed its own configuration while its window was open
            // (e.g. the command list), which changes the panel buttons it contributes.
            // Reload once so the panel — and this window's card data (action counts /
            // errors) — reflect the new state. RefreshPlugins() is safe here: the dialog
            // is already closed, so there is no visible toggle flashing.
            _panelService.ReloadPlugins();
            RefreshPlugins();
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to open settings for plugin '{pluginId}'.", ex);
            MessageBox.Show(this, $"打开插件设置失败：{ex.Message}", "Decklet",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string LoadedPluginName(string pluginId)
        => _panelService.LoadedPlugins.FirstOrDefault(p => p.Id == pluginId)?.Name ?? pluginId;

    private void OnInstallPluginClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择插件压缩包",
            Filter = "Decklet 插件 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true) return;

        var result = _panelService.InstallPluginFromArchive(dialog.FileName);
        RefreshPlugins();
        StatusText = result.Message;

        if (!result.Success)
            MessageBox.Show(this, result.Message, "安装失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnUninstallPluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pluginId }) return;

        var confirm = MessageBox.Show(
            this,
            $"确定要卸载插件 {pluginId} 吗？\n\n插件目录会被删除，相关按钮将无法使用。",
            "卸载插件",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.OK) return;

        var result = _panelService.UninstallPlugin(pluginId);
        RefreshPlugins();
        StatusText = result.Message;

        if (!result.Success)
            MessageBox.Show(this, result.Message, "卸载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnOpenPluginsFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_panelService.PluginsRootDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _panelService.PluginsRootDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Error("Failed to open plugins folder.", ex);
            StatusText = $"打开目录失败：{ex.Message}";
        }
    }

    // ── Save / Cancel / Apply ─────────────────────────────────────────────────

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (ApplyChanges())
            Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        // The theme was applied live; put back whatever is on disk so Cancel really cancels.
        ThemeManager.Apply(_panelService.CurrentConfig.Theme);
        Close();
    }

    private bool ApplyChanges()
    {
        try
        {
            _settings.Hotkey = HotkeyText;
            _settings.Panel.Columns = (int)Math.Round(PanelColumns);
            _settings.Panel.ButtonSize = (int)Math.Round(PanelButtonSize);
            _settings.Panel.Opacity = PanelOpacity;
            _settings.Panel.FollowMouse = FollowMouseToggle.IsChecked == true;
            _settings.Theme = ThemeComboBox.SelectedIndex switch
            {
                1 => AppTheme.Light,
                2 => AppTheme.Dark,
                _ => AppTheme.System,
            };

            _configStore.SaveSettings(_settings);
            ApplyAutostart();
            _panelService.Reload();
            _panelService.NotifyHotkeyChanged(_settings.Hotkey);

            Log.Info("Settings saved.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save settings.", ex);
            MessageBox.Show(this, $"保存失败：{ex.Message}", "Decklet",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }
}

/// <summary>
/// Renders <see cref="Visibility.Visible"/> when the bound bool is <c>false</c>.
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => value is Visibility v && v != Visibility.Visible;
}
