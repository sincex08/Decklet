using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Decklet.Services.Cliphopper.Protocol;
using Decklet.Services.Cliphopper.Transport;
using Xunit;

namespace Decklet.Services.Cliphopper.Tests;

/// <summary>
/// 会话层测试（不触碰蓝牙）：两条会话通过一对匿名管道互连，验证握手 / 配对 / 信任、
/// 未信任对端的文件帧拒绝、以及 Close 的幂等性（OnClosed 只触发一次）。
/// </summary>
public sealed class ConnectionSessionTests : IDisposable
{
    private readonly string _receiveDir;

    public ConnectionSessionTests()
    {
        _receiveDir = Path.Combine(Path.GetTempPath(), "decklet-cliphopper-session-tests", Guid.NewGuid().ToString("N"));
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

    // ── 测试脚手架 ─────────────────────────────────────────────────────────────

    /// <summary>收集回调，供断言。</summary>
    private sealed class Harness
    {
        public TaskCompletionSource Established = New();
        public TaskCompletionSource<string> Disconnected = New<string>();
        public TaskCompletionSource<string> TextReceived = New<string>();
        public TaskCompletionSource<PairingPending> PairingNeeded = New<PairingPending>();
        public int ClosedCount;
        public ConcurrentQueue<string> Logs = new();

        public SessionCallbacks Callbacks()
        {
            return new SessionCallbacks(
                OnPairingNeeded: (_, pending) => PairingNeeded.TrySetResult(pending),
                OnEstablished: _ => Established.TrySetResult(),
                OnTextReceived: (_, text) => TextReceived.TrySetResult(text),
                OnFileReceived: (_, _, _) => { },
                OnFileProgress: (_, _, _, _) => { },
                OnFileFailed: (_, _, _) => { },
                OnDisconnected: (_, reason) => Disconnected.TrySetResult(reason),
                OnError: (_, _, _) => { });
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static TaskCompletionSource<T> New<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Peer(ConnectionSession Session, Harness Harness);

    /// <summary>纯内存双工链路：A 写入的内容从 B 读出，反之亦然。</summary>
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
        connection.OnClosed = () => Interlocked.Increment(ref harness.ClosedCount);
        return new Peer(session, harness);
    }

    private ClipHopperSettingsSnapshot Snapshot(params string[] trustedIds)
    {
        var peers = new List<TrustedPeer>();
        foreach (var id in trustedIds)
        {
            peers.Add(new TrustedPeer(id, id, DateTime.Now));
        }

        return new ClipHopperSettings(
            Files: new FileSettings(ReceiveDir: _receiveDir),
            TrustedPeers: peers).Snapshot();
    }

    private static void Start(Peer peer) => _ = Task.Run(peer.Session.RunAsync);

    private static async Task<T> Within<T>(Task<T> task, int ms = 5000)
        => await task.WaitAsync(TimeSpan.FromMilliseconds(ms));

    private static async Task Within(Task task, int ms = 5000)
        => await task.WaitAsync(TimeSpan.FromMilliseconds(ms));

    private static async Task<T> Within<T>(Task<T> task, int ms, params Harness[] harnesses)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(ms));
        }
        catch (TimeoutException e)
        {
            throw new Xunit.Sdk.XunitException($"{e.Message}\nSession logs:\n{DumpLogs(harnesses)}");
        }
    }

    private static async Task Within(Task task, int ms, params Harness[] harnesses)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(ms));
        }
        catch (TimeoutException e)
        {
            throw new Xunit.Sdk.XunitException($"{e.Message}\nSession logs:\n{DumpLogs(harnesses)}");
        }
    }

    private static string DumpLogs(params Harness[] harnesses)
        => string.Join("\n", harnesses.SelectMany(h => h.Logs));

    // ── 用例 ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TrustedPeers_EstablishWithoutPairing_AndTextFlows()
    {
        var (a, b) = Connect("AA:01", "BB:02", Snapshot("BB:02"), Snapshot("AA:01"));
        Start(a);
        Start(b);

        await Within(a.Harness.Established.Task, 5000, a.Harness, b.Harness);
        await Within(b.Harness.Established.Task, 5000, a.Harness, b.Harness);
        Assert.True(a.Session.IsEstablished);
        Assert.True(b.Session.IsEstablished);

        await a.Session.SendTextAsync("hello from A");
        Assert.Equal("hello from A", await Within(b.Harness.TextReceived.Task));
        Assert.False(a.Harness.PairingNeeded.Task.IsCompleted);

        a.Session.Dispose();
        b.Session.Dispose();
    }

    [Fact]
    public async Task UntrustedPeers_BothConfirm_Pairing_Establishes()
    {
        var (a, b) = Connect("AA:01", "BB:02", Snapshot(), Snapshot());
        Start(a);
        Start(b);

        var pendingA = await Within(a.Harness.PairingNeeded.Task);
        var pendingB = await Within(b.Harness.PairingNeeded.Task);
        Assert.Equal(pendingA.ConfirmCode, pendingB.ConfirmCode);
        Assert.False(a.Session.IsEstablished);

        a.Session.ResolvePairing(trust: true);
        b.Session.ResolvePairing(trust: true);

        await Within(a.Harness.Established.Task);
        await Within(b.Harness.Established.Task);

        a.Session.Dispose();
        b.Session.Dispose();
    }

    [Fact]
    public async Task UntrustedPeer_SendingFileFrames_IsRejectedAndLinkClosed()
    {
        var (victim, attacker) = Connect("AA:01", "BB:02", Snapshot(), Snapshot());
        Start(victim);
        Start(attacker);
        await Within(victim.Harness.PairingNeeded.Task);

        // Attacker skips pairing and sends FILE_META + chunk straight away.
        var meta = new FileMetaPayload(1, "evil.txt", 1, 0);
        await attacker.Session.WriteFrameAsync(new Frame(MessageType.FileMeta, Encoding.UTF8.GetBytes(PayloadJson.Serialize(meta))), CancellationToken.None);

        var reason = await Within(victim.Harness.Disconnected.Task);
        Assert.Contains("配对完成前", reason);
        Assert.False(victim.Session.IsEstablished);
        Assert.Empty(Directory.GetFiles(_receiveDir));

        attacker.Session.Dispose();
    }

    [Fact]
    public async Task SenderAbort_NotifiesReceiver_WhichDropsPartFile()
    {
        var (a, b) = Connect("AA:01", "BB:02", Snapshot("BB:02"), Snapshot("AA:01"));
        Start(a);
        Start(b);
        await Within(a.Harness.Established.Task);
        await Within(b.Harness.Established.Task);

        // Sender announces a file and then aborts (the way FileSender does on failure).
        var meta = new FileMetaPayload(7, "aborted.bin", 3, 0);
        await a.Session.WriteFrameAsync(new Frame(MessageType.FileMeta, Encoding.UTF8.GetBytes(PayloadJson.Serialize(meta))), CancellationToken.None);

        // Wait for the receiver to have created the .cliphopper-part file.
        string? part = null;
        for (var i = 0; i < 50 && part is null; i++)
        {
            await Task.Delay(50);
            part = Directory.GetFiles(_receiveDir, "*.cliphopper-part").FirstOrDefault();
        }

        Assert.NotNull(part);

        var reject = new RejectPayload(7, "发送端放弃");
        await a.Session.WriteFrameAsync(new Frame(MessageType.FileReject, Encoding.UTF8.GetBytes(PayloadJson.Serialize(reject))), CancellationToken.None);

        // The receiver must drop the state and delete the part file.
        for (var i = 0; i < 50 && File.Exists(part); i++)
        {
            await Task.Delay(50);
        }

        Assert.False(File.Exists(part));

        a.Session.Dispose();
        b.Session.Dispose();
    }

    [Fact]
    public async Task Close_IsIdempotent_OnClosedFiresOnce()
    {
        var (a, b) = Connect("AA:01", "BB:02", Snapshot("BB:02"), Snapshot("AA:01"));
        Start(a);
        Start(b);
        await Within(a.Harness.Established.Task);

        // Concurrent Dispose() + peer hanging up + keepalive paths all funnel into Close().
        var tasks = new List<Task>();
        for (var i = 0; i < 16; i++)
        {
            tasks.Add(Task.Run(() => a.Session.Dispose()));
        }

        b.Session.Dispose();
        await Task.WhenAll(tasks);
        await Within(a.Harness.Disconnected.Task);

        Assert.Equal(1, Volatile.Read(ref a.Harness.ClosedCount));
    }
}
