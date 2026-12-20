using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AiProviderRouter.Core.Plugins;

/// <summary>Constants for OCI-backed plugin distribution and catalog artifacts.</summary>
public static class PluginRegistryContract
{
    public const int SchemaVersion = 2;
    public const int CatalogSchemaVersion = 1;

    // Well-known opt-in project catalog. It is never configured automatically.
    public const string DefaultId = "aiproviderrouter";
    public const string DefaultName = "AiProvider Router plugins";
    public const string DefaultReference = "ghcr.io/gitdonohue/aiproviderrouter/plugins";
    public const string DefaultCatalogTag = "catalog";

    public const string CatalogMediaType = "application/vnd.aiproviderrouter.catalog.v1+json";
    public const string PluginArtifactType = "application/vnd.aiproviderrouter.plugin.v1";
    public const string PluginManifestMediaType = "application/vnd.aiproviderrouter.plugin.manifest.v1+json";
    public const string PluginComponentMediaType = "application/vnd.aiproviderrouter.plugin.wasm.v1";

    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxCatalogBytes = 1024 * 1024;
    public const int MaxCatalogEntries = 500;
    public const int MaxRegistries = 32;
}

/// <summary>Failures caused by a plugin registry or one of its artifacts.</summary>
public sealed class PluginRegistryException : Exception
{
    public PluginRegistryException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>One user-configured OCI registry repository that hosts a plugin catalog artifact.</summary>
public sealed class PluginRegistry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Normalized catalog repository reference, for example https://ghcr.io/owner/repo/plugins.</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>Tag of the catalog artifact inside <see cref="Reference"/>.</summary>
    public string CatalogTag { get; set; } = PluginRegistryContract.DefaultCatalogTag;

    public string Username { get; set; } = string.Empty;

    /// <summary>DPAPI-protected password or token. Never stored in plaintext.</summary>
    public string ProtectedToken { get; set; } = string.Empty;

    public DateTimeOffset AddedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(ProtectedToken);

    public PluginRegistry Clone() => new()
    {
        Id = Id,
        Name = Name,
        Reference = Reference,
        CatalogTag = CatalogTag,
        Username = Username,
        ProtectedToken = ProtectedToken,
        AddedAtUtc = AddedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
    };
}

/// <summary>Parsed OCI repository reference used by the distribution client.</summary>
public sealed record PluginRegistryReference(string Scheme, string Authority, string Repository)
{
    private static readonly Regex SegmentPattern = new(
        "^[a-z0-9]+(?:[._-][a-z0-9]+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CatalogTagPattern = new(
        "^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string BaseUrl => $"{Scheme}://{Authority}";
    public string Normalized => $"{BaseUrl}/{Repository}";

    public static string Normalize(string? raw) => Parse(raw).Normalized;

    public static PluginRegistryReference Parse(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new PluginRegistryException(
                "Enter a registry repository reference such as ghcr.io/gitdonohue/aiproviderrouter/plugins.");
        }

        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
        {
            throw new PluginRegistryException("Registry reference must not contain spaces, backslashes or control characters.");
        }

        if (text.Length > 512)
        {
            throw new PluginRegistryException("Registry reference is too long.");
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        var authorityStart = text.IndexOf("://", StringComparison.Ordinal) + 3;
        var firstSlash = text.IndexOf('/', authorityStart);
        if (firstSlash >= 0)
        {
            var rawPath = text[firstSlash..];
            if (rawPath.Contains("//", StringComparison.Ordinal) ||
                rawPath.Contains("/./", StringComparison.Ordinal) ||
                rawPath.Contains("/../", StringComparison.Ordinal) ||
                rawPath.EndsWith("/.", StringComparison.Ordinal) ||
                rawPath.EndsWith("/..", StringComparison.Ordinal))
            {
                throw new PluginRegistryException("Registry repository path must not contain empty or relative path segments.");
            }
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            throw new PluginRegistryException("Registry reference is not a valid URL.");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            throw new PluginRegistryException("Registry reference must use http:// or https://.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new PluginRegistryException(
                "Registry reference must not contain credentials. Use the username and token fields instead.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new PluginRegistryException("Registry reference must not contain a query string or fragment.");
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            throw new PluginRegistryException("Registry reference needs a host name.");
        }

        var authority = uri.Authority.ToLowerInvariant();
        var path = uri.AbsolutePath;
        if (path.Contains('%'))
        {
            throw new PluginRegistryException("Registry repository path must use plain lowercase characters.");
        }

        path = path.Trim('/');
        if (path.Length == 0)
        {
            throw new PluginRegistryException(
                "Registry reference must include a repository path, such as ghcr.io/owner/repo/plugins.");
        }

        if (path.Length > 200)
        {
            throw new PluginRegistryException("Registry repository path is too long.");
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length is < 1 or > 128 || !SegmentPattern.IsMatch(segment))
            {
                throw new PluginRegistryException(
                    "Registry repository path segments must be lowercase letters, digits and single '.', '_' or '-' separators.");
            }
        }

        return new PluginRegistryReference(scheme, authority, path);
    }

    public static bool IsValidCatalogTag(string? tag) =>
        !string.IsNullOrEmpty(tag) && CatalogTagPattern.IsMatch(tag);
}

/// <summary>One plugin release advertised by an OCI catalog artifact.</summary>
public sealed class PluginCatalogEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string Homepage { get; set; } = string.Empty;
    public string Kind { get; set; } = PluginKinds.Transform;

