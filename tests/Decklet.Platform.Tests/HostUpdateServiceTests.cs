using System.Net;
using System.Security.Cryptography;
using System.Text;
using Decklet.Platform;
using Xunit;

namespace Decklet.Platform.Tests;

public class HostUpdateServiceTests
{
    private static readonly Uri Feed = new("https://feed.test/releases/latest");
    private static readonly Uri AssetUrl = new("https://feed.test/download/Decklet-Setup-1.2.0.exe");
    private static readonly Version Current = new(1, 0, 2);

    private static string ReleaseJson(
        string tag = "v1.2.0",
        string assetName = "Decklet-Setup-1.2.0.exe",
        string assetUrl = "https://feed.test/download/Decklet-Setup-1.2.0.exe",
        long size = 1234,
        string? digest = null) => $$"""
        {
          "tag_name": "{{tag}}",
          "html_url": "https://github.com/sincex08/Decklet/releases/tag/{{tag}}",
          "published_at": "2026-12-28T02:00:00Z",
          "assets": [
            { "name": "plugins-index.json", "size": 10, "browser_download_url": "https://feed.test/x" },
            { "name": "{{assetName}}", "size": {{size}}, "browser_download_url": "{{assetUrl}}"
              {{(digest is null ? "" : $", \"digest\": \"{digest}\"")}} }
          ]
        }
        """;

    // ── ParseLatest ───────────────────────────────────────────────────────────

    [Fact]
    public void ParseLatest_PicksTheExactSetupAsset_AndNormalizesDigest()
    {
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(new byte[1])).ToLowerInvariant();

        var release = HostUpdateService.ParseLatest(ReleaseJson(digest: digest));

