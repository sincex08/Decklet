using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using Decklet.Services.Cliphopper.Files;
using Decklet.Services.Cliphopper.Protocol;
using Decklet.Services.Cliphopper.Transport;

namespace Decklet.Services.Cliphopper;

/// <summary>待用户裁决的配对请求。</summary>
public sealed record PairingPending(Guid RequestId, string DeviceId, string DeviceName, string ConfirmCode);

/// <summary>会话回调集合（服务注入）。</summary>
public sealed record SessionCallbacks(
    Action<ConnectionSession, PairingPending> OnPairingNeeded,
    Action<ConnectionSession> OnEstablished,
    Action<ConnectionSession, string> OnTextReceived,
    Action<ConnectionSession, string, long> OnFileReceived,                       // finalPath, size
    Action<ConnectionSession, string, long, long> OnFileProgress,                 // fileName, done, total
    Action<ConnectionSession, string, string> OnFileFailed,                       // fileName, reason
    Action<ConnectionSession, string> OnDisconnected,                             // reason
    Action<ConnectionSession, string, string> OnError,                            // code, message
    Action<ConnectionSession, byte[]>? OnClipboardImageReceived = null);          // pngBytes（剪贴板图片接收完成）

/// <summary>
/// 一条已建立（原始流）链路上的协议会话（设计文档 §7）：
/// HELLO 互换 → 信任判定（已信任直接 AUTH_CONFIRM；否则 30s 配对裁决）→ Established 后
/// TEXT / 文件帧全双工复用，PING/PONG 保活。
/// </summary>
public sealed class ConnectionSession : ISessionChannel, IDisposable
{
    private const int HelloSendTimeoutMs = 10_000;

    private readonly Stream _stream;
    private readonly string _ownDeviceId;
    private readonly string _ownDeviceName;
    private readonly string _ownAppVersion;
    private readonly ClipHopperSettingsSnapshot _config;
    private readonly SessionCallbacks _callbacks;
    private readonly Action<string> _log;
    private readonly string _ownNonce = Handshake.NewNonce();

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<(int fileId, int chunkIndex), TaskCompletionSource> _ackWaiters = new();
    private readonly object _handshakeGate = new();

    private FileReceiver? _receiver;
    private Timer? _keepaliveTimer;
    private Timer? _pairingTimer;
    private long _lastReceiveTicks = Environment.TickCount64;
    // 0 = open, 1 = closed. Set with Interlocked in Close(): a broken radio makes the
    // read loop and a write fail concurrently, and a bool check-then-act let Close()
    // run twice, firing OnClosed twice and under-counting the transport's link counter.
    private int _closed;
    private bool IsClosed => Volatile.Read(ref _closed) != 0;
    private bool _helloReceived;
    private bool _remoteTrustConfirmed;
    private bool _localTrustConfirmed;
    private bool _established;
    private PairingPending? _pendingPairing;
    private int _nextFileId;

    public ConnectionSession(
        TransportConnection connection,
        string ownDeviceId,
        string ownDeviceName,
        string ownAppVersion,
        ClipHopperSettingsSnapshot config,
        SessionCallbacks callbacks,
        Action<string> log)
    {
        Connection = connection;
        _stream = connection.Stream;
        _ownDeviceId = ownDeviceId;
        _ownDeviceName = ownDeviceName;
        _ownAppVersion = ownAppVersion;
        _config = config;
        _callbacks = callbacks;
        _log = log;
        _receiver = new FileReceiver(this, log);
        _receiver.FileProgress += (name, done, total) => _callbacks.OnFileProgress(this, name, done, total);
        _receiver.FileReceived += (path, size) => _callbacks.OnFileReceived(this, path, size);
        _receiver.ClipboardImageReceived += png => _callbacks.OnClipboardImageReceived?.Invoke(this, png);
    }

    public TransportConnection Connection { get; }

