using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decklet.Core;
using Decklet.Platform;

namespace Decklet.App.Services;

/// <summary>
/// Result of the last host check, persisted so the next run can offer "下载并安装"
/// without waiting for the network. The release carries everything the download needs
/// (URL, size, digest); the installer is verified against it anyway.
/// </summary>
public sealed record HostUpdateSummary(DateTimeOffset LastCheckUtc, HostReleaseInfo? Latest);

/// <summary>
/// Owns the one <see cref="HostUpdateService"/> for the process: checks (on demand from the
/// settings page and once in the background after startup), remembers the result on disk,
/// and runs the download → installer hand-off. Events may be raised from a worker thread —
/// UI subscribers marshal to their dispatcher.
/// </summary>
public sealed class HostUpdateCoordinator : IDisposable
{
    private readonly HostUpdateService _service;
    private readonly string _statePath;
    private readonly Action<string, string?> _startInstaller;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private bool _isChecking;
    private bool _isDownloading;
    private int _downloadPercent = -1;
    private string? _installerPath;

    public HostUpdateCoordinator(
        string statePath,
        HttpMessageHandler? handler = null,
        Uri? releasesUrl = null,
        Version? currentVersion = null,
        Action<string, string?>? startInstaller = null)
    {
        _statePath = statePath;
        // Injectable so tests (and a dry run) can observe the hand-off without launching setup.
        _startInstaller = startInstaller ?? ((path, args) => HostUpdateService.StartInstaller(path, args).Dispose());
        _service = new HostUpdateService(handler, releasesUrl, currentVersion);
        Cached = ReadState();
        // A persisted "latest" that this build already contains is not an update. This is the
        // normal state right after upgrading: 1.0.1 cached "latest 1.0.2", we now are 1.0.2.
        if (Cached is { Latest: { } stale } && !HostUpdateService.IsNewer(stale.Version, _service.CurrentVersion))
            Cached = Cached with { Latest = null };
    }

    /// <summary>The underlying service, for callers that need the raw check/download API.</summary>
    public HostUpdateService Service => _service;

    /// <summary>Result of the last check in this process; null until one ran.</summary>
    public HostReleaseInfo? Available { get; private set; }

    /// <summary>Last check result as persisted (from an earlier run) or just computed.</summary>
    public HostUpdateSummary? Cached { get; private set; }

    /// <summary>True once a check finished in this process (so "no result" means "no check").</summary>
    public bool CheckedThisProcess { get; private set; }

    /// <summary>Version this process reports to the feed.</summary>
    public Version CurrentVersion => _service.CurrentVersion;

    /// <summary>
    /// The release the UI should offer: this process's result, else the persisted one. Null
    /// means "nothing known to install" (up to date, never checked, or the check failed).
    /// </summary>
    public HostReleaseInfo? LatestKnown => CheckedThisProcess ? Available : Cached?.Latest;

    public bool IsChecking
    {
        get { lock (_stateLock) return _isChecking; }
        private set { lock (_stateLock) _isChecking = value; }
    }

    public bool IsDownloading
    {
        get { lock (_stateLock) return _isDownloading; }
        private set { lock (_stateLock) _isDownloading = value; }
    }

    /// <summary>Download progress 0–100, or -1 while nothing is being downloaded.</summary>
    public int DownloadPercent
    {
        get { lock (_stateLock) return _downloadPercent; }
        private set { lock (_stateLock) _downloadPercent = value; }
    }

    /// <summary>Installer downloaded in this process, if any.</summary>
    public string? InstallerPath
    {
        get { lock (_stateLock) return _installerPath; }
        private set { lock (_stateLock) _installerPath = value; }
    }

    /// <summary>Raised after any of the properties above changed.</summary>
    public event EventHandler? Changed;

    // ── Checks ─────────────────────────────────────────────────────────────

    /// <summary>Checks unless one already ran in this process. Returns null when skipped or up to date.</summary>
    public async Task<HostReleaseInfo?> CheckIfStaleAsync(TimeSpan maxAge)
    {
        if (CheckedThisProcess || IsChecking) return Available;
        if (Cached is { } c && DateTimeOffset.UtcNow - c.LastCheckUtc < maxAge) return c.Latest;
        return await CheckNowAsync().ConfigureAwait(false);
    }

