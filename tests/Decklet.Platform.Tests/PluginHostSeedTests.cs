using System.Text;
using System.Text.RegularExpressions;
using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Tests for the seed-plugin refresh rules in <see cref="PluginHost.SeedPreinstalledPlugins"/>.
/// Every test gets its own temporary plugins root whose <c>seed/</c> folder is the first seed
/// location the host scans, so no real install is touched.
/// </summary>
public sealed class PluginHostSeedTests : IDisposable
{
    private const string PluginId = "decklet.test";

    private readonly string _root;
    private readonly string _pluginsDir;
    private readonly string _seedDir;

    public PluginHostSeedTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-platform-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        _seedDir = Path.Combine(_pluginsDir, "seed", PluginId);
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose() => TryDelete(_root);

    // ── Helpers ─────────────────────────────────────────────────────────────

    private string InstalledDir => Path.Combine(_pluginsDir, PluginId);

    /// <summary>(Re)stages the seed copy of the test plugin with the given version and payload.</summary>
    private void StageSeed(string version, string payload, bool defaultEnabled = false)
    {
        if (Directory.Exists(_seedDir))
            Directory.Delete(_seedDir, recursive: true);

        Directory.CreateDirectory(_seedDir);
        File.WriteAllText(Path.Combine(_seedDir, "plugin.json"), BuildManifestJson(version, defaultEnabled), Encoding.UTF8);
        File.WriteAllText(Path.Combine(_seedDir, "payload.txt"), payload, Encoding.UTF8);
    }

    /// <summary>Writes an installed copy by hand, as if the user had installed it from a zip.</summary>
    private void WriteInstalled(string version, string payload)
    {
        Directory.CreateDirectory(InstalledDir);
        File.WriteAllText(Path.Combine(InstalledDir, "plugin.json"), BuildManifestJson(version), Encoding.UTF8);
        File.WriteAllText(Path.Combine(InstalledDir, "payload.txt"), payload, Encoding.UTF8);
    }

    private static string BuildManifestJson(string version, bool defaultEnabled = false)
    {
        var optIn = defaultEnabled ? ",\n  \"defaultEnabled\": true" : string.Empty;
        return $$"""
        {
          "id": "{{PluginId}}",
          "name": "Test plugin",
          "version": "{{version}}",
          "minHostVersion": "1.0.0"
          {{optIn}}
        }
        """;
    }

    private HashSet<string> ReadEnabledIds()
    {
        var path = Path.Combine(_pluginsDir, "enabled.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("enabled").EnumerateArray()
            .Select(e => e.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string InstalledPayload() => File.ReadAllText(Path.Combine(InstalledDir, "payload.txt"));

    private string InstalledVersion()
        => System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(InstalledDir, "plugin.json")))
            .RootElement.GetProperty("version").GetString()!;

    private string? RecordedHash()
    {
        var path = Path.Combine(_pluginsDir, "seed-manifest.json");
        if (!File.Exists(path))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty(PluginId, out var value) ? value.GetString() : null;
    }

    private static void TryDelete(string dir)
    {
        if (!Directory.Exists(dir))
            return;

        for (var i = 0; i < 5; i++)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(50 * (i + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (i + 1)); }
        }
    }

    private PluginHost CreateHost() => new(_pluginsDir);

    private static void Seed(PluginHost host) => host.SeedPreinstalledPlugins();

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

    private static void CopyFiles(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
    }

    // ── ComputeDirectoryHash ────────────────────────────────────────────────

    [Fact]
    public void DirectoryHash_IgnoresLocationAndTimestamps_ButNotContentOrNames()
    {
        var a = Path.Combine(_root, "a");
        var b = Path.Combine(_root, "b");
        Directory.CreateDirectory(Path.Combine(a, "sub"));
        Directory.CreateDirectory(Path.Combine(b, "sub"));
        File.WriteAllText(Path.Combine(a, "one.txt"), "hello");
        File.WriteAllText(Path.Combine(a, "sub", "two.txt"), "world");
        File.WriteAllText(Path.Combine(b, "sub", "two.txt"), "world");
        File.WriteAllText(Path.Combine(b, "one.txt"), "hello");
        File.SetLastWriteTimeUtc(Path.Combine(b, "one.txt"), DateTime.UtcNow.AddYears(-3));

        var hashA = PluginHost.ComputeDirectoryHash(a);
        Assert.Equal(hashA, PluginHost.ComputeDirectoryHash(b));

        File.WriteAllText(Path.Combine(b, "one.txt"), "hellO");
        Assert.NotEqual(hashA, PluginHost.ComputeDirectoryHash(b));

        File.Move(Path.Combine(b, "one.txt"), Path.Combine(b, "uno.txt"));
        File.WriteAllText(Path.Combine(b, "one.txt"), "hello");
        Assert.NotEqual(hashA, PluginHost.ComputeDirectoryHash(b));
    }

    // ── First seed ──────────────────────────────────────────────────────────

