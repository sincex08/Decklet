using System.Security.Cryptography;
using System.Text;

namespace Decklet.Services.Cliphopper.Protocol;

/// <summary>
/// 握手与配对确认码（设计文档 §7）：
/// confirm = SHA256(nonceA ‖ nonceB) 前 4 字节 mod 1_000_000，格式化为 6 位十进制。
/// nonce 按 ordinal 字节序比较，小者在前，因此双方独立计算结果一致。
/// </summary>
internal static class Handshake
{
    public const int NonceLength = 16;
    public const int PairingTimeoutMs = 30_000;

    public static string NewNonce()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(NonceLength)); // 32 hex chars
    }

    public static string ComputeConfirmCode(string nonceA, string nonceB)
    {
        byte[] a = Convert.FromHexString(nonceA);
        byte[] b = Convert.FromHexString(nonceB);
        bool aFirst = CompareOrdinal(a, b) <= 0;
        byte[] joined = aFirst
            ? a.Concat(b).ToArray()
            : b.Concat(a).ToArray();

        byte[] hash = SHA256.HashData(joined);
        uint value = (uint)(hash[0] << 24 | hash[1] << 16 | hash[2] << 8 | hash[3]);
        return (value % 1_000_000).ToString("D6");
    }

    private static int CompareOrdinal(byte[] x, byte[] y)
    {
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            int c = x[i].CompareTo(y[i]);
            if (c != 0)
            {
                return c;
            }
        }
        return x.Length.CompareTo(y.Length);
    }

    /// <summary>HELLO 帧 JSON 载荷模型。</summary>
    public sealed record HelloPayload(string appVersion, string deviceName, string deviceId, string nonce);

    /// <summary>AUTH_CONFIRM 帧 JSON 载荷模型。</summary>
    public sealed record AuthPayload(bool ok);

    public static string SerializeHello(HelloPayload payload) => System.Text.Json.JsonSerializer.Serialize(payload);

    public static HelloPayload? DeserializeHello(byte[] payload)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<HelloPayload>(payload);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static string SerializeAuth(AuthPayload payload) => System.Text.Json.JsonSerializer.Serialize(payload);

    public static AuthPayload? DeserializeAuth(byte[] payload)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<AuthPayload>(payload);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
