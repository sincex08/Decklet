namespace Decklet.Core.Data;

/// <summary>开机自启注册表 Run 键值的纯解析与比对（注册表读写本身在 Platform 层）。</summary>
public static class AutostartEntry
{
    /// <summary>Run 键值规范格式：带引号的 exe 全路径。</summary>
    public static string Format(string exePath) => $"\"{exePath}\"";

    /// <summary>解析 Run 键值中的程序路径（容忍带/不带引号、首尾空白）；空值返回 false。</summary>
    public static bool TryParsePath(string? value, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        path = value.Trim().Trim('"').Trim();
        return path.Length > 0;
    }

    /// <summary>已启用且指向当前 exe（不区分大小写）；值缺失或指向别处都视为未对当前程序启用。</summary>
    public static bool IsEnabledFor(string? value, string exePath)
        => TryParsePath(value, out var path) &&
           string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase);
}
