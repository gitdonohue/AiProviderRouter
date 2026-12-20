using System.Text.Json.Serialization;

namespace AiProviderRouter.Core.Plugins;

/// <summary>Constants shared by manifests, validation and the component host.</summary>
public static class PluginContract
{
    public const string ApiVersion = "0.1.0";
    public const int ManifestSchemaVersion = 1;
    public const int StateSchemaVersion = 2;
    public const string PackageManifestFile = "plugin.json";
    public const string Description = "WIT component plugin API aiproviderrouter:plugins@0.1.0";
}

public static class PluginHooks
{
    public const string OutgoingRequest = "outgoing-request";
    public const string IncomingResponse = "incoming-response";
    public const string IncomingResponseChunk = "incoming-response-chunk";
    public const string IncomingResponseEnd = "incoming-response-end";

    public static IReadOnlyList<string> All { get; } = new[]
    {
        OutgoingRequest,
        IncomingResponse,
        IncomingResponseChunk,
        IncomingResponseEnd,
    };
}

public static class PluginPermissions
{
    public const string RequestHeadersRead = "request.headers.read";
    public const string RequestHeadersWrite = "request.headers.write";
    public const string RequestBodyRead = "request.body.read";
    public const string RequestBodyWrite = "request.body.write";
    public const string ResponseHeadersRead = "response.headers.read";
    public const string ResponseHeadersWrite = "response.headers.write";
    public const string ResponseBodyRead = "response.body.read";
    public const string ResponseBodyWrite = "response.body.write";
    public const string SensitiveHeaders = "sensitive.headers";

    public static IReadOnlyList<string> All { get; } = new[]
    {
        RequestHeadersRead,
        RequestHeadersWrite,
        RequestBodyRead,
        RequestBodyWrite,
        ResponseHeadersRead,
        ResponseHeadersWrite,
        ResponseBodyRead,
        ResponseBodyWrite,
        SensitiveHeaders,
    };

    public static string Label(string permission) => permission switch
    {
        RequestHeadersRead => "Read outgoing request headers",
        RequestHeadersWrite => "Replace outgoing request headers",
        RequestBodyRead => "Read outgoing request bodies",
        RequestBodyWrite => "Replace outgoing request bodies",
        ResponseHeadersRead => "Read incoming response headers",
        ResponseHeadersWrite => "Replace incoming response headers",
        ResponseBodyRead => "Read incoming response bodies and SSE chunks",
        ResponseBodyWrite => "Replace incoming response bodies and SSE chunks",
        SensitiveHeaders => "Read and modify credentials and cookies (Authorization, x-api-key, Cookie, Set-Cookie)",
        _ => permission,
    };
}

/// <summary>One user-configurable value advertised by a plugin manifest.</summary>
public sealed class PluginSettingDefinition
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Either "bool" or "string".</summary>
    public string Type { get; set; } = "bool";

    [JsonPropertyName("default")]
    public string DefaultValue { get; set; } = string.Empty;

    public string Placeholder { get; set; } = string.Empty;
    public int MaxLength { get; set; } = 200;
    public bool Required { get; set; }

    /// <summary>Optional visibility rule such as "override-user-agent=true" referencing a bool setting.</summary>
    public string VisibleWhen { get; set; } = string.Empty;

    public PluginSettingDefinition Clone() => new()
    {
        Key = Key,
        Label = Label,
        Description = Description,
        Type = Type,
        DefaultValue = DefaultValue,
        Placeholder = Placeholder,
        MaxLength = MaxLength,
        Required = Required,
        VisibleWhen = VisibleWhen,
    };
}

public static class HeaderInjectionSettingKeys
{
    public const string OverrideUserAgent = "override-user-agent";
    public const string UserAgent = "user-agent";
    public const string InjectStreamUsage = "inject-stream-usage";
}

/// <summary>Well-known ids for the plugins shipped with the app or published in its catalog.</summary>
public static class PluginIds
{
    public const string OpenCodeGoSession = "opencode-go-session";
    public const string HeaderInjection = "header-injection";
    public const string CommonProviders = "common-providers";
    /// <summary>Former bundled provider plugin replaced by CommonProviders.</summary>
    public const string LegacyAnthropicProvider = "anthropic-provider";
}

public static class PluginKinds
{
    /// <summary>Request/response transformation plugin (default when manifest omits kind).</summary>
    public const string Transform = "transform";

    /// <summary>Provider-catalog plugin that exports Add Provider presets.</summary>
    public const string Provider = "provider";
}

