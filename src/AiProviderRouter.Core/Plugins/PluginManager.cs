using System.Text.Json;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Plugins;

/// <summary>
/// Owns installed plugin state, packages, compiled runtimes and log storage. Runtimes are loaded
/// for enabled plugins only. A failed plugin remains visible with its load error; requests that
/// match it fail closed until it is disabled, updated or uninstalled.
/// </summary>
public sealed class PluginManager : IDisposable
{
    public const string BundledPluginId = PluginIds.OpenCodeGoSession;
    public const string BundledPluginDisplayName = "OpenCode Go Visual Studio Adaptor";
    public const string HeaderInjectionPluginId = PluginIds.HeaderInjection;
    public const string HeaderInjectionPluginDisplayName = "Header injection";
    public const string ProviderPluginId = PluginIds.AnthropicProvider;
    public const string ProviderPluginDisplayName = "Anthropic provider";
    private static readonly Regex ProviderIdPattern = new("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HeaderNamePattern = new("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly SettingsStore _settings;
    private readonly PluginRuntimeLimits _limits;
    private readonly string _installedRoot;
    private readonly string _previousRoot;
    private readonly string _bundledDirectory;
    private readonly string _headerInjectionBundledDirectory;
    private readonly string _providerPluginBundledDirectory;
    private readonly string _statePath;
    private PluginStateDocument _state;
    private Dictionary<string, PluginRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private string _bundledStartupError = string.Empty;
    private string _headerInjectionStartupError = string.Empty;
    private string _providerPluginStartupError = string.Empty;
    private bool _initialized;
    private bool _disposed;

    public PluginManager(
        SettingsStore settings,
        PluginRuntimeLimits? limits = null,
        string? bundledDirectory = null,
        string? headerInjectionBundledDirectory = null,
        string? providerPluginBundledDirectory = null)
    {
        _settings = settings;
        _limits = limits?.Clone() ?? new PluginRuntimeLimits();
        DataDirectory = settings.DataDirectory;
        var pluginsRoot = Path.Combine(DataDirectory, "plugins");
        _installedRoot = Path.Combine(pluginsRoot, "installed");
        _previousRoot = Path.Combine(pluginsRoot, "previous");
        _statePath = Path.Combine(DataDirectory, "plugins.json");
        _bundledDirectory = bundledDirectory ?? Path.Combine(AppContext.BaseDirectory, "plugins", BundledPluginId);
        _headerInjectionBundledDirectory = headerInjectionBundledDirectory ?? Path.Combine(AppContext.BaseDirectory, "plugins", HeaderInjectionPluginId);
        _providerPluginBundledDirectory = providerPluginBundledDirectory ?? Path.Combine(AppContext.BaseDirectory, "plugins", ProviderPluginId);
        Logs = new PluginLogStore(DataDirectory);
        _state = LoadState();
        Initialize();
    }

    public static bool IsBundledPlugin(string id) =>
        id.Equals(BundledPluginId, StringComparison.OrdinalIgnoreCase) ||
        id.Equals(HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase) ||
        id.Equals(ProviderPluginId, StringComparison.OrdinalIgnoreCase);

    public string DataDirectory { get; }
    public PluginLogStore Logs { get; }
    public string InstalledRoot => _installedRoot;
    public PluginRuntimeLimits Limits => _limits.Clone();
    public event EventHandler? Changed;

    public bool BundledPluginInstalled
    {
        get
        {
            lock (_gate)
            {
                return _state.Plugins.Any(p => p.Id.Equals(BundledPluginId, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    public string BundledStartupError
    {
        get
        {
            lock (_gate)
            {
                return _bundledStartupError;
            }
        }
    }

    public bool HeaderInjectionPluginInstalled
    {
        get
        {
            lock (_gate)
            {
                return _state.Plugins.Any(p => p.Id.Equals(HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    public string HeaderInjectionStartupError
    {
        get
        {
            lock (_gate)
            {
                return _headerInjectionStartupError;
            }
        }
    }

    public bool ProviderPluginInstalled
    {
        get
        {
            lock (_gate)
            {
                return _state.Plugins.Any(p => p.Id.Equals(ProviderPluginId, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    public string ProviderPluginStartupError
    {
        get
        {
            lock (_gate)
            {
                return _providerPluginStartupError;
            }
        }
    }

    public void Initialize()
    {
        var changed = false;
        lock (_gate)
        {
            if (_initialized || _disposed)
            {
                return;
            }

            _initialized = true;
            changed = SeedOrUpdateBundledLocked();
            changed |= SeedOrUpdateHeaderInjectionLocked();
            changed |= SeedOrUpdateProviderPluginLocked();

            var settings = _settings.Current;
            if ((_state.BundledPluginSeeded && settings.LegacyInjectSessionHeader is not null) ||
                (_state.HeaderInjectionPluginSeeded &&
                 (settings.LegacyOverrideUserAgent is not null ||
                  settings.LegacyUserAgent is not null ||
                  settings.LegacyInjectStreamUsageOption is not null)))
            {
                try
                {
                    _settings.Update(s =>
                    {
                        if (_state.BundledPluginSeeded)
                        {
                            s.LegacyInjectSessionHeader = null;
                        }

                        if (_state.HeaderInjectionPluginSeeded)
                        {
                            s.LegacyOverrideUserAgent = null;
                            s.LegacyUserAgent = null;
                            s.LegacyInjectStreamUsageOption = null;
                        }
                    });
                }
                catch (Exception ex)
                {
                    Logs.Write("warn", string.Empty, string.Empty, string.Empty, "migration", "Could not clear legacy settings values: " + ex.Message);
                }
            }

            if (_state.BundledPluginSeeded &&
                !_state.Plugins.Any(p => p.Id.Equals(BundledPluginId, StringComparison.OrdinalIgnoreCase)))
            {
                Logs.Write("info", BundledPluginId, string.Empty, string.Empty, "startup",
                    "The bundled OpenCode Go Visual Studio Adaptor is not installed. Restore it from the Plugins page if clients need x-opencode-session.");
            }

            if (_state.HeaderInjectionPluginSeeded &&
                !_state.Plugins.Any(p => p.Id.Equals(HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase)))
            {
                Logs.Write("info", HeaderInjectionPluginId, string.Empty, string.Empty, "startup",
                    "The bundled Header injection plugin is not installed. Restore it from the Plugins page if provider requests need User-Agent or stream usage defaults.");
            }

            if (_state.ProviderPluginSeeded &&
                !_state.Plugins.Any(p => p.Id.Equals(ProviderPluginId, StringComparison.OrdinalIgnoreCase)))
            {
                Logs.Write("info", ProviderPluginId, string.Empty, string.Empty, "startup",
                    "The bundled Anthropic provider plugin is not installed. Restore it from the Plugins page if the Add Provider dialog should offer Anthropic.");
            }

            RebuildRuntimesLocked();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public IReadOnlyList<PluginStatus> GetStatuses()
    {
        lock (_gate)
        {
            var list = new List<PluginStatus>(_state.Plugins.Count);
            foreach (var config in _state.Plugins)
            {
                PluginManifest? manifest = null;
                string? error = null;
                if (_runtimes.TryGetValue(config.Id, out var runtime))
                {
                    manifest = runtime.Manifest;
                }
                else
                {
                    if (_loadErrors.TryGetValue(config.Id, out var loadError))
                    {
                        error = loadError;
                    }

                    TryReadInstalledManifestLocked(config, out manifest, out var readError);
                    if (config.Enabled && error is null && readError is not null)
                    {
                        error = readError;
                    }
                }

                list.Add(new PluginStatus
                {
                    Config = config.Clone(),
                    Manifest = manifest,
                    RuntimeReady = _runtimes.ContainsKey(config.Id),
                    LoadError = error,
                    HasPreviousVersion = !string.IsNullOrEmpty(config.PreviousVersion) &&
                                         Directory.Exists(PreviousDir(config.Id, config.PreviousVersion)),
                });
            }

            return list;
        }
    }

    public PluginInstallPreview Inspect(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var manifest = PluginPackageReader.ValidateManifest(package.Manifest);
        lock (_gate)
        {
            var existing = FindLocked(manifest.Id);
            if (existing is null)
            {
                return new PluginInstallPreview
                {
                    Manifest = manifest,
                    IsNew = true,
                };
            }

            var added = manifest.Permissions
                .Where(p => !existing.ApprovedPermissions.Contains(p, StringComparer.Ordinal))
                .ToList();
            return new PluginInstallPreview
            {
                Manifest = manifest,
                IsUpdate = true,
                Existing = existing.Clone(),
                AddedPermissions = added,
            };
        }
    }

    public PluginStatus Install(PluginPackage package, bool approveAddedPermissions = false)
    {
        ArgumentNullException.ThrowIfNull(package);
        var manifest = PluginPackageReader.ValidateManifest(package.Manifest);
        var changed = false;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                PluginVersion.TryParse(manifest.Version, out var incomingVersion);
                var existing = FindLocked(manifest.Id);
                if (existing is not null)
                {
                    PluginVersion.TryParse(existing.Version, out var currentVersion);
                    var comparison = incomingVersion.CompareTo(currentVersion);
                    if (comparison == 0)
                    {
                        throw new PluginInstallException($"Plugin '{manifest.Id}' version {manifest.Version} is already installed. Bump the version to install a changed build.");
                    }

                    if (comparison < 0)
                    {
                        throw new PluginInstallException(
                            $"Plugin '{manifest.Id}' {manifest.Version} is older than the installed {existing.Version}. Use Rollback to switch to the retained previous version, or uninstall first.");
                    }

                    var added = manifest.Permissions
                        .Where(p => !existing.ApprovedPermissions.Contains(p, StringComparer.Ordinal))
                        .ToList();
                    if (added.Count > 0 && !approveAddedPermissions)
                    {
                        throw new PluginInstallException(
                            $"Plugin '{manifest.Id}' {manifest.Version} requests additional permissions: {string.Join(", ", added.Select(PluginPermissions.Label))}. Confirm the escalation to install it.");
                    }
                }

                CommitInstallLocked(package, manifest, existing);
                changed = true;
            }
        }
        finally
        {
            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        return GetStatuses().First(s => s.Config.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
    }

    public void InstallBundledPlugin()
    {
        PluginPackage package;
        try
        {
            package = PluginPackageReader.ReadFromDirectory(_bundledDirectory, "bundled");
        }
        catch (Exception ex)
        {
            throw new PluginInstallException($"The bundled plugin could not be read from '{_bundledDirectory}': {ex.Message}", ex);
        }

        var bundleExists = false;
        var restoreChanged = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var existing = FindLocked(BundledPluginId);
            if (existing is not null)
            {
                PluginVersion.TryParse(existing.Version, out var existingVersion);
                PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                if (bundledVersion.CompareTo(existingVersion) <= 0)
                {
                    throw new PluginInstallException($"The bundled {BundledPluginId} {package.Manifest.Version} is already installed.");
                }
            }

            CommitInstallLocked(package, package.Manifest, existing);
            _state.BundledPluginSeeded = true;
            _bundledStartupError = string.Empty;
            SaveStateLocked();
            bundleExists = true;
        }

        if (bundleExists)
        {
            try
            {
                if (_settings.Current.LegacyInjectSessionHeader is not null)
                {
                    _settings.Update(s => s.LegacyInjectSessionHeader = null);
                }
            }
            catch
            {
                // Setting migration is best effort once the package is installed.
            }

            restoreChanged = true;
        }

        if (restoreChanged)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void InstallBundledHeaderPlugin()
    {
        PluginPackage package;
        try
        {
            package = ReadBundledHeaderPackage();
        }
        catch (Exception ex)
        {
            throw new PluginInstallException(
                $"The bundled Header injection plugin could not be read from '{_headerInjectionBundledDirectory}': {ex.Message}",
                ex);
        }

        var legacyValues = LegacyHeaderInjectionValues();
        var changed = false;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                var existing = FindLocked(HeaderInjectionPluginId);
                if (existing is not null)
                {
                    PluginVersion.TryParse(existing.Version, out var existingVersion);
                    PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                    if (bundledVersion.CompareTo(existingVersion) <= 0)
                    {
                        throw new PluginInstallException($"The bundled {HeaderInjectionPluginId} {package.Manifest.Version} is already installed.");
                    }
                }

                CommitInstallLocked(package, package.Manifest, existing, initialSettings: legacyValues);
                _state.HeaderInjectionPluginSeeded = true;
                _headerInjectionStartupError = string.Empty;
                SaveStateLocked();
                changed = true;
            }

            ClearLegacyHeaderSettings();
        }
        finally
        {
            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public void InstallBundledProviderPlugin()
    {
        PluginPackage package;
        try
        {
            package = ReadBundledProviderPackage();
        }
        catch (Exception ex)
        {
            throw new PluginInstallException(
                $"The bundled Anthropic provider plugin could not be read from '{_providerPluginBundledDirectory}': {ex.Message}",
                ex);
        }

        var changed = false;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                var existing = FindLocked(ProviderPluginId);
                if (existing is not null)
                {
                    PluginVersion.TryParse(existing.Version, out var existingVersion);
                    PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                    if (bundledVersion.CompareTo(existingVersion) <= 0)
                    {
                        throw new PluginInstallException($"The bundled {ProviderPluginId} {package.Manifest.Version} is already installed.");
                    }
                }

                CommitInstallLocked(package, package.Manifest, existing);
                _state.ProviderPluginSeeded = true;
                _providerPluginStartupError = string.Empty;
                SaveStateLocked();
                changed = true;
            }
        }
        finally
        {
            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Returns the provider presets contributed by enabled, loaded provider-catalog plugins.
    /// Invalid, failed or duplicate presets are logged and skipped so the Add Provider dialog remains usable.
    /// </summary>
    public async Task<IReadOnlyList<ProviderPreset>> GetProviderPresetsAsync(CancellationToken cancellationToken = default)
    {
        var sources = new List<(PluginRuntime Runtime, PluginRuntimeLease Lease)>();
        lock (_gate)
        {
            ThrowIfDisposed();
            foreach (var entry in _state.Plugins)
            {
                if (!entry.Enabled ||
                    !TryGetPluginKindLocked(entry, out var kind) ||
                    kind != PluginKinds.Provider ||
                    !_runtimes.TryGetValue(entry.Id, out var runtime))
                {
                    continue;
                }

                try
                {
                    sources.Add((runtime, runtime.AcquireLease()));
                }
                catch (ObjectDisposedException)
                {
                    // The runtime was retired while taking the snapshot.
                }
            }
        }

        var results = new List<ProviderPreset>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in ProviderPresets.All)
        {
            seenKeys.Add(preset.Key);
            seenNames.Add(preset.Name);
            if (!string.IsNullOrEmpty(preset.BaseUrl))
            {
                seenUrls.Add(preset.BaseUrl);
            }
        }

        try
        {
            foreach (var (runtime, lease) in sources)
            {
                _ = lease;
                try
                {
                    var raw = await runtime.InvokeProviderPresetsAsync(cancellationToken).ConfigureAwait(false);
                    var presets = PluginValueCodec.ReadProviderPresets(raw, runtime.Limits);
                    foreach (var candidate in presets)
                    {
                        var preset = ValidateProviderPreset(candidate);
                        if (!seenKeys.Add(preset.Key) || !seenNames.Add(preset.Name) || !seenUrls.Add(preset.BaseUrl))
                        {
                            Logs.Write("warn", runtime.Id, runtime.Version, string.Empty, "provider-presets",
                                $"Ignored duplicate provider preset '{preset.Key}' ({preset.Name}, {preset.BaseUrl}).");
                            continue;
                        }

                        results.Add(preset);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    Logs.Write("error", runtime.Id, runtime.Version, string.Empty, "provider-presets",
                        $"Could not read provider presets: {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (var (_, lease) in sources)
            {
                lease.Dispose();
            }
        }

        return results;
    }

    private static ProviderPreset ValidateProviderPreset(ProviderPreset raw)
    {
        var key = (raw.Key ?? string.Empty).Trim().ToLowerInvariant();
        if (!ProviderIdPattern.IsMatch(key))
        {
            throw new FormatException($"Provider preset key '{raw.Key}' is invalid; use lowercase letters, digits or dashes.");
        }

        var name = (raw.Name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 100 || name.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new FormatException($"Provider preset '{key}' needs a single-line name of 1-100 characters.");
        }

        string baseUrl;
        try
        {
            baseUrl = ProviderUrlHelper.NormalizeBaseUrl(raw.BaseUrl);
        }
        catch (FormatException ex)
        {
            throw new FormatException($"Provider preset '{key}' has an invalid base URL: {ex.Message}");
        }

        var description = (raw.Description ?? string.Empty).Trim();
        if (description.Length is < 1 or > 500 || description.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new FormatException($"Provider preset '{key}' needs a single-line description of 1-500 characters.");
        }

        var apiKeyHeader = string.IsNullOrWhiteSpace(raw.ApiKeyHeader) ? "Authorization" : raw.ApiKeyHeader.Trim();
        if (apiKeyHeader.Length > 128 || !HeaderNamePattern.IsMatch(apiKeyHeader))
        {
            throw new FormatException($"Provider preset '{key}' has an invalid API key header name.");
        }

        var apiKeyPrefix = raw.ApiKeyPrefix ?? string.Empty;
        if (apiKeyPrefix.Length > 64 || apiKeyPrefix.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new FormatException($"Provider preset '{key}' has an invalid API key prefix.");
        }

        var defaultHeaders = raw.DefaultHeaders ?? Array.Empty<ProviderHeader>();
        if (defaultHeaders.Count > 32)
        {
            throw new FormatException($"Provider preset '{key}' declares more than 32 default headers.");
        }

        var headers = new List<ProviderHeader>(defaultHeaders.Count);
        foreach (var header in defaultHeaders)
        {
            var headerName = (header?.Name ?? string.Empty).Trim();
            var headerValue = header?.Value ?? string.Empty;
            if (!HeaderNamePattern.IsMatch(headerName) ||
                headerName.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException($"Provider preset '{key}' declares an invalid or reserved default header '{headerName}'.");
            }

            if (headerValue.Length > 8192 || headerValue.Any(c => c is '\r' or '\n' or '\0'))
            {
                throw new FormatException($"Provider preset '{key}' default header '{headerName}' has an invalid value.");
            }

            headers.Add(new ProviderHeader(headerName, headerValue));
        }

        return new ProviderPreset(key, name, baseUrl, description)
        {
            ApiKeyHeader = apiKeyHeader,
            ApiKeyPrefix = apiKeyPrefix,
            DefaultHeaders = headers,
        };
    }

    public void SetSettings(string pluginId, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = FindLocked(pluginId) ?? throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            if (!TryReadInstalledManifestLocked(entry, out var manifest, out var error) || manifest is null)
            {
                throw new PluginInstallException($"Could not read plugin '{pluginId}' settings definition: {error}");
            }

            Dictionary<string, string> normalized;
            try
            {
                normalized = PluginSettings.Merge(manifest, entry.Settings, values, rejectUnknown: true);
            }
            catch (PluginSettingsException ex)
            {
                throw new PluginInstallException(ex.Message, ex);
            }

            entry.Settings = normalized;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStateLocked();
            RebuildRuntimesLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetEnabled(string pluginId, bool enabled)
    {
        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = FindLocked(pluginId) ?? throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            if (entry.Enabled == enabled)
            {
                return;
            }

            entry.Enabled = enabled;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStateLocked();
            RebuildRuntimesLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetProviders(string pluginId, bool allProviders, IEnumerable<string> providerIds)
    {
        var normalized = (providerIds ?? Array.Empty<string>())
            .Select(id => (id ?? string.Empty).Trim().ToLowerInvariant())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var id in normalized)
        {
            if (!ProviderIdPattern.IsMatch(id))
            {
                throw new PluginInstallException($"Provider id '{id}' is invalid.");
            }
        }

        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = FindLocked(pluginId) ?? throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            entry.AllProviders = allProviders;
            entry.ProviderIds = normalized;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStateLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Move(string pluginId, int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var index = _state.Plugins.FindIndex(p => p.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            }

            var target = index + delta;
            if (target < 0 || target >= _state.Plugins.Count)
            {
                return;
            }

            (_state.Plugins[index], _state.Plugins[target]) = (_state.Plugins[target], _state.Plugins[index]);
            SaveStateLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Uninstall(string pluginId)
    {
        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = FindLocked(pluginId) ?? throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            _state.Plugins.Remove(entry);
            SaveStateLocked();

            try
            {
                var pluginRoot = InstalledRootFor(entry.Id);
                if (Directory.Exists(pluginRoot))
                {
                    Directory.Delete(pluginRoot, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Logs.Write("warn", entry.Id, entry.Version, string.Empty, "uninstall", "Plugin removed from state, but its files could not be deleted: " + ex.Message);
            }

            try
            {
                if (Directory.Exists(PreviousRootFor(entry.Id)))
                {
                    Directory.Delete(PreviousRootFor(entry.Id), recursive: true);
                }
            }
            catch
            {
                // best effort
            }

            RebuildRuntimesLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Rollback(string pluginId)
    {
        var changed = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = FindLocked(pluginId) ?? throw new PluginInstallException($"Unknown plugin '{pluginId}'.");
            var previousVersion = entry.PreviousVersion;
            if (string.IsNullOrEmpty(previousVersion))
            {
                throw new PluginInstallException($"Plugin '{entry.Id}' has no retained previous version.");
            }

            var previousDir = PreviousDir(entry.Id, previousVersion);
            if (!Directory.Exists(previousDir))
            {
                throw new PluginInstallException($"The retained files for '{entry.Id}' {previousVersion} are missing.");
            }

            PluginPackage previousPackage;
            try
            {
                previousPackage = PluginPackageReader.ReadFromDirectory(previousDir, "local-rollback");
            }
            catch (Exception ex)
            {
                throw new PluginInstallException($"The previous package for '{entry.Id}' could not be read: {ex.Message}", ex);
            }

            if (!previousPackage.Manifest.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) ||
                !previousPackage.Manifest.Version.Equals(previousVersion, StringComparison.Ordinal))
            {
                throw new PluginInstallException("The retained previous package does not match the installed plugin state.");
            }

            var currentVersion = entry.Version;
            var currentDir = InstalledDir(entry.Id, currentVersion);
            var targetCurrentDir = InstalledDir(entry.Id, previousVersion);
            var newPreviousDir = PreviousDir(entry.Id, currentVersion);
            var staging = Path.Combine(_installedRoot, ".rollback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_installedRoot);

            try
            {
                if (Directory.Exists(previousDir))
                {
                    Directory.Move(previousDir, staging);
                }

                if (Directory.Exists(targetCurrentDir))
                {
                    Directory.Delete(targetCurrentDir, recursive: true);
                }

                if (Directory.Exists(currentDir))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(newPreviousDir)!);
                    Directory.Move(currentDir, newPreviousDir);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetCurrentDir)!);
                Directory.Move(staging, targetCurrentDir);
            }
            catch (Exception ex)
            {
                TryRestoreDirectory(staging, targetCurrentDir);
                TryRestoreDirectory(newPreviousDir, currentDir);
                TryRestoreDirectory(previousDir, staging);
                throw new PluginInstallException($"Could not roll back '{entry.Id}': {ex.Message}", ex);
            }

            entry.Version = previousVersion;
            entry.ComponentSha256 = previousPackage.ComponentSha256;
            entry.ApprovedPermissions = previousPackage.Manifest.Permissions.ToList();
            try
            {
                entry.Settings = PluginSettings.Merge(previousPackage.Manifest, entry.Settings);
            }
            catch (PluginSettingsException)
            {
                entry.Settings = PluginSettings.Merge(previousPackage.Manifest, null);
            }

            entry.PreviousVersion = currentVersion;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStateLocked();
            RebuildRuntimesLocked();
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Returns a pipeline pinned to the currently loaded runtimes for this provider. The returned
    /// object owns runtime leases and must be disposed when the request completes.
    /// </summary>
    public PluginPipeline AcquirePipeline(string providerId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var leases = new List<PluginRuntimeLease>();
            try
            {
                foreach (var entry in _state.Plugins)
                {
                    if (!entry.Enabled || !entry.AppliesTo(providerId))
                    {
                        continue;
                    }

                    // Provider-catalog plugins describe Add Provider presets; they are not part of
                    // the data-plane request transform pipeline.
                    if (TryGetPluginKindLocked(entry, out var kind) && kind == PluginKinds.Provider)
                    {
                        continue;
                    }

                    if (!_runtimes.TryGetValue(entry.Id, out var runtime))
                    {
                        var detail = _loadErrors.TryGetValue(entry.Id, out var error) ? error : "runtime is not ready";
                        throw new PluginExecutionException(
                            $"Plugin '{entry.Id}' is enabled for provider '{providerId}' but could not be loaded: {detail}. Disable, update or uninstall it on the Plugins page.",
                            entry.Id);
                    }

                    leases.Add(runtime.AcquireLease());
                }

                return new PluginPipeline(leases, Logs);
            }
            catch
            {
                foreach (var lease in leases)
                {
                    lease.Dispose();
                }

                throw;
            }
        }
    }

    public bool HasEnabledPluginFor(string providerId)
    {
        lock (_gate)
        {
            return _state.Plugins.Any(entry =>
                entry.Enabled &&
                entry.AppliesTo(providerId) &&
                (!TryGetPluginKindLocked(entry, out var kind) || kind != PluginKinds.Provider));
        }
    }

    private bool TryGetPluginKindLocked(InstalledPlugin entry, out string kind)
    {
        if (_runtimes.TryGetValue(entry.Id, out var runtime))
        {
            kind = runtime.Manifest.Kind;
            return true;
        }

        if (TryReadInstalledManifestLocked(entry, out var manifest, out _) && manifest is not null)
        {
            kind = manifest.Kind;
            return true;
        }

        kind = PluginKinds.Transform;
        return false;
    }

    public void ClearLogs() => Logs.Clear();

    public void Dispose()
    {
        List<PluginRuntime> runtimes;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            runtimes = _runtimes.Values.ToList();
            _runtimes = new Dictionary<string, PluginRuntime>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var runtime in runtimes)
        {
            try { runtime.Retire(); } catch { /* ignore */ }
        }
    }

    private bool SeedOrUpdateBundledLocked()
    {
        var changed = false;
        var bundledExists = FindLocked(BundledPluginId) is not null;

        if (!_state.BundledPluginSeeded)
        {
            try
            {
                var package = PluginPackageReader.ReadFromDirectory(_bundledDirectory, "bundled");
                if (!package.Manifest.Id.Equals(BundledPluginId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PluginPackageException($"Bundled package id '{package.Manifest.Id}' does not match '{BundledPluginId}'.");
                }

                var enabled = _settings.Current.LegacyInjectSessionHeader ?? true;
                var seededEntry = new InstalledPlugin
                {
                    Id = package.Manifest.Id,
                    Version = package.Manifest.Version,
                    Enabled = enabled,
                    AllProviders = package.Manifest.DefaultProviderIds is null,
                    ProviderIds = package.Manifest.DefaultProviderIds?.ToList() ?? new List<string>(),
                    ApprovedPermissions = package.Manifest.Permissions.ToList(),
                    SourceKind = "bundled",
                    SourceLocation = _bundledDirectory,
                    ComponentSha256 = package.ComponentSha256,
                    InstalledAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

                CommitInstallFilesLocked(package, seededEntry, existing: null);
                _state.Plugins.Add(seededEntry);
                _state.BundledPluginSeeded = true;
                _bundledStartupError = string.Empty;
                Logs.Write("info", package.Manifest.Id, package.Manifest.Version, string.Empty, "install",
                    $"Installed bundled plugin '{package.Manifest.Name}'{(enabled ? string.Empty : " (disabled by migrated settings)")}.");
                SaveStateLocked();
                changed = true;
                bundledExists = true;
            }
            catch (Exception ex)
            {
                _bundledStartupError = $"Bundled plugin '{BundledPluginId}' could not be installed from '{_bundledDirectory}': {ex.Message}";
                Logs.Write("error", BundledPluginId, string.Empty, string.Empty, "install", _bundledStartupError);
                changed = true;
            }
        }
        else if (bundledExists)
        {
            try
            {
                var entry = FindLocked(BundledPluginId)!;
                var package = PluginPackageReader.ReadFromDirectory(_bundledDirectory, "bundled");
                PluginVersion.TryParse(entry.Version, out var installedVersion);
                PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                if (package.Manifest.Id.Equals(BundledPluginId, StringComparison.OrdinalIgnoreCase))
                {
                    if (bundledVersion.CompareTo(installedVersion) > 0)
                    {
                        CommitInstallLocked(package, package.Manifest, entry, preserveEnabledState: true);
                        changed = true;
                    }
                    else if (bundledVersion.CompareTo(installedVersion) == 0)
                    {
                        changed |= RefreshBundledDisplayMetadataLocked(entry, package);
                    }
                }
            }
            catch (Exception ex)
            {
                _bundledStartupError = $"The bundled plugin update could not be applied: {ex.Message}";
                Logs.Write("error", BundledPluginId, string.Empty, string.Empty, "update", _bundledStartupError);
                changed = true;
            }
        }

        return changed;
    }

    private PluginPackage ReadBundledHeaderPackage()
    {
        var package = PluginPackageReader.ReadFromDirectory(_headerInjectionBundledDirectory, "bundled");
        if (!package.Manifest.Id.Equals(HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPackageException(
                $"Bundled package id '{package.Manifest.Id}' does not match '{HeaderInjectionPluginId}'.");
        }

        return package;
    }

    private Dictionary<string, string> LegacyHeaderInjectionValues()
    {
        var settings = _settings.Current;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (settings.LegacyOverrideUserAgent is { } overrideUserAgent)
        {
            values[HeaderInjectionSettingKeys.OverrideUserAgent] = overrideUserAgent ? "true" : "false";
        }

        if (settings.LegacyUserAgent is { } userAgent)
        {
            var value = userAgent.Trim();
            if (value.Length is > 0 and <= 200 && !value.Any(c => c is '\r' or '\n' or '\0'))
            {
                values[HeaderInjectionSettingKeys.UserAgent] = value;
            }
        }

        if (settings.LegacyInjectStreamUsageOption is { } injectStreamUsage)
        {
            values[HeaderInjectionSettingKeys.InjectStreamUsage] = injectStreamUsage ? "true" : "false";
        }

        return values;
    }

    private void ClearLegacyHeaderSettings()
    {
        try
        {
            var settings = _settings.Current;
            if (settings.LegacyOverrideUserAgent is not null ||
                settings.LegacyUserAgent is not null ||
                settings.LegacyInjectStreamUsageOption is not null)
            {
                _settings.Update(s =>
                {
                    s.LegacyOverrideUserAgent = null;
                    s.LegacyUserAgent = null;
                    s.LegacyInjectStreamUsageOption = null;
                });
            }
        }
        catch (Exception ex)
        {
            Logs.Write("warn", HeaderInjectionPluginId, string.Empty, string.Empty, "migration",
                "Could not clear legacy header settings: " + ex.Message);
        }
    }

    private bool SeedOrUpdateHeaderInjectionLocked()
    {
        var changed = false;
        var exists = FindLocked(HeaderInjectionPluginId) is not null;

        if (!_state.HeaderInjectionPluginSeeded)
        {
            try
            {
                var package = ReadBundledHeaderPackage();
                var legacyValues = LegacyHeaderInjectionValues();
                var settings = PluginSettings.Merge(package.Manifest, null, legacyValues);
                var seededEntry = new InstalledPlugin
                {
                    Id = package.Manifest.Id,
                    Version = package.Manifest.Version,
                    Enabled = true,
                    AllProviders = package.Manifest.DefaultProviderIds is null,
                    ProviderIds = package.Manifest.DefaultProviderIds?.ToList() ?? new List<string>(),
                    ApprovedPermissions = package.Manifest.Permissions.ToList(),
                    Settings = settings,
                    SourceKind = "bundled",
                    SourceLocation = _headerInjectionBundledDirectory,
                    ComponentSha256 = package.ComponentSha256,
                    InstalledAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

                ValidateRuntimeLocked(package.Manifest, package);
                CommitInstallFilesLocked(package, seededEntry, existing: null);
                _state.Plugins.Add(seededEntry);
                _state.HeaderInjectionPluginSeeded = true;
                _headerInjectionStartupError = string.Empty;
                Logs.Write("info", package.Manifest.Id, package.Manifest.Version, string.Empty, "install",
                    $"Installed bundled plugin '{package.Manifest.Name}'.");
                SaveStateLocked();
                changed = true;
            }
            catch (Exception ex)
            {
                _headerInjectionStartupError =
                    $"Bundled plugin '{HeaderInjectionPluginId}' could not be installed from '{_headerInjectionBundledDirectory}': {ex.Message}";
                Logs.Write("error", HeaderInjectionPluginId, string.Empty, string.Empty, "install", _headerInjectionStartupError);
                changed = true;
            }
        }
        else if (exists)
        {
            try
            {
                var entry = FindLocked(HeaderInjectionPluginId)!;
                var package = ReadBundledHeaderPackage();
                PluginVersion.TryParse(entry.Version, out var installedVersion);
                PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                if (bundledVersion.CompareTo(installedVersion) > 0)
                {
                    CommitInstallLocked(package, package.Manifest, entry, preserveEnabledState: true);
                    changed = true;
                }
                else if (bundledVersion.CompareTo(installedVersion) == 0)
                {
                    changed |= RefreshBundledDisplayMetadataLocked(entry, package);
                }
            }
            catch (Exception ex)
            {
                _headerInjectionStartupError = $"The bundled Header injection plugin update could not be applied: {ex.Message}";
                Logs.Write("error", HeaderInjectionPluginId, string.Empty, string.Empty, "update", _headerInjectionStartupError);
                changed = true;
            }
        }

        return changed;
    }

    private PluginPackage ReadBundledProviderPackage()
    {
        var package = PluginPackageReader.ReadFromDirectory(_providerPluginBundledDirectory, "bundled");
        if (!package.Manifest.Id.Equals(ProviderPluginId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPackageException(
                $"Bundled package id '{package.Manifest.Id}' does not match '{ProviderPluginId}'.");
        }

        if (package.Manifest.Kind != PluginKinds.Provider)
        {
            throw new PluginPackageException(
                $"Bundled package '{ProviderPluginId}' must declare kind \"{PluginKinds.Provider}\".");
        }

        return package;
    }

    private bool SeedOrUpdateProviderPluginLocked()
    {
        var changed = false;
        var exists = FindLocked(ProviderPluginId) is not null;

        if (!_state.ProviderPluginSeeded)
        {
            try
            {
                var package = ReadBundledProviderPackage();
                var seededEntry = new InstalledPlugin
                {
                    Id = package.Manifest.Id,
                    Version = package.Manifest.Version,
                    Enabled = true,
                    AllProviders = true,
                    ProviderIds = new List<string>(),
                    ApprovedPermissions = new List<string>(),
                    Settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    SourceKind = "bundled",
                    SourceLocation = _providerPluginBundledDirectory,
                    ComponentSha256 = package.ComponentSha256,
                    InstalledAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

                ValidateRuntimeLocked(package.Manifest, package);
                CommitInstallFilesLocked(package, seededEntry, existing: null);
                _state.Plugins.Add(seededEntry);
                _state.ProviderPluginSeeded = true;
                _providerPluginStartupError = string.Empty;
                Logs.Write("info", package.Manifest.Id, package.Manifest.Version, string.Empty, "install",
                    $"Installed bundled plugin '{package.Manifest.Name}'.");
                SaveStateLocked();
                changed = true;
            }
            catch (Exception ex)
            {
                _providerPluginStartupError =
                    $"Bundled plugin '{ProviderPluginId}' could not be installed from '{_providerPluginBundledDirectory}': {ex.Message}";
                Logs.Write("error", ProviderPluginId, string.Empty, string.Empty, "install", _providerPluginStartupError);
                changed = true;
            }
        }
        else if (exists)
        {
            try
            {
                var entry = FindLocked(ProviderPluginId)!;
                var package = ReadBundledProviderPackage();
                PluginVersion.TryParse(entry.Version, out var installedVersion);
                PluginVersion.TryParse(package.Manifest.Version, out var bundledVersion);
                if (bundledVersion.CompareTo(installedVersion) > 0)
                {
                    CommitInstallLocked(package, package.Manifest, entry, preserveEnabledState: true);
                    changed = true;
                }
                else if (bundledVersion.CompareTo(installedVersion) == 0)
                {
                    changed |= RefreshBundledDisplayMetadataLocked(entry, package);
                }
            }
            catch (Exception ex)
            {
                _providerPluginStartupError = $"The bundled Anthropic provider plugin update could not be applied: {ex.Message}";
                Logs.Write("error", ProviderPluginId, string.Empty, string.Empty, "update", _providerPluginStartupError);
                changed = true;
            }
        }

        return changed;
    }

    private bool RefreshBundledDisplayMetadataLocked(InstalledPlugin entry, PluginPackage bundledPackage)
    {
        // Same binary + same version: refresh manifest metadata (display names, descriptions,
        // setting definitions) so an app update can rename or describe a bundled plugin without
        // forcing a package update or a rollback entry. Installed user setting values are kept.
        if (!bundledPackage.ComponentSha256.Equals(entry.ComponentSha256, StringComparison.OrdinalIgnoreCase) ||
            !TryReadInstalledManifestLocked(entry, out var installedManifest, out _) ||
            installedManifest is null)
        {
            return false;
        }

        var bundled = bundledPackage.Manifest;
        var sameManifest =
            JsonSerializer.Serialize(installedManifest, JsonDefaults.Compact) ==
            JsonSerializer.Serialize(bundled, JsonDefaults.Compact);
        if (sameManifest)
        {
            return false;
        }

        var manifestPath = Path.Combine(InstalledDir(entry.Id, entry.Version), PluginContract.PackageManifestFile);
        RouterPaths.WriteAllTextAtomic(manifestPath, JsonSerializer.Serialize(bundled, JsonDefaults.Indented));

        Dictionary<string, string> mergedSettings;
        try
        {
            mergedSettings = PluginSettings.Merge(bundled, entry.Settings);
        }
        catch (PluginSettingsException)
        {
            mergedSettings = PluginSettings.Merge(bundled, null);
        }

        var settingsChanged = !SettingsEqual(entry.Settings, mergedSettings);
        entry.Settings = mergedSettings;
        if (settingsChanged)
        {
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStateLocked();
        }

        Logs.Write("info", entry.Id, entry.Version, string.Empty, "metadata",
            $"Refreshed bundled plugin metadata to '{bundled.Name}'.");
        return true;
    }

    private static bool SettingsEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void CommitInstallLocked(
        PluginPackage package,
        PluginManifest manifest,
        InstalledPlugin? existing,
        bool preserveEnabledState = true,
        IReadOnlyDictionary<string, string>? initialSettings = null)
    {
        var next = existing?.Clone() ?? new InstalledPlugin
        {
            Id = manifest.Id,
            Enabled = true,
            AllProviders = manifest.DefaultProviderIds is null,
            ProviderIds = manifest.DefaultProviderIds?.ToList() ?? new List<string>(),
            InstalledAtUtc = DateTimeOffset.UtcNow,
        };

        if (existing is not null && !preserveEnabledState)
        {
            next.Enabled = true;
        }

        ValidateRuntimeLocked(manifest, package);

        Dictionary<string, string> normalizedSettings;
        try
        {
            normalizedSettings = PluginSettings.Merge(
                manifest,
                existing?.Settings,
                existing is null ? initialSettings : null);
        }
        catch (PluginSettingsException ex)
        {
            throw new PluginInstallException($"Plugin '{manifest.Id}' settings are invalid: {ex.Message}", ex);
        }

        var previousVersion = existing?.Version ?? string.Empty;
        next.Id = manifest.Id;
        next.Version = manifest.Version;
        next.Settings = normalizedSettings;
        next.ApprovedPermissions = manifest.Permissions.ToList();
        next.SourceKind = package.SourceKind;
        next.SourceLocation = package.SourceLocation;
        next.ComponentSha256 = package.ComponentSha256;
        next.UpdatedAtUtc = DateTimeOffset.UtcNow;

        CommitInstallFilesLocked(package, next, existing);

        if (existing is null)
        {
            _state.Plugins.Add(next);
        }
        else
        {
            next.PreviousVersion = previousVersion;
            var index = _state.Plugins.IndexOf(existing);
            _state.Plugins[index] = next;
        }

        try
        {
            SaveStateLocked();
        }
        catch
        {
            if (existing is null)
            {
                _state.Plugins.Remove(next);
            }
            else
            {
                var index = _state.Plugins.IndexOf(next);
                if (index >= 0)
                {
                    _state.Plugins[index] = existing;
                }
            }

            throw;
        }

        RebuildRuntimesLocked();
        Logs.Write("info", manifest.Id, manifest.Version, string.Empty, "install",
            existing is null ? $"Installed '{manifest.Name}' {manifest.Version}." : $"Updated '{manifest.Name}' from {existing.Version} to {manifest.Version}.");
    }

    private void CommitInstallFilesLocked(PluginPackage package, InstalledPlugin entry, InstalledPlugin? existing)
    {
        var staging = Path.Combine(_installedRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        var newDir = InstalledDir(entry.Id, entry.Version);
        var oldDir = existing is null ? string.Empty : InstalledDir(existing.Id, existing.Version);
        var previousRoot = PreviousRootFor(entry.Id);
        var previousDir = existing is null ? string.Empty : PreviousDir(existing.Id, existing.Version);
        var movedOld = false;

        try
        {
            Directory.CreateDirectory(staging);
            File.WriteAllBytes(Path.Combine(staging, PluginContract.PackageManifestFile), PluginPackageReader.ReadManifestBytes(package.Manifest));
            File.WriteAllBytes(Path.Combine(staging, package.Manifest.Component), package.ComponentBytes);

            Directory.CreateDirectory(Path.GetDirectoryName(newDir)!);
            if (Directory.Exists(newDir))
            {
                Directory.Delete(newDir, recursive: true);
            }

            if (existing is not null && Directory.Exists(oldDir))
            {
                if (Directory.Exists(previousRoot))
                {
                    Directory.Delete(previousRoot, recursive: true);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(previousDir)!);
                Directory.Move(oldDir, previousDir);
                movedOld = true;
            }

            Directory.Move(staging, newDir);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(staging);
            if (movedOld)
            {
                TryDeleteDirectory(newDir);
                TryRestoreDirectory(previousDir, oldDir);
            }

            if (ex is PluginInstallException or PluginPackageException or IOException or UnauthorizedAccessException)
            {
                throw new PluginInstallException($"Could not store plugin '{entry.Id}' {entry.Version}: {ex.Message}", ex);
            }

            throw;
        }
    }

    private void ValidateRuntimeLocked(PluginManifest manifest, PluginPackage package)
    {
        try
        {
            using var test = new PluginRuntime(manifest.Id, manifest.Name, manifest.Version, manifest, package.ComponentBytes, _limits, Logs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new PluginInstallException($"Component validation failed: {ex.Message}", ex);
        }
    }

    private void RebuildRuntimesLocked()
    {
        var newRuntimes = new Dictionary<string, PluginRuntime>(StringComparer.OrdinalIgnoreCase);
        var newErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _state.Plugins)
        {
            if (!entry.Enabled)
            {
                continue;
            }

            try
            {
                if (!TryReadInstalledManifestLocked(entry, out var manifest, out var error) || manifest is null)
                {
                    throw new PluginPackageException(error ?? "Installed plugin files are missing.");
                }

                var package = PluginPackageReader.ReadFromDirectory(InstalledDir(entry.Id, entry.Version), "installed");
                if (!package.ComponentSha256.Equals(entry.ComponentSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PluginPackageException("The installed component hash does not match plugins.json.");
                }

                var runtime = new PluginRuntime(manifest.Id, manifest.Name, manifest.Version, manifest, package.ComponentBytes, _limits, Logs, entry.Settings);
                newRuntimes[entry.Id] = runtime;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                newErrors[entry.Id] = ex.Message;
                Logs.Write("error", entry.Id, entry.Version, string.Empty, "load", $"Plugin '{entry.Id}' {entry.Version} could not be loaded: {ex.Message}");
            }
        }

        var oldRuntimes = _runtimes;
        _runtimes = newRuntimes;
        _loadErrors = newErrors;

        foreach (var pair in oldRuntimes)
        {
            if (!newRuntimes.TryGetValue(pair.Key, out var replacement) || !ReferenceEquals(pair.Value, replacement))
            {
                try { pair.Value.Retire(); } catch { /* ignore */ }
            }
        }
    }

    private bool TryReadInstalledManifestLocked(InstalledPlugin entry, out PluginManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        try
        {
            var directory = InstalledDir(entry.Id, entry.Version);
            if (!Directory.Exists(directory))
            {
                error = $"Installed directory '{directory}' is missing.";
                return false;
            }

            manifest = PluginPackageReader.ReadManifest(File.ReadAllBytes(Path.Combine(directory, PluginContract.PackageManifestFile)));
            if (!manifest.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Installed manifest id '{manifest.Id}' does not match '{entry.Id}'.";
                manifest = null;
                return false;
            }

            if (!manifest.Version.Equals(entry.Version, StringComparison.Ordinal))
            {
                error = $"Installed manifest version '{manifest.Version}' does not match '{entry.Version}'.";
                manifest = null;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            manifest = null;
            return false;
        }
    }

    private PluginStateDocument LoadState()
    {
        if (!File.Exists(_statePath))
        {
            return new PluginStateDocument();
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<PluginStateDocument>(
                File.ReadAllText(_statePath),
                JsonDefaults.Indented);
            if (loaded is null)
            {
                return new PluginStateDocument();
            }

            loaded.Plugins ??= new List<InstalledPlugin>();
            loaded.SchemaVersion = PluginContract.StateSchemaVersion;
            foreach (var plugin in loaded.Plugins)
            {
                plugin.Id = (plugin.Id ?? string.Empty).Trim().ToLowerInvariant();
                plugin.Version = (plugin.Version ?? string.Empty).Trim();
                plugin.ProviderIds ??= new List<string>();
                plugin.ProviderIds = plugin.ProviderIds
                    .Select(id => (id ?? string.Empty).Trim().ToLowerInvariant())
                    .Where(id => id.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                plugin.ApprovedPermissions ??= new List<string>();
                plugin.ApprovedPermissions = plugin.ApprovedPermissions.Distinct(StringComparer.Ordinal).ToList();
                plugin.Settings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                plugin.Settings = plugin.Settings
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
                    .GroupBy(pair => pair.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Last().Value ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                plugin.PreviousVersion ??= string.Empty;
                plugin.ComponentSha256 ??= string.Empty;
            }

            return loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                var backup = _statePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
                File.Copy(_statePath, backup, overwrite: true);
            }
            catch
            {
                // best effort
            }

            Logs.Write("error", string.Empty, string.Empty, string.Empty, "state", $"plugins.json could not be read ({ex.Message}); installed plugins were reset.");
            return new PluginStateDocument();
        }
    }

    private void SaveStateLocked()
    {
        _state.SchemaVersion = PluginContract.StateSchemaVersion;
        RouterPaths.WriteAllTextAtomic(_statePath, JsonSerializer.Serialize(_state, JsonDefaults.Indented));
    }

    private InstalledPlugin? FindLocked(string id) =>
        _state.Plugins.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private string InstalledRootFor(string pluginId) =>
        Path.Combine(_installedRoot, pluginId.ToLowerInvariant());

    private string InstalledDir(string pluginId, string version) =>
        Path.Combine(InstalledRootFor(pluginId), version);

    private string PreviousRootFor(string pluginId) =>
        Path.Combine(_previousRoot, pluginId.ToLowerInvariant());

    private string PreviousDir(string pluginId, string version) =>
        Path.Combine(PreviousRootFor(pluginId), version);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static void TryRestoreDirectory(string from, string to)
    {
        try
        {
            if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to) && Directory.Exists(from) && !Directory.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Directory.Move(from, to);
            }
        }
        catch
        {
            // best effort
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PluginManager));
        }
    }
}
