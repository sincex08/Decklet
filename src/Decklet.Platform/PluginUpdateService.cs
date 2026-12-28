using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Decklet.Platform;

/// <summary>
/// One release listed in the plugin update index (<c>plugins-dist/index.json</c>, published
/// next to the plugin zips). Property names are those of the JSON document.
/// </summary>
/// <param name="Id">Plugin id, equal to the <c>id</c> in the release's plugin.json.</param>
/// <param name="Version">Release version (<c>Major.Minor.Patch[.Build]</c>).</param>
/// <param name="MinHostVersion">Lowest host version the release loads on; null for no limit.</param>
/// <param name="Url">Absolute download URL of the release zip.</param>
/// <param name="Sha256">Lower- or upper-case hex SHA-256 of the zip bytes.</param>
/// <param name="Size">Zip size in bytes; 0 when the index does not say.</param>
/// <param name="Notes">Optional release notes.</param>
/// <param name="Name">Display name as declared in the release's plugin.json; null when the index omits it.</param>
/// <param name="Description">Description from plugin.json; null when the index omits it.</param>
public sealed record PluginReleaseInfo(
    string Id,
    string Version,
    string? MinHostVersion,
    string Url,
    string Sha256,
    long Size,
    string? Notes,
    string? Name = null,
    string? Description = null);

/// <summary>The parsed update index.</summary>
public sealed record PluginUpdateIndex(DateTimeOffset? GeneratedAt, IReadOnlyList<PluginReleaseInfo> Plugins);

/// <summary>A release newer than the installed copy of a plugin this host can load.</summary>
public sealed record PluginUpdateCandidate(PluginReleaseInfo Release, string InstalledVersion);

/// <summary>What the index means for this install; every list is ordered by plugin id.</summary>
/// <param name="Updates">Installed plugins with a newer release the running host can load.</param>
/// <param name="Incompatible">Installed plugins with a newer release that needs a newer host.</param>
/// <param name="NotInstalled">Releases of plugins that are not installed at all.</param>
public sealed record PluginUpdateReport(
    IReadOnlyList<PluginUpdateCandidate> Updates,
    IReadOnlyList<PluginReleaseInfo> Incompatible,
    IReadOnlyList<PluginReleaseInfo> NotInstalled);

/// <summary>Why a check or install failed, so the UI can decide how loudly to report it.</summary>
public enum PluginUpdateFailure
{
    /// <summary>The index could not be fetched (offline, timeout, HTTP error).</summary>
    Network,
    /// <summary>The index or one of its entries is malformed.</summary>
    Format,
    /// <summary>A downloaded zip did not match the published hash or size.</summary>
    Integrity,
    /// <summary>The host refused to install the downloaded zip.</summary>
    Install,
}

public sealed class PluginUpdateException : Exception
{
    public PluginUpdateFailure Failure { get; }
    public string? PluginId { get; }

    public PluginUpdateException(PluginUpdateFailure failure, string message, Exception? inner = null, string? pluginId = null)
        : base(message, inner)
    {
        Failure = failure;
        PluginId = pluginId;
    }

    /// <summary>Short localised heading for a dialog showing this failure.</summary>
    public string Title => Failure switch
    {
        PluginUpdateFailure.Network => "网络错误",
        PluginUpdateFailure.Format => "更新索引无效",
        PluginUpdateFailure.Integrity => "插件包校验失败",
        PluginUpdateFailure.Install => "插件安装失败",
        _ => "插件更新失败",
    };
}

