using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Navigation;
using Decklet.App.Services;
using Decklet.App.Theming;
using Decklet.App.ViewModels;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;
using Decklet.Core;
using Decklet.Platform;
using Decklet.Services.Cliphopper;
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

        // Fixed-step wheel scrolling: the pages used to jump several cards per notch
        // (system lines-per-notch setting + high-res touchpad deltas).
        Controls.WheelStepScroll.Attach(this);

        // 740px does not fit a 768px-high (1366×768 laptop) work area once the taskbar is
        // counted; shrink to whatever the primary monitor actually offers.
        var workArea = SystemParameters.WorkArea;
        if (Height > workArea.Height - 24) Height = Math.Max(MinHeight, workArea.Height - 24);
        if (Width > workArea.Width - 24) Width = Math.Max(MinWidth, workArea.Width - 24);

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
            AutoCheckUpdates = src.AutoCheckUpdates,
        };

        DataContext = this;
        InitializeComponent();
        InitializeUi();
        PopulateComponents();
    }

    protected override void OnClosed(EventArgs e)
    {
        _clipHopperTimer?.Stop(); // 防止窗口关闭后轮询继续触发
        // The theme is applied live while browsing the combo box. Cancel reverts it
        // explicitly, but ✕ / Alt+F4 used to leave the unsaved theme running until
        // the next launch snapped it back — revert whenever nothing was saved.
        if (!_saved)
        {
            ThemeManager.Apply(_panelService.CurrentConfig.Theme);
        }
        base.OnClosed(e);
    }

    private bool _saved;

    // ── 运行环境 (runtime components) ──────────────────────────────────────────

    /// <summary>
    /// Fills the「运行环境」card: one row per optional dependency — status text plus a
    /// download button when the component can be fetched, greyed when already present
    /// or hardware-only.
    /// </summary>
    private void PopulateComponents()
    {
        ComponentsPanel.Children.Clear();

        foreach (var component in ComponentCatalog.Inspect())
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            var nameLine = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            nameLine.Children.Add(new TextBlock
            {
                Text = component.DisplayName,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var stateBadge = new TextBlock
            {
                Text = component.StateText,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            stateBadge.SetResourceReference(TextBlock.ForegroundProperty,
                component.State == ComponentState.Ok ? "SuccessBrush" : "TextSecondaryBrush");
            nameLine.Children.Add(stateBadge);
            text.Children.Add(nameLine);
            text.Children.Add(new TextBlock
            {
                Text = component.Description,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("TextTertiaryBrush"),
            });
            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            if (component.ShowDownloadButton && component.DownloadUrl is not null)
            {
                var url = component.DownloadUrl;
                var download = new Button
                {
                    Style = (Style)FindResource("PrimaryButton"),
                    Content = "下载",
                    MinWidth = 72,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = url,
                };
                System.Windows.Automation.AutomationProperties.SetName(download, "下载 " + component.DisplayName);
                download.Click += (_, _) => ComponentCatalog.OpenDownload(component);
                Grid.SetColumn(download, 1);
                row.Children.Add(download);
            }

            ComponentsPanel.Children.Add(row);
        }
    }

    private void OnComponentsRefresh(object sender, RoutedEventArgs e) => PopulateComponents();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;

        // Esc closes without saving — what ✕ / 取消 do — except while the hotkey
        // recorder has focus (it uses Esc to cancel a recording) and while a combo
        // box drop-down is open (Esc should only close the list).
        if (e.Key == Key.Escape)
        {
            if (HotkeyTextBox.IsKeyboardFocusWithin
                || Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true })
                return;
            e.Handled = true;
            OnCancelClick(this, new RoutedEventArgs());
            return;
        }

        // Enter inside a plain text field submits, as in a classic dialog (the recorder
        // captures Enter as a key; buttons and toggles keep their own Enter behaviour).
        if (e.Key == Key.Enter
            && Keyboard.FocusedElement is System.Windows.Controls.TextBox box
            && !ReferenceEquals(box, HotkeyTextBox))
        {
            e.Handled = true;
            OnSaveClick(this, new RoutedEventArgs());
        }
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

    // ── Online plugins / plugin updates (PluginUpdateCoordinator) ────────────
    //
    // The coordinator is owned by App.xaml.cs and shared with PanelService; it is
    // null in design-time / unit-test contexts, so every binding here degrades to
    // a collapsed card rather than a crash.

    private Services.PluginUpdateCoordinator? PluginUpdates => _panelService?.PluginUpdates;

    /// <summary>Rows for the "在线插件" card: not-installed releases and updates.</summary>
    public ObservableCollection<OnlinePluginItemVm> OnlineItems { get; } = new();

    public bool HasPluginUpdates => PluginUpdates is not null;

    public bool IsCheckingUpdates => PluginUpdates?.IsChecking == true;

    public bool CanCheckUpdates => PluginUpdates is not null && !IsCheckingUpdates;

    public bool HasNoOnlineItems => OnlineItems.Count == 0;

    private string _onlineStatusText = "尚未检查";

    /// <summary>Title of the last silent check failure, shown in front of the last-check time.</summary>
    private string? _onlineErrorText;

    /// <summary>Secondary line under the card title: last check time or error.</summary>
    public string OnlineStatusText
    {
        get => _onlineStatusText;
        private set
        {
            _onlineStatusText = value;
            OnPropertyChanged();
        }
    }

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
        AutoCheckUpdatesToggle.IsChecked = _settings.AutoCheckUpdates;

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

        RefreshPlugins();
        InitializeClipHopperUi();
        RefreshHostUpdateUi();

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
        if (GeneralPanel is null || PluginsPanel is null || CliphopperPanel is null)
            return;

        GeneralPanel.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PluginsPanel.Visibility = tag == "Plugins" ? Visibility.Visible : Visibility.Collapsed;
        CliphopperPanel.Visibility = tag == "Cliphopper" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "Plugins")
        {
            RefreshPlugins();
            _ = CheckPluginsSilentlyIfStaleAsync();
        }

        // 蓝牙剪贴板页打开时才轮询状态，关闭页面即停。
        if (tag == "Cliphopper")
        {
            RefreshClipHopperStatus();
            _clipHopperTimer?.Start();
        }
        else
        {
            _clipHopperTimer?.Stop();
        }
    }

    /// <summary>
    /// Keeps the page current without the user asking: when this process has no report yet
    /// (startup check skipped or failed) and the persisted result is over an hour old, check
    /// once. Failures only annotate the status line — the explicit button owns dialogs.
    /// </summary>
    private async Task CheckPluginsSilentlyIfStaleAsync()
    {
        if (PluginUpdates is not { } coordinator || coordinator.IsChecking) return;
        try
        {
            await coordinator.CheckIfStaleAsync(TimeSpan.FromHours(1));
            _onlineErrorText = null;
        }
        catch (PluginUpdateException ex)
        {
            _onlineErrorText = $"{ex.Title}，以下是上次结果";
        }
        finally
        {
            OnPluginUpdatesChanged();
        }
    }

    // ── Window chrome ─────────────────────────────────────────────────────────

    /// <summary>
    /// Switches to a named panel from code ("General" / "Plugins" / "Cliphopper").
    /// Checking the nav radio raises Checked → ShowPanel; the direct call covers the
    /// case where the radio is already checked.
    /// </summary>
    public void NavigateTo(string tag)
    {
        var nav = tag switch
        {
            "Plugins" => NavPlugins,
            "Cliphopper" => NavCliphopper,
            _ => NavGeneral,
        };
        nav.IsChecked = true;
        ShowPanel(tag);
    }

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

        // Mirror slider edits into the working panel copy immediately (not only in
        // ApplyChanges): the preview card on the plugins page renders straight from
        // that copy, so appearance changes restyle the preview in real time. 取消
        // still discards everything because the copy never touches disk.
        _settings.Panel.Columns = (int)Math.Round(ColumnsSlider.Value);
        _settings.Panel.ButtonSize = (int)Math.Round(ButtonSizeSlider.Value);
        _settings.Panel.Opacity = Math.Round(OpacitySlider.Value, 2);
        _previewCard?.Refresh();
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

        // A bare key (no Ctrl/Alt/Shift/Win) would be swallowed system-wide: typing
        // "A" in any app would open the panel. Refuse it with a hint instead.
        if (modifiers.Count == 0 && key is not (Key.None or Key.ImeProcessed or Key.DeadCharProcessed))
        {
            StatusText = "热键需至少包含一个修饰键（Ctrl / Alt / Shift / Win）。";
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

        // 主题是即时预览的：改过但还没保存就关闭时，OnClosed 要把主题回退到
        // 磁盘上的值，所以任何一次主题改动都把「已保存」状态打回未保存。
        _saved = false;

        var theme = ThemeComboBox.SelectedIndex switch
        {
            1 => AppTheme.Light,
            2 => AppTheme.Dark,
            _ => AppTheme.System,
        };

        _settings.Theme = theme;
        ThemeManager.Apply(theme);
        // The preview card resolves its brushes once; a live theme switch replaces the
        // resource dictionary underneath it, so re-read them or it keeps stale colors.
        _previewCard?.Refresh();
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
            var vm = new PluginItemVm(
                info,
                _panelService.IsPluginEnabled(info.Id),
                _panelService.GetPluginActionCount(info.Id));
            // Carry the last known release state over so the "新版本" badge survives
            // a rebuild (toggling a plugin, uninstalling another one, …).
            vm.SetUpdateState(PluginUpdates?.LatestVersionFor(info.Id), PluginUpdates?.IsIncompatibleFor(info.Id) == true);
            PluginItems.Add(vm);
        }

        PluginErrors.Clear();
        foreach (var error in _panelService.PluginLoadErrors)
            PluginErrors.Add(new PluginErrorItemVm(error));

        OnPropertyChanged(nameof(HasPluginErrors));
        OnPropertyChanged(nameof(HasNoPlugins));

        if (PluginsPathText is not null)
            PluginsPathText.Text = _panelService.PluginsRootDir;

        RefreshOnlinePlugins();

        // The preview snapshot follows the enabled-plugin set (toggling a plugin changes
        // which buttons the panel will show).
        _previewCard?.Refresh();
    }

    /// <summary>
    /// Rebuilds the "在线插件" rows from the coordinator's in-memory report. Called after
    /// every check / install and whenever the installed set changes, so the rows always
    /// reflect what the host currently has on disk.
    /// </summary>
    private void RefreshOnlinePlugins()
    {
        OnlineItems.Clear();

        var coordinator = PluginUpdates;
        if (coordinator is null)
        {
            OnlineStatusText = "在线插件不可用";
            return;
        }

        var installedVersions = _panelService.LoadedPlugins
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Version, StringComparer.OrdinalIgnoreCase);

        if (coordinator.Report is { } report)
        {
            // Rows needing an action come first (updates, then blocked updates, then installs).
            foreach (var candidate in report.Updates)
                OnlineItems.Add(new OnlinePluginItemVm(candidate.Release, candidate.InstalledVersion, compatible: true));

            foreach (var release in report.Incompatible)
                OnlineItems.Add(new OnlinePluginItemVm(release, installedVersions.GetValueOrDefault(release.Id), compatible: false));

            foreach (var release in report.NotInstalled)
                OnlineItems.Add(new OnlinePluginItemVm(release, installedVersion: null, compatible: true));
        }

        OnlineStatusText = coordinator.Cached is { } cached
            ? $"{_onlineErrorText}上次检查：{cached.LastCheckUtc.ToLocalTime():MM-dd HH:mm}　·　可更新 {cached.Updates.Count} 个"
            : (_onlineErrorText ?? "尚未检查");

        OnPropertyChanged(nameof(HasNoOnlineItems));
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
            Controls.ThemedMessageBox.Inform(this, "操作失败", result.Message, error: true);
            // Revert card + checkbox via INPC — but the OneWay binding flip would raise
            // Checked/Unchecked again and re-enter this handler (second SetPluginEnabled,
            // second dialog). Suppress for the duration of the revert.
            _suppressEvents = true;
            try
            {
                if (vm is not null) vm.IsEnabled = !enable;
            }
            finally
            {
                _suppressEvents = false;
            }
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
        // The key may have bubbled up from the enable Switch on the card — that
        // CheckBox owns Enter/Space itself and must not also open the settings window.
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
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

            // Only rebuild plugin contexts/providers when the plugin actually changed the
            // buttons it contributes (e.g. the command list gained/lost/reordered entries).
            // Plain settings edits need no reload — skipping it removes the 2–3 s
            // GC-heavy UI freeze and the card-list flicker that used to follow every
            // plugin settings window close.
            if (window.SettingsContent is IPluginSettingsDirtyState { RequiresHostReload: true })
            {
                // The reload unloads collectible ALCs and forces several full GC rounds;
                // run it off the UI thread and rebuild the card list on the dispatcher
                // once it finishes.
                StatusText = "正在应用插件变更…";
                Task.Run(() => _panelService.ReloadPlugins())
                    .ContinueWith(t => Dispatcher.BeginInvoke(() =>
                    {
                        if (t.IsFaulted)
                        {
                            Log.Error("Plugin reload after settings failed.", t.Exception);
                            StatusText = "插件变更应用失败，详见日志。";
                            return;
                        }

                        RefreshPlugins();
                        StatusText = "插件变更已应用。";
                    }), TaskScheduler.FromCurrentSynchronizationContext());
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to open settings for plugin '{pluginId}'.", ex);
            Controls.ThemedMessageBox.Inform(this, "打开插件设置失败", ex.Message, error: true);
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
            Controls.ThemedMessageBox.Inform(this, "安装失败", result.Message, error: true);
    }

    private void OnUninstallPluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pluginId }) return;

        var item = PluginItems.FirstOrDefault(p => p.Id == pluginId);
        var displayName = string.IsNullOrWhiteSpace(item?.Info.Name) ? item?.Name : item!.Info.Name;
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = pluginId;

        var confirm = Controls.ThemedMessageBox.Confirm(
            this,
            "卸载插件",
            $"确定要卸载插件「{displayName}」吗？插件目录会被删除，相关按钮将无法使用。",
            confirmText: "卸载",
            cancelText: "取消",
            danger: true);

        if (!confirm) return;

        var result = _panelService.UninstallPlugin(pluginId);
        RefreshPlugins();
        StatusText = result.Message;

        if (!result.Success)
            Controls.ThemedMessageBox.Inform(this, "卸载失败", result.Message, error: true);
    }

    // ── Online plugins / plugin updates ──────────────────────────────────────

    /// <summary>
    /// Re-syncs the cards from <see cref="PluginUpdates"/>. Called by App.xaml.cs (on the
    /// dispatcher) after every coordinator state change, which is how the silent startup
    /// check reaches the UI without the settings window asking for it.
    /// </summary>
    public void OnPluginUpdatesChanged()
    {
        OnPropertyChanged(nameof(HasPluginUpdates));
        OnPropertyChanged(nameof(IsCheckingUpdates));
        OnPropertyChanged(nameof(CanCheckUpdates));

        // In place, so a check finishing does not rebuild (and flicker) the installed list.
        foreach (var vm in PluginItems)
            vm.SetUpdateState(PluginUpdates?.LatestVersionFor(vm.Id), PluginUpdates?.IsIncompatibleFor(vm.Id) == true);

        RefreshOnlinePlugins();
    }

    private async void OnCheckPluginUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (PluginUpdates is not { } coordinator || coordinator.IsChecking) return;

        try
        {
            var report = await coordinator.CheckNowAsync();
            _onlineErrorText = null;
            StatusText = report.Updates.Count > 0
                ? $"发现 {report.Updates.Count} 个插件可更新。"
                : "所有插件均为最新。";
        }
        catch (PluginUpdateException ex)
            when (ex.Failure is PluginUpdateFailure.Network or PluginUpdateFailure.Format)
        {
            // A check the user asked for reports its failure in a dialog, not just a status line.
            _onlineErrorText = $"{ex.Title}，以下是上次结果";
            StatusText = $"{ex.Title}：{ex.Message}";
            Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
        }
        catch (Exception ex)
        {
            Log.Error("Plugin update check failed unexpectedly.", ex);
            StatusText = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            // The coordinator raises Changed from a worker thread; App marshals it, but that
            // callback is queued behind this continuation — refresh here so the result is
            // visible the moment the await resumes.
            OnPluginUpdatesChanged();
        }
    }

    /// <summary>Installs or updates a plugin from the "在线插件" card.</summary>
    private async void OnOnlinePluginActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pluginId }) return;
        var row = OnlineItems.FirstOrDefault(r => string.Equals(r.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (row is null || !row.CanAct) return;

        row.IsBusy = true;
        try
        {
            var result = await PluginUpdates!.InstallAsync(row.Release, new Progress<int>(p => row.Progress = p));
            if (!result.Success)
            {
                Controls.ThemedMessageBox.Inform(this, "安装失败", result.Message, error: true);
                StatusText = result.Message;
                return;
            }

            StatusText = row.IsInstalled ? $"{row.Name} 已更新到 {row.Version}。" : $"{row.Name} 已安装。";
            // The install already reloaded the plugin host on this thread; a second
            // reload would only repeat the unload/GC wait.
            RefreshPlugins();
        }
        catch (PluginUpdateException ex)
        {
            Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
            StatusText = $"{ex.Title}：{ex.Message}";
        }
        catch (Exception ex)
        {
            Log.Error($"Online install of plugin '{pluginId}' failed.", ex);
            Controls.ThemedMessageBox.Inform(this, "安装失败", ex.Message, error: true);
        }
        finally
        {
            row.IsBusy = false;
            OnPluginUpdatesChanged();
        }
    }

    // ── Host (Decklet itself) update ─────────────────────────────────────────

    /// <summary>Owned by App.xaml.cs, shared through PanelService; null without a feed.</summary>
    private Services.HostUpdateCoordinator? HostUpdates => _panelService?.HostUpdates;

    private string? _hostErrorText;

    private Platform.HostReleaseInfo? HostRelease => HostUpdates?.LatestKnown;

    /// <summary>Secondary line under the card title: checking / downloading / last result.</summary>
    public string HostUpdateStatusText
    {
        get
        {
            if (HostUpdates is not { } c) return string.Empty;
            if (c.IsDownloading) return $"正在下载 v{HostRelease?.Version} …";
            if (c.IsChecking) return "正在检查…";
            var prefix = _hostErrorText is { } err ? $"{err}，" : string.Empty;
            var current = $"v{c.CurrentVersion.ToString(3)}";
            if (c.CheckedThisProcess)
                return c.Available is { } found
                    ? $"{prefix}刚刚检查：发现新版本 v{found.Version}（当前 {current}）"
                    : $"{prefix}刚刚检查：{current} 已是最新";
            if (c.Cached is not { } cached)
                return "尚未检查";

            var when = cached.LastCheckUtc.LocalDateTime.ToString("M月d日 HH:mm");
            return cached.Latest is { } r
                ? $"{prefix}上次检查 {when}：发现新版本 v{r.Version}（当前 {current}）"
                : $"{prefix}上次检查 {when}：{current} 已是最新";
        }
    }

    public bool CanCheckHostUpdate => HostUpdates is { IsChecking: false, IsDownloading: false };

    public bool HostReleaseVisibility => HostRelease is not null;

    public string HostUpdateActionText => HostUpdates?.InstallerPath is not null ? "启动安装…"
        : HostUpdates?.IsDownloading == true ? "下载中…"
        : "下载并安装";

    public bool CanDownloadHostUpdate => HostUpdates is { IsChecking: false, IsDownloading: false, InstallerPath: null };

    public bool HostProgressVisibility => HostUpdates?.IsDownloading == true;

    public bool HostDownloadIndeterminate => HostUpdates is { IsDownloading: true, DownloadPercent: < 0 };

    public double HostDownloadPercent => Math.Max(0, HostUpdates?.DownloadPercent ?? 0);

    /// <summary>Re-reads the coordinator into the card. Called by App.xaml.cs on the dispatcher after every change.</summary>
    public void OnHostUpdatesChanged() => RefreshHostUpdateUi();

    private void RefreshHostUpdateUi()
    {
        if (HostUpdateCard is null) return; // XAML not parsed yet

        HostUpdateCard.Visibility = HostUpdates is null ? Visibility.Collapsed : Visibility.Visible;
        OnPropertyChanged(nameof(HostUpdateStatusText));
        OnPropertyChanged(nameof(CanCheckHostUpdate));
        OnPropertyChanged(nameof(HostReleaseVisibility));
        OnPropertyChanged(nameof(HostUpdateActionText));
        OnPropertyChanged(nameof(CanDownloadHostUpdate));
        OnPropertyChanged(nameof(HostProgressVisibility));
        OnPropertyChanged(nameof(HostDownloadIndeterminate));
        OnPropertyChanged(nameof(HostDownloadPercent));

        if (HostRelease is not { } release) return;
        HostReleaseVersionText.Text = $"v{release.Version}";
        var size = FormatBytes(release.SizeBytes);
        HostReleaseMetaText.Text = size is null
            ? string.Empty
            : release.PublishedAt is { } at ? $"{at.LocalDateTime:yyyy-MM-dd} · {size}" : size;
        var hasNotes = Uri.TryCreate(release.NotesUrl, UriKind.Absolute, out var notesUri);
        HostNotesLink.NavigateUri = notesUri;
        // Hyperlink is an inline, not an element: the enclosing TextBlock owns Visibility.
        HostNotesText.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string? FormatBytes(long bytes)
        => bytes <= 0 ? null
            : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB"
            : $"{bytes / 1024.0 / 1024.0:0.#} MB";

    private async void OnCheckHostUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (HostUpdates is not { } coordinator || coordinator.IsChecking || coordinator.IsDownloading) return;

        try
        {
            var release = await coordinator.CheckNowAsync();
            _hostErrorText = null;
            StatusText = release is null ? "Decklet 已是最新。" : $"发现新版本 v{release.Version}。";
        }
        catch (HostUpdateException ex)
        {
            // A check the user asked for reports its failure in a dialog, not just a status line.
            _hostErrorText = ex.Title;
            StatusText = $"{ex.Title}：{ex.Message}";
            Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
        }
        catch (Exception ex)
        {
            Log.Error("Host update check failed unexpectedly.", ex);
            StatusText = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            // The coordinator's Changed event is marshalled by App behind this continuation;
            // refresh here so the result shows the moment the await resumes.
            RefreshHostUpdateUi();
        }
    }

    /// <summary>
    /// Downloads the installer, verifies it, starts it with /UPDATE=1 and shuts Decklet
    /// down so the installer can replace the files; the installer relaunches Decklet.
    /// </summary>
    private async void OnInstallHostUpdateClick(object sender, RoutedEventArgs e)
    {
        if (HostUpdates is not { IsChecking: false, IsDownloading: false } coordinator
            || coordinator.LatestKnown is not { } release)
            return;

        var size = FormatBytes(release.SizeBytes);
        var confirm = Controls.ThemedMessageBox.Confirm(
            this,
            "安装更新",
            $"将下载 Decklet v{release.Version}{(size is null ? "" : $"（{size}）")}并启动安装程序。" +
            "Decklet 会先关闭，安装完成后自动重新启动。",
            confirmText: "下载并安装",
            cancelText: "取消");
        if (!confirm) return;

        try
        {
            await coordinator.DownloadAndInstallAsync(release);
            Log.Info($"Host update: installer for v{release.Version} started; shutting down.");
            // Shutdown closes this (modal) window too; OnExit in App.xaml.cs tears down the
            // tray and the background services so the installer can overwrite the program.
            System.Windows.Application.Current.Shutdown();
        }
        catch (HostUpdateException ex)
        {
            Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
            StatusText = $"{ex.Title}：{ex.Message}";
        }
        catch (Exception ex)
        {
            Log.Error("Host update download failed unexpectedly.", ex);
            Controls.ThemedMessageBox.Inform(this, "更新失败", ex.Message, error: true);
        }
    }

    private void OnHostNotesNavigate(object sender, RequestNavigateEventArgs e)
    {
        if (HostRelease is { } release && !string.IsNullOrEmpty(release.NotesUrl))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(release.NotesUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not open release notes: {ex.Message}");
            }
        }
        e.Handled = true;
    }

    private void OnAutoCheckUpdatesToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _settings.AutoCheckUpdates = AutoCheckUpdatesToggle.IsChecked == true;
    }

    /// <summary>Updates an installed plugin from the "更新" button on its own card.</summary>
    private async void OnUpdatePluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pluginId }) return;

        var vm = PluginItems.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        var coordinator = PluginUpdates;
        var release = coordinator?.Report?.Updates
            .FirstOrDefault(u => string.Equals(u.Release.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.Release;
        if (vm is null || coordinator is null || !vm.CanUpdate)
            return;

        // The card button works from the last check's report; without one (badge came from the
        // persisted summary of an earlier run) there is no download URL yet, so check first.
        if (release is null)
        {
            StatusText = "正在获取插件信息…";
            try
            {
                await coordinator.CheckNowAsync();
            }
            catch (PluginUpdateException ex)
            {
                Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
                return;
            }
            finally
            {
                OnPluginUpdatesChanged();
            }

            release = coordinator.Report?.Updates
                .FirstOrDefault(u => string.Equals(u.Release.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.Release;
            if (release is null)
            {
                StatusText = $"{vm.Name} 已是最新。";
                return;
            }
        }

        vm.IsUpdating = true;
        try
        {
            var result = await coordinator.InstallAsync(release, new Progress<int>(p => vm.UpdateProgress = p));
            if (!result.Success)
            {
                Controls.ThemedMessageBox.Inform(this, "更新失败", result.Message, error: true);
                StatusText = result.Message;
                return;
            }

            StatusText = $"{vm.Name} 已更新到 {release.Version}。";
            // The install already reloaded the plugin host on this thread; a second
            // reload would only repeat the unload/GC wait.
            RefreshPlugins();
        }
        catch (PluginUpdateException ex)
        {
            Controls.ThemedMessageBox.Inform(this, ex.Title, ex.Message, error: true);
            StatusText = $"{ex.Title}：{ex.Message}";
        }
        catch (Exception ex)
        {
            Log.Error($"Update of plugin '{pluginId}' failed.", ex);
            Controls.ThemedMessageBox.Inform(this, "更新失败", ex.Message, error: true);
        }
        finally
        {
            vm.IsUpdating = false;
            OnPluginUpdatesChanged();
        }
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

    private bool _saving;

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return; // 防止双击 / 连按 Enter 重入
        _saving = true;
        try
        {
            if (await ApplyChangesAsync())
            {
                // 保存后留在窗口：设置往往是一点一点改的，随时可再点保存。
                // 状态栏提示由 StatusText 自带的定时器在 4 秒后自动清除。
                StatusText = $"已保存 {DateTime.Now:HH:mm}";
            }
        }
        finally
        {
            _saving = false;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        // The theme was applied live; put back whatever is on disk so Cancel really cancels.
        ThemeManager.Apply(_panelService.CurrentConfig.Theme);
        Close();
    }

    private async Task<bool> ApplyChangesAsync()
    {
        try
        {
            // Validate everything BEFORE touching disk/config so a rejected value does
            // not leave the app half-applied (hotkey changed but dialog still open).
            var maxMb = 0;
            var clipHopper = ClipHopper;
            if (clipHopper is not null
                && (!int.TryParse(ClipHopperMaxSizeBox.Text?.Trim(), out maxMb) || maxMb < 1 || maxMb > 2048))
            {
                // The field lives on the ClipHopper page; take the user there instead of
                // showing a modal about a box they may not even have on screen.
                NavigateTo("Cliphopper");
                ClipHopperMaxSizeBox.Focus();
                ClipHopperMaxSizeBox.SelectAll();
                Controls.ThemedMessageBox.Inform(this, "蓝牙剪贴板", "单文件上限需为 1–2048 的整数（MB）。", error: true);
                return false;
            }

            // Register a changed hotkey BEFORE persisting it: if another program owns
            // the combination, the old hotkey stays active, the window stays open and
            // the user is told — instead of a "saved" dialog followed by silence.
            var newHotkey = HotkeyText;
            if (!string.Equals(newHotkey, _settings.Hotkey, StringComparison.OrdinalIgnoreCase)
                && _panelService.HotkeyValidator is { } validateHotkey
                && !validateHotkey(newHotkey))
            {
                NavigateTo("General");
                HotkeyTextBox.Focus();
                HotkeyTextBox.SelectAll();
                Controls.ThemedMessageBox.Inform(this, "热键不可用",
                    $"热键 {newHotkey} 已被其他程序占用或无法注册。请换一个组合键。", error: true);
                return false;
            }

            _settings.Hotkey = HotkeyText;
            _settings.Panel.Columns = (int)Math.Round(PanelColumns);
            _settings.Panel.ButtonSize = (int)Math.Round(PanelButtonSize);
            _settings.Panel.Opacity = PanelOpacity;
            _settings.Panel.FollowMouse = FollowMouseToggle.IsChecked == true;
            _settings.AutoCheckUpdates = AutoCheckUpdatesToggle.IsChecked == true;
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

            // 蓝牙剪贴板：服务自带持久化（cliphopper.json）与启停/传输热更新。
            if (clipHopper is not null)
            {
                var s = clipHopper.Settings;
                var updated = s with
                {
                    Enabled = ClipHopperToggle.IsChecked == true,
                    Sync = s.Sync with
                    {
                        AutoSync = ClipHopperAutoSyncToggle.IsChecked == true,
                        SyncImages = ClipHopperSyncImagesToggle.IsChecked == true,
                    },
                    Files = s.Files with
                    {
                        ReceiveDir = ClipHopperDirBox.Text?.Trim() ?? string.Empty,
                        MaxFileSize = maxMb * 1024L * 1024L,
                    },
                };
                await clipHopper.ApplySettingsAsync(updated);
            }

            Log.Info("Settings saved.");
            _saved = true;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save settings.", ex);
            Controls.ThemedMessageBox.Inform(this, "保存失败", ex.Message, error: true);
            return false;
        }
    }

    // ── 蓝牙剪贴板 page ───────────────────────────────────────────────────────

    private System.Windows.Threading.DispatcherTimer? _clipHopperTimer;

    /// <summary>已信任设备行（XAML 绑定源）。</summary>
    public sealed record ClipHopperPeerRow(string Name, string Id);

    private ObservableCollection<ClipHopperPeerRow> ClipHopperPeers { get; } = new();

    private ClipHopperService? ClipHopper => _panelService.ClipHopper;

    private void InitializeClipHopperUi()
    {
        var service = ClipHopper;
        ClipHopperPeersList.ItemsSource = ClipHopperPeers;

        if (service is null)
        {
            ClipHopperToggle.IsEnabled = false;
            ClipHopperAutoSyncToggle.IsEnabled = false;
            ClipHopperSyncImagesToggle.IsEnabled = false;
            ClipHopperDirBox.IsEnabled = false;
            ClipHopperMaxSizeBox.IsEnabled = false;
            ClipHopperStatusText.Text = "服务未加载";
            return;
        }

        var s = service.Settings;
        _suppressEvents = true;
        ClipHopperToggle.IsChecked = s.Enabled;
        ClipHopperAutoSyncToggle.IsChecked = s.Sync.AutoSync;
        ClipHopperSyncImagesToggle.IsChecked = s.Sync.SyncImages;
        ClipHopperDirBox.Text = s.Files.ReceiveDir;
        ClipHopperMaxSizeBox.Text =
            Math.Max(1, (int)Math.Ceiling(s.Files.MaxFileSize / 1024.0 / 1024.0)).ToString();
        _suppressEvents = false;

        _clipHopperTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _clipHopperTimer.Tick += (_, _) => RefreshClipHopperStatus();

        RefreshClipHopperStatus();
    }

    private void RefreshClipHopperStatus()
    {
        var service = ClipHopper;
        if (service is null)
        {
            return;
        }

        var status = service.GetStatus();

        ClipHopperStatusText.Text = status.State switch
        {
            ClipHopperState.Disabled => "已停用",
            ClipHopperState.Starting => "启动中…",
            ClipHopperState.Listening => "正在等待设备连接",
            ClipHopperState.PairingPending => "等待配对确认",
            ClipHopperState.Connected => status.IsIncoming ? "已连接（入站）" : "已连接（出站）",
            ClipHopperState.Failed => "连接失败",
            _ => status.State.ToString(),
        };
        ClipHopperStateDot.Fill =
            (TryFindResource(status.State is ClipHopperState.Failed
                ? "DangerBrush"
                : status.State is ClipHopperState.Disabled
                    ? "TextTertiaryBrush"
                    : "AccentBrush") as System.Windows.Media.Brush)
            ?? System.Windows.Media.Brushes.Gray;

        ClipHopperPeerText.Text = string.IsNullOrWhiteSpace(status.PeerName) ? "—" : status.PeerName;
        ClipHopperRateText.Text = status.ThroughputKbps > 0.05
            ? $"{status.ThroughputKbps:0.#} KB/s"
            : "—";
        ClipHopperQueueText.Text = $"{status.PendingFiles} 个文件";
        ClipHopperLocalIdText.Text = status.LocalDeviceId;

        if (string.IsNullOrEmpty(status.LastError))
        {
            ClipHopperLastErrorText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ClipHopperLastErrorText.Text = status.LastError;
            ClipHopperLastErrorText.Visibility = Visibility.Visible;
        }

        // 配对请求（最多展示一条，多条时提示数量）
        var pending = service.GetPendingPairings();
        if (pending.Count > 0)
        {
            var p = pending[0];
            ClipHopperPairingDeviceText.Text = pending.Count > 1
                ? $"{p.DeviceName} 等 {pending.Count} 台设备请求连接"
                : $"{p.DeviceName} 请求连接";
            ClipHopperPairingCodeText.Text = p.ConfirmCode;
            ClipHopperTrustButton.Tag = p.RequestId.ToString();
            ClipHopperRejectButton.Tag = p.RequestId.ToString();
            ClipHopperPairingCard.Visibility = Visibility.Visible;
        }
        else
        {
            ClipHopperPairingCard.Visibility = Visibility.Collapsed;
        }

        // 已信任设备
        var peers = service.Settings.TrustedPeers;
        // Runs every second: only rebuild the list when its contents actually changed,
        // otherwise the ItemsControl re-selects and flickers under the mouse.
        var signature = string.Join("\n", peers.Select(p => $"{p.DeviceId}\u0001{p.DeviceName}"));
        if (signature != _clipHopperPeersSignature)
        {
            _clipHopperPeersSignature = signature;
            ClipHopperPeers.Clear();
            foreach (var peer in peers)
            {
                ClipHopperPeers.Add(new ClipHopperPeerRow(peer.DeviceName, peer.DeviceId));
            }
        }

        ClipHopperNoPeersText.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string? _clipHopperPeersSignature;

    private void OnClipHopperRefreshClick(object sender, RoutedEventArgs e)
        => RefreshClipHopperStatus();

    private void OnClipHopperBrowseDirClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择蓝牙接收目录",
        };
        if (dialog.ShowDialog(this) == true)
        {
            ClipHopperDirBox.Text = dialog.FolderName;
        }
    }

    private void OnClipHopperOpenDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = ClipHopper?.ResolvedReceiveDir
                ?? throw new InvalidOperationException("蓝牙剪贴板服务未加载。");
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText = $"打开接收目录失败：{ex.Message}";
        }
    }

    private void OnClipHopperTrustClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || !Guid.TryParse(id, out var requestId))
        {
            return;
        }
        ClipHopper?.TrustPairing(requestId, trust: true);
        StatusText = "已信任该设备，正在建立连接…";
        RefreshClipHopperStatus();
    }

    private void OnClipHopperRejectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || !Guid.TryParse(id, out var requestId))
        {
            return;
        }
        ClipHopper?.TrustPairing(requestId, trust: false);
        StatusText = "已拒绝该配对请求。";
        RefreshClipHopperStatus();
    }

    private void OnClipHopperForgetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string deviceId })
        {
            return;
        }

        var deviceName = ClipHopperPeers.FirstOrDefault(p => p.Id == deviceId)?.Name ?? deviceId;
        var confirm = Controls.ThemedMessageBox.Confirm(
            this,
            "忘记设备",
            $"忘记设备「{deviceName}」后，需要重新配对才能继续同步。要继续吗？",
            confirmText: "忘记",
            cancelText: "取消",
            danger: true);
        if (!confirm)
        {
            return;
        }

        ClipHopper?.ForgetPeer(deviceId);
        StatusText = "已忘记该设备。";
        RefreshClipHopperStatus();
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
