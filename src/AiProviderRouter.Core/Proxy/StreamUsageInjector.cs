using System.Text;
using System.Text.Json.Nodes;

namespace AiProviderRouter.Core.Proxy;

/// <summary>
/// Optionally asks OpenAI-compatible chat completion streams to include a final usage chunk
/// by adding stream_options.include_usage=true. Existing stream_options are preserved and an
/// explicit include_usage value chosen by the caller is never overridden.
/// </summary>
public static class StreamUsageInjector
{
    public static byte[] ApplyIfNeeded(byte[] bodyBytes, string apiPath, bool enabled, out bool modified)
    {
        modified = false;

        if (!enabled || bodyBytes.Length == 0)
        {
            return bodyBytes;
        }

        if (!apiPath.Trim().Trim('/').Equals("chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return bodyBytes;
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(bodyBytes)) as JsonObject;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            return bodyBytes;
        }

        if (root is null)
        {
            return bodyBytes;
        }

        if (root["stream"] is not JsonValue streamValue || !streamValue.TryGetValue<bool>(out var isStream) || !isStream)
        {
            return bodyBytes;
        }

        var streamOptions = root["stream_options"];
        if (streamOptions is null)
        {
            root["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        else if (streamOptions is JsonObject options)
        {
            if (options.ContainsKey("include_usage"))
            {
                return bodyBytes;
            }

            options["include_usage"] = true;
        }
        else
        {
            return bodyBytes;
        }

        try
        {
            var updated = Encoding.UTF8.GetBytes(root.ToJsonString());
            modified = true;
            return updated;
        }
        catch (Exception)
        {
            modified = false;
            return bodyBytes;
        }
    }
}
