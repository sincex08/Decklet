using System.Buffers.Binary;
using System.Text;

namespace Decklet.Services.Cliphopper.Protocol;

/// <summary>
/// 线路帧（设计文档 §6）：magic "CHP1"(4B) + type(1B) + length(4B LE) + payload。
/// 读写均为全双工安全的独立实例方法；最大载荷 8 MB。
/// </summary>
public sealed class Frame
{
    public const int MaxPayloadLength = 8 * 1024 * 1024;
    private const int HeaderLength = 9;
    private static ReadOnlySpan<byte> Magic => "CHP1"u8;

    public byte Type { get; }
    public byte[] Payload { get; }

    public Frame(byte type, byte[] payload)
    {
        Type = type;
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }

    public static Frame TextFrame(string text) =>
        new(MessageType.Text, Encoding.UTF8.GetBytes(text));

    /// <summary>把当前帧完整写入目标流并 flush（由调用方持有写锁）。</summary>
    public async Task WriteToAsync(Stream target, CancellationToken ct)
    {
        if (Payload.Length > MaxPayloadLength)
        {
            throw new InvalidOperationException($"帧载荷 {Payload.Length} 字节超出上限 {MaxPayloadLength}。");
        }

        var buffer = new byte[HeaderLength + Payload.Length];
        Magic.CopyTo(buffer);
        buffer[4] = Type;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(5), Payload.Length);
        if (Payload.Length > 0)
        {
            Payload.CopyTo(buffer, HeaderLength);
        }

        await target.WriteAsync(buffer, ct).ConfigureAwait(false);
        await target.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>从流中读取一帧。流结束时返回 null。</summary>
    public static async Task<Frame?> ReadFromAsync(Stream source, CancellationToken ct)
    {
        var header = new byte[HeaderLength];
        if (!await ReadExactAsync(source, header, ct).ConfigureAwait(false))
        {
            return null; // 对端正常关闭
        }

        if (!header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("帧 magic 不符，链路上出现非 ClipHopper 数据。");
        }

        byte type = header[4];
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5));
        if (length < 0 || length > MaxPayloadLength)
        {
            throw new InvalidDataException($"帧长度 {length} 越界（0..{MaxPayloadLength}）。");
        }

        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(source, payload, ct).ConfigureAwait(false))
        {
            throw new EndOfStreamException("帧在载荷中途被截断。");
        }

        return new Frame(type, payload);
    }

    /// <summary>精确读满 count 字节；流在读取中途结束返回 false。</summary>
    private static async Task<bool> ReadExactAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await source.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return false; // 流在读取中途结束
            }
            offset += read;
        }
        return true;
    }
}
