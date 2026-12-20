using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Core.Models;

public enum RequestOutcome
{
    Success,
    HttpError,
    UpstreamError,
    Canceled,
}

public enum SessionSource
{
    None,
    Preserved,
    DerivedFromConversation,
    DerivedFromKey,
    DerivedFromPreviousResponse,
    Generated,
}

/// <summary>One completed (or canceled) request handled by the router. Never contains prompt or completion text.</summary>
public sealed class RequestRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Method { get; set; } = "POST";
    public string Path { get; set; } = string.Empty;
    public string UpstreamUrl { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public RequestOutcome Outcome { get; set; }
    public double DurationMs { get; set; }
    public double? FirstTokenMs { get; set; }
    public long RequestBytes { get; set; }
    public long ResponseBytes { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int CachedTokens { get; set; }
    public bool Streamed { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public SessionSource SessionSource { get; set; }
    public bool SessionInjected { get; set; }
    public bool BodyModified { get; set; }
    public string ClientUserAgent { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public List<string> PluginNames { get; set; } = new();
    public List<PluginInvocationRecord> PluginInvocations { get; set; } = new();

    public bool IsFailure => Outcome is RequestOutcome.HttpError or RequestOutcome.UpstreamError;
    public bool IsCanceled => Outcome == RequestOutcome.Canceled;

    public bool IsHeaderInjected => SessionInjected;
    public bool IsHeaderPreserved => SessionSource == SessionSource.Preserved;
}

/// <summary>Runtime state of the Kestrel listener.</summary>
public sealed record RouterStatus(bool IsRunning, int Port, string? Error, DateTimeOffset? StartedAtUtc)
{
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";
}
