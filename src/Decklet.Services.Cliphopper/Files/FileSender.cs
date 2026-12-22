using System.Text;
using Decklet.Services.Cliphopper.Protocol;
using Decklet.Services.Cliphopper.Transport;

namespace Decklet.Services.Cliphopper.Files;

/// <summary>会话为文件收发提供的底层通道（ConnectionSession 实现）。</summary>
public interface ISessionChannel
{
    ClipHopperSettingsSnapshot Config { get; }

    /// <summary>带写锁的帧发送。</summary>
    Task WriteFrameAsync(Frame frame, CancellationToken ct);

    /// <summary>
    /// 先登记 (fileId, chunkIndex) 的 ACK 等待者，再写分片，最后
    /// <see cref="WaitAckAsync"/>。若在写之后才登记，快链路上 ACK 可能先于登记到达而被丢弃，
    /// 发送端会白等一个完整的超时。
    /// </summary>
    AckWaiter RegisterAckWait(int fileId, int chunkIndex, CancellationToken ct);

    /// <summary>停等 ACK：等待已登记的 (fileId, chunkIndex) 被对端确认；chunkIndex = -1 表示 FILE_DONE 确认。</summary>
    Task WaitAckAsync(AckWaiter waiter, int fileId, int chunkIndex, TimeSpan timeout, CancellationToken ct);

    /// <summary>日志（前缀已由调用方统一）。</summary>
    void Log(string message);
}

/// <summary>已登记的 ACK 等待者（任务 + 取消注册），由 <see cref="ISessionChannel.RegisterAckWait"/> 返回。</summary>
public readonly record struct AckWaiter(Task Task, CancellationTokenRegistration Registration);

/// <summary>
/// 发送端（设计文档 §6）：FILE_META → 停等分片（64KB，逐块 ACK）→ FILE_DONE（含 SHA-256）→ 终 ACK。
/// 单文件超过上限直接失败；同一时间一个会话只发一个文件（服务层队列保证）。
/// </summary>
public static class FileSender
{
    public const int ChunkSize = 64 * 1024;
    private static readonly TimeSpan ChunkAckTimeout = TimeSpan.FromSeconds(30);

    public static async Task SendFileAsync(
        ISessionChannel session,
        int fileId,
        string path,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("文件不存在。", path);
        }
        if (fi.Length > session.Config.MaxFileSize)
        {
            throw new InvalidOperationException($"文件 {fi.Length / 1024 / 1024.0:F1} MB 超过单文件上限 {session.Config.MaxFileSize / 1024 / 1024} MB。");
        }

        var meta = new FileMetaPayload(fileId, Path.GetFileName(path), fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds());
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        await SendStreamAsync(session, fileId, meta, fs, fi.Length, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 发送内存字节（剪贴板图片）：复用文件分片协议，meta 带 clipboard=true，
    /// 接收端识别后写入剪贴板而非接收目录。
    /// </summary>
    public static async Task SendImageAsync(
        ISessionChannel session,
        int fileId,
        byte[] imageBytes,
        string fileName,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        if (imageBytes.Length == 0)
        {
            throw new InvalidOperationException("图片内容为空。");
        }
        if (imageBytes.Length > session.Config.MaxFileSize)
        {
            throw new InvalidOperationException($"图片 {imageBytes.Length / 1024 / 1024.0:F1} MB 超过单文件上限 {session.Config.MaxFileSize / 1024 / 1024} MB。");
        }

        var meta = new FileMetaPayload(fileId, fileName, imageBytes.Length, DateTimeOffset.Now.ToUnixTimeSeconds(), clipboard: true);
        await using var ms = new MemoryStream(imageBytes, writable: false);
        await SendStreamAsync(session, fileId, meta, ms, imageBytes.Length, progress, ct).ConfigureAwait(false);
    }

    /// <summary>FILE_META → 停等分片（64KB，逐块 ACK）→ FILE_DONE（含 SHA-256）→ 终 ACK。</summary>
    private static async Task SendStreamAsync(
        ISessionChannel session,
        int fileId,
        FileMetaPayload meta,
        Stream source,
        long total,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        try
        {
            await session.WriteFrameAsync(new Frame(MessageType.FileMeta, Encoding.UTF8.GetBytes(PayloadJson.Serialize(meta))), ct)
                .ConfigureAwait(false);

            long sent = 0;
            int chunkIndex = 0;
            using var sha = System.Security.Cryptography.SHA256.Create();
            var buffer = new byte[ChunkSize];
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, ChunkSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                sha.TransformBlock(buffer, 0, read, null, 0);

                var chunkPayload = new byte[8 + read];
                BitConverter.TryWriteBytes(chunkPayload.AsSpan(0, 4), fileId);
                BitConverter.TryWriteBytes(chunkPayload.AsSpan(4, 4), chunkIndex);
                Buffer.BlockCopy(buffer, 0, chunkPayload, 8, read);

                var waiter = session.RegisterAckWait(fileId, chunkIndex, ct);
                await session.WriteFrameAsync(new Frame(MessageType.FileChunk, chunkPayload), ct).ConfigureAwait(false);
                await session.WaitAckAsync(waiter, fileId, chunkIndex, ChunkAckTimeout, ct).ConfigureAwait(false);

                sent += read;
                chunkIndex++;
                progress?.Invoke(sent, total);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var done = new DonePayload(fileId, Convert.ToHexString(sha.Hash!));
            var doneWaiter = session.RegisterAckWait(fileId, -1, ct);
            await session.WriteFrameAsync(new Frame(MessageType.FileDone, Encoding.UTF8.GetBytes(PayloadJson.Serialize(done))), ct)
                .ConfigureAwait(false);
            await session.WaitAckAsync(doneWaiter, fileId, -1, ChunkAckTimeout, ct).ConfigureAwait(false);
            session.Log($"[decklet.cliphopper] 发送完成：{meta.fileName}（{total} 字节，{chunkIndex} 块）");
        }
        catch (Exception ex)
        {
            // Tell the receiver so it can drop its .cliphopper-part state instead of
            // holding an open handle until the session ends. Best effort on a separate
            // token: the caller's token may be what got cancelled.
            try
            {
                using var rejectCt = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var reason = ex is TimeoutException ? "发送端等待确认超时" : $"发送端出错：{ex.Message}";
                var reject = new RejectPayload(fileId, reason);
                await session.WriteFrameAsync(new Frame(MessageType.FileReject, Encoding.UTF8.GetBytes(PayloadJson.Serialize(reject))), rejectCt.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // The link is gone; nothing more to do.
            }

            throw;
        }
    }
}
