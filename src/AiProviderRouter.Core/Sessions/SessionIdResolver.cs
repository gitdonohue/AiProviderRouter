using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Models;
using Microsoft.AspNetCore.Http;

namespace AiProviderRouter.Core.Sessions;

public sealed record SessionResolution(string? SessionId, SessionSource Source, bool IsExempt)
{
    public bool HasSession => !string.IsNullOrEmpty(SessionId);
    public bool WasInjected => HasSession && Source is not SessionSource.None and not SessionSource.Preserved;
}

/// <summary>
/// Small bounded map so chained Responses API calls (previous_response_id + incremental input)
/// can keep the same session as the response they continue.
/// </summary>
public sealed class SessionAffinityStore
{
    private const int Capacity = 2000;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public string? Get(string responseId)
    {
        lock (_gate)
        {
            return _map.TryGetValue(responseId, out var session) ? session : null;
        }
    }

    public void Set(string responseId, string sessionId)
    {
        if (string.IsNullOrEmpty(responseId) || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_gate)
        {
            if (_map.ContainsKey(responseId))
            {
                _map[responseId] = sessionId;
                return;
            }

            _map[responseId] = sessionId;
            _order.Enqueue(responseId);
            while (_order.Count > Capacity)
            {
                _map.Remove(_order.Dequeue());
            }
        }
    }
}

/// <summary>
/// Resolves the x-opencode-session value. Precedence:
///   1. an existing x-opencode-session header (preserved verbatim),
///   2. previous_response_id affinity for chained Responses API calls,
///   3. explicit keys in the JSON body (prompt_cache_key / session_id / metadata),
///   4. a deterministic fingerprint of the first user message (stable across turns),
///   5. a random id, so Go never sees a chat request without the header.
/// Models listing, embeddings and systemone requests are exempt (Go does not require the header there).
/// </summary>
public static class SessionIdResolver
{
    private static readonly string[] KeyFields = { "prompt_cache_key", "session_id", "conversation_id", "thread_id" };
    private static readonly string[] MetadataFields = { "session_id", "conversation_id", "thread_id", "prompt_cache_key" };

