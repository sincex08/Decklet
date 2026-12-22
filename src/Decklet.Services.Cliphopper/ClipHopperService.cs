using System.Collections.Concurrent;
using System.IO;
using System.Text;
using Decklet.Contracts;
using Decklet.Services.Cliphopper.Clipboard;
using Decklet.Services.Cliphopper.Transport;

namespace Decklet.Services.Cliphopper;

/// <summary>会话状态（设置页显示）。</summary>
public enum ClipHopperState
{
    Disabled,
    Starting,
    Listening,
    PairingPending,
    Connected,
    Failed,
}

/// <summary>只读状态快照。</summary>
public sealed record ClipHopperStatus(
    ClipHopperState State,
    string PeerName,
    string PeerId,
    bool IsIncoming,
    double ThroughputKbps,
    int PendingFiles,
    string LocalDeviceId,
    string? LastError);

/// <summary>
/// 蓝牙剪贴板常驻服务（设计文档 §5）：
/// 双角色 RFCOMM（或 TCP 回环调试），HELLO/配对握手，文本自动同步，文件发送队列与接收。
/// 全部通知经 notify 回调（App 映射为托盘气泡）。
/// </summary>
public sealed class ClipHopperService : IDeckletBackgroundService, IDisposable
{
    private readonly string _dataDirectory;
    private readonly IDeckletLogger _logger;
    private readonly Action<string, string>? _notify;
    private readonly object _gate = new();

    private ClipHopperSettings _settings;
    private ClipboardService? _clipboard;
    private ITransport? _transport;
    private CancellationTokenSource? _stoppingCts;
    private volatile ConnectionSession? _session;
    private readonly ConcurrentDictionary<Guid, ConnectionSession> _pendingPairings = new();
    private readonly ConcurrentDictionary<Guid, (string DeviceName, string ConfirmCode)> _pendingPairingInfos = new();
    private readonly ConcurrentQueue<SendItem> _sendQueue = new();
    private Task? _sendPump;
    private volatile bool _running;
    private ClipHopperState _state = ClipHopperState.Disabled;
    private string? _lastError;
    private string _localDeviceId = string.Empty;
    private string _localDeviceName = string.Empty;
    private readonly ProgressTracker _sendTracker = new();
    private readonly ProgressTracker _receiveTracker = new();
    private readonly DateTime _startedAt = DateTime.Now;

    /// <summary>发送队列条目：普通文件走 Path，剪贴板图片走 ImageBytes（内存）。</summary>
    private sealed record SendItem(string? Path, byte[]? ImageBytes, string FileName, long Size);

    /// <summary>状态变化（设置页刷新）。</summary>
    public event EventHandler? StatusChanged;

    /// <summary>收到配对请求（设置页显示确认码；requestId 用于 TrustPairing）。</summary>
    public event EventHandler<PairingPending>? PairingRequested;

    /// <summary>收到文件（含路径与大小）。</summary>
    public event EventHandler<(string Path, long Size)>? FileReceived;

    public ClipHopperService(string dataDirectory, IDeckletLogger logger, Action<string, string>? notify = null)
    {
        _dataDirectory = dataDirectory;
        _logger = logger;
        _notify = notify;
        _settings = ClipHopperSettingsStore.Load(dataDirectory);
    }

    public ClipHopperSettings Settings => _settings;

    /// <summary>服务是否处于运行中（含通过设置页启用的情形，供宿主退出时决定是否需要异步停止）。</summary>
    public bool IsRunning => _running;

    // ---------------- 生命周期 ----------------

    public async Task StartAsync(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _state = ClipHopperState.Starting;
            _lastError = null;
        }
        RaiseStatusChanged();

