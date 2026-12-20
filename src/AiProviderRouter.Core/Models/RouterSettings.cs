using System.Text.Json.Serialization;

namespace AiProviderRouter.Core.Models;

/// <summary>One extra header configured on a provider profile.</summary>
public sealed record ProviderHeader(string Name, string Value);

/// <summary>One upstream that the local endpoint can route to.</summary>
public sealed class ProviderProfile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>When true the router replaces the client's Authorization header with its own stored key.</summary>
    public bool UseStoredApiKey { get; set; }

    /// <summary>DPAPI-protected API key (base64). Never plaintext.</summary>
    public string ProtectedApiKey { get; set; } = string.Empty;

    /// <summary>Header used to send a router-stored key. Defaults to Authorization.</summary>
    public string ApiKeyHeader { get; set; } = "Authorization";

    /// <summary>Prefix placed before a router-stored key (for example "Bearer " or empty).</summary>
    public string ApiKeyPrefix { get; set; } = "Bearer ";

    /// <summary>Additional headers supplied by a provider preset (for example anthropic-version).</summary>
    public List<ProviderHeader> DefaultHeaders { get; set; } = new();

    public ProviderProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        BaseUrl = BaseUrl,
        Description = Description,
        UseStoredApiKey = UseStoredApiKey,
        ProtectedApiKey = ProtectedApiKey,
        ApiKeyHeader = ApiKeyHeader,
        ApiKeyPrefix = ApiKeyPrefix,
        DefaultHeaders = DefaultHeaders?.Select(header => header with { }).ToList() ?? new List<ProviderHeader>(),
    };
}

/// <summary>All user-configurable router behavior.</summary>
public sealed class RouterSettings
{
    public const int CurrentSchemaVersion = 5;
    public const string OpenCodeGoProviderId = "opencode-go";
    public const string OpenCodeGoBaseUrl = "https://opencode.ai/inference/go/openai/v1";
    public const string DefaultUserAgent = "AiProviderRouter/1.0 (Visual Studio Copilot)";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public int Port { get; set; } = 8787;
    public string ActiveProviderId { get; set; } = OpenCodeGoProviderId;
    public List<ProviderProfile> Providers { get; set; } = new();

    /// <summary>
    /// Schema 1 persisted the built-in session toggle. The plugin manager removes this obsolete
    /// value on startup; session injection is now a registry-distributed plugin.
    /// </summary>
    [JsonPropertyName("injectSessionHeader")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyInjectSessionHeader { get; set; }

    /// <summary>
    /// Schema 2 persisted built-in User-Agent and streaming-usage options. The first plugin-manager
    /// startup copies these values into the bundled Header injection plugin settings, then clears them.
    /// </summary>
    [JsonPropertyName("overrideUserAgent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyOverrideUserAgent { get; set; }

    [JsonPropertyName("userAgent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyUserAgent { get; set; }

    [JsonPropertyName("injectStreamUsageOption")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyInjectStreamUsageOption { get; set; }

    public bool StartRouterOnLaunch { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool DeveloperMode { get; set; }

    /// <summary>When enabled, newer registry releases are installed automatically at startup unless they request new permissions.</summary>
    public bool AutoUpdatePlugins { get; set; }

    public static RouterSettings CreateDefault() => new()
    {
        Providers = new List<ProviderProfile>
        {
            new()
            {
                Id = OpenCodeGoProviderId,
                Name = "OpenCode Go",
                BaseUrl = OpenCodeGoBaseUrl,
                Description = "OpenCode Go subscription endpoint (OpenAI-compatible).",
            },
        },
        ActiveProviderId = OpenCodeGoProviderId,
    };

    public ProviderProfile? FindProvider(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public ProviderProfile? GetActiveProvider() => FindProvider(ActiveProviderId) ?? Providers.FirstOrDefault();

    public RouterSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Port = Port,
        ActiveProviderId = ActiveProviderId,
        Providers = Providers?.Select(p => p.Clone()).ToList() ?? new List<ProviderProfile>(),
        LegacyInjectSessionHeader = LegacyInjectSessionHeader,
        LegacyOverrideUserAgent = LegacyOverrideUserAgent,
        LegacyUserAgent = LegacyUserAgent,
        LegacyInjectStreamUsageOption = LegacyInjectStreamUsageOption,
        StartRouterOnLaunch = StartRouterOnLaunch,
        StartWithWindows = StartWithWindows,
        DeveloperMode = DeveloperMode,
        AutoUpdatePlugins = AutoUpdatePlugins,
    };
}

public sealed record ProviderPreset(string Key, string Name, string BaseUrl, string Description)
{
    public string ApiKeyHeader { get; init; } = "Authorization";
    public string ApiKeyPrefix { get; init; } = "Bearer ";
    public IReadOnlyList<ProviderHeader> DefaultHeaders { get; init; } = Array.Empty<ProviderHeader>();
}

/// <summary>Known providers offered when adding a new route.</summary>
public static class ProviderPresets
{
    public static IReadOnlyList<ProviderPreset> All { get; } = new List<ProviderPreset>
    {
        new("opencode-go", "OpenCode Go", RouterSettings.OpenCodeGoBaseUrl, "OpenCode Go subscription endpoint (OpenAI-compatible)."),
        new("opencode-payg", "OpenCode (pay-as-you-go)", "https://opencode.ai/inference/openai/v1", "OpenCode Console pay-as-you-go endpoint (OpenAI-compatible)."),
        new("openai", "OpenAI", "https://api.openai.com/v1", "OpenAI platform API."),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "OpenRouter's OpenAI-compatible gateway."),
        new("ollama", "Ollama (local)", "http://127.0.0.1:11434/v1", "Local models served by Ollama."),
        new("custom", "Custom OpenAI-compatible", string.Empty, "Any service exposing an OpenAI-compatible /v1 surface."),
    };
}

public static class ProviderUrlHelper
{
    /// <summary>
    /// Validates and normalizes a provider base URL. For OpenCode hosts, a bare gateway URL is
    /// expanded to its OpenAI-compatible surface so pasting the URL from the docs just works.
    /// </summary>
    public static string NormalizeBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new FormatException("Base URL is required.");
        }

        var text = raw.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
        {
            throw new FormatException("Enter an absolute http:// or https:// URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new FormatException("Base URL must not contain credentials.");
        }

        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        var path = builder.Path.TrimEnd('/');

        var isOpenCodeHost = uri.Host.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("www.opencode.ai", StringComparison.OrdinalIgnoreCase);
        if (isOpenCodeHost)
        {
            if (path.Equals("/inference/go", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/zen/go", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/inference", StringComparison.OrdinalIgnoreCase))
            {
                path += "/openai/v1";
            }
        }

        builder.Path = path;
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public static string Slugify(string name)
    {
        var builder = new System.Text.StringBuilder();
        var lastDash = false;
        foreach (var ch in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch < 128)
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
        if (slug.Length > 40)
        {
            slug = slug[..40].Trim('-');
        }

        return slug.Length == 0 ? "provider" : slug;
    }
}
