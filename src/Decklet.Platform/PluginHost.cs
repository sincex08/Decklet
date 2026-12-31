using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.Platform;

/// <summary>
/// Information about a successfully loaded plugin.
/// </summary>
/// <param name="Id">Stable plugin id from plugin.json.</param>
/// <param name="Name">Display name.</param>
/// <param name="Version">Plugin version.</param>
/// <param name="Author">Optional author.</param>
/// <param name="Description">Optional description.</param>
/// <param name="Permissions">Requested permissions.</param>
/// <param name="PluginDirectory">The installed plugin folder on disk (never locked by this process).</param>
/// <param name="AssemblyPath">Full path to the entry assembly on disk.</param>
/// <param name="IsEnabled">Whether the plugin's actions are currently exposed to the host.</param>
public sealed record PluginInfo(
    string Id,
    string Name,
    string Version,
    string? Author,
    string? Description,
    string[] Permissions,
    string PluginDirectory,
    string AssemblyPath,
    bool IsEnabled = true);

/// <summary>
/// Information about a plugin that failed to load.
/// </summary>
public sealed record PluginLoadError(
    string PluginId,
    string Path,
    string Error);

/// <summary>
/// Outcome of an install / uninstall / state operation, together with a message that can be
/// shown to the user verbatim.
/// </summary>
/// <param name="Success">Whether the operation completed.</param>
/// <param name="PluginId">Id of the plugin that was (or was meant to be) affected; empty when unknown.</param>
/// <param name="Message">Human-readable, localised explanation shown in the settings UI.</param>
public sealed record PluginOperationResult(bool Success, string PluginId, string Message);

/// <summary>
/// Scans <c>pluginsRootDir/*/plugin.json</c>, loads each plugin assembly into
/// its own collectible <see cref="AssemblyLoadContext"/>, and registers the
/// action providers it exposes. Every plugin is a folder on disk — there are
/// no compiled-in built-ins any more.
/// </summary>
public sealed class PluginHost : IDisposable
{
    private const string EnabledFileName = "enabled.json";
    private const string SeededMarkerName = ".seeded";
    private const string PendingDeleteFileName = "pending-delete.json";
    /// <summary>Folder names of seed plugins the user uninstalled; never re-seeded afterwards.</summary>
    private const string RemovedSeedsFileName = "seed-removed.json";
    /// <summary>
    /// Content hash of every plugin folder the seed copied, keyed by folder name. Lets a
    /// later build tell an untouched seed copy (safe to refresh) from one the user edited
    /// or installed by hand (keep).
    /// </summary>
    private const string SeedManifestFileName = "seed-manifest.json";
    /// <summary>Name prefix of the in-root folder an update stages the new version in.</summary>
    private const string StagingDirPrefix = ".update-";
    /// <summary>
    /// In-root folder holding the copies plugins are actually loaded from. The runtime keys its
    /// IL image cache by file path, so loading the installed folder directly would hand back the
    /// OLD assembly after an in-place update and keep the old file locked; a copy whose path embeds
    /// the folder's content hash gives every version its own path and leaves the installed files
    /// free to overwrite or delete.
    /// </summary>
    private const string ShadowDirName = ".shadow";
    /// <summary>Prefix of the in-<see cref="ShadowDirName"/> folder a shadow copy is staged in.</summary>
    private const string ShadowStagingPrefix = ".copy-";
    /// <summary>File written last into a shadow copy; a copy without it was interrupted and is not reused.</summary>
    private const string ShadowCompleteMarker = ".complete";
    /// <summary>Hex digits of the folder content hash used in a shadow copy's path.</summary>
    private const int ShadowHashLength = 16;

    private readonly string _pluginsRootDir;
    private readonly object _gate = new();

    /// <summary>Collectible load contexts and the weak handle needed to observe their collection.</summary>
    private readonly List<(AssemblyLoadContext Context, WeakReference Weak)> _contexts = new();

    /// <summary>Every loaded plugin, keyed by id (case-insensitive). Retained even when disabled.</summary>
    private readonly Dictionary<string, LoadedPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<PluginLoadError> _errors = new();

    /// <summary>Providers of enabled plugins only, keyed by <see cref="ActionDescriptor.TypeId"/>.</summary>
    private readonly Dictionary<string, IActionProvider> _actionProviders = new();

    /// <summary>Ids read from enabled.json; a plugin not listed here is disabled.</summary>
    private HashSet<string> _enabledIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ids of plugins whose <see cref="IDeckletBackgroundService"/> is running.</summary>
    private readonly HashSet<string> _startedServices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cancelled when the host itself shuts down; handed to service StartAsync.</summary>
    private CancellationTokenSource? _hostStopping = new();

    /// <summary>
    /// The running host's version. In the product this is the Decklet application's
    /// version (the Contracts assembly may be shared with older consoles); in tests it
    /// falls back to the Contracts assembly version.
    /// Compared against a plugin's <c>minHostVersion</c> and the update index.
    /// </summary>
    public static readonly Version HostVersion =
        ResolveHostVersion();

