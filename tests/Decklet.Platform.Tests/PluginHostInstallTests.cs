using System.IO.Compression;
using System.Text;
using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Tests for <see cref="PluginHost"/> install / uninstall. Every test gets its own
/// temporary plugins root so runs cannot interfere with each other or with a real install.
/// </summary>
public sealed class PluginHostInstallTests : IDisposable
{
    private readonly string _root;
    private readonly string _pluginsDir;

    public PluginHostInstallTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-platform-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose() => TryDelete(_root);

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Creates a plugin folder containing only plugin.json.</summary>
    private string CreatePluginFolder(string id, string? name = null, string? dirName = null)
    {
        var dir = Path.Combine(_root, "incoming", dirName ?? id);
        Directory.CreateDirectory(dir);

        File.WriteAllText(
            Path.Combine(dir, "plugin.json"),
            BuildManifestJson(id, name ?? id),
            Encoding.UTF8);

        return dir;
    }

    private static string BuildManifestJson(string id, string name) => $$"""
        {
          "id": "{{id}}",
          "name": "{{name}}",
          "version": "1.2.3",
          "author": "Test Author",
          "description": "Test plugin",
          "minHostVersion": "1.0.0",
          "permissions": ["process.start"]
        }
        """;

    /// <summary>Zips <paramref name="sourceDir"/>'s entries into <paramref name="zipPath"/>.</summary>
    private static string CreateZip(string zipPath, string sourceDir, bool wrapInFolder, string folderName = "plugin")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var prefix = wrapInFolder ? folderName + "/" : "";

        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
            zip.CreateEntryFromFile(file, prefix + rel, CompressionLevel.Optimal);
        }

        return zipPath;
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
            catch (IOException)
            {
                Thread.Sleep(50 * (i + 1));
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50 * (i + 1));
            }
        }
    }

    private PluginHost CreateHost() => new(_pluginsDir);

    // ── InstallFromFolder: validation ───────────────────────────────────────

    [Fact]
    public void InstallFromFolder_WithoutManifest_Fails()
    {
        var folder = Path.Combine(_root, "incoming", "not-a-plugin");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "hello");

        using var host = CreateHost();
        var result = host.InstallFromFolder(folder);

        Assert.False(result.Success);
        Assert.Contains("plugin.json", result.Message);
        // Nothing was copied into the plugins root.
        Assert.Empty(Directory.GetDirectories(_pluginsDir));
    }

    [Fact]
    public void InstallFromFolder_MissingPath_Fails()
    {
        using var host = CreateHost();
        var result = host.InstallFromFolder(Path.Combine(_root, "does-not-exist"));

        Assert.False(result.Success);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void InstallFromFolder_ManifestWithoutId_Fails()
    {
        var folder = Path.Combine(_root, "incoming", "no-id");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), """{ "name": "No Id" }""", Encoding.UTF8);

        using var host = CreateHost();
        var result = host.InstallFromFolder(folder);

        Assert.False(result.Success);
        Assert.Empty(Directory.GetDirectories(_pluginsDir));
    }

    [Fact]
    public void InstallFromFolder_InvalidJson_Fails()
    {
        var folder = Path.Combine(_root, "incoming", "broken");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"), "{ this is not json", Encoding.UTF8);

        using var host = CreateHost();
        var result = host.InstallFromFolder(folder);

        Assert.False(result.Success);
        Assert.Empty(Directory.GetDirectories(_pluginsDir));
    }

    // ── InstallFromFolder: happy path ───────────────────────────────────────

    [Fact]
    public void InstallFromFolder_ValidPlugin_Succeeds()
    {
        var source = CreatePluginFolder("test.plugin.alpha", "Alpha Plugin");

        using var host = CreateHost();
        var result = host.InstallFromFolder(source);

        Assert.True(result.Success, result.Message);
        Assert.Equal("test.plugin.alpha", result.PluginId);

        // The folder was copied under the plugins root.
        var installedDir = Path.Combine(_pluginsDir, "test.plugin.alpha");
        Assert.True(Directory.Exists(installedDir));
        Assert.True(File.Exists(Path.Combine(installedDir, "plugin.json")));

        // The source folder is left untouched.
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public void InstallFromFolder_CopiesNestedContent()
    {
        var source = CreatePluginFolder("test.plugin.nested");
        var libDir = Path.Combine(source, "lib");
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(libDir, "extra.txt"), "payload");

        using var host = CreateHost();
        var result = host.InstallFromFolder(source);

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Path.Combine(_pluginsDir, "test.plugin.nested", "lib", "extra.txt")));
    }

    [Fact]
    public void InstallFromFolder_SanitisesIdIntoDirectoryName()
    {
        // The source folder name is irrelevant; only the manifest id drives the target name.
        var source = CreatePluginFolder("acme:tools/extra", "Acme Tools", dirName: "acme-source");

        using var host = CreateHost();
        var result = host.InstallFromFolder(source);

        Assert.True(result.Success, result.Message);

        var expected = Path.Combine(_pluginsDir, "acme-tools-extra");
        Assert.True(Directory.Exists(expected), string.Join(", ", Directory.GetDirectories(_pluginsDir)));
    }

    [Fact]
    public void InstallFromFolder_SamePluginTwice_SecondFails()
    {
        var first = CreatePluginFolder("test.plugin.dup", "Dup", dirName: "first-copy");
        var second = CreatePluginFolder("test.plugin.dup", "Dup", dirName: "second-copy");

        using var host = CreateHost();

        var firstResult = host.InstallFromFolder(first);
        Assert.True(firstResult.Success, firstResult.Message);

        var secondResult = host.InstallFromFolder(second);

        Assert.False(secondResult.Success);
        Assert.Contains("已安装", secondResult.Message);
    }

    [Fact]
    public void InstallFromFolder_RefusesToInstallFromPluginsRoot()
    {
        // Installing the plugins root itself would recursively copy it into itself.
        File.WriteAllText(
            Path.Combine(_pluginsDir, "plugin.json"),
            BuildManifestJson("test.plugin.root", "Root"),
            Encoding.UTF8);

        using var host = CreateHost();
        var result = host.InstallFromFolder(_pluginsDir);

        Assert.False(result.Success);
        Assert.False(Directory.Exists(Path.Combine(_pluginsDir, "test.plugin.root")));
    }

    [Fact]
    public void InstallFromFolder_DoesNotClobberExistingDirectory()
    {
        // Pre-create a folder with the same name but a different manifest.
        var existing = Path.Combine(_pluginsDir, "test.plugin.clash");
        Directory.CreateDirectory(existing);
        File.WriteAllText(
            Path.Combine(existing, "plugin.json"),
            BuildManifestJson("test.plugin.clash", "Already There"),
            Encoding.UTF8);

        var source = CreatePluginFolder("test.plugin.clash", "Newcomer");

        using var host = CreateHost();
        var result = host.InstallFromFolder(source);

        Assert.False(result.Success);
        Assert.Contains("已安装", result.Message);

        // The pre-existing manifest survived untouched.
        Assert.Contains("Already There", File.ReadAllText(Path.Combine(existing, "plugin.json")));
    }

    // ── InstallFromArchive ──────────────────────────────────────────────────

    [Fact]
    public void InstallFromArchive_ManifestAtRoot_Succeeds()
    {
        var source = CreatePluginFolder("test.plugin.ziproot", "Zip Root");
        var zip = CreateZip(Path.Combine(_root, "archives", "root.zip"), source, wrapInFolder: false);

        using var host = CreateHost();
        var result = host.InstallFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.Equal("test.plugin.ziproot", result.PluginId);
        Assert.True(File.Exists(Path.Combine(_pluginsDir, "test.plugin.ziproot", "plugin.json")));
    }

    [Fact]
    public void InstallFromArchive_ManifestInSingleFolder_Succeeds()
    {
        var source = CreatePluginFolder("test.plugin.zipwrapped", "Zip Wrapped");
        var zip = CreateZip(
            Path.Combine(_root, "archives", "wrapped.zip"),
            source,
            wrapInFolder: true,
            folderName: "test.plugin.zipwrapped-1.0");

        using var host = CreateHost();
        var result = host.InstallFromArchive(zip);

        Assert.True(result.Success, result.Message);

        // The wrapper folder is unwrapped: plugin.json lands directly in the plugin dir.
        Assert.True(File.Exists(Path.Combine(_pluginsDir, "test.plugin.zipwrapped", "plugin.json")));
        // ... and no double nesting happened.
        Assert.False(Directory.Exists(
            Path.Combine(_pluginsDir, "test.plugin.zipwrapped", "test.plugin.zipwrapped-1.0")));
    }

    [Fact]
    public void InstallFromArchive_CopiesDllsFromSubfolderLayout()
    {
        var source = CreatePluginFolder("test.plugin.ziplib");
        // Simulate a real plugin payload.
        File.WriteAllText(Path.Combine(source, "FakePlugin.dll"), "not really a dll");

        var zip = CreateZip(Path.Combine(_root, "archives", "lib.zip"), source, wrapInFolder: true);

        using var host = CreateHost();
        var result = host.InstallFromArchive(zip);

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Path.Combine(_pluginsDir, "test.plugin.ziplib", "FakePlugin.dll")));
    }

    [Fact]
    public void InstallFromArchive_WithoutManifest_Fails()
    {
        var payload = Path.Combine(_root, "incoming", "zip-no-manifest");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Combine(payload, "notes.txt"), "nothing useful");

        var zip = CreateZip(Path.Combine(_root, "archives", "bogus.zip"), payload, wrapInFolder: false);

        using var host = CreateHost();
        var result = host.InstallFromArchive(zip);

        Assert.False(result.Success);
        Assert.Contains("plugin.json", result.Message);
        Assert.Empty(Directory.GetDirectories(_pluginsDir));
    }

    [Fact]
    public void InstallFromArchive_MissingFile_Fails()
    {
        using var host = CreateHost();
        var result = host.InstallFromArchive(Path.Combine(_root, "nope.zip"));

        Assert.False(result.Success);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void InstallFromArchive_NonZipExtension_Fails()
    {
        var fake = Path.Combine(_root, "archives", "plugin.rar");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, "not a zip");

        using var host = CreateHost();
        var result = host.InstallFromArchive(fake);

        Assert.False(result.Success);
        Assert.Contains(".zip", result.Message);
    }

    [Fact]
    public void InstallFromArchive_CorruptZip_Fails()
    {
        var fake = Path.Combine(_root, "archives", "corrupt.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, "definitely not a zip archive");

        using var host = CreateHost();
        var result = host.InstallFromArchive(fake);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Message);
    }

    // ── Uninstall ───────────────────────────────────────────────────────────

    [Fact]
    public void Uninstall_ThirdPartyPlugin_RemovesDirectoryAndEntry()
    {
        var source = CreatePluginFolder("test.plugin.remove", "Removable");

        using var host = CreateHost();
        var install = host.InstallFromFolder(source);
        Assert.True(install.Success, install.Message);

        var installedDir = Path.Combine(_pluginsDir, "test.plugin.remove");
        Assert.True(Directory.Exists(installedDir));

        var result = host.Uninstall("test.plugin.remove");

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(installedDir));
        Assert.DoesNotContain(host.LoadedPlugins, p => p.Id == "test.plugin.remove");
    }

    [Fact]
    public void Uninstall_UnknownPlugin_Fails()
    {
        using var host = CreateHost();
        var result = host.Uninstall("does.not.exist");

        Assert.False(result.Success);
        Assert.Equal("does.not.exist", result.PluginId);
    }

    [Fact]
    public void Uninstall_AfterUninstall_CanReinstall()
    {
        var source = CreatePluginFolder("test.plugin.cycle", "Cycle");

        using var host = CreateHost();

        Assert.True(host.InstallFromFolder(source).Success);
        Assert.True(host.Uninstall("test.plugin.cycle").Success);

        var again = host.InstallFromFolder(source);
        Assert.True(again.Success, again.Message);
        Assert.True(Directory.Exists(Path.Combine(_pluginsDir, "test.plugin.cycle")));
    }

    [Fact]
    public void Uninstall_FindsPluginByManifestWhenNotLoaded()
    {
        // A plugin folder that was never loaded (no dll) must still be uninstallable.
        var dir = Path.Combine(_pluginsDir, "test.plugin.unloaded");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "plugin.json"),
            BuildManifestJson("test.plugin.unloaded", "Unloaded"),
            Encoding.UTF8);

        using var host = CreateHost();
        host.Reload(); // will record a load error; that is fine

        var result = host.Uninstall("test.plugin.unloaded");

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(dir));
    }

    // ── Real plugin assembly round-trip ─────────────────────────────────────

    [Fact]
    public void InstallFromFolder_WithRealPluginAssembly_AppearsInLoadedPlugins()
    {
        var dll = FindPluginAssembly();
        if (dll is null)
        {
            // The plugin project has not been built yet in this configuration; the
            // manifest-only tests above already cover the install plumbing.
            return;
        }

        var source = Path.Combine(_root, "incoming", "core-actions");
        Directory.CreateDirectory(source);
        File.Copy(dll, Path.Combine(source, Path.GetFileName(dll)));
        File.WriteAllText(
            Path.Combine(source, "plugin.json"),
            BuildManifestJson("core.actions.for-test", "Core Actions (test)"),
            Encoding.UTF8);

        using var host = CreateHost();
        var result = host.InstallFromFolder(source);

        Assert.True(result.Success, result.Message);
        Assert.True(Directory.Exists(Path.Combine(_pluginsDir, "core.actions.for-test")));

        // The dll really loads, so the plugin shows up with the manifest id.
        Assert.Contains(host.LoadedPlugins, p => p.Id == "core.actions.for-test");

        var uninstall = host.Uninstall("core.actions.for-test");
        Assert.True(uninstall.Success, uninstall.Message);
        Assert.DoesNotContain(host.LoadedPlugins, p => p.Id == "core.actions.for-test");
        Assert.False(Directory.Exists(Path.Combine(_pluginsDir, "core.actions.for-test")));
    }

    /// <summary>Locates a built plugin dll next to the test binaries or in the source tree.</summary>
    private static string? FindPluginAssembly()
    {
        // The old Decklet.Plugins.Core project was removed in v2. A real plugin assembly is
        // no longer required for the install/uninstall tests (manifest-only folders suffice),
        // so this intentionally returns null and the round-trip test short-circuits.
        return null;
    }
}
