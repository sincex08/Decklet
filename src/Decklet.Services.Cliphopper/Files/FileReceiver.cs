using System.IO;
using System.Security.Cryptography;
using System.Text;
using Decklet.Services.Cliphopper.Protocol;
using Decklet.Services.Cliphopper.Transport;

namespace Decklet.Services.Cliphopper.Files;

/// <summary>
/// 接收端（设计文档 §6）：FILE_META 落地 .cliphopper-part → 分片追加（逐块 ACK）→
/// FILE_DONE 重算 SHA-256 校验 → 改名到接收目录（重名加序号）→ 终 ACK。
/// meta.clipboard = true 的传输是剪贴板图片：分片进内存不落盘，校验通过后
/// 通过 ClipboardImageReceived 事件交给上层写入剪贴板。会话中断时 AbortAll()
/// 释放所有未完成传输（删除 part 文件 / 丢弃内存缓冲）。
/// </summary>
public sealed class FileReceiver
{
    private readonly ISessionChannel _session;
    private readonly Dictionary<int, ReceiveState> _states = new();
    private readonly Action<string> _log;
    private readonly object _gate = new();

    public event Action<string, long, long>? FileProgress; // (fileName, receivedBytes, totalBytes)
    public event Action<string, long>? FileReceived;       // (finalPath, size)
    /// <summary>剪贴板图片接收完成（PNG 字节），由上层写入本机剪贴板。</summary>
    public event Action<byte[]>? ClipboardImageReceived;

    public FileReceiver(ISessionChannel session, Action<string> log)
    {
        _session = session;
        _log = log;
    }

    public async Task HandleMetaAsync(FileMetaPayload meta)
    {
        var config = _session.Config;
        if (meta.size < 0 || meta.size > config.MaxFileSize)
        {
            await RejectAsync(meta.fileId, $"超过单文件上限（{meta.size} > {config.MaxFileSize} 字节）。").ConfigureAwait(false);
            return;
        }

        bool atCapacity;
        lock (_gate)
        {
            // A re-sent META for an id we already hold must release the old handle,
            // and the number of concurrent transfers is bounded so a hostile or buggy
            // peer cannot pin thousands of file handles.
            Abort(meta.fileId);
            atCapacity = _states.Count >= MaxConcurrentFiles;
        }

        if (atCapacity)
        {
            _log($"[decklet.cliphopper] 拒绝 FILE_META：同时接收的文件数已达上限 {MaxConcurrentFiles}。");
            await RejectAsync(meta.fileId, $"同时接收的文件过多（上限 {MaxConcurrentFiles}）。").ConfigureAwait(false);
            return;
        }

        if (meta.clipboard)
        {
            // 剪贴板图片（内存模式）：不碰接收目录，分片写入内存缓冲，
            // FILE_DONE 校验通过后交给 ClipboardImageReceived。
            lock (_gate)
            {
                _states[meta.fileId] = new ReceiveState(meta, new MemoryStream());
            }
            _log($"[decklet.cliphopper] 开始接收远端图片：{meta.fileName}（{meta.size} 字节）");
            return;
        }

        string receiveDir = ResolveReceiveDir(config.ReceiveDir);
        string finalPath = UniquePath(Path.Combine(receiveDir, SanitizeFileName(meta.fileName ?? string.Empty)));
        string partPath = finalPath + ".cliphopper-part";

        try
        {
            Directory.CreateDirectory(receiveDir);
            var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            lock (_gate)
            {
                _states[meta.fileId] = new ReceiveState(meta, finalPath, partPath, fs);
            }
            _log($"[decklet.cliphopper] 开始接收文件：{meta.fileName}（{meta.size} 字节）");
        }
        catch (Exception ex)
        {
            await RejectAsync(meta.fileId, $"无法写入接收目录：{ex.Message}").ConfigureAwait(false);
            return;
        }
    }

    /// <summary>同一会话允许同时进行中的接收数（发送端队列串行发送，正常只会是 1）。</summary>
    private const int MaxConcurrentFiles = 4;

    public async Task HandleChunkAsync(int fileId, int chunkIndex, ReadOnlyMemory<byte> data)
    {
        ReceiveState? state;
        lock (_gate)
        {
            _states.TryGetValue(fileId, out state);
        }
        if (state is null)
        {
            await RejectAsync(fileId, "未知的文件传输（元信息缺失或已被清理）。").ConfigureAwait(false);
            return;
        }

        if (chunkIndex < state.ExpectedChunk)
        {
            // 重复分片：直接补发确认
            await AckAsync(fileId, chunkIndex).ConfigureAwait(false);
            return;
        }
        if (chunkIndex != state.ExpectedChunk)
        {
            await RejectAsync(fileId, $"分片序号不连续（收到 {chunkIndex}，期望 {state.ExpectedChunk}）。").ConfigureAwait(false);
            Abort(fileId);
            return;
        }
        if (state.ReceivedBytes + data.Length > state.Meta.size)
        {
            // Never trust the announced size: without this a "1 byte" META followed by
            // unlimited chunks is a disk-fill primitive.
            await RejectAsync(fileId, "分片数据超过声明的文件大小。").ConfigureAwait(false);
            Abort(fileId);
            return;
        }

        try
        {
            await state.Stream.WriteAsync(data).ConfigureAwait(false);
            state.ReceivedBytes += data.Length;
            state.ExpectedChunk = chunkIndex + 1;
            FileProgress?.Invoke(state.Meta.fileName, state.ReceivedBytes, state.Meta.size);
            await AckAsync(fileId, chunkIndex).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RejectAsync(fileId, $"写入失败：{ex.Message}").ConfigureAwait(false);
            Abort(fileId);
        }
    }