    public string? PeerDeviceId { get; private set; }
    public string? PeerDeviceName { get; private set; }
    public bool IsIncoming => Connection.IsIncoming;
    public bool IsEstablished => _established;

    ClipHopperSettingsSnapshot ISessionChannel.Config => _config;

    void ISessionChannel.Log(string message) => _log(message);

    // ---------------- 生命周期 ----------------

    /// <summary>发送 HELLO 并进入读循环；返回的 Task 在会话关闭时完成。</summary>
    public async Task RunAsync()
    {
        try
        {
            var hello = new Handshake.HelloPayload(_ownAppVersion, _ownDeviceName, _ownDeviceId, _ownNonce);
            // A stalled radio can park the HELLO write forever; bound it so the session
            // fails fast and the transport gets its OnClosed.
            using var helloCts = new CancellationTokenSource(HelloSendTimeoutMs);
            await WriteFrameAsync(new Frame(MessageType.Hello, Encoding.UTF8.GetBytes(Handshake.SerializeHello(hello))), helloCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Close($"HELLO 发送失败：{ex.Message}");
            return;
        }

        StartKeepalive();

        while (!IsClosed)
        {
            Frame? frame;
            try
            {
                frame = await Frame.ReadFromAsync(_stream, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Close("读取超时");
                break;
            }
            catch (Exception ex)
            {
                if (!IsClosed)
                {
                    Close($"链路读取失败：{ex.Message}");
                }
                break;
            }

            if (frame is null)
            {
                Close("对端关闭了链路");
                break;
            }

            Volatile.Write(ref _lastReceiveTicks, Environment.TickCount64);
            try
            {
                await HandleFrameAsync(frame).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"[decklet.cliphopper] 处理 {MessageType.Name(frame.Type)} 帧异常：{ex.Message}");
            }
        }
    }

    private void StartKeepalive()
    {
        int keepaliveMs = Math.Max(3, _config.KeepaliveSec) * 1000;
        _keepaliveTimer = new Timer(
            _ =>
            {
                if (IsClosed)
                {
                    return;
                }
                long idle = Environment.TickCount64 - Volatile.Read(ref _lastReceiveTicks);
                if (idle > keepaliveMs * 3)
                {
                    Close("保活超时（对端无响应）");
                    return;
                }
                if (idle >= keepaliveMs)
                {
                    _ = SafeSendAsync(new Frame(MessageType.Ping, Array.Empty<byte>()));
                }
            },
            null, keepaliveMs, keepaliveMs);
    }

    private async Task SafeSendAsync(Frame frame)
    {
        try
        {
            await WriteFrameAsync(frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            Close("发送失败，链路已损坏");
        }
    }

    // ---------------- 帧处理 ----------------

    private async Task HandleFrameAsync(Frame frame)
    {
        switch (frame.Type)
        {
            case MessageType.Hello:
                await HandleHelloAsync(frame.Payload).ConfigureAwait(false);
                break;

            case MessageType.AuthConfirm:
                HandleAuthConfirm(frame.Payload);
                break;

            case MessageType.Text:
                await HandleTextAsync(frame.Payload).ConfigureAwait(false);
                break;

            case MessageType.FileMeta:
            case MessageType.FileChunk:
            case MessageType.FileDone:
                // Inbound RFCOMM accepts any device; until the user has confirmed the
                // pairing code the peer must not be able to create files on disk.
                if (!_established)
                {
                    _log($"[decklet.cliphopper] 收到未信任对端的 {MessageType.Name(frame.Type)} 帧，已拒绝并断开。");
                    Close("配对完成前收到文件数据");
                    return;
                }

                switch (frame.Type)
                {
                    case MessageType.FileMeta:
                        var meta = PayloadJson.Deserialize<FileMetaPayload>(frame.Payload);
                        if (meta is null)
                        {
                            _log("[decklet.cliphopper] FILE_META 解析失败，已忽略。");
                            break;
                        }
                        if (_receiver is not null)
                        {
                            await _receiver.HandleMetaAsync(meta).ConfigureAwait(false);
                        }
                        break;

                    case MessageType.FileChunk:
                        await HandleFileChunk(frame.Payload).ConfigureAwait(false);
                        break;

                    default:
                        var done = PayloadJson.Deserialize<DonePayload>(frame.Payload);
                        if (done is not null && _receiver is not null)
                        {
                            await _receiver.HandleDoneAsync(done).ConfigureAwait(false);
                        }
                        break;
                }

                break;

            case MessageType.FileAck:
                HandleAck(frame.Payload);
                break;

            case MessageType.FileReject:
                var reject = PayloadJson.Deserialize<RejectPayload>(frame.Payload);
                if (reject is not null)
                {
                    FailWaitersForFile(reject.fileId, $"对端拒收：{reject.reason}");
                    // We may be the receiver of that file (sender aborted mid-transfer).
                    _receiver?.AbortFile(reject.fileId);
                }
                break;

            case MessageType.Ping:
                await SafeSendAsync(new Frame(MessageType.Pong, Array.Empty<byte>())).ConfigureAwait(false);
                break;

            case MessageType.Pong:
                break; // lastReceive 已刷新

            case MessageType.Error:
                var error = PayloadJson.Deserialize<ErrorPayload>(frame.Payload);
                if (error is not null)
                {
                    if (string.Equals(error.code, ErrorCodes.HashMismatch, StringComparison.Ordinal))
                    {
                        FailWaitersForFile(-1, error.message); // 无法定位 fileId 时宽幅失败
                    }
                    _callbacks.OnError(this, error.code, error.message);
                }
                break;

            default:
                _log($"[decklet.cliphopper] 未识别的帧类型 0x{frame.Type:X2}，已忽略。");
                break;
        }
    }

    private async Task HandleHelloAsync(byte[] payload)
    {
        var hello = Handshake.DeserializeHello(payload);
        if (hello is null
            || string.IsNullOrWhiteSpace(hello.deviceId)
            || string.IsNullOrWhiteSpace(hello.deviceName)
            || string.IsNullOrWhiteSpace(hello.nonce)
            || hello.nonce.Length != Handshake.NonceLength * 2
            || !IsHexString(hello.nonce))
        {
            Close("HELLO 载荷无效");
            return;
        }

        lock (_handshakeGate)
        {
            if (_helloReceived)
            {
                return; // 重复 HELLO 忽略
            }
            _helloReceived = true;
            PeerDeviceId = hello.deviceId;
            PeerDeviceName = hello.deviceName;
        }

        if (string.Equals(hello.deviceId, _ownDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            Close("检测到自连接（deviceId 相同）");
            return;
        }

        if (_config.IsTrusted(hello.deviceId))
        {
            lock (_handshakeGate)
            {
                _localTrustConfirmed = true;
            }
            await SafeSendAsync(AuthFrame(true)).ConfigureAwait(false);
            TryEstablish();
        }
        else
        {
            // 未信任：进入 30s 配对裁决窗口
            var code = Handshake.ComputeConfirmCode(_ownNonce, hello.nonce);
            var pending = new PairingPending(Guid.NewGuid(), hello.deviceId, hello.deviceName, code);
            _pendingPairing = pending;
            _pairingTimer = new Timer(
                _ => ResolvePairing(false, timeout: true),
                null, Handshake.PairingTimeoutMs, Timeout.Infinite);
            _callbacks.OnPairingNeeded(this, pending);
        }
    }

    private void HandleAuthConfirm(byte[] payload)
    {
        var auth = Handshake.DeserializeAuth(payload);
        if (auth is null)
        {
            return;
        }
        if (auth.ok)
        {
            lock (_handshakeGate)
            {
                _remoteTrustConfirmed = true;
            }
            TryEstablish();
        }
        else
        {
            Close("对端拒绝配对或裁决超时");
        }
    }

    private async Task HandleTextAsync(byte[] payload)
    {
        if (!_established)
        {
            return; // 握手未完成前的文本一律丢弃
        }
        if (payload.Length > _config.MaxTextLength)
        {
            await SafeSendAsync(new Frame(MessageType.Error,
                Encoding.UTF8.GetBytes(PayloadJson.Serialize(
                    new ErrorPayload(ErrorCodes.TooLarge,
                        $"文本 {payload.Length} 字节超过上限 {_config.MaxTextLength} 字节，本次不同步。")))))
                .ConfigureAwait(false);
            return;
        }
        string text = Encoding.UTF8.GetString(payload);
        _callbacks.OnTextReceived(this, text);
    }

    private async Task HandleFileChunk(byte[] payload)
    {
        if (payload.Length < 8 || _receiver is null)
        {
            return;
        }
        int fileId = BitConverter.ToInt32(payload, 0);
        int chunkIndex = BitConverter.ToInt32(payload, 4);
        // 顺序 await：保证分片按序落盘，同时 ACK 在处理完本片后立即返回给发送端
        await _receiver.HandleChunkAsync(fileId, chunkIndex, payload.AsMemory(8)).ConfigureAwait(false);
    }

    private void HandleAck(byte[] payload)
    {
        var ack = PayloadJson.Deserialize<AckPayload>(payload);
        if (ack is null)
        {
            return;
        }
        if (_ackWaiters.TryRemove((ack.fileId, ack.chunkIndex), out var tcs))
        {
            tcs.TrySetResult();
        }
    }

    private void FailWaitersForFile(int fileId, string reason)
    {
        if (fileId >= 0)
        {
            foreach (var key in _ackWaiters.Keys.Where(k => k.fileId == fileId).ToList())
            {
                if (_ackWaiters.TryRemove(key, out var tcs))
                {
                    tcs.TrySetException(new IOException(reason));
                }
            }
        }
        else
        {
            foreach (var key in _ackWaiters.Keys.ToList())
            {
                if (_ackWaiters.TryRemove(key, out var tcs))
                {
                    tcs.TrySetException(new IOException(reason));
                }
            }
        }
    }

    // ---------------- 信任与建立 ----------------

    private static Frame AuthFrame(bool ok) =>
        new(MessageType.AuthConfirm, Encoding.UTF8.GetBytes(Handshake.SerializeAuth(new Handshake.AuthPayload(ok))));

    private void TryEstablish()
    {
        bool both;
        lock (_handshakeGate)
        {
            both = _helloReceived && _localTrustConfirmed && _remoteTrustConfirmed;
        }
        if (!both || _established)
        {
            return;
        }
        lock (_handshakeGate)
        {
            if (_established)
            {
                return;
            }
            _established = true;
        }
        CancelPairingTimer();
        _log($"[decklet.cliphopper] 会话建立：{_ownDeviceName} ⇄ {PeerDeviceName} [{PeerDeviceId}]（{(IsIncoming ? "入站" : "出站")}）");
        _callbacks.OnEstablished(this);
    }

    /// <summary>服务层把用户的信任/拒绝裁决传回会话。</summary>
    public void ResolvePairing(bool trust, bool timeout = false)
    {
        CancelPairingTimer();
        if (IsClosed || _established)
        {
            return;
        }
        if (trust)
        {
            lock (_handshakeGate)
            {
                _localTrustConfirmed = true;
            }
            _ = SafeSendAsync(AuthFrame(true));
            TryEstablish();
        }
        else
        {
            _ = RejectAndCloseAsync(timeout);
        }
    }

    /// <summary>
    /// Lets the AUTH_CONFIRM(false) frame actually leave before Close() tears the stream
    /// down; fire-and-forget + immediate Close usually never sent it, so the peer sat
    /// through its full 30 s pairing window.
    /// </summary>
    private async Task RejectAndCloseAsync(bool timeout)
    {
        try
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await WriteFrameAsync(AuthFrame(false), ct.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: the link may already be gone.
        }

        Close(timeout ? "配对超时（30 秒未裁决）" : "本端拒绝了配对");
    }

    private void CancelPairingTimer()
    {
        var timer = Interlocked.Exchange(ref _pairingTimer, null);
        timer?.Dispose();
    }

    // ---------------- ISessionChannel ----------------

    public async Task WriteFrameAsync(Frame frame, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await frame.WriteToAsync(_stream, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task WaitForAckAsync(int fileId, int chunkIndex, TimeSpan timeout, CancellationToken ct)
    {
        return WaitAckAsync(RegisterAckWait(fileId, chunkIndex, ct), fileId, chunkIndex, timeout, ct);
    }

    /// <summary>
    /// Registers the waiter BEFORE the chunk is written (see FileSender): on a fast link
    /// the read loop can handle the ACK before a post-write registration, dropping it and
    /// stalling the sender for the full timeout. Hand the result to
    /// <see cref="WaitAckAsync(AckWaiter, int, int, TimeSpan, CancellationToken)"/>.
    /// </summary>
    public AckWaiter RegisterAckWait(int fileId, int chunkIndex, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ackWaiters[(fileId, chunkIndex)] = tcs;
        var registration = ct.Register(() => _ackWaiters.TryRemove((fileId, chunkIndex), out _));
        return new AckWaiter(tcs.Task, registration);
    }

    public Task WaitAckAsync(AckWaiter waiter, int fileId, int chunkIndex, TimeSpan timeout, CancellationToken ct)
    {
        return waiter.Task.WaitAsync(timeout, ct).ContinueWith(t =>
        {
            waiter.Registration.Dispose();
            _ackWaiters.TryRemove((fileId, chunkIndex), out _);
            return t;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
    }

    // ---------------- 对外动作 ----------------

    public async Task SendTextAsync(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await WriteFrameAsync(new Frame(MessageType.Text, bytes), CancellationToken.None).ConfigureAwait(false);
    }

    public async Task SendFileAsync(string path, Action<long, long>? progress, CancellationToken ct)
    {
        int fileId = Interlocked.Increment(ref _nextFileId);
        await FileSender.SendFileAsync(this, fileId, path, progress, ct).ConfigureAwait(false);
    }

    /// <summary>发送剪贴板图片（内存字节）：复用文件分片协议，接收端写入剪贴板。</summary>
    public async Task SendClipboardImageAsync(byte[] imageBytes, string fileName, Action<long, long>? progress, CancellationToken ct)
    {
        int fileId = Interlocked.Increment(ref _nextFileId);
        await FileSender.SendImageAsync(this, fileId, imageBytes, fileName, progress, ct).ConfigureAwait(false);
    }

    // ---------------- 关闭 ----------------

    private void Close(string reason)
    {
        if (Interlocked.CompareExchange(ref _closed, 1, 0) != 0)
        {
            return;
        }
        CancelPairingTimer();
        var keepalive = Interlocked.Exchange(ref _keepaliveTimer, null);
        keepalive?.Dispose();

        try
        {
            _receiver?.AbortAll();
        }
        catch
        {
            // 清理忽略
        }

        foreach (var key in _ackWaiters.Keys.ToList())
        {
            if (_ackWaiters.TryRemove(key, out var tcs))
            {
                tcs.TrySetException(new IOException($"链路已关闭：{reason}"));
            }
        }

        try
        {
            _stream.Dispose();
        }
        catch
        {
            // 清理忽略
        }

        try
        {
            Connection.OnClosed?.Invoke();
        }
        catch
        {
            // 回调异常不传播
        }
        _log($"[decklet.cliphopper] 会话关闭：{PeerDeviceName ?? Connection.RemoteName} — {reason}");
        _callbacks.OnDisconnected(this, reason);
    }

    public void Dispose() => Close("会话被释放");

    private static bool IsHexString(string s)
    {
        foreach (char c in s)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }
        return true;
    }
}
