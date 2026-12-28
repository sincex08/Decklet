using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

/// <summary>
/// Tests for <see cref="PluginUpdateService"/>: index parsing, the update decision rules,
/// and the networked paths (check / download / verify / install) against a fake handler.
/// </summary>
public sealed class PluginUpdateServiceTests : IDisposable
{
    private const string IndexUrl = "https://example.invalid/plugins/index.json";
    private const string PluginId = "test.plugin.upd";

    private readonly string _root;
    private readonly string _pluginsDir;

    public PluginUpdateServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "decklet-platform-tests", Guid.NewGuid().ToString("N"));
        _pluginsDir = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose() => TryDelete(_root);

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string Manifest(string id, string version) => $$"""
        {
          "id": "{{id}}",
          "name": "Update test plugin",
          "version": "{{version}}",
          "author": "Test Author",
          "description": "test",
          "minHostVersion": "1.0.0",
          "permissions": []
        }
        """;

    /// <summary>Zips the files of <paramref name="sourceDir"/> into a fresh in-memory zip.</summary>
    private static byte[] BuildZip(string sourceDir)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
            }
        }

        return stream.ToArray();
    }

    private static byte[] BuildPluginZip(string id, string version)
    {
        var dir = Path.Combine(Path.GetTempPath(), "decklet-platform-tests", "zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "plugin.json"), Manifest(id, version), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "payload.txt"), "payload " + version);
            return BuildZip(dir);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static string Entry(string id, string version, string url, string sha, string? extra = null)
        => $$"""
            { "id": "{{id}}", "version": "{{version}}", "url": "{{url}}", "sha256": "{{sha}}"{{(extra is null ? "" : ", " + extra)}} }
            """;

    private static string Index(params string[] entries)
        => "{ \"generatedAt\": \"2026-12-25T06:00:00Z\", \"plugins\": [" + string.Join(", ", entries) + "] }";

    private static PluginReleaseInfo Release(string version = "2.0.0", string? minHost = null, string sha = HashOfEmpty, long size = 0)
        => new(PluginId, version, minHost, $"https://example.invalid/{PluginId}-{version}.zip", sha, size, null);

    private const string HashOfEmpty = "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855";

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static PluginInfo Info(string id, string version) => new(
        id, id, version, "Test Author", "test", Array.Empty<string>(), Path.Combine("plugins", id), Path.Combine("plugins", id, id + ".dll"), true);

    /// <summary>
    /// Serves canned responses and records requests. A 404 for any URL not in
    /// <paramref name="routes"/>; each route value is consumed once so a second
    /// request to the same URL also 404s.
    /// </summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Dictionary<Uri, (int Status, byte[] Body, string ContentType)> _routes;
        public List<HttpRequestMessage> Requests { get; } = new();

        public FakeHandler(Dictionary<Uri, (int, byte[], string)> routes) => _routes = routes;

        public static FakeHandler Json(Uri uri, string json) => new(new() { [uri] = (200, Encoding.UTF8.GetBytes(json), "application/json") });

        public static FakeHandler Bytes(Uri uri, byte[] bytes) => new(new() { [uri] = (200, bytes, "application/zip") });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_routes.TryGetValue(request.RequestUri!, out var route))
            {
                _routes.Remove(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)route.Status)
                {
                    Content = new ByteArrayContent(route.Body),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("nope") });
        }
    }

    private static void TryDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        for (var i = 0; i < 5; i++)
        {
            try { Directory.Delete(dir, recursive: true); return; }
            catch (IOException) { Thread.Sleep(50 * (i + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (i + 1)); }
        }
    }

    // ── Parser ──────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_ReadsEveryField_AndSortsById()
    {
        var json = Index(
            Entry("zeta.plugin", "1.0.0", "https://x/z.zip", HashOfEmpty, "\"size\": 123, \"notes\": \"n\", \"minHostVersion\": \"1.0.1\""),
            Entry("alpha.plugin", "2.0.0.5", "https://x/a.zip", HashOfEmpty.ToLowerInvariant()));

        var index = PluginUpdateIndexParser.Parse(json, out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(DateTimeOffset.Parse("2026-12-25T06:00:00Z"), index.GeneratedAt);
        Assert.Equal(["alpha.plugin", "zeta.plugin"], index.Plugins.Select(p => p.Id));
        var zeta = index.Plugins[1];
        Assert.Equal("1.0.0", zeta.Version);
        Assert.Equal("1.0.1", zeta.MinHostVersion);
        Assert.Equal(123, zeta.Size);
        Assert.Equal("n", zeta.Notes);
        Assert.Equal(HashOfEmpty, zeta.Sha256);
        Assert.Null(index.Plugins[0].MinHostVersion);
    }

    [Fact]
    public void Parse_SkipsMalformedEntries_AndReportsThem()
    {
        var good = Entry("good.plugin", "1.0.0", "https://x/g.zip", HashOfEmpty);
        var cases = new (string Entry, string Expect)[]
        {
            (Entry("bad.sha", "1.0.0", "https://x/b.zip", "abc"), "sha256"),
            (Entry("bad.url", "1.0.0", "not a url", HashOfEmpty), "url"),
            (Entry("bad.ver", "1.0", "https://x/b.zip", HashOfEmpty), "version"),
            (Entry("bad.min", "1.0.0", "https://x/b.zip", HashOfEmpty, "\"minHostVersion\": \"one\""), "minHostVersion"),
            (Entry("", "1.0.0", "https://x/b.zip", HashOfEmpty), "id"),
            ("{ \"version\": \"1.0.0\", \"url\": \"https://x/b.zip\", \"sha256\": \"" + HashOfEmpty + "\" }", "'id'"),
            ("[1,2]", "not an object"),
        };

        var json = Index(cases.Select(c => c.Entry).Append(good).ToArray());

        var index = PluginUpdateIndexParser.Parse(json, out var warnings);

        Assert.Single(index.Plugins);
        Assert.Equal("good.plugin", index.Plugins[0].Id);
        Assert.Equal(cases.Length, warnings.Count);
        for (var i = 0; i < cases.Length; i++)
            Assert.Contains(cases[i].Expect, warnings[i]);
    }

    [Fact]
    public void Parse_SecondEntryWithSameId_IsIgnored()
    {
        var json = Index(
            Entry(PluginId, "2.0.0", "https://x/a.zip", HashOfEmpty),
            Entry(PluginId, "3.0.0", "https://x/b.zip", HashOfEmpty));

        var index = PluginUpdateIndexParser.Parse(json, out var warnings);

        Assert.Single(index.Plugins);
        Assert.Equal("2.0.0", index.Plugins[0].Version);
        Assert.Single(warnings);
    }

    [Theory]
    [InlineData("{ }")]
    [InlineData("{ \"plugins\": 42 }")]
    [InlineData("{ \"plugins\": { \"id\": \"x\" } }")]
    public void Parse_WithoutPluginsArray_ThrowsFormat(string json)
    {
        var ex = Assert.Throws<PluginUpdateException>(() => PluginUpdateIndexParser.Parse(json, out _));
        Assert.Equal(PluginUpdateFailure.Format, ex.Failure);
    }

    [Fact]
    public void Parse_InvalidJson_ThrowsFormat()
    {
        var ex = Assert.Throws<PluginUpdateException>(() => PluginUpdateIndexParser.Parse("{ not json", out _));
        Assert.Equal(PluginUpdateFailure.Format, ex.Failure);
    }

    [Theory]
    [InlineData("1.0.0", true)]
    [InlineData("1.0.0.0", true)]
    [InlineData("0.0.1", true)]
    [InlineData("1.0", false)]
    [InlineData("1", false)]
    [InlineData("1.0.0.0.0", false)]
    [InlineData("1.0.0-beta", false)]
    [InlineData("v1.0.0", false)]
    [InlineData("", false)]
    public void IsVersion_AcceptsOnlyThreeOrFourNumericParts(string s, bool expected)
        => Assert.Equal(expected, PluginUpdateIndexParser.IsVersion(s));

    // ── Evaluate ────────────────────────────────────────────────────────────

    private static readonly Version Host = new(1, 0, 1);

    [Fact]
    public void Evaluate_NewerCompatibleRelease_IsAnUpdate()
    {
        var index = new PluginUpdateIndex(null, [Release("2.0.0", minHost: "1.0.1")]);
        var installed = new[] { Info(PluginId, "1.2.0") };

        var report = PluginUpdateService.Evaluate(index, installed, Host);

        var update = Assert.Single(report.Updates);
        Assert.Equal("2.0.0", update.Release.Version);
        Assert.Equal("1.2.0", update.InstalledVersion);
        Assert.Empty(report.Incompatible);
        Assert.Empty(report.NotInstalled);
    }

    [Theory]
    [InlineData("1.2.0")]
    [InlineData("1.0.0")]
    [InlineData("1.2.0.0")]
    public void Evaluate_SameOrOlderRelease_IsIgnored(string releaseVersion)
    {
        var index = new PluginUpdateIndex(null, [Release(releaseVersion)]);
        var installed = new[] { Info(PluginId, "1.2.0") };

        var report = PluginUpdateService.Evaluate(index, installed, Host);

        Assert.Empty(report.Updates);
        Assert.Empty(report.Incompatible);
        Assert.Empty(report.NotInstalled);
    }

    [Fact]
    public void Evaluate_NewerReleaseNeedingNewerHost_IsIncompatible()
    {
        var index = new PluginUpdateIndex(null, [Release("2.0.0", minHost: "1.0.2")]);
        var installed = new[] { Info(PluginId, "1.2.0") };

        var report = PluginUpdateService.Evaluate(index, installed, Host);

        Assert.Empty(report.Updates);
        Assert.Single(report.Incompatible);
    }

    [Fact]
    public void Evaluate_UnknownPlugin_IsNotInstalled()
    {
        var index = new PluginUpdateIndex(null, [Release("2.0.0")]);
        var installed = new[] { Info("other.plugin", "1.0.0") };

        var report = PluginUpdateService.Evaluate(index, installed, Host);

        Assert.Empty(report.Updates);
        Assert.Single(report.NotInstalled);
    }

    [Fact]
    public void Evaluate_IsCaseInsensitiveOnIds()
    {
        var release = new PluginReleaseInfo("Test.Plugin.Upd", "2.0.0", null, "https://x", HashOfEmpty, 0, null);
        var index = new PluginUpdateIndex(null, [release]);
        var installed = new[] { Info("test.plugin.upd", "1.0.0") };

        var report = PluginUpdateService.Evaluate(index, installed, Host);

        Assert.Single(report.Updates);
    }

    [Theory]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("1.2.0", "1.2.0.0", 0)]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("2.0.0", "10.0.0", -1)]
    [InlineData("1.0.0.1", "1.0.0", 1)]
    public void CompareVersions_TreatsMissingPartsAsZero(string a, string b, int expectedSign)
    {
        var actual = Math.Sign(PluginUpdateService.CompareVersions(a, b));
        Assert.Equal(expectedSign, actual);
    }

    // ── CheckAsync ──────────────────────────────────────────────────────────

    [Fact]
    public async Task CheckAsync_WithoutLoadedPlugins_ReportsEverythingAsNotInstalled()
    {
        using var host = new PluginHost(_pluginsDir);
        var uri = new Uri(IndexUrl);
        using var handler = FakeHandler.Json(uri, Index(Entry(PluginId, "2.0.0", "https://x/a.zip", HashOfEmpty)));
        using var service = new PluginUpdateService(host, handler, uri);
        service.Warning += _ => { };

        var report = await service.CheckAsync();

        Assert.Single(report.NotInstalled);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(uri, request.RequestUri);
        Assert.StartsWith("Decklet/", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task CheckAsync_WithLoadedPlugin_ReportsUpdate()
    {
        var seed = FindPluginBuild();
        if (seed is null) return; // build output not staged; nothing to load

        var dir = Path.Combine(_pluginsDir, "decklet.viewip");
        CopyFiles(seed, dir);
        using var host = new PluginHost(_pluginsDir);
        host.Reload();
        var loaded = Assert.Single(host.LoadedPlugins);

        var uri = new Uri(IndexUrl);
        using var handler = FakeHandler.Json(uri, Index(Entry(loaded.Id, "99.0.0", "https://x/a.zip", HashOfEmpty)));
        using var service = new PluginUpdateService(host, handler, uri);

        var report = await service.CheckAsync();

        Assert.Single(report.Updates);
        Assert.Equal(loaded.Version, report.Updates[0].InstalledVersion);
    }

    [Fact]
    public async Task CheckAsync_HttpError_ThrowsNetwork()
    {
        using var host = new PluginHost(_pluginsDir);
        var uri = new Uri(IndexUrl);
        using var handler = new FakeHandler(new());
        using var service = new PluginUpdateService(host, handler, uri);

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.CheckAsync());

        Assert.Equal(PluginUpdateFailure.Network, ex.Failure);
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task CheckAsync_MalformedIndex_ThrowsFormat()
    {
        using var host = new PluginHost(_pluginsDir);
        var uri = new Uri(IndexUrl);
        using var handler = FakeHandler.Json(uri, "{ \"plugins\": \"nope\" }");
        using var service = new PluginUpdateService(host, handler, uri);

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.CheckAsync());

        Assert.Equal(PluginUpdateFailure.Format, ex.Failure);
    }

    [Fact]
    public async Task CheckAsync_SkippedEntry_IsSurfacedAsWarning()
    {
        using var host = new PluginHost(_pluginsDir);
        var uri = new Uri(IndexUrl);
        using var handler = FakeHandler.Json(uri, Index(Entry("x", "1.0", "https://x/a.zip", HashOfEmpty)));
        var warnings = new List<string>();
        using var service = new PluginUpdateService(host, handler, uri);
        service.Warning += warnings.Add;

        await service.CheckAsync();

        Assert.Single(warnings);
    }

    // ── InstallAsync ────────────────────────────────────────────────────────

    [Fact]
    public async Task InstallAsync_DownloadsVerifiesAndInstalls()
    {
        var zip = BuildPluginZip(PluginId, "2.0.0");
        var release = Release("2.0.0", sha: Sha256(zip), size: zip.Length);
        using var host = new PluginHost(_pluginsDir);
        var handler = FakeHandler.Bytes(new Uri(release.Url), zip);
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));
        var progress = new List<long>();

        var result = await service.InstallAsync(release, new Progress<long>(progress.Add));

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0.0", ReadInstalledVersion(PluginId));
        Assert.Equal("payload 2.0.0", File.ReadAllText(Path.Combine(_pluginsDir, PluginId, "payload.txt")));
        Assert.Equal(release.Url, Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task InstallAsync_HashMismatch_ThrowsIntegrityAndInstallsNothing()
    {
        var zip = BuildPluginZip(PluginId, "2.0.0");
        var release = Release("2.0.0", sha: HashOfEmpty); // wrong hash
        using var host = new PluginHost(_pluginsDir);
        using var handler = FakeHandler.Bytes(new Uri(release.Url), zip);
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.InstallAsync(release));

        Assert.Equal(PluginUpdateFailure.Integrity, ex.Failure);
        Assert.Equal(PluginId, ex.PluginId);
        Assert.False(Directory.Exists(Path.Combine(_pluginsDir, PluginId)));
        Assert.Empty(host.LoadedPlugins);
    }

    [Fact]
    public async Task InstallAsync_SizeMismatch_ThrowsIntegrity()
    {
        var zip = BuildPluginZip(PluginId, "2.0.0");
        var release = Release("2.0.0", sha: Sha256(zip), size: zip.Length + 1);
        using var host = new PluginHost(_pluginsDir);
        using var handler = FakeHandler.Bytes(new Uri(release.Url), zip);
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.InstallAsync(release));

        Assert.Equal(PluginUpdateFailure.Integrity, ex.Failure);
        Assert.Contains("大小", ex.Message);
    }

    [Fact]
    public async Task InstallAsync_OversizedBody_AbortsBeforeHashing()
    {
        // MaxDownloadBytes is 64 MB; serve a chunked body that claims to be bigger than that
        // and make sure the service stops reading instead of buffering it all.
        var big = new byte[1024 * 1024];
        var release = Release("2.0.0", sha: HashOfEmpty);
        var handler = new EndlessHandler(big);
        using var host = new PluginHost(_pluginsDir);
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.InstallAsync(release));

        Assert.Equal(PluginUpdateFailure.Integrity, ex.Failure);
        Assert.False(Directory.Exists(Path.Combine(_pluginsDir, PluginId)));
    }

    [Fact]
    public async Task InstallAsync_Http404_ThrowsNetwork()
    {
        var release = Release();
        using var host = new PluginHost(_pluginsDir);
        using var handler = new FakeHandler(new());
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.InstallAsync(release));

        Assert.Equal(PluginUpdateFailure.Network, ex.Failure);
        Assert.Equal(PluginId, ex.PluginId);
    }

    [Fact]
    public async Task InstallAsync_ValidHashButNotAPluginZip_ThrowsInstall()
    {
        var garbage = Encoding.UTF8.GetBytes("this is not a zip");
        var release = Release("2.0.0", sha: Sha256(garbage));
        using var host = new PluginHost(_pluginsDir);
        using var handler = FakeHandler.Bytes(new Uri(release.Url), garbage);
        using var service = new PluginUpdateService(host, handler, new Uri(IndexUrl));

        var ex = await Assert.ThrowsAsync<PluginUpdateException>(() => service.InstallAsync(release));

        Assert.Equal(PluginUpdateFailure.Install, ex.Failure);
        Assert.False(Directory.Exists(Path.Combine(_pluginsDir, PluginId)));
    }

    private sealed class EndlessHandler : HttpMessageHandler
    {
        private readonly byte[] _chunk;
        public long BytesServed { get; private set; }

        public EndlessHandler(byte[] chunk) => _chunk = chunk;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new EndlessContent(_chunk, this) });

        private sealed class EndlessContent(byte[] chunk, EndlessHandler owner) : HttpContent
        {
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                // Stop on its own so an abandoned copy task cannot spin forever.
                while (owner.BytesServed <= PluginUpdateService.MaxDownloadBytes + 4L * chunk.Length)
                {
                    await stream.WriteAsync(chunk);
                    owner.BytesServed += chunk.Length;
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }

    private string ReadInstalledVersion(string id)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(_pluginsDir, id, "plugin.json")))
            .RootElement.GetProperty("version").GetString()!;

    /// <summary>Locates a built plugin by walking up from the test binaries.</summary>
    private static string? FindPluginBuild()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "publish-framework-dependent", "plugins", "seed", "decklet.viewip");
            if (File.Exists(Path.Combine(candidate, "plugin.json"))
                && Directory.GetFiles(candidate, "Decklet.Plugins.ViewIp.dll").Any())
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
}
