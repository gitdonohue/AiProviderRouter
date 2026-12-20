using System.Globalization;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Metrics;

/// <summary>
/// Thread-safe in-memory metrics store with debounced JSON persistence. Holds aggregate
/// counters, per-minute buckets (for charts), per-model stats and the most recent 500 calls.
/// </summary>
public sealed class MetricsStore : IAsyncDisposable
{
    public const int MaxRecentRecords = 500;
    private const int MaxSessionIds = 2000;
    private const int BucketRetentionMinutes = 24 * 60;

    private sealed class PersistedMetrics
    {
        public long TotalRequests { get; set; }
        public long Succeeded { get; set; }
        public long Failed { get; set; }
        public long Canceled { get; set; }
        public long SessionHeadersInjected { get; set; }
        public long SessionHeadersPreserved { get; set; }
        public long PromptTokens { get; set; }
        public long CompletionTokens { get; set; }
        public long CachedTokens { get; set; }
        public double TotalDurationMs { get; set; }
        public double TotalFirstTokenMs { get; set; }
        public long FirstTokenSamples { get; set; }
        public Dictionary<string, ModelStat> Models { get; set; } = new();
        public Dictionary<string, MinuteBucket> Buckets { get; set; } = new();
        public List<string> Sessions { get; set; } = new();
        public List<RequestRecord> Recent { get; set; } = new();
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly HashSet<string> _sessionSet;
    private readonly Dictionary<string, InFlightRequest> _inFlightRequests = new(StringComparer.Ordinal);
    private readonly string _path;
    private PersistedMetrics _state;
    private CancellationTokenSource? _saveCts;
    private Task _pendingSave = Task.CompletedTask;
    private long _version;
    private int _inFlight;
    private bool _disposed;

