using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Integration;

public sealed class VsUrlReplacement
{
    public int EntryIndex { get; set; }
    /// <summary>-1 means the entry-level CustomURL; otherwise the index of the model in Models.</summary>
    public int ModelIndex { get; set; } = -1;
    public string OriginalUrl { get; set; } = string.Empty;
    public string LocalUrl { get; set; } = string.Empty;
}

public sealed class VsIntegrationManifest
{
    public string ConfigPath { get; set; } = string.Empty;
    public string LocalBaseUrl { get; set; } = string.Empty;
    public DateTimeOffset AppliedAtUtc { get; set; }
    public string BackupPath { get; set; } = string.Empty;
    public List<VsUrlReplacement> Replacements { get; set; } = new();
}

public sealed class VsEntryInfo
{
    public string Label { get; init; } = string.Empty;
    public string UserConfigurationId { get; init; } = string.Empty;
    public int ModelCount { get; init; }
    public int RoutedModelCount { get; init; }
    public int RoutedToRouterPortModelCount { get; init; }
    public string EntryCustomUrl { get; init; } = string.Empty;
    public bool EntryUrlRoutedToRouterPort { get; init; }
    public bool IsFullyRoutedToRouterPort { get; init; }
    public int? LocalPort { get; init; }
}

public sealed class VsIntegrationStatus
{
    public string ConfigPath { get; init; } = string.Empty;
    public bool ConfigExists { get; init; }
    public string? ParseError { get; init; }
    public IReadOnlyList<VsEntryInfo> Entries { get; init; } = Array.Empty<VsEntryInfo>();
    public int ModelCount { get; init; }
    public int RoutedModelCount { get; init; }
    public int RoutedToRouterPortModelCount { get; init; }
    public bool IsFullyRouted { get; init; }
    public bool IsPartiallyRouted { get; init; }
    public IReadOnlyList<int> LocalPorts { get; init; } = Array.Empty<int>();
    public bool HasBackup { get; init; }
    public string? BackupPath { get; init; }
    public DateTimeOffset? AppliedAtUtc { get; init; }
    public string? ManifestLocalBaseUrl { get; init; }

    public bool HasOpenCodeGoEntries => Entries.Count > 0;
}

public sealed class VsApplyResult
{
    public bool Success { get; init; }
    public bool AlreadyPointing { get; init; }
    public int UrlsUpdated { get; init; }
    public string Message { get; init; } = string.Empty;
    public string LocalBaseUrl { get; init; } = string.Empty;
    public string? BackupPath { get; init; }
}

/// <summary>
/// Optional Visual Studio 2026 helper. Reads %LOCALAPPDATA%\Microsoft\VisualStudio\Copilot\BringYourOwnModel\
/// ConfiguredBringYourOwnModel_v2.json, backs it up, and repoints CustomURL values that target OpenCode Go
/// at the local router. Restore puts the original URLs back without touching unrelated providers.
/// </summary>
public sealed class VsConfigIntegrationService
{
    public const string VsConfigEnvVar = "AIPROVIDERROUTER_VS_CONFIG";
    private const string ManifestFileName = "vs-integration.json";

    private readonly string _manifestPath;
    private readonly string _backupDirectory;

    public VsConfigIntegrationService(string dataDirectory, string? configPath = null)
    {
        DataDirectory = dataDirectory;
        RouterPaths.EnsureDirectory(dataDirectory);
        _manifestPath = Path.Combine(dataDirectory, ManifestFileName);
        _backupDirectory = Path.Combine(dataDirectory, "backups");

        var envOverride = Environment.GetEnvironmentVariable(VsConfigEnvVar);
        ConfigPath = !string.IsNullOrWhiteSpace(configPath)
            ? Path.GetFullPath(configPath)
            : !string.IsNullOrWhiteSpace(envOverride)
                ? Path.GetFullPath(envOverride)
                : GetDefaultConfigPath();
    }

    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string ManifestPath => _manifestPath;
    public string BackupDirectory => _backupDirectory;

