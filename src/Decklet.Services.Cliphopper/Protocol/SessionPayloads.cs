namespace Decklet.Services.Cliphopper.Protocol;

/// <summary>
/// FILE_META JSON：{fileId, fileName, size, mtime, clipboard}。
/// clipboard = true 表示内容是剪贴板图片（接收端写入剪贴板而非接收目录）。
/// 该字段为可选：旧版本对端反序列化时忽略未知成员，仍按普通文件落盘。
/// </summary>
public sealed record FileMetaPayload(int fileId, string fileName, long size, long mtime, bool clipboard = false);

/// <summary>FILE_ACK JSON：{fileId, chunkIndex}（chunkIndex = -1 表示整个文件确认）</summary>
public sealed record AckPayload(int fileId, int chunkIndex);

/// <summary>FILE_DONE JSON：{fileId, sha256}</summary>
public sealed record DonePayload(int fileId, string sha256);

/// <summary>FILE_REJECT JSON：{fileId, reason}</summary>
public sealed record RejectPayload(int fileId, string reason);

/// <summary>ERROR JSON：{code, message}</summary>
public sealed record ErrorPayload(string code, string message);

public static class PayloadJson
{
    public static string Serialize<T>(T payload) => System.Text.Json.JsonSerializer.Serialize(payload);

    public static T? Deserialize<T>(byte[] payload) where T : class
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(payload);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
