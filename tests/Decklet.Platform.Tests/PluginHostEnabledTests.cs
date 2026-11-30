using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Verifies the enable/disable toggle chain that the settings UI calls into:
/// SetPluginEnabled must persist enabled.json AND rebuild the exposed action providers.
/// Uses the real staged viewip plugin so provider registration is exercised end to end.
/// </summary>
public sealed class PluginHostEnabledTests : IDisposable
{
    private readonly string _root;
    private readonly string _pluginsDir;

    public PluginHostEnabledTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-enabled-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try { Directory.Delete(_root, recursive: true); return; }
            catch { Thread.Sleep(50 * (i + 1)); }
        }
    }

    /// <summary>Locates the staged viewip seed by walking up from the test binaries.</summary>
    private static string? FindViewIpSeed()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "publish-framework-dependent", "plugins", "seed", "decklet.viewip");
            if (File.Exists(Path.Combine(candidate, "plugin.json")))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
    }

    [Fact]
    public void SetPluginEnabled_TogglesProviderAndPersistsEnabledJson()
    {
        var seed = FindViewIpSeed();
        if (seed is null)
            return; // seed not staged in this configuration; other tests cover plumbing

        CopyDir(seed, Path.Combine(_pluginsDir, "decklet.viewip"));

        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();

        Assert.Contains(host.LoadedPlugins, p => p.Id == "decklet.viewip");
        Assert.True(host.IsPluginEnabled("decklet.viewip"));
        Assert.Contains("decklet.viewip.show", host.ActionProviders.Keys);

        // Disable: provider must disappear and enabled.json must be updated.
        var off = host.SetPluginEnabled("decklet.viewip", false);
        Assert.True(off.Success, off.Message);
        Assert.False(host.IsPluginEnabled("decklet.viewip"));
        Assert.DoesNotContain("decklet.viewip.show", host.ActionProviders.Keys);

        var json = File.ReadAllText(Path.Combine(_pluginsDir, "enabled.json"));
        Assert.DoesNotContain("decklet.viewip", json);

        // Re-enable: provider returns.
        var on = host.SetPluginEnabled("decklet.viewip", true);
        Assert.True(on.Success, on.Message);
        Assert.True(host.IsPluginEnabled("decklet.viewip"));
        Assert.Contains("decklet.viewip.show", host.ActionProviders.Keys);
    }
}
