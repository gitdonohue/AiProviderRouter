namespace AiProviderRouter.Core.Models;

public enum InFlightPhase
{
    Preparing,
    WaitingForUpstream,
    ReceivingResponse,
    StreamingResponse,
}

/// <summary>
/// Immutable snapshot of a request currently being handled by the router.
/// Never contains prompt or completion text.
/// </summary>
public sealed record InFlightRequest
{
    public string Id { get; init; } = string.Empty;
    public DateTimeOffset StartedUtc { get; init; }
    public string Method { get; init; } = "POST";
    public string Path { get; init; } = string.Empty;
    public string UpstreamUrl { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public int StatusCode { get; init; }
    public InFlightPhase Phase { get; init; }
    public long RequestBytes { get; init; }
    public long ResponseBytes { get; init; }
    public double? FirstTokenMs { get; init; }
    public bool Streamed { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public SessionSource SessionSource { get; init; }
    public bool SessionInjected { get; init; }
    public bool BodyModified { get; init; }
    public string ClientUserAgent { get; init; } = string.Empty;
    public IReadOnlyList<string> PluginNames { get; init; } = Array.Empty<string>();
}
