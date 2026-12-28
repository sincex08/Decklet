using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Decklet.Platform;

/// <summary>
/// The newest published host release, as described by GitHub's <c>releases/latest</c>
/// endpoint. <see cref="DownloadUrl"/> points at the Inno Setup installer asset.
/// </summary>
public sealed record HostReleaseInfo(
    Version Version,
    string Tag,
    string DownloadUrl,
    DateTimeOffset? PublishedAt,
    long SizeBytes,
    string? Sha256,
    string NotesUrl);

public enum HostUpdateFailure
{
    /// <summary>Offline, timeout, DNS, rate-limited, or the download broke mid-way.</summary>
    Network,

    /// <summary>The API response was not what we expect (no tag, unparseable version, no installer asset).</summary>
    Format,

    /// <summary>The downloaded installer failed its SHA-256 / size check and was deleted.</summary>
    Integrity,

    /// <summary>No published release yet (HTTP 404 from <c>releases/latest</c>).</summary>
    NotFound,

    /// <summary>The installer could not be started after it was downloaded.</summary>
    Launch,
}

/// <summary>Failure of a host-update step; <see cref="Title"/> is the dialog title the UI shows.</summary>
public sealed class HostUpdateException : Exception
{
    public HostUpdateException(HostUpdateFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public HostUpdateFailure Failure { get; }

    public string Title => Failure switch
    {
        HostUpdateFailure.Network => "网络错误",
        HostUpdateFailure.Format => "更新信息无效",
        HostUpdateFailure.Integrity => "安装包校验失败",
        HostUpdateFailure.NotFound => "尚无发布版本",
        HostUpdateFailure.Launch => "无法启动安装程序",
        _ => "更新失败",
    };
}

/// <summary>
/// Checks for newer Decklet releases and downloads their installer. The release feed is
/// the repository's "latest" GitHub release (created by <c>.github/workflows/publish-host.yml</c>
/// on every <c>v*</c> tag); the installer asset name follows the installer's
/// <c>OutputBaseFilename</c> (<c>Decklet-Setup-a.b.c.exe</c>). Downloading and launching are
/// separate steps so the UI can show progress in between and the app can exit before the
/// installer takes over.
/// </summary>
public sealed class HostUpdateService : IDisposable
{
    /// <summary>Default feed: the newest non-prerelease, non-draft release of the public repo.</summary>
    public const string DefaultReleasesUrl = "https://api.github.com/repos/sincex08/Decklet/releases/latest";

    /// <summary>Largest installer we ever expect; guards against a wrong asset URL serving something else.</summary>
    public const long MaxDownloadBytes = 256L * 1024 * 1024;

    /// <summary>Asset name published by build-installer.ps1: <c>Decklet-Setup-{version}.exe</c>.</summary>
    public const string SetupAssetNameFormat = "Decklet-Setup-{0}.exe";

    /// <summary>
    /// Arguments for an in-place update: progress window without questions, never a reboot
    /// prompt, and <c>/UPDATE=1</c> so the installer re-launches Decklet afterwards and
    /// leaves the user's autostart choice alone (see installer\Decklet.iss).
    /// </summary>
    public const string UpdateInstallerArguments = "/SILENT /NORESTART /UPDATE=1";

    private readonly HttpClient _http;
    private readonly bool _ownsHandler;

    public HostUpdateService(HttpMessageHandler? handler = null, Uri? releasesUrl = null, Version? currentVersion = null)
    {
        _ownsHandler = handler is null;
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Decklet/{(currentVersion ?? PluginHost.HostVersion).ToString(3)}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        ReleasesUrl = releasesUrl ?? new Uri(DefaultReleasesUrl);
        // The host is the running Decklet.exe, i.e. the entry assembly. PluginHost.HostVersion
        // would be wrong here: it is the plugin *contract* version, which only moves when the
        // plugin ABI changes.
        CurrentVersion = Normalize(currentVersion
            ?? System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version
            ?? new Version(0, 0, 0));
    }

