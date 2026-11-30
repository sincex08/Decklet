namespace Decklet.Core;

public static class DataPaths
{
    public static string Resolve()
    {
        var env = Environment.GetEnvironmentVariable("DECKLET_DATA");
        if (!string.IsNullOrWhiteSpace(env))
            return env;

        var exeDir = AppContext.BaseDirectory;
        var portable = Path.Combine(exeDir, "data");
        if (Directory.Exists(portable))
            return portable;

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Decklet");
    }

    public static string DefaultSeedDir => Path.Combine(AppContext.BaseDirectory, "seed");
}
