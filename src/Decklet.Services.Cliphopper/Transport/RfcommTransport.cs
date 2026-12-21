using System.IO;
using System.Text;
using Decklet.Services.Cliphopper.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace Decklet.Services.Cliphopper.Transport;

/// <summary>
/// 蓝牙 RFCOMM 传输（原生 WinRT，设计文档 §9）：
/// 同时充当服务端（StartAdvertising + StreamSocketListener）与客户端（扫描 + ConnectAsync），
/// 先完成握手的链路胜出，重复链路由会话层按 deviceId 规则关闭。
/// </summary>
public sealed class RfcommTransport : ITransport
{
    private readonly string _serviceUuid;
    private readonly CancellationTokenSource _cts = new();
    private readonly ReconnectPolicy _policy;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    private RfcommServiceProvider? _provider;
    private StreamSocketListener? _listener;
    private Task? _outboundLoop;
    private int _active;
    private volatile bool _started;

    public event EventHandler<TransportConnection>? Connected;

    public RfcommTransport(string serviceUuid, int reconnectMaxDelaySec, Action<string> log)
    {
        _serviceUuid = serviceUuid;
        _policy = new ReconnectPolicy(reconnectMaxDelaySec);
        _log = log;
    }

    public async Task StartAsync(CancellationToken stoppingToken)
    {
        var serviceId = RfcommServiceId.FromUuid(Guid.Parse(_serviceUuid));

        // ---- 服务端：开始广播并监听接入 ----
        _provider = await RfcommServiceProvider.CreateAsync(serviceId).AsTask().ConfigureAwait(false);
        // From here on StopAsync must clean up even if the steps below throw; otherwise
        // a failed bind leaks the provider and the service stays registered.
        _started = true;
        try
        {
            // SDP raw attribute values must be complete SDP data elements: the first
            // byte is the element header — 0x25 = text string with 8-bit length —
            // followed by the payload. Writing bare UTF-8 bytes makes the whole
            // record malformed and StartAdvertising fails with 0xD000000D
            // (STATUS_INVALID_PARAMETER from the SDP server), with no message text.
            byte[] name = Encoding.UTF8.GetBytes("ClipHopper");
            byte[] element = new byte[name.Length + 1];
            element[0] = 0x25;
            System.Buffer.BlockCopy(name, 0, element, 1, name.Length);
            _provider.SdpRawAttributes[0x0300] =
                global::Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(element);
        }
        catch (Exception ex)
        {
            _log($"[decklet.cliphopper] SDP 名称属性写入失败（不影响连接）：{ex.Message}");
        }

        _listener = new StreamSocketListener();
        _listener.ConnectionReceived += OnConnectionReceived;
        // RFCOMM 监听必须以蓝牙服务 ID 字符串绑定；空字符串会被 OS 视为 IP 绑定，
        // 而 IP StreamSocketListener 不接受蓝牙保护级别，会抛 E_INVALIDARG。
        await _listener
            .BindServiceNameAsync(serviceId.AsString(), SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
            .AsTask().ConfigureAwait(false);
        _provider.StartAdvertising(_listener);
        _log("[decklet.cliphopper] RFCOMM 服务端已开始广播。");

        // ---- 客户端：周期扫描并外连已配对设备 ----
        _outboundLoop = OutboundLoopAsync(serviceId);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void OnConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        try
        {
            var socket = args.Socket;
            var remoteRaw = socket.Information?.RemoteAddress?.ToString();
            var remoteId = BluetoothAddressUtil.Normalize(remoteRaw);
            var conn = new TransportConnection(
                new DuplexWinrtStream(socket), remoteId, remoteId, isIncoming: true)
            {
                OnClosed = OnConnectionClosed,
            };
            RegisterNewConnection(conn);
        }
        catch (Exception ex)
        {
            _log($"[decklet.cliphopper] 入站链路初始化失败：{ex.Message}");
            try
            {
                args.Socket.Dispose();
            }
            catch
            {
                // 清理忽略
            }
        }
    }

    private async Task OutboundLoopAsync(RfcommServiceId serviceId)
    {
        string selector = RfcommDeviceService.GetDeviceSelector(serviceId);
        int idleDelaySec = 3;
        while (!_cts.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_active > 0)
                {
                    Monitor.Wait(_gate, TimeSpan.FromSeconds(2));
                    continue;
                }
            }

            bool anyCandidate = false;
            try
            {
                var services = await DeviceInformation.FindAllAsync(selector).AsTask(_cts.Token).ConfigureAwait(false);
                foreach (var info in services)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!info.Pairing.IsPaired)
                    {
                        continue; // 只外连已配对设备
                    }

                    var service = await RfcommDeviceService.FromIdAsync(info.Id).AsTask(_cts.Token).ConfigureAwait(false);
                    if (service is null)
                    {
                        continue; // 无权限或设备已失效
                    }

                    ulong address = service.Device?.BluetoothAddress ?? 0;
                    string name = service.Device?.Name ?? info.Name;
                    anyCandidate = true;

                    var socket = new StreamSocket();
                    await socket
                        .ConnectAsync(
                            service.ConnectionHostName,
                            service.ConnectionServiceName,
                            SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                        .AsTask(_cts.Token)
                        .ConfigureAwait(false);

                    var conn = new TransportConnection(
                        new DuplexWinrtStream(socket),
                        BluetoothAddressUtil.FromUlong(address),
                        string.IsNullOrWhiteSpace(name) ? BluetoothAddressUtil.FromUlong(address) : name,
                        isIncoming: false)
                    {
                        OnClosed = OnConnectionClosed,
                    };
                    _policy.Reset();
                    RegisterNewConnection(conn);
                    break; // 一次循环只建一条外连
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"[decklet.cliphopper] 外连尝试失败：{ex.Message}");
            }