    /// <summary>Where the latest-release document is fetched from.</summary>
    public Uri ReleasesUrl { get; }

    /// <summary>Version of the running host; releases at or below it are not offered.</summary>
    public Version CurrentVersion { get; }

    // ── Pure decision logic ─────────────────────────────────────────────────

    /// <summary>
    /// Parses the <c>releases/latest</c> document. Throws <see cref="HostUpdateException"/>
    /// (Format) when the tag is not a version or the release carries no installer asset.
    /// </summary>
    public static HostReleaseInfo ParseLatest(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new HostUpdateException(HostUpdateFailure.Format, $"GitHub 返回的内容不是有效的 JSON：{ex.Message}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new HostUpdateException(HostUpdateFailure.Format, "GitHub 返回的内容不是发布信息对象。");

            var tag = RequireString(root, "tag_name", "release.tag_name");
            var version = ParseTag(tag);
            if (version is null)
                throw new HostUpdateException(HostUpdateFailure.Format, $"发布版本的标签「{tag}」不是有效的版本号（期望 vX.Y.Z）。");

            var assets = new List<(string Name, string Url, long Size, string? Digest)>();
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = OptionalString(a, "name");
                    var url = OptionalString(a, "browser_download_url");
                    if (name is null || url is null) continue;
                    long size = 0;
                    if (a.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s)) size = s;
                    assets.Add((name, url, size, NormalizeDigest(OptionalString(a, "digest"))));
                }
            }

            // Exact name first (what publish-host.yml uploads); any Decklet-Setup-*.exe as a
            // fallback for a release assembled by hand.
            var expected = string.Format(SetupAssetNameFormat, version.ToString(3));
            var asset = assets.FirstOrDefault(a => string.Equals(a.Name, expected, StringComparison.OrdinalIgnoreCase));
            if (asset.Name is null)
                asset = assets.FirstOrDefault(a => IsSetupAsset(a.Name));

            if (asset.Name is null)
            {
                var names = assets.Count == 0 ? "无" : string.Join("、", assets.Select(a => a.Name));
                throw new HostUpdateException(HostUpdateFailure.Format,
                    $"发布版本 {tag} 没有安装包（期望 {expected}）；该版本的附件：{names}。");
            }

