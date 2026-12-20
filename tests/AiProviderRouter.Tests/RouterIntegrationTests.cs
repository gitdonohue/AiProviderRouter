using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;
using AiProviderRouter.Core.Proxy;
using AiProviderRouter.Core.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AiProviderRouter.Tests;

internal sealed class CapturedRequest
{
    public string Method { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; init; } = string.Empty;
}

internal sealed class MockUpstream : IAsyncDisposable
{
    private WebApplication? _app;

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";
    public ConcurrentQueue<CapturedRequest> Requests { get; } = new();
    public List<CapturedRequest> RequestList => Requests.ToList();
    public Func<CapturedRequest, HttpContext, Task> Responder { get; set; } = DefaultResponder;

    public static async Task<MockUpstream> StartAsync(Func<CapturedRequest, HttpContext, Task>? responder = null)
    {
        var port = TestPorts.GetFreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var mock = new MockUpstream { Port = port, _app = app };
        if (responder is not null)
        {
            mock.Responder = responder;
        }

        app.MapMethods("/{**path}", RouterServer.AllHttpMethods, async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Request.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value.ToArray());
            }

            var captured = new CapturedRequest
            {
                Method = context.Request.Method,
                Path = context.Request.Path.Value ?? "/",
                Query = context.Request.QueryString.Value ?? string.Empty,
                Headers = headers,
                Body = body,
            };
            mock.Requests.Enqueue(captured);
            await mock.Responder(captured, context);
        });

        await app.StartAsync();
        return mock;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
        }
        catch
        {
            // ignore
        }
        try { await _app.DisposeAsync(); } catch { /* ignore */ }
        _app = null;
    }

    public static async Task DefaultResponder(CapturedRequest request, HttpContext context)
    {
        context.Response.Headers["x-mock-upstream"] = "yes";

        if (request.Method == "GET" && request.Path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"object":"list","data":[{"id":"deepseek-v4.1-flash","object":"model"}]}""");
            return;
        }

        if (request.Path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"id":"resp_first","object":"response","output":[{"type":"message","content":[{"type":"output_text","text":"done"}]}],"usage":{"input_tokens":20,"output_tokens":5,"total_tokens":25,"input_tokens_details":{"cached_tokens":8}}}""");
            return;
        }

        if (request.Path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            var stream = false;
            try
            {
                using var doc = JsonDocument.Parse(request.Body);
                stream = doc.RootElement.TryGetProperty("stream", out var streamElement) && streamElement.ValueKind == JsonValueKind.True;
            }
            catch (JsonException)
            {
                // not JSON, treat as non-streaming
            }

            if (stream)
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
                await context.Response.WriteAsync("data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hel\"}}]}\n\n");
                await context.Response.Body.FlushAsync();
                await Task.Delay(15);
                await context.Response.WriteAsync("data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"lo\"}}]}\n\n");
                await context.Response.WriteAsync("data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":2,\"total_tokens\":13,\"prompt_tokens_details\":{\"cached_tokens\":4}}}\n\n");
                await context.Response.WriteAsync("data: [DONE]\n\n");
                await context.Response.Body.FlushAsync();
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"id":"chatcmpl-2","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"Done"},"finish_reason":"stop"}],"usage":{"prompt_tokens":21,"completion_tokens":7,"total_tokens":28}}""");
            return;
        }

        context.Response.StatusCode = 404;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("""{"error":{"message":"mock route not found"}}""");
    }
}

