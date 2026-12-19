using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Sessions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace AiProviderRouter.Core.Proxy;

/// <summary>
/// The heart of the router: resolves which provider an incoming path targets, reads the JSON body
/// once, injects x-opencode-session and the configured User-Agent, forwards the request, streams
/// the response back untouched while watching SSE events for usage, and records observability data.
/// Prompt and completion content is never persisted.
/// </summary>
public sealed class RouterRequestHandler
{
    private static readonly HashSet<string> RequestHopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Accept-Encoding", "Expect",
    };

    private static readonly HashSet<string> RequestContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Encoding", "Content-Language", "Content-Disposition", "Content-MD5", "Expires", "Last-Modified",
    };

    private static readonly HashSet<string> ResponseHopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    private static readonly string[] KnownApiRoots = { "chat", "responses", "models", "embeddings", "messages" };

    private readonly SettingsStore _settings;
    private readonly MetricsStore _metrics;
    private readonly HttpClient _http;
    private readonly SessionAffinityStore _affinity;

    public RouterRequestHandler(SettingsStore settings, MetricsStore metrics, HttpClient http, SessionAffinityStore affinity)
    {
        _settings = settings;
        _metrics = metrics;
        _http = http;
        _affinity = affinity;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var settings = _settings.Current;
        var trimmedPath = (request.Path.Value ?? "/").Trim('/');

        if (!TryResolveRoute(trimmedPath, settings, out var provider, out var tail, out var routeError, out var routeStatus))
        {
            await WriteJsonErrorAsync(context, routeStatus, routeError, "router_route_error");
            return;
        }

        if (!TryBuildUpstreamUri(provider, tail, request.QueryString, out var targetUri, out var uriError))
        {
            await WriteJsonErrorAsync(context, 503, uriError, "router_configuration_error");
            return;
        }

        byte[] bodyBytes;
        try
        {
            using var memory = new MemoryStream();
            await request.Body.CopyToAsync(memory, context.RequestAborted);
            bodyBytes = memory.ToArray();
        }
        catch (BadHttpRequestException ex)
        {
            await WriteJsonErrorAsync(context, ex.StatusCode, "The request body could not be read: " + ex.Message, "router_bad_request");
            return;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var method = request.Method.ToUpperInvariant();
        using var bodyDocument = TryParseJson(bodyBytes);
        var model = ExtractModel(bodyDocument);
        var clientUserAgent = request.Headers.UserAgent.ToString();
        var originalSessionHeader = GetFirstHeaderValue(request.Headers, "x-opencode-session");

        var session = SessionIdResolver.Resolve(method, tail, request.Headers, bodyDocument, _affinity);
        var outgoingBody = StreamUsageInjector.ApplyIfNeeded(bodyBytes, tail, settings.InjectStreamUsageOption, out var bodyModified);

        string? effectiveSessionHeader;
        if (!session.IsExempt && session.HasSession)
        {
            effectiveSessionHeader = settings.InjectSessionHeader ? session.SessionId : originalSessionHeader;
        }
        else
        {
            effectiveSessionHeader = originalSessionHeader;
        }

        var sessionApplied = session.HasSession && (settings.InjectSessionHeader || session.Source == SessionSource.Preserved);
        var record = new RequestRecord
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Method = method,
            Path = request.Path.Value ?? "/",
            UpstreamUrl = targetUri.ToString(),
            ProviderId = provider.Id,
            ProviderName = provider.Name,
            Model = model,
            RequestBytes = bodyBytes.Length,
            Streamed = IsStreamRequested(bodyDocument),
            SessionId = sessionApplied ? session.SessionId ?? string.Empty : string.Empty,
            SessionSource = sessionApplied ? session.Source : SessionSource.None,
            SessionInjected = settings.InjectSessionHeader && !session.IsExempt && session.WasInjected,
            BodyModified = bodyModified,
            ClientUserAgent = Truncate(clientUserAgent, 300),
        };

        var stopwatch = Stopwatch.StartNew();
        _metrics.BeginRequest();

        try
        {
            string? overrideBearer = null;
            if (provider.UseStoredApiKey)
            {
                string apiKey;
                try
                {
                    apiKey = ApiKeyProtector.Unprotect(provider.ProtectedApiKey);
                }
                catch (Exception ex)
                {
                    await FailLocallyAsync(context, record, 503,
                        $"The stored API key for '{provider.Name}' could not be decrypted for this Windows user: {ex.Message}",
                        "router_key_error");
                    return;
                }

                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    await FailLocallyAsync(context, record, 503,
                        $"Provider '{provider.Name}' is set to use a router-stored API key, but none is stored. Add a key on the Providers page.",
                        "router_key_missing");
                    return;
                }

                overrideBearer = "Bearer " + apiKey.Trim();
            }

            using var upstreamRequest = BuildUpstreamRequest(
                context,
                provider,
                targetUri,
                outgoingBody,
                settings,
                effectiveSessionHeader,
                clientUserAgent,
                overrideBearer);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            }
            catch (HttpRequestException ex)
            {
                await FailLocallyAsync(context, record, 502, $"Could not reach upstream provider '{provider.Name}': {ex.Message}", "upstream_unreachable");
                return;
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;
                record.StatusCode = statusCode;
                record.Outcome = response.IsSuccessStatusCode ? RequestOutcome.Success : RequestOutcome.HttpError;
                if (!response.IsSuccessStatusCode)
                {
                    record.Error = $"Upstream returned HTTP {statusCode} ({response.ReasonPhrase}).";
                }

                context.Response.StatusCode = statusCode;
                CopyResponseHeaders(response, context.Response);

                if (IsSse(response))
                {
                    await RelaySseAsync(context, response, record, stopwatch, linkedCts.Token);
                }
                else
                {
                    await RelayBufferedAsync(context, response, record, stopwatch, linkedCts.Token);
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            record.Outcome = RequestOutcome.Canceled;
            record.StatusCode = 499;
            record.Error = "Client disconnected before the response completed.";
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested)
        {
            record.Outcome = RequestOutcome.Canceled;
            record.StatusCode = 499;
            record.Error = "Client disconnected before the response completed.";
        }
        catch (OperationCanceledException)
        {
            record.Outcome = RequestOutcome.UpstreamError;
            record.StatusCode = 504;
            record.Error = "The upstream provider timed out.";
            await TryWriteErrorAsync(context, 504, record.Error, "upstream_timeout");
        }
        catch (HttpRequestException ex)
        {
            record.Outcome = RequestOutcome.UpstreamError;
            record.StatusCode = 502;
            record.Error = $"Upstream request failed: {ex.Message}";
            await TryWriteErrorAsync(context, 502, record.Error, "upstream_error");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            record.Outcome = RequestOutcome.UpstreamError;
            record.StatusCode = 500;
            record.Error = $"Router error: {ex.Message}";
            await TryWriteErrorAsync(context, 500, record.Error, "router_internal_error");
        }
        finally
        {
            record.DurationMs = stopwatch.Elapsed.TotalMilliseconds;
            if (record.TotalTokens == 0 && (record.PromptTokens > 0 || record.CompletionTokens > 0))
            {
                record.TotalTokens = record.PromptTokens + record.CompletionTokens;
            }

            _metrics.EndRequest(record);
        }
    }

    private async Task RelaySseAsync(
        HttpContext context,
        HttpResponseMessage response,
        RequestRecord record,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        record.Streamed = true;
        var accumulator = new UsageAccumulator();
        var sse = new SseEventAccumulator();

        await using var upstreamStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var firstChunk = true;
        try
        {
            int read;
            while ((read = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                if (firstChunk)
                {
                    record.FirstTokenMs = stopwatch.Elapsed.TotalMilliseconds;
                    firstChunk = false;
                }

                record.ResponseBytes += read;
                sse.Feed(buffer.AsSpan(0, read), accumulator.Consume);

                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            sse.Complete(accumulator.Consume);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        accumulator.ApplyTo(record);
        RememberResponseAffinity(accumulator.ResponseId, record.SessionId);
    }

    private async Task RelayBufferedAsync(
        HttpContext context,
        HttpResponseMessage response,
        RequestRecord record,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        record.Streamed = false;
        var responseBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        record.ResponseBytes = responseBytes.Length;
        record.FirstTokenMs = stopwatch.Elapsed.TotalMilliseconds;

        var responseId = UsageParser.ApplyJson(responseBytes, record);
        RememberResponseAffinity(responseId, record.SessionId);

        if (context.Response.HasStarted)
        {
            return;
        }

        var suppressBody = record.Method == "HEAD" ||
                           response.StatusCode == HttpStatusCode.NoContent ||
                           response.StatusCode == HttpStatusCode.NotModified;
        if (!suppressBody)
        {
            context.Response.ContentLength = responseBytes.Length;
            if (responseBytes.Length > 0)
            {
                await context.Response.Body.WriteAsync(responseBytes, context.RequestAborted);
            }
        }
    }

    private void RememberResponseAffinity(string? responseId, string sessionId)
    {
        if (!string.IsNullOrEmpty(responseId) && !string.IsNullOrEmpty(sessionId) && responseId.StartsWith("resp_", StringComparison.Ordinal))
        {
            _affinity.Set(responseId, sessionId);
        }
    }

    private static HttpRequestMessage BuildUpstreamRequest(
        HttpContext context,
        ProviderProfile provider,
        Uri targetUri,
        byte[] outgoingBody,
        RouterSettings settings,
        string? effectiveSessionHeader,
        string clientUserAgent,
        string? overrideBearer)
    {
        var incoming = context.Request;
        var upstreamRequest = new HttpRequestMessage(new HttpMethod(incoming.Method), targetUri);
        HttpContent? content = null;
        if (outgoingBody.Length > 0)
        {
            content = new ByteArrayContent(outgoingBody);
            upstreamRequest.Content = content;
        }

        var overrideKey = provider.UseStoredApiKey;

        foreach (var header in incoming.Headers)
        {
            var name = header.Key;
            if (RequestHopByHop.Contains(name) ||
                name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("x-opencode-session", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (overrideKey &&
                (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var values = header.Value.ToArray();
            if (RequestContentHeaders.Contains(name))
            {
                content?.Headers.TryAddWithoutValidation(name, values);
                continue;
            }

            if (!upstreamRequest.Headers.TryAddWithoutValidation(name, values))
            {
                content?.Headers.TryAddWithoutValidation(name, values);
            }
        }

        var userAgent = settings.OverrideUserAgent
            ? settings.UserAgent
            : !string.IsNullOrWhiteSpace(clientUserAgent) ? clientUserAgent : settings.UserAgent;
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            upstreamRequest.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        if (!string.IsNullOrEmpty(effectiveSessionHeader))
        {
            upstreamRequest.Headers.TryAddWithoutValidation("x-opencode-session", effectiveSessionHeader);
        }

        if (overrideBearer is not null)
        {
            upstreamRequest.Headers.TryAddWithoutValidation("Authorization", overrideBearer);
        }

        return upstreamRequest;
    }

    private static bool TryResolveRoute(
        string trimmedPath,
        RouterSettings settings,
        out ProviderProfile provider,
        out string tail,
        out string error,
        out int statusCode)
    {
        provider = null!;
        tail = string.Empty;
        error = string.Empty;
        statusCode = 404;

        string? providerId = null;
        var remaining = trimmedPath;

        if (trimmedPath.StartsWith("p/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmedPath[2..];
            var slash = rest.IndexOf('/');
            if (slash <= 0)
            {
                error = "Use /p/{provider}/v1/... to target a specific provider.";
                return false;
            }

            providerId = Uri.UnescapeDataString(rest[..slash]);
            remaining = rest[(slash + 1)..];
        }

        var target = providerId is null
            ? settings.FindProvider(settings.ActiveProviderId) ?? settings.Providers.FirstOrDefault()
            : settings.FindProvider(providerId);

        if (target is null)
        {
            statusCode = providerId is null ? 503 : 404;
            error = providerId is null
                ? "No provider is configured in AiProvider Router."
                : $"Unknown provider '{providerId}'. Use the provider id shown on the Providers page.";
            return false;
        }

        string routeTail;
        if (remaining.StartsWith("v1/", StringComparison.OrdinalIgnoreCase))
        {
            routeTail = remaining[3..];
        }
        else if (remaining.Equals("v1", StringComparison.OrdinalIgnoreCase))
        {
            routeTail = string.Empty;
        }
        else
        {
            var firstSegment = remaining.Split('/', 2)[0];
            if (KnownApiRoots.Contains(firstSegment, StringComparer.OrdinalIgnoreCase))
            {
                routeTail = remaining;
            }
            else
            {
                statusCode = 404;
                error = "Unknown endpoint. Point your client at http://127.0.0.1:<port>/v1 (for example /v1/chat/completions or /v1/models).";
                return false;
            }
        }

        provider = target;
        tail = routeTail;
        return true;
    }

    private static bool TryBuildUpstreamUri(ProviderProfile provider, string tail, QueryString query, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (!Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            error = $"Provider '{provider.Name}' has an invalid base URL.";
            return false;
        }

        var builder = new UriBuilder(baseUri) { Fragment = string.Empty };
        var basePath = builder.Path.TrimEnd('/');
        var cleanTail = tail.Trim('/');
        builder.Path = cleanTail.Length == 0 ? basePath : basePath + "/" + cleanTail;
        builder.Query = query.HasValue ? query.Value!.TrimStart('?') : string.Empty;

        uri = builder.Uri;
        return true;
    }

    private static void CopyResponseHeaders(HttpResponseMessage response, HttpResponse target)
    {
        foreach (var header in response.Headers)
        {
            if (ResponseHopByHop.Contains(header.Key))
            {
                continue;
            }

            target.Headers[header.Key] = new StringValues(header.Value.ToArray());
        }

        foreach (var header in response.Content.Headers)
        {
            if (ResponseHopByHop.Contains(header.Key))
            {
                continue;
            }

            target.Headers[header.Key] = new StringValues(header.Value.ToArray());
        }
    }

    private static bool IsSse(HttpResponseMessage response)
    {
        return string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStreamRequested(JsonDocument? document)
    {
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return document.RootElement.TryGetProperty("stream", out var stream) &&
               stream.ValueKind == JsonValueKind.True;
    }

    private static JsonDocument? TryParseJson(byte[] bodyBytes)
    {
        if (bodyBytes.Length == 0)
        {
            return null;
        }

        var span = bodyBytes.AsSpan();
        var index = 0;
        while (index < span.Length && span[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }

        if (index >= span.Length || (span[index] != (byte)'{' && span[index] != (byte)'['))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(bodyBytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ExtractModel(JsonDocument? document)
    {
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!document.RootElement.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return Truncate((model.GetString() ?? string.Empty).Trim(), 128);
    }

    private static string? GetFirstHeaderValue(IHeaderDictionary headers, string name)
    {
        if (!headers.TryGetValue(name, out var values))
        {
            return null;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return Truncate(value.Trim(), 512);
            }
        }

        return null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static async Task FailLocallyAsync(HttpContext context, RequestRecord record, int statusCode, string message, string errorType)
    {
        record.Outcome = RequestOutcome.UpstreamError;
        record.StatusCode = statusCode;
        record.Error = message;
        await TryWriteErrorAsync(context, statusCode, message, errorType);
    }

    private static async Task TryWriteErrorAsync(HttpContext context, int statusCode, string message, string errorType)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        try
        {
            context.Response.Clear();
            await WriteJsonErrorAsync(context, statusCode, message, errorType);
        }
        catch
        {
            // The client may already have gone away; metrics are still recorded by the caller.
        }
    }

    private static async Task WriteJsonErrorAsync(HttpContext context, int statusCode, string message, string errorType)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = JsonSerializer.Serialize(new
        {
            error = new
            {
                message,
                type = errorType,
                code = errorType,
            },
        });
        await context.Response.WriteAsync(payload, context.RequestAborted);
    }

}