            return new HostReleaseInfo(
                version,
                tag,
                asset.Url,
                DateTimeOffset.TryParse(OptionalString(root, "published_at"), out var published) ? published : null,
                asset.Size,
                asset.Digest,
                OptionalString(root, "html_url") ?? $"https://github.com/sincex08/Decklet/releases/tag/{tag}");
        }
    }

    /// <summary>Whether the published release is newer than <paramref name="currentVersion"/>.</summary>
    public static bool IsNewer(Version published, Version currentVersion)
        => Normalize(published) > Normalize(currentVersion);

    /// <summary><c>v1.2.3</c>, <c>1.2.3</c>, <c>1.2.3.4</c> → Version; anything else → null.</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim();
        if (s[0] is 'v' or 'V') s = s[1..];
        return Version.TryParse(s, out var v) ? Normalize(v) : null;
    }

    /// <summary>Three-part version (drops the revision, fills a missing build with 0).</summary>
    private static Version Normalize(Version v)
        => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static bool IsSetupAsset(string name)
        => name.StartsWith("Decklet-Setup-", StringComparison.OrdinalIgnoreCase)
           && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub's <c>digest</c> is <c>sha256:&lt;hex&gt;</c>; older assets have none.</summary>
    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        var s = digest.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) s = s["sha256:".Length..];
        return s.Length == 64 && s.All(Uri.IsHexDigit) ? s.ToUpperInvariant() : null;
    }

    private static string? OptionalString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string RequireString(JsonElement e, string name, string label)
        => OptionalString(e, name) is { } s && !string.IsNullOrWhiteSpace(s)
            ? s
            : throw new HostUpdateException(HostUpdateFailure.Format, $"发布信息缺少 {label}。");

    // ── Network ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches the latest release. Returns null when the running version is already the
    /// newest (or newer than what is published).
    /// </summary>
    public async Task<HostReleaseInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        string json;
        try
        {
            using var response = await _http.GetAsync(ReleasesUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new HostUpdateException(HostUpdateFailure.NotFound, "仓库还没有发布任何版本。");
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HostUpdateException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            throw AsNetworkFailure("获取主程序更新信息失败", ex, cancellationToken);
        }

        var release = ParseLatest(json);
        return IsNewer(release.Version, CurrentVersion) ? release : null;
    }

    /// <summary>
    /// Downloads the installer of <paramref name="release"/> into <paramref name="targetDir"/>
    /// (<c>Decklet-Setup-&lt;version&gt;.exe</c>), verifying SHA-256 when the release
    /// announced a digest and the size when it announced one. Returns the file path.
    /// </summary>
    public async Task<string> DownloadAsync(HostReleaseInfo release, string targetDir, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(targetDir);
        var path = Path.Combine(targetDir, string.Format(SetupAssetNameFormat, release.Version.ToString(3)));
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }

        try
        {
            using var response = await _http.GetAsync(new Uri(release.DownloadUrl), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes)
                        throw new HostUpdateException(HostUpdateFailure.Integrity, "下载的安装包超过大小上限，已放弃。");

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report(total);
                }

                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (release.Sha256 is { } expected && !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    throw new HostUpdateException(HostUpdateFailure.Integrity, "安装包校验失败（SHA-256 不匹配），已放弃安装。");
                if (release.SizeBytes > 0 && total != release.SizeBytes)
                    throw new HostUpdateException(HostUpdateFailure.Integrity, $"安装包大小与发布信息不符（{total} 字节，应为 {release.SizeBytes} 字节），已放弃安装。");
            }
        }
        catch (HostUpdateException)
        {
            TryDeleteFile(path);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            TryDeleteFile(path);
            throw AsNetworkFailure("下载安装包失败", ex, cancellationToken);
        }

        return path;
    }

    /// <summary>
    /// Starts the downloaded installer for an in-place update and returns immediately; the
    /// caller must exit right after so the installer can replace the program files (the
    /// installer also closes any Decklet still running and re-launches it when done).
    /// </summary>
    public static Process StartInstaller(string installerPath, string? arguments = null)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(installerPath, arguments ?? UpdateInstallerArguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? Environment.CurrentDirectory,
            }) ?? throw new HostUpdateException(HostUpdateFailure.Launch, "安装程序没有启动。");
        }
        catch (Exception ex) when (ex is not HostUpdateException)
        {
            throw new HostUpdateException(HostUpdateFailure.Launch, $"无法启动安装程序：{ex.Message}", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (IOException) { Thread.Sleep(50 * (attempt + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (attempt + 1)); }
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var body = string.Empty;
        try { body = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim(); }
        catch { /* body is only for the message */ }
        if (body.Length > 200) body = body[..200];

        // Unauthenticated GitHub API calls are capped per IP; the headers say so before the
        // body does, and "rate limit" is far more actionable than "403 Forbidden".
        if (response.StatusCode == HttpStatusCode.Forbidden
            && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.FirstOrDefault() == "0")
        {
            throw new HostUpdateException(HostUpdateFailure.Network, "GitHub API 请求次数已达上限，请稍后再试。");
        }

        throw new HttpRequestException(
            $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd() + (body.Length > 0 ? $" — {body}" : ""),
            null,
            response.StatusCode);
    }

    private static HostUpdateException AsNetworkFailure(string what, Exception ex, CancellationToken ct)
    {
        if (ex is TaskCanceledException && !ct.IsCancellationRequested)
            return new HostUpdateException(HostUpdateFailure.Network, $"{what}：超时。", ex);

        if (ex is TaskCanceledException)
            return new HostUpdateException(HostUpdateFailure.Network, $"{what}：已取消。", ex);

        return new HostUpdateException(HostUpdateFailure.Network, $"{what}：{ex.Message}", ex);
    }

    public void Dispose()
    {
        if (_ownsHandler) _http.Dispose();
    }
}