        Assert.Equal(new Version(1, 2, 0), release.Version);
        Assert.Equal("v1.2.0", release.Tag);
        Assert.Equal(AssetUrl.ToString(), release.DownloadUrl);
        Assert.Equal(1234, release.SizeBytes);
        Assert.Equal(digest["sha256:".Length..].ToUpperInvariant(), release.Sha256);
        Assert.NotNull(release.PublishedAt);
        Assert.Equal("https://github.com/sincex08/Decklet/releases/tag/v1.2.0", release.NotesUrl);
    }

    [Fact]
    public void ParseLatest_FallsBackToAnyDeckletSetupAsset_WhenTheExactNameIsMissing()
    {
        var release = HostUpdateService.ParseLatest(ReleaseJson(assetName: "Decklet-Setup-win-x64.exe"));

        Assert.Equal(AssetUrl.ToString(), release.DownloadUrl);
        Assert.Null(release.Sha256);
    }

    [Fact]
    public void ParseLatest_IgnoresAMalformedDigest()
    {
        var release = HostUpdateService.ParseLatest(ReleaseJson(digest: "sha256:not-hex"));

        Assert.Null(release.Sha256);
    }

    [Fact]
    public void ParseLatest_WithoutAnySetupAsset_ThrowsFormat()
    {
        var ex = Assert.Throws<HostUpdateException>(
            () => HostUpdateService.ParseLatest(ReleaseJson(assetName: "Decklet-portable.zip")));

        Assert.Equal(HostUpdateFailure.Format, ex.Failure);
        Assert.Contains("Decklet-Setup-1.2.0.exe", ex.Message);
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("v1.x")]
    [InlineData("")]
    public void ParseLatest_WithANonVersionTag_ThrowsFormat(string tag)
    {
        var json = $$"""{ "tag_name": "{{tag}}", "assets": [] }""";

        var ex = Assert.Throws<HostUpdateException>(() => HostUpdateService.ParseLatest(json));

        Assert.Equal(HostUpdateFailure.Format, ex.Failure);
    }

    [Fact]
    public void ParseLatest_WithoutTagName_ThrowsFormat()
    {
        var ex = Assert.Throws<HostUpdateException>(() => HostUpdateService.ParseLatest("""{ "assets": [] }"""));

        Assert.Equal(HostUpdateFailure.Format, ex.Failure);
        Assert.Contains("tag_name", ex.Message);
    }

    [Fact]
    public void ParseLatest_WithNonJson_ThrowsFormat()
    {
        var ex = Assert.Throws<HostUpdateException>(() => HostUpdateService.ParseLatest("<html>rate limited</html>"));

        Assert.Equal(HostUpdateFailure.Format, ex.Failure);
    }

    // ── Version rules ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("V1.2", "1.2.0")]
    [InlineData("1.2.3.4", "1.2.3")]
    [InlineData(" plugins-v1", null)]
    [InlineData("v1.2.3-beta", null)]
    public void ParseTag_NormalizesToThreeParts(string? tag, string? expected)
    {
        var version = HostUpdateService.ParseTag(tag);

        Assert.Equal(expected is null ? null : new Version(expected), version);
    }

    [Theory]
    [InlineData("1.0.10", "1.0.9", true)]
    [InlineData("1.0.9", "1.0.10", false)]
    [InlineData("1.0.2", "1.0.2", false)]
    [InlineData("1.0.2.0", "1.0.2", false)]
    // The revision is dropped: the installer name and the GitHub tag only carry a.b.c.
    [InlineData("1.0.3.7", "1.0.3", false)]
    public void IsNewer_ComparesNumerically_NotLexically(string published, string current, bool expected)
    {
        Assert.Equal(expected, HostUpdateService.IsNewer(new Version(published), new Version(current)));
    }

    // ── CheckAsync ────────────────────────────────────────────────────────────

    [Fact]
    public async Task CheckAsync_WhenAPublishedVersionIsNewer_ReturnsIt_AndSendsGithubHeaders()
    {
        var handler = FakeHandler.Json(Feed, ReleaseJson());
        using var service = new HostUpdateService(handler, Feed, Current);

        var release = await service.CheckAsync();

        Assert.NotNull(release);
        Assert.Equal(new Version(1, 2, 0), release!.Version);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(Feed, request.RequestUri);
        Assert.Equal("Decklet/1.0.2", request.Headers.UserAgent.ToString());
        Assert.Contains(request.Headers.Accept, a => a.MediaType == "application/vnd.github+json");
    }

    [Fact]
    public async Task CheckAsync_WhenUpToDate_ReturnsNull()
    {
        using var service = new HostUpdateService(FakeHandler.Json(Feed, ReleaseJson(tag: "v1.0.2")), Feed, Current);

        Assert.Null(await service.CheckAsync());
    }

    [Fact]
    public async Task CheckAsync_WhenRunningANewerBuild_ReturnsNull()
    {
        using var service = new HostUpdateService(FakeHandler.Json(Feed, ReleaseJson(tag: "v1.0.1")), Feed, Current);

        Assert.Null(await service.CheckAsync());
    }

    [Fact]
    public async Task CheckAsync_WhenTheRepoHasNoRelease_ThrowsNotFound()
    {
        using var service = new HostUpdateService(new FakeHandler(new()), Feed, Current);

        var ex = await Assert.ThrowsAsync<HostUpdateException>(() => service.CheckAsync());

        Assert.Equal(HostUpdateFailure.NotFound, ex.Failure);
        Assert.Equal("尚无发布版本", ex.Title);
    }

    [Fact]
    public async Task CheckAsync_WhenRateLimited_ThrowsNetwork()
    {
        var handler = new FakeHandler(new() { [Feed] = (403, Encoding.UTF8.GetBytes("""{"message":"API rate limit exceeded"}""")) });
        using var service = new HostUpdateService(handler, Feed, Current);

        var ex = await Assert.ThrowsAsync<HostUpdateException>(() => service.CheckAsync());

        Assert.Equal(HostUpdateFailure.Network, ex.Failure);
        Assert.Equal("网络错误", ex.Title);
    }

    // ── DownloadAsync ─────────────────────────────────────────────────────────

    private static HostReleaseInfo Release(byte[] payload, bool withDigest = true, bool wrongSize = false)
        => new(
            new Version(1, 2, 0),
            "v1.2.0",
            AssetUrl.ToString(),
            null,
            wrongSize ? payload.Length + 1 : payload.Length,
            withDigest ? Convert.ToHexString(SHA256.HashData(payload)) : null,
            "https://github.com/sincex08/Decklet/releases/tag/v1.2.0");

    [Fact]
    public async Task DownloadAsync_WritesTheInstaller_ReportsProgress_AndVerifiesDigest()
    {
        var payload = Encoding.UTF8.GetBytes("MZ fake setup payload, long enough to be a few bytes");
        var handler = FakeHandler.Bytes(AssetUrl, payload);
        using var service = new HostUpdateService(handler, Feed, Current);
        var dir = Path.Combine(Path.GetTempPath(), "decklet-host-tests-" + Guid.NewGuid().ToString("N"));
        var reports = new List<long>();

        try
        {
            var path = await service.DownloadAsync(Release(payload), dir, new InlineProgress(reports.Add));

            Assert.Equal(Path.Combine(dir, "Decklet-Setup-1.2.0.exe"), path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(new[] { (long)payload.Length }, reports);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task DownloadAsync_WhenTheDigestDoesNotMatch_ThrowsIntegrity_AndRemovesTheFile()
    {
        var payload = Encoding.UTF8.GetBytes("corrupted");
        var tampered = Encoding.UTF8.GetBytes("tampered!");
        var handler = FakeHandler.Bytes(AssetUrl, tampered);
        using var service = new HostUpdateService(handler, Feed, Current);
        var dir = Path.Combine(Path.GetTempPath(), "decklet-host-tests-" + Guid.NewGuid().ToString("N"));

        try
        {
            var ex = await Assert.ThrowsAsync<HostUpdateException>(
                () => service.DownloadAsync(Release(payload), dir));

            Assert.Equal(HostUpdateFailure.Integrity, ex.Failure);
            Assert.False(File.Exists(Path.Combine(dir, "Decklet-Setup-1.2.0.exe")));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task DownloadAsync_WhenTheSizeDoesNotMatch_ThrowsIntegrity()
    {
        var payload = Encoding.UTF8.GetBytes("some setup");
        using var service = new HostUpdateService(FakeHandler.Bytes(AssetUrl, payload), Feed, Current);
        var dir = Path.Combine(Path.GetTempPath(), "decklet-host-tests-" + Guid.NewGuid().ToString("N"));

        try
        {
            var ex = await Assert.ThrowsAsync<HostUpdateException>(
                () => service.DownloadAsync(Release(payload, withDigest: false, wrongSize: true), dir));

            Assert.Equal(HostUpdateFailure.Integrity, ex.Failure);
            Assert.Contains("大小", ex.Message);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task DownloadAsync_WithoutADigest_AcceptsAnyContentOfTheRightSize()
    {
        var payload = Encoding.UTF8.GetBytes("legacy asset without digest");
        using var service = new HostUpdateService(FakeHandler.Bytes(AssetUrl, payload), Feed, Current);
        var dir = Path.Combine(Path.GetTempPath(), "decklet-host-tests-" + Guid.NewGuid().ToString("N"));

        try
        {
            var path = await service.DownloadAsync(Release(payload, withDigest: false), dir);

            Assert.True(File.Exists(path));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task DownloadAsync_WhenTheAssetIsMissing_ThrowsNetwork_AndLeavesNoFile()
    {
        var payload = Encoding.UTF8.GetBytes("never served");
        using var service = new HostUpdateService(new FakeHandler(new()), Feed, Current);
        var dir = Path.Combine(Path.GetTempPath(), "decklet-host-tests-" + Guid.NewGuid().ToString("N"));

        try
        {
            var ex = await Assert.ThrowsAsync<HostUpdateException>(
                () => service.DownloadAsync(Release(payload), dir));

            Assert.Equal(HostUpdateFailure.Network, ex.Failure);
            Assert.Empty(Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>());
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // ── Installer hand-off contract ───────────────────────────────────────────

    [Fact]
    public void UpdateInstallerArguments_MatchTheIssUpdateParameter()
    {
        Assert.Equal("/SILENT /NORESTART /UPDATE=1", HostUpdateService.UpdateInstallerArguments);
        Assert.Equal("Decklet-Setup-{0}.exe", HostUpdateService.SetupAssetNameFormat);
        Assert.Contains("/releases/latest", HostUpdateService.DefaultReleasesUrl, StringComparison.OrdinalIgnoreCase);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private sealed class InlineProgress(Action<long> callback) : IProgress<long>
    {
        public void Report(long value) => callback(value);
    }

    /// <summary>Canned responses by URL; unknown URLs get a 404, like the plugin tests' handler.</summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Dictionary<Uri, (int Status, byte[] Body)> _routes;

        public FakeHandler(Dictionary<Uri, (int, byte[])> routes) => _routes = routes;

        public static FakeHandler Json(Uri uri, string json) => new(new() { [uri] = (200, Encoding.UTF8.GetBytes(json)) });

        public static FakeHandler Bytes(Uri uri, byte[] bytes) => new(new() { [uri] = (200, bytes) });

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_routes.TryGetValue(request.RequestUri!, out var route))
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)route.Status) { Content = new ByteArrayContent(route.Body) });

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
}
