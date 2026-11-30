namespace Decklet.Core;

public static class Log
{
    private static readonly object _lock = new();
    private static string? _logsDir;

    public static void Init(string dataDir)
    {
        _logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(_logsDir);
        CleanOldLogs();
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        lock (_lock)
        {
            if (_logsDir is null) return;

            var file = Path.Combine(_logsDir, $"decklet-{DateTime.Now:yyyyMMdd}.log");
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
            if (ex is not null)
                line += Environment.NewLine + ex;
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }

    private static void CleanOldLogs()
    {
        try
        {
            foreach (var f in Directory.GetFiles(_logsDir!, "decklet-*.log"))
            {
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7))
                    File.Delete(f);
            }
        }
        catch { /* never crash on log cleanup */ }
    }
}
