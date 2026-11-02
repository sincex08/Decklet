using System.Text;
using Decklet.Core.Logging;
using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// 取资源管理器前台窗口当前活动标签的目录（Shell COM IShellWindows）。
/// Win11 多标签共用同一 HWND，Document.Folder.Self.Path 即活动标签目录；
/// 虚拟位置（此电脑/快速访问）返回 null。COM 为 STA，必须在专用 STA 线程调用。
/// </summary>
public static class ExplorerDirectory
{
    public static string? GetForegroundFolder(IntPtr foregroundHwnd)
    {
        string? result = null;
        var thread = new Thread(() =>
        {
            try { result = GetOnSta(foregroundHwnd); }
            catch (Exception ex) { Log.Warn($"资源管理器目录读取失败: {ex.Message}"); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(2000))
        {
            Log.Warn("资源管理器目录读取超时（Shell COM 无响应）");
            return null;
        }
        return result;
    }

    private static string? GetOnSta(IntPtr foregroundHwnd)
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return null;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic windows = shell.Windows();

        // Win11 多标签共用同一 HWND，ShellWindows 会为每个标签各返回一条记录；
        // 活动标签的文件夹名会出现在窗口标题里，用它给候选打分（标题命中 2 分，Visible 1 分）
        var title = GetWindowTitle(foregroundHwnd);
        string? best = null;
        var bestScore = -1;
        string? singleWindowPath = null;
        var explorerCount = 0;

        var count = (int)windows.Count;
        for (var i = 0; i < count; i++)
        {
            try
            {
                dynamic win = windows.Item(i);
                var hwnd = (IntPtr)Convert.ToInt64(win.HWND);
                if (!IsExplorerWindow(hwnd)) continue;
                explorerCount++;

                var path = ReadFolderPath(win);
                if (path is null) continue;

                if (hwnd == foregroundHwnd ||
                    NativeMethods.IsChild(hwnd, foregroundHwnd) ||
                    NativeMethods.IsChild(foregroundHwnd, hwnd))
                {
                    var score = 0;
                    var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
                    if (title.Length > 0 && name.Length > 0 &&
                        title.Contains(name, StringComparison.OrdinalIgnoreCase))
                        score += 2;
                    if (IsWindowVisible(win)) score += 1;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = path;
                    }
                }
                else
                {
                    singleWindowPath = path;
                }
            }
            catch
            {
                // 个别 ShellWindows 项类型异常（IE/其他宿主），跳过
            }
        }
        if (best is not null) return best;
        // 前台窗口不是资源管理器时，只有唯一一个资源管理器窗口才用它的目录
        return explorerCount == 1 ? singleWindowPath : null;
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        return NativeMethods.GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private static bool IsWindowVisible(dynamic win)
    {
        try { return (bool)win.Visible; }
        catch { return false; }
    }

    private static string? ReadFolderPath(dynamic win)
    {
        try
        {
            var path = (string?)win.Document.Folder.Self.Path;
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
        }
        catch
        {
            return null;   // 虚拟目录等
        }
    }

    private static bool IsExplorerWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var sb = new StringBuilder(32);
        return NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0 &&
               (sb.ToString() == "CabinetWClass" || sb.ToString() == "ExploreWClass");
    }
}