    /// <summary>Fetches the latest release. Throws <see cref="HostUpdateException"/>; state is updated either way.</summary>
    public async Task<HostReleaseInfo?> CheckNowAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsChecking) return Available;
            IsChecking = true;
            RaiseChanged();
            try
            {
                var release = await _service.CheckAsync().ConfigureAwait(false);
                Available = release;
                CheckedThisProcess = true;
                Cached = new HostUpdateSummary(DateTimeOffset.UtcNow, release);
                WriteState(Cached);
                return release;
            }
            finally
            {
                IsChecking = false;
                RaiseChanged();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Checks once, <paramref name="delay"/> after now, unless a recent result exists. Meant for
    /// startup: failures are logged, never shown. Runs on the thread pool. Raises
    /// <see cref="FoundUpdate"/> (once, on a worker thread) when a newer version exists.
    /// </summary>
    public event Action<HostReleaseInfo>? FoundUpdate;

    public void StartBackgroundCheck(TimeSpan delay, TimeSpan maxAge)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (CheckedThisProcess || IsChecking) return;

                if (Cached is { } c && DateTimeOffset.UtcNow - c.LastCheckUtc < maxAge)
                {
                    Log.Info($"Host updates: last check {c.LastCheckUtc.LocalDateTime:g} is recent; skipping.");
                    // A version found by the previous run is still news to this session's tray.
                    if (c.Latest is { } pending) FoundUpdate?.Invoke(pending);
                    return;
                }

                var release = await CheckNowAsync().ConfigureAwait(false);
                if (release is null)
                {
                    Log.Info("Host updates: this is the latest version.");
                    return;
                }

                Log.Info($"Host updates: version {release.Version} available at {release.DownloadUrl}");
                FoundUpdate?.Invoke(release);
            }
            catch (HostUpdateException ex)
            {
                Log.Warn($"Host update check skipped: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Error("Host update check failed unexpectedly.", ex);
            }
        });
    }

    // ── Download + install ─────────────────────────────────────────────────

    /// <summary>
    /// Downloads <paramref name="release"/>, verifies it, then starts the installer. The
    /// caller must exit the application as soon as this returns. Returns the installer path.
    /// </summary>
    public async Task<string> DownloadAndInstallAsync(HostReleaseInfo release)
    {
        IsDownloading = true;
        DownloadPercent = release.SizeBytes > 0 ? 0 : -1;
        RaiseChanged();
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "decklet-update");
            IProgress<long>? bytes = release.SizeBytes <= 0 ? null : new InlineProgress<long>(b =>
            {
                DownloadPercent = (int)Math.Min(100, b * 100 / release.SizeBytes);
                RaiseChanged();
            });

            var path = await _service.DownloadAsync(release, dir, bytes).ConfigureAwait(false);
            InstallerPath = path;
            DownloadPercent = 100;
            RaiseChanged();

            Log.Info($"Host update: installer downloaded to {path}; launching.");
            _startInstaller(path, HostUpdateService.UpdateInstallerArguments);
            return path;
        }
        finally
        {
            IsDownloading = false;
            RaiseChanged();
        }
    }

    // ── State file ─────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new VersionJsonConverter() },
    };

    /// <summary>System.Text.Json has no built-in Version support on every target; store it as "a.b.c".</summary>
    private sealed class VersionJsonConverter : JsonConverter<Version>
    {
        public override Version? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.TokenType == JsonTokenType.String && Version.TryParse(reader.GetString(), out var v) ? v : null;

        public override void Write(Utf8JsonWriter writer, Version value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString(3));
    }

    private HostUpdateSummary? ReadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            var dto = JsonSerializer.Deserialize<HostUpdateSummary>(File.ReadAllText(_statePath), JsonOptions);
            return dto?.LastCheckUtc is { } when ? dto with { LastCheckUtc = when } : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Host update state unreadable, ignoring: {ex.Message}");
            return null;
        }
    }

    private void WriteState(HostUpdateSummary summary)
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(summary, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Warn($"Host update state not saved: {ex.Message}");
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    public void Dispose() => _service.Dispose();
}
