using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Decklet.Services.Cliphopper.Protocol;
using Decklet.Services.Cliphopper.Transport;
using Xunit;

namespace Decklet.Services.Cliphopper.Tests;

/// <summary>
/// 剪贴板图片传输测试：复用文件分片协议（meta.clipboard = true），
/// 接收端不落盘、通过 OnClipboardImageReceived 回调交付原始 PNG 字节。
/// </summary>
public sealed class ClipboardImageTests : IDisposable
{
    private readonly string _receiveDir;

    public ClipboardImageTests()
    {
        _receiveDir = Path.Combine(Path.GetTempPath(), "decklet-cliphopper-image-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_receiveDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_receiveDir, recursive: true);
        }
        catch
        {
            // 清理失败可忽略
        }
    }

    // ── 测试脚手架（与 ConnectionSessionTests 相同的内存链路） ─────────────────

    private sealed class Harness
    {
        public TaskCompletionSource Established = New();
        public TaskCompletionSource<byte[]> ImageReceived = New<byte[]>();
        public ConcurrentQueue<string> Logs = new();

        public SessionCallbacks Callbacks()
        {
            return new SessionCallbacks(
                OnPairingNeeded: (_, _) => { },
                OnEstablished: _ => Established.TrySetResult(),
                OnTextReceived: (_, _) => { },
                OnFileReceived: (_, _, _) => { },
                OnFileProgress: (_, _, _, _) => { },
                OnFileFailed: (_, _, _) => { },
                OnDisconnected: (_, _) => { },
                OnError: (_, _, _) => { },
                OnClipboardImageReceived: (_, png) => ImageReceived.TrySetResult(png));
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static TaskCompletionSource<T> New<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Peer(ConnectionSession Session, Harness Harness);

    private sealed class ChannelStream : Stream
    {
        private ChannelStream? _other;
        private readonly object _gate = new();
        private readonly Queue<byte[]> _chunks = new();
        private byte[]? _current;
        private int _currentPos;
        private bool _eof;
        private readonly SemaphoreSlim _available = new(0);

        public static (ChannelStream A, ChannelStream B) CreatePair()
        {
            var a = new ChannelStream();
            var b = new ChannelStream();
            a._other = b;
            b._other = a;
            return (a, b);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush()
        {
        }

        private void Enqueue(byte[] chunk)
        {
            lock (_gate)
            {
                _chunks.Enqueue(chunk);
            }

            _available.Release();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_current is { } cur && _currentPos < cur.Length)
                    {
                        int n = Math.Min(count, cur.Length - _currentPos);
                        Buffer.BlockCopy(cur, _currentPos, buffer, offset, n);
                        _currentPos += n;
                        return n;
                    }

                    if (_chunks.TryDequeue(out var next))
                    {
                        _current = next;
                        _currentPos = 0;
                        continue;
                    }

                    if (_eof)
                    {
                        return 0;
                    }
                }

                _available.Wait();
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => Task.Run(() => Read(buffer, offset, count), ct);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => new(Task.Run(() => Read(buffer.Span), ct));

        public override int Read(Span<byte> buffer)
        {
            var scratch = new byte[buffer.Length];
            int n = Read(scratch, 0, scratch.Length);
            scratch.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
            => _other!.Enqueue(buffer.AsSpan(offset, count).ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _other!.Enqueue(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _other is { } other)
            {
                lock (other._gate)
                {
                    other._eof = true;
                }

                other._available.Release();
            }
        }
    }

    private static (Peer A, Peer B) Connect(string idA, string idB, ClipHopperSettingsSnapshot configA, ClipHopperSettingsSnapshot configB)
    {
        var (streamA, streamB) = ChannelStream.CreatePair();

        var a = Create(streamA, isIncoming: false, idA, configA);
        var b = Create(streamB, isIncoming: true, idB, configB);
        return (a, b);
    }

    private static Peer Create(Stream stream, bool isIncoming, string ownId, ClipHopperSettingsSnapshot config)
    {
        var harness = new Harness();
        var connection = new TransportConnection(stream, ownId, ownId, isIncoming);
        var session = new ConnectionSession(connection, ownId, ownId, "test", config, harness.Callbacks(), harness.Logs.Enqueue);
        return new Peer(session, harness);
    }

    private ClipHopperSettingsSnapshot Snapshot(params string[] trustedIds) => Snapshot(long.MaxValue, trustedIds);

    private ClipHopperSettingsSnapshot Snapshot(long maxFileSize, params string[] trustedIds)
    {
        var peers = new List<TrustedPeer>();
        foreach (var id in trustedIds)
        {
            peers.Add(new TrustedPeer(id, id, DateTime.Now));
        }

        return new ClipHopperSettings(
            Files: new FileSettings(ReceiveDir: _receiveDir, MaxFileSize: maxFileSize),
            TrustedPeers: peers).Snapshot();
    }

    private static void Start(Peer peer) => _ = Task.Run(peer.Session.RunAsync);

    private static async Task<T> Within<T>(Task<T> task, int ms = 5000)
        => await task.WaitAsync(TimeSpan.FromMilliseconds(ms));

    private static async Task Within(Task task, int ms = 5000)
        => await task.WaitAsync(TimeSpan.FromMilliseconds(ms));

    /// <summary>跨多块（64KB）的伪随机字节，非真实 PNG 亦可：传输层不解码内容。</summary>
    private static byte[] MakePayload(int size)
    {
        var bytes = new byte[size];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    // ── 用例 ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ImageBytes_FlowEndToEnd_AndAreNotWrittenToDisk()
    {
        var (a, b) = Connect("A", "B", Snapshot("B"), Snapshot("A"));
        Start(a);
        Start(b);
        await Within(a.Harness.Established.Task);
        await Within(b.Harness.Established.Task);

        byte[] payload = MakePayload(150_000); // 150KB：跨 3 个 64KB 分片
        var send = a.Session.SendClipboardImageAsync(payload, "clipboard-20260101-120000.png", null, CancellationToken.None);

        byte[] received = await Within(b.Harness.ImageReceived.Task);
        await Within(send);

        Assert.Equal(payload, received);
        Assert.Empty(Directory.GetFiles(_receiveDir, "*.cliphopper-part"));
        Assert.Empty(Directory.GetFiles(_receiveDir)); // 图片传输不应产生任何落盘文件
    }

    [Fact]
    public async Task ImageOverReceiverLimit_IsRejected_AndNotDelivered()
    {
        // 接收端 B 的文件上限 10KB，发送端 A 的上限 10MB：
        // 本地检查放行，远端按 FILE_META 超限拒绝。
        var (a, b) = Connect("A", "B", Snapshot(10 * 1024 * 1024, "B"), Snapshot(10 * 1024, "A"));
        Start(a);
        Start(b);
        await Within(a.Harness.Established.Task);
        await Within(b.Harness.Established.Task);

        byte[] payload = MakePayload(50_000);
        var send = a.Session.SendClipboardImageAsync(payload, "clipboard-huge.png", null, CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() => send);
        await Task.Delay(100); // 给对端一点时间（若有误投）
        Assert.False(b.Harness.ImageReceived.Task.IsCompleted, "超限图片不应交付接收端");
    }
}
