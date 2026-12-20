using AiProviderRouter.Core.Configuration;

namespace AiProviderRouter.Core.Plugins;

/// <summary>
/// Combines configured OCI registries, catalog discovery and plugin installation for the app UI
/// and automatic startup updates.
/// </summary>
public sealed class PluginRegistryService : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly PluginManager _plugins;
    private readonly PluginRegistryStore _store;
    private readonly OciRegistryClient _client;
    private readonly HttpClient? _ownedHttpClient;
    private readonly SemaphoreSlim _discoverLock = new(1, 1);
    private readonly object _snapshotGate = new();
    private PluginDiscoverySnapshot? _snapshot;
    private bool _disposed;

    public PluginRegistryService(
        SettingsStore settings,
        PluginManager plugins,
        HttpClient? httpClient = null,
        PluginRegistryStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plugins);
        _settings = settings;
        _plugins = plugins;
        _store = store ?? new PluginRegistryStore(settings.DataDirectory, logs: plugins.Logs);
        if (httpClient is null)
        {
            _ownedHttpClient = OciRegistryClient.CreateHttpClient();
            _client = new OciRegistryClient(_ownedHttpClient);
        }
        else
        {
            _client = new OciRegistryClient(httpClient);
        }
    }

    public IReadOnlyList<PluginRegistry> GetRegistries() => _store.GetRegistries();

    public PluginRegistry? FindRegistry(string id) => _store.Find(id);

    public PluginDiscoverySnapshot? Snapshot
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshot;
            }
        }
    }

    public PluginRegistry AddRegistry(
        string name,
        string reference,
        string? username = null,
        string? token = null,
        string? catalogTag = null)
    {
        ThrowIfDisposed();
        var registry = _store.Add(name, reference, username, token, catalogTag);
        _plugins.Logs.Write("info", string.Empty, string.Empty, string.Empty, "registry",
            $"Added plugin registry '{registry.Name}' ({registry.Reference}).");
        return registry;
    }

    public PluginRegistry AddDefaultRegistry()
    {
        ThrowIfDisposed();
        var registry = _store.AddDefaultRegistry();
        _plugins.Logs.Write("info", string.Empty, string.Empty, string.Empty, "registry",
            $"Opted in to the AiProvider Router plugin registry '{registry.Reference}'.");
        return registry;
    }

    public void RemoveRegistry(string id)
    {
        ThrowIfDisposed();
        var existing = _store.Find(id);
        _store.Remove(id);
        if (existing is null)
        {
            return;
        }

        lock (_snapshotGate)
        {
            if (_snapshot is not null)
            {
                _snapshot = new PluginDiscoverySnapshot
                {
                    CheckedAtUtc = _snapshot.CheckedAtUtc,
                    Registries = _snapshot.Registries
                        .Where(result => !result.Registry.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                        .ToList(),
                };
            }
        }

        _plugins.Logs.Write("info", string.Empty, string.Empty, string.Empty, "registry",
            $"Removed plugin registry '{existing.Name}' ({existing.Reference}). Installed plugins were kept.");
    }

    public async Task<PluginDiscoverySnapshot> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _discoverLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var registries = _store.GetRegistries();
            var checks = await Task.WhenAll(registries.Select(registry => CheckRegistryAsync(registry, cancellationToken)))
                .ConfigureAwait(false);
            var snapshot = new PluginDiscoverySnapshot
            {
                CheckedAtUtc = DateTimeOffset.UtcNow,
                Registries = checks,
            };
            lock (_snapshotGate)
            {
                _snapshot = snapshot;
            }

            return snapshot;
        }
        finally
        {
            _discoverLock.Release();
        }
    }

    public Task<PluginPackage> FetchPackageAsync(
        PluginRegistry registry,
        PluginCatalogEntry entry,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _client.FetchPluginPackageAsync(registry, entry, cancellationToken);
    }

    /// <summary>
    /// Installs newer catalog releases for already-installed plugins when automatic plugin updates
    /// are enabled. Updates that add permissions are skipped and logged for manual approval.
    /// </summary>
    public async Task<PluginAutoUpdateResult> RunAutoUpdatesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var result = new PluginAutoUpdateResult();
        if (!_settings.Current.AutoUpdatePlugins)
        {
            return result;
        }

        var snapshot = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        var statuses = _plugins.GetStatuses().ToDictionary(status => status.Config.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in snapshot.LatestPlugins())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = candidate.Entry;
            var registry = candidate.Registry;
            if (!statuses.TryGetValue(entry.Id, out var status))
            {
                continue;
            }

            if (!PluginVersion.TryParse(entry.Version, out var targetVersion) ||
                !PluginVersion.TryParse(status.Config.Version, out var installedVersion) ||
                targetVersion.CompareTo(installedVersion) <= 0)
            {
                continue;
            }

            var record = new PluginUpdateRecord
            {
                PluginId = entry.Id,
                FromVersion = status.Config.Version,
                ToVersion = entry.Version,
                RegistryName = registry.Name,
            };
            try
            {
                var package = await FetchPackageAsync(registry, entry, cancellationToken).ConfigureAwait(false);
                var preview = _plugins.Inspect(package);
                if (!preview.IsUpdate)
                {
                    record.Detail = "The installed plugin changed while automatic updates were running.";
                    result.Skipped.Add(record);
                    continue;
                }

                if (preview.AddedPermissions.Count > 0)
                {
                    var permissions = string.Join(", ", preview.AddedPermissions.Select(PluginPermissions.Label));
                    record.Detail = "Requires manual approval for new permissions: " + permissions;
                    result.Skipped.Add(record);
                    _plugins.Logs.Write("warn", entry.Id, entry.Version, string.Empty, "registry-update",
                        $"Automatic update skipped for '{status.Name}' {status.Config.Version} -> {entry.Version}: requests new permissions ({permissions}). Update it manually from the Plugins page.");
                    continue;
                }

                _plugins.Install(package, approveAddedPermissions: false);
                record.Detail = $"Updated from {registry.Name}.";
                result.Updated.Add(record);
                _plugins.Logs.Write("info", entry.Id, entry.Version, string.Empty, "registry-update",
                    $"Automatically updated '{status.Name}' from {status.Config.Version} to {entry.Version} using registry '{registry.Name}'.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                record.Detail = ex.Message;
                result.Failed.Add(record);
                _plugins.Logs.Write("error", entry.Id, entry.Version, string.Empty, "registry-update",
                    $"Automatic update of '{status.Name}' from {status.Config.Version} to {entry.Version} failed: {ex.Message}");
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ownedHttpClient?.Dispose();
        _discoverLock.Dispose();
    }

    private async Task<PluginRegistryCheckResult> CheckRegistryAsync(PluginRegistry registry, CancellationToken cancellationToken)
    {
        try
        {
            var catalog = await _client.FetchCatalogAsync(registry, cancellationToken).ConfigureAwait(false);
            var latest = new Dictionary<string, (PluginVersion Version, PluginCatalogEntry Entry)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in catalog.Plugins)
            {
                if (!PluginVersion.TryParse(entry.Version, out var version))
                {
                    continue;
                }

                if (!latest.TryGetValue(entry.Id, out var existing) || version.CompareTo(existing.Version) > 0)
                {
                    latest[entry.Id] = (version, entry);
                }
            }

            var plugins = latest.Values
                .Select(item => item.Entry)
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _plugins.Logs.Write("debug", string.Empty, string.Empty, string.Empty, "registry",
                $"Checked registry '{registry.Name}' ({registry.Reference}): {plugins.Count} plugin(s) available.");
            return new PluginRegistryCheckResult
            {
                Registry = registry,
                Plugins = plugins,
                CheckedAtUtc = DateTimeOffset.UtcNow,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            _plugins.Logs.Write("warn", string.Empty, string.Empty, string.Empty, "registry",
                $"Could not check registry '{registry.Name}' ({registry.Reference}): {ex.Message}");
            return new PluginRegistryCheckResult
            {
                Registry = registry,
                Error = ex.Message,
                CheckedAtUtc = DateTimeOffset.UtcNow,
            };
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PluginRegistryService));
        }
    }
}