        try
        {
            await ResolveLocalIdentityAsync().ConfigureAwait(false);

            var snapshot = _settings.Snapshot();

            _clipboard = new ClipboardService
            {
                IgnoreRemoteForMs = snapshot.IgnoreRemoteForMs,
            };
            _clipboard.TextCopied += OnLocalTextCopied;
            _clipboard.ImageCopied += OnLocalImageCopied;
            _clipboard.Start();
            if (!_clipboard.IsRunning)
            {
                // Without the listener the link works but nothing the user copies is
                // ever sent — say so instead of failing silently.
                _logger.Warn("[decklet.cliphopper] 剪贴板监听窗口创建失败：本机复制的内容不会被同步。");
            }

            await StartTransportAsync(snapshot).ConfigureAwait(false);

            SetState(ClipHopperState.Listening);
            _logger.Info($"[decklet.cliphopper] 服务已启动（本机标识 {_localDeviceId}，传输 {_settings.Debug.Transport}）。");
        }
        catch (Exception ex)
        {
            // Roll back the half-started pieces: otherwise the clipboard listener keeps
            // running (and forwarding copies) while the UI says "连接失败", and
            // OnTransportConnected still accepts links because _running stayed true.
            await TearDownFailedStartAsync().ConfigureAwait(false);

            lock (_gate)
            {
                _state = ClipHopperState.Failed;
                _lastError = ex.Message;
            }
            _logger.Error($"[decklet.cliphopper] 启动失败：{ex}");
            _notify?.Invoke("蓝牙剪贴板启动失败", ex.Message);
            RaiseStatusChanged();
        }
    }

    private async Task TearDownFailedStartAsync()
    {
        lock (_gate)
        {
            _running = false;
        }

        try
        {
            _stoppingCts?.Cancel();
        }
        catch
        {
            // 取消失败可忽略
        }

        await StopTransportAsync().ConfigureAwait(false);

        if (_clipboard is not null)
        {
            _clipboard.TextCopied -= OnLocalTextCopied;
            _clipboard.ImageCopied -= OnLocalImageCopied;
            _clipboard.Dispose();
            _clipboard = null;
        }
    }

    public async Task StopAsync()
    {
        ConnectionSession? session;
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }
            _running = false;
            session = _session;
            _session = null;
            _state = ClipHopperState.Disabled;
        }
        RaiseStatusChanged();

        try
        {
            _stoppingCts?.Cancel();
        }
        catch
        {
            // 取消失败可忽略
        }

        DisposePendingPairings();
        session?.Dispose();
        DrainSendQueue("服务已停止");
        await StopTransportAsync().ConfigureAwait(false);

        if (_clipboard is not null)
        {
            _clipboard.TextCopied -= OnLocalTextCopied;
            _clipboard.ImageCopied -= OnLocalImageCopied;
            _clipboard.Dispose();
            _clipboard = null;
        }
        _pendingPairings.Clear();
        _pendingPairingInfos.Clear();
        _logger.Info("[decklet.cliphopper] 服务已停止。");
    }

    public void Dispose()
    {
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Dispose 期间不再抛出
        }
    }

    // ---------------- 传输与会话 ----------------

    private async Task ResolveLocalIdentityAsync()
    {
        _localDeviceName = Environment.MachineName;
        if (string.Equals(_settings.Debug.Transport, "rfcomm", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var adapter = await Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
                if (adapter is not null)
                {
                    _localDeviceId = BluetoothAddressUtil.FromUlong(adapter.BluetoothAddress);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[decklet.cliphopper] 读取本机蓝牙地址失败：{ex.Message}");
            }
        }
        // Two ends of the loopback must not share one identity, or HELLO is rejected as
        // a self-connection on both sides and the TCP debug mode never establishes.
        _localDeviceId = $"TCP-{_localDeviceName}-{Environment.ProcessId}";
    }

    private void DisposePendingPairings()
    {
        // A pending session owns a socket, a read loop and a keepalive timer; dropping
        // the dictionary entries alone leaves all of that alive until the peer times out.
        foreach (var kv in _pendingPairings)
        {
            if (_pendingPairings.TryRemove(kv.Key, out var session))
            {
                _pendingPairingInfos.TryRemove(kv.Key, out _);
                session.Dispose();
            }
        }

        _pendingPairingInfos.Clear();
    }

    private async Task StartTransportAsync(ClipHopperSettingsSnapshot snapshot)
    {
        ITransport transport;
        if (string.Equals(snapshot.DebugTransport, "tcp", StringComparison.OrdinalIgnoreCase))
        {
            transport = new TcpLoopbackTransport(snapshot.TcpPort, snapshot.ReconnectMaxDelaySec, m => _logger.Info(m));
        }
        else
        {
            transport = new RfcommTransport(snapshot.ServiceUuid, snapshot.ReconnectMaxDelaySec, m => _logger.Info(m));
        }
        transport.Connected += OnTransportConnected;
        _transport = transport;
        await transport.StartAsync(_stoppingCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StopTransportAsync()
    {
        var transport = _transport;
        _transport = null;
        if (transport is not null)
        {
            transport.Connected -= OnTransportConnected;
            try
            {
                await transport.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error($"[decklet.cliphopper] 传输停止异常：{ex.Message}");
            }
            transport.Dispose();
        }
    }

    private void OnTransportConnected(object? sender, TransportConnection connection)
    {
        if (!_running)
        {
            connection.OnClosed = null;
            try
            {
                connection.Stream.Dispose();
            }
            catch
            {
                // 清理忽略
            }
            return;
        }

        var snapshot = _settings.Snapshot();
        var callbacks = new SessionCallbacks(
            OnPairingNeeded: (session, pending) => OnPairingNeeded(session, pending),
            OnEstablished: session => OnSessionEstablished(session),
            OnTextReceived: (session, text) => OnRemoteText(session, text),
            OnFileReceived: (session, path, size) => OnFileReceiveCompleted(path, size),
            OnFileProgress: (session, fileName, done, total) => RecordReceiveProgress(done, total),
            OnFileFailed: (session, fileName, reason) =>
            {
                _logger.Error($"[decklet.cliphopper] 文件失败：{fileName} — {reason}");
                _notify?.Invoke("文件传输失败", $"{fileName}：{reason}");
            },
            OnDisconnected: (session, reason) => OnSessionDisconnected(session, reason),
            OnError: (session, code, message) =>
            {
                _logger.Error($"[decklet.cliphopper] 对端错误 {code}：{message}");
                _notify?.Invoke("剪贴板同步提示", message);
            },
            OnClipboardImageReceived: (session, png) => OnRemoteClipboardImage(session, png));

        var session = new ConnectionSession(
            connection, _localDeviceId, _localDeviceName, AppVersion, snapshot, callbacks, m => _logger.Info(m));

        _ = Task.Run(session.RunAsync);
    }

    private void OnPairingNeeded(ConnectionSession session, PairingPending pending)
    {
        _pendingPairings[pending.RequestId] = session;
        _pendingPairingInfos[pending.RequestId] = (pending.DeviceName, pending.ConfirmCode);
        lock (_gate)
        {
            // A second device asking while we are already connected must not relabel
            // the live link as "等待配对确认".
            if (_session is null)
            {
                _state = ClipHopperState.PairingPending;
            }
        }
        RaiseStatusChanged();
        _notify?.Invoke("收到配对请求", $"{pending.DeviceName} 请求连接，确认码 {pending.ConfirmCode}。点击此通知打开设置确认（30 秒内）。");
        PairingRequested?.Invoke(this, pending);
    }

    private void OnSessionEstablished(ConnectionSession session)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_session, session))
            {
                return;
            }
            if (_session is null)
            {
                RemovePendingPairing(session);
                _session = session;
                _state = ClipHopperState.Connected;
                RaiseStatusChanged();
            }
            else
            {
                // 重复链路收敛（设计文档 §9）：保留满足方向规则的那一条。
                // 规则：theirId < myId → 保入站；theirId > myId → 保出站。两侧独立计算结果一致。
                var existing = _session;
                bool keepExisting = ShouldKeep(existing);
                bool keepNew = ShouldKeep(session);
                if (keepNew && !keepExisting)
                {
                    RemovePendingPairing(existing);
                    _session = session;
                    RaiseStatusChanged();
                    existing.Dispose(); // 旧链路让位
                }
                else
                {
                    RemovePendingPairing(session);
                    session.Dispose(); // 新链路是重复的
                    return;
                }
            }
        }

        // 恢复因断连而滞留的发送队列
        var pump = _sendPump;
        if (pump is null || pump.IsCompleted)
        {
            if (!_sendQueue.IsEmpty)
            {
                StartSendPump();
            }
        }
    }

    private bool ShouldKeep(ConnectionSession session)
    {
        int cmp = string.CompareOrdinal(session.PeerDeviceId ?? "", _localDeviceId);
        return session.IsIncoming == (cmp < 0);
    }

    private void RemovePendingPairing(ConnectionSession session)
    {
        foreach (var kv in _pendingPairings)
        {
            if (ReferenceEquals(kv.Value, session))
            {
                _pendingPairings.TryRemove(kv.Key, out _);
                _pendingPairingInfos.TryRemove(kv.Key, out _);
            }
        }
    }

    private void OnSessionDisconnected(ConnectionSession session, string reason)
    {
        RemovePendingPairing(session);
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = ReferenceEquals(_session, session);
            if (wasCurrent)
            {
                _session = null;
                _state = _running ? ClipHopperState.Listening : ClipHopperState.Disabled;
                RaiseStatusChanged();
            }
            else if (_session is null && _pendingPairings.IsEmpty
                     && _state == ClipHopperState.PairingPending && _running)
            {
                // The pairing that put us in PairingPending timed out: go back to
                // Listening instead of showing a pairing card with nothing to confirm.
                _state = ClipHopperState.Listening;
                RaiseStatusChanged();
            }
        }
        _logger.Info($"[decklet.cliphopper] 会话断开（{session.PeerDeviceName ?? "?"}）：{reason}");
        if (wasCurrent)
        {
            // Only the live link owns the queue; a duplicate/pending session closing
            // must not cancel files still waiting on the established one.
            DrainSendQueue("与对端的连接已断开");
        }
    }

    private void SetState(ClipHopperState state)
    {
        lock (_gate)
        {
            _state = state;
        }
        RaiseStatusChanged();
    }

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 订阅方异常不影响服务
        }
    }

    // ---------------- 文本同步 ----------------

    private void OnLocalTextCopied(string text)
    {
        if (!_settings.Sync.AutoSync || !_running)
        {
            return;
        }
        // The receiver measures UTF-8 bytes; measuring UTF-16 chars here let a large CJK
        // copy pass locally and be rejected remotely as "too-large".
        if (Encoding.UTF8.GetByteCount(text) > _settings.Sync.MaxTextLength)
        {
            return; // 超长文本静默跳过（避免复制大段内容时刷错误）
        }
        var session = _session;
        if (session is null || !session.IsEstablished)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await session.SendTextAsync(text).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error($"[decklet.cliphopper] 文本发送失败：{ex.Message}");
            }
        });
    }

    private void OnRemoteText(ConnectionSession session, string text)
    {
        _clipboard?.WriteRemote(text);
        _logger.Info($"[decklet.cliphopper] 已接收远端文本（{text.Length} 字符）并写入剪贴板。");
    }

    // ---------------- 图片同步 ----------------

    private void OnLocalImageCopied(byte[] png, int width, int height)
    {
        if (!_settings.Sync.AutoSync || !_settings.Sync.SyncImages || !_running)
        {
            return;
        }
        if (png.Length > _settings.Sync.MaxImageLength)
        {
            // 与文本不同：单次事件，提示一次不会刷屏，让用户知道为什么没同步。
            _notify?.Invoke("图片未同步",
                $"图片（{png.Length / 1024.0:F0} KB）超过图片同步上限 {_settings.Sync.MaxImageLength / 1024 / 1024} MB。");
            return;
        }
        var session = _session;
        if (session is null || !session.IsEstablished)
        {
            return;
        }
        var fileName = $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.png";
        _sendQueue.Enqueue(new SendItem(null, png, fileName, png.Length));
        _logger.Info($"[decklet.cliphopper] 本机复制图片（{width}×{height}，{png.Length} 字节），入队发送。");
        StartSendPump();
    }

    private void OnRemoteClipboardImage(ConnectionSession session, byte[] png)
    {
        _receiveTracker.OnProgress(png.Length, png.Length); // 完成也计入流量
        _clipboard?.WriteRemoteImage(png);
        _logger.Info($"[decklet.cliphopper] 已接收远端图片（{png.Length} 字节）并写入剪贴板。");
        _notify?.Invoke("已接收远端图片", $"{png.Length / 1024.0:F0} KB，已写入本机剪贴板。");
    }

    // ---------------- 配对裁决 ----------------

    public void TrustPairing(Guid requestId, bool trust)
    {
        if (_pendingPairings.TryRemove(requestId, out var session))
        {
            _pendingPairingInfos.TryRemove(requestId, out _);
            if (trust && session.PeerDeviceId is { Length: > 0 } peerId)
            {
                // Persist NOW: the session flag alone is lost with the link, and the next
                // connection would demand the 6-digit code again. This is also what keeps
                // the settings page's "已信任设备" list (and ForgetPeer) meaningful.
                lock (_gate)
                {
                    if (!_settings.TrustedPeers.Any(p => string.Equals(p.DeviceId, peerId, StringComparison.OrdinalIgnoreCase)))
                    {
                        _settings.TrustedPeers.Add(new TrustedPeer(peerId, session.PeerDeviceName ?? "", DateTime.Now));
                        ClipHopperSettingsStore.Save(_dataDirectory, _settings);
                    }
                }
            }

            session.ResolvePairing(trust);
        }
    }

    /// <summary>当前待裁决的配对请求快照（设置页展示确认码用）。</summary>
    public IReadOnlyList<(Guid RequestId, string DeviceName, string ConfirmCode)> GetPendingPairings()
        => _pendingPairingInfos.Select(kv => (kv.Key, kv.Value.DeviceName, kv.Value.ConfirmCode)).ToList();

    /// <summary>忘记一台已信任设备。</summary>
    public void ForgetPeer(string deviceId)
    {
        lock (_gate)
        {
            _settings.TrustedPeers.RemoveAll(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            ClipHopperSettingsStore.Save(_dataDirectory, _settings);
        }
        RaiseStatusChanged();
    }

    // ---------------- 文件发送 ----------------

    /// <summary>把文件加入发送队列；未建立连接时返回 false 并携带原因。</summary>
    public bool TryQueueFiles(IReadOnlyList<string> paths, out string error)
    {
        var session = _session;
        if (session is null || !session.IsEstablished)
        {
            error = "蓝牙剪贴板未连接设备。请先在设置中完成配对。";
            return false;
        }
        if (paths.Count == 0)
        {
            error = "未选择任何文件。";
            return false;
        }

        foreach (var path in paths)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                error = $"文件不存在：{path}";
                return false;
            }
            if (fi.Length > _settings.Files.MaxFileSize)
            {
                error = $"{fi.Name}（{fi.Length / 1024 / 1024.0:F1} MB）超过单文件上限 {_settings.Files.MaxFileSize / 1024 / 1024} MB。";
                return false;
            }
        }

        foreach (var path in paths)
        {
            var fi = new FileInfo(path);
            _sendQueue.Enqueue(new SendItem(path, null, fi.Name, fi.Length));
        }
        StartSendPump();
        error = string.Empty;
        return true;
    }

    private void StartSendPump()
    {
        lock (_gate)
        {
            if (_sendPump is { IsCompleted: false })
            {
                return;
            }
            _sendPump = Task.Run(SendPumpAsync);
        }
    }

    private async Task SendPumpAsync()
    {
        while (_sendQueue.TryDequeue(out var item))
        {
            var session = _session;
            if (session is null || !session.IsEstablished || !_running)
            {
                _sendQueue.Enqueue(item); // 放回，等待重连后继续
                return;
            }

            _notify?.Invoke("正在发送", $"{item.FileName}（{item.Size / 1024.0:F0} KB）");
            try
            {
                // Honour the stop token so a user-initiated stop surfaces as a quiet
                // cancel rather than an ObjectDisposedException "发送失败" balloon.
                var token = _stoppingCts?.Token ?? CancellationToken.None;
                if (item.ImageBytes is not null)
                {
                    await session.SendClipboardImageAsync(item.ImageBytes, item.FileName, (done, t) => RecordSendProgress(done, t), token).ConfigureAwait(false);
                    _notify?.Invoke("图片已发送", item.FileName);
                }
                else
                {
                    await session.SendFileAsync(item.Path!, (done, t) => RecordSendProgress(done, t), token).ConfigureAwait(false);
                    _notify?.Invoke("文件已发送", item.FileName);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Error($"[decklet.cliphopper] 发送失败 {item.FileName}：{ex.Message}");
                _notify?.Invoke("文件发送失败", $"{item.FileName}：{ex.Message}");
            }
        }
    }

    private void DrainSendQueue(string reason)
    {
        // 断连时清空滞留队列并提示（设计：未连接时提示，不做离线缓存）
        int drained = 0;
        while (_sendQueue.TryDequeue(out _))
        {
            drained++;
        }
        if (drained > 0)
        {
            _notify?.Invoke("文件发送中止", $"连接断开，{drained} 个待发送内容已取消（{reason}）。");
        }
    }

    private void RecordReceiveProgress(long done, long total) => _receiveTracker.OnProgress(done, total);

    private void OnFileReceiveCompleted(string path, long size)
    {
        _receiveTracker.OnProgress(size, size); // 完成事件也计入流量
        _notify?.Invoke("文件已接收", $"{Path.GetFileName(path)}（{size / 1024.0:F0} KB）→ {path}");
        try
        {
            FileReceived?.Invoke(this, (path, size));
        }
        catch
        {
            // 订阅方异常不影响服务
        }
    }

    // ---------------- 状态与设置 ----------------

    public ClipHopperStatus GetStatus()
    {
        lock (_gate)
        {
            var session = _session;
            return new ClipHopperStatus(
                _state,
                session?.PeerDeviceName ?? string.Empty,
                session?.PeerDeviceId ?? string.Empty,
                session?.IsIncoming ?? false,
                ComputeThroughputKbps(),
                _sendQueue.Count,
                _localDeviceId,
                _lastError);
        }
    }

    /// <summary>发送进度回调（发送泵使用）。</summary>
    private void RecordSendProgress(long done, long total) => _sendTracker.OnProgress(done, total);

    /// <summary>滚动 5 秒窗口的传输速率统计（发送 + 接收合计）。</summary>
    private sealed class ProgressTracker
    {
        private readonly Queue<(long tick, long bytes)> _samples = new();
        private long _lastDone;
        private double _lastKbps;

        public void OnProgress(long done, long total)
        {
            lock (_samples)
            {
                long now = Environment.TickCount64;
                long delta = done - _lastDone;
                if (delta < 0)
                {
                    delta = 0; // 新文件从头计数
                }
                if (total > 0 && done >= total)
                {
                    _lastDone = 0; // 文件完成，复位
                }
                else
                {
                    _lastDone = done;
                }

                long cumulative = (_samples.Count > 0 ? _samples.Last().bytes : 0) + delta;
                _samples.Enqueue((now, cumulative));
                while (_samples.Count > 0 && now - _samples.Peek().tick > 5000)
                {
                    _samples.Dequeue();
                }
                if (_samples.Count >= 2)
                {
                    var first = _samples.Peek();
                    var last = _samples.Last();
                    long deltaBytes = last.bytes - first.bytes;
                    long deltaMs = Math.Max(1, last.tick - first.tick);
                    _lastKbps = deltaBytes * 1000.0 / deltaMs / 1024.0;
                }
            }
        }

        public double CurrentKbps()
        {
            lock (_samples)
            {
                if (_samples.Count == 0 || Environment.TickCount64 - _samples.Last().tick > 5000)
                {
                    return 0;
                }
                return _lastKbps;
            }
        }
    }

    private double ComputeThroughputKbps() =>
        _sendTracker.CurrentKbps() + _receiveTracker.CurrentKbps();

    /// <summary>接收目录（展开环境变量后）。</summary>
    public string ResolvedReceiveDir => global::Decklet.Services.Cliphopper.Files.FileReceiver.ResolveReceiveDir(_settings.Files.ReceiveDir);

    /// <summary>设置页 / 集成方更新配置：立即保存并按差异热更新（启停 / 传输参数）。</summary>
    public async Task ApplySettingsAsync(ClipHopperSettings updated)
    {
        bool enabledChanged;
        bool transportChanged;
        lock (_gate)
        {
            enabledChanged = updated.Enabled != _settings.Enabled;
            transportChanged =
                !string.Equals(updated.Debug.Transport, _settings.Debug.Transport, StringComparison.OrdinalIgnoreCase)
                || updated.Debug.TcpPort != _settings.Debug.TcpPort
                || !string.Equals(updated.Transport.ServiceUuid, _settings.Transport.ServiceUuid, StringComparison.OrdinalIgnoreCase)
                || updated.Transport.ReconnectMaxDelaySec != _settings.Transport.ReconnectMaxDelaySec;
            _settings = updated;
            ClipHopperSettingsStore.Save(_dataDirectory, updated);
        }
        RaiseStatusChanged();

        if (enabledChanged)
        {
            if (updated.Enabled)
            {
                if (!_running)
                {
                    await StartAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            else
            {
                await StopAsync().ConfigureAwait(false);
            }
            return;
        }

        if (_running && transportChanged)
        {
            // 重启传输层（现有会话继续用旧链路；参数只对新会话生效）
            var session = _session;
            DisposePendingPairings();
            session?.Dispose();
            await StopTransportAsync().ConfigureAwait(false);
            try
            {
                await StartTransportAsync(_settings.Snapshot()).ConfigureAwait(false);
                SetState(ClipHopperState.Listening);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _state = ClipHopperState.Failed;
                    _lastError = ex.Message;
                }
                RaiseStatusChanged();
            }
        }

        if (_clipboard is not null)
        {
            _clipboard.IgnoreRemoteForMs = updated.Sync.IgnoreRemoteForMs;
        }
    }

    public string AppVersion { get; set; } = "1.0.0";
}