    /// <summary>SHA-256 digest of the OCI image manifest for this plugin release.</summary>
    public string Digest { get; set; } = string.Empty;

    public PluginCatalogEntry Clone() => new()
    {
        Id = Id,
        Name = Name,
        Version = Version,
        Description = Description,
        Publisher = Publisher,
        Homepage = Homepage,
        Kind = Kind,
        Digest = Digest,
    };
}

public sealed class PluginCatalogDocument
{
    public int SchemaVersion { get; set; } = PluginRegistryContract.CatalogSchemaVersion;
    public List<PluginCatalogEntry> Plugins { get; set; } = new();
}

/// <summary>Result of checking one configured registry catalog.</summary>
public sealed class PluginRegistryCheckResult
{
    public required PluginRegistry Registry { get; init; }
    public IReadOnlyList<PluginCatalogEntry> Plugins { get; init; } = Array.Empty<PluginCatalogEntry>();
    public string? Error { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>A discovered plugin release and the registry that offered it.</summary>
public sealed class PluginDiscoveredEntry
{
    public required PluginRegistry Registry { get; init; }
    public required PluginCatalogEntry Entry { get; init; }
}

/// <summary>Snapshot of all configured registries and the latest release of each plugin they advertise.</summary>
public sealed class PluginDiscoverySnapshot
{
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<PluginRegistryCheckResult> Registries { get; init; } = Array.Empty<PluginRegistryCheckResult>();

    /// <summary>
    /// Returns one entry per plugin id with the highest semantic version across all reachable registries.
    /// Registry order from registries.json breaks ties at the same version.
    /// </summary>
    public IReadOnlyList<PluginDiscoveredEntry> LatestPlugins()
    {
        var selected = new List<(PluginDiscoveredEntry Discovered, PluginVersion Version)>();
        foreach (var check in Registries)
        {
            if (check.Error is not null)
            {
                continue;
            }

            foreach (var entry in check.Plugins)
            {
                if (!PluginVersion.TryParse(entry.Version, out var version))
                {
                    continue;
                }

                var existingIndex = selected.FindIndex(item =>
                    item.Discovered.Entry.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
                if (existingIndex < 0)
                {
                    selected.Add((new PluginDiscoveredEntry { Registry = check.Registry, Entry = entry }, version));
                }
                else if (version.CompareTo(selected[existingIndex].Version) > 0)
                {
                    selected[existingIndex] = (new PluginDiscoveredEntry { Registry = check.Registry, Entry = entry }, version);
                }
            }
        }

        return selected
            .Select(item => item.Discovered)
            .OrderBy(item => item.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class PluginUpdateRecord
{
    public string PluginId { get; set; } = string.Empty;
    public string FromVersion { get; set; } = string.Empty;
    public string ToVersion { get; set; } = string.Empty;
    public string RegistryName { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

public sealed class PluginAutoUpdateResult
{
    public List<PluginUpdateRecord> Updated { get; } = new();
    public List<PluginUpdateRecord> Skipped { get; } = new();
    public List<PluginUpdateRecord> Failed { get; } = new();
}