/// <summary>The immutable description of a plugin package (`plugin.json`).</summary>
public sealed class PluginManifest
{
    public int SchemaVersion { get; set; } = PluginContract.ManifestSchemaVersion;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "0.1.0";
    public string Description { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = PluginContract.ApiVersion;
    public string Component { get; set; } = string.Empty;
    /// <summary>Either "transform" (request/response hooks) or "provider" (Add Provider presets).</summary>
    public string Kind { get; set; } = PluginKinds.Transform;
    public string Publisher { get; set; } = string.Empty;
    public string Homepage { get; set; } = string.Empty;
    public List<string> Hooks { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
    public List<PluginSettingDefinition> Settings { get; set; } = new();

    /// <summary>
    /// Default provider filter offered when the plugin is first installed. A missing/null list means
    /// all providers; an explicit empty list means no providers until the user assigns some.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DefaultProviderIds { get; set; }

    public PluginManifest Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Id = Id,
        Name = Name,
        Version = Version,
        Description = Description,
        ApiVersion = ApiVersion,
        Component = Component,
        Kind = Kind,
        Publisher = Publisher,
        Homepage = Homepage,
        Hooks = Hooks?.ToList() ?? new List<string>(),
        Permissions = Permissions?.ToList() ?? new List<string>(),
        Settings = Settings?.Select(s => s.Clone()).ToList() ?? new List<PluginSettingDefinition>(),
        DefaultProviderIds = DefaultProviderIds?.ToList(),
    };
}

/// <summary>Per-install user configuration. Kept separately from the immutable manifest.</summary>
public sealed class InstalledPlugin
{
    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool AllProviders { get; set; }
    public List<string> ProviderIds { get; set; } = new();
    public List<string> ApprovedPermissions { get; set; } = new();
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string SourceKind { get; set; } = "local";
    public string SourceLocation { get; set; } = string.Empty;
    public string ComponentSha256 { get; set; } = string.Empty;
    public DateTimeOffset InstalledAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string PreviousVersion { get; set; } = string.Empty;

    public bool AppliesTo(string providerId) =>
        AllProviders || ProviderIds.Any(id => string.Equals(id, providerId, StringComparison.OrdinalIgnoreCase));

    public InstalledPlugin Clone() => new()
    {
        Id = Id,
        Version = Version,
        Enabled = Enabled,
        AllProviders = AllProviders,
        ProviderIds = ProviderIds?.ToList() ?? new List<string>(),
        ApprovedPermissions = ApprovedPermissions?.ToList() ?? new List<string>(),
        Settings = Settings is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : Settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
        SourceKind = SourceKind,
        SourceLocation = SourceLocation,
        ComponentSha256 = ComponentSha256,
        InstalledAtUtc = InstalledAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        PreviousVersion = PreviousVersion,
    };
}

public sealed class PluginStateDocument
{
    public int SchemaVersion { get; set; } = PluginContract.StateSchemaVersion;
    public bool HeaderInjectionPluginSeeded { get; set; }
    public bool CommonProvidersPluginSeeded { get; set; }
    public List<InstalledPlugin> Plugins { get; set; } = new();

    public PluginStateDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        HeaderInjectionPluginSeeded = HeaderInjectionPluginSeeded,
        CommonProvidersPluginSeeded = CommonProvidersPluginSeeded,
        Plugins = Plugins?.Select(p => p.Clone()).ToList() ?? new List<InstalledPlugin>(),
    };
}

/// <summary>A validated package ready to be installed. Component bytes are held in memory.</summary>
public sealed class PluginPackage
{
    public required PluginManifest Manifest { get; init; }
    public required byte[] ComponentBytes { get; init; }
    public required string ComponentSha256 { get; init; }
    public required string SourceKind { get; init; }
    public required string SourceLocation { get; init; }
}

public sealed class PluginInstallPreview
{
    public required PluginManifest Manifest { get; init; }
    public bool IsUpdate { get; init; }
    public bool IsNew { get; init; }
    public InstalledPlugin? Existing { get; init; }
    public IReadOnlyList<string> AddedPermissions { get; init; } = Array.Empty<string>();
    public bool RequiresPermissionApproval => AddedPermissions.Count > 0;
}

public sealed class PluginStatus
{
    public required InstalledPlugin Config { get; init; }
    public PluginManifest? Manifest { get; init; }
    public bool RuntimeReady { get; init; }
    public string? LoadError { get; init; }
    public bool HasPreviousVersion { get; init; }
    public bool IsBundled => PluginManager.IsBundledPlugin(Config.Id);
    public string Version => Config.Version;
    public string Name => Manifest?.Name ?? Config.Id;
}

/// <summary>Bundled plugin metadata for the Available Plugins list, whether or not it is installed.</summary>
public sealed class BundledPluginInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string Homepage { get; init; } = string.Empty;
    public string Kind { get; init; } = PluginKinds.Transform;
    public bool Installed { get; init; }
    public bool Enabled { get; init; }
    public string StartupError { get; init; } = string.Empty;
}

public sealed class PluginLogEntry
{
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "info";
    public string PluginId { get; set; } = string.Empty;
    public string PluginVersion { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string Hook { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class PluginInvocationRecord
{
    public string PluginId { get; set; } = string.Empty;
    public string PluginName { get; set; } = string.Empty;
    public string PluginVersion { get; set; } = string.Empty;
    public string Hook { get; set; } = string.Empty;
    public int Count { get; set; }
    public double DurationMs { get; set; }
    public bool Modified { get; set; }
    public string Error { get; set; } = string.Empty;

    public string DisplayName => string.IsNullOrEmpty(PluginVersion) ? PluginName : $"{PluginName} {PluginVersion}";
}

/// <summary>Failures caused by an installed plugin or its output. The request fails locally.</summary>
public sealed class PluginExecutionException : Exception
{
    public PluginExecutionException(
        string message,
        string pluginId = "",
        string hook = "",
        Exception? innerException = null)
        : base(message, innerException)
    {
        PluginId = pluginId;
        Hook = hook;
    }

    public string PluginId { get; }
    public string Hook { get; }
}

public sealed class PluginPackageException : Exception
{
    public PluginPackageException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class PluginInstallException : Exception
{
    public PluginInstallException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class PluginSettingsException : Exception
{
    public PluginSettingsException(string message)
        : base(message)
    {
    }
}