    private static Version ResolveHostVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        var name = entry?.GetName().Name;
        if (string.Equals(name, "Decklet", StringComparison.OrdinalIgnoreCase) &&
            entry!.GetName().Version is { } appVersion)
        {
            return appVersion;
        }
        return typeof(IDeckletPlugin).Assembly.GetName().Version ?? new Version(0, 0, 0);
    }

    /// <summary>
    /// Set by the App to hand plugins host services bound to their own id (clickable
    /// notifications that open the right settings window, the real data directory).
    /// Unset in tests, which fall back to the platform's modal services.
    /// </summary>
    public Func<string, IDeckletLogger, IHostServices>? HostServicesFactory { get; set; }

    internal IHostServices CreateHostServices(string pluginId, IDeckletLogger logger)
        => HostServicesFactory?.Invoke(pluginId, logger) ?? new HostServices(logger);

    public PluginHost(string pluginsRootDir)
    {
        _pluginsRootDir = pluginsRootDir;
    }

    // ── Background service lifecycle ────────────────────────────────────────

    /// <summary>
    /// Starts the background service of every enabled plugin that implements
    /// <see cref="IDeckletBackgroundService"/> and is not already running. Called at the
    /// end of <see cref="DiscoverAndLoad"/>; already-running services (kept alive across
    /// a hot reload) are skipped.
    /// </summary>
    private void StartEligibleServices()
    {
        foreach (var loaded in _plugins.Values.ToList())
        {
            if (loaded.Instance is not IDeckletBackgroundService service)
                continue;
            if (!loaded.Info.IsEnabled || !_enabledIds.Contains(loaded.Info.Id))
                continue;
            if (_startedServices.Contains(loaded.Info.Id))
                continue;

            StartService(loaded.Info.Id, service);
        }
    }

    /// <summary>
    /// Starts one plugin's background service on a thread-pool thread (so a plugin await
    /// never captures a host synchronization context) and waits briefly so startup errors
    /// surface immediately. A service that does not finish in time keeps starting in the
    /// background — the host does not treat it as failed.
    /// </summary>
    private void StartService(string pluginId, IDeckletBackgroundService service)
    {
        var stoppingToken = _hostStopping?.Token ?? CancellationToken.None;
        _startedServices.Add(pluginId);
        try
        {
            var startTask = Task.Run(() => service.StartAsync(stoppingToken), stoppingToken);
            if (!startTask.Wait(TimeSpan.FromSeconds(3)))
            {
                Log.Info($"Plugin '{pluginId}': background service startup still in progress.");
                return;
            }
            if (startTask.IsFaulted)
                throw startTask.Exception?.GetBaseException() ?? new InvalidOperationException("StartAsync failed.");

            Log.Info($"Plugin '{pluginId}': background service started.");
        }
        catch (Exception ex)
        {
            Log.Error($"Plugin '{pluginId}': background service failed to start", ex);
        }
    }

    /// <summary>
    /// Stops one plugin's background service, allowing up to 2 s before the host proceeds.
    /// Never throws.
    /// </summary>
    private void StopServiceGracefully(string pluginId, IDeckletBackgroundService service)
    {
        if (!_startedServices.Remove(pluginId))
            return; // never started — nothing to do

        try
        {
            var stopTask = Task.Run(() => service.StopAsync());
            if (!stopTask.Wait(TimeSpan.FromSeconds(2)))
            {
                Log.Warn($"Plugin '{pluginId}': StopAsync timed out after 2 s; proceeding anyway.");
                return;
            }
            if (stopTask.IsFaulted)
                throw stopTask.Exception?.GetBaseException() ?? new InvalidOperationException("StopAsync failed.");

            Log.Info($"Plugin '{pluginId}': background service stopped.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Plugin '{pluginId}': failed to stop background service: {ex.Message}");
        }
    }

    /// <summary>Stops every running background service. Never throws.</summary>
    private void StopAllServices()
    {
        foreach (var loaded in _plugins.Values.ToList())
        {
            if (loaded.Instance is IDeckletBackgroundService service)
                StopServiceGracefully(loaded.Info.Id, service);
        }
    }

    /// <summary>Calls <see cref="IDeckletPluginShutdown.Shutdown"/> on every plugin that implements it.</summary>
    private static void InvokeShutdownHooks(IEnumerable<LoadedPlugin> plugins)
    {
        foreach (var loaded in plugins)
        {
            if (loaded.Instance is IDeckletPluginShutdown shutdown)
            {
                try
                {
                    shutdown.Shutdown();
                    Log.Info($"Plugin '{loaded.Info.Id}': shutdown hook ran.");
                }
                catch (Exception ex)
                {
                    Log.Warn($"Plugin '{loaded.Info.Id}': shutdown hook threw: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Folder scanned for plugins.</summary>
    public string PluginsRootDir => _pluginsRootDir;

    // ── Public surface ──────────────────────────────────────────────────────

    /// <summary>All action providers of enabled plugins, keyed by <see cref="ActionDescriptor.TypeId"/>.</summary>
    public IReadOnlyDictionary<string, IActionProvider> ActionProviders => _actionProviders;

    /// <summary>Metadata of every successfully loaded plugin (enabled and disabled).</summary>
    public IReadOnlyList<PluginInfo> LoadedPlugins => _plugins.Values.Select(p => p.Info).ToList();

    /// <summary>Information about plugins that could not be loaded.</summary>
    public IReadOnlyList<PluginLoadError> LoadErrors => _errors;

    /// <summary>Whether the plugin with this id is currently enabled. Unknown ids are disabled.</summary>
    public bool IsPluginEnabled(string pluginId)
        => !string.IsNullOrWhiteSpace(pluginId) && _enabledIds.Contains(pluginId.Trim());

    /// <summary>
    /// Tries to get the live plugin instance by id. The App casts the returned instance to
    /// <c>IPluginSettingsViewProvider</c> (Decklet.Contracts.Wpf) to open its settings view.
    /// Disabled plugins remain available here so their settings can still be managed.
    /// </summary>
    public bool TryGetPluginInstance(string pluginId, out IDeckletPlugin instance)
    {
        if (!string.IsNullOrWhiteSpace(pluginId) &&
            _plugins.TryGetValue(pluginId.Trim(), out var loaded))
        {
            instance = loaded.Instance;
            return true;
        }

        instance = null!;
        return false;
    }

    /// <summary>
    /// Number of action providers contributed by a plugin. Zero for unknown ids. Used by the
    /// settings window to show a short "N 个动作" badge on each plugin card.
    /// </summary>
    public int GetActionCount(string pluginId)
        => !string.IsNullOrWhiteSpace(pluginId)
           && _plugins.TryGetValue(pluginId.Trim(), out var loaded)
            ? loaded.Providers.Count
            : 0;

    /// <summary>
    /// Enables or disables a plugin by rewriting <c>plugins/enabled.json</c> atomically, then
    /// rebuilding the exposed provider set in-place — no assembly reload takes place.
    /// </summary>
    public PluginOperationResult SetPluginEnabled(string pluginId, bool enabled)
    {
        var id = pluginId?.Trim() ?? "";
        if (id.Length == 0)
            return Fail("", "没有指定要设置的插件 id。");

        if (!_plugins.ContainsKey(id))
            return Fail(id, $"没有找到插件 {id}（可能尚未加载）。");

        try
        {
            // Rebuild the id set from the current file so an external edit is not lost.
            var ids = ReadEnabledIds();
            if (enabled)
                ids.Add(id);
            else
                ids.RemoveWhere(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

            WriteEnabledIdsAtomic(ids);
            _enabledIds = ids;

            // Service lifecycle follows the enabled state: disabling stops the running
            // service before its providers are removed; enabling starts a stopped one.
            if (_plugins.TryGetValue(id, out var loaded) &&
                loaded.Instance is IDeckletBackgroundService service)
            {
                if (enabled)
                    StartService(id, service);
                else
                    StopServiceGracefully(id, service);
            }

            RebuildActionProviders();

            Log.Info($"Plugin '{id}' {(enabled ? "enabled" : "disabled")}.");
            return new PluginOperationResult(
                true, id, enabled ? $"插件 {id} 已启用。" : $"插件 {id} 已禁用。");
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to change enabled state of plugin '{id}'", ex);
            return Fail(id, $"设置插件状态失败：{ex.Message}");
        }
    }

    // ── Discovery & loading ─────────────────────────────────────────────────

    /// <summary>
    /// Seeds preinstalled plugins, retries any deferred deletions, then scans
    /// <c>pluginsRootDir/*/plugin.json</c> and loads every plugin found.
    /// </summary>
    public void DiscoverAndLoad()
    {
        if (!Directory.Exists(_pluginsRootDir))
        {
            // Plugins are optional; create the folder so users have an obvious drop location.
            // Log at INFO so a clean install doesn't look broken.
            try
            {
                Directory.CreateDirectory(_pluginsRootDir);
                Log.Info($"Created plugins directory: {_pluginsRootDir}");
            }
            catch (Exception ex)
            {
                Log.Warn($"Plugins directory not found and could not be created: {_pluginsRootDir} ({ex.Message})");
                return;
            }
        }

        SeedPreinstalledPlugins();
        RetryPendingDeletes();
        RemoveAbandonedStagingDirs();

        _enabledIds = ReadEnabledIds();
        // Each DiscoverAndLoad rebuilds the error list from scratch; otherwise every hot
        // reload appends the same failures again and the settings page shows duplicates.
        _errors.Clear();

        foreach (var dir in Directory.GetDirectories(_pluginsRootDir))
        {
            if (IsReservedFolderName(Path.GetFileName(dir)))
                continue;

            var manifestPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(manifestPath))
            {
                // Not a plugin folder — skip silently
                continue;
            }

            var pluginDirName = Path.GetFileName(dir);
            try
            {
                LoadPlugin(dir, manifestPath);
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to load plugin '{pluginDirName}'", ex);
                _errors.Add(new PluginLoadError(pluginDirName, dir, ex.Message));
            }
        }

        CleanStaleShadowDirectories();
        RebuildActionProviders();
        Log.Info($"Plugin load complete: {_plugins.Count} loaded, {_errors.Count} failed, " +
                 $"{_actionProviders.Count} actions exposed.");

        StartEligibleServices();
    }

    /// <summary>
    /// Copies plugin folders from the seed locations into <c>&lt;pluginsRootDir&gt;/</c> and
    /// creates enabled.json containing only <c>decklet.viewip</c> when it does not exist.
    /// Runs on every discovery so plugins added to the seed by a newer build reach existing
    /// installs too. An installed seed plugin is refreshed when the shipped copy has a
    /// higher version, or the same version with different content while the installed
    /// folder is still the untouched copy a previous seed wrote (see
    /// <see cref="DecideSeedUpdate"/>); a folder the user modified or installed by hand is
    /// kept, as is one the user uninstalled (recorded in <c>seed-removed.json</c>). A plugin
    /// an earlier build shipped but this one no longer does is removed while the installed
    /// folder is still that untouched copy; a copy the user edited is kept. The
    /// <c>.seeded</c> marker is kept for diagnostics only.
    /// </summary>
    public void SeedPreinstalledPlugins()
    {
        var marker = Path.Combine(_pluginsRootDir, SeededMarkerName);

        try
        {
            Directory.CreateDirectory(_pluginsRootDir);

            var removed = ReadRemovedSeeds();
            var records = ReadSeedRecords();
            var recordsChanged = false;

            foreach (var seedDir in GetSeedDirectories())
            {
                if (!Directory.Exists(seedDir))
                    continue;

                foreach (var dir in Directory.GetDirectories(seedDir))
                {
                    var name = Path.GetFileName(dir);
                    if (removed.Contains(name))
                    {
                        Log.Info($"Seed plugin '{name}' skipped: the user uninstalled it.");
                        continue;
                    }

                    var target = Path.Combine(_pluginsRootDir, name);
                    var freshCopy = false;
                    try
                    {
                        if (!Directory.Exists(target))
                        {
                            freshCopy = true;
                            CopyDirectory(dir, target);
                            freshCopy = false;
                            Log.Info($"Seeded plugin '{name}' from {dir} → {target}");
                            records[name] = ComputeDirectoryHash(dir);
                            recordsChanged = true;
                            // A newly introduced seed marked default-enabled joins enabled.json
                            // the first time it is installed — including on an existing
                            // installation whose enabled.json predates this plugin. Later
                            // restarts see the installed folder and never re-enable it, so a
                            // user who switches it off keeps it off.
                            if (GetDefaultEnabledSeedId(dir) is { } defaultId &&
                                File.Exists(Path.Combine(_pluginsRootDir, EnabledFileName)))
                            {
                                EnableOnInstall(defaultId);
                            }
                            continue;
                        }

                        var seedHash = ComputeDirectoryHash(dir);
                        var decision = DecideSeedUpdate(dir, target, seedHash, records, out var reason);
                        switch (decision)
                        {
                            case SeedDecision.Keep:
                                Log.Info($"Seed plugin '{name}' kept: {reason}.");
                                continue;

                            case SeedDecision.Replace when _plugins.ContainsKey(InstalledPluginId(target, name)):
                                // Seeding also runs on in-session reloads; never pull a plugin's
                                // files out from under a live assembly.
                                Log.Info($"Seed plugin '{name}' has an update ({reason}); applied on next launch.");
                                continue;

                            case SeedDecision.Replace:
                                if (!TryReplaceWithSeed(dir, target))
                                    continue;
                                Log.Info($"Seed plugin '{name}' updated ({reason}).");
                                break;

                            default:
                                // Up to date; remember the hash so a later build can tell this
                                // untouched copy from one the user edited.
                                if (!string.Equals(records.GetValueOrDefault(name), seedHash, StringComparison.OrdinalIgnoreCase))
                                    Log.Info($"Seed plugin '{name}' is up to date.");
                                break;
                        }

                        records[name] = seedHash;
                        recordsChanged = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Could not seed plugin '{name}': {ex.Message}");
                        if (freshCopy)
                            TryDeleteDirectoryRecursive(target, out _);
                    }
                }
            }

            // ── Retired seeds ───────────────────────────────────────────────────
            // A plugin an earlier build shipped but this one no longer does. Remove it only
            // while the installed folder is still the untouched copy that build wrote (hash
            // on record); a folder the user edited is theirs to keep.
            foreach (var name in records.Keys.ToList())
            {
                if (GetSeedDirectories().Any(seedDir => Directory.Exists(Path.Combine(seedDir, name))))
                    continue;

                var target = Path.Combine(_pluginsRootDir, name);
                if (!Directory.Exists(target))
                {
                    records.Remove(name);
                    recordsChanged = true;
                    continue;
                }

                if (_plugins.ContainsKey(InstalledPluginId(target, name)))
                {
                    Log.Info($"Retired seed plugin '{name}' is loaded; its untouched copy is removed on next launch.");
                    continue;
                }

                string installedHash;
                try
                {
                    installedHash = ComputeDirectoryHash(target);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not hash retired seed plugin '{name}': {ex.Message}");
                    continue;
                }

                if (!string.Equals(installedHash, records[name], StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info($"Retired seed plugin '{name}' kept: the installed copy was modified by the user.");
                    continue;
                }

                if (!TryDeleteDirectoryRecursive(target, out var deleteError))
                {
                    Log.Warn($"Retired seed plugin '{name}' could not be removed: {deleteError}");
                    continue;
                }

                records.Remove(name);
                recordsChanged = true;
                Log.Info($"Retired seed plugin '{name}' removed (no longer shipped, untouched copy).");
            }

            if (recordsChanged)
                WriteSeedRecords(records);

            var enabledPath = Path.Combine(_pluginsRootDir, EnabledFileName);
            if (!File.Exists(enabledPath))
            {
                var initialEnabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "decklet.viewip",
                };
                foreach (var seedDir in GetSeedDirectories())
                {
                    if (!Directory.Exists(seedDir))
                        continue;
                    foreach (var dir in Directory.GetDirectories(seedDir))
                    {
                        if (GetDefaultEnabledSeedId(dir) is { } defaultId)
                            initialEnabled.Add(defaultId);
                    }
                }
                WriteEnabledIdsAtomic(initialEnabled);
                Log.Info($"Created {EnabledFileName} with the preinstalled plugins: {string.Join(", ", initialEnabled.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}.");
            }

            File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            Log.Warn($"Seeding preinstalled plugins failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Id of a seed plugin whose manifest opts into enabled-by-default, or null when the
    /// seed is not marked so or its manifest cannot be read (seeding will report the
    /// malformed manifest itself when discovery tries to load it).
    /// </summary>
    private static string? GetDefaultEnabledSeedId(string seedDir)
    {
        try
        {
            var manifestPath = Path.Combine(seedDir, "plugin.json");
            if (!File.Exists(manifestPath))
                return null;
            var manifest = JsonSerializer.Deserialize<PluginManifest>(
                File.ReadAllText(manifestPath), PluginManifest.JsonOptions);
            return manifest is { DefaultEnabled: true } && !string.IsNullOrWhiteSpace(manifest.Id)
                ? manifest.Id.Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private HashSet<string> ReadRemovedSeeds()
    {
        try
        {
            var path = Path.Combine(_pluginsRootDir, RemovedSeedsFileName);
            if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
            return names is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read {RemovedSeedsFileName}: {ex.Message}");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Records that a seed plugin was uninstalled so <see cref="SeedPreinstalledPlugins"/>
    /// does not put it back on the next launch. No-op for third-party plugins.
    /// </summary>
    private void RememberRemovedSeed(string pluginDir) => UpdateRemovedSeeds(pluginDir, add: true);

    /// <summary>Re-installing a seed plugin by hand clears its "removed" record.</summary>
    private void ForgetRemovedSeed(string pluginDir) => UpdateRemovedSeeds(pluginDir, add: false);

    private void UpdateRemovedSeeds(string pluginDir, bool add)
    {
        try
        {
            var name = Path.GetFileName(pluginDir.TrimEnd(Path.DirectorySeparatorChar));
            var isSeed = GetSeedDirectories().Any(seedDir => Directory.Exists(Path.Combine(seedDir, name)));
            if (!isSeed && add) return;

            var removed = ReadRemovedSeeds();
            var changed = add ? removed.Add(name) : removed.Remove(name);
            if (!changed) return;

            var path = Path.Combine(_pluginsRootDir, RemovedSeedsFileName);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(removed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
            Log.Info(add
                ? $"Recorded uninstalled seed plugin '{name}' in {RemovedSeedsFileName}."
                : $"Cleared removed-seed record for '{name}'.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not record removed seed plugin: {ex.Message}");
        }
    }

    // ── Seed bookkeeping ────────────────────────────────────────────────────

    /// <summary>
    /// Where preinstalled plugins are staged: next to the executable by build-plugins.ps1
    /// (<c>&lt;exe dir&gt;/plugins/seed/*</c>), and optionally inside a portable data
    /// folder (<c>&lt;pluginsRoot&gt;/seed</c>). Both are scanned so a clean install
    /// actually seeds the plugins.
    /// </summary>
    private string[] GetSeedDirectories() => new[]
    {
        Path.Combine(_pluginsRootDir, "seed"),
        Path.Combine(AppContext.BaseDirectory, "plugins", "seed"),
    };

    private enum SeedDecision { UpToDate, Replace, Keep }

    /// <summary>
    /// Decides whether the seed copy in <paramref name="seedDir"/> should replace the
    /// installed folder <paramref name="installedDir"/>. Identical content is up to date.
    /// Otherwise the seed wins when its version is higher; the installed copy wins when its
    /// version is higher (the user installed a newer build by hand). With the version
    /// unchanged the seed still wins if the installed folder is the untouched copy a
    /// previous seed wrote — its content hash is on record — but a folder the user edited
    /// or installed by hand is kept. <paramref name="reason"/> describes the outcome.
    /// </summary>
    private static SeedDecision DecideSeedUpdate(
        string seedDir,
        string installedDir,
        string seedHash,
        IReadOnlyDictionary<string, string> records,
        out string reason)
    {
        var installedHash = ComputeDirectoryHash(installedDir);
        if (string.Equals(installedHash, seedHash, StringComparison.OrdinalIgnoreCase))
        {
            reason = "identical content";
            return SeedDecision.UpToDate;
        }

        var seedVersion = TryReadVersion(Path.Combine(seedDir, "plugin.json"));
        var installedVersion = TryReadVersion(Path.Combine(installedDir, "plugin.json")) ?? new Version(0, 0, 0);

        if (seedVersion is not null && seedVersion < installedVersion)
        {
            reason = $"installed version {installedVersion} is newer than {seedVersion}";
            return SeedDecision.Keep;
        }

        if (seedVersion is not null && seedVersion > installedVersion)
        {
            reason = $"version {installedVersion} → {seedVersion}";
            return SeedDecision.Replace;
        }

        if (string.Equals(
                records.GetValueOrDefault(Path.GetFileName(installedDir)),
                installedHash,
                StringComparison.OrdinalIgnoreCase))
        {
            reason = $"content changed, version {installedVersion} unchanged";
            return SeedDecision.Replace;
        }

        reason = "the installed copy was modified or installed by hand";
        return SeedDecision.Keep;
    }

    /// <summary>
    /// Swaps <paramref name="installedDir"/> for the seed copy in <paramref name="seedDir"/>.
    /// The old folder is deleted with retries; if Windows still holds a file it is moved to
    /// %TEMP% and scheduled for deletion like an uninstall. Returns false and leaves the
    /// installed folder alone when the swap could not be done.
    /// </summary>
    private bool TryReplaceWithSeed(string seedDir, string installedDir)
    {
        if (!TryDeleteDirectoryRecursive(installedDir, out var deleteError))
        {
            if (!TryMoveToPendingDelete(installedDir, out var pendingPath))
            {
                Log.Warn($"Seed update: could not remove '{installedDir}' ({deleteError}); keeping it.");
                return false;
            }

            AddPendingDelete(pendingPath);
        }

        try
        {
            CopyDirectory(seedDir, installedDir);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Seed update: could not copy '{seedDir}' → '{installedDir}': {ex.Message}");
            TryDeleteDirectoryRecursive(installedDir, out _);
            return false;
        }
    }

    /// <summary>The manifest id of an installed plugin folder, or the folder name when unreadable.</summary>
    private static string InstalledPluginId(string installedDir, string fallback)
    {
        try
        {
            var manifestPath = Path.Combine(installedDir, "plugin.json");
            return File.Exists(manifestPath) ? ReadManifest(manifestPath).Id.Trim() : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>Parses <c>plugin.json</c>'s <c>version</c>; null when absent or not a version.</summary>
    private static Version? TryReadVersion(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
                return null;
            var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), PluginManifest.JsonOptions);
            return Version.TryParse(manifest?.Version, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Stable SHA-256 over every file under <paramref name="dir"/> — relative path, length
    /// and content, in ordinal path order — so timestamps and copy order do not matter.
    /// </summary>
    public static string ComputeDirectoryHash(string dir)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(dir, file).Replace('\\', '/')));
            hash.AppendData(BitConverter.GetBytes(new FileInfo(file).Length));

            using var stream = File.OpenRead(file);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private Dictionary<string, string> ReadSeedRecords()
    {
        try
        {
            var path = Path.Combine(_pluginsRootDir, SeedManifestFileName);
            if (!File.Exists(path))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var records = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return records is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(records, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read {SeedManifestFileName}: {ex.Message}");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void WriteSeedRecords(IReadOnlyDictionary<string, string> records)
    {
        try
        {
            var path = Path.Combine(_pluginsRootDir, SeedManifestFileName);
            var ordered = records.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ordered), Encoding.UTF8);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write {SeedManifestFileName}: {ex.Message}");
        }
    }

    /// <summary>
    /// Drops the hash record of <paramref name="pluginDir"/>: once the user installs a
    /// plugin by hand or uninstalls it, the folder is no longer an untouched seed copy.
    /// </summary>
    private void ForgetSeedRecord(string pluginDir)
    {
        var records = ReadSeedRecords();
        if (!records.Remove(Path.GetFileName(pluginDir.TrimEnd(Path.DirectorySeparatorChar))))
            return;

        WriteSeedRecords(records);
    }

    /// <summary>
    /// Locates the plugin assembly inside <paramref name="pluginDir"/>.
    /// Resolution order: explicit <c>entry</c> in plugin.json, <c>&lt;plugin-id&gt;.dll</c>,
    /// then any dll that is not a known host assembly or a dependency manifest.
    /// </summary>
    private static string ResolveEntryAssembly(string pluginDir, PluginManifest manifest)
    {
        if (!string.IsNullOrWhiteSpace(manifest.Entry))
        {
            var explicitPath = Path.Combine(pluginDir, manifest.Entry);
            if (!File.Exists(explicitPath))
            {
                throw new FileNotFoundException(
                    $"plugin.json declares entry '{manifest.Entry}' but it was not found in {pluginDir}.");
            }
            return explicitPath;
        }

        // Convention: <plugin-id>.dll inside the plugin folder
        var conventional = Path.Combine(pluginDir, $"{manifest.Id}.dll");
        if (File.Exists(conventional))
            return conventional;

        // Fallback: the first dll that is neither a host assembly nor a dependency manifest
        var candidate = Directory.GetFiles(pluginDir, "*.dll")
            .Where(f => !HostAssemblyNames.Contains(Path.GetFileNameWithoutExtension(f)))
            .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
            .FirstOrDefault();

        if (candidate is null)
            throw new FileNotFoundException($"No entry assembly found in {pluginDir}.");

        Log.Warn($"Plugin '{manifest.Id}': no entry declared in plugin.json, guessed '{Path.GetFileName(candidate)}'.");
        return candidate;
    }

    /// <summary>Assemblies that are always provided by the host and never make a valid plugin entry.</summary>
    private static readonly HashSet<string> HostAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Decklet.Contracts",
        "Decklet.Contracts.Wpf",
        "Decklet.Core",
        "Decklet.Platform",
        "Decklet",
    };

    private void LoadPlugin(string pluginDir, string manifestPath)
    {
        // ── Parse plugin.json ───────────────────────────────────────────────
        var json = File.ReadAllText(manifestPath);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(json, PluginManifest.JsonOptions);

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
        {
            throw new InvalidDataException("plugin.json is missing or has no 'id'.");
        }

        var meta = manifest.ToMetadata();

        if (_plugins.ContainsKey(meta.Id))
        {
            Log.Warn($"Duplicate plugin id '{meta.Id}' found; skipping {pluginDir}.");
            return;
        }

        // ── Version check ───────────────────────────────────────────────────
        if (!string.IsNullOrWhiteSpace(meta.MinHostVersion))
        {
            if (Version.TryParse(meta.MinHostVersion, out var minVersion))
            {
                if (minVersion > HostVersion)
                {
                    throw new InvalidOperationException(
                        $"Plugin requires host version {minVersion} but host is {HostVersion}.");
                }
            }
            else
            {
                Log.Warn($"Plugin '{meta.Id}': unparseable MinHostVersion '{meta.MinHostVersion}'.");
            }
        }

        // ── Find entry assembly ─────────────────────────────────────────────
        var assemblyPath = ResolveEntryAssembly(pluginDir, manifest);

        // ── Load from a shadow copy (see ShadowDirName) ─────────────────────
        var loadDir = EnsureShadowCopy(pluginDir) ?? pluginDir;
        var loadPath = Path.Combine(loadDir, Path.GetRelativePath(pluginDir, assemblyPath));

        // ── Create isolated load context ────────────────────────────────────
        var context = new PluginLoadContext(loadPath, $"plugin:{meta.Id}");

        Assembly assembly;
        try
        {
            assembly = context.LoadFromAssemblyPath(loadPath);
        }
        catch (Exception ex)
        {
            AbortContext(context);
            if (loadDir != pluginDir) TryDeleteDirectoryRecursive(loadDir, out _);
            throw new InvalidOperationException($"Assembly load failed: {ex.Message}", ex);
        }

        // ── Find IDeckletPlugin implementation ─────────────────────────────
        Type? pluginType;
        try
        {
            pluginType = assembly.GetTypes()
                .FirstOrDefault(t =>
                    typeof(IDeckletPlugin).IsAssignableFrom(t) &&
                    !t.IsAbstract &&
                    t.IsClass);
        }
        catch (ReflectionTypeLoadException ex)
        {
            AbortContext(context);
            if (loadDir != pluginDir) TryDeleteDirectoryRecursive(loadDir, out _);
            var loaderErrors = string.Join("; ",
                ex.LoaderExceptions?.Where(e => e != null).Select(e => e!.Message) ?? Enumerable.Empty<string>());
            throw new InvalidOperationException(
                $"Could not enumerate types (loader errors: {loaderErrors})", ex);
        }

        if (pluginType is null)
        {
            AbortContext(context);
            if (loadDir != pluginDir) TryDeleteDirectoryRecursive(loadDir, out _);
            throw new InvalidOperationException(
                $"No IDeckletPlugin implementation found in {Path.GetFileName(assemblyPath)}.");
        }

        // ── Instantiate & initialise ────────────────────────────────────────
        IDeckletPlugin plugin;
        try
        {
            plugin = (IDeckletPlugin)Activator.CreateInstance(pluginType)!;
        }
        catch (Exception ex)
        {
            AbortContext(context);
            if (loadDir != pluginDir) TryDeleteDirectoryRecursive(loadDir, out _);
            throw new InvalidOperationException(
                $"Could not instantiate {pluginType.FullName}: {ex.Message}", ex);
        }

        // Providers registered during Initialize are captured per plugin, then filtered
        // by the enabled set when the public provider registry is rebuilt.
        var providers = new List<IActionProvider>();
        var ctx = new PluginContext(meta, this, providers);
        try
        {
            plugin.Initialize(ctx);
        }
        catch (Exception ex)
        {
            AbortContext(context);
            if (loadDir != pluginDir) TryDeleteDirectoryRecursive(loadDir, out _);
            plugin = null!;
            providers.Clear();
            throw new InvalidOperationException($"Plugin.Initialize threw: {ex.Message}", ex);
        }

        // ── Record success ──────────────────────────────────────────────────
        var info = new PluginInfo(
            meta.Id,
            meta.Name,
            meta.Version,
            meta.Author,
            meta.Description,
            meta.Permissions ?? Array.Empty<string>(),
            pluginDir,
            loadPath,
            _enabledIds.Contains(meta.Id));

        _plugins[meta.Id] = new LoadedPlugin(info, plugin, providers, context);

        Log.Info($"Plugin loaded: {meta.Id} v{meta.Version} ({Path.GetFileName(loadPath)})" +
                 (info.IsEnabled ? "" : " (disabled)"));
    }

    // ── Reload ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Re-scans the plugins directory, reloading only action-only plugins. Plugins that
    /// run a background service (<see cref="IDeckletBackgroundService"/>) are exempt:
    /// their state (sockets, watchers) survives the reload, and the re-scan skips their
    /// still-loaded ids, so saving unrelated settings never tears a service down.
    /// </summary>
    public void Reload()
    {
        Log.Info("Reloading plugins…");
        UnloadActionOnlyPlugins();
        DiscoverAndLoad();
    }

    // ── Install / uninstall (settings UI) ───────────────────────────────────

    /// <summary>
    /// Installs a plugin by copying <paramref name="sourceFolder"/> into a new folder
    /// under <see cref="PluginsRootDir"/> and reloading every plugin.
    /// Never throws — failures are reported through <see cref="PluginOperationResult"/>.
    /// </summary>
    public PluginOperationResult InstallFromFolder(string sourceFolder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourceFolder))
                return Fail("", "没有指定要安装的插件文件夹。");

            string source;
            try
            {
                source = Path.GetFullPath(sourceFolder);
            }
            catch (Exception ex)
            {
                return Fail("", $"插件文件夹路径无效：{ex.Message}");
            }

            if (!Directory.Exists(source))
                return Fail("", $"找不到插件文件夹：{sourceFolder}");

            return InstallPreparedDirectory(source, sourceFolder);
        }
        catch (Exception ex)
        {
            Log.Error($"Plugin install from folder failed: {sourceFolder}", ex);
            return Fail("", $"安装失败：{ex.Message}");
        }
    }

    /// <summary>
    /// Installs a plugin from a <c>.zip</c> archive. The manifest may sit either in the
    /// archive root or inside a single top-level wrapper folder; both layouts are accepted.
    /// Refuses to overwrite an installed plugin — use <see cref="InstallOrUpdateFromArchive"/>
    /// for that. Never throws — failures are reported through <see cref="PluginOperationResult"/>.
    /// </summary>
    public PluginOperationResult InstallFromArchive(string archivePath)
        => InstallFromArchiveCore(archivePath, replaceExisting: false);

    /// <summary>
    /// Installs a plugin from a <c>.zip</c> archive and, when a plugin with the same id is
    /// already installed, replaces it in place (the updater's entry point). A plugin that is
    /// not installed yet goes through the normal install path. The enabled state is keyed by
    /// id and therefore survives the replacement. Never throws.
    /// </summary>
    public PluginOperationResult InstallOrUpdateFromArchive(string archivePath)
        => InstallFromArchiveCore(archivePath, replaceExisting: true);

    private PluginOperationResult InstallFromArchiveCore(string archivePath, bool replaceExisting)
    {
        string? tempDir = null;
        try
        {
            if (string.IsNullOrWhiteSpace(archivePath))
                return Fail("", "没有指定要安装的插件压缩包。");

            string archive;
            try
            {
                archive = Path.GetFullPath(archivePath);
            }
            catch (Exception ex)
            {
                return Fail("", $"插件压缩包路径无效：{ex.Message}");
            }

            if (!File.Exists(archive))
                return Fail("", $"找不到插件压缩包：{archivePath}");

            if (!string.Equals(Path.GetExtension(archive), ".zip", StringComparison.OrdinalIgnoreCase))
                return Fail("", "只支持 .zip 格式的插件压缩包。");

            tempDir = Path.Combine(
                Path.GetTempPath(),
                $"decklet-plugin-{Guid.NewGuid():N}");

            try
            {
                ZipFile.ExtractToDirectory(archive, tempDir, overwriteFiles: true);
            }
            catch (InvalidDataException ex)
            {
                return Fail("", $"压缩包已损坏或不是有效的 .zip 文件：{ex.Message}");
            }

            var pluginRoot = FindManifestRoot(tempDir);
            if (pluginRoot is null)
            {
                return Fail("", "压缩包里没有 plugin.json（应位于压缩包根目录，或唯一的一级子文件夹里）。");
            }

            if (replaceExisting)
            {
                PluginManifest manifest;
                try
                {
                    manifest = ReadManifest(Path.Combine(pluginRoot, "plugin.json"));
                }
                catch
                {
                    // Let the normal install path report the parse error.
                    return InstallPreparedDirectory(pluginRoot, archivePath);
                }

                var installedDir = FindPluginDirectory(manifest.Id.Trim());
                if (installedDir is not null)
                    return ReplaceInstalledDirectory(pluginRoot, installedDir, manifest, archivePath);
            }

            return InstallPreparedDirectory(pluginRoot, archivePath);
        }
        catch (Exception ex)
        {
            Log.Error($"Plugin install from archive failed: {archivePath}", ex);
            return Fail("", $"安装失败：{ex.Message}");
        }
        finally
        {
            if (tempDir is not null)
                TryDeleteDirectoryRecursive(tempDir, out _);
        }
    }

    /// <summary>
    /// Swaps the installed folder <paramref name="installedDir"/> for the prepared copy in
    /// <paramref name="sourceDir"/>. The new files are staged inside the plugins root first
    /// (so the final step is a same-volume rename and nothing is lost if the copy fails), every
    /// plugin is unloaded, the old folder is deleted — it is loaded from a shadow copy, so
    /// nothing in this process maps it; the %TEMP% move stays as a fallback for a stray external
    /// lock — and the staged folder is renamed into place. Never throws.
    /// </summary>
    private PluginOperationResult ReplaceInstalledDirectory(
        string sourceDir,
        string installedDir,
        PluginManifest manifest,
        string userVisibleSource)
    {
        var id = manifest.Id.Trim();
        try
        {
            Directory.CreateDirectory(_pluginsRootDir);
        }
        catch (Exception ex)
        {
            return Fail(id, $"无法创建插件目录 {_pluginsRootDir}：{ex.Message}");
        }

        var stagingDir = Path.Combine(_pluginsRootDir, $"{StagingDirPrefix}{Guid.NewGuid():N}");
        string? pendingPath = null;
        try
        {
            try
            {
                CopyDirectory(sourceDir, stagingDir);
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to stage plugin update '{id}' from '{sourceDir}' to '{stagingDir}'", ex);
                return Fail(id, $"复制插件文件失败：{ex.Message}");
            }

            UnloadAllAndClear();

            if (!TryDeleteDirectoryRecursive(installedDir, out var deleteError))
            {
                // rename works even while a dll is still mapped on Windows
                if (!TryMoveToPendingDelete(installedDir, out pendingPath))
                {
                    Log.Warn($"Plugin update: could not remove '{installedDir}' ({deleteError}); keeping the old version.");
                    Reload();
                    return Fail(id, $"无法替换旧版本插件：{deleteError}");
                }

                AddPendingDelete(pendingPath);
            }

            Directory.Move(stagingDir, installedDir);
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to swap plugin '{id}' into '{installedDir}'", ex);

            // The old folder was already moved away: put it back so the plugin is not lost.
            if (pendingPath is not null && !Directory.Exists(installedDir))
            {
                try
                {
                    Directory.Move(pendingPath, installedDir);
                }
                catch (Exception restoreEx)
                {
                    Log.Error($"Plugin update: could not restore '{pendingPath}' to '{installedDir}'", restoreEx);
                }
            }

            Reload();
            return Fail(id, $"替换插件失败：{ex.Message}");
        }
        finally
        {
            TryDeleteDirectoryRecursive(stagingDir, out _);
        }

        // The folder is no longer an untouched seed copy, so the seed refresh must not
        // "restore" it on the next launch.
        ForgetSeedRecord(installedDir);
        ForgetRemovedSeed(installedDir);

        Reload();

        var displayName = string.IsNullOrWhiteSpace(manifest.Name) ? id : manifest.Name;
        Log.Info($"Plugin updated: {id} v{manifest.Version} from {userVisibleSource} → {installedDir}");

        var suffix = pendingPath is not null && Directory.Exists(pendingPath) ? "（旧版本文件将在重启后清理）" : "";
        return new PluginOperationResult(true, id, $"插件 {displayName} 已更新到 v{manifest.Version}。{suffix}");
    }

    /// <summary>
    /// Deletes staging folders left behind by an update that was interrupted (crash, power
    /// loss). They sit inside the plugins root so the swap is a rename, which means a stale one
    /// would otherwise be picked up as a duplicate plugin at the next launch.
    /// </summary>
    private void RemoveAbandonedStagingDirs()
    {
        if (!Directory.Exists(_pluginsRootDir))
            return;

        foreach (var dir in Directory.GetDirectories(_pluginsRootDir, StagingDirPrefix + "*"))
        {
            if (TryDeleteDirectoryRecursive(dir, out _))
                Log.Info($"Removed abandoned plugin staging folder: {dir}");
        }
    }

    // ── Shadow copies ───────────────────────────────────────────────────────

    /// <summary>
    /// Returns the folder to load <paramref name="pluginDir"/> from: a copy under
    /// <c>.shadow/&lt;folder&gt;/&lt;content hash&gt;</c>, created on demand (staged under a
    /// random name and renamed into place, so an existing target is always complete). An
    /// existing copy of identical content is reused as is. Null when the folder cannot be
    /// hashed or copied — the caller then loads the installed folder in place.
    /// </summary>
    private string? EnsureShadowCopy(string pluginDir)
    {
        var staging = Path.Combine(_pluginsRootDir, ShadowDirName, ShadowStagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            var hash = ComputeDirectoryHash(pluginDir)[..ShadowHashLength];
            var target = Path.Combine(_pluginsRootDir, ShadowDirName, Path.GetFileName(pluginDir), hash);
            if (File.Exists(Path.Combine(target, ShadowCompleteMarker)))
                return target;

            CopyDirectory(pluginDir, staging);
            File.WriteAllText(Path.Combine(staging, ShadowCompleteMarker), hash, Encoding.ASCII);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            TryDeleteDirectoryRecursive(target, out _); // incomplete leftover with the same hash
            Directory.Move(staging, target);
            return target;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not shadow-copy plugin folder '{pluginDir}': {ex.Message}");
            TryDeleteDirectoryRecursive(staging, out _);
            return null;
        }
    }

    /// <summary>
    /// Removes shadow copies no loaded plugin uses any more (old versions after an update,
    /// uninstalled plugins, interrupted staging copies) plus the folders left empty by that.
    /// Safe at any time: a copy still mapped by a live context is in use and is skipped.
    /// The runtime releases a dead context's image only on the GC pass after the context is
    /// collected, so one is forced before deleting — otherwise every copy of a replaced
    /// version would survive until the next reload.
    /// </summary>
    private void CleanStaleShadowDirectories()
    {
        var shadowRoot = Path.Combine(_pluginsRootDir, ShadowDirName);
        if (!Directory.Exists(shadowRoot))
            return;

        var inUse = new HashSet<string>(
            _plugins.Values.Select(p => Path.GetDirectoryName(p.Info.AssemblyPath) ?? ""),
            StringComparer.OrdinalIgnoreCase);

        var entries = Directory.GetDirectories(shadowRoot);
        var stale = entries
            .Where(e => !Path.GetFileName(e).StartsWith(ShadowStagingPrefix, StringComparison.Ordinal))
            .SelectMany(e => Directory.GetDirectories(e))
            .Where(c => !inUse.Contains(c))
            .ToList();
        if (stale.Count > 0)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        foreach (var copy in stale)
        {
            if (TryDeleteDirectoryRecursive(copy, out _))
                Log.Info($"Removed stale shadow copy: {copy}");
        }

        foreach (var entry in entries)
        {
            if (Path.GetFileName(entry).StartsWith(ShadowStagingPrefix, StringComparison.Ordinal))
            {
                if (TryDeleteDirectoryRecursive(entry, out _))
                    Log.Info($"Removed interrupted shadow copy: {entry}");
                continue;
            }

            TryDeleteDirectoryIfEmpty(entry);
        }

        TryDeleteDirectoryIfEmpty(shadowRoot);
    }

    private static void TryDeleteDirectoryIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not remove empty folder '{dir}': {ex.Message}");
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a host-managed folder in the plugins root (shadow
    /// copies, staging) rather than a plugin.
    /// </summary>
    private static bool IsReservedFolderName(string name)
        => name.StartsWith('.');

    /// <summary>
    /// Unloads a plugin (enabled or disabled), waits for its collectible context to die so
    /// Windows releases the mapped shadow copy, then removes the installed folder (nothing in
    /// this process maps it). If deletion still fails the folder is moved to
    /// <c>%TEMP%/decklet-pending-delete-&lt;guid&gt;</c> and recorded for a retry on the next
    /// <see cref="DiscoverAndLoad"/>.
    /// Never throws.
    /// </summary>
    public PluginOperationResult Uninstall(string pluginId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(pluginId))
                return Fail("", "没有指定要卸载的插件 id。");

            var id = pluginId.Trim();
            var pluginDir = FindPluginDirectory(id);
            if (pluginDir is null)
                return Fail(id, $"没有找到插件 {id} 的安装目录（可能已被手动删除）。");

            // Remember a seed plugin the user removed so it is not seeded back next launch.
            RememberRemovedSeed(pluginDir);
            ForgetSeedRecord(pluginDir);

            // ── Drop every strong reference, unload the ALC, and wait for collection ──
            UnloadAllAndClear();

            // Remove the plugin from the persisted enable list so a reinstall starts disabled
            // only if the user had explicitly disabled it — we keep the setting intentionally.

            if (!TryDeleteDirectoryRecursive(pluginDir, out var deleteError))
            {
                // rename works even while a dll is still mapped on Windows
                if (TryMoveToPendingDelete(pluginDir, out var pendingPath))
                {
                    AddPendingDelete(pendingPath);
                    Log.Warn($"Plugin '{id}' folder moved to pending delete: {pendingPath}");
                    Reload();
                    return new PluginOperationResult(
                        true, id, $"插件 {id} 已卸载（文件将在重启后清理）。");
                }

                Log.Error($"Failed to delete plugin directory '{pluginDir}' for '{id}': {deleteError}");
                Reload();
                return Fail(id, $"删除插件目录失败：{deleteError}");
            }

            Reload();
            Log.Info($"Plugin uninstalled: {id} (removed {pluginDir})");
            return new PluginOperationResult(true, id, $"插件 {id} 已卸载。");
        }
        catch (Exception ex)
        {
            Log.Error($"Plugin uninstall failed: {pluginId}", ex);
            return Fail(pluginId ?? "", $"卸载失败：{ex.Message}");
        }
    }

    // ── Install helpers ─────────────────────────────────────────────────────

    private static PluginOperationResult Fail(string pluginId, string message)
        => new(false, pluginId, message);

    /// <summary>
    /// Validates <paramref name="sourceDir"/> as a plugin folder, copies it under
    /// <see cref="PluginsRootDir"/> and reloads. Shared by both install entry points so the
    /// folder and archive paths behave identically.
    /// </summary>
    private PluginOperationResult InstallPreparedDirectory(string sourceDir, string userVisibleSource)
    {
        var manifestPath = Path.Combine(sourceDir, "plugin.json");
        if (!File.Exists(manifestPath))
            return Fail("", "这个文件夹里没有 plugin.json，无法识别为 Decklet 插件。");

        PluginManifest manifest;
        try
        {
            manifest = ReadManifest(manifestPath);
        }
        catch (Exception ex)
        {
            return Fail("", $"plugin.json 无法解析：{ex.Message}");
        }

        var id = manifest.Id.Trim();

        try
        {
            Directory.CreateDirectory(_pluginsRootDir);
        }
        catch (Exception ex)
        {
            return Fail(id, $"无法创建插件目录 {_pluginsRootDir}：{ex.Message}");
        }

        var targetDir = Path.Combine(_pluginsRootDir, SafeDirectoryName(id));

        // Never silently overwrite an existing installation.
        if (Directory.Exists(targetDir))
            return Fail(id, $"插件 {id} 已安装，请先卸载后再安装。");

        if (_plugins.ContainsKey(id))
            return Fail(id, $"插件 {id} 已安装，请先卸载后再安装。");

        // Copying a directory into one of its own descendants would recurse forever.
        var sourceFull = EnsureTrailingSeparator(Path.GetFullPath(sourceDir));
        var targetFull = Path.GetFullPath(targetDir);
        if (targetFull.StartsWith(sourceFull, StringComparison.OrdinalIgnoreCase))
            return Fail(id, "不能从插件根目录（或其上级目录）安装插件，请选择具体的插件文件夹。");

        try
        {
            CopyDirectory(sourceDir, targetDir);
            // A seed plugin the user once removed and now reinstalls must stay installed,
            // and a folder installed by hand is no longer an untouched seed copy.
            ForgetRemovedSeed(targetDir);
            ForgetSeedRecord(targetDir);
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to copy plugin '{id}' from '{sourceDir}' to '{targetDir}'", ex);
            TryDeleteDirectoryRecursive(targetDir, out _);
            return Fail(id, $"复制插件文件失败：{ex.Message}");
        }

        // A fresh install starts enabled: installing is the user saying "I want this". The
        // whitelist in enabled.json is rewritten before the reload below reads it. If the
        // state cannot be persisted the plugin still loads, just switched off — not a
        // reason to fail the install.
        EnableOnInstall(id);

        Reload();

        var displayName = string.IsNullOrWhiteSpace(manifest.Name) ? id : manifest.Name;
        Log.Info($"Plugin installed: {id} v{manifest.Version} from {userVisibleSource} → {targetDir}");

        return new PluginOperationResult(true, id, $"插件 {displayName} 安装成功。");
    }

    /// <summary>Deserialises a manifest and insists on a usable <c>id</c>.</summary>
    private static PluginManifest ReadManifest(string manifestPath)
    {
        var json = File.ReadAllText(manifestPath);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(json, PluginManifest.JsonOptions);

        if (manifest is null)
            throw new InvalidDataException("文件内容为空或不是有效的 JSON。");

        if (string.IsNullOrWhiteSpace(manifest.Id))
            throw new InvalidDataException("缺少必填字段 id。");

        return manifest;
    }

    /// <summary>
    /// Finds the folder that actually holds <c>plugin.json</c> inside an extracted archive:
    /// the root itself, or a single top-level wrapper directory.
    /// </summary>
    private static string? FindManifestRoot(string extractedDir)
    {
        if (File.Exists(Path.Combine(extractedDir, "plugin.json")))
            return extractedDir;

        var topLevelDirs = Directory.GetDirectories(extractedDir);

        // A single wrapper folder (the common "zip the folder" layout) — unwrap it.
        var single = topLevelDirs.FirstOrDefault(d => File.Exists(Path.Combine(d, "plugin.json")));
        if (single is not null && topLevelDirs.Length == 1)
            return single;

        // Otherwise accept the only folder that contains a manifest, e.g. __MACOSX noise.
        if (single is not null)
            return single;

        return null;
    }

    /// <summary>Locates the on-disk folder of an installed plugin by its manifest id.</summary>
    private string? FindPluginDirectory(string pluginId)
    {
        if (Directory.Exists(_pluginsRootDir))
        {
            foreach (var dir in Directory.GetDirectories(_pluginsRootDir))
            {
                if (IsReservedFolderName(Path.GetFileName(dir)))
                    continue;

                var manifestPath = Path.Combine(dir, "plugin.json");
                if (!File.Exists(manifestPath))
                    continue;

                try
                {
                    var manifest = ReadManifest(manifestPath);
                    if (string.Equals(manifest.Id.Trim(), pluginId, StringComparison.OrdinalIgnoreCase))
                        return dir;
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not read {manifestPath} while uninstalling '{pluginId}': {ex.Message}");
                }
            }
        }

        // Fallback: a plugin that was loaded but whose manifest is unreadable right now.
        if (_plugins.TryGetValue(pluginId, out var loaded))
        {
            var dir = loaded.Info.PluginDirectory;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return dir;
        }

        return null;
    }

    // ── Enable state (enabled.json) ─────────────────────────────────────────

    private HashSet<string> ReadEnabledIds()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(_pluginsRootDir, EnabledFileName);
        if (!File.Exists(path))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("enabled", out var enabled) &&
                enabled.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in enabled.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var id = item.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                            result.Add(id.Trim());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read {EnabledFileName}: {ex.Message}");
        }

        return result;
    }

    private void WriteEnabledIdsAtomic(HashSet<string> ids)
    {
        Directory.CreateDirectory(_pluginsRootDir);
        var path = Path.Combine(_pluginsRootDir, EnabledFileName);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(new { enabled = ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray() });
        File.WriteAllText(temp, json, Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Adds a newly installed plugin to the enable whitelist so it comes up switched on.
    /// Reads the file first so an edit made outside the app is not lost; never throws.
    /// </summary>
    private void EnableOnInstall(string id)
    {
        try
        {
            var ids = ReadEnabledIds();
            if (!ids.Add(id))
                return; // already listed: nothing to persist

            WriteEnabledIdsAtomic(ids);
            Log.Info($"Plugin '{id}' enabled on install.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not enable newly installed plugin '{id}': {ex.Message}");
        }
    }

    /// <summary>Recomputes the public provider dictionary from enabled plugins only.</summary>
    private void RebuildActionProviders()
    {
        _actionProviders.Clear();
        foreach (var (id, loaded) in _plugins)
        {
            var enabled = _enabledIds.Contains(id);
            loaded.Info = loaded.Info with { IsEnabled = enabled };
            if (!enabled)
                continue;

            foreach (var provider in loaded.Providers)
            {
                var typeId = provider.Descriptor.TypeId;
                if (_actionProviders.TryAdd(typeId, provider))
                    continue;

                Log.Warn($"Plugin '{id}': duplicate action TypeId '{typeId}' ignored.");
            }
        }
    }

    // ── Deferred deletion of locked folders ─────────────────────────────────

    private void RetryPendingDeletes()
    {
        var path = Path.Combine(_pluginsRootDir, PendingDeleteFileName);
        if (!File.Exists(path))
            return;

        List<string> pending;
        try
        {
            pending = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? new List<string>();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read {PendingDeleteFileName}: {ex.Message}");
            return;
        }

        var remaining = new List<string>();
        foreach (var dir in pending)
        {
            if (TryDeleteDirectoryRecursive(dir, out var error))
                Log.Info($"Deleted pending plugin folder: {dir}");
            else
            {
                remaining.Add(dir);
                Log.Warn($"Pending plugin folder still locked: {dir} ({error})");
            }
        }

        if (remaining.Count == 0)
        {
            TryDeleteFile(path);
        }
        else
        {
            try
            {
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(remaining), Encoding.UTF8);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not update {PendingDeleteFileName}: {ex.Message}");
            }
        }
    }

    private void AddPendingDelete(string dir)
    {
        var path = Path.Combine(_pluginsRootDir, PendingDeleteFileName);
        var list = new List<string>();
        if (File.Exists(path))
        {
            try { list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? list; }
            catch { /* start fresh on corrupt file */ }
        }

        if (!list.Contains(dir, StringComparer.OrdinalIgnoreCase))
            list.Add(dir);

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    private static bool TryMoveToPendingDelete(string dir, out string pendingPath)
    {
        pendingPath = Path.Combine(
            Path.GetTempPath(),
            $"decklet-pending-delete-{Guid.NewGuid():N}");
        try
        {
            Directory.Move(dir, pendingPath);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not move '{dir}' to '{pendingPath}': {ex.Message}");
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    // ── Filesystem helpers ──────────────────────────────────────────────────

    /// <summary>Turns a plugin id into something Windows accepts as a folder name.</summary>
    private static string SafeDirectoryName(string pluginId)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars())
        {
            ':', '/', '\\', '*', '?', '"', '<', '>', '|',
        };

        var sb = new StringBuilder(pluginId.Length);
        foreach (var ch in pluginId)
            sb.Append(invalid.Contains(ch) ? '-' : ch);

        var name = sb.ToString().Trim().TrimEnd('.', ' ', '\t');
        return name.Length == 0 ? "plugin" : name;
    }

    private static string EnsureTrailingSeparator(string path)
        => path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);

        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);

        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
    }

    /// <summary>
    /// Recursive delete that retries briefly — anti-virus scanners and the GC finalizer
    /// thread can hold a handle for a few milliseconds right after an unload.
    /// </summary>
    private static bool TryDeleteDirectoryRecursive(string dir, out string? error)
    {
        error = null;
        if (!Directory.Exists(dir))
            return true;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (attempt < 4)
                    Thread.Sleep(25 * (attempt + 1));
            }
        }

        Log.Warn($"Could not remove directory '{dir}': {error}");
        return false;
    }

    // ── AssemblyLoadContext lifetime ────────────────────────────────────────

    /// <summary>
    /// Unloads a collectible context after a failed load. The context is local to the
    /// failed attempt so dropping it plus a GC pass releases its mapped dll handles.
    /// </summary>
    private static void AbortContext(PluginLoadContext context)
    {
        try { context.Unload(); } catch (Exception ex) { Log.Warn($"Context unload failed: {ex.Message}"); }
        context = null!;
        for (var i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(25);
        }
    }

    /// <summary>
    /// Drops every strong reference to plugin instances/providers and unloads every
    /// collectible context, then polls GC (up to ~10 × 25ms — a context with no live
    /// reference dies in the first round or two) until the contexts are collected.
    /// Called before deleting a plugin folder so Windows releases the mapped dll handles.
    /// The wait is deliberately short: it runs on the caller's (UI) thread, and when
    /// something still references a plugin the delete path falls back to a pending move.
    /// </summary>
    private void UnloadAllAndClear()
    {
        // Give running services and shutdown hooks a chance to release sockets, timers
        // and window hooks while their assemblies are still alive.
        StopAllServices();
        InvokeShutdownHooks(_plugins.Values.ToList());

        var weaks = UnloadAllContextsAndClear();

        for (var i = 0; i < 10 && weaks.Any(w => w.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weaks.Any(w => w.IsAlive))
                Thread.Sleep(25);
        }

        if (weaks.Any(w => w.IsAlive))
            Log.Warn("Some plugin load contexts are still alive after GC attempts.");
    }

    /// <summary>
    /// Unloads every context (failed loads included) and drops every host-owned
    /// strong reference, returning only weak handles. Deliberately kept in its own
    /// frame: the GC poll in the caller must not see a LoadedPlugin, a context or
    /// a provider snapshot sitting in a local of the polling method, or a Debug
    /// build (which reports every local as live until the method returns) could
    /// never collect the contexts.
    /// </summary>
    private List<WeakReference> UnloadAllContextsAndClear()
    {
        var weaks = new List<WeakReference>(_plugins.Count + _contexts.Count);

        // Unload contexts from failed loads first (never stored in _plugins).
        foreach (var ctx in _contexts.Select(c => c.Context))
        {
            weaks.Add(new WeakReference(ctx));
            try { ctx.Unload(); } catch (Exception ex) { Log.Warn($"Context unload failed: {ex.Message}"); }
        }
        _contexts.Clear();

        // Call Unload() while strong references still exist, recording only a WeakReference
        // for each. Then drop EVERY host-owned strong reference (instances, providers,
        // contexts) before polling GC so the collectible ALCs can actually die.
        foreach (var loaded in _plugins.Values)
        {
            var ctx = loaded.Context;
            weaks.Add(new WeakReference(ctx));
            try { ctx.Unload(); } catch (Exception ex) { Log.Warn($"Context unload failed: {ex.Message}"); }
        }

        ClearLoadedState();
        return weaks;
    }

    /// <summary>
    /// Partial unload used by <see cref="Reload"/>: unloads only plugins that do NOT run
    /// a background service, then rebuilds the provider registry. Service plugins stay
    /// loaded and keep running; <see cref="DiscoverAndLoad"/> skips their ids on re-scan.
    /// </summary>
    private void UnloadActionOnlyPlugins()
    {
        var weaks = UnloadActionOnlyContexts();
        RebuildActionProviders();

        // A plain reload changes no files, so a lingering context costs nothing here;
        // give it a couple of rounds (the warning below still flags a real leak) and move on.
        for (var i = 0; i < 5 && weaks.Any(w => w.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weaks.Any(w => w.IsAlive))
                Thread.Sleep(25);
        }

        if (weaks.Any(w => w.IsAlive))
            Log.Warn("Some plugin load contexts are still alive after GC attempts.");
    }

    /// <summary>
    /// Unloads the contexts of failed loads and of every non-service plugin, removing
    /// those from <see cref="_plugins"/>; returns only weak handles (see
    /// <see cref="UnloadAllContextsAndClear"/> for why this lives in its own frame).
    /// </summary>
    private List<WeakReference> UnloadActionOnlyContexts()
    {
        var weaks = new List<WeakReference>();

        // Unload contexts from failed loads first (never stored in _plugins).
        foreach (var ctx in _contexts.Select(c => c.Context))
        {
            try { ctx.Unload(); } catch (Exception ex) { Log.Warn($"Context unload failed: {ex.Message}"); }
        }
        _contexts.Clear();

        foreach (var loaded in _plugins.Values.ToList())
        {
            if (loaded.Instance is IDeckletBackgroundService)
                continue; // service plugins survive a hot reload

            var ctx = loaded.Context;
            weaks.Add(new WeakReference(ctx));
            try { ctx.Unload(); } catch (Exception ex) { Log.Warn($"Context unload failed: {ex.Message}"); }
            _plugins.Remove(loaded.Info.Id);
        }

        return weaks;
    }

    /// <summary>Drops all strong references to loaded plugin instances and providers.</summary>
    private void ClearLoadedState()
    {
        _plugins.Clear();
        _actionProviders.Clear();
        _errors.Clear();
        _enabledIds = ReadEnabledIds();
    }

    // ── Internal helpers used by PluginContext ──────────────────────────────

    /// <summary>
    /// Registers a provider into the capturing list of the plugin currently initializing.
    /// <see cref="PluginContext"/> passes its own list so we never retain a plugin-scoped
    /// provider in a host-wide dictionary that would outlive the plugin's load context.
    /// </summary>
    internal void RegisterActionProvider(
        IActionProvider provider,
        string pluginId,
        List<IActionProvider> capture)
    {
        var typeId = provider.Descriptor?.TypeId;
        if (string.IsNullOrWhiteSpace(typeId))
        {
            Log.Warn($"Plugin '{pluginId}': provider has no TypeId; ignored.");
            return;
        }

        if (capture.Any(p =>
                string.Equals(p.Descriptor?.TypeId, typeId, StringComparison.Ordinal)))
        {
            Log.Warn($"Plugin '{pluginId}': duplicate action TypeId '{typeId}' ignored.");
            return;
        }

        capture.Add(provider);
    }

    // ── IDisposable ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        try { _hostStopping?.Cancel(); } catch { /* shutting down */ }
        UnloadAllAndClear();
        _hostStopping?.Dispose();
        _hostStopping = null;
    }

    // ── Plugin state & load context ─────────────────────────────────────────

    private sealed class LoadedPlugin
    {
        internal LoadedPlugin(
            PluginInfo info,
            IDeckletPlugin instance,
            IReadOnlyList<IActionProvider> providers,
            PluginLoadContext context)
        {
            Info = info;
            Instance = instance;
            Providers = providers;
            Context = context;
        }

        internal PluginInfo Info;
        internal readonly IDeckletPlugin Instance;
        internal readonly IReadOnlyList<IActionProvider> Providers;
        internal readonly PluginLoadContext Context;
    }

    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        internal PluginLoadContext(string pluginAssemblyPath, string contextName)
            : base(contextName, isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Contract assemblies must be shared with the host so plugin implementations
            // of IPluginSettingsViewProvider are castable by the App.
            if (assemblyName.Name is "Decklet.Contracts" or
                                     "Decklet.Contracts.Wpf" or
                                     "Decklet.Core")
            {
                return null; // fall back to default context
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path != null)
                return LoadFromAssemblyPath(path);

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path != null)
                return LoadUnmanagedDllFromPath(path);

            return IntPtr.Zero;
        }
    }
}
