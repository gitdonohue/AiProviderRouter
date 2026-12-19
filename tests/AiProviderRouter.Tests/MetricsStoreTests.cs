using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Tests;

public class MetricsStoreTests
{
    private static RequestRecord Record(
        RequestOutcome outcome = RequestOutcome.Success,
        int status = 200,
        string model = "glm-5.3",
        double durationMs = 100,
        double? firstTokenMs = 40,
        int prompt = 10,
        int completion = 5,
        int cached = 0,
        string session = "ses_a",
        SessionSource source = SessionSource.DerivedFromConversation,
        bool injected = true) => new()
    {
        Method = "POST",
        Path = "/v1/chat/completions",
        UpstreamUrl = "https://example.test/v1/chat/completions",
        ProviderId = "opencode-go",
        ProviderName = "OpenCode Go",
        Model = model,
        Outcome = outcome,
        StatusCode = status,
        DurationMs = durationMs,
        FirstTokenMs = firstTokenMs,
        PromptTokens = prompt,
        CompletionTokens = completion,
        CachedTokens = cached,
        SessionId = session,
        SessionSource = source,
        SessionInjected = injected,
        Streamed = true,
    };

    [Fact]
    public void End_request_updates_totals_models_buckets_and_sessions()
    {
        using var temp = new TempDirectory();
        var store = new MetricsStore(temp.Path);
        var changed = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref changed);

        store.BeginRequest();
        store.BeginRequest();
        Assert.Equal(2, store.GetSnapshot().InFlight);

        store.EndRequest(Record(cached: 2));
        store.EndRequest(Record(
            outcome: RequestOutcome.HttpError,
            status: 400,
            durationMs: 50,
            firstTokenMs: 50,
            prompt: 0,
            completion: 0,
            session: "ses_b",
            source: SessionSource.Preserved,
            injected: false));
        store.EndRequest(Record(
            outcome: RequestOutcome.Canceled,
            status: 499,
            durationMs: 20,
            firstTokenMs: null,
            prompt: 0,
            completion: 0,
            session: "ses_c",
            source: SessionSource.Generated,
            injected: true));

        var snapshot = store.GetSnapshot();
        Assert.Equal(0, snapshot.InFlight);
        Assert.Equal(3, snapshot.TotalRequests);
        Assert.Equal(1, snapshot.Succeeded);
        Assert.Equal(1, snapshot.Failed);
        Assert.Equal(1, snapshot.Canceled);
        Assert.Equal(2, snapshot.Completed);
        Assert.Equal(0.5, snapshot.SuccessRate, 3);
        Assert.Equal(10, snapshot.PromptTokens);
        Assert.Equal(5, snapshot.CompletionTokens);
        Assert.Equal(15, snapshot.TotalTokens);
        Assert.Equal(2, snapshot.CachedTokens);
        Assert.Equal(2, snapshot.SessionHeadersInjected);
        Assert.Equal(1, snapshot.SessionHeadersPreserved);
        Assert.Equal(3, snapshot.DistinctSessions);
        Assert.Equal((100 + 50 + 20) / 3.0, snapshot.AverageLatencyMs, 3);
        Assert.Equal((40 + 50) / 2.0, snapshot.AverageFirstTokenMs, 3);

        var model = Assert.Single(snapshot.Models);
        Assert.Equal("glm-5.3", model.Model);
        Assert.Equal(3, model.Requests);
        Assert.Equal(1, model.Errors);
        Assert.Equal(15, model.TotalTokens);
        Assert.Equal((100 + 50 + 20) / 3.0, model.AverageLatencyMs, 3);

        Assert.Equal(30, snapshot.Buckets.Count);
        var currentBucket = snapshot.Buckets[^1];
        Assert.Equal(3, currentBucket.Requests);
        Assert.Equal(1, currentBucket.Errors);
        Assert.Equal(3, snapshot.Recent.Count);

        // Newest record is first.
        Assert.Equal(RequestOutcome.Canceled, snapshot.Recent[0].Outcome);
        Assert.True(changed >= 5);
    }

    [Fact]
    public async Task Metrics_are_persisted_and_reloaded_and_cleared()
    {
        using var temp = new TempDirectory();
        var store = new MetricsStore(temp.Path);
        store.BeginRequest();
        store.EndRequest(Record(cached: 2));
        store.EndRequest(Record(model: "kimi-k3", prompt: 100, completion: 20, session: "ses_b"));

        await store.FlushAsync();

        var reloaded = new MetricsStore(temp.Path);
        var snapshot = reloaded.GetSnapshot();
        Assert.Equal(2, snapshot.TotalRequests);
        Assert.Equal(2, snapshot.Succeeded);
        Assert.Equal(110, snapshot.PromptTokens);
        Assert.Equal(25, snapshot.CompletionTokens);
        Assert.Equal(2, snapshot.DistinctSessions);
        Assert.Equal(2, snapshot.Models.Count);
        Assert.Equal(2, snapshot.Recent.Count);
        Assert.Equal(2, snapshot.Buckets[^1].Requests);
        Assert.Equal(0, snapshot.InFlight);

        await reloaded.ClearAsync();
        var cleared = new MetricsStore(temp.Path).GetSnapshot();
        Assert.Equal(0, cleared.TotalRequests);
        Assert.Equal(0, cleared.DistinctSessions);
        Assert.Empty(cleared.Models);
        Assert.Empty(cleared.Recent);
        Assert.Equal(30, cleared.Buckets.Count);
        await reloaded.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Debounced_save_persists_without_explicit_flush()
    {
        using var temp = new TempDirectory();
        var store = new MetricsStore(temp.Path);
        store.EndRequest(Record());

        var persisted = await Eventually.TrueAsync(() => File.Exists(store.FilePath) && File.ReadAllText(store.FilePath).Contains("\"totalRequests\":1"));
        Assert.True(persisted);
        await store.DisposeAsync();
    }

    [Fact]
    public void Corrupt_metrics_file_is_ignored()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "metrics.json"), "{oops");
        var store = new MetricsStore(temp.Path);
        Assert.Equal(0, store.GetSnapshot().TotalRequests);
    }
}
