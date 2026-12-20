using System.Text.Json;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Configuration;

namespace AiProviderRouter.Core.Plugins;

/// <summary>Persisted registry configuration document (`registries.json`).</summary>
public sealed class PluginRegistryStateDocument
{
    public int SchemaVersion { get; set; } = PluginRegistryContract.SchemaVersion;
    public List<PluginRegistry> Registries { get; set; } = new();

    public PluginRegistryStateDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Registries = Registries?.Select(registry => registry.Clone()).ToList() ?? new List<PluginRegistry>(),
    };
}

/// <summary>
/// Stores user-managed OCI registry definitions in `registries.json`. Registry credentials are
/// DPAPI-protected before they are written to disk.
/// </summary>
public sealed class PluginRegistryStore
{
    private static readonly Regex IdPattern = new(
        "^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly string _statePath;
    private readonly PluginLogStore? _logs;
    private PluginRegistryStateDocument _state;
    private bool _stateNeedsSave;

    public PluginRegistryStore(string dataDirectory, PluginLogStore? logs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _statePath = Path.Combine(dataDirectory, "registries.json");
        _logs = logs;
        _state = LoadState(out _stateNeedsSave);
        if (_stateNeedsSave)
        {
            _stateNeedsSave = false;
            try
            {
                SaveStateLocked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logs?.Write("error", string.Empty, string.Empty, string.Empty, "registry",
                    $"registries.json could not be rewritten: {ex.Message}");
            }
        }
    }

    public string FilePath => _statePath;
    public event EventHandler? Changed;

    public IReadOnlyList<PluginRegistry> GetRegistries()
    {
        lock (_gate)
        {
            return _state.Registries.Select(registry => registry.Clone()).ToList();
        }
    }

    public PluginRegistry? Find(string id)
    {
        lock (_gate)
        {
            return _state.Registries
                .FirstOrDefault(registry => registry.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?.Clone();
        }
    }

    public PluginRegistry Add(
        string name,
        string reference,
        string? username = null,
        string? token = null,
        string? catalogTag = null)
    {
        PluginRegistry registry;
        lock (_gate)
        {
            var backup = _state.Clone();
            try
            {
                registry = AddLocked(name, reference, username, token, catalogTag, preferredId: null);
                SaveStateLocked();
            }
            catch
            {
                _state = backup;
                throw;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return registry;
    }

    /// <summary>Opts in to the bundled project catalog if the same reference is not already configured.</summary>
    public PluginRegistry AddDefaultRegistry()
    {
        PluginRegistry registry;
        var changed = false;
        lock (_gate)
        {
            var backup = _state.Clone();
            try
            {
                var defaultReference = PluginRegistryReference.Normalize(PluginRegistryContract.DefaultReference);
                var existing = _state.Registries.FirstOrDefault(item =>
                    item.Reference.Equals(defaultReference, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    registry = existing.Clone();
                }
                else
                {
                    registry = AddLocked(
                        PluginRegistryContract.DefaultName,
                        PluginRegistryContract.DefaultReference,
                        username: null,
                        token: null,
                        catalogTag: PluginRegistryContract.DefaultCatalogTag,
                        preferredId: PluginRegistryContract.DefaultId);
                    SaveStateLocked();
                    changed = true;
                }
            }
            catch
            {
                _state = backup;
                throw;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return registry;
    }

    public void Remove(string id)
    {
        var removed = false;
        lock (_gate)
        {
            var normalized = (id ?? string.Empty).Trim();
            var existing = _state.Registries.FirstOrDefault(registry =>
                registry.Id.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                return;
            }

            var backup = _state.Clone();
            try
            {
                _state.Registries.Remove(existing);
                SaveStateLocked();
                removed = true;
            }
            catch
            {
                _state = backup;
                throw;
            }
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private PluginRegistry AddLocked(
        string name,
        string reference,
        string? username,
        string? token,
        string? catalogTag,
        string? preferredId)
    {
        if (_state.Registries.Count >= PluginRegistryContract.MaxRegistries)
        {
            throw new PluginRegistryException($"At most {PluginRegistryContract.MaxRegistries} plugin registries can be configured.");
        }

        var normalizedName = NormalizeSingleLine(name, 1, 100, "Registry name");
        var normalizedReference = PluginRegistryReference.Normalize(reference);
        var normalizedTag = NormalizeCatalogTag(catalogTag);
        var normalizedUsername = NormalizeUsername(username);
        var trimmedToken = (token ?? string.Empty).Trim();
        if (normalizedUsername.Length == 0 && trimmedToken.Length > 0 ||
            normalizedUsername.Length > 0 && trimmedToken.Length == 0)
        {
            throw new PluginRegistryException("Enter both a username and token/password, or leave both empty for anonymous access.");
        }

        if (trimmedToken.Length > 4096 || trimmedToken.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new PluginRegistryException("Registry token/password must be a single line of at most 4,096 characters.");
        }

        if (_state.Registries.Any(registry =>
                registry.Reference.Equals(normalizedReference, StringComparison.OrdinalIgnoreCase)))
        {
            throw new PluginRegistryException($"A registry with reference '{normalizedReference}' is already configured.");
        }

        string protectedToken;
        try
        {
            protectedToken = trimmedToken.Length == 0 ? string.Empty : ApiKeyProtector.Protect(trimmedToken);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            throw new PluginRegistryException("The registry token/password could not be protected with Windows DPAPI: " + ex.Message, ex);
        }

        var baseId = string.IsNullOrWhiteSpace(preferredId)
            ? Slugify(normalizedName)
            : preferredId.Trim().ToLowerInvariant();
        var id = UniqueIdLocked(baseId);
        var now = DateTimeOffset.UtcNow;
        var registry = new PluginRegistry
        {
            Id = id,
            Name = normalizedName,
            Reference = normalizedReference,
            CatalogTag = normalizedTag,
            Username = normalizedUsername,
            ProtectedToken = protectedToken,
            AddedAtUtc = now,
            UpdatedAtUtc = now,
        };
        _state.Registries.Add(registry);
        return registry.Clone();
    }

    private string UniqueIdLocked(string baseId)
    {
        var normalized = IdPattern.IsMatch(baseId) ? baseId : "registry";
        if (!_state.Registries.Any(registry => registry.Id.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return normalized;
        }

        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var suffixText = "-" + suffix;
            var prefix = normalized.Length + suffixText.Length > 64
                ? normalized[..(64 - suffixText.Length)].TrimEnd('-')
                : normalized;
            var candidate = prefix + suffixText;
            if (!_state.Registries.Any(registry => registry.Id.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }

        return "registry-" + Guid.NewGuid().ToString("N")[..8];
    }

    private static string Slugify(string name)
    {
        var builder = new System.Text.StringBuilder();
        var lastDash = false;
        foreach (var ch in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && builder.Length > 0)
            {
                builder.Append('-');
                lastDash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 48)
        {
            slug = slug[..48].Trim('-');
        }

        return slug.Length == 0 ? "registry" : slug;
    }

    private static string NormalizeSingleLine(string? value, int minLength, int maxLength, string label)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length < minLength || text.Length > maxLength || text.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new PluginRegistryException($"{label} must be a single line of {minLength}-{maxLength} characters.");
        }

        return text;
    }

    private static string NormalizeCatalogTag(string? tag)
    {
        var normalized = (tag ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return PluginRegistryContract.DefaultCatalogTag;
        }

        if (!PluginRegistryReference.IsValidCatalogTag(normalized))
        {
            throw new PluginRegistryException(
                "Catalog tag must start with a letter, digit or underscore and contain only letters, digits, '.', '_' or '-' (1-128 characters).");
        }

        return normalized;
    }

    private static string NormalizeUsername(string? username)
    {
        var normalized = (username ?? string.Empty).Trim();
        if (normalized.Length > 100 || normalized.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
        {
            throw new PluginRegistryException("Registry username must be a single line of at most 100 characters.");
        }

        return normalized;
    }

    private sealed class RegistryStateFile
    {
        public int SchemaVersion { get; set; } = 1;
        public bool DefaultRegistrySeeded { get; set; }
        public List<PluginRegistry>? Registries { get; set; }
    }

    private PluginRegistryStateDocument LoadState(out bool needsSave)
    {
        needsSave = false;
        if (!File.Exists(_statePath))
        {
            return new PluginRegistryStateDocument();
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<RegistryStateFile>(
                File.ReadAllText(_statePath),
                JsonDefaults.Indented);
            if (loaded is null)
            {
                needsSave = true;
                return new PluginRegistryStateDocument();
            }

            needsSave = loaded.SchemaVersion != PluginRegistryContract.SchemaVersion || loaded.DefaultRegistrySeeded;
            var source = loaded.Registries ?? new List<PluginRegistry>();
            var normalized = new List<PluginRegistry>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in source)
            {
                try
                {
                    if (raw is null)
                    {
                        throw new PluginRegistryException("Registry entry is null.");
                    }

                    var id = (raw.Id ?? string.Empty).Trim().ToLowerInvariant();
                    if (!IdPattern.IsMatch(id))
                    {
                        throw new PluginRegistryException($"Registry id '{raw.Id}' is invalid.");
                    }

                    var name = NormalizeSingleLine(raw.Name, 1, 100, "Registry name");
                    var reference = PluginRegistryReference.Normalize(raw.Reference);
                    var catalogTag = NormalizeCatalogTag(raw.CatalogTag);
                    var username = NormalizeUsername(raw.Username);
                    var protectedToken = (raw.ProtectedToken ?? string.Empty).Trim();
                    if ((username.Length == 0) != (protectedToken.Length == 0))
                    {
                        throw new PluginRegistryException("Registry credentials are incomplete.");
                    }

                    if (protectedToken.Length > 16384 || protectedToken.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                    {
                        throw new PluginRegistryException("Registry protected token is invalid.");
                    }

                    if (!ids.Add(id) || !references.Add(reference))
                    {
                        throw new PluginRegistryException($"Registry '{id}' or its reference is duplicated.");
                    }

                    normalized.Add(new PluginRegistry
                    {
                        Id = id,
                        Name = name,
                        Reference = reference,
                        CatalogTag = catalogTag,
                        Username = username,
                        ProtectedToken = protectedToken,
                        AddedAtUtc = raw.AddedAtUtc == default ? DateTimeOffset.UtcNow : raw.AddedAtUtc,
                        UpdatedAtUtc = raw.UpdatedAtUtc == default ? DateTimeOffset.UtcNow : raw.UpdatedAtUtc,
                    });
                }
                catch (Exception ex) when (ex is PluginRegistryException or FormatException)
                {
                    needsSave = true;
                    _logs?.Write("warn", string.Empty, string.Empty, string.Empty, "registry",
                        $"Ignored an invalid registry entry in registries.json: {ex.Message}");
                }
            }

            if (loaded.DefaultRegistrySeeded)
            {
                // Older versions automatically seeded the project catalog. It is now opt-in,
                // so remove that pristine auto-seeded entry once while keeping user-added registries.
                var defaultReference = PluginRegistryReference.Normalize(PluginRegistryContract.DefaultReference);
                var autoSeeded = normalized.FirstOrDefault(registry =>
                    registry.Id.Equals(PluginRegistryContract.DefaultId, StringComparison.OrdinalIgnoreCase) &&
                    registry.Name.Equals(PluginRegistryContract.DefaultName, StringComparison.Ordinal) &&
                    registry.Reference.Equals(defaultReference, StringComparison.OrdinalIgnoreCase) &&
                    registry.CatalogTag.Equals(PluginRegistryContract.DefaultCatalogTag, StringComparison.Ordinal) &&
                    !registry.HasCredentials);
                if (autoSeeded is not null)
                {
                    normalized.Remove(autoSeeded);
                    _logs?.Write("info", string.Empty, string.Empty, string.Empty, "registry",
                        "Removed the previously auto-seeded default plugin registry; the project catalog is now opt-in from the Plugins page.");
                }
            }

            return new PluginRegistryStateDocument
            {
                SchemaVersion = PluginRegistryContract.SchemaVersion,
                Registries = normalized,
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            needsSave = true;
            try
            {
                var backup = _statePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
                File.Copy(_statePath, backup, overwrite: true);
            }
            catch
            {
                // best effort
            }

            _logs?.Write("error", string.Empty, string.Empty, string.Empty, "registry",
                $"registries.json could not be read ({ex.Message}); configured registries were reset.");
            return new PluginRegistryStateDocument();
        }
    }

    private void SaveStateLocked()
    {
        _state.SchemaVersion = PluginRegistryContract.SchemaVersion;
        RouterPaths.WriteAllTextAtomic(_statePath, JsonSerializer.Serialize(_state, JsonDefaults.Indented));
    }
}