    public static SessionResolution Resolve(
        string method,
        string apiPath,
        IHeaderDictionary headers,
        JsonDocument? body,
        SessionAffinityStore affinity)
    {
        var normalizedPath = NormalizePath(apiPath);

        if (IsExempt(method, normalizedPath))
        {
            return new SessionResolution(null, SessionSource.None, IsExempt: true);
        }

        if (headers.TryGetValue("x-opencode-session", out var existingValues))
        {
            var existing = existingValues
                .Select(v => v?.Trim())
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));
            if (!string.IsNullOrEmpty(existing))
            {
                return new SessionResolution(Clamp(existing, 512), SessionSource.Preserved, IsExempt: false);
            }
        }

        string? keyMaterial = null;

        if (body is not null && body.RootElement.ValueKind == JsonValueKind.Object)
        {
            var root = body.RootElement;

            if (TryGetNonEmptyString(root, "previous_response_id", out var previousResponseId))
            {
                var mapped = affinity.Get(previousResponseId);
                if (!string.IsNullOrEmpty(mapped))
                {
                    return new SessionResolution(mapped, SessionSource.DerivedFromPreviousResponse, IsExempt: false);
                }
            }

            foreach (var field in KeyFields)
            {
                if (TryGetNonEmptyString(root, field, out var value))
                {
                    keyMaterial = $"field:{field}:{value}";
                    break;
                }
            }

            if (keyMaterial is null && root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in MetadataFields)
                {
                    if (TryGetNonEmptyString(metadata, field, out var value))
                    {
                        keyMaterial = $"metadata:{field}:{value}";
                        break;
                    }
                }
            }

            if (keyMaterial is null)
            {
                var anchor = ExtractConversationAnchor(root);
                if (!string.IsNullOrWhiteSpace(anchor))
                {
                    return new SessionResolution(
                        MakeSessionId("conversation:" + NormalizeText(anchor)),
                        SessionSource.DerivedFromConversation,
                        IsExempt: false);
                }
            }
        }

        if (keyMaterial is not null)
        {
            return new SessionResolution(MakeSessionId(keyMaterial), SessionSource.DerivedFromKey, IsExempt: false);
        }

        return new SessionResolution(
            MakeSessionId("random:" + Guid.NewGuid().ToString("N")),
            SessionSource.Generated,
            IsExempt: false);
    }

    public static string MakeSessionId(string material)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "ses_" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static bool IsExempt(string method, string normalizedPath)
    {
        if (normalizedPath.Equals("embeddings", StringComparison.Ordinal) ||
            normalizedPath.StartsWith("embeddings/", StringComparison.Ordinal) ||
            normalizedPath.Equals("systemone", StringComparison.Ordinal) ||
            normalizedPath.StartsWith("systemone/", StringComparison.Ordinal))
        {
            return true;
        }

        if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            if (normalizedPath.Equals("models", StringComparison.Ordinal) || normalizedPath.StartsWith("models/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string? apiPath) => (apiPath ?? string.Empty).Trim().Trim('/').ToLowerInvariant();

    private static string? ExtractConversationAnchor(JsonElement root)
    {
        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            var anchor = FindMessageAnchor(messages);
            if (!string.IsNullOrWhiteSpace(anchor))
            {
                return anchor;
            }
        }

        if (root.TryGetProperty("input", out var input))
        {
            if (input.ValueKind == JsonValueKind.String)
            {
                var text = input.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
            else if (input.ValueKind == JsonValueKind.Array)
            {
                var anchor = FindInputAnchor(input);
                if (!string.IsNullOrWhiteSpace(anchor))
                {
                    return anchor;
                }
            }
        }

        return null;
    }

    private static string? FindMessageAnchor(JsonElement messages)
    {
        JsonElement? fallback = null;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var role = TryGetString(message, "role");
            if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
            {
                var content = ExtractContentText(message);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return content;
                }
            }

            if (fallback is null && !string.Equals(role, "system", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase))
            {
                fallback = message;
            }
        }

        return fallback is { } item ? ExtractContentText(item) : null;
    }

    private static string? FindInputAnchor(JsonElement input)
    {
        JsonElement? firstTextFallback = null;

        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var role = TryGetString(item, "role");
            if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
            {
                var content = ExtractContentText(item);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return content;
                }
            }

            if (firstTextFallback is null && !string.Equals(role, "system", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase))
            {
                var text = ExtractContentText(item);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    firstTextFallback = item;
                }
            }
        }

        return firstTextFallback is { } candidate ? ExtractContentText(candidate) : null;
    }

    private static string? ExtractContentText(JsonElement message)
    {
        var builder = new StringBuilder();

        if (message.TryGetProperty("content", out var content))
        {
            AppendContent(builder, content);
        }

        if (builder.Length == 0 && message.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        {
            var value = text.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                builder.Append(value);
            }
        }

        if (builder.Length == 0)
        {
            return null;
        }

        const int maxLength = 128 * 1024;
        return builder.Length > maxLength ? builder.ToString(0, maxLength) : builder.ToString();
    }

    private static void AppendContent(StringBuilder builder, JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                builder.Append(content.GetString());
                break;

            case JsonValueKind.Array:
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(part.GetString());
                        continue;
                    }

                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(text.GetString());
                        continue;
                    }

                    var type = TryGetString(part, "type");
                    if (!string.IsNullOrEmpty(type))
                    {
                        // Keep modality markers (e.g. [image_url]) so different first turns do not collide.
                        builder.Append('[').Append(type).Append(']');
                    }
                }
                break;
        }
    }

    private static string NormalizeText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    private static string Clamp(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static bool TryGetNonEmptyString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                value = text.Trim();
                return true;
            }
        }

        return false;
    }

    private static string? TryGetString(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
    }
}
