using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decklet.Core;
using Decklet.Platform;

namespace Decklet.App.Services;

/// <summary>A plugin that has a newer release, as remembered between app runs.</summary>
public sealed record PluginUpdateSummaryEntry(string Id, string LatestVersion, string? MinHostVersion);

/// <summary>
/// Result of the last check, persisted so the next run can show "有新版本" badges without
/// waiting for the network. The full report (with download URLs) is only kept in memory
/// because installing needs a fresh index anyway.
/// </summary>
public sealed record PluginUpdateSummary(
    DateTimeOffset LastCheckUtc,
    IReadOnlyList<PluginUpdateSummaryEntry> Updates,
    IReadOnlyList<PluginUpdateSummaryEntry> Incompatible,
    IReadOnlyList<string> NotInstalled);

/// <summary>
/// Owns the one <see cref="PluginUpdateService"/> for the process: runs checks (on demand
/// from the settings page, and once in the background after startup), remembers the result
/// on disk, and installs releases. Raised events may come from a worker thread — UI
/// subscribers marshal to their dispatcher.
/// </summary>
public sealed class PluginUpdateCoordinator : IDisposable
{
    private readonly PluginUpdateService _service;
    private readonly string _statePath;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateLock = new();
    private bool _isChecking;
    private string? _installingPluginId;

    public PluginUpdateCoordinator(PluginHost host, string statePath, HttpMessageHandler? handler = null, Uri? indexUrl = null)
    {
        _statePath = statePath;
        _service = new PluginUpdateService(host, handler, indexUrl);
        _service.Warning += w => Log.Warn($"Plugin update index: {w}");
        Cached = ReadState();
    }

    /// <summary>The underlying service, for callers that need the raw check/install API.</summary>
    public PluginUpdateService Service => _service;

    /// <summary>Result of the last check in this process, with download URLs; null until one ran.</summary>
    public PluginUpdateReport? Report { get; private set; }

    /// <summary>Last check result as persisted (from an earlier run) or just computed.</summary>
    public PluginUpdateSummary? Cached { get; private set; }

    public bool IsChecking
    {
        get { lock (_stateLock) return _isChecking; }
        private set { lock (_stateLock) _isChecking = value; }
    }

    /// <summary>Plugin currently being downloaded/installed, if any.</summary>
    public string? InstallingPluginId
    {
        get { lock (_stateLock) return _installingPluginId; }
        private set { lock (_stateLock) _installingPluginId = value; }
    }

    /// <summary>Raised after <see cref="Report"/>/<see cref="Cached"/>/<see cref="IsChecking"/>/<see cref="InstallingPluginId"/> changed.</summary>
    public event EventHandler? Changed;

    // ── Queries used by the settings cards ─────────────────────────────────