    [Fact]
    public void Seed_MissingPlugin_CopiesFolderAndRecordsHash()
    {
        StageSeed("1.0.0", "v1");
        using var host = CreateHost();

        Seed(host);

        Assert.True(File.Exists(Path.Combine(InstalledDir, "plugin.json")));
        Assert.Equal("v1", InstalledPayload());
        Assert.Equal(PluginHost.ComputeDirectoryHash(_seedDir), RecordedHash());
        Assert.DoesNotContain(PluginId, ReadEnabledIds());
    }

    // ── defaultEnabled seeds ────────────────────────────────────────────────

    [Fact]
    public void Seed_DefaultEnabled_OnFreshInstall_JoinsEnabledJson()
    {
        StageSeed("1.0.0", "v1", defaultEnabled: true);
        using var host = CreateHost();

        Seed(host);

        var enabled = ReadEnabledIds();
        Assert.Contains(PluginId, enabled);
        // Only manifests marked defaultEnabled opt in; the old hard-coded seed id is gone.
        Assert.DoesNotContain("decklet.viewip", enabled);
    }

    [Fact]
    public void Seed_DefaultEnabled_NewOnExistingInstall_IsEnabled()
    {
        // An existing installation whose enabled.json predates this plugin.
        File.WriteAllText(
            Path.Combine(_pluginsDir, "enabled.json"),
            """{"enabled":["decklet.existing"]}""",
            Encoding.UTF8);
        StageSeed("1.0.0", "v1", defaultEnabled: true);
        using var host = CreateHost();

        Seed(host);

        Assert.True(File.Exists(Path.Combine(InstalledDir, "plugin.json")));
        Assert.Contains(PluginId, ReadEnabledIds());
    }

    [Fact]
    public void Seed_DefaultEnabled_UserWhoSwitchedItOff_StaysOff()
    {
        StageSeed("1.0.0", "v1", defaultEnabled: true);
        using var host = CreateHost();
        Seed(host);
        Assert.Contains(PluginId, ReadEnabledIds());

        // The user switches it off through the settings page; the installed folder stays.
        File.WriteAllText(
            Path.Combine(_pluginsDir, "enabled.json"),
            """{"enabled":["decklet.existing"]}""",
            Encoding.UTF8);

        Seed(host);

        Assert.DoesNotContain(PluginId, ReadEnabledIds());
    }

    [Fact]
    public void Seed_IdenticalContent_LeavesFolderUntouched()
    {
        StageSeed("1.0.0", "v1");
        using var host = CreateHost();
        Seed(host);

        // No record yet (e.g. the file was lost): same content must still be left alone.
        File.Delete(Path.Combine(_pluginsDir, "seed-manifest.json"));
        var stamped = DateTime.UtcNow.AddYears(-2);
        File.SetLastWriteTimeUtc(Path.Combine(InstalledDir, "payload.txt"), stamped);

        Seed(host);

        Assert.Equal(stamped, File.GetLastWriteTimeUtc(Path.Combine(InstalledDir, "payload.txt")));
        Assert.Equal(PluginHost.ComputeDirectoryHash(_seedDir), RecordedHash());
    }

    // ── Refresh rules ───────────────────────────────────────────────────────

    /// <summary>
    /// Seeding also runs on in-session reloads; a plugin whose assembly is mapped must not
    /// have its files swapped underneath it. Uses the real staged RunCmd plugin so the dll
    /// is actually loaded.
    /// </summary>
    [Fact]
    public void Seed_PluginLoadedInSession_UpdateIsDeferredToNextLaunch()
    {
        var seed = FindRunCmdSeed();
        if (seed is null)
            return; // seed not staged in this configuration; other tests cover plumbing

        const string id = "decklet.runcmd";
        var installed = Path.Combine(_pluginsDir, id);
        CopyFiles(seed, installed);

        using var host = CreateHost();
        host.DiscoverAndLoad();
        Assert.Contains(host.LoadedPlugins, p => p.Id == id);
        var installedManifest = File.ReadAllText(Path.Combine(installed, "plugin.json"));

        // A newer build is staged while the plugin is loaded — as on an in-session reload.
        var staged = Path.Combine(_pluginsDir, "seed", id);
        CopyFiles(seed, staged);
        File.WriteAllText(
            Path.Combine(staged, "plugin.json"),
            Regex.Replace(installedManifest, @"(""version""\s*:\s*)""[^""]*""", "$1\"99.0.0\""),
            Encoding.UTF8);

        Seed(host);

        Assert.Equal(installedManifest, File.ReadAllText(Path.Combine(installed, "plugin.json")));
    }

    [Fact]
    public void Seed_HigherVersion_ReplacesEvenAModifiedCopy()
    {
        StageSeed("1.0.0", "v1");
        using var host = CreateHost();
        Seed(host);
        File.WriteAllText(Path.Combine(InstalledDir, "payload.txt"), "user edit", Encoding.UTF8);

        StageSeed("1.0.1", "v2");
        Seed(host);

        Assert.Equal("v2", InstalledPayload());
        Assert.Equal("1.0.1", InstalledVersion());
        Assert.Equal(PluginHost.ComputeDirectoryHash(_seedDir), RecordedHash());
    }

