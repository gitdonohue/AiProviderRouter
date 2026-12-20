using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;
using AiProviderRouter.Core.Sessions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace AiProviderRouter.Core.Proxy;

/// <summary>
/// The heart of the router: resolves which provider an incoming path targets, runs the pinned
/// WIT/WASM plugin pipeline on the outgoing request and incoming response (including streaming SSE
/// chunks), forwards the result, records usage/observability, and never persists prompt content.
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

    private static readonly HashSet<string> ProtectedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    private static readonly string[] KnownApiRoots = { "chat", "responses", "models", "embeddings", "messages" };

    private readonly SettingsStore _settings;
    private readonly MetricsStore _metrics;
    private readonly HttpClient _http;
    private readonly PluginManager _plugins;

    public RouterRequestHandler(SettingsStore settings, MetricsStore metrics, HttpClient http, PluginManager plugins)
    {
        _settings = settings;
        _metrics = metrics;
        _http = http;
        _plugins = plugins;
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
        using var initialBodyDocument = TryParseJson(bodyBytes);
        var initialModel = ExtractModel(initialBodyDocument);
        var clientUserAgent = request.Headers.UserAgent.ToString();

        var record = new RequestRecord
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Method = method,
            Path = request.Path.Value ?? "/",
            UpstreamUrl = targetUri.ToString(),
            ProviderId = provider.Id,
            ProviderName = provider.Name,
            Model = initialModel,
            RequestBytes = bodyBytes.Length,
            Streamed = IsStreamRequested(initialBodyDocument),
            BodyModified = false,
            ClientUserAgent = Truncate(clientUserAgent, 300),
        };

        var stopwatch = Stopwatch.StartNew();
        _metrics.BeginRequest(record);
        PluginPipeline? pipeline = null;
        RequestContext? pluginContext = null;
        var responsePipelineFlushed = false;

        try
        {
            string? overrideKey = null;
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

                // Applied after plugins run so router-stored credentials are never exposed to them.
                overrideKey = apiKey.Trim();
            }

            pipeline = _plugins.AcquirePipeline(provider.Id);
            record.PluginNames = pipeline.PluginNames.ToList();
            pluginContext = new RequestContext
            {
                RequestId = record.Id,
                ProviderId = provider.Id,
                Method = method,
                Path = tail,
                Hook = PluginHooks.OutgoingRequest,
            };

            var initialHeaders = BuildInitialUpstreamHeaders(request, provider);
            var outgoingMessage = new PluginHttpMessage
            {
                Status = null,
                Headers = initialHeaders,
                Body = bodyBytes.Length > 0 ? bodyBytes.ToArray() : null,
            };

            await pipeline.ApplyOutgoingRequestAsync(outgoingMessage, pluginContext, context.RequestAborted);

            var outgoingBody = outgoingMessage.Body ?? Array.Empty<byte>();
            var attachContent = outgoingMessage.Body is not null;
            var pluginChangedBody = !outgoingBody.AsSpan().SequenceEqual(bodyBytes);
            record.BodyModified = pluginChangedBody || pipeline.Annotations.BodyModified == true;
            ApplyRequestAnnotations(record, pipeline.Annotations);

            if (pluginChangedBody)
            {
                using var finalDocument = TryParseJson(outgoingBody);
                var finalModel = ExtractModel(finalDocument);
                if (!string.IsNullOrEmpty(finalModel))
                {
                    record.Model = finalModel;
                }

                record.Streamed = IsStreamRequested(finalDocument);
            }

            if (overrideKey is not null)
            {
                outgoingMessage.Headers.RemoveAll(header =>
                    IsCredentialHeader(header.Name, provider));
            }

            _metrics.UpdateInFlight(record, InFlightPhase.WaitingForUpstream);

            using var upstreamRequest = BuildUpstreamRequest(
                method,
                targetUri,
                outgoingMessage.Headers,
                outgoingBody,
                attachContent,
                overrideKey,
                provider);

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
                var upstreamStatus = (int)response.StatusCode;
                var responseHeaders = CollectResponseHeaders(response, includeContentLength: false);
                var responseMessage = new PluginHttpMessage
                {
                    Status = upstreamStatus,
                    Headers = responseHeaders,
                    Body = null,
                };
                _metrics.UpdateInFlight(record, InFlightPhase.ReceivingResponse);

                if (IsSse(response))
                {
                    await pipeline.ApplyIncomingResponseAsync(responseMessage, pluginContext, streaming: true, linkedCts.Token);
                    var finalStatus = responseMessage.Status ?? upstreamStatus;
                    SetFinalResponseStatus(record, finalStatus);
                    _metrics.UpdateInFlight(record, InFlightPhase.StreamingResponse);
                    ApplyResponseHeaders(context, responseMessage, contentLength: null);
                    await RelaySseAsync(context, response, record, responseMessage, pluginContext, pipeline, stopwatch, linkedCts.Token);
                    responsePipelineFlushed = true;
                }
                else
                {
                    var upstreamBytes = await response.Content.ReadAsByteArrayAsync(linkedCts.Token);
                    responseMessage.Body = upstreamBytes;
                    await pipeline.ApplyIncomingResponseAsync(responseMessage, pluginContext, streaming: false, linkedCts.Token);
                    var flushed = await pipeline.FlushIncomingResponseAsync(pluginContext, linkedCts.Token);
                    responsePipelineFlushed = true;
                    var finalBytes = Combine(responseMessage.Body, flushed);
                    var finalStatus = responseMessage.Status ?? upstreamStatus;
                    SetFinalResponseStatus(record, finalStatus);

                    record.Streamed = false;
                    record.ResponseBytes = finalBytes.Length;
                    record.FirstTokenMs = stopwatch.Elapsed.TotalMilliseconds;
                    UsageParser.ApplyJson(finalBytes, record);

                    var suppressBody = record.Method == "HEAD" ||
                                       finalStatus == (int)HttpStatusCode.NoContent ||
                                       finalStatus == (int)HttpStatusCode.NotModified;
                    ApplyResponseHeaders(context, responseMessage, contentLength: suppressBody ? null : finalBytes.Length);
                    if (!suppressBody && finalBytes.Length > 0)
                    {
                        await context.Response.Body.WriteAsync(finalBytes, context.RequestAborted);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            record.Outcome = RequestOutcome.Canceled;
            record.StatusCode = 499;
            record.Error = "Client disconnected before the response completed.";
        }
        catch (PluginExecutionException ex)
        {
            record.Outcome = RequestOutcome.UpstreamError;
            record.Error = ex.Message;
            if (context.Response.HasStarted)
            {
                record.StatusCode = 502;
                try { context.Abort(); } catch { /* ignore */ }
            }
            else
            {
                await FailLocallyAsync(context, record, 500, ex.Message, "plugin_error");
            }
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
            if (pipeline is not null)
            {
                if (!responsePipelineFlushed && pluginContext is not null)
                {
                    // The upstream call or an earlier plugin failed before a response completed.
                    // Run the end hook as cleanup so plugins can discard per-request state; output
                    // is intentionally discarded and cleanup failures cannot replace the real error.
                    try
                    {
                        await pipeline.FlushIncomingResponseAsync(pluginContext, CancellationToken.None);
                    }
                    catch
                    {
                        // Best effort cleanup only.
                    }
                }

                try
                {
                    record.PluginNames = pipeline.PluginNames.ToList();
                    record.PluginInvocations = pipeline.GetTrace().ToList();
                }
                catch
                {
                    // Metrics must still be recorded.
                }

                pipeline.Dispose();
            }

            record.DurationMs = stopwatch.Elapsed.TotalMilliseconds;
            if (record.TotalTokens == 0 && (record.PromptTokens > 0 || record.CompletionTokens > 0))
            {
                record.TotalTokens = record.PromptTokens + record.CompletionTokens;
            }

            _metrics.EndRequest(record);
        }
    }

    private static void ApplyRequestAnnotations(RequestRecord record, PluginAnnotations annotations)
    {
        if (annotations.SessionId is not null)
        {
            record.SessionId = Truncate(annotations.SessionId.Trim(), 512);
        }

        if (annotations.SessionSource is not null)
        {
            record.SessionSource = ParseSessionSource(annotations.SessionSource);
        }
        else if (!string.IsNullOrEmpty(record.SessionId))
        {
            record.SessionSource = SessionSource.None;
        }

        if (annotations.SessionInjected is { } injected)
        {
            record.SessionInjected = injected && !string.IsNullOrEmpty(record.SessionId);
        }
    }

    private static SessionSource ParseSessionSource(string? source) => (source ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "preserved" => SessionSource.Preserved,
        "derived-conversation" => SessionSource.DerivedFromConversation,
        "derived-key" => SessionSource.DerivedFromKey,
        "derived-previous-response" => SessionSource.DerivedFromPreviousResponse,
        "generated" => SessionSource.Generated,
        _ => SessionSource.None,
    };

    private static void SetFinalResponseStatus(RequestRecord record, int statusCode)
    {
        record.StatusCode = statusCode;
        var success = statusCode is >= 200 and < 300;
        record.Outcome = success ? RequestOutcome.Success : RequestOutcome.HttpError;
        record.Error = success ? string.Empty : $"Upstream returned HTTP {statusCode}.";
    }

    private async Task RelaySseAsync(
        HttpContext context,
        HttpResponseMessage response,
        RequestRecord record,
        PluginHttpMessage responseMessage,
        RequestContext pluginContext,
        PluginPipeline pipeline,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        record.Streamed = true;
        var accumulator = new UsageAccumulator();
        var sse = new SseEventAccumulator();
        context.Response.ContentLength = null;

        await using var upstreamStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var firstOutput = true;
        try
        {
            int read;
            while ((read = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                var chunk = buffer.AsSpan(0, read).ToArray();
                var output = pipeline.HasResponseChunkHooks
                    ? await pipeline.ApplyIncomingChunkAsync(chunk, pluginContext, cancellationToken)
                    : chunk;

                if (output.Length > 0)
                {
                    if (firstOutput)
                    {
                        record.FirstTokenMs = stopwatch.Elapsed.TotalMilliseconds;
                        firstOutput = false;
                    }

                    record.ResponseBytes += output.Length;
                    _metrics.UpdateInFlightProgress(record.Id, record.ResponseBytes, record.FirstTokenMs);
                    sse.Feed(output, accumulator.Consume);
                    await context.Response.Body.WriteAsync(output, context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
            }

            var flushed = await pipeline.FlushIncomingResponseAsync(pluginContext, cancellationToken);
            if (flushed.Length > 0)
            {
                if (firstOutput)
                {
                    record.FirstTokenMs = stopwatch.Elapsed.TotalMilliseconds;
                    firstOutput = false;
                }

                record.ResponseBytes += flushed.Length;
                _metrics.UpdateInFlightProgress(record.Id, record.ResponseBytes, record.FirstTokenMs);
                sse.Feed(flushed, accumulator.Consume);
                await context.Response.Body.WriteAsync(flushed, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            sse.Complete(accumulator.Consume);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        accumulator.ApplyTo(record);
    }

    private static List<PluginHeader> BuildInitialUpstreamHeaders(
        HttpRequest incoming,
        ProviderProfile provider)
    {
        var headers = new List<PluginHeader>();

        foreach (var header in incoming.Headers)
        {
            var name = header.Key;
            if (RequestHopByHop.Contains(name))
            {
                continue;
            }

            if (provider.UseStoredApiKey && IsCredentialHeader(name, provider))
            {
                continue;
            }

            foreach (var value in header.Value)
            {
                if (value is not null)
                {
                    headers.Add(new PluginHeader(name, value));
                }
            }
        }

        foreach (var defaultHeader in provider.DefaultHeaders ?? new List<ProviderHeader>())
        {
            if (string.IsNullOrWhiteSpace(defaultHeader.Name) || RequestHopByHop.Contains(defaultHeader.Name))
            {
                continue;
            }

            headers.RemoveAll(header => header.Name.Equals(defaultHeader.Name, StringComparison.OrdinalIgnoreCase));
            headers.Add(new PluginHeader(defaultHeader.Name, defaultHeader.Value ?? string.Empty));
        }

        return headers;
    }

    private static bool IsCredentialHeader(string name, ProviderProfile provider) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(provider.ApiKeyHeader, StringComparison.OrdinalIgnoreCase);

    private static HttpRequestMessage BuildUpstreamRequest(
        string method,
        Uri targetUri,
        List<PluginHeader> headers,
        byte[] outgoingBody,
        bool attachContent,
        string? overrideKey,
        ProviderProfile provider)
    {
        var upstreamRequest = new HttpRequestMessage(new HttpMethod(method), targetUri);
        HttpContent? content = null;
        if (attachContent || outgoingBody.Length > 0)
        {
            content = new ByteArrayContent(outgoingBody);
            upstreamRequest.Content = content;
        }

        foreach (var header in headers)
        {
            var name = header.Name;
            if (RequestHopByHop.Contains(name) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (overrideKey is not null && IsCredentialHeader(name, provider))
            {
                continue;
            }

            if (RequestContentHeaders.Contains(name))
            {
                content?.Headers.TryAddWithoutValidation(name, header.Value);
                continue;
            }

            if (!upstreamRequest.Headers.TryAddWithoutValidation(name, header.Value))
            {
                content?.Headers.TryAddWithoutValidation(name, header.Value);
            }
        }

        if (overrideKey is not null)
        {
            var headerValue = (provider.ApiKeyPrefix ?? string.Empty) + overrideKey;
            if (!upstreamRequest.Headers.TryAddWithoutValidation(provider.ApiKeyHeader, headerValue))
            {
                content?.Headers.TryAddWithoutValidation(provider.ApiKeyHeader, headerValue);
            }
        }

        return upstreamRequest;
    }

    private static List<PluginHeader> CollectResponseHeaders(HttpResponseMessage response, bool includeContentLength)
    {
        var headers = new List<PluginHeader>();
        foreach (var header in response.Headers)
        {
            if (ResponseHopByHop.Contains(header.Key) && !(includeContentLength && header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var value in header.Value)
            {
                headers.Add(new PluginHeader(header.Key, value));
            }
        }

        foreach (var header in response.Content.Headers)
        {
            if (ResponseHopByHop.Contains(header.Key) && !(includeContentLength && header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var value in header.Value)
            {
                headers.Add(new PluginHeader(header.Key, value));
            }
        }

        return headers;
    }

    private static void ApplyResponseHeaders(HttpContext context, PluginHttpMessage message, long? contentLength)
    {
        context.Response.StatusCode = message.Status ?? 200;
        context.Response.Headers.Remove("Content-Length");

        foreach (var header in message.Headers)
        {
            if (ProtectedResponseHeaders.Contains(header.Name) ||
                ResponseHopByHop.Contains(header.Name) ||
                header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            context.Response.Headers.Append(header.Name, header.Value);
        }

        if (contentLength is { } length)
        {
            context.Response.ContentLength = length;
        }
    }

    private static byte[] Combine(byte[]? primary, byte[] append)
    {
        if (append.Length == 0)
        {
            return primary ?? Array.Empty<byte>();
        }

        if (primary is null || primary.Length == 0)
        {
            return append;
        }

        var result = new byte[primary.Length + append.Length];
        Buffer.BlockCopy(primary, 0, result, 0, primary.Length);
        Buffer.BlockCopy(append, 0, result, primary.Length, append.Length);
        return result;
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
