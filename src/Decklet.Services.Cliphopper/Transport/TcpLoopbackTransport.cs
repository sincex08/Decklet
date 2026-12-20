using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Decklet.Services.Cliphopper.Transport;

/// <summary>
/// TCP 回环传输：调试 / 无蓝牙环境的降级模式（cliphopper.json → debug.transport = "tcp"）。
/// 监听 tcpPort 并同时向 127.0.0.1:tcpPort 发起外连；重复链路由会话层按 deviceId 规则收敛为一条。
/// </summary>
public sealed class TcpLoopbackTransport : ITransport
{
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly ReconnectPolicy _policy;
    private readonly object _gate = new();
    private TcpListener? _listener;
    private Task? _outboundLoop;
    private int _active;
    private volatile bool _started;
    private readonly Action<string> _log;

    public event EventHandler<TransportConnection>? Connected;

    public TcpLoopbackTransport(int port, int reconnectMaxDelaySec, Action<string> log)
    {
        _port = port;
        _policy = new ReconnectPolicy(reconnectMaxDelaySec);
        _log = log;
    }

    public async Task StartAsync(CancellationToken stoppingToken)
    {
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        _started = true;
        _ = AcceptLoopAsync(_listener);
        _outboundLoop = OutboundLoopAsync();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        // The accept loop is fire-and-forget: anything that escapes it would vanish
        // silently and leave the port open with nothing accepting connections.
        try
        {
            await AcceptLoopCoreAsync(listener).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"[decklet.cliphopper] TCP 接受循环终止：{ex.Message}");
        }
    }

    private async Task AcceptLoopCoreAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"[decklet.cliphopper] TCP 监听异常：{ex.Message}");
                break;
            }

            var stream = client.GetStream();
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.ToString() ?? "unknown";
            RegisterNewConnection(new DuplexNetStream(stream), remote, remote, isIncoming: true);
        }
    }

    private async Task OutboundLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_active > 0)
                {
                    // 已有活跃链路：暂停外连，等 OnClosed 唤醒。
                    Monitor.Wait(_gate, TimeSpan.FromSeconds(2));
                    continue;
                }
            }

            try
            {
                var client = new TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(IPAddress.Loopback, _port, timeoutCts.Token).ConfigureAwait(false);
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.ToString() ?? "127.0.0.1";
                _policy.Reset();
                RegisterNewConnection(new DuplexNetStream(client.GetStream()), remote, remote, isIncoming: false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                int delay = _policy.NextDelaySeconds();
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
    }

    private void RegisterNewConnection(Stream stream, string remoteId, string remoteName, bool isIncoming)
    {
        Interlocked.Increment(ref _active);
        var conn = new TransportConnection(stream, remoteId, remoteName, isIncoming)
        {
            OnClosed = () => OnConnectionClosed(),
        };
        _log($"[decklet.cliphopper] TCP 链路建立（{(isIncoming ? "入站" : "出站")}）：{remoteName}");
        try
        {
            Connected?.Invoke(this, conn);
        }
        catch (Exception ex)
        {
            _log($"[decklet.cliphopper] TCP 链路未被接受，已关闭：{ex.Message}");
            Interlocked.Decrement(ref _active);
            try
            {
                stream.Dispose();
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
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 关闭阶段的清理异常可忽略
        }
        if (_outboundLoop is not null)
        {
            try
            {
                await _outboundLoop.ConfigureAwait(false);
            }
            catch
            {
                // 结束时的异常不再传播
            }
        }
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

    /// <summary>NetworkStream 的最小适配（保持与会话层对 Stream 的约定一致）。</summary>
    private sealed class DuplexNetStream : Stream
    {
        private readonly NetworkStream _inner;
        public DuplexNetStream(NetworkStream inner) => _inner = inner;
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            _inner.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            _inner.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        protected override void Dispose(bool disposing) => _inner.Dispose();
    }
}