    public MetricsStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        RouterPaths.EnsureDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "metrics.json");
        _state = Load();
        _sessionSet = new HashSet<string>(_state.Sessions, StringComparer.Ordinal);
        PruneLoadedState();
    }

    public string DataDirectory { get; }
    public string FilePath => _path;

    public event EventHandler? Changed;

    public void BeginRequest()
    {
        lock (_gate)
        {
            _inFlight++;
            _version++;
        }

        RaiseChanged();
    }

    /// <summary>Begins tracking a request and exposes its live metadata to the Activity page.</summary>
    public void BeginRequest(RequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            _inFlight++;
            _inFlightRequests[record.Id] = SnapshotInFlight(record, InFlightPhase.Preparing);
            _version++;
        }

        RaiseChanged();
    }

    /// <summary>Refreshes the live snapshot of a tracked request when it moves to a new phase.</summary>
    public void UpdateInFlight(RequestRecord record, InFlightPhase phase)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            if (!_inFlightRequests.ContainsKey(record.Id))
            {
                return;
            }

            _inFlightRequests[record.Id] = SnapshotInFlight(record, phase);
            _version++;
        }

        RaiseChanged();
    }

    /// <summary>Updates progress counters without bumping the metrics version.</summary>
    public void UpdateInFlightProgress(string requestId, long responseBytes, double? firstTokenMs)
    {
        if (string.IsNullOrEmpty(requestId))
        {
            return;
        }

        lock (_gate)
        {
            if (_inFlightRequests.TryGetValue(requestId, out var current))
            {
                _inFlightRequests[requestId] = current with
                {
                    ResponseBytes = responseBytes,
                    FirstTokenMs = firstTokenMs,
                };
            }
        }
    }

    public void EndRequest(RequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        record.TimestampUtc = DateTimeOffset.UtcNow;
        if (record.TotalTokens == 0 && (record.PromptTokens > 0 || record.CompletionTokens > 0))
        {
            record.TotalTokens = record.PromptTokens + record.CompletionTokens;
        }

        lock (_gate)
        {
            _inFlight = Math.Max(0, _inFlight - 1);
            _inFlightRequests.Remove(record.Id);
            _version++;

            var state = _state;
            state.TotalRequests++;
            switch (record.Outcome)
            {
                case RequestOutcome.Success:
                    state.Succeeded++;
                    break;
                case RequestOutcome.Canceled:
                    state.Canceled++;
                    break;
                default:
                    state.Failed++;
                    break;
            }

            if (record.SessionInjected) state.SessionHeadersInjected++;
            if (record.SessionSource == SessionSource.Preserved) state.SessionHeadersPreserved++;

            state.PromptTokens += record.PromptTokens;
            state.CompletionTokens += record.CompletionTokens;
            state.CachedTokens += record.CachedTokens;
            state.TotalDurationMs += Math.Max(0, record.DurationMs);
            if (record.FirstTokenMs is { } firstToken && firstToken >= 0)
            {
                state.TotalFirstTokenMs += firstToken;
                state.FirstTokenSamples++;
            }

            if (!string.IsNullOrEmpty(record.SessionId) && _sessionSet.Add(record.SessionId))
            {
                state.Sessions.Add(record.SessionId);
                while (state.Sessions.Count > MaxSessionIds)
                {
                    _sessionSet.Remove(state.Sessions[0]);
                    state.Sessions.RemoveAt(0);
                }
            }

            if (!string.IsNullOrEmpty(record.Model))
            {
                if (!state.Models.TryGetValue(record.Model, out var model))
                {
                    model = new ModelStat { Model = record.Model };
                    state.Models[record.Model] = model;
                }

                model.Requests++;
                if (record.IsFailure) model.Errors++;
                model.PromptTokens += record.PromptTokens;
                model.CompletionTokens += record.CompletionTokens;
                model.TotalDurationMs += Math.Max(0, record.DurationMs);
            }

            var epoch = record.TimestampUtc.ToUnixTimeSeconds() / 60;
            var epochKey = epoch.ToString(CultureInfo.InvariantCulture);
            if (!state.Buckets.TryGetValue(epochKey, out var bucket))
            {
                bucket = new MinuteBucket { MinuteEpoch = epoch };
                state.Buckets[epochKey] = bucket;
            }

            bucket.Requests++;
            if (record.IsFailure) bucket.Errors++;

            state.Recent.Insert(0, record);
            if (state.Recent.Count > MaxRecentRecords)
            {
                state.Recent.RemoveRange(MaxRecentRecords, state.Recent.Count - MaxRecentRecords);
            }

            PruneBucketsLocked(epoch);
            ScheduleSaveLocked();
        }

        RaiseChanged();
    }

    public MetricsSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var state = _state;
            var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            var buckets = new List<MinuteBucketPoint>(30);
            for (var epoch = nowEpoch - 29; epoch <= nowEpoch; epoch++)
            {
                state.Buckets.TryGetValue(epoch.ToString(CultureInfo.InvariantCulture), out var bucket);
                buckets.Add(new MinuteBucketPoint
                {
                    Start = DateTimeOffset.FromUnixTimeSeconds(epoch * 60),
                    Requests = bucket?.Requests ?? 0,
                    Errors = bucket?.Errors ?? 0,
                });
            }

            var models = state.Models.Values
                .OrderByDescending(m => m.Requests)
                .ThenByDescending(m => m.PromptTokens + m.CompletionTokens)
                .Take(8)
                .Select(m => new ModelStatView
                {
                    Model = m.Model,
                    Requests = m.Requests,
                    Errors = m.Errors,
                    PromptTokens = m.PromptTokens,
                    CompletionTokens = m.CompletionTokens,
                    AverageLatencyMs = m.Requests > 0 ? m.TotalDurationMs / m.Requests : 0,
                })
                .ToList();

            return new MetricsSnapshot
            {
                Version = _version,
                TotalRequests = state.TotalRequests,
                Succeeded = state.Succeeded,
                Failed = state.Failed,
                Canceled = state.Canceled,
                SessionHeadersInjected = state.SessionHeadersInjected,
                SessionHeadersPreserved = state.SessionHeadersPreserved,
                PromptTokens = state.PromptTokens,
                CompletionTokens = state.CompletionTokens,
                CachedTokens = state.CachedTokens,
                InFlight = _inFlight,
                AverageLatencyMs = state.TotalRequests > 0 ? state.TotalDurationMs / state.TotalRequests : 0,
                AverageFirstTokenMs = state.FirstTokenSamples > 0 ? state.TotalFirstTokenMs / state.FirstTokenSamples : 0,
                DistinctSessions = _sessionSet.Count,
                Buckets = buckets,
                Models = models,
                Recent = state.Recent.ToList(),
                InFlightRequests = _inFlightRequests.Values
                    .OrderByDescending(request => request.StartedUtc)
                    .ToList(),
            };
        }
    }

    private static InFlightRequest SnapshotInFlight(RequestRecord record, InFlightPhase phase) => new()
    {
        Id = record.Id,
        StartedUtc = record.TimestampUtc,
        Method = record.Method,
        Path = record.Path,
        UpstreamUrl = record.UpstreamUrl,
        ProviderId = record.ProviderId,
        ProviderName = record.ProviderName,
        Model = record.Model,
        StatusCode = record.StatusCode,
        Phase = phase,
        RequestBytes = record.RequestBytes,
        ResponseBytes = record.ResponseBytes,
        FirstTokenMs = record.FirstTokenMs,
        Streamed = record.Streamed,
        SessionId = record.SessionId,
        SessionSource = record.SessionSource,
        SessionInjected = record.SessionInjected,
        BodyModified = record.BodyModified,
        ClientUserAgent = record.ClientUserAgent,
        PluginNames = record.PluginNames.ToArray(),
    };

    public async Task ClearAsync()
    {
        lock (_gate)
        {
            CancelScheduledSaveLocked();
            _state = new PersistedMetrics();
            _sessionSet.Clear();
            _version++;
        }

        RaiseChanged();
        await FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Writes the latest metrics to disk immediately, waiting for any in-flight write.</summary>
    public async Task FlushAsync()
    {
        CancellationTokenSource? pendingCts;
        Task pendingTask;
        lock (_gate)
        {
            pendingCts = _saveCts;
            pendingTask = _pendingSave;
            _saveCts = null;
            _pendingSave = Task.CompletedTask;
        }

        if (pendingCts is not null)
        {
            try { pendingCts.Cancel(); } catch { /* ignore */ }
            pendingCts.Dispose();
        }

        try
        {
            await pendingTask.ConfigureAwait(false);
        }
        catch
        {
            // A debounced save that got superseded is fine.
        }

        await PersistAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await FlushAsync().ConfigureAwait(false);
        _ioGate.Dispose();
    }

    private async Task PersistAsync()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_state, JsonDefaults.Compact);
        }

        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => RouterPaths.WriteAllTextAtomic(_path, json)).ConfigureAwait(false);
        }
        catch
        {
            // Metrics persistence must never take the router down.
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private void ScheduleSaveLocked()
    {
        if (_disposed)
        {
            return;
        }

        CancelScheduledSaveLocked();
        var cts = new CancellationTokenSource();
        _saveCts = cts;
        var token = cts.Token;
        _pendingSave = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750, token).ConfigureAwait(false);
                await PersistAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer change or FlushAsync.
            }
        }, CancellationToken.None);
    }

    private void CancelScheduledSaveLocked()
    {
        if (_saveCts is null)
        {
            return;
        }

        try { _saveCts.Cancel(); } catch { /* ignore */ }
        _saveCts.Dispose();
        _saveCts = null;
    }

    private PersistedMetrics Load()
    {
        if (!File.Exists(_path))
        {
            return new PersistedMetrics();
        }

        try
        {
            var json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<PersistedMetrics>(json, JsonDefaults.Compact);
            if (loaded is null)
            {
                return new PersistedMetrics();
            }

            loaded.Models ??= new Dictionary<string, ModelStat>();
            loaded.Buckets ??= new Dictionary<string, MinuteBucket>();
            loaded.Sessions ??= new List<string>();
            loaded.Recent ??= new List<RequestRecord>();
            return loaded;
        }
        catch
        {
            return new PersistedMetrics();
        }
    }

    private void PruneLoadedState()
    {
        if (_state.Recent.Count > MaxRecentRecords)
        {
            _state.Recent = _state.Recent.Take(MaxRecentRecords).ToList();
        }

        if (_state.Sessions.Count > MaxSessionIds)
        {
            _state.Sessions = _state.Sessions.Skip(_state.Sessions.Count - MaxSessionIds).ToList();
            _sessionSet.Clear();
            foreach (var session in _state.Sessions)
            {
                _sessionSet.Add(session);
            }
        }

        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        PruneBucketsLocked(nowEpoch);
    }

    private void PruneBucketsLocked(long nowEpoch)
    {
        var cutoff = nowEpoch - BucketRetentionMinutes;
        if (_state.Buckets.Count == 0)
        {
            return;
        }

        var stale = _state.Buckets
            .Where(kv => !long.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch) || epoch < cutoff)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in stale)
        {
            _state.Buckets.Remove(key);
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
