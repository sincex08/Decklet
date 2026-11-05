using System.Diagnostics;
using System.Text.Json;
using Decklet.Core.Logging;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// 前台文件管理器当前目录的统一入口：按前台进程名分派到 Explorer（Shell COM）或 Pulse（session.json）。
/// 其他进程返回 null。
/// </summary>
public static class FolderSource
{
    public static string? GetForegroundFolder(IntPtr hwnd)
    {
        var name = GetProcessName(hwnd);
        return name?.ToLowerInvariant() switch
        {
            "explorer" => ExplorerDirectory.GetForegroundFolder(hwnd),
            "pulse" => PulseDirectory.GetForegroundFolder(hwnd),
            _ => null,
        };
    }

    public static string? GetProcessName(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return null;
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return null;
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Pulse 文件管理器的当前目录：读取 %LOCALAPPDATA%\Pulse\session.json。
/// 结构：windows[] 每项有窗口矩形、activeTab 与 layoutTabs[].panes[].path；
/// 以前台窗口矩形匹配所属窗口，再按窗口标题里的文件夹名校验标签页，取 pane 路径。
/// 路径带 \\?\ 前缀需剥离；虚拟位置（此电脑等）无路径 → null。
/// </summary>
public static class PulseDirectory
{
    public static string? GetForegroundFolder(IntPtr hwnd)
    {
        try
        {
            var file = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pulse", "session.json");
            if (!File.Exists(file)) return null;

            var json = ReadWithRetry(file);
            if (json is null) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var title = GetWindowTitle(hwnd);
            var window = FindWindowEntry(root, hwnd);
            var path = window is { } w ? ReadActivePanePath(w, title) : null;
            path ??= ReadActivePanePath(root, title);

            return Normalize(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"Pulse 目录读取失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>session.json 写入频繁，可能正好读到半截，短重试几次。</summary>
    private static string? ReadWithRetry(string file)
    {
        for (var i = 0; i < 3; i++)
        {
            try { return File.ReadAllText(file); }
            catch (IOException) { Thread.Sleep(50); }
        }
        return null;
    }

    /// <summary>按前台窗口矩形匹配 windows[] 项（Pulse 多窗口时定位到正确的那个）。</summary>
    private static JsonElement? FindWindowEntry(JsonElement root, IntPtr hwnd)
    {
        if (!root.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array)
            return null;
        if (!NativeMethods.GetWindowRect(hwnd, out var rect)) return null;

        foreach (var w in windows.EnumerateArray())
        {
            if (!TryGetInt(w, "left", out var l) || !TryGetInt(w, "top", out var t) ||
                !TryGetInt(w, "right", out var r) || !TryGetInt(w, "bottom", out var b))
                continue;
            if (Math.Abs(l - rect.Left) <= 8 && Math.Abs(t - rect.Top) <= 8 &&
                Math.Abs(r - rect.Right) <= 8 && Math.Abs(b - rect.Bottom) <= 8)
                return w;
        }
        // 匹配不到（窗口动画/DPI 差异）时退回 focusedWindow
        if (TryGetInt(root, "focusedWindow", out var idx) && idx >= 0 && idx < windows.GetArrayLength())
            return windows[idx];
        return null;
    }

    /// <summary>
    /// 取当前目录。session.json 的写入滞后于界面切换（首次唤起可能还是上一个标签），
    /// 因此以窗口标题（切标签立即更新）为准：先在全部标签页里找叶子名与标题一致的 pane；
    /// 找不到再按活动标签/自定义标签名兜底。
    /// </summary>
    private static string? ReadActivePanePath(JsonElement obj, string title)
    {
        var panes = EnumeratePanes(obj).ToList();
        if (panes.Count == 0) return null;

        // 1) 标题命中（最新鲜的信号）
        foreach (var pane in panes)
        {
            var leaf = Path.GetFileName(pane.Path.TrimEnd('\\'));
            if (leaf.Length > 0 && title.Length > 0 &&
                title.Contains(leaf, StringComparison.OrdinalIgnoreCase))
                return pane.Path;
        }

        // 2) 自定义标签名（置顶标签可改名）：活动标签的自定义名出现在标题里 → 用其 pane
        var active = panes.FirstOrDefault(p => p.IsActiveTab);
        if (active.Path is not null && active.CustomTitle.Length > 0 &&
            title.Contains(active.CustomTitle, StringComparison.OrdinalIgnoreCase))
            return active.Path;

        // 3) 虚拟位置（此电脑/回收站/网络等）无真实路径，不猜
        if (title.Length > 0 && IsVirtualPlaceTitle(title)) return null;

        // 4) 标题与任何标签都不匹配（新建标签尚未落盘等）→ 宁可不显示，也不显示可能过期的旧路径
        return title.Length == 0 ? (active.Path ?? panes[0].Path) : null;
    }

    private static readonly string[] VirtualPlaceTitles = ["此电脑", "回收站", "网络", "快速访问", "最近使用"];

    private static bool IsVirtualPlaceTitle(string title) =>
        VirtualPlaceTitles.Any(v => title.StartsWith(v, StringComparison.OrdinalIgnoreCase));

    /// <summary>枚举窗口（或根）下所有标签页的 pane 路径，标记活动标签。</summary>
    private static IEnumerable<(string? Path, string CustomTitle, bool IsActiveTab)> EnumeratePanes(JsonElement obj)
    {
        if (!obj.TryGetProperty("layoutTabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array)
            yield break;
        var activeIndex = TryGetInt(obj, "activeTab", out var at) ? at : 0;

        for (var i = 0; i < tabs.GetArrayLength(); i++)
        {
            var tab = tabs[i];
            if (tab.ValueKind != JsonValueKind.Object) continue;
            if (!tab.TryGetProperty("panes", out var panes) || panes.ValueKind != JsonValueKind.Array) continue;
            var customTitle = tab.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String
                ? tt.GetString() ?? ""
                : "";
            foreach (var pane in panes.EnumerateArray())
            {
                if (pane.ValueKind != JsonValueKind.Object) continue;
                var path = pane.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(path)) continue;
                yield return (path, customTitle, i == activeIndex);
            }
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        // 剥离 \\?\ 长路径前缀
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Directory.Exists(path) ? path : null;   // 虚拟位置/回收站等无真实目录 → null
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        return NativeMethods.GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private static bool TryGetInt(JsonElement obj, string name, out int value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value);
    }
}
