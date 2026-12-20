using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AiProviderRouter.Core.Plugins;

/// <summary>
/// Applies the enabled plugins pinned to one routed request. A pipeline owns runtime leases, so an
/// update or uninstall during a request cannot dispose runtimes until the request finishes.
/// </summary>
public sealed class PluginPipeline : IDisposable
{
    private static readonly Regex HeaderNamePattern = new("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "proxy-authorization", "x-api-key", "api-key",
        "x-goog-api-key", "anthropic-api-key", "cookie", "set-cookie",
    };

    private static readonly HashSet<string> ProtectedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "connection", "keep-alive", "proxy-authenticate", "proxy-authorization",
        "te", "trailer", "transfer-encoding", "upgrade", "accept-encoding", "expect",
    };

    private static readonly HashSet<string> ProtectedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-length", "connection", "keep-alive", "proxy-authenticate", "authorization",
        "te", "trailer", "transfer-encoding", "upgrade",
    };

    private readonly List<Binding> _bindings;
    private readonly PluginLogStore _logs;
    private readonly object _traceGate = new();
    private readonly List<PluginInvocationRecord> _trace = new();
    private readonly PluginAnnotations _annotations = new();
    private string _requestId = string.Empty;
    private bool _disposed;

    internal PluginPipeline(IReadOnlyList<PluginRuntimeLease> leases, PluginLogStore logs)
    {
        _logs = logs;
        _bindings = leases
            .Select(lease => new Binding(lease))
            .ToList();
        PluginNames = _bindings
            .Select(b => $"{b.Runtime.Name} {b.Runtime.Version}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed class Binding
    {
        public Binding(PluginRuntimeLease lease)
        {
            Lease = lease;
        }

        public PluginRuntimeLease Lease { get; }
        public PluginRuntime Runtime => Lease.Runtime;
        public PluginManifest Manifest => Runtime.Manifest;
        public PluginRuntimeLimits Limits => Runtime.Limits;
        public string Name => Runtime.Name;
        public string Version => Runtime.Version;
        public string Id => Runtime.Id;
    }

    public bool IsEmpty => _bindings.Count == 0;
    public IReadOnlyList<string> PluginNames { get; }
    public PluginAnnotations Annotations => _annotations;

    public IReadOnlyList<PluginInvocationRecord> GetTrace()
    {
        lock (_traceGate)
        {
            return _trace.Select(CloneTrace).ToList();
        }
    }

    public bool HasResponseHooks => _bindings.Any(b => HasAnyResponseHook(b.Manifest));
    public bool HasResponseChunkHooks => _bindings.Any(b => b.Manifest.Hooks.Contains(PluginHooks.IncomingResponseChunk, StringComparer.Ordinal));

    public async Task ApplyOutgoingRequestAsync(
        PluginHttpMessage message,
        RequestContext template,
        CancellationToken cancellationToken)
    {
        _requestId = template.RequestId;
        foreach (var binding in _bindings)
        {
            if (!binding.Manifest.Hooks.Contains(PluginHooks.OutgoingRequest, StringComparer.Ordinal))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var context = ForHook(template, PluginHooks.OutgoingRequest);
            var input = BuildFilteredRequestMessage(binding, message, isResponse: false, streaming: false);
            var outcome = await InvokeAsync(binding, context, input, cancellationToken).ConfigureAwait(false);
            if (outcome.Change is not null)
            {
                ApplyRequestChange(binding, message, outcome.Change, context.Hook);
                MergeAnnotations(outcome.Annotations);
            }
        }
    }

    /// <summary>
    /// Applies response hooks to a buffered response or to the headers of a streaming response.
    /// </summary>
    public async Task ApplyIncomingResponseAsync(
        PluginHttpMessage message,
        RequestContext template,
        bool streaming,
        CancellationToken cancellationToken)
    {
        _requestId = template.RequestId;
        for (var i = _bindings.Count - 1; i >= 0; i--)
        {
            var binding = _bindings[i];
            if (!binding.Manifest.Hooks.Contains(PluginHooks.IncomingResponse, StringComparer.Ordinal))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var context = ForHook(template, PluginHooks.IncomingResponse);
            var input = BuildFilteredRequestMessage(binding, message, isResponse: true, streaming);
            var outcome = await InvokeAsync(binding, context, input, cancellationToken).ConfigureAwait(false);
            if (outcome.Change is not null)
            {
                ApplyResponseChange(binding, message, outcome.Change, context.Hook, streaming, allowBodyReplacement: !streaming);
                MergeAnnotations(outcome.Annotations);
            }
        }
    }

    public async Task<byte[]> ApplyIncomingChunkAsync(
        byte[] chunk,
        RequestContext template,
        CancellationToken cancellationToken)
    {
        _requestId = template.RequestId;
        if (!HasResponseChunkHooks)
        {
            return chunk;
        }

        var current = chunk;
        for (var i = _bindings.Count - 1; i >= 0; i--)
        {
            var binding = _bindings[i];
            if (!binding.Manifest.Hooks.Contains(PluginHooks.IncomingResponseChunk, StringComparer.Ordinal))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (current.Length > binding.Limits.MaxBodyBytes)
            {
                throw InvalidOutput(binding, PluginHooks.IncomingResponseChunk, $"response chunk exceeds the {binding.Limits.MaxBodyBytes} byte payload limit");
            }

            var canRead = Has(binding.Manifest, PluginPermissions.ResponseBodyRead);
            var input = new PluginHttpMessage
            {
                Body = canRead ? current : null,
            };
            var context = ForHook(template, PluginHooks.IncomingResponseChunk);
            var outcome = await InvokeAsync(binding, context, input, cancellationToken).ConfigureAwait(false);
            if (outcome.Change is not null)
            {
                var change = outcome.Change;
                if (change.Status is not null || change.Headers is not null)
                {
                    throw InvalidOutput(binding, context.Hook, "response status and headers cannot be changed after the response has started");
                }

                if (change.Body is not null)
                {
                    if (!Has(binding.Manifest, PluginPermissions.ResponseBodyWrite))
                    {
                        throw InvalidOutput(binding, context.Hook, $"lacks '{PluginPermissions.ResponseBodyWrite}' permission");
                    }

                    if (change.Body.Length > binding.Limits.MaxBodyBytes)
                    {
                        throw InvalidOutput(binding, context.Hook, $"response chunk exceeds the {binding.Limits.MaxBodyBytes} byte payload limit");
                    }

                    current = change.Body;
                }

                MergeAnnotations(outcome.Annotations);
            }
        }

        return current;
    }

    public async Task<byte[]> FlushIncomingResponseAsync(
        RequestContext template,
        CancellationToken cancellationToken)
    {
        _requestId = template.RequestId;
        using var appended = new MemoryStream();
        for (var i = _bindings.Count - 1; i >= 0; i--)
        {
            var binding = _bindings[i];
            if (!HasAnyResponseHook(binding.Manifest))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var context = ForHook(template, PluginHooks.IncomingResponseEnd);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var raw = await binding.Runtime.InvokeFlushAsync(context, cancellationToken).ConfigureAwait(false);
                var outcome = PluginValueCodec.ReadOutcome(raw, binding.Limits);
                stopwatch.Stop();

                if (outcome.Change is not null)
                {
                    var change = outcome.Change;
                    if (change.Status is not null || change.Headers is not null)
                    {
                        throw InvalidOutput(binding, context.Hook, "response status and headers cannot be changed at end of stream");
                    }

                    if (change.Body is not null)
                    {
                        if (!Has(binding.Manifest, PluginPermissions.ResponseBodyWrite))
                        {
                            throw InvalidOutput(binding, context.Hook, $"lacks '{PluginPermissions.ResponseBodyWrite}' permission");
                        }

                        if (change.Body.Length > 0)
                        {
                            appended.Write(change.Body, 0, change.Body.Length);
                        }
                    }

                    MergeAnnotations(outcome.Annotations);
                }

                RecordTrace(binding, context.Hook, stopwatch.Elapsed.TotalMilliseconds, outcome.Change is not null, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                var message = NormalizeFailure(binding, context.Hook, ex);
                RecordTrace(binding, context.Hook, stopwatch.Elapsed.TotalMilliseconds, false, message);
                if (ex is PluginExecutionException or OperationCanceledException)
                {
                    throw;
                }

                throw new PluginExecutionException(message, binding.Id, context.Hook, ex);
            }
        }

        return appended.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var binding in _bindings)
        {
            try { binding.Lease.Dispose(); } catch { /* ignore */ }
        }
    }

    private async Task<PluginHookOutcome> InvokeAsync(
        Binding binding,
        RequestContext context,
        PluginHttpMessage input,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var raw = await binding.Runtime
                .InvokeTransformAsync(context, PluginValueCodec.BuildHttpMessage(input), cancellationToken)
                .ConfigureAwait(false);
            var outcome = PluginValueCodec.ReadOutcome(raw, binding.Limits);
            stopwatch.Stop();
            RecordTrace(binding, context.Hook, stopwatch.Elapsed.TotalMilliseconds, outcome.Change is not null, null);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var message = NormalizeFailure(binding, context.Hook, ex);
            RecordTrace(binding, context.Hook, stopwatch.Elapsed.TotalMilliseconds, false, message);
            if (ex is PluginExecutionException)
            {
                throw;
            }

            if (ex is PluginResultError resultError)
            {
                throw new PluginExecutionException(
                    $"Plugin '{binding.Name}' ({binding.Version}) returned an error in {context.Hook}: {resultError.Message}",
                    binding.Id,
                    context.Hook,
                    ex);
            }

            throw new PluginExecutionException(message, binding.Id, context.Hook, ex);
        }
    }

    private PluginHttpMessage BuildFilteredRequestMessage(
        Binding binding,
        PluginHttpMessage message,
        bool isResponse,
        bool streaming)
    {
        var headersPermission = isResponse
            ? PluginPermissions.ResponseHeadersRead
            : PluginPermissions.RequestHeadersRead;
        var bodyPermission = isResponse
            ? PluginPermissions.ResponseBodyRead
            : PluginPermissions.RequestBodyRead;
        var canReadHeaders = Has(binding.Manifest, headersPermission);
        var canReadBody = Has(binding.Manifest, bodyPermission);
        var canSeeSensitive = Has(binding.Manifest, PluginPermissions.SensitiveHeaders);

        var headers = canReadHeaders
            ? message.Headers
                .Where(h => canSeeSensitive || !IsSensitive(h.Name))
                .Select(h => h.Clone())
                .ToList()
            : new List<PluginHeader>();

        byte[]? body = null;
        if (canReadBody && !streaming && message.Body is not null)
        {
            if (message.Body.Length > binding.Limits.MaxBodyBytes)
            {
                throw InvalidOutput(
                    binding,
                    isResponse ? PluginHooks.IncomingResponse : PluginHooks.OutgoingRequest,
                    $"payload is {message.Body.Length} bytes, larger than the {binding.Limits.MaxBodyBytes} byte plugin limit");
            }

            body = message.Body;
        }

        return new PluginHttpMessage
        {
            Status = isResponse ? message.Status : null,
            Headers = headers,
            Body = body,
        };
    }

    private void ApplyRequestChange(Binding binding, PluginHttpMessage message, PluginHttpChange change, string hook)
    {
        if (change.Status is not null)
        {
            throw InvalidOutput(binding, hook, "request status cannot be changed");
        }

        if (change.Headers is not null)
        {
            if (!Has(binding.Manifest, PluginPermissions.RequestHeadersWrite))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.RequestHeadersWrite}' permission");
            }

            message.Headers = MergeAndValidateHeaders(binding, message.Headers, change.Headers, isResponse: false, hook);
        }

        if (change.Body is not null)
        {
            if (!Has(binding.Manifest, PluginPermissions.RequestBodyWrite))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.RequestBodyWrite}' permission");
            }

            if (change.Body.Length > binding.Limits.MaxBodyBytes)
            {
                throw InvalidOutput(binding, hook, $"request body exceeds the {binding.Limits.MaxBodyBytes} byte payload limit");
            }

            message.Body = change.Body;
        }
    }

    private void ApplyResponseChange(
        Binding binding,
        PluginHttpMessage message,
        PluginHttpChange change,
        string hook,
        bool streaming,
        bool allowBodyReplacement)
    {
        if (change.Status is { } status)
        {
            if (!Has(binding.Manifest, PluginPermissions.ResponseHeadersWrite))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.ResponseHeadersWrite}' permission to change status");
            }

            if (status is < 200 or > 599)
            {
                throw InvalidOutput(binding, hook, $"changed response status {status} is outside 200-599");
            }

            message.Status = status;
        }

        if (change.Headers is not null)
        {
            if (!Has(binding.Manifest, PluginPermissions.ResponseHeadersWrite))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.ResponseHeadersWrite}' permission");
            }

            message.Headers = MergeAndValidateHeaders(binding, message.Headers, change.Headers, isResponse: true, hook);
        }

        if (change.Body is not null)
        {
            if (!allowBodyReplacement)
            {
                throw InvalidOutput(binding, hook, "streaming response bodies can only be changed in incoming-response-chunk and flush");
            }

            if (!Has(binding.Manifest, PluginPermissions.ResponseBodyWrite))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.ResponseBodyWrite}' permission");
            }

            if (change.Body.Length > binding.Limits.MaxBodyBytes)
            {
                throw InvalidOutput(binding, hook, $"response body exceeds the {binding.Limits.MaxBodyBytes} byte payload limit");
            }

            message.Body = change.Body;
        }
    }

    private List<PluginHeader> MergeAndValidateHeaders(
        Binding binding,
        List<PluginHeader> original,
        List<PluginHeader> returned,
        bool isResponse,
        string hook)
    {
        if (returned.Count > binding.Limits.MaxHeaderCount)
        {
            throw InvalidOutput(binding, hook, $"returned {returned.Count} headers; the limit is {binding.Limits.MaxHeaderCount}");
        }

        var canSeeSensitive = Has(binding.Manifest, PluginPermissions.SensitiveHeaders);
        var protectedNames = isResponse ? ProtectedResponseHeaders : ProtectedRequestHeaders;
        var result = new List<PluginHeader>(returned.Count + 4);
        long totalBytes = 0;

        foreach (var header in returned)
        {
            var name = (header.Name ?? string.Empty).Trim();
            var value = header.Value ?? string.Empty;
            if (name.Length == 0 || name.Length > 128 || !HeaderNamePattern.IsMatch(name))
            {
                throw InvalidOutput(binding, hook, $"returned an invalid header name '{TruncateForMessage(name)}'");
            }

            if (protectedNames.Contains(name))
            {
                throw InvalidOutput(binding, hook, $"cannot modify protected header '{name}'");
            }

            if (!canSeeSensitive && IsSensitive(name))
            {
                throw InvalidOutput(binding, hook, $"lacks '{PluginPermissions.SensitiveHeaders}' permission to set sensitive header '{name}'");
            }

            totalBytes = AddHeaderBytes(binding, hook, totalBytes, name, value);
            result.Add(new PluginHeader(name, value));
        }

        if (!canSeeSensitive)
        {
            // Sensitive headers hidden from the plugin are preserved verbatim. They were not part
            // of the replacement list the plugin saw and returned.
            foreach (var hidden in original.Where(h => IsSensitive(h.Name)))
            {
                totalBytes = AddHeaderBytes(binding, hook, totalBytes, hidden.Name, hidden.Value);
                result.Add(hidden.Clone());
            }
        }

        if (result.Count > binding.Limits.MaxHeaderCount)
        {
            throw InvalidOutput(binding, hook, $"final header count {result.Count} exceeds the limit {binding.Limits.MaxHeaderCount}");
        }

        if (totalBytes > binding.Limits.MaxHeaderBytes)
        {
            throw InvalidOutput(binding, hook, $"final headers exceed the {binding.Limits.MaxHeaderBytes} byte limit");
        }

        return result;
    }

    private static long AddHeaderBytes(Binding binding, string hook, long total, string name, string value)
    {
        if (value.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new PluginExecutionException(
                $"Plugin '{binding.Name}' ({binding.Version}) returned an invalid value for header '{name}' in {hook}.",
                binding.Id,
                hook);
        }

        var valueBytes = Encoding.UTF8.GetByteCount(value);
        if (valueBytes > binding.Limits.MaxHeaderValueBytes)
        {
            throw new PluginExecutionException(
                $"Plugin '{binding.Name}' ({binding.Version}) returned header '{name}' larger than {binding.Limits.MaxHeaderValueBytes} bytes.",
                binding.Id,
                hook);
        }

        total += Encoding.UTF8.GetByteCount(name) + valueBytes + 4;
        if (total > binding.Limits.MaxHeaderBytes)
        {
            throw new PluginExecutionException(
                $"Plugin '{binding.Name}' ({binding.Version}) returned headers larger than the {binding.Limits.MaxHeaderBytes} byte limit.",
                binding.Id,
                hook);
        }

        return total;
    }

    private void MergeAnnotations(PluginAnnotations annotations)
    {
        if (annotations.SessionId is not null) _annotations.SessionId = annotations.SessionId;
        if (annotations.SessionSource is not null) _annotations.SessionSource = annotations.SessionSource;
        if (annotations.SessionInjected is { } injected) _annotations.SessionInjected = injected;
        if (annotations.BodyModified is { } bodyModified) _annotations.BodyModified = bodyModified;
    }

    private void RecordTrace(Binding binding, string hook, double durationMs, bool modified, string? error)
    {
        lock (_traceGate)
        {
            var existing = _trace.FirstOrDefault(t =>
                t.PluginId.Equals(binding.Id, StringComparison.OrdinalIgnoreCase) &&
                t.PluginVersion == binding.Version &&
                t.Hook == hook);
            if (existing is null)
            {
                existing = new PluginInvocationRecord
                {
                    PluginId = binding.Id,
                    PluginName = binding.Name,
                    PluginVersion = binding.Version,
                    Hook = hook,
                };
                _trace.Add(existing);
            }

            existing.Count++;
            existing.DurationMs += durationMs;
            existing.Modified |= modified;
            if (!string.IsNullOrEmpty(error))
            {
                existing.Error = error.Length > 500 ? error[..500] : error;
            }
        }
    }

    private string NormalizeFailure(Binding binding, string hook, Exception ex)
    {
        if (ex is PluginExecutionException)
        {
            return ex.Message;
        }

        if (ex is PluginResultError resultError)
        {
            var message = $"Plugin '{binding.Name}' ({binding.Version}) returned an error in {hook}: {resultError.Message}";
            _logs.Write("error", binding.Id, binding.Version, _requestId, hook, message);
            return message;
        }

        if (ex is FormatException or InvalidCastException or InvalidOperationException)
        {
            var message = $"Plugin '{binding.Name}' ({binding.Version}) returned invalid output in {hook}: {ex.Message}";
            _logs.Write("error", binding.Id, binding.Version, _requestId, hook, message);
            return message;
        }

        _logs.Write("error", binding.Id, binding.Version, _requestId, hook, ex.Message);
        return $"Plugin '{binding.Name}' ({binding.Version}) failed in {hook}: {ex.Message}";
    }

    private PluginExecutionException InvalidOutput(Binding binding, string hook, string detail)
    {
        var message = $"Plugin '{binding.Name}' ({binding.Version}) in {hook}: {detail}.";
        _logs.Write("error", binding.Id, binding.Version, _requestId, hook, message);
        return new PluginExecutionException(message, binding.Id, hook);
    }

    private static RequestContext ForHook(RequestContext template, string hook) => new()
    {
        RequestId = template.RequestId,
        ProviderId = template.ProviderId,
        Method = template.Method,
        Path = template.Path,
        Hook = hook,
    };

    private static bool HasAnyResponseHook(PluginManifest manifest) =>
        manifest.Hooks.Any(h => h.StartsWith("incoming-response", StringComparison.Ordinal));

    private static bool Has(PluginManifest manifest, string permission) =>
        manifest.Permissions.Contains(permission, StringComparer.Ordinal);

    private static bool IsSensitive(string name) => SensitiveHeaders.Contains(name);

    private static string TruncateForMessage(string value) => value.Length <= 64 ? value : value[..64];

    private static PluginInvocationRecord CloneTrace(PluginInvocationRecord source) => new()
    {
        PluginId = source.PluginId,
        PluginName = source.PluginName,
        PluginVersion = source.PluginVersion,
        Hook = source.Hook,
        Count = source.Count,
        DurationMs = source.DurationMs,
        Modified = source.Modified,
        Error = source.Error,
    };
}
