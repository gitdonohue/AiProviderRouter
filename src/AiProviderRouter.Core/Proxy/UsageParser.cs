using System.Text.Json;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Proxy;

/// <summary>
/// Best-effort extraction of token usage and Responses API ids from OpenAI Chat Completions,
/// OpenAI Responses (including SSE events) and Anthropic-style usage objects.
/// </summary>
public sealed class UsageAccumulator
{
    public int PromptTokens { get; private set; }
    public int CompletionTokens { get; private set; }
    public int TotalTokens { get; private set; }
    public int CachedTokens { get; private set; }
    public string? ResponseId { get; private set; }

    public void Consume(string data)
    {
        if (string.IsNullOrWhiteSpace(data) || data.Trim() == "[DONE]")
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            Consume(document.RootElement);
        }
        catch (JsonException)
        {
            // Partial / non-JSON events are ignored; forwarding is unaffected.
        }
    }

    public void Consume(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(response, "id", out var responseId) && responseId.Length > 0)
            {
                ResponseId = responseId;
            }

            if (response.TryGetProperty("usage", out var nestedUsage) && nestedUsage.ValueKind == JsonValueKind.Object)
            {
                ReadUsage(nestedUsage);
            }
        }

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            ReadUsage(usage);
        }

        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
        {
            if (message.TryGetProperty("usage", out var messageUsage) && messageUsage.ValueKind == JsonValueKind.Object)
            {
                ReadUsage(messageUsage);
            }
        }

        if (ResponseId is null && TryGetString(root, "id", out var id) && id.StartsWith("resp_", StringComparison.Ordinal))
        {
            ResponseId = id;
        }
    }

    public void ApplyTo(RequestRecord record)
    {
        record.PromptTokens = PromptTokens;
        record.CompletionTokens = CompletionTokens;
        record.TotalTokens = Math.Max(TotalTokens, PromptTokens + CompletionTokens);
        record.CachedTokens = CachedTokens;
    }

    private void ReadUsage(JsonElement usage)
    {
        var prompt = GetInt(usage, "prompt_tokens") ?? GetInt(usage, "input_tokens") ?? 0;
        var completion = GetInt(usage, "completion_tokens") ?? GetInt(usage, "output_tokens") ?? 0;
        var total = GetInt(usage, "total_tokens") ?? 0;
        var cached = 0;

        if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) && promptDetails.ValueKind == JsonValueKind.Object)
        {
            cached = GetInt(promptDetails, "cached_tokens") ?? 0;
        }

        if (cached == 0 && usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object)
        {
            cached = GetInt(inputDetails, "cached_tokens") ?? 0;
        }

        if (cached == 0)
        {
            cached = GetInt(usage, "cache_read_input_tokens") ?? 0;
        }

        // Streaming providers may send cumulative or partial usage; keep the largest values.
        if (prompt > PromptTokens) PromptTokens = prompt;
        if (completion > CompletionTokens) CompletionTokens = completion;
        if (total > TotalTokens) TotalTokens = total;
        if (cached > CachedTokens) CachedTokens = cached;
    }

    private static int? GetInt(JsonElement parent, string name)
    {
        if (parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) && value >= 0)
        {
            return value;
        }

        return null;
    }

    private static bool TryGetString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (parent.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            return value.Length > 0;
        }

        return false;
    }
}

public static class UsageParser
{
    /// <summary>Extracts usage from a buffered (non-SSE) JSON response body.</summary>
    public static string? ApplyJson(byte[] body, RequestRecord record)
    {
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var accumulator = new UsageAccumulator();
            accumulator.Consume(document.RootElement);
            accumulator.ApplyTo(record);
            return accumulator.ResponseId;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
