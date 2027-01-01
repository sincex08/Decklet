using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Tests for <see cref="PluginHost.InstallOrUpdateFromArchive"/> — the updater's entry point,
/// which swaps an installed plugin folder for a new version instead of refusing like a plain
/// install does. Every test gets its own temporary plugins root.
/// </summary>
public sealed class PluginHostUpdateTests : IDisposable
{
    private const string PluginId = "decklet.update-test";

    private readonly string _root;
    private readonly string _pluginsDir;

    public PluginHostUpdateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-platform-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
            return;

        for (var i = 0; i < 5; i++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(50 * (i + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (i + 1)); }
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private string InstalledDir => Path.Combine(_pluginsDir, PluginId);

    private static string ManifestJson(string version, string name = "Update test plugin") => $$"""
        {
          "id": "{{PluginId}}",
          "name": "{{name}}",
          "version": "{{version}}",
          "minHostVersion": "1.0.0"
        }
        """;

    /// <summary>Writes a plugin folder with plugin.json, payload.txt and any extra files.</summary>
    private static void WritePluginFolder(string dir, string version, string payload, params string[] extraFiles)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), ManifestJson(version), Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "payload.txt"), payload, Encoding.UTF8);
        foreach (var extra in extraFiles)
        {
            var fullPath = Path.Combine(dir, extra);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "stale", Encoding.UTF8);
        }
    }

    /// <summary>Zips a freshly written plugin folder; <c>wrapper</c> nests it one level deep.</summary>
    private string BuildZip(string fileName, string version, string payload, bool wrapper = false)
    {
        var buildDir = Path.Combine(_root, "build", Guid.NewGuid().ToString("N"));
        var pluginDir = wrapper ? Path.Combine(buildDir, PluginId) : buildDir;
        WritePluginFolder(pluginDir, version, payload);

        var zipPath = Path.Combine(_root, fileName);
        ZipFile.CreateFromDirectory(buildDir, zipPath);
        return zipPath;
    }

    private string InstalledVersion()
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(InstalledDir, "plugin.json")))
            .RootElement.GetProperty("version").GetString()!;

    private string InstalledPayload() => File.ReadAllText(Path.Combine(InstalledDir, "payload.txt"));

    private string[] StagingDirs()
        => Directory.Exists(_pluginsDir)
            ? Directory.GetDirectories(_pluginsDir, ".update-*")
            : [];

    // ── Replacement ─────────────────────────────────────────────────────────

    [Fact]
    public void Update_ReplacesInstalledFolder_AndReportsNewVersion()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v2.zip", "2.0.0", "new", wrapper: true);

        var result = host.InstallOrUpdateFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.Equal(PluginId, result.PluginId);
        Assert.Contains("2.0.0", result.Message);
        Assert.Contains("Update test plugin", result.Message);
        Assert.Equal("2.0.0", InstalledVersion());
        Assert.Equal("new", InstalledPayload());
        Assert.Empty(StagingDirs());
    }

    [Fact]
    public void Update_RemovesFilesThatTheNewVersionNoLongerShips()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old", "obsolete.dll", Path.Combine("sub", "obsolete.txt"));
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v2.zip", "2.0.0", "new");

        Assert.True(host.InstallOrUpdateFromArchive(zip).Success);

        Assert.False(File.Exists(Path.Combine(InstalledDir, "obsolete.dll")));
        Assert.False(Directory.Exists(Path.Combine(InstalledDir, "sub")));
    }

    [Fact]
    public void Update_KeepsEnabledState_BecauseItIsKeyedById()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        File.WriteAllText(Path.Combine(_pluginsDir, "enabled.json"), $$"""{ "enabled": ["{{PluginId}}"] }""");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        Assert.True(host.IsPluginEnabled(PluginId));

        var zip = BuildZip("v2.zip", "2.0.0", "new");
        Assert.True(host.InstallOrUpdateFromArchive(zip).Success);

        Assert.True(host.IsPluginEnabled(PluginId));
    }

    [Fact]
    public void PlainInstall_StillRefusesToOverwrite_AnInstalledPlugin()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v2.zip", "2.0.0", "new");

        var result = host.InstallFromArchive(zip);

        Assert.False(result.Success);
        Assert.Contains("已安装", result.Message);
        Assert.Equal("1.0.0", InstalledVersion());
        Assert.Equal("old", InstalledPayload());
    }

    [Fact]
    public void Update_FindsInstalledFolder_WhoseNameDiffersFromTheId()
    {
        // A folder renamed by hand still counts as installed: the manifest id decides.
        WritePluginFolder(Path.Combine(_pluginsDir, "renamed-by-user"), "1.0.0", "old");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v2.zip", "2.0.0", "new");

        var result = host.InstallOrUpdateFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0.0", ReadVersion(Path.Combine(_pluginsDir, "renamed-by-user")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(_pluginsDir, "renamed-by-user", "payload.txt")));
        Assert.False(Directory.Exists(InstalledDir));
    }

    [Fact]
    public void Update_WhenPluginIsNotInstalled_InstallsItNormally_AndEnabled()
    {
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v1.zip", "1.0.0", "fresh");

        var result = host.InstallOrUpdateFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.Contains("安装成功", result.Message);
        Assert.Equal("1.0.0", InstalledVersion());
        Assert.Equal("fresh", InstalledPayload());

        // Installing is the user asking for the plugin: it comes up switched on, and the
        // choice is persisted so the next launch agrees.
        Assert.True(host.IsPluginEnabled(PluginId));
        Assert.Contains(PluginId, ReadEnabledList());
    }

    [Fact]
    public void PlainInstall_FreshPlugin_IsEnabledByDefault()
    {
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var zip = BuildZip("v1.zip", "1.0.0", "fresh");

        Assert.True(host.InstallFromArchive(zip).Success);

        Assert.True(host.IsPluginEnabled(PluginId));
        Assert.Contains(PluginId, ReadEnabledList());
    }

    [Fact]
    public void Update_OfADisabledPlugin_KeepsItDisabled()
    {
        // Turning a plugin off is an explicit user decision; updating it must not undo that.
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        Assert.False(host.IsPluginEnabled(PluginId));

        var zip = BuildZip("v2.zip", "2.0.0", "new");
        Assert.True(host.InstallOrUpdateFromArchive(zip).Success);

        Assert.False(host.IsPluginEnabled(PluginId));
        Assert.DoesNotContain(PluginId, ReadEnabledList());
    }

    private string[] ReadEnabledList()
    {
        var path = Path.Combine(_pluginsDir, "enabled.json");
        Assert.True(File.Exists(path), "enabled.json should exist after an install");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("enabled")
            .EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    [Fact]
    public void Update_WithBrokenArchive_FailsAndKeepsTheInstalledVersion()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();

        var bad = Path.Combine(_root, "no-manifest.zip");
        using (var zip = ZipFile.Open(bad, ZipArchiveMode.Create))
        {
            zip.CreateEntry("readme.txt").Open().Close();
        }

        var result = host.InstallOrUpdateFromArchive(bad);

        Assert.False(result.Success);
        Assert.Equal("1.0.0", InstalledVersion());
        Assert.Equal("old", InstalledPayload());
    }

    // ── Crash recovery ──────────────────────────────────────────────────────

    [Fact]
    public void DiscoverAndLoad_RemovesStagingFoldersLeftByAnInterruptedUpdate()
    {
        WritePluginFolder(InstalledDir, "1.0.0", "old");
        var staging = Path.Combine(_pluginsDir, ".update-abandoned");
        WritePluginFolder(staging, "2.0.0", "half-copied");
        using var host = new PluginHost(_pluginsDir);

        host.DiscoverAndLoad();

        Assert.False(Directory.Exists(staging));
        Assert.Equal("1.0.0", InstalledVersion());
    }

    private static string ReadVersion(string dir)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "plugin.json")))
            .RootElement.GetProperty("version").GetString()!;

    // ── Real plugin with a mapped dll ───────────────────────────────────────

    /// <summary>
    /// Replaces the real RunCmd plugin while it is loaded. Exercises the part a dll-less
    /// fixture cannot: the collectible context must die so Windows lets the old dll be deleted
    /// before the staged folder is renamed into place. Skipped when the publish output that
    /// holds the seed copy has not been built.
    /// </summary>
    [Fact]
    public void Update_OfALoadedPlugin_ReleasesTheDll_AndReloadsTheNewVersion()
    {
        var seed = FindRunCmdSeed();
        if (seed is null)
            return;

        const string id = "decklet.runcmd";
        var installed = Path.Combine(_pluginsDir, id);
        CopyTree(seed, installed);
        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        Assert.Contains(host.LoadedPlugins, p => p.Id == id);

        var build = Path.Combine(_root, "build");
        CopyTree(seed, build);
        var manifestPath = Path.Combine(build, "plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["version"] = "99.0.0";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var zip = Path.Combine(_root, "runcmd-99.zip");
        ZipFile.CreateFromDirectory(build, zip);

        var result = host.InstallOrUpdateFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.Contains("99.0.0", result.Message);
        Assert.Equal("99.0.0", ReadVersion(installed));
        var reloaded = Assert.Single(host.LoadedPlugins, p => p.Id == id);
        Assert.Equal("99.0.0", reloaded.Version);
        Assert.Empty(StagingDirs());
        Assert.False(File.Exists(Path.Combine(_pluginsDir, "pending-delete.json")));
    }

    /// <summary>
    /// The runtime keys its IL image cache by file path, so a plugin that is reloaded from the
    /// folder it was first loaded from would keep running the OLD assembly after an update.
    /// Plugins therefore load from a content-addressed shadow copy: a reload of unchanged files
    /// reuses the copy, an update gets a fresh one (so the new bytes are what gets mapped), the
    /// installed files are never locked by this process, and an uninstall removes the copies.
    /// Skipped when the publish output that holds the seed copy has not been built.
    /// </summary>
    [Fact]
    public void Update_OfALoadedPlugin_LoadsFromAFreshShadowCopy_AndNeverLocksTheInstalledFiles()
    {
        var seed = FindRunCmdSeed();
        if (seed is null)
            return;

        const string id = "decklet.runcmd";
        var installed = Path.Combine(_pluginsDir, id);
        CopyTree(seed, installed);
        var copiesRoot = Path.Combine(_pluginsDir, ".shadow", id);
        var installedDll = Path.Combine(installed, "Decklet.Plugins.RunCmd.dll");

        using var host = new PluginHost(_pluginsDir);
        host.DiscoverAndLoad();
        var first = Assert.Single(host.LoadedPlugins, p => p.Id == id);

        // Loaded from a copy named after the installed folder's content hash, not from the folder.
        Assert.Equal(installed, first.PluginDirectory);
        Assert.Equal(Path.Combine(copiesRoot, PluginHost.ComputeDirectoryHash(installed)[..16]), Path.GetDirectoryName(first.AssemblyPath));
        Assert.Equal(File.ReadAllBytes(installedDll), File.ReadAllBytes(first.AssemblyPath));
        // Nothing in this process holds the installed dll: an exclusive open would fail on a mapped image.
        AssertNotLocked(installedDll);

        // Same files again → the same copy is reused (no churn on a plain reload).
        host.Reload();
        Assert.Equal(first.AssemblyPath, Assert.Single(host.LoadedPlugins, p => p.Id == id).AssemblyPath);

        var build = Path.Combine(_root, "build");
        CopyTree(seed, build);
        var manifestPath = Path.Combine(build, "plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["version"] = "99.0.0";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var zip = Path.Combine(_root, "runcmd-99.zip");
        ZipFile.CreateFromDirectory(build, zip);

        var result = host.InstallOrUpdateFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("重启", result.Message);
        var updated = Assert.Single(host.LoadedPlugins, p => p.Id == id);
        Assert.Equal(Path.Combine(copiesRoot, PluginHost.ComputeDirectoryHash(installed)[..16]), Path.GetDirectoryName(updated.AssemblyPath));
        Assert.NotEqual(first.AssemblyPath, updated.AssemblyPath);
        Assert.Equal(File.ReadAllBytes(installedDll), File.ReadAllBytes(updated.AssemblyPath));
        // The previous version's copy is gone; only the current one remains.
        var copies = Directory.GetDirectories(copiesRoot);
        var copy = Assert.Single(copies);
        Assert.Equal(Path.GetDirectoryName(updated.AssemblyPath), copy);
        Assert.Equal(File.ReadAllBytes(installedDll), File.ReadAllBytes(Path.Combine(copy, "Decklet.Plugins.RunCmd.dll")));

        Assert.True(host.Uninstall(id).Success);
        Assert.False(Directory.Exists(copiesRoot));
    }

    /// <summary>
    /// Exclusive open succeeds only when no handle (mapped image included) is held on the file.
    /// </summary>
    private static void AssertNotLocked(string path)
    {
        using var _ = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>Locates the staged RunCmd seed by walking up from the test binaries.</summary>
    private static string? FindRunCmdSeed()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "publish-framework-dependent", "plugins", "seed", "decklet.runcmd");
            if (File.Exists(Path.Combine(candidate, "plugin.json")))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.GetDirectories(src))
            CopyTree(sub, Path.Combine(dst, Path.GetFileName(sub)));
    }
}
