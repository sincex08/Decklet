using System.Globalization;

namespace Decklet.Services.Cliphopper.Transport;

/// <summary>蓝牙地址的规范化：12 位大写 hex（如 "A1B2C3D4E5F6"）。</summary>
public static class BluetoothAddressUtil
{
    public static string FromUlong(ulong address) =>
        address == 0 ? "UNKNOWN" : address.ToString("X12", CultureInfo.InvariantCulture);

    /// <summary>
    /// 任意来源（MAC 字符串、HostName、日志文本）→ 12 位大写 hex；
    /// 无法识别时原样大写返回（仅用于展示，不用于信任匹配）。
    /// </summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "UNKNOWN";
        }
        var sb = new System.Text.StringBuilder();
        foreach (char c in raw)
        {
            if (Uri.IsHexDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }
        var s = sb.ToString();
        if (s.Length > 12)
        {
            s = s[^12..];
        }
        return s.Length == 0 ? raw.Trim().ToUpperInvariant() : s;
    }
}