    /// <summary>Newest version published for <paramref name="pluginId"/>, or null when the plugin is up to date (or unknown).</summary>
    public string? LatestVersionFor(string pluginId)
    {
        var update = Report?.Updates.FirstOrDefault(u => string.Equals(u.Release.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (update is not null) return update.Release.Version;
        return Cached?.Updates.Concat(Cached.Incompatible)
            .FirstOrDefault(e => string.Equals(e.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.LatestVersion;
    }

    /// <summary>True when a newer release exists that this host can install.</summary>
    public bool HasUpdateFor(string pluginId)
        => (Report?.Updates.Any(u => string.Equals(u.Release.Id, pluginId, StringComparison.OrdinalIgnoreCase))
            ?? false)
            || (Cached?.Updates.Any(e => string.Equals(e.Id, pluginId, StringComparison.OrdinalIgnoreCase)) ?? false);

    /// <summary>True when a newer release exists but needs a newer Decklet.</summary>
    public bool IsIncompatibleFor(string pluginId)
        => (Report?.Incompatible.Any(r => string.Equals(r.Id, pluginId, StringComparison.OrdinalIgnoreCase)) ?? false)
            || (Cached?.Incompatible.Any(e => string.Equals(e.Id, pluginId, StringComparison.OrdinalIgnoreCase)) ?? false);

    // ── Checks ─────────────────────────────────────────────────────────────

    /// <summary>Checks unless the last successful check is younger than <paramref name="maxAge"/>. Returns null when skipped.</summary>
    public async Task<PluginUpdateReport?> CheckIfStaleAsync(TimeSpan maxAge)
    {
        if (Cached is { } c && DateTimeOffset.UtcNow - c.LastCheckUtc < maxAge && Report is not null)
            return Report;
        return await CheckNowAsync().ConfigureAwait(false);
    }

    /// <summary>Fetches the index and evaluates it. Throws <see cref="PluginUpdateException"/>; state is updated either way.</summary>
    public async Task<PluginUpdateReport> CheckNowAsync()
    {
        await _checkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsChecking) return Report ?? throw new InvalidOperationException("A check is already running.");
            IsChecking = true;
            RaiseChanged();
            try
            {
                var report = await _service.CheckAsync().ConfigureAwait(false);
                Report = report;
                Cached = new PluginUpdateSummary(
                    DateTimeOffset.UtcNow,
                    report.Updates.Select(u => new PluginUpdateSummaryEntry(u.Release.Id, u.Release.Version, u.Release.MinHostVersion)).ToList(),
                    report.Incompatible.Select(r => new PluginUpdateSummaryEntry(r.Id, r.Version, r.MinHostVersion)).ToList(),
                    report.NotInstalled.Select(r => r.Id).ToList());
                WriteState(Cached);
                return report;
            }
            finally
            {
                IsChecking = false;
                RaiseChanged();
            }
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    /// Checks once, <paramref name="delay"/> after now, unless a recent result exists. Meant for
    /// startup: failures are logged, never shown. Runs on the thread pool.
    /// </summary>
    public void StartBackgroundCheck(TimeSpan delay, TimeSpan maxAge)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                // The settings page (or an earlier run of this check) may already have
                // fetched the index while we were waiting; one check per process is enough.
                if (Report is not null || IsChecking) return;
                if (Cached is { } c && DateTimeOffset.UtcNow - c.LastCheckUtc < maxAge)
                {
                    Log.Info($"Plugin updates: last check {c.LastCheckUtc.LocalDateTime:g} is recent; skipping.");
                    return;
                }
                var report = await CheckNowAsync().ConfigureAwait(false);
                Log.Info($"Plugin updates: {report.Updates.Count} update(s), {report.Incompatible.Count} incompatible, {report.NotInstalled.Count} not installed.");
            }
            catch (PluginUpdateException ex)
            {
                // Offline or the feed is broken: nothing to do about it at startup.
                Log.Warn($"Plugin update check skipped: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Error("Plugin update check failed unexpectedly.", ex);
            }
        });
    }

    // ── Install ────────────────────────────────────────────────────────────

    /// <summary>
    /// Downloads, verifies and installs <paramref name="release"/>. <paramref name="progress"/>
    /// receives the download percentage 0–100 (only when the index announced a size).
    /// </summary>
    public async Task<PluginOperationResult> InstallAsync(PluginReleaseInfo release, IProgress<int>? progress = null)
    {
        InstallingPluginId = release.Id;
        RaiseChanged();
        try
        {
            // The service reports bytes; convert to percent inline so the caller's own
            // Progress<T> (bound to its UI context) is what gets posted to.
            IProgress<long>? bytesProgress = progress is null || release.Size <= 0
                ? null
                : new InlineProgress<long>(bytes => progress.Report((int)Math.Min(100, bytes * 100 / release.Size)));
            var result = await _service.InstallAsync(release, bytesProgress).ConfigureAwait(false);

            // The report was evaluated before the install; its entry for this plugin is now
            // stale (the plugin is at the release version, or installed at all). Drop it so
            // the UI stops offering the same release until the next check re-evaluates.
            if (result.Success) Forget(release.Id);

            // Drop the plugin from the cached summary so a restart before the next check does not
            // resurrect the "有新版本" badge. The in-memory report is rebuilt on the next check.
            if (result.Success && Cached is { } c)
            {
                Cached = new PluginUpdateSummary(
                    c.LastCheckUtc,
                    c.Updates.Where(e => !string.Equals(e.Id, release.Id, StringComparison.OrdinalIgnoreCase)).ToList(),
                    c.Incompatible.Where(e => !string.Equals(e.Id, release.Id, StringComparison.OrdinalIgnoreCase)).ToList(),
                    c.NotInstalled.Where(id => !string.Equals(id, release.Id, StringComparison.OrdinalIgnoreCase)).ToList());
                WriteState(Cached);
            }

            return result;
        }
        finally
        {
            InstallingPluginId = null;
            RaiseChanged();
        }
    }

    /// <summary>Removes <paramref name="pluginId"/> from the in-memory report (after a successful install).</summary>
    private void Forget(string pluginId)
    {
        if (Report is not { } report) return;
        Report = new PluginUpdateReport(
            report.Updates.Where(u => !string.Equals(u.Release.Id, pluginId, StringComparison.OrdinalIgnoreCase)).ToList(),
            report.Incompatible.Where(r => !string.Equals(r.Id, pluginId, StringComparison.OrdinalIgnoreCase)).ToList(),
            report.NotInstalled.Where(r => !string.Equals(r.Id, pluginId, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    // ── State file ─────────────────────────────────────────────────────────

    private sealed class StateDto
    {
        public DateTimeOffset? LastCheckUtc { get; set; }
        public List<PluginUpdateSummaryEntry> Updates { get; set; } = new();
        public List<PluginUpdateSummaryEntry> Incompatible { get; set; } = new();
        public List<string> NotInstalled { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private PluginUpdateSummary? ReadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            var dto = JsonSerializer.Deserialize<StateDto>(File.ReadAllText(_statePath), JsonOptions);
            if (dto?.LastCheckUtc is not { } when) return null;
            return new PluginUpdateSummary(when, dto.Updates, dto.Incompatible, dto.NotInstalled);
        }
        catch (Exception ex)
        {
            // A corrupt state file only costs a badge until the next check.
            Log.Warn($"Plugin update state unreadable, ignoring: {ex.Message}");
            return null;
        }
    }

    private void WriteState(PluginUpdateSummary summary)
    {
        try
        {
            var dto = new StateDto
            {
                LastCheckUtc = summary.LastCheckUtc,
                Updates = summary.Updates.ToList(),
                Incompatible = summary.Incompatible.ToList(),
                NotInstalled = summary.NotInstalled.ToList(),
            };
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(dto, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Warn($"Plugin update state not saved: {ex.Message}");
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>An IProgress that runs its callback on the reporting thread (no SynchronizationContext hop).</summary>
    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    public void Dispose() => _service.Dispose();
}