public class RouterIntegrationTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required TempDirectory Temp { get; init; }
        public required MockUpstream Upstream { get; init; }
        public required SettingsStore Settings { get; init; }
        public required MetricsStore Metrics { get; init; }
        public required PluginManager Plugins { get; init; }
        public required RouterServer Server { get; init; }
        public required HttpClient Client { get; init; }
        public string Endpoint => $"http://127.0.0.1:{Server.Port}";

        public static async Task<Harness> StartAsync()
        {
            var temp = new TempDirectory();
            var upstream = await MockUpstream.StartAsync();
            var port = TestPorts.GetFreePort();
            var settings = new SettingsStore(temp.Path);
            settings.Update(s =>
            {
                s.Port = port;
                s.Providers[0].BaseUrl = upstream.BaseUrl;
            });
            var metrics = new MetricsStore(temp.Path);
            var plugins = new PluginManager(settings);
            plugins.Install(FixturePackages.OpenCodeGoSession());
            plugins.SetSettings(PluginManager.HeaderInjectionPluginId, new Dictionary<string, string>
            {
                [HeaderInjectionSettingKeys.UserAgent] = "TestRouter/1.0 (integration-test)",
            });
            var server = new RouterServer(settings, metrics, plugins);
            await server.StartAsync(port);
            var client = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(20),
            };
            return new Harness
            {
                Temp = temp,
                Upstream = upstream,
                Settings = settings,
                Metrics = metrics,
                Plugins = plugins,
                Server = server,
                Client = client,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Server.DisposeAsync();
            Plugins.Dispose();
            await Metrics.DisposeAsync();
            await Upstream.DisposeAsync();
            Temp.Dispose();
        }
    }

    private static HttpRequestMessage ChatRequest(string json, string? bearer = "client-key-123", string? session = null, string? userAgent = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        }

        if (session is not null)
        {
            request.Headers.TryAddWithoutValidation("x-opencode-session", session);
        }

        if (userAgent is not null)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        return request;
    }

    [Fact]
    public async Task Chat_requests_get_session_user_agent_usage_and_streaming_passthrough()
    {
        await using var harness = await Harness.StartAsync();

        var streamJson = """
        {
          "model": "deepseek-v4.1-flash",
          "stream": true,
          "messages": [
            {"role": "system", "content": "You are a coding agent."},
            {"role": "user", "content": "Explain async await."}
          ]
        }
        """;
        using var streamRequest = ChatRequest(streamJson, userAgent: "OpenAI/DotNet/9.0");
        using var streamResponse = await harness.Client.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead);
        var streamBody = await streamResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, streamResponse.StatusCode);
        Assert.Equal("text/event-stream", streamResponse.Content.Headers.ContentType?.MediaType);
        Assert.True(streamResponse.Headers.TryGetValues("x-mock-upstream", out var upstreamHeader) && upstreamHeader.Single() == "yes");
        Assert.Contains("Hel", streamBody);
        Assert.Contains("[DONE]", streamBody);

        var expectedSession = TestSession.MakeId("conversation:Explain async await.");
        var first = Assert.Single(harness.Upstream.RequestList);
        Assert.Equal("POST", first.Method);
        Assert.Equal("/v1/chat/completions", first.Path);
        Assert.Equal(expectedSession, first.Headers["x-opencode-session"]);
        Assert.Equal("TestRouter/1.0 (integration-test)", first.Headers["user-agent"]);
        Assert.Equal("Bearer client-key-123", first.Headers["authorization"]);
        Assert.False(first.Headers.ContainsKey("accept-encoding"));
        Assert.False(first.Headers.ContainsKey("host") && first.Headers["host"] == "127.0.0.1:8787");
        using (var sentDoc = JsonDocument.Parse(first.Body))
        {
            Assert.True(sentDoc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
            Assert.Equal("deepseek-v4.1-flash", sentDoc.RootElement.GetProperty("model").GetString());
        }

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var snapshot = harness.Metrics.GetSnapshot();
        var record = Assert.Single(snapshot.Recent);
        Assert.Equal(expectedSession, record.SessionId);
        Assert.Equal(SessionSource.DerivedFromConversation, record.SessionSource);
        Assert.True(record.SessionInjected);
        Assert.True(record.Streamed);
        Assert.True(record.BodyModified);
        Assert.Equal(200, record.StatusCode);
        Assert.Equal(RequestOutcome.Success, record.Outcome);
        Assert.Equal(11, record.PromptTokens);
        Assert.Equal(2, record.CompletionTokens);
        Assert.Equal(13, record.TotalTokens);
        Assert.Equal(4, record.CachedTokens);
        Assert.NotNull(record.FirstTokenMs);
        Assert.True(record.DurationMs > 0);
        Assert.Equal("deepseek-v4.1-flash", record.Model);
        Assert.Equal(1, snapshot.SessionHeadersInjected);
        Assert.Equal(0, snapshot.InFlight);

        // Models listing is passed through and exempt from session injection.
        using var modelsRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        modelsRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer client-key-123");
        using var modelsResponse = await harness.Client.SendAsync(modelsRequest);
        var modelsBody = await modelsResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, modelsResponse.StatusCode);
        Assert.Contains("deepseek-v4.1-flash", modelsBody);

        Assert.True(await Eventually.TrueAsync(() => harness.Upstream.RequestList.Count == 2));
        var modelsUpstream = harness.Upstream.RequestList[1];
        Assert.Equal("/v1/models", modelsUpstream.Path);
        Assert.False(modelsUpstream.Headers.ContainsKey("x-opencode-session"));
        Assert.Equal("TestRouter/1.0 (integration-test)", modelsUpstream.Headers["user-agent"]);

        // Second turn of the same conversation: same session, non-streaming, usage extracted from JSON.
        var secondTurnJson = """
        {
          "model": "deepseek-v4.1-flash",
          "messages": [
            {"role": "system", "content": "System prompt changed between turns."},
            {"role": "user", "content": "Explain async await."},
            {"role": "assistant", "content": "It is a way to write asynchronous code."},
            {"role": "user", "content": "Give an example in C#."}
          ]
        }
        """;
        using var secondRequest = ChatRequest(secondTurnJson);
        using var secondResponse = await harness.Client.SendAsync(secondRequest);
        var secondBody = await secondResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Contains("Done", secondBody);
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 3));

        var secondUpstream = harness.Upstream.RequestList[2];
        Assert.Equal(expectedSession, secondUpstream.Headers["x-opencode-session"]);
        Assert.DoesNotContain("stream_options", secondUpstream.Body);
        var snapshotAfterSecond = harness.Metrics.GetSnapshot();
        var secondRecord = snapshotAfterSecond.Recent[0];
        Assert.Equal(expectedSession, secondRecord.SessionId);
        Assert.False(secondRecord.Streamed);
        Assert.False(secondRecord.BodyModified);
        Assert.Equal(21, secondRecord.PromptTokens);
        Assert.Equal(7, secondRecord.CompletionTokens);
        Assert.Equal(28, secondRecord.TotalTokens);
        Assert.Equal(1, snapshotAfterSecond.DistinctSessions);
        Assert.Equal(2, snapshotAfterSecond.SessionHeadersInjected);

        var modelsRecord = snapshotAfterSecond.Recent[1];
        Assert.Equal("/v1/models", modelsRecord.Path);
        Assert.Equal(SessionSource.None, modelsRecord.SessionSource);
        Assert.False(modelsRecord.SessionInjected);

        // Explicit client-supplied header is preserved verbatim.
        using var thirdRequest = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"A separate chat"}]}""", session: "ses_from_client_777");
        using var thirdResponse = await harness.Client.SendAsync(thirdRequest);
        await thirdResponse.Content.ReadAsStringAsync();
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 4));

        var thirdUpstream = harness.Upstream.RequestList[3];
        Assert.Equal("ses_from_client_777", thirdUpstream.Headers["x-opencode-session"]);
        var finalSnapshot = harness.Metrics.GetSnapshot();
        Assert.Equal("ses_from_client_777", finalSnapshot.Recent[0].SessionId);
        Assert.Equal(SessionSource.Preserved, finalSnapshot.Recent[0].SessionSource);
        Assert.False(finalSnapshot.Recent[0].SessionInjected);
        Assert.Equal(1, finalSnapshot.SessionHeadersPreserved);
        Assert.Equal(2, finalSnapshot.DistinctSessions);

        // Health endpoint.
        using var healthResponse = await harness.Client.GetAsync("/health");
        var healthJson = await healthResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        using var healthDoc = JsonDocument.Parse(healthJson);
        Assert.Equal("ok", healthDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("OpenCode Go", healthDoc.RootElement.GetProperty("activeProvider").GetString());
        Assert.Equal(harness.Server.Port, healthDoc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal(harness.Server.BaseUrl, healthDoc.RootElement.GetProperty("endpoint").GetString());
    }

    [Fact]
    public async Task Upstream_error_is_passed_through_and_counted()
    {
        await using var harness = await Harness.StartAsync();
        harness.Upstream.Responder = async (_, context) =>
        {
            context.Response.StatusCode = 400;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"type":"error","error":{"type":"SomeUpstreamError","message":"upstream says no"}}""");
        };

        using var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"hello"}]}""");
        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("""{"type":"error","error":{"type":"SomeUpstreamError","message":"upstream says no"}}""", body);
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));

        var snapshot = harness.Metrics.GetSnapshot();
        var record = Assert.Single(snapshot.Recent);
        Assert.Equal(RequestOutcome.HttpError, record.Outcome);
        Assert.Equal(400, record.StatusCode);
        Assert.Equal(1, snapshot.Failed);
        Assert.Contains("400", record.Error);
        Assert.Equal(0, snapshot.SuccessRate);

        var upstreamRequest = Assert.Single(harness.Upstream.RequestList);
        Assert.True(upstreamRequest.Headers.ContainsKey("x-opencode-session"));
    }

    [Fact]
    public async Task Unreachable_upstream_returns_502_json_and_is_recorded()
    {
        await using var harness = await Harness.StartAsync();
        var deadPort = TestPorts.GetFreePort();
        harness.Settings.Update(s => s.Providers[0].BaseUrl = $"http://127.0.0.1:{deadPort}/v1");

        using var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"hello"}]}""");
        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("upstream_unreachable", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));

        var snapshot = harness.Metrics.GetSnapshot();
        var record = Assert.Single(snapshot.Recent);
        Assert.Equal(RequestOutcome.UpstreamError, record.Outcome);
        Assert.Equal(502, record.StatusCode);
        Assert.Contains("Could not reach upstream", record.Error);
        Assert.Empty(harness.Upstream.RequestList);
    }

    [Fact]
    public async Task Stored_key_override_provider_paths_and_missing_key_errors_work()
    {
        await using var harness = await Harness.StartAsync();
        harness.Settings.Update(s =>
        {
            s.Providers.Add(new ProviderProfile
            {
                Id = "work-gateway",
                Name = "Work Gateway",
                BaseUrl = harness.Upstream.BaseUrl,
                UseStoredApiKey = true,
                ProtectedApiKey = ApiKeyProtector.Protect("router-secret-key"),
            });
            s.ActiveProviderId = "work-gateway";
        });

       using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"use stored key"}]}""", bearer: "client-key-ignored"))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", "client-x-api-key");
            using var response = await harness.Client.SendAsync(request);
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var storedKeyCall = Assert.Single(harness.Upstream.RequestList);
        Assert.Equal("Bearer router-secret-key", storedKeyCall.Headers["authorization"]);
        Assert.False(storedKeyCall.Headers.ContainsKey("x-api-key"));

        // Explicit provider path routes to OpenCode Go while another provider is active.
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/p/opencode-go/v1/chat/completions")
               {
                   Content = new StringContent("""{"model":"glm-5.3","messages":[{"role":"user","content":"use client key"}]}""", Encoding.UTF8, "application/json"),
               })
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer client-key-for-go");
            using var response = await harness.Client.SendAsync(request);
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(2, harness.Upstream.RequestList.Count);
        var explicitPathCall = harness.Upstream.RequestList[1];
        Assert.Equal("Bearer client-key-for-go", explicitPathCall.Headers["authorization"]);
        Assert.True(explicitPathCall.Headers.ContainsKey("x-opencode-session"));
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 2));
        Assert.Equal("opencode-go", harness.Metrics.GetSnapshot().Recent[0].ProviderId);
        Assert.Equal("work-gateway", harness.Metrics.GetSnapshot().Recent[1].ProviderId);

        // Unknown provider/path -> 404 JSON, not proxied, not counted.
        using (var unknown = await harness.Client.PostAsync("/p/nope/v1/chat/completions", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        // Unknown paths under /v1 are still proxied, so future upstream endpoints keep working.
        using (var unknownPath = await harness.Client.PostAsync("/v1/definitely-not-an-endpoint", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknownPath.StatusCode);
        }

        Assert.Equal(3, harness.Upstream.RequestList.Count);

        // A path that is not under /v1 or a known API root is rejected by the router without proxying.
        using (var badPath = await harness.Client.PostAsync("/definitely-not-an-endpoint", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.NotFound, badPath.StatusCode);
            var body = await badPath.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("router_route_error", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }

        Assert.Equal(3, harness.Upstream.RequestList.Count);

        // Stored-key provider with no key -> 503 before any upstream call.
        harness.Settings.Update(s =>
        {
            s.Providers.Add(new ProviderProfile
            {
                Id = "broken",
                Name = "Broken Key Provider",
                BaseUrl = harness.Upstream.BaseUrl,
                UseStoredApiKey = true,
                ProtectedApiKey = string.Empty,
            });
            s.ActiveProviderId = "broken";
        });

        using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"no key"}]}"""))
        using (var response = await harness.Client.SendAsync(request))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("router_key_missing", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }

        Assert.Equal(3, harness.Upstream.RequestList.Count);
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 4));
        var finalSnapshot = harness.Metrics.GetSnapshot();
        Assert.Equal(503, finalSnapshot.Recent[0].StatusCode);
        Assert.Equal(RequestOutcome.UpstreamError, finalSnapshot.Recent[0].Outcome);
        Assert.Equal(404, finalSnapshot.Recent[1].StatusCode);
        Assert.Equal(RequestOutcome.HttpError, finalSnapshot.Recent[1].Outcome);
    }

    [Fact]
    public async Task Responses_api_chaining_reuses_session_and_extracts_usage()
    {
        await using var harness = await Harness.StartAsync();

        using (var first = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
               {
                   Content = new StringContent("""{"model":"gpt-6-luna","input":"First question"}""", Encoding.UTF8, "application/json"),
               })
        {
            first.Headers.TryAddWithoutValidation("Authorization", "Bearer client-key-123");
            using var response = await harness.Client.SendAsync(first);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await response.Content.ReadAsStringAsync();
        }

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var expectedSession = TestSession.MakeId("conversation:First question");
        Assert.Equal(expectedSession, harness.Upstream.RequestList[0].Headers["x-opencode-session"]);

        using (var second = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
               {
                   Content = new StringContent("""{"model":"gpt-6-luna","previous_response_id":"resp_first","input":"Second question"}""", Encoding.UTF8, "application/json"),
               })
        {
            second.Headers.TryAddWithoutValidation("Authorization", "Bearer client-key-123");
            using var response = await harness.Client.SendAsync(second);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await response.Content.ReadAsStringAsync();
        }

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 2));
        Assert.Equal(expectedSession, harness.Upstream.RequestList[1].Headers["x-opencode-session"]);
        var snapshot = harness.Metrics.GetSnapshot();
        Assert.Equal(SessionSource.DerivedFromPreviousResponse, snapshot.Recent[0].SessionSource);
        Assert.Equal(expectedSession, snapshot.Recent[0].SessionId);
        Assert.Equal(20, snapshot.Recent[0].PromptTokens);
        Assert.Equal(5, snapshot.Recent[0].CompletionTokens);
        Assert.Equal(25, snapshot.Recent[0].TotalTokens);
        Assert.Equal(8, snapshot.Recent[0].CachedTokens);
        Assert.Equal(40, snapshot.PromptTokens);
        Assert.Equal(10, snapshot.CompletionTokens);
        Assert.Equal(16, snapshot.CachedTokens);
        Assert.Equal(1, snapshot.DistinctSessions);
        Assert.Equal(2, snapshot.SessionHeadersInjected);
    }

    [Fact]
    public async Task Session_injection_setting_applies_live()
    {
        await using var harness = await Harness.StartAsync();

        harness.Plugins.SetEnabled(PluginIds.OpenCodeGoSession, false);
        using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"no injection"}]}"""))
        using (var response = await harness.Client.SendAsync(request))
        {
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.False(harness.Upstream.RequestList[0].Headers.ContainsKey("x-opencode-session"));
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        Assert.False(harness.Metrics.GetSnapshot().Recent[0].SessionInjected);
        Assert.Equal(SessionSource.None, harness.Metrics.GetSnapshot().Recent[0].SessionSource);
        Assert.Equal(string.Empty, harness.Metrics.GetSnapshot().Recent[0].SessionId);

        // Existing client header is still forwarded when injection is disabled.
        using (var explicitRequest = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"client session"}]}""", session: "ses_client_kept"))
        using (var response = await harness.Client.SendAsync(explicitRequest))
        {
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal("ses_client_kept", harness.Upstream.RequestList[1].Headers["x-opencode-session"]);

        harness.Plugins.SetEnabled(PluginIds.OpenCodeGoSession, true);
        using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"injection back on"}]}"""))
        using (var response = await harness.Client.SendAsync(request))
        {
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(
            TestSession.MakeId("conversation:injection back on"),
            harness.Upstream.RequestList[2].Headers["x-opencode-session"]);
    }

    [Fact]
    public async Task Upstream_404_and_root_endpoint_behavior()
    {
        await using var harness = await Harness.StartAsync();

        using var rootResponse = await harness.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, rootResponse.StatusCode);
        var rootBody = await rootResponse.Content.ReadAsStringAsync();
        Assert.Contains("AiProviderRouter", rootBody);

        using var modelsRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        using var modelsResponse = await harness.Client.SendAsync(modelsRequest);
        Assert.Equal(HttpStatusCode.OK, modelsResponse.StatusCode);
        await modelsResponse.Content.ReadAsStringAsync();
        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
    }

    [Fact]
    public async Task Removing_all_providers_returns_503_until_another_is_added()
    {
        await using var harness = await Harness.StartAsync();
        harness.Settings.Update(s =>
        {
            s.Providers.Clear();
            s.ActiveProviderId = string.Empty;
        });

        using (var health = await harness.Client.GetAsync("/health"))
        {
            var json = await health.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("No provider configured", doc.RootElement.GetProperty("activeProvider").GetString());
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("activeProviderId").GetString());
        }

        using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"no provider yet"}]}"""))
        using (var response = await harness.Client.SendAsync(request))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("router_route_error", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
            Assert.Contains("No provider", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        }

        Assert.Empty(harness.Upstream.RequestList);

        // OpenCode Go is not re-created behind the scenes; adding it back works like any other provider.
        harness.Settings.Update(s =>
        {
            s.Providers.Add(new ProviderProfile
            {
                Id = RouterSettings.OpenCodeGoProviderId,
                Name = "OpenCode Go",
                BaseUrl = harness.Upstream.BaseUrl,
            });
            s.ActiveProviderId = RouterSettings.OpenCodeGoProviderId;
        });

        using (var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"provider is back"}]}"""))
        using (var response = await harness.Client.SendAsync(request))
        {
            await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Single(harness.Upstream.RequestList);
    }

    [Fact]
    public async Task Provider_profiles_support_custom_credential_header_and_default_headers()
    {
        await using var harness = await Harness.StartAsync();
        harness.Settings.Update(s =>
        {
            s.Providers.Add(new ProviderProfile
            {
                Id = "anthropic-test",
                Name = "Anthropic Test",
                BaseUrl = harness.Upstream.BaseUrl,
                Description = "Anthropic-style provider test.",
                UseStoredApiKey = true,
                ProtectedApiKey = ApiKeyProtector.Protect("anthropic-secret"),
                ApiKeyHeader = "x-api-key",
                ApiKeyPrefix = string.Empty,
                DefaultHeaders = new List<ProviderHeader>
                {
                    new("anthropic-version", "2023-06-01"),
                },
            });
            s.ActiveProviderId = "anthropic-test";
        });

        harness.Upstream.Responder = async (_, context) =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"id":"msg_1","type":"message","usage":{"input_tokens":12,"output_tokens":3}}""");
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent(
                """{"model":"claude-test","max_tokens":16,"messages":[{"role":"user","content":"hi"}]}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer client-auth");
        request.Headers.TryAddWithoutValidation("x-api-key", "client-x-api-key");
        request.Headers.TryAddWithoutValidation("anthropic-version", "2020-01-01");

        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"msg_1\"", body);
        var upstream = Assert.Single(harness.Upstream.RequestList);
        Assert.Equal("/v1/messages", upstream.Path);
        Assert.Equal("anthropic-secret", upstream.Headers["x-api-key"]);
        Assert.False(upstream.Headers.ContainsKey("authorization"));
        Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
        Assert.Equal("TestRouter/1.0 (integration-test)", upstream.Headers["user-agent"]);
        Assert.Equal(
            """{"model":"claude-test","max_tokens":16,"messages":[{"role":"user","content":"hi"}]}""",
            upstream.Body);

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var record = Assert.Single(harness.Metrics.GetSnapshot().Recent);
        Assert.Equal("anthropic-test", record.ProviderId);
        Assert.Equal(12, record.PromptTokens);
        Assert.Equal(3, record.CompletionTokens);
        Assert.Equal(15, record.TotalTokens);
    }

    [Fact]
    public async Task Plugin_transforms_outgoing_request_and_buffered_response_end_to_end()
    {
        await using var harness = await Harness.StartAsync();
        harness.Plugins.Install(FixturePackages.TestTransform());
        const string replacementResponse =
            """{"id":"chatcmpl-plugin","object":"chat.completion","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}""";

        using var request = ChatRequest("""{"model":"original-model","messages":[{"role":"user","content":"plugin test"}]}""");
        request.Headers.TryAddWithoutValidation("x-test-set-request-header", "X-From-Plugin: yes");
        request.Headers.TryAddWithoutValidation("x-test-request-body", """{"model":"plugin-model","messages":[{"role":"user","content":"changed"}]}""");
        request.Headers.TryAddWithoutValidation("x-test-set-response-header", "X-Response-Plugin: yes");
        request.Headers.TryAddWithoutValidation("x-test-response-body", replacementResponse);

        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(replacementResponse, body);
        Assert.True(response.Headers.TryGetValues("x-response-plugin", out var responseHeader) && responseHeader.Single() == "yes");

        var upstream = Assert.Single(harness.Upstream.RequestList);
        Assert.Equal("yes", upstream.Headers["x-from-plugin"]);
        Assert.Equal("Bearer client-key-123", upstream.Headers["authorization"]);
        Assert.True(upstream.Headers.ContainsKey("x-opencode-session"));
        Assert.False(upstream.Headers.ContainsKey("x-test-set-request-header"));
        Assert.False(upstream.Headers.ContainsKey("x-test-request-body"));
        Assert.False(upstream.Headers.ContainsKey("x-test-set-response-header"));
        Assert.Equal("""{"model":"plugin-model","messages":[{"role":"user","content":"changed"}]}""", upstream.Body);

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var record = Assert.Single(harness.Metrics.GetSnapshot().Recent);
        Assert.Equal(RequestOutcome.Success, record.Outcome);
        Assert.Equal(200, record.StatusCode);
        Assert.Equal("plugin-model", record.Model);
        Assert.True(record.BodyModified);
        Assert.Equal(5, record.TotalTokens);
        Assert.Equal(body.Length, record.ResponseBytes);
        Assert.Contains(record.PluginNames, name => name.StartsWith("OpenCode Go Visual Studio Adaptor"));
        Assert.Contains(record.PluginNames, name => name.StartsWith("Test transform", StringComparison.Ordinal));
        Assert.Contains(record.PluginInvocations, invocation =>
            invocation.PluginId == "test-transform" &&
            invocation.Hook == PluginHooks.OutgoingRequest &&
            invocation.Modified);
        Assert.NotNull(record.SessionId);
        Assert.True(record.SessionInjected);
    }

    [Fact]
    public async Task In_flight_request_is_visible_until_the_upstream_completes()
    {
        await using var harness = await Harness.StartAsync();
        var upstreamArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpstream = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Upstream.Responder = async (_, context) =>
        {
            upstreamArrived.TrySetResult(true);
            await releaseUpstream.Task;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"id":"chatcmpl-live","object":"chat.completion","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}""");
        };

        using var request = ChatRequest(
            """{"model":"glm-5.3","messages":[{"role":"user","content":"slow request"}]}""",
            userAgent: "LiveClient/1.0");
        var sendTask = harness.Client.SendAsync(request);
        try
        {
            Assert.True(await Eventually.TrueAsync(() =>
            {
                var snapshot = harness.Metrics.GetSnapshot();
                return snapshot.InFlightRequests.Count == 1 &&
                       snapshot.InFlightRequests[0].Phase == InFlightPhase.WaitingForUpstream;
            }));

            var snapshot = harness.Metrics.GetSnapshot();
            Assert.Equal(1, snapshot.InFlight);
            var live = Assert.Single(snapshot.InFlightRequests);
            Assert.Equal("POST", live.Method);
            Assert.Equal("/v1/chat/completions", live.Path);
            Assert.Equal("opencode-go", live.ProviderId);
            Assert.Equal("glm-5.3", live.Model);
            Assert.Equal("LiveClient/1.0", live.ClientUserAgent);
            Assert.False(live.Streamed);
            Assert.NotEmpty(live.SessionId);
            Assert.True(live.SessionInjected);
            Assert.Contains(live.PluginNames, name => name.StartsWith("OpenCode Go Visual Studio Adaptor"));

            Assert.True(await upstreamArrived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            releaseUpstream.TrySetResult(true);

            using var response = await sendTask;
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("chatcmpl-live", body);

            Assert.True(await Eventually.TrueAsync(() =>
            {
                var done = harness.Metrics.GetSnapshot();
                return done.TotalRequests == 1 && done.InFlight == 0 && done.InFlightRequests.Count == 0;
            }));
        }
        finally
        {
            releaseUpstream.TrySetResult(true);
            try { await sendTask; } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task In_flight_streaming_request_reports_phase_progress_and_first_token()
    {
        await using var harness = await Harness.StartAsync();
        var firstChunkSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Upstream.Responder = async (_, context) =>
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"id\":\"chatcmpl-stream\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi\"}}]}\n\n");
            await context.Response.Body.FlushAsync();
            firstChunkSent.TrySetResult(true);
            await releaseRest.Task;
            await context.Response.WriteAsync("data: [DONE]\n\n");
            await context.Response.Body.FlushAsync();
        };

        using var request = ChatRequest(
            """{"model":"glm-5.3","stream":true,"messages":[{"role":"user","content":"stream live"}]}""");
        var responseTask = harness.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        HttpResponseMessage? response = null;
        try
        {
            response = await responseTask;
            Assert.True(await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await Eventually.TrueAsync(() =>
            {
                var snapshot = harness.Metrics.GetSnapshot();
                return snapshot.InFlightRequests.Count == 1 &&
                       snapshot.InFlightRequests[0].Phase == InFlightPhase.StreamingResponse &&
                       snapshot.InFlightRequests[0].ResponseBytes > 0 &&
                       snapshot.InFlightRequests[0].FirstTokenMs is not null;
            }));

            var live = Assert.Single(harness.Metrics.GetSnapshot().InFlightRequests);
            Assert.Equal(InFlightPhase.StreamingResponse, live.Phase);
            Assert.Equal(200, live.StatusCode);
            Assert.True(live.Streamed);
            Assert.True(live.ResponseBytes > 0);
            Assert.NotNull(live.FirstTokenMs);

            releaseRest.TrySetResult(true);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("[DONE]", body);

            Assert.True(await Eventually.TrueAsync(() =>
            {
                var done = harness.Metrics.GetSnapshot();
                return done.TotalRequests == 1 && done.InFlight == 0 && done.InFlightRequests.Count == 0;
            }));
        }
        finally
        {
            releaseRest.TrySetResult(true);
            response?.Dispose();
            try { await responseTask; } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task Plugin_failure_fails_closed_with_500_plugin_error_and_never_calls_upstream()
    {
        await using var harness = await Harness.StartAsync();
        harness.Plugins.Install(FixturePackages.TestTransform());

        using var request = ChatRequest("""{"model":"glm-5.3","messages":[{"role":"user","content":"will be rejected"}]}""");
        request.Headers.TryAddWithoutValidation("x-test-mode", "error");
        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal("plugin_error", document.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Contains("test plugin rejected", document.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(harness.Upstream.RequestList);

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var record = Assert.Single(harness.Metrics.GetSnapshot().Recent);
        Assert.Equal(RequestOutcome.UpstreamError, record.Outcome);
        Assert.Equal(500, record.StatusCode);
        Assert.Contains("test plugin rejected", record.Error);
        Assert.Contains(record.PluginNames, name => name.StartsWith("Test transform"));
        var errorEntry = Assert.Single(harness.Plugins.Logs.GetEntries("test-transform", "error"), entry =>
            entry.Message.Contains("test plugin rejected", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(record.Id, errorEntry.RequestId);
        Assert.Equal(PluginHooks.OutgoingRequest, errorEntry.Hook);
    }

    [Fact]
    public async Task Streaming_plugin_transforms_chunks_and_appends_flush_bytes_before_done()
    {
        await using var harness = await Harness.StartAsync();
        harness.Plugins.Install(FixturePackages.TestTransform());
        const string streamJson = """
        {
          "model": "deepseek-v4.1-flash",
          "stream": true,
          "messages": [{"role":"user","content":"Stream through a plugin"}]
        }
        """;

        using var request = ChatRequest(streamJson);
        request.Headers.TryAddWithoutValidation("x-test-uppercase", "1");
        request.Headers.TryAddWithoutValidation("x-test-flush", ":END");
        using var response = await harness.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"CONTENT\":\"HEL\"", body);
        Assert.Contains("\"CONTENT\":\"LO\"", body);
        Assert.Contains("[DONE]", body);
        Assert.EndsWith(":END", body);

        Assert.True(await Eventually.TrueAsync(() => harness.Metrics.GetSnapshot().TotalRequests == 1));
        var record = Assert.Single(harness.Metrics.GetSnapshot().Recent);
        Assert.Equal(RequestOutcome.Success, record.Outcome);
        Assert.True(record.Streamed);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), record.ResponseBytes);
        Assert.Contains(record.PluginInvocations, invocation =>
            invocation.PluginId == "test-transform" &&
            invocation.Hook == PluginHooks.IncomingResponseChunk &&
            invocation.Count >= 2 &&
            invocation.Modified);
    }
}