    public static string GetDefaultConfigPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "VisualStudio",
            "Copilot",
            "BringYourOwnModel",
            "ConfiguredBringYourOwnModel_v2.json");
    }

    public static string LocalBaseUrl(int port) => $"http://127.0.0.1:{port}/v1";

    public VsIntegrationStatus Inspect(int routerPort)
    {
        var manifest = LoadManifest();

        if (!File.Exists(ConfigPath))
        {
            return new VsIntegrationStatus
            {
                ConfigPath = ConfigPath,
                ConfigExists = false,
                HasBackup = manifest is not null && File.Exists(manifest.BackupPath),
                BackupPath = manifest?.BackupPath,
                AppliedAtUtc = manifest?.AppliedAtUtc,
                ManifestLocalBaseUrl = manifest?.LocalBaseUrl,
            };
        }

        JsonArray root;
        try
        {
            var text = File.ReadAllText(ConfigPath);
            root = JsonNode.Parse(text) as JsonArray ?? throw new JsonException("The root of the file is not a JSON array.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new VsIntegrationStatus
            {
                ConfigPath = ConfigPath,
                ConfigExists = true,
                ParseError = ex.Message,
                HasBackup = manifest is not null && File.Exists(manifest.BackupPath),
                BackupPath = manifest?.BackupPath,
                AppliedAtUtc = manifest?.AppliedAtUtc,
                ManifestLocalBaseUrl = manifest?.LocalBaseUrl,
            };
        }

        var entries = new List<VsEntryInfo>();
        var localPorts = new HashSet<int>();

        for (var i = 0; i < root.Count; i++)
        {
            if (root[i] is not JsonObject entry)
            {
                continue;
            }

            var entryUrl = GetString(entry, "CustomURL");
            var modelUrls = GetModelUrls(entry);
            if (!IsTargetEntry(entry, i, entryUrl, modelUrls, manifest))
            {
                continue;
            }

            var allUrls = new List<string>();
            if (!string.IsNullOrEmpty(entryUrl))
            {
                allUrls.Add(entryUrl);
            }

            allUrls.AddRange(modelUrls.Values.Where(u => !string.IsNullOrEmpty(u)));

            int? localPort = null;
            var routedModels = 0;
            var routedModelsToPort = 0;
            foreach (var url in modelUrls.Values)
            {
                if (!IsLocalRouterUrl(url, out var port))
                {
                    continue;
                }

                routedModels++;
                localPorts.Add(port);
                localPort ??= port;
                if (port == routerPort)
                {
                    routedModelsToPort++;
                }
            }

            var entryRoutedToPort = string.IsNullOrEmpty(entryUrl) || IsLocalRouterUrl(entryUrl, out var ep) && ep == routerPort;
            if (!string.IsNullOrEmpty(entryUrl) && IsLocalRouterUrl(entryUrl, out var ep2))
            {
                localPort ??= ep2;
            }

            var fullyRouted = routedModelsToPort == modelUrls.Count && entryRoutedToPort;
            entries.Add(new VsEntryInfo
            {
                Label = GetEntryLabel(entry),
                UserConfigurationId = GetString(entry, "UserConfigurationId") ?? string.Empty,
                ModelCount = modelUrls.Count,
                RoutedModelCount = routedModels,
                RoutedToRouterPortModelCount = routedModelsToPort,
                EntryCustomUrl = entryUrl ?? string.Empty,
                EntryUrlRoutedToRouterPort = entryRoutedToPort,
                IsFullyRoutedToRouterPort = fullyRouted,
                LocalPort = localPort,
            });
        }

        var modelCount = entries.Sum(e => e.ModelCount);
        var routedModelCount = entries.Sum(e => e.RoutedModelCount);
        var routedToPort = entries.Sum(e => e.RoutedToRouterPortModelCount);
        var isFullyRouted = entries.Count > 0 && modelCount > 0 && entries.All(e => e.IsFullyRoutedToRouterPort);

        return new VsIntegrationStatus
        {
            ConfigPath = ConfigPath,
            ConfigExists = true,
            Entries = entries,
            ModelCount = modelCount,
            RoutedModelCount = routedModelCount,
            RoutedToRouterPortModelCount = routedToPort,
            IsFullyRouted = isFullyRouted,
            IsPartiallyRouted = routedModelCount > 0 && !isFullyRouted,
            LocalPorts = localPorts.OrderBy(p => p).ToList(),
            HasBackup = manifest is not null && !string.IsNullOrEmpty(manifest.BackupPath) && File.Exists(manifest.BackupPath),
            BackupPath = manifest?.BackupPath,
            AppliedAtUtc = manifest?.AppliedAtUtc,
            ManifestLocalBaseUrl = manifest?.LocalBaseUrl,
        };
    }

    public VsApplyResult Apply(int routerPort)
    {
        var localBase = LocalBaseUrl(routerPort);
        if (!File.Exists(ConfigPath))
        {
            return new VsApplyResult
            {
                Success = false,
                LocalBaseUrl = localBase,
                Message = "No Visual Studio 2026 BYOM configuration was found on this machine.",
            };
        }

        JsonArray root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(ConfigPath)) as JsonArray
                ?? throw new JsonException("The root of the file is not a JSON array.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new VsApplyResult
            {
                Success = false,
                LocalBaseUrl = localBase,
                Message = $"Could not read the Visual Studio configuration: {ex.Message}",
            };
        }

        var oldManifest = LoadManifest();
        var oldMap = new Dictionary<(int Entry, int Model), VsUrlReplacement>();
        if (oldManifest is not null)
        {
            foreach (var replacement in oldManifest.Replacements)
            {
                oldMap[(replacement.EntryIndex, replacement.ModelIndex)] = replacement;
            }
        }

        var newReplacements = new List<VsUrlReplacement>();
        var updated = 0;
        var targetEntryCount = 0;

        for (var i = 0; i < root.Count; i++)
        {
            if (root[i] is not JsonObject entry)
            {
                continue;
            }

            var entryUrl = GetString(entry, "CustomURL");
            var modelsArray = entry["Models"] as JsonArray;
            var modelUrls = GetModelUrls(entry);

            if (!IsTargetEntry(entry, i, entryUrl, modelUrls, oldManifest))
            {
                continue;
            }

            targetEntryCount++;

            if (!string.IsNullOrEmpty(entryUrl))
            {
                var outcome = ResolveUrl(entryUrl, localBase, i, -1, oldMap);
                if (outcome.NewUrl is not null && outcome.NewUrl != entryUrl)
                {
                    entry["CustomURL"] = outcome.NewUrl;
                    updated++;
                }

                if (outcome.Replacement is not null)
                {
                    newReplacements.Add(outcome.Replacement);
                }
            }

            if (modelsArray is not null)
            {
                for (var m = 0; m < modelsArray.Count; m++)
                {
                    if (modelsArray[m] is not JsonObject model)
                    {
                        continue;
                    }

                    var modelUrl = GetString(model, "CustomURL");
                    if (string.IsNullOrEmpty(modelUrl))
                    {
                        continue;
                    }

                    var outcome = ResolveUrl(modelUrl, localBase, i, m, oldMap);
                    if (outcome.NewUrl is not null && outcome.NewUrl != modelUrl)
                    {
                        model["CustomURL"] = outcome.NewUrl;
                        updated++;
                    }

                    if (outcome.Replacement is not null)
                    {
                        newReplacements.Add(outcome.Replacement);
                    }
                }
            }
        }

        if (targetEntryCount == 0)
        {
            return new VsApplyResult
            {
                Success = false,
                LocalBaseUrl = localBase,
                Message = "No OpenCode Go custom provider was found in the Visual Studio configuration. Add it in Visual Studio first, then try again.",
            };
        }

        var backupPath = oldManifest?.BackupPath;
        try
        {
            if (updated > 0)
            {
                Directory.CreateDirectory(_backupDirectory);
                backupPath = Path.Combine(
                    _backupDirectory,
                    $"ConfiguredBringYourOwnModel_v2.{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
                File.Copy(ConfigPath, backupPath, overwrite: true);

                var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                RouterPaths.WriteAllTextAtomic(ConfigPath, json);
            }

            var manifest = new VsIntegrationManifest
            {
                ConfigPath = ConfigPath,
                LocalBaseUrl = localBase,
                AppliedAtUtc = updated > 0 || oldManifest is null ? DateTimeOffset.UtcNow : oldManifest.AppliedAtUtc,
                BackupPath = backupPath ?? string.Empty,
                Replacements = newReplacements,
            };

            if (updated > 0 || oldManifest is null || !ManifestsEqual(oldManifest, manifest))
            {
                RouterPaths.WriteAllTextAtomic(_manifestPath, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new VsApplyResult
            {
                Success = false,
                LocalBaseUrl = localBase,
                Message = $"Could not update the Visual Studio configuration ({ex.Message}). Close Visual Studio and try again.",
            };
        }

        return new VsApplyResult
        {
            Success = true,
            AlreadyPointing = updated == 0,
            UrlsUpdated = updated,
            LocalBaseUrl = localBase,
            BackupPath = backupPath,
            Message = updated == 0
                ? $"Visual Studio is already pointing at {localBase}."
                : $"Updated {updated} URL(s) to {localBase}. Restart Visual Studio to load the change.",
        };
    }

    public VsApplyResult Restore()
    {
        var manifest = LoadManifest();
        if (manifest is null || manifest.Replacements.Count == 0)
        {
            return new VsApplyResult
            {
                Success = false,
                Message = "No router changes are recorded for the Visual Studio configuration.",
            };
        }

        if (!File.Exists(ConfigPath))
        {
            return new VsApplyResult
            {
                Success = false,
                Message = "The Visual Studio configuration file no longer exists.",
            };
        }

        JsonArray root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(ConfigPath)) as JsonArray
                ?? throw new JsonException("The root of the file is not a JSON array.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new VsApplyResult
            {
                Success = false,
                Message = $"Could not read the Visual Studio configuration: {ex.Message}",
            };
        }

        var restored = 0;
        foreach (var replacement in manifest.Replacements)
        {
            if (replacement.EntryIndex < 0 || replacement.EntryIndex >= root.Count || root[replacement.EntryIndex] is not JsonObject entry)
            {
                continue;
            }

            if (replacement.ModelIndex < 0)
            {
                var current = GetString(entry, "CustomURL");
                if (current is not null && ShouldRestore(current, replacement))
                {
                    entry["CustomURL"] = replacement.OriginalUrl;
                    restored++;
                }
            }
            else if (entry["Models"] is JsonArray models && replacement.ModelIndex < models.Count &&
                     models[replacement.ModelIndex] is JsonObject model)
            {
                var current = GetString(model, "CustomURL");
                if (current is not null && ShouldRestore(current, replacement))
                {
                    model["CustomURL"] = replacement.OriginalUrl;
                    restored++;
                }
            }
        }

        try
        {
            Directory.CreateDirectory(_backupDirectory);
            var safetyBackup = Path.Combine(
                _backupDirectory,
                $"ConfiguredBringYourOwnModel_v2.before-restore.{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
            File.Copy(ConfigPath, safetyBackup, overwrite: true);

            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            RouterPaths.WriteAllTextAtomic(ConfigPath, json);
            if (restored > 0 || File.Exists(_manifestPath))
            {
                File.Delete(_manifestPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new VsApplyResult
            {
                Success = false,
                Message = $"Could not restore the Visual Studio configuration ({ex.Message}). Close Visual Studio and try again.",
            };
        }

        return new VsApplyResult
        {
            Success = true,
            UrlsUpdated = restored,
            BackupPath = manifest.BackupPath,
            Message = restored == 0
                ? "The Visual Studio configuration was already using its original URLs. Router restore state was cleared."
                : $"Restored {restored} URL(s) to the original OpenCode Go endpoint. Restart Visual Studio to load the change.",
        };
    }

    private static (string? NewUrl, VsUrlReplacement? Replacement) ResolveUrl(
        string url,
        string localBase,
        int entryIndex,
        int modelIndex,
        IReadOnlyDictionary<(int Entry, int Model), VsUrlReplacement> oldMap)
    {
        oldMap.TryGetValue((entryIndex, modelIndex), out var old);

        if (IsOpenCodeGoUrl(url))
        {
            var replacement = new VsUrlReplacement
            {
                EntryIndex = entryIndex,
                ModelIndex = modelIndex,
                OriginalUrl = url,
                LocalUrl = localBase,
            };
            return (localBase, replacement);
        }

        if (old is not null && (url == old.LocalUrl || IsLocalRouterUrl(url, out _)))
        {
            var replacement = new VsUrlReplacement
            {
                EntryIndex = entryIndex,
                ModelIndex = modelIndex,
                OriginalUrl = old.OriginalUrl,
                LocalUrl = localBase,
            };
            return (localBase, replacement);
        }

        if (IsLocalRouterUrl(url, out _))
        {
            // The entry was already pointed at a local router (for example manually or before a
            // manifest existed). Repoint it to the current base URL and use the canonical Go URL
            // as the restore target.
            var replacement = new VsUrlReplacement
            {
                EntryIndex = entryIndex,
                ModelIndex = modelIndex,
                OriginalUrl = RouterSettings.BuiltInOpenCodeGoBaseUrl,
                LocalUrl = localBase,
            };
            return (localBase, replacement);
        }

        return (null, null);
    }

    private static bool ShouldRestore(string currentUrl, VsUrlReplacement replacement)
    {
        return currentUrl == replacement.LocalUrl || IsLocalRouterUrl(currentUrl, out _);
    }

    private static bool IsTargetEntry(JsonObject entry, int entryIndex, string? entryUrl, Dictionary<int, string> modelUrls, VsIntegrationManifest? manifest)
    {
        var urls = modelUrls.Values.Where(u => !string.IsNullOrEmpty(u)).ToList();
        if (!string.IsNullOrEmpty(entryUrl))
        {
            urls.Add(entryUrl);
        }

        if (urls.Any(IsOpenCodeGoUrl))
        {
            return true;
        }

        var id = GetString(entry, "UserConfigurationId") ?? string.Empty;
        var looksLikeOpenCode = id.Contains("opencode", StringComparison.OrdinalIgnoreCase);

        if (looksLikeOpenCode && urls.Any(IsOpenCodeHost))
        {
            return true;
        }

        if (manifest is not null)
        {
            foreach (var replacement in manifest.Replacements)
            {
                if (replacement.EntryIndex != entryIndex)
                {
                    continue;
                }

                if (replacement.ModelIndex < 0)
                {
                    if (entryUrl == replacement.LocalUrl || IsLocalRouterUrl(entryUrl, out _))
                    {
                        return true;
                    }
                }
                else if (modelUrls.TryGetValue(replacement.ModelIndex, out var modelUrl) &&
                         (modelUrl == replacement.LocalUrl || IsLocalRouterUrl(modelUrl, out _)))
                {
                    return true;
                }
            }
        }

        return looksLikeOpenCode && urls.Any(u => IsLocalRouterUrl(u, out _));
    }

    private static Dictionary<int, string> GetModelUrls(JsonObject entry)
    {
        var result = new Dictionary<int, string>();
        if (entry["Models"] is JsonArray models)
        {
            for (var i = 0; i < models.Count; i++)
            {
                if (models[i] is JsonObject model)
                {
                    var url = GetString(model, "CustomURL");
                    if (!string.IsNullOrEmpty(url))
                    {
                        result[i] = url;
                    }
                }
            }
        }

        return result;
    }

    private static string GetEntryLabel(JsonObject entry)
    {
        var id = GetString(entry, "UserConfigurationId");
        if (!string.IsNullOrWhiteSpace(id))
        {
            return id!;
        }

        return GetString(entry, "Name") ?? "Unnamed provider";
    }

    private static string? GetString(JsonObject obj, string name)
    {
        return obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
    }

    public static bool IsOpenCodeGoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!IsOpenCodeHostUri(uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return path.StartsWith("/inference/go", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/zen/go", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOpenCodeHost(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               IsOpenCodeHostUri(uri);
    }

    private static bool IsOpenCodeHostUri(Uri uri) =>
        uri.Host.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.Equals("www.opencode.ai", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the URL is a loopback router endpoint ending in /v1.</summary>
    public static bool IsLocalRouterUrl(string? url, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var isLoopback = uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                         uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                         uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
        if (!isLoopback)
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.Equals("/v1", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        port = uri.Port;
        return true;
    }

    private VsIntegrationManifest? LoadManifest()
    {
        if (!File.Exists(_manifestPath))
        {
            return null;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<VsIntegrationManifest>(File.ReadAllText(_manifestPath), JsonDefaults.Indented);
            if (manifest is null || manifest.Replacements is null)
            {
                return null;
            }

            if (!string.Equals(Path.GetFullPath(manifest.ConfigPath), Path.GetFullPath(ConfigPath), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return manifest;
        }
        catch
        {
            return null;
        }
    }

    private static bool ManifestsEqual(VsIntegrationManifest a, VsIntegrationManifest b)
    {
        if (a.LocalBaseUrl != b.LocalBaseUrl || a.BackupPath != b.BackupPath || a.Replacements.Count != b.Replacements.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Replacements.Count; i++)
        {
            var x = a.Replacements[i];
            var y = b.Replacements[i];
            if (x.EntryIndex != y.EntryIndex || x.ModelIndex != y.ModelIndex || x.OriginalUrl != y.OriginalUrl || x.LocalUrl != y.LocalUrl)
            {
                return false;
            }
        }

        return true;
    }
}
