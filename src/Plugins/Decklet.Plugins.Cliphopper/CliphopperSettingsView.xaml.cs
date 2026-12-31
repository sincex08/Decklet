using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;
using Decklet.Services.Cliphopper;

namespace Decklet.Plugins.Cliphopper;

/// <summary>
/// 蓝牙剪贴板设置页（由宿主 <c>PluginSettingsWindow</c> 承载）。
/// 页面自己负责保存与校验；插件总开关位于宿主「插件」页的卡片上。
/// </summary>
public partial class CliphopperSettingsView : UserControl, IPluginSettingsDirtyState
{
    private readonly ClipHopperService _service;
    private readonly IHostServices _host;
    private readonly IDeckletLogger _logger;
    private readonly DispatcherTimer _timer;
    private readonly ObservableCollection<ClipHopperPeerRow> _peers = new();
    private string _peersSignature = string.Empty;
    private string _savedSignature = string.Empty;
    private bool _saving;

    public sealed record ClipHopperPeerRow(string Name, string Id);

    public CliphopperSettingsView(ClipHopperService service, IHostServices host, IDeckletLogger logger)
    {
        _service = service;
        _host = host;
        _logger = logger;

        InitializeComponent();
        ClipHopperPeersList.ItemsSource = _peers;

        LoadFromSettings();
        _savedSignature = CaptureUiSignature();

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += (_, _) => RefreshClipHopperStatus();

        Loaded += (_, _) =>
        {
            _timer.Start();
            RefreshClipHopperStatus();
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    public bool IsDirty => !_saving
        && !string.Equals(CaptureUiSignature(), _savedSignature, StringComparison.Ordinal);

    public bool RequiresHostReload => false;

    private string CaptureUiSignature()
        => string.Join("\u0001",
            ClipHopperAutoSyncToggle.IsChecked == true,
            ClipHopperSyncImagesToggle.IsChecked == true,
            ClipHopperDirBox.Text ?? string.Empty,
            ClipHopperMaxSizeBox.Text ?? string.Empty);

    private void LoadFromSettings()
    {
        var s = _service.Settings;
        ClipHopperAutoSyncToggle.IsChecked = s.Sync.AutoSync;
        ClipHopperSyncImagesToggle.IsChecked = s.Sync.SyncImages;
        ClipHopperDirBox.Text = s.Files.ReceiveDir;
        ClipHopperMaxSizeBox.Text =
            Math.Max(1, (int)Math.Ceiling(s.Files.MaxFileSize / 1024.0 / 1024.0)).ToString();
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return;

        if (!int.TryParse(ClipHopperMaxSizeBox.Text?.Trim(), out var maxMb) || maxMb < 1 || maxMb > 2048)
        {
            SetStatus("单文件上限需为 1–2048 的整数（MB）。", error: true);
            ClipHopperMaxSizeBox.Focus();
            ClipHopperMaxSizeBox.SelectAll();
            return;
        }

        _saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            var s = _service.Settings;
            var updated = s with
            {
                // Enabled 由宿主插件开关管理；这里保持原值，避免停用时保存设置意外启动服务。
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

            await _service.ApplySettingsAsync(updated);
            _savedSignature = CaptureUiSignature();
            _logger.Info("[cliphopper.plugin] 蓝牙剪贴板设置已保存。");
            SetStatus($"已保存 {DateTime.Now:HH:mm}", error: false);
            RefreshClipHopperStatus();
        }
        catch (Exception ex)
        {
            _logger.Error("[cliphopper.plugin] 保存蓝牙剪贴板设置失败。", ex);
            SetStatus($"保存失败：{ex.Message}", error: true);
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
        }
    }

    private void SetStatus(string message, bool error)
    {
        StatusText.Text = message;
        StatusText.Foreground =
            (TryFindResource(error ? "DangerBrush" : "SuccessBrush") as Brush) ?? Brushes.Gray;
    }

    // ── 蓝牙剪贴板 page ───────────────────────────────────────────────────────

    private void RefreshClipHopperStatus()
    {
        ClipHopperStatus? status;
        try
        {
            status = _service.GetStatus();
        }
        catch
        {
            return;
        }
        if (status is null) return;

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
                    : "AccentBrush") as Brush)
            ?? Brushes.Gray;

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
        var pending = _service.GetPendingPairings();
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
        var peers = _service.Settings.TrustedPeers;
        // Runs every second: only rebuild the list when its contents actually changed,
        // otherwise the ItemsControl re-selects and flickers under the mouse.
        var signature = string.Join("\n", peers.Select(p => $"{p.DeviceId}\u0001{p.DeviceName}"));
        if (signature != _peersSignature)
        {
            _peersSignature = signature;
            _peers.Clear();
            foreach (var peer in peers)
            {
                _peers.Add(new ClipHopperPeerRow(peer.DeviceName, peer.DeviceId));
            }
        }

        ClipHopperNoPeersText.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClipHopperRefreshClick(object sender, RoutedEventArgs e)
        => RefreshClipHopperStatus();

    private void OnClipHopperBrowseDirClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择蓝牙接收目录",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            ClipHopperDirBox.Text = dialog.FolderName;
        }
    }

    private void OnClipHopperOpenDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = _service.ResolvedReceiveDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus($"打开接收目录失败：{ex.Message}", error: true);
        }
    }

    private void OnClipHopperTrustClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || !Guid.TryParse(id, out var requestId))
        {
            return;
        }
        _service.TrustPairing(requestId, trust: true);
        SetStatus("已信任该设备，正在建立连接…", error: false);
        RefreshClipHopperStatus();
    }

    private void OnClipHopperRejectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || !Guid.TryParse(id, out var requestId))
        {
            return;
        }
        _service.TrustPairing(requestId, trust: false);
        SetStatus("已拒绝该配对请求。", error: false);
        RefreshClipHopperStatus();
    }

    private void OnClipHopperForgetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string deviceId })
        {
            return;
        }

        var deviceName = _peers.FirstOrDefault(p => p.Id == deviceId)?.Name ?? deviceId;
        var owner = Window.GetWindow(this);
        var message = $"忘记设备「{deviceName}」后，需要重新配对才能继续同步。要继续吗？";
        var answer = owner is null
            ? MessageBox.Show(message, "忘记设备", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(owner, message, "忘记设备", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _service.ForgetPeer(deviceId);
        SetStatus("已忘记该设备。", error: false);
        RefreshClipHopperStatus();
    }
}
