using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

internal sealed class FakeOciRegistry : HttpMessageHandler
{
    public sealed record RecordedRequest(string Method, string Url, string Authorization);

    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _manifests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PluginCatalogEntry>> _catalogEntries = new(StringComparer.Ordinal);
    private readonly List<RecordedRequest> _requests = new();

    public string Host { get; set; } = "registry.test";
    public string Realm { get; set; } = "https://auth.test/token";
    public bool RequireBearer { get; set; }
    public bool RequireTokenBasic { get; set; }
    public string ExpectedBearer { get; set; } = "oci-test-token";
    public bool RequireBasic { get; set; }
    public string ExpectedUsername { get; set; } = "octocat";
    public string ExpectedPassword { get; set; } = "s3cret";
    public bool FailToken { get; set; }
    public int TokenCalls { get; private set; }
    public string? LastTokenAuthorization { get; private set; }
    public string? LastTokenQuery { get; private set; }

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToList();
            }
        }
    }

    public PluginRegistry Registry(string id = "test-registry", string? catalogTag = null, string? username = null, string? token = null)
    {
        var catalogRepository = "org/plugins";
        var registry = new PluginRegistry
        {
            Id = id,
            Name = "Test registry",
            Reference = $"https://{Host}/{catalogRepository}",
            CatalogTag = catalogTag ?? "catalog",
        };
        if (username is not null || token is not null)
        {
            // Uses the same DPAPI protection path as production configuration.
            registry.Username = username ?? string.Empty;
            registry.ProtectedToken = string.IsNullOrEmpty(token) ? string.Empty : ApiKeyProtector.Protect(token);
        }

        return registry;
    }

    public void PublishPlugin(string catalogRepository, PluginPackage package)
    {
        var manifestBytes = PluginPackageReader.ReadManifestBytes(package.Manifest);
        var wasmBytes = package.ComponentBytes;
        var repository = catalogRepository.TrimEnd('/') + "/" + package.Manifest.Id;
        var configDigest = "sha256:" + PluginPackageReader.Sha256Hex(manifestBytes);
        var componentDigest = "sha256:" + PluginPackageReader.Sha256Hex(wasmBytes);
        PutBlob(repository, configDigest, manifestBytes);
        PutBlob(repository, componentDigest, wasmBytes);
        var manifest = new
        {
            schemaVersion = 2,
            mediaType = "application/vnd.oci.image.manifest.v1+json",
            artifactType = PluginRegistryContract.PluginArtifactType,
            config = new
            {
                mediaType = PluginRegistryContract.PluginManifestMediaType,
                digest = configDigest,
                size = manifestBytes.Length,
            },
            layers = new[]
            {
                new
                {
                    mediaType = PluginRegistryContract.PluginComponentMediaType,
                    digest = componentDigest,
                    size = wasmBytes.Length,
                },
            },
        };
        var manifestBytesJson = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonDefaults.Compact);
        var manifestDigest = "sha256:" + PluginPackageReader.Sha256Hex(manifestBytesJson);
        PutManifest(repository, package.Manifest.Version, manifestBytesJson);
        PutManifest(repository, manifestDigest, manifestBytesJson);

        lock (_gate)
        {
            if (!_catalogEntries.TryGetValue(catalogRepository, out var entries))
            {
                entries = new List<PluginCatalogEntry>();
                _catalogEntries[catalogRepository] = entries;
            }

            entries.RemoveAll(entry =>
                entry.Id.Equals(package.Manifest.Id, StringComparison.OrdinalIgnoreCase) &&
                entry.Version.Equals(package.Manifest.Version, StringComparison.Ordinal));
            entries.Add(new PluginCatalogEntry
            {
                Id = package.Manifest.Id,
                Name = package.Manifest.Name,
                Version = package.Manifest.Version,
                Description = package.Manifest.Description,
                Publisher = package.Manifest.Publisher,
                Homepage = package.Manifest.Homepage,
                Kind = package.Manifest.Kind,
                Digest = manifestDigest,
            });
        }
    }

    public void PublishCatalog(string catalogRepository, string tag = "catalog", byte[]? catalogJson = null)
    {
        if (catalogJson is null)
        {
            lock (_gate)
            {
                var entries = _catalogEntries.TryGetValue(catalogRepository, out var listed)
                    ? listed.Select(entry => entry.Clone()).ToList()
                    : new List<PluginCatalogEntry>();
                catalogJson = JsonSerializer.SerializeToUtf8Bytes(
                    new PluginCatalogDocument { SchemaVersion = 1, Plugins = entries },
                    JsonDefaults.Compact);
            }
        }

        var blobDigest = "sha256:" + PluginPackageReader.Sha256Hex(catalogJson);
        PutBlob(catalogRepository, blobDigest, catalogJson);
        var manifest = new
        {
            schemaVersion = 2,
            mediaType = "application/vnd.oci.image.manifest.v1+json",
            artifactType = PluginRegistryContract.CatalogMediaType,
            config = new
            {
                mediaType = PluginRegistryContract.CatalogMediaType,
                digest = blobDigest,
                size = catalogJson.Length,
            },
            layers = Array.Empty<object>(),
        };
        PutManifest(catalogRepository, tag, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonDefaults.Compact));
    }

    public void PutBlob(string repository, string digest, byte[] bytes)
    {
        lock (_gate)
        {
            _blobs[Key(repository, digest)] = bytes;
        }
    }

    public void PutManifest(string repository, string reference, byte[] bytes)
    {
        lock (_gate)
        {
            _manifests[Key(repository, reference)] = bytes;
        }
    }

    public byte[]? GetManifest(string repository, string reference)
    {
        lock (_gate)
        {
            return _manifests.TryGetValue(Key(repository, reference), out var bytes) ? bytes.ToArray() : null;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var authorization = request.Headers.Authorization?.ToString() ?? string.Empty;
        lock (_gate)
        {
            _requests.Add(new RecordedRequest(request.Method.Method, uri.PathAndQuery, authorization));
        }

        if (uri.GetLeftPart(UriPartial.Path).Equals(Realm, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(HandleToken(request, uri));
        }

        if (!uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var path = uri.AbsolutePath;
        if (!path.StartsWith("/v2/", StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var rest = path[4..];
        var manifestMarker = rest.LastIndexOf("/manifests/", StringComparison.Ordinal);
        var blobMarker = rest.LastIndexOf("/blobs/", StringComparison.Ordinal);
        var isManifest = manifestMarker >= 0;
        var marker = isManifest ? manifestMarker : blobMarker;
        if (marker <= 0)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var repository = rest[..marker];
        var reference = Uri.UnescapeDataString(rest[(marker + (isManifest ? "/manifests/".Length : "/blobs/".Length))..]);
        if (RequireBasic && !HasBasicCredentials(authorization))
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", "Basic realm=\"fake-registry\"");
            return Task.FromResult(challenge);
        }

        if (RequireBearer && !authorization.Equals("Bearer " + ExpectedBearer, StringComparison.Ordinal))
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.TryAddWithoutValidation(
                "WWW-Authenticate",
                $"Bearer realm=\"{Realm}\",service=\"{Host}\",scope=\"repository:{repository}:pull\"");
            return Task.FromResult(challenge);
        }

        byte[]? bytes;
        string mediaType;
        lock (_gate)
        {
            if (isManifest)
            {
                _manifests.TryGetValue(Key(repository, reference), out bytes);
                mediaType = "application/vnd.oci.image.manifest.v1+json";
            }
            else
            {
                _blobs.TryGetValue(Key(repository, reference), out bytes);
                mediaType = "application/octet-stream";
            }
        }

        if (bytes is null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return Task.FromResult(response);
    }

    private HttpResponseMessage HandleToken(HttpRequestMessage request, Uri uri)
    {
        TokenCalls++;
        LastTokenQuery = uri.Query;
        LastTokenAuthorization = request.Headers.Authorization?.ToString();
        if (FailToken)
        {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }

        if (RequireTokenBasic)
        {
            if (!HasBasicCredentials(request.Headers.Authorization?.ToString() ?? string.Empty))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
        }

        var token = RequireBearer ? ExpectedBearer : "anonymous-token";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { token, expires_in = 3600 }),
                Encoding.UTF8,
                "application/json"),
        };
    }

    private bool HasBasicCredentials(string authorization)
    {
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ExpectedUsername}:{ExpectedPassword}"));
        return authorization.Equals(expected, StringComparison.Ordinal);
    }

    private static string Key(string repository, string reference) => repository + "\n" + reference;
}