/// <summary>Parses <c>index.json</c>. Unknown properties are ignored so the format can grow.</summary>
public static class PluginUpdateIndexParser
{
    /// <summary>
    /// Expected shape:
    /// <code>
    /// { "generatedAt": "2026-12-25T06:00:00Z",
    ///   "plugins": [ { "id": "decklet.runcmd", "version": "1.0.2", "minHostVersion": "1.0.1",
    ///                   "url": "https://…/decklet.runcmd-1.0.2.zip", "sha256": "…64 hex…", "size": 24700 } ] }
    /// </code>
    /// Entries with a malformed field are skipped and reported through <paramref name="warnings"/>;
    /// a document without a <c>plugins</c> array throws <see cref="PluginUpdateException"/>.
    /// </summary>
    public static PluginUpdateIndex Parse(string json, out IReadOnlyList<string> warnings)
    {
        var warned = new List<string>();
        warnings = warned;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"更新索引不是合法 JSON：{ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("plugins", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                throw new PluginUpdateException(PluginUpdateFailure.Format, "更新索引缺少 plugins 数组。");
            }

            DateTimeOffset? generatedAt = null;
            if (doc.RootElement.TryGetProperty("generatedAt", out var g)
                && g.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(g.GetString(), out var stamp))
            {
                generatedAt = stamp;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var releases = new List<PluginReleaseInfo>();
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var label = $"plugins[{index++}]";
                try
                {
                    var release = ParseEntry(element, label);
                    if (!seen.Add(release.Id))
                    {
                        warned.Add($"{label}: duplicate id '{release.Id}' ignored.");
                        continue;
                    }

                    releases.Add(release);
                }
                catch (PluginUpdateException ex)
                {
                    warned.Add(ex.Message);
                }
            }

            releases.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            return new PluginUpdateIndex(generatedAt, releases);
        }
    }

    private static PluginReleaseInfo ParseEntry(JsonElement e, string label)
    {
        if (e.ValueKind != JsonValueKind.Object)
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: entry is not an object.");

        var id = RequireString(e, "id", label).Trim();
        if (id.Length == 0)
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: id is empty.");

        var version = RequireString(e, "version", label).Trim();
        if (!IsVersion(version))
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: version '{version}' is not Major.Minor.Patch[.Build].");

        string? minHost = null;
        if (e.TryGetProperty("minHostVersion", out var m) && m.ValueKind == JsonValueKind.String)
        {
            minHost = m.GetString()!.Trim();
            if (minHost.Length == 0) minHost = null;
            else if (!IsVersion(minHost))
                throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: minHostVersion '{minHost}' is not a version.");
        }

        var url = RequireString(e, "url", label).Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: url '{url}' is not an absolute http(s) URL.");

        var sha = RequireString(e, "sha256", label).Trim();
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: sha256 must be 64 hex characters.");

        long size = 0;
        if (e.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) && n >= 0)
            size = n;

        string? notes = null;
        if (e.TryGetProperty("notes", out var no) && no.ValueKind == JsonValueKind.String)
            notes = no.GetString();

        string? name = OptionalString(e, "name");
        string? description = OptionalString(e, "description");

        return new PluginReleaseInfo(id, version, minHost, url, sha, size, notes, name, description);
    }

    private static string? OptionalString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static string RequireString(JsonElement e, string name, string label)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : throw new PluginUpdateException(PluginUpdateFailure.Format, $"{label}: '{name}' is missing or not a string.");

    private static readonly System.Text.RegularExpressions.Regex VersionPattern = new(@"^\d+(\.\d+){2,3}$");

    /// <summary>Major.Minor.Patch[.Build], the format build-plugins.ps1 enforces on plugin.json.</summary>
    public static bool IsVersion(string s) => VersionPattern.IsMatch(s);
}

/// <summary>
/// Checks the published plugin index against the installed plugins and installs newer
/// releases through <see cref="PluginHost.InstallFromArchive"/>. Networking is confined to
/// <see cref="CheckAsync"/> and <see cref="InstallAsync"/>; everything in between is pure
/// (<see cref="Evaluate"/>) so the decision rules are unit-tested without a server.
/// </summary>
public sealed class PluginUpdateService : IDisposable
{
    /// <summary>Default index location: the rolling <c>plugins</c> release of the public repo.</summary>
    public const string DefaultIndexUrl = "https://github.com/sincex08/Decklet/releases/download/plugins/index.json";

