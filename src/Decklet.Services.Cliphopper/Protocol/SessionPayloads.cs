namespace Decklet.Services.Cliphopper.Protocol;

/// <summary>FILE_META JSON：{fileId, fileName, size, mtime}</summary>
public sealed record FileMetaPayload(int fileId, string fileName, long size, long mtime);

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