            // With no paired candidate at all, back off instead of running a BLE
            // enumeration (FindAllAsync) every 3 seconds for as long as the radio is empty.
            int delay;
            if (anyCandidate)
            {
                idleDelaySec = 3;
                delay = _policy.NextDelaySeconds();
            }
            else
            {
                delay = idleDelaySec;
                idleDelaySec = Math.Min(idleDelaySec * 2, 60);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RegisterNewConnection(TransportConnection conn)
    {
        Interlocked.Increment(ref _active);
        _log($"[decklet.cliphopper] 蓝牙链路建立（{(conn.IsIncoming ? "入站" : "出站")}）：{conn.RemoteName} [{conn.RemoteId}]");
        try
        {
            Connected?.Invoke(this, conn);
        }
        catch (Exception ex)
        {
            // Nobody adopted this link: release it, or _active stays > 0 forever and
            // the outbound loop never tries again.
            _log($"[decklet.cliphopper] 链路未被接受，已关闭：{ex.Message}");
            Interlocked.Decrement(ref _active);
            try
            {
                conn.Stream.Dispose();
            }
            catch
            {
                // 清理忽略
            }
        }
    }

    private void OnConnectionClosed()
    {
        Interlocked.Decrement(ref _active);
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    public async Task StopAsync()
    {
        if (!_started)
        {
            return;
        }
        _cts.Cancel();
        if (_outboundLoop is not null)
        {
            try
            {
                await _outboundLoop.ConfigureAwait(false);
            }
            catch
            {
                // 结束异常忽略
            }
        }

        try
        {
            _provider?.StopAdvertising();
        }
        catch
        {
            // 清理忽略
        }
        try
        {
            _listener?.Dispose();
        }
        catch
        {
            // 清理忽略
        }
        _provider = null;
        _listener = null;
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
        _cts.Dispose();
    }

    /// <summary>socket.InputStream / OutputStream 组合为单个双向 Stream。</summary>
    private sealed class DuplexWinrtStream : Stream
    {
        private readonly StreamSocket _socket;
        private readonly Stream _reader;
        private readonly Stream _writer;

        public DuplexWinrtStream(StreamSocket socket)
        {
            _socket = socket;
            _reader = socket.InputStream.AsStreamForRead();
            _writer = socket.OutputStream.AsStreamForWrite();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Flush() => _writer.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _writer.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            _reader.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            _writer.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _reader.Dispose();
                    _writer.Dispose();
                }
                catch
                {
                    // 清理忽略
                }
                _socket.Dispose();
            }
        }
    }
}