    /// <summary>Largest zip we ever expect for a plugin; guards against a wrong URL serving something else.</summary>
    public const long MaxDownloadBytes = 64L * 1024 * 1024;

    private readonly PluginHost _host;
    private readonly HttpClient _http;
    private readonly bool _ownsHandler;

    public PluginUpdateService(PluginHost host, HttpMessageHandler? handler = null, Uri? indexUrl = null)
    {
        _host = host;
        _ownsHandler = handler is null;
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Decklet/{PluginHost.HostVersion.ToString(3)}");
        IndexUrl = indexUrl ?? new Uri(DefaultIndexUrl);
    }

    /// <summary>Where <c>index.json</c> is fetched from.</summary>
    public Uri IndexUrl { get; set; }

    /// <summary>Set by the App to surface non-fatal warnings (skipped index entries).</summary>
    public event Action<string>? Warning;

    // ── Pure decision logic ─────────────────────────────────────────────────

    /// <summary>
    /// Compares the index with the installed plugins. A release counts as an update when its
    /// version is higher than the installed one and its <c>minHostVersion</c> is at most the
    /// running host's version; a higher-version release that needs a newer host is reported
    /// separately so the UI can say "update Decklet first". The installed version comes from
    /// <see cref="PluginInfo.Version"/> (plugin.json), never from the assembly.
    /// </summary>
    public static PluginUpdateReport Evaluate(PluginUpdateIndex index, IReadOnlyList<PluginInfo> installed, Version hostVersion)
    {
        var byId = new Dictionary<string, PluginInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in installed)
            byId.TryAdd(p.Id, p);

        var updates = new List<PluginUpdateCandidate>();
        var incompatible = new List<PluginReleaseInfo>();
        var notInstalled = new List<PluginReleaseInfo>();

        foreach (var release in index.Plugins)
        {
            if (!byId.TryGetValue(release.Id, out var plugin))
            {
                notInstalled.Add(release);
                continue;
            }

            if (CompareVersions(release.Version, plugin.Version) <= 0)
                continue;

            if (release.MinHostVersion is { } min && CompareVersions(min, hostVersion.ToString(3)) > 0)
            {
                incompatible.Add(release);
                continue;
            }

            updates.Add(new PluginUpdateCandidate(release, plugin.Version));
        }

