namespace Decklet.Core.Data;

/// <summary>
/// 解析数据根目录：环境变量 DECKLET_DATA → exe 旁 data（便携模式）→ %AppData%\Decklet。
/// </summary>
public static class DataPaths
{
    public static string ResolveRoot()
    {
        var env = Environment.GetEnvironmentVariable("DECKLET_DATA");
        if (!string.IsNullOrWhiteSpace(env))
            return env;

        var portable = Path.Combine(AppContext.BaseDirectory, "data");
        if (Directory.Exists(portable))
            return portable;

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Decklet");
    }
}
