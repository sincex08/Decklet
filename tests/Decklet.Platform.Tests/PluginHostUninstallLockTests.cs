using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Reproduces the "Access to the path 'X.dll' is denied" uninstall failure the user saw.
/// The old implementation unloaded the collectible ALC but deleted the folder before the
/// mapped dll handle was released. These tests load a REAL plugin assembly (so Windows
/// actually maps the dll), then uninstall and assert the operation succeeds.
/// </summary>
public sealed class PluginHostUninstallLockTests : IDisposable
{
    private readonly string _root;
    private readonly string _pluginsDir;

    public PluginHostUninstallLockTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-uninstall-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose()
    {
        for (var i = 0; i < 8; i++)
        {
            try { Directory.Delete(_root, recursive: true); return; }
            catch { Thread.Sleep(50 * (i + 1)); }
        }
    }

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

    /// <summary>
    /// Load a real plugin dll into a collectible ALC, then uninstall. This is the exact
    /// scenario that produced "Demo.Plugin.dll is denied" in v1.
    /// </summary>
    [Fact]
    public void Uninstall_AfterRealAssemblyLoaded_DoesNotFailWithAccessDenied()
    {
        var seed = FindViewIpSeed();
        Assert.True(seed is not null, "viewip seed must be staged next to the repo root for this test");

        var pluginDir = Path.Combine(_pluginsDir, "decklet.viewip");
        CopyDir(seed!, pluginDir);
        Assert.True(File.Exists(Path.Combine(pluginDir, "Decklet.Plugins.ViewIp.dll")));

        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();

        // The real assembly must actually be loaded (and thus mapped on Windows).
        Assert.Contains(host.LoadedPlugins, p => p.Id == "decklet.viewip");
        Assert.Contains("decklet.viewip.show", host.ActionProviders.Keys);

        var result = host.Uninstall("decklet.viewip");

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("拒绝访问", result.Message);
        Assert.DoesNotContain("denied", result.Message.ToLowerInvariant());
        Assert.DoesNotContain("失败", result.Message);
        Assert.DoesNotContain(host.LoadedPlugins, p => p.Id == "decklet.viewip");

        // Folder should be gone (either deleted outright, or moved to pending-delete).
        var stillOnDisk = Directory.Exists(pluginDir);
        var pending = Directory.GetDirectories(Path.GetTempPath(), "decklet-pending-delete-*");
        Assert.False(stillOnDisk && pending.Length == 0,
            "plugin folder still exists and was not moved to pending-delete");
    }

    /// <summary>
    /// Uninstall, reinstall from the same folder, then uninstall again — verifies the ALC
    /// from the first load is fully released so the second cycle is clean.
    /// </summary>
    [Fact]
    public void UninstallThenReinstall_Succeeds()
    {
        var seed = FindViewIpSeed();
        Assert.True(seed is not null, "viewip seed must be staged next to the repo root for this test");

        var pluginDir = Path.Combine(_pluginsDir, "decklet.viewip");
        CopyDir(seed!, pluginDir);

        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        Assert.True(host.Uninstall("decklet.viewip").Success);

        var reinstall = host.InstallFromFolder(seed!);
        Assert.True(reinstall.Success, reinstall.Message);
        Assert.Contains(host.LoadedPlugins, p => p.Id == "decklet.viewip");

        var secondUninstall = host.Uninstall("decklet.viewip");
        Assert.True(secondUninstall.Success, secondUninstall.Message);
    }
}