        return new PluginUpdateReport(updates, incompatible, notInstalled);
    }

    /// <summary>
    /// Orders two Major.Minor.Patch[.Build] strings; missing parts count as 0 so
    /// <c>1.2</c>, <c>1.2.0</c> and <c>1.2.0.0</c> compare equal (unlike <see cref="Version"/>).
    /// </summary>
    public static int CompareVersions(string a, string b)
    {
        static int[] Parts(string s)
        {
            var v = Version.Parse(s);
            return [v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)];
        }

        var pa = Parts(a);
        var pb = Parts(b);
        for (var i = 0; i < 4; i++)
        {
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        }
        return 0;
    }

    // ── Networking ──────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches and parses the index, then evaluates it against the host's loaded plugins.
    /// Throws <see cref="PluginUpdateException"/> (Network / Format) — callers log it and
    /// move on; a failed check never blocks startup or the panel.
    /// </summary>
    public async Task<PluginUpdateReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        var json = await DownloadStringAsync(IndexUrl, cancellationToken).ConfigureAwait(false);
        var index = PluginUpdateIndexParser.Parse(json, out var warnings);
        foreach (var w in warnings)
            Warning?.Invoke(w);

        IReadOnlyList<PluginInfo> installed;
        try
        {
            installed = _host.LoadedPlugins.ToList();
        }
        catch (InvalidOperationException)
        {
            // A reload is swapping the provider set; treat the instant as "nothing installed".
            installed = [];
        }

        return Evaluate(index, installed, PluginHost.HostVersion);
    }

    /// <summary>
    /// Downloads the release zip, verifies SHA-256 (and size when the index states one) and
    /// hands it to <see cref="PluginHost.InstallOrUpdateFromArchive"/> — an installed plugin of
    /// the same id is replaced, a new one installed. The temp file is always removed.
    /// </summary>
    public async Task<PluginOperationResult> InstallAsync(
        PluginReleaseInfo release,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "decklet-plugin-update", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, $"{release.Id}-{release.Version}.zip");

        try
        {
            // No ConfigureAwait(false): the host's plugin dictionaries are not thread-safe, so
            // the install must run on the caller's thread just like a manual install does.
            await DownloadToFileAsync(new Uri(release.Url, UriKind.Absolute), zipPath, release.Sha256, release.Size, progress, cancellationToken);

            PluginOperationResult result;
            try
            {
                result = _host.InstallOrUpdateFromArchive(zipPath);
            }
            catch (Exception ex)
            {
                throw new PluginUpdateException(PluginUpdateFailure.Install, ex.Message, ex, release.Id);
            }

            if (!result.Success)
                throw new PluginUpdateException(PluginUpdateFailure.Install, result.Message, pluginId: release.Id);

            return result;
        }
        catch (PluginUpdateException ex)
        {
            // Download-side failures carry no plugin id; make sure every failure from here does.
            throw ex.PluginId is null
                ? new PluginUpdateException(ex.Failure, ex.Message, ex.InnerException, release.Id)
                : ex;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            throw new PluginUpdateException(
                PluginUpdateFailure.Network,
                ex is TaskCanceledException && !cancellationToken.IsCancellationRequested
                    ? "下载插件超时。"
                    : $"下载插件失败：{ex.Message}",
                ex,
                release.Id);
        }
        finally
        {
            TryDeleteFolder(tempDir);
        }
    }

    /// <summary>
    /// Deletes a temp folder, retrying briefly: on Windows an antivirus or the indexer may
    // still hold the just-written zip for a moment. A leftover temp folder is harmless.
    /// </summary>
    private static void TryDeleteFolder(string dir)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(50 * (attempt + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (attempt + 1)); }
        }
    }

    private async Task<string> DownloadStringAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            throw AsNetworkFailure("获取插件更新索引失败", ex, ct);
        }
    }

    private async Task DownloadToFileAsync(Uri uri, string path, string sha256, long expectedSize, IProgress<long>? progress, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes)
                        throw new PluginUpdateException(PluginUpdateFailure.Integrity, "下载的插件超过大小上限，已放弃。");

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    progress?.Report(total);
                }

                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PluginUpdateException(PluginUpdateFailure.Integrity, $"插件包校验失败（SHA-256 不匹配），已放弃安装。");
                if (expectedSize > 0 && total != expectedSize)
                    throw new PluginUpdateException(PluginUpdateFailure.Integrity, $"插件包大小与索引不符（{total} 字节，索引 {expectedSize} 字节），已放弃安装。");
            }
        }
        catch (PluginUpdateException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            throw AsNetworkFailure("下载插件失败", ex, ct);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var body = string.Empty;
        try { body = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim(); }
        catch { /* body is only for the message */ }
        if (body.Length > 200) body = body[..200];

        throw new HttpRequestException(
            $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd() + (body.Length > 0 ? $" — {body}" : ""),
            null,
            response.StatusCode);
    }

    private static PluginUpdateException AsNetworkFailure(string what, Exception ex, CancellationToken ct)
    {
        if (ex is TaskCanceledException && !ct.IsCancellationRequested)
            return new PluginUpdateException(PluginUpdateFailure.Network, $"{what}：超时。", ex);

        if (ex is TaskCanceledException)
            return new PluginUpdateException(PluginUpdateFailure.Network, $"{what}：已取消。", ex);

        return new PluginUpdateException(PluginUpdateFailure.Network, $"{what}：{ex.Message}", ex);
    }

    public void Dispose()
    {
        if (_ownsHandler) _http.Dispose();
    }
}