    public async Task HandleDoneAsync(DonePayload done)
    {
        ReceiveState? state;
        lock (_gate)
        {
            _states.TryGetValue(done.fileId, out state);
        }
        if (state is null)
        {
            await _session.WriteFrameAsync(new Frame(MessageType.Error,
                Encoding.UTF8.GetBytes(PayloadJson.Serialize(new ErrorPayload(ErrorCodes.HashMismatch,
                    $"文件 {done.fileId} 不存在或已被清理。")))), CancellationToken.None).ConfigureAwait(false);
            return;
        }

        try
        {
            await state.Stream.FlushAsync().ConfigureAwait(false);
            state.Stream.Dispose();

            string actual;
            byte[]? imageBytes = null;
            using (var sha = SHA256.Create())
            {
                if (state.PartPath is null)
                {
                    // 剪贴板图片：内容在内存缓冲里，直接校验字节
                    imageBytes = ((MemoryStream)state.Stream).ToArray();
                    actual = Convert.ToHexString(sha.ComputeHash(imageBytes));
                }
                else
                {
                    await using (var fs = File.OpenRead(state.PartPath))
                    {
                        actual = Convert.ToHexString(sha.ComputeHash(fs));
                    }
                }
            }

            if (!string.Equals(actual, done.sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (state.PartPath is not null)
                {
                    File.Delete(state.PartPath);
                }
                lock (_gate)
                {
                    _states.Remove(done.fileId);
                }
                await _session.WriteFrameAsync(new Frame(MessageType.Error,
                    Encoding.UTF8.GetBytes(PayloadJson.Serialize(new ErrorPayload(ErrorCodes.HashMismatch,
                        "内容校验失败（SHA-256 不符），已丢弃不完整内容。")))), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            lock (_gate)
            {
                _states.Remove(done.fileId);
            }

            if (imageBytes is not null)
            {
                _log($"[decklet.cliphopper] 图片接收完成：{state.Meta.fileName}（{state.Meta.size} 字节），写入剪贴板");
                ClipboardImageReceived?.Invoke(imageBytes);
                await AckAsync(done.fileId, -1).ConfigureAwait(false);
                return;
            }

            File.Move(state.PartPath!, state.FinalPath!);
            try
            {
                File.SetLastWriteTimeUtc(state.FinalPath!, DateTimeOffset.FromUnixTimeSeconds(state.Meta.mtime).UtcDateTime);
            }
            catch
            {
                // mtime 还原失败不影响文件本身
            }
            _log($"[decklet.cliphopper] 文件接收完成：{state.FinalPath}（{state.Meta.size} 字节）");
            FileReceived?.Invoke(state.FinalPath!, state.Meta.size);
            await AckAsync(done.fileId, -1).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                state.Stream.Dispose();
                if (state.PartPath is not null)
                {
                    File.Delete(state.PartPath);
                }
            }
            catch
            {
                // 清理忽略
            }
            lock (_gate)
            {
                _states.Remove(done.fileId);
            }
            await _session.WriteFrameAsync(new Frame(MessageType.Error,
                Encoding.UTF8.GetBytes(PayloadJson.Serialize(new ErrorPayload(ErrorCodes.Internal,
                    $"接收完成阶段失败：{ex.Message}")))), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>发送端放弃了某个文件（FILE_REJECT）：释放句柄并删除半成品。</summary>
    public void AbortFile(int fileId) => Abort(fileId);

    /// <summary>会话关闭时清理所有未完成接收。</summary>
    public void AbortAll()
    {
        lock (_gate)
        {
            foreach (var fileId in _states.Keys.ToList())
            {
                Abort(fileId);
            }
        }
    }

    private void Abort(int fileId)
    {
        lock (_gate)
        {
            if (!_states.Remove(fileId, out var state))
            {
                return;
            }
            try
            {
                state.Stream.Dispose();
            }
            catch
            {
                // 清理忽略
            }
            try
            {
                if (state.PartPath is not null)
                {
                    File.Delete(state.PartPath);
                }
            }
            catch
            {
                // 清理忽略
            }
        }
    }

    private async Task AckAsync(int fileId, int chunkIndex)
    {
        var ack = new AckPayload(fileId, chunkIndex);
        await _session.WriteFrameAsync(new Frame(MessageType.FileAck,
            Encoding.UTF8.GetBytes(PayloadJson.Serialize(ack))), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RejectAsync(int fileId, string reason)
    {
        var reject = new RejectPayload(fileId, reason);
        await _session.WriteFrameAsync(new Frame(MessageType.FileReject,
            Encoding.UTF8.GetBytes(PayloadJson.Serialize(reject))), CancellationToken.None).ConfigureAwait(false);
    }

    internal static string ResolveReceiveDir(string configured)
    {
        var raw = Environment.ExpandEnvironmentVariables(configured);
        if (!Path.IsPathRooted(raw))
        {
            raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), raw);
        }
        return raw;
    }

    internal static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
        {
            name = "未命名文件";
        }
        return name;
    }

    internal static string UniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    private sealed class ReceiveState
    {
        public ReceiveState(FileMetaPayload meta, string finalPath, string partPath, FileStream stream)
        {
            Meta = meta;
            FinalPath = finalPath;
            PartPath = partPath;
            Stream = stream;
        }

        /// <summary>剪贴板图片（内存模式）：不落盘，FinalPath/PartPath 为 null。</summary>
        public ReceiveState(FileMetaPayload meta, MemoryStream stream)
        {
            Meta = meta;
            Stream = stream;
        }

        public FileMetaPayload Meta { get; }
        public string? FinalPath { get; }
        public string? PartPath { get; }
        public Stream Stream { get; }
        public long ReceivedBytes { get; set; }
        public int ExpectedChunk { get; set; }
    }
}
