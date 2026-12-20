using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PluginWorld.wit.Exports.aiproviderrouter.plugins.v0_1_0;
using PluginWorld.wit.Imports.aiproviderrouter.plugins.v0_1_0;
using Types = PluginWorld.wit.Imports.aiproviderrouter.plugins.v0_1_0.ITypesImports;

namespace PluginWorld.wit.Exports.aiproviderrouter.plugins.v0_1_0;

/// <summary>
/// First-party Header injection plugin, compiled to a WASI Preview 2 WebAssembly component with
/// componentize-dotnet. The router supplies a minimal WASI context (no preopened directories,
/// environment or arguments) plus the plugin configuration host import.
/// </summary>
public class TransformExportsImpl : ITransformExports
{
    private const string OverrideUserAgentKey = "override-user-agent";
    private const string UserAgentKey = "user-agent";
    private const string InjectStreamUsageKey = "inject-stream-usage";
    private const string DefaultUserAgent = "AiProviderRouter/1.0 (Visual Studio Copilot)";

    private static Types.Outcome EmptyOutcome() =>
        new(null, new Types.Annotations(null, null, null, null));

    public static Types.Outcome Transform(Types.RequestContext context, Types.HttpMessage message)
    {
        if (context.hook != Types.Hook.OUTGOING_REQUEST)
        {
            return EmptyOutcome();
        }

        var headers = message.headers is null
            ? new List<Types.Header>()
            : message.headers.Select(header => header).ToList();
        var headersChanged = ApplyUserAgent(headers);

        var bodyChanged = false;
        string? updatedBody = null;
        if (GetBool(InjectStreamUsageKey, fallback: true) &&
            NormalizePath(context.path) == "chat/completions" &&
            message.body is Types.Body body &&
            body.encoding == Types.BodyEncoding.UTF_8 &&
            !string.IsNullOrEmpty(body.data))
        {
            (bodyChanged, updatedBody) = ApplyStreamUsage(body.data);
        }

        if (!headersChanged && !bodyChanged)
        {
            return EmptyOutcome();
        }

        var change = new Types.HttpMessageChange(
            null,
            headersChanged ? headers : null,
            bodyChanged ? new Types.Body(Types.BodyEncoding.UTF_8, updatedBody ?? string.Empty) : null);

        IHostImports.Log(
            Types.Level.DEBUG,
            $"adjusted outgoing request ({DescribeChanges(headersChanged, bodyChanged)})");

        return new Types.Outcome(change, new Types.Annotations(null, null, null, null));
    }

    public static Types.Outcome Flush(Types.RequestContext context) => EmptyOutcome();

    private static bool ApplyUserAgent(List<Types.Header> headers)
    {
        var overrideUserAgent = GetBool(OverrideUserAgentKey, fallback: true);
        var configured = (GetString(UserAgentKey, DefaultUserAgent) ?? DefaultUserAgent).Trim();
        if (overrideUserAgent && configured.Length == 0)
        {
            throw new PluginWorld.WitException("User-Agent value must not be empty when Override User-Agent is enabled.", 0);
        }

        if (configured.Length > 200 || configured.Any(c => c is '\r' or '\n'))
        {
            throw new PluginWorld.WitException("User-Agent value must be a single line of at most 200 characters.", 0);
        }

        var existing = headers
            .Where(header => header.name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var hasClientUserAgent = existing.Any(header => !string.IsNullOrWhiteSpace(header.value));

        string? desired;
        if (overrideUserAgent)
        {
            desired = configured;
        }
        else if (hasClientUserAgent)
        {
            // Keep the client's header verbatim.
            return false;
        }
        else
        {
            desired = configured;
        }

        if (desired.Length == 0)
        {
            return false;
        }

        if (existing.Count == 1 && existing[0].value == desired)
        {
            return false;
        }

        headers.RemoveAll(header => header.name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase));
        headers.Add(new Types.Header("User-Agent", desired));
        return true;
    }

    private static (bool Changed, string? Body) ApplyStreamUsage(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return (false, null);
        }

        if (root is null)
        {
            return (false, null);
        }

        if (root["stream"] is not JsonValue streamValue ||
            !streamValue.TryGetValue<bool>(out var stream) ||
            !stream)
        {
            return (false, null);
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
                return (false, null);
            }

            options["include_usage"] = true;
        }
        else
        {
            return (false, null);
        }

        try
        {
            return (true, root.ToJsonString());
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return (false, null);
        }
    }

    private static string NormalizePath(string? path) =>
        (path ?? string.Empty).Trim().Trim('/').ToLowerInvariant();

    private static string? GetString(string key, string fallback)
    {
        var value = IConfigImports.Get(key);
        return value ?? fallback;
    }

    private static bool GetBool(string key, bool fallback)
    {
        var value = IConfigImports.Get(key);
        return bool.TryParse(value?.Trim(), out var parsed) ? parsed : fallback;
    }

    private static string DescribeChanges(bool headers, bool body)
    {
        if (headers && body) return "user-agent, stream usage";
        return headers ? "user-agent" : "stream usage";
    }
}
