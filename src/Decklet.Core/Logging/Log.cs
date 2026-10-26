namespace Decklet.Core.Logging;

/// <summary>
/// 极简文件日志。设计约束：任何日志失败都不允许影响主流程。
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string _dir = "";
    private static string _file = "";

    public static void Init(string logDir)
    {
        _dir = logDir;
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, $"decklet-{DateTime.Now:yyyyMMdd}.log");
        CleanupOldLogs(keepDays: 7);
    }

    private static void CleanupOldLogs(int keepDays)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var f in Directory.GetFiles(_dir, "decklet-*.log"))
                if (File.GetLastWriteTime(f) < cutoff)
                    File.Delete(f);
        }
        catch
        {
            // 清理失败无所谓，下个周期再试
        }
    }

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg) => Write("ERROR", msg);
    public static void Error(string msg, Exception ex) => Write("ERROR", $"{msg}\n{ex}");

    private static void Write(string level, string msg)
    {
        if (_file.Length == 0) return;
        try
        {
            lock (Gate)
                File.AppendAllText(_file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}\n");
        }
        catch
        {
            // 磁盘满/占用等：静默
        }
    }
}
