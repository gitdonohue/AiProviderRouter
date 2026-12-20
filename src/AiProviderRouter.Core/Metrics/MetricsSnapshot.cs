using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Metrics;

public sealed class MinuteBucket
{
    public long MinuteEpoch { get; set; }
    public int Requests { get; set; }
    public int Errors { get; set; }
}

public sealed class ModelStat
{
    public string Model { get; set; } = string.Empty;
    public long Requests { get; set; }
    public long Errors { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public double TotalDurationMs { get; set; }
}

public sealed class MinuteBucketPoint
{
    public DateTimeOffset Start { get; init; }
    public int Requests { get; init; }
    public int Errors { get; init; }
}

public sealed class ModelStatView
{
    public string Model { get; init; } = string.Empty;
    public long Requests { get; init; }
    public long Errors { get; init; }
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public long TotalTokens => PromptTokens + CompletionTokens;
    public double AverageLatencyMs { get; init; }
}

/// <summary>Immutable view of router metrics for the dashboard and activity log.</summary>
public sealed class MetricsSnapshot
{
    public long Version { get; init; }
    public long TotalRequests { get; init; }
    public long Succeeded { get; init; }
    public long Failed { get; init; }
    public long Canceled { get; init; }
    public long SessionHeadersInjected { get; init; }
    public long SessionHeadersPreserved { get; init; }
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public long CachedTokens { get; init; }
    public long TotalTokens => PromptTokens + CompletionTokens;
    public int InFlight { get; init; }
    public double AverageLatencyMs { get; init; }
    public double AverageFirstTokenMs { get; init; }
    public int DistinctSessions { get; init; }
    public IReadOnlyList<MinuteBucketPoint> Buckets { get; init; } = Array.Empty<MinuteBucketPoint>();
    public IReadOnlyList<ModelStatView> Models { get; init; } = Array.Empty<ModelStatView>();
    public IReadOnlyList<RequestRecord> Recent { get; init; } = Array.Empty<RequestRecord>();
    public IReadOnlyList<InFlightRequest> InFlightRequests { get; init; } = Array.Empty<InFlightRequest>();

    public long Completed => Math.Max(0, TotalRequests - Canceled);
    public double SuccessRate => Completed > 0 ? (double)Succeeded / Completed : 0;
    public double FailureRate => Completed > 0 ? (double)Failed / Completed : 0;
    public bool HasActivity => TotalRequests > 0 || InFlight > 0;
}
