using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Configuration;

namespace AiProviderRouter.Core.Plugins;

/// <summary>
/// Minimal OCI Distribution v2 client for plugin catalog and plugin package artifacts.
/// Supports anonymous Bearer token challenges and optional Basic credentials at the token endpoint.
/// </summary>
public sealed class OciRegistryClient
{
    private const string ManifestAccept =
        "application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json;q=0.9";
    private const int MaxTokenResponseBytes = 256 * 1024;

    private static readonly Regex IdPattern = new(
        "^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VersionPattern = new(
        @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AuthParameterPattern = new(
        "([A-Za-z0-9_-]+)\\s*=\\s*(?:\"((?:\\\\.|[^\"])*)\"|([^\\s,]+))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAtUtc);

    private readonly HttpClient _http;
    private readonly Dictionary<string, CachedToken> _tokens = new(StringComparer.Ordinal);
    private readonly object _tokenGate = new();

    public OciRegistryClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task<PluginCatalogDocument> FetchCatalogAsync(PluginRegistry registry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        cancellationToken.ThrowIfCancellationRequested();
        var reference = PluginRegistryReference.Parse(registry.Reference);
        var tag = string.IsNullOrWhiteSpace(registry.CatalogTag)
            ? PluginRegistryContract.DefaultCatalogTag
            : registry.CatalogTag.Trim();
        if (!PluginRegistryReference.IsValidCatalogTag(tag))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' has an invalid catalog tag '{registry.CatalogTag}'.");
        }

        var manifest = await FetchManifestAsync(registry, reference, reference.Repository, tag, cancellationToken)
            .ConfigureAwait(false);
        if (manifest.Config is null)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' returned a catalog artifact without a config descriptor.");
        }

        if (manifest.Layers is { Count: > 0 })
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' returned a catalog artifact with unsupported layers.");
        }

        var configDigest = ValidateDescriptor(
            manifest.Config,
            PluginRegistryContract.CatalogMediaType,
            PluginRegistryContract.MaxCatalogBytes,
            $"registry '{registry.Name}' catalog config");
        var configBytes = await FetchBlobAsync(
            registry,
            reference,
            reference.Repository,
            manifest.Config,
            configDigest,
            PluginRegistryContract.MaxCatalogBytes,
            "catalog artifact",
            cancellationToken).ConfigureAwait(false);

        PluginCatalogDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<PluginCatalogDocument>(configBytes, JsonDefaults.Compact);
        }
        catch (JsonException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' catalog is not valid JSON: {ex.Message}", ex);
        }

        if (document is null)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' catalog is empty.");
        }

        return ValidateCatalog(document, registry);
    }

    public async Task<PluginPackage> FetchPluginPackageAsync(
        PluginRegistry registry,
        PluginCatalogEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        var reference = PluginRegistryReference.Parse(registry.Reference);
        if (!IdPattern.IsMatch(entry.Id))
        {
            throw new PluginRegistryException($"Catalog entry id '{entry.Id}' is invalid.");
        }

        if (!TryParseSha256Digest(entry.Digest, out _))
        {
            throw new PluginRegistryException($"Catalog entry '{entry.Id}' has an invalid manifest digest.");
        }

        var repository = reference.Repository + "/" + entry.Id;
        var entryDigest = entry.Digest.Trim().ToLowerInvariant();
        var manifest = await FetchManifestAsync(registry, reference, repository, entryDigest, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(manifest.ArtifactType) &&
            !manifest.ArtifactType!.Equals(PluginRegistryContract.PluginArtifactType, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' artifact for '{entry.Id}' has unsupported artifact type '{manifest.ArtifactType}'.");
        }

        if (manifest.Config is null)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' plugin artifact for '{entry.Id}' has no config descriptor.");
        }

        var manifestDigest = ValidateDescriptor(
            manifest.Config,
            PluginRegistryContract.PluginManifestMediaType,
            PluginPackageReader.MaxManifestBytes,
            $"plugin '{entry.Id}' manifest");
        var manifestBytes = await FetchBlobAsync(
            registry,
            reference,
            repository,
            manifest.Config,
            manifestDigest,
            PluginPackageReader.MaxManifestBytes,
            $"plugin '{entry.Id}' manifest",
            cancellationToken).ConfigureAwait(false);

        PluginManifest pluginManifest;
        try
        {
            pluginManifest = PluginPackageReader.ReadManifest(manifestBytes);
        }
        catch (PluginPackageException ex)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' plugin '{entry.Id}' has an invalid plugin.json: {ex.Message}", ex);
        }

        if (!pluginManifest.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) ||
            !pluginManifest.Version.Equals(entry.Version, StringComparison.Ordinal))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' entry '{entry.Id}' {entry.Version} does not match its artifact manifest '{pluginManifest.Id}' {pluginManifest.Version}.");
        }

        var expectedKind = string.IsNullOrWhiteSpace(entry.Kind) ? PluginKinds.Transform : entry.Kind.Trim().ToLowerInvariant();
        if (!pluginManifest.Kind.Equals(expectedKind, StringComparison.Ordinal))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' entry '{entry.Id}' says kind '{expectedKind}', but its artifact manifest is '{pluginManifest.Kind}'.");
        }

        if (manifest.Layers is null || manifest.Layers.Count != 1)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' plugin artifact for '{entry.Id}' must contain exactly one component layer.");
        }

        var componentDescriptor = manifest.Layers[0];
        var componentDigest = ValidateDescriptor(
            componentDescriptor,
            PluginRegistryContract.PluginComponentMediaType,
            PluginPackageReader.MaxComponentBytes,
            $"plugin '{entry.Id}' component");
        var componentBytes = await FetchBlobAsync(
            registry,
            reference,
            repository,
            componentDescriptor,
            componentDigest,
            PluginPackageReader.MaxComponentBytes,
            $"plugin '{entry.Id}' component",
            cancellationToken).ConfigureAwait(false);
        try
        {
            PluginPackageReader.ValidateComponentHeader(componentBytes);
        }
        catch (PluginPackageException ex)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' plugin '{entry.Id}' component is invalid: {ex.Message}", ex);
        }

        var componentSha256 = PluginPackageReader.Sha256Hex(componentBytes);
        if (!componentDigest.Equals("sha256:" + componentSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' plugin '{entry.Id}' component digest does not match {componentDigest}.");
        }

        return new PluginPackage
        {
            Manifest = pluginManifest,
            ComponentBytes = componentBytes,
            ComponentSha256 = componentSha256,
            SourceKind = "oci",
            SourceLocation = $"{reference.Normalized}/{entry.Id}@{entryDigest}",
        };
    }

    private async Task<OciManifest> FetchManifestAsync(
        PluginRegistry registry,
        PluginRegistryReference reference,
        string repository,
        string manifestReference,
        CancellationToken cancellationToken)
    {
        var url = $"{reference.BaseUrl}/v2/{repository}/manifests/{manifestReference}";
        var bytes = await GetBytesWithAuthAsync(
            registry,
            reference,
            repository,
            url,
            ManifestAccept,
            PluginRegistryContract.MaxManifestBytes,
            "OCI manifest",
            cancellationToken).ConfigureAwait(false);

        var computed = "sha256:" + PluginPackageReader.Sha256Hex(bytes);
        if (TryParseSha256Digest(manifestReference, out var expectedHex) &&
            !computed.Equals("sha256:" + expectedHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' returned a manifest whose SHA-256 digest does not match {manifestReference}.");
        }

        OciManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<OciManifest>(bytes, JsonDefaults.Compact);
        }
        catch (JsonException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' returned an invalid OCI manifest: {ex.Message}", ex);
        }

        if (manifest is null || manifest.SchemaVersion != 2)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' returned an OCI manifest with an unsupported schema version.");
        }

        if (manifest.Config is null)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' returned an OCI image index or malformed manifest; publish an OCI image manifest.");
        }

        return manifest;
    }

    private async Task<byte[]> FetchBlobAsync(
        PluginRegistry registry,
        PluginRegistryReference reference,
        string repository,
        OciDescriptor descriptor,
        string digest,
        int maxBytes,
        string description,
        CancellationToken cancellationToken)
    {
        var url = $"{reference.BaseUrl}/v2/{repository}/blobs/{digest}";
        var bytes = await GetBytesWithAuthAsync(
            registry,
            reference,
            repository,
            url,
            "*/*",
            maxBytes,
            description,
            cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength != descriptor.Size)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' returned {bytes.Length} bytes for {description}; expected {descriptor.Size}.");
        }

        var actual = "sha256:" + PluginPackageReader.Sha256Hex(bytes);
        if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' returned content whose SHA-256 digest does not match {digest} for {description}.");
        }

        return bytes;
    }

    private static string ValidateDescriptor(
        OciDescriptor descriptor,
        string expectedMediaType,
        int maxBytes,
        string description)
    {
        if (!descriptor.MediaType.Equals(expectedMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginRegistryException(
                $"{description} has media type '{descriptor.MediaType}'; expected '{expectedMediaType}'.");
        }

        if (!TryParseSha256Digest(descriptor.Digest, out var hex))
        {
            throw new PluginRegistryException($"{description} has an invalid digest '{descriptor.Digest}'.");
        }

        if (descriptor.Size <= 0 || descriptor.Size > maxBytes)
        {
            throw new PluginRegistryException(
                $"{description} declares an invalid size {descriptor.Size}; expected 1-{maxBytes} bytes.");
        }

        return "sha256:" + hex;
    }

    private async Task<byte[]> GetBytesWithAuthAsync(
        PluginRegistry registry,
        PluginRegistryReference reference,
        string repository,
        string url,
        string accept,
        int maxBytes,
        string description,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetBytesWithAuthCoreAsync(
                registry,
                reference,
                repository,
                url,
                accept,
                maxBytes,
                description,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' timed out while reading {description}.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' could not be reached: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' response for {description} could not be read: {ex.Message}", ex);
        }
    }

    private async Task<byte[]> GetBytesWithAuthCoreAsync(
        PluginRegistry registry,
        PluginRegistryReference reference,
        string repository,
        string url,
        string accept,
        int maxBytes,
        string description,
        CancellationToken cancellationToken)
    {
        var attempts = 0;
        var basicTried = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(accept))
            {
                request.Headers.TryAddWithoutValidation("Accept", accept);
            }

            if (TryGetCachedToken(registry, repository, out var cachedToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cachedToken);
            }
            else if (basicTried && TryCreateBasicHeader(registry, out var basicHeader))
            {
                request.Headers.Authorization = basicHeader;
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempts < 3)
            {
                attempts++;
                var bearerChallenge = FindBearerChallenge(response);
                if (bearerChallenge is not null)
                {
                    await RequestBearerTokenAsync(registry, reference, repository, bearerChallenge, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (HasBasicChallenge(response))
                {
                    if (!basicTried && registry.HasCredentials)
                    {
                        basicTried = true;
                        continue;
                    }

                    throw new PluginRegistryException(
                        registry.HasCredentials
                            ? $"Registry '{registry.Name}' rejected the configured credentials (HTTP 401)."
                            : $"Registry '{registry.Name}' requires authentication. Add a username and token for it.");
                }

                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' requires authentication (HTTP 401) without a supported WWW-Authenticate challenge.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' denied access to {description} (HTTP {(int)response.StatusCode}). Check the registry credentials.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new PluginRegistryException($"{description} was not found in registry '{registry.Name}'.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' returned HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {description}.");
            }

            return await ReadLimitedAsync(response, maxBytes, registry.Name, description, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RequestBearerTokenAsync(
        PluginRegistry registry,
        PluginRegistryReference reference,
        string repository,
        string challengeParameters,
        CancellationToken cancellationToken)
    {
        var parameters = ParseAuthParameters(challengeParameters);
        if (!parameters.TryGetValue("realm", out var realmText) ||
            string.IsNullOrWhiteSpace(realmText) ||
            !Uri.TryCreate(realmText, UriKind.Absolute, out var realmUri) ||
            realmUri.Scheme is not ("http" or "https"))
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' sent an invalid Bearer token challenge.");
        }

        var builder = new UriBuilder(realmUri);
        var queryParts = new List<string>();
        if (builder.Query.Length > 1)
        {
            queryParts.Add(builder.Query[1..]);
        }

        if (parameters.TryGetValue("service", out var service) && !string.IsNullOrWhiteSpace(service))
        {
            queryParts.Add("service=" + Uri.EscapeDataString(service));
        }

        if (!parameters.TryGetValue("scope", out var scope) || string.IsNullOrWhiteSpace(scope))
        {
            scope = $"repository:{repository}:pull";
        }

        queryParts.Add("scope=" + Uri.EscapeDataString(scope));
        if (!string.IsNullOrWhiteSpace(registry.Username))
        {
            queryParts.Add("account=" + Uri.EscapeDataString(registry.Username));
        }

        builder.Query = string.Join("&", queryParts);
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (registry.HasCredentials && TryCreateBasicHeader(registry, out var basicHeader))
        {
            request.Headers.Authorization = basicHeader;
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' authentication failed (token endpoint returned HTTP {(int)response.StatusCode}). Check the username and token.");
            }

            throw new PluginRegistryException(
                $"Registry '{registry.Name}' token endpoint returned HTTP {(int)response.StatusCode}.");
        }

        var bytes = await ReadLimitedAsync(response, MaxTokenResponseBytes, registry.Name, "authentication token", cancellationToken)
            .ConfigureAwait(false);
        string token;
        int expiresIn;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            token = TryGetString(root, "token") ?? TryGetString(root, "access_token") ?? string.Empty;
            expiresIn = root.TryGetProperty("expires_in", out var expiresElement) &&
                        expiresElement.ValueKind == JsonValueKind.Number &&
                        expiresElement.TryGetInt32(out var parsed)
                ? parsed
                : 60;
        }
        catch (JsonException ex)
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' token endpoint returned invalid JSON: {ex.Message}", ex);
        }

        token = token.Trim();
        if (token.Length is < 1 or > 16384 || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            throw new PluginRegistryException($"Registry '{registry.Name}' token endpoint returned an invalid token.");
        }

        var lifetime = Math.Max(5, expiresIn - 30);
        lock (_tokenGate)
        {
            _tokens[TokenCacheKey(registry, reference, repository)] = new CachedToken(
                token,
                DateTimeOffset.UtcNow.AddSeconds(lifetime));
        }
    }

    private static string? TryGetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static string? FindBearerChallenge(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("WWW-Authenticate", out var values))
        {
            return null;
        }

        // A 401 can carry multiple challenges (for example "Basic ..., Bearer ...").
        foreach (var raw in values)
        {
            var text = raw.Trim();
            var index = text.IndexOf("Bearer", StringComparison.OrdinalIgnoreCase);
            while (index >= 0)
            {
                var beforeOk = index == 0 || text[index - 1] is ' ' or ',' or '\t';
                var end = index + "Bearer".Length;
                var after = end >= text.Length ? '\0' : text[end];
                var afterOk = after is '\0' or ' ' or '\t';
                if (beforeOk && afterOk)
                {
                    return after == '\0' ? string.Empty : text[end..].Trim();
                }

                index = text.IndexOf("Bearer", index + 6, StringComparison.OrdinalIgnoreCase);
            }
        }

        return null;
    }

    private static bool HasBasicChallenge(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("WWW-Authenticate", out var values))
        {
            return false;
        }

        foreach (var raw in values)
        {
            var text = raw.Trim();
            var index = text.IndexOf("Basic", StringComparison.OrdinalIgnoreCase);
            while (index >= 0)
            {
                var beforeOk = index == 0 || text[index - 1] is ' ' or ',' or '\t';
                var end = index + "Basic".Length;
                var after = end >= text.Length ? '\0' : text[end];
                var afterOk = after is '\0' or ' ' or '\t';
                if (beforeOk && afterOk)
                {
                    return true;
                }

                index = text.IndexOf("Basic", index + 5, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static Dictionary<string, string> ParseAuthParameters(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AuthParameterPattern.Matches(text ?? string.Empty))
        {
            var key = match.Groups[1].Value.ToLowerInvariant();
            var value = match.Groups[2].Success
                ? match.Groups[2].Value.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
                : match.Groups[3].Value;
            result[key] = value;
        }

        return result;
    }

    private bool TryGetCachedToken(PluginRegistry registry, string repository, out string token)
    {
        var key = TokenCacheKey(registry, PluginRegistryReference.Parse(registry.Reference), repository);
        lock (_tokenGate)
        {
            if (_tokens.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                token = cached.Value;
                return true;
            }

            _tokens.Remove(key);
            token = string.Empty;
            return false;
        }
    }

    private static string TokenCacheKey(PluginRegistry registry, PluginRegistryReference reference, string repository) =>
        string.Join('\n', registry.Id, reference.Normalized, registry.Username, registry.ProtectedToken, repository);

    private static bool TryCreateBasicHeader(PluginRegistry registry, out AuthenticationHeaderValue header)
    {
        header = null!;
        if (!registry.HasCredentials)
        {
            return false;
        }

        var secret = UnprotectToken(registry);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{registry.Username}:{secret}"));
        header = new AuthenticationHeaderValue("Basic", encoded);
        return true;
    }

    private static string UnprotectToken(PluginRegistry registry)
    {
        try
        {
            var value = ApiKeyProtector.Unprotect(registry.ProtectedToken);
            if (string.IsNullOrEmpty(value))
            {
                throw new PluginRegistryException(
                    $"The stored token for registry '{registry.Name}' is empty or could not be decrypted.");
            }

            return value;
        }
        catch (PluginRegistryException)
        {
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or FormatException)
        {
            throw new PluginRegistryException(
                $"The stored token for registry '{registry.Name}' could not be decrypted for this Windows user: {ex.Message}", ex);
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(
        HttpResponseMessage response,
        int maxBytes,
        string registryName,
        string description,
        CancellationToken cancellationToken)
    {
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > maxBytes)
        {
            throw new PluginRegistryException(
                $"Registry '{registryName}' returned {description} larger than {FormatLimit(maxBytes)}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes)
            {
                throw new PluginRegistryException(
                    $"Registry '{registryName}' returned {description} larger than {FormatLimit(maxBytes)}.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private static string FormatLimit(int bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / 1024} KB";

    private static PluginCatalogDocument ValidateCatalog(PluginCatalogDocument document, PluginRegistry registry)
    {
        if (document.SchemaVersion != PluginRegistryContract.CatalogSchemaVersion)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' catalog schemaVersion {document.SchemaVersion} is unsupported; expected {PluginRegistryContract.CatalogSchemaVersion}.");
        }

        var source = document.Plugins ?? new List<PluginCatalogEntry>();
        if (source.Count > PluginRegistryContract.MaxCatalogEntries)
        {
            throw new PluginRegistryException(
                $"Registry '{registry.Name}' catalog lists {source.Count} plugins; the limit is {PluginRegistryContract.MaxCatalogEntries}.");
        }

        var plugins = new List<PluginCatalogEntry>(source.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source)
        {
            if (raw is null)
            {
                throw new PluginRegistryException($"Registry '{registry.Name}' catalog contains a null plugin entry.");
            }

            var id = (raw.Id ?? string.Empty).Trim().ToLowerInvariant();
            if (!IdPattern.IsMatch(id))
            {
                throw new PluginRegistryException($"Registry '{registry.Name}' catalog has invalid plugin id '{raw.Id}'.");
            }

            var version = (raw.Version ?? string.Empty).Trim();
            if (version.Length > 64 || !VersionPattern.IsMatch(version))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' has invalid version '{raw.Version}'.");
            }

            var name = (raw.Name ?? string.Empty).Trim();
            if (name.Length is < 1 or > 100 || name.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' needs a single-line name of 1-100 characters.");
            }

            var description = (raw.Description ?? string.Empty).Trim();
            if (description.Length > 1000 || description.Any(char.IsControl))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' has an invalid description.");
            }

            var publisher = (raw.Publisher ?? string.Empty).Trim();
            if (publisher.Length > 100 || publisher.Any(char.IsControl))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' has an invalid publisher.");
            }

            var homepage = (raw.Homepage ?? string.Empty).Trim();
            if (homepage.Length > 0 &&
                (homepage.Length > 500 ||
                 !Uri.TryCreate(homepage, UriKind.Absolute, out var homepageUri) ||
                 homepageUri.Scheme is not ("http" or "https")))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' has an invalid homepage URL.");
            }

            var kind = string.IsNullOrWhiteSpace(raw.Kind) ? PluginKinds.Transform : raw.Kind.Trim().ToLowerInvariant();
            if (kind is not (PluginKinds.Transform or PluginKinds.Provider))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' has unsupported kind '{raw.Kind}'.");
            }

            if (!TryParseSha256Digest(raw.Digest, out _))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog entry '{id}' {version} has an invalid manifest digest.");
            }

            if (!seen.Add(id + "\n" + version))
            {
                throw new PluginRegistryException(
                    $"Registry '{registry.Name}' catalog contains duplicate entry '{id}' {version}.");
            }

            plugins.Add(new PluginCatalogEntry
            {
                Id = id,
                Name = name,
                Version = version,
                Description = description,
                Publisher = publisher,
                Homepage = homepage,
                Kind = kind,
                Digest = raw.Digest.Trim().ToLowerInvariant(),
            });
        }

        return new PluginCatalogDocument
        {
            SchemaVersion = document.SchemaVersion,
            Plugins = plugins,
        };
    }

    private static bool TryParseSha256Digest(string? digest, out string hex)
    {
        hex = string.Empty;
        var text = (digest ?? string.Empty).Trim();
        if (text.Length != 71 || !text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidate = text[7..];
        if (candidate.Any(c => !Uri.IsHexDigit(c)))
        {
            return false;
        }

        hex = candidate.ToLowerInvariant();
        return true;
    }

    private sealed class OciManifest
    {
        public int SchemaVersion { get; set; }
        public string? MediaType { get; set; }
        public string? ArtifactType { get; set; }
        public OciDescriptor? Config { get; set; }
        public List<OciDescriptor>? Layers { get; set; }
    }

    private sealed class OciDescriptor
    {
        public string MediaType { get; set; } = string.Empty;
        public string Digest { get; set; } = string.Empty;
        public long Size { get; set; }
    }
}
