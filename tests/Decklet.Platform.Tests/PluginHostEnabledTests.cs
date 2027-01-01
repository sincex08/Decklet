using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Verifies the enable/disable toggle chain that the settings UI calls into:
/// SetPluginEnabled must persist enabled.json AND rebuild the exposed action providers.
/// Uses the real staged RunCmd plugin so provider registration is exercised end to end.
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

    /// <summary>Locates the staged RunCmd seed by walking up from the test binaries.</summary>
    private static string? FindRunCmdSeed()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "publish-framework-dependent", "plugins", "seed", "decklet.runcmd");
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
        var seed = FindRunCmdSeed();
        if (seed is null)
            return; // seed not staged in this configuration; other tests cover plumbing

        const string id = "decklet.runcmd";
        CopyDir(seed, Path.Combine(_pluginsDir, id));

        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();

        Assert.Contains(host.LoadedPlugins, p => p.Id == id);
        // RunCmd is not default-enabled; switch it on to exercise the same toggle chain.
        var enabled = host.SetPluginEnabled(id, true);
        Assert.True(enabled.Success, enabled.Message);
        Assert.True(host.IsPluginEnabled(id));
        // RunCmd exposes one action per configured command (the default IP command on a
        // fresh profile), so the exact action ids depend on the user's command list.
        string[] RunCmdActions() => host.ActionProviders.Keys
            .Where(k => k.StartsWith(id + ".", StringComparison.Ordinal))
            .ToArray();
        var actionsWhileEnabled = RunCmdActions();
        Assert.NotEmpty(actionsWhileEnabled);

        // Disable: provider must disappear and enabled.json must be updated.
        var off = host.SetPluginEnabled(id, false);
        Assert.True(off.Success, off.Message);
        Assert.False(host.IsPluginEnabled(id));
        Assert.Empty(RunCmdActions());

        var json = File.ReadAllText(Path.Combine(_pluginsDir, "enabled.json"));
        Assert.DoesNotContain(id, json);

        // Re-enable: provider returns.
        var on = host.SetPluginEnabled(id, true);
        Assert.True(on.Success, on.Message);
        Assert.True(host.IsPluginEnabled(id));
        Assert.Equal(actionsWhileEnabled, RunCmdActions());
    }
}