    [Fact]
    public void Seed_SameVersion_NewContent_UntouchedCopy_IsReplaced()
    {
        StageSeed("1.0.0", "v1");
        using var host = CreateHost();
        Seed(host);

        StageSeed("1.0.0", "v2");
        Seed(host);

        Assert.Equal("v2", InstalledPayload());
        Assert.Equal(PluginHost.ComputeDirectoryHash(_seedDir), RecordedHash());
    }

    [Fact]
    public void Seed_SameVersion_NewContent_ModifiedCopy_IsKept()
    {
        StageSeed("1.0.0", "v1");
        using var host = CreateHost();
        Seed(host);
        var v1Hash = RecordedHash();
        File.WriteAllText(Path.Combine(InstalledDir, "payload.txt"), "user edit", Encoding.UTF8);

        StageSeed("1.0.0", "v2");
        Seed(host);

        Assert.Equal("user edit", InstalledPayload());
        // The record still describes the copy the seed wrote, not the user's edit.
        Assert.Equal(v1Hash, RecordedHash());
        Assert.NotEqual(PluginHost.ComputeDirectoryHash(_seedDir), RecordedHash());
    }

    [Fact]
    public void Seed_LowerVersion_IsKept()
    {
        StageSeed("1.0.1", "shipped");
        WriteInstalled("1.0.2", "installed by hand");

        using var host = CreateHost();
        Seed(host);

        Assert.Equal("installed by hand", InstalledPayload());
        Assert.Equal("1.0.2", InstalledVersion());
        Assert.Null(RecordedHash());
    }

    [Fact]
    public void Seed_FolderWithoutManifest_IsReplaced()
    {
        StageSeed("1.0.0", "shipped");
        Directory.CreateDirectory(InstalledDir);
        File.WriteAllText(Path.Combine(InstalledDir, "leftover.txt"), "junk", Encoding.UTF8);

        using var host = CreateHost();
        Seed(host);

        Assert.Equal("shipped", InstalledPayload());
        Assert.False(File.Exists(Path.Combine(InstalledDir, "leftover.txt")));
    }

    [Fact]
    public void Seed_PluginUninstalledByUser_IsNotRestored()
    {
        StageSeed("1.0.0", "shipped");
        using var host = CreateHost();
        Seed(host);

        var result = host.Uninstall(PluginId);
        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(InstalledDir));

        StageSeed("1.0.1", "newer");
        Seed(host);

        Assert.False(Directory.Exists(InstalledDir));
        Assert.Null(RecordedHash());
    }

    [Fact]
    public void Seed_AfterManualInstall_SameVersionRefresh_IsKept()
    {
        StageSeed("1.0.0", "shipped v1");
        using var host = CreateHost();
        Seed(host);
        Assert.True(host.Uninstall(PluginId).Success);

        // The user installs their own build of the same version from a folder.
        var manual = Path.Combine(_root, "manual", PluginId);
        Directory.CreateDirectory(manual);
        File.WriteAllText(Path.Combine(manual, "plugin.json"), BuildManifestJson("1.0.0"), Encoding.UTF8);
        File.WriteAllText(Path.Combine(manual, "payload.txt"), "manual build", Encoding.UTF8);
        Assert.True(host.InstallFromFolder(manual).Success);

        StageSeed("1.0.0", "shipped v2");
        Seed(host);

        Assert.Equal("manual build", InstalledPayload());
    }

    // ── Retired seeds ───────────────────────────────────────────────────────

    [Fact]
    public void RetiredSeed_UntouchedCopy_IsRemovedAndForgotten()
    {
        StageSeed("1.0.0", "shipped");
        using var host = CreateHost();
        Seed(host);
        Assert.Equal("shipped", InstalledPayload());

        // The next build no longer ships this plugin: its seed folder is gone.
        Directory.Delete(Path.GetDirectoryName(_seedDir)!, recursive: true);
        Seed(host);

        Assert.False(Directory.Exists(InstalledDir));
        Assert.Null(RecordedHash());
    }

    [Fact]
    public void RetiredSeed_UserModifiedCopy_IsKept()
    {
        StageSeed("1.0.0", "shipped");
        using var host = CreateHost();
        Seed(host);

        File.WriteAllText(Path.Combine(InstalledDir, "payload.txt"), "edited by user", Encoding.UTF8);
        Directory.Delete(Path.GetDirectoryName(_seedDir)!, recursive: true);
        Seed(host);

        Assert.True(Directory.Exists(InstalledDir));
        Assert.Equal("edited by user", InstalledPayload());
    }

    [Fact]
    public void RetiredSeed_RecordWithoutInstalledFolder_IsForgotten()
    {
        StageSeed("1.0.0", "shipped");
        using var host = CreateHost();
        Seed(host);
        Assert.NotNull(RecordedHash());

        // The user deleted the folder by hand and the build dropped the plugin.
        Directory.Delete(InstalledDir, recursive: true);
        Directory.Delete(Path.GetDirectoryName(_seedDir)!, recursive: true);
        Seed(host);

        Assert.Null(RecordedHash());
    }
}
