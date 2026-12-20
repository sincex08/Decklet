namespace Decklet.Services.Cliphopper.Protocol;

/// <summary>
/// 帧类型常量（设计文档 §6）。
/// </summary>
internal static class MessageType
{
    /// <summary>握手 JSON：{appVersion, deviceName, deviceId, nonce}</summary>
    public const byte Hello = 0x01;

    /// <summary>信任确认 JSON：{ok: bool}</summary>
    public const byte AuthConfirm = 0x02;

    /// <summary>剪贴板文本（UTF-8，带全局上限）。</summary>
    public const byte Text = 0x10;

    /// <summary>文件元信息 JSON：{fileId, fileName, size, mtime}</summary>
    public const byte FileMeta = 0x20;

    /// <summary>文件分片：fileId(4B LE) + chunkIndex(4B LE) + data</summary>
    public const byte FileChunk = 0x21;

    /// <summary>分片确认 JSON：{fileId, chunkIndex}（chunkIndex = -1 表示 FILE_DONE 已确认）</summary>
    public const byte FileAck = 0x22;

    /// <summary>发送端完成 JSON：{fileId, sha256}</summary>
    public const byte FileDone = 0x23;

    /// <summary>接收端拒绝 JSON：{fileId, reason}</summary>
    public const byte FileReject = 0x24;

    /// <summary>保活（空载荷）。</summary>
    public const byte Ping = 0x30;

    /// <summary>保活应答（空载荷）。</summary>
    public const byte Pong = 0x31;

    /// <summary>错误 JSON：{code, message}</summary>
    public const byte Error = 0x40;

    public static string Name(byte type) => type switch
    {
        Hello => "HELLO",
        AuthConfirm => "AUTH_CONFIRM",
        Text => "TEXT",
        FileMeta => "FILE_META",
        FileChunk => "FILE_CHUNK",
        FileAck => "FILE_ACK",
        FileDone => "FILE_DONE",
        FileReject => "FILE_REJECT",
        Ping => "PING",
        Pong => "PONG",
        Error => "ERROR",
        _ => $"0x{type:X2}",
    };
}

/// <summary>ERROR 帧的 code 约定值。</summary>
internal static class ErrorCodes
{
    public const string Protocol = "protocol";
    public const string HashMismatch = "hash-mismatch";
    public const string AuthRejected = "auth-rejected";
    public const string PairingTimeout = "pairing-timeout";
    public const string TooLarge = "too-large";
    public const string Internal = "internal";
}
