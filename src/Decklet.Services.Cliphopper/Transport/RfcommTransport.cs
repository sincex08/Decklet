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
    private string? _lastScanKey;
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
        // 设备级枚举 + Uncached SDP 查询：服务级 AQS 条目是配对前创建的缓存，
        // 其 Pairing.IsPaired 可能永远停留在 false，导致已配对设备被误跳过。
        // 改为枚举蓝牙设备容器（与系统设置页一致的配对状态），再对其做实时
        // 服务发现。
        string selector = BluetoothDevice.GetDeviceSelector();
        // 设备级枚举会把本机自己也列出来（条目名=计算机名），连接前需跳过。
        string machineName = Environment.MachineName;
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
            bool connected = false;
            try
            {
                var devices = await DeviceInformation.FindAllAsync(selector).AsTask(_cts.Token).ConfigureAwait(false);
                var scanNames = new List<string>(devices.Count);
                foreach (var info in devices)
                {
                    if (_cts.IsCancellationRequested || connected)
                    {
                        break;
                    }
                    bool paired;
                    try
                    {
                        // 音频类设备容器等特殊条目的 Pairing 属性可能为 null 甚至
                        // 抛 NRE（WinRT 投影怪癖），不能直接 .IsPaired。
                        paired = info.Pairing?.IsPaired == true;
                    }
                    catch (Exception ex)
                    {
                        _log($"[decklet.cliphopper] 配对状态读取失败（{info.Name}）：{ex.Message}");
                        continue;
                    }
                    string devName = string.IsNullOrWhiteSpace(info.Name) ? info.Id : info.Name;
                    // 不再按 AEP 的 Pairing.IsPaired 预过滤：该属性在部分设备容器上
                    // 谎报为 false（音频类容器怪癖），而系统 PnP 里配对实际存在。
                    // SDP 过滤后候选基本只剩对端 Decklet；未配对时 ConnectAsync 会
                    // 失败并留下明确报错，比静默跳过更有诊断价值。
                    scanNames.Add(devName + (paired ? "" : "（未配对）"));

                    BluetoothDevice? btDevice;
                    try
                    {
                        btDevice = await BluetoothDevice.FromIdAsync(info.Id).AsTask(_cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log($"[decklet.cliphopper] 设备解析失败（{devName}）：{ex.Message}");
                        continue;
                    }
                    if (btDevice is null)
                    {
                        continue; // 无权限或设备已失效
                    }
                    if (!string.IsNullOrEmpty(btDevice.Name)
                        && string.Equals(btDevice.Name, machineName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // 设备级枚举会把本机自己列出来，跳过
                    }

                    IReadOnlyList<RfcommDeviceService> services;
                    try
                    {
                        // BluetoothCacheMode.Uncached：实时 SDP 查询，绕过配对前的服务缓存。
                        // 该重载只按缓存模式取全部 RFCOMM 服务，需自行按 UUID 过滤。
                        var result = await btDevice.GetRfcommServicesAsync(BluetoothCacheMode.Uncached)
                            .AsTask(_cts.Token).ConfigureAwait(false);
                        services = result.Services
                            .Where(s => s.ServiceId?.Uuid == serviceId.Uuid)
                            .ToList();
                    }
                    catch (Exception ex)
                    {
                        _log($"[decklet.cliphopper] 服务查询失败（{devName}）：{ex.Message}");
                        continue;
                    }
                    if (services.Count == 0)
                    {
                        continue; // 对端未运行或未广播本服务
                    }
                    anyCandidate = true;

                    foreach (var service in services)
                    {
                        if (_cts.IsCancellationRequested || connected)
                        {
                            break;
                        }

                        ulong address = service.Device?.BluetoothAddress ?? btDevice.BluetoothAddress;
                        string name = string.IsNullOrWhiteSpace(service.Device?.Name) ? devName : service.Device!.Name;

                        // WinRT 对空参数直接抛 NRE 且堆栈不指行号；先显式检查再调用。
                        if (service.ConnectionHostName is null || service.ConnectionServiceName is null)
                        {
                            _log($"[decklet.cliphopper] 设备 {name} 的服务实例缺少连接信息，跳过。");
                            continue;
                        }

                        var socket = new StreamSocket();
                        try
                        {
                            await socket
                                .ConnectAsync(
                                    service.ConnectionHostName,
                                    service.ConnectionServiceName,
                                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                                .AsTask(_cts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _log($"[decklet.cliphopper] 连接 {name} 失败：{ex.Message}");
                            try { socket.Dispose(); } catch { /* 清理忽略 */ }
                            continue;
                        }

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
                        connected = true; // 一次循环只建一条外连
                        break;
                    }
                }

                // 扫描可见性：候选集合变化才记日志，否则“空扫描”和“正在连接”
                // 在日志里完全不可区分，两端排障时都是盲区。
                string scanKey = string.Join("|", scanNames);
                if (scanKey != _lastScanKey)
                {
                    _lastScanKey = scanKey;
                    _log(scanNames.Count == 0
                        ? "[decklet.cliphopper] 扫描：暂无广播本服务的已配对设备。"
                        : $"[decklet.cliphopper] 扫描：发现 {scanNames.Count} 个广播设备（{string.Join("、", scanNames)}）。");
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 完整堆栈：空引用这类错误只看 Message 无法定位。
                _log($"[decklet.cliphopper] 外连尝试失败：{ex}");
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
