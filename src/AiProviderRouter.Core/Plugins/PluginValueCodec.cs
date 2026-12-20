using System.Text;
using AiProviderRouter.Core.Models;
using Wasmtime.Components;

namespace AiProviderRouter.Core.Plugins;

public sealed class PluginHeader
{
    public PluginHeader()
    {
    }

    public PluginHeader(string name, string value)
    {
        Name = name;
        Value = value;
    }

    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;

    public PluginHeader Clone() => new(Name, Value);
}

public sealed class PluginHttpMessage
{
    public int? Status { get; set; }
    public List<PluginHeader> Headers { get; set; } = new();
    public byte[]? Body { get; set; }

    public PluginHttpMessage Clone() => new()
    {
        Status = Status,
        Headers = Headers.Select(h => h.Clone()).ToList(),
        Body = Body?.ToArray(),
    };
}

public sealed class PluginHttpChange
{
    public int? Status { get; set; }
    public List<PluginHeader>? Headers { get; set; }
    public byte[]? Body { get; set; }
}

public sealed class PluginAnnotations
{
    public string? SessionId { get; set; }
    public string? SessionSource { get; set; }
    public bool? SessionInjected { get; set; }
    public bool? BodyModified { get; set; }
}

public sealed class PluginHookOutcome
{
    public PluginHttpChange? Change { get; init; }
    public PluginAnnotations Annotations { get; init; } = new();
}

/// <summary>Converts between host models and Wasmtime's dynamic WIT ComponentValue representation.</summary>
internal static class PluginValueCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static ComponentValue BuildRequestContext(RequestContext context) =>
        ComponentValue.Record(new[]
        {
            Field("request-id", ComponentValue.String(context.RequestId)),
            Field("provider-id", ComponentValue.String(context.ProviderId)),
            Field("method", ComponentValue.String(context.Method)),
            Field("path", ComponentValue.String(context.Path)),
            Field("hook", ComponentValue.Enum(context.Hook)),
        });

    public static ComponentValue BuildHttpMessage(PluginHttpMessage message) =>
        ComponentValue.Record(new[]
        {
            Field("status", Option(message.Status is { } status ? ComponentValue.U16(checked((ushort)status)) : null)),
            Field("headers", ComponentValue.List(message.Headers.Select(BuildHeader).ToList())),
            Field("body", message.Body is null ? ComponentValue.None() : ComponentValue.Some(BuildBody(message.Body))),
        });

    public static PluginHookOutcome ReadOutcome(ComponentValue value, PluginRuntimeLimits limits)
    {
        if (value.Kind != ComponentValueKind.Result)
        {
            throw new FormatException($"Expected a WIT result, got {value.Kind}.");
        }

        if (!value.IsOk)
        {
            var message = value.Payload is { Kind: ComponentValueKind.String } payload
                ? payload.AsString()
                : "the component returned an error without a message";
            throw new PluginResultError(string.IsNullOrWhiteSpace(message) ? "Plugin returned an error." : message);
        }

        if (value.Payload is null || value.Payload.Kind != ComponentValueKind.Record)
        {
            throw new FormatException("Expected the WIT outcome record as the ok value.");
        }

        var record = value.Payload;
        var change = ReadChangeOption(RequireField(record, "change"), "change", limits);
        var annotationsValue = RequireField(record, "annotations");
        if (annotationsValue.Kind != ComponentValueKind.Record)
        {
            throw new FormatException("Expected an annotations record.");
        }

        return new PluginHookOutcome
        {
            Change = change,
            Annotations = new PluginAnnotations
            {
                SessionId = ReadOptionalString(annotationsValue, "session-id"),
                SessionSource = ReadOptionalString(annotationsValue, "session-source"),
                SessionInjected = ReadOptionalBool(annotationsValue, "session-injected"),
                BodyModified = ReadOptionalBool(annotationsValue, "body-modified"),
            },
        };
    }

    public static (string Encoding, string Data) DescribeBody(byte[] bytes)
    {
        try
        {
            return ("utf-8", StrictUtf8.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            return ("base64", Convert.ToBase64String(bytes));
        }
    }

    public static IReadOnlyList<ProviderPreset> ReadProviderPresets(ComponentValue value, PluginRuntimeLimits limits)
    {
        if (value.Kind != ComponentValueKind.Result)
        {
            throw new FormatException($"Expected a WIT result from provider presets, got {value.Kind}.");
        }

        if (!value.IsOk)
        {
            var message = value.Payload is { Kind: ComponentValueKind.String } error
                ? error.AsString()
                : "the component returned an error without a message";
            throw new PluginResultError(string.IsNullOrWhiteSpace(message) ? "Provider plugin returned an error." : message);
        }

        if (value.Payload is null || value.Payload.Kind != ComponentValueKind.List)
        {
            throw new FormatException("Expected a list of provider presets as the ok value.");
        }

        var items = value.Payload.AsList();
        if (items.Count > 50)
        {
            throw new FormatException($"Provider plugin returned {items.Count} presets; the limit is 50.");
        }

        var presets = new List<ProviderPreset>(items.Count);
        foreach (var item in items)
        {
            if (item.Kind != ComponentValueKind.Record)
            {
                throw new FormatException("Provider preset entries must be records.");
            }

            var headersValue = RequireField(item, "default-headers");
            var headers = ReadHeaders(headersValue, Math.Min(limits.MaxHeaderCount, 32), limits.MaxHeaderBytes);
            presets.Add(new ProviderPreset(
                RequireString(item, "key"),
                RequireString(item, "name"),
                RequireString(item, "base-url"),
                RequireString(item, "description"))
            {
                ApiKeyHeader = RequireString(item, "api-key-header"),
                ApiKeyPrefix = RequireString(item, "api-key-prefix"),
                DefaultHeaders = headers.Select(header => new ProviderHeader(header.Name, header.Value)).ToList(),
            });
        }

        return presets;
    }

    public static byte[] DecodeBody(ComponentValue body, int maxBytes)
    {
        if (body.Kind != ComponentValueKind.Record)
        {
            throw new FormatException("Expected a body record.");
        }

        var encoding = RequireField(body, "encoding");
        if (encoding.Kind != ComponentValueKind.Enum)
        {
            throw new FormatException("Expected body encoding enum.");
        }

        var data = RequireField(body, "data");
        if (data.Kind != ComponentValueKind.String)
        {
            throw new FormatException("Expected body data string.");
        }

        var text = data.AsString();
        byte[] result;
        switch (encoding.AsEnum())
        {
            case "utf-8":
                result = Encoding.UTF8.GetBytes(text);
                break;
            case "base64":
                try
                {
                    result = Convert.FromBase64String(text);
                }
                catch (FormatException ex)
                {
                    throw new FormatException("Body uses base64 encoding but data is not valid base64.", ex);
                }
                break;
            default:
                throw new FormatException($"Unknown body encoding '{encoding.AsEnum()}'.");
        }

        if (result.Length > maxBytes)
        {
            throw new FormatException($"Plugin returned a {result.Length} byte body; the limit is {maxBytes} bytes.");
        }

        if (result.Length > 0 && maxBytes > 0)
        {
            // Materialize once more so the size check is against the final, validated array.
        }

        return result;
    }

    public static List<PluginHeader> ReadHeaders(ComponentValue value, int maxCount, int maxHeaderBytes)
    {
        if (value.Kind != ComponentValueKind.List)
        {
            throw new FormatException($"Expected a header list, got {value.Kind}.");
        }

        var items = value.AsList();
        if (items.Count > maxCount)
        {
            throw new FormatException($"Plugin returned {items.Count} headers; the limit is {maxCount}.");
        }

        var headers = new List<PluginHeader>(items.Count);
        long total = 0;
        foreach (var item in items)
        {
            if (item.Kind != ComponentValueKind.Record)
            {
                throw new FormatException("Header entries must be records.");
            }

            var name = RequireField(item, "name");
            var headerValue = RequireField(item, "value");
            if (name.Kind != ComponentValueKind.String || headerValue.Kind != ComponentValueKind.String)
            {
                throw new FormatException("Header name and value must be strings.");
            }

            var nameText = name.AsString();
            var valueText = headerValue.AsString();
            total += Encoding.UTF8.GetByteCount(nameText) + Encoding.UTF8.GetByteCount(valueText) + 4;
            if (total > maxHeaderBytes)
            {
                throw new FormatException($"Plugin returned headers larger than the {maxHeaderBytes} byte limit.");
            }

            headers.Add(new PluginHeader(nameText, valueText));
        }

        return headers;
    }

    private static PluginHttpChange? ReadChangeOption(ComponentValue value, string label, PluginRuntimeLimits limits)
    {
        if (value.Kind != ComponentValueKind.Option)
        {
            throw new FormatException($"Expected an option for '{label}'.");
        }

        if (!value.IsSome)
        {
            return null;
        }

        var payload = value.Payload;
        if (payload is null || payload.Kind != ComponentValueKind.Record)
        {
            throw new FormatException($"Expected a record inside '{label}'.");
        }

        var change = new PluginHttpChange();
        var status = RequireField(payload, "status");
        if (status.Kind != ComponentValueKind.Option)
        {
            throw new FormatException("Expected status to be an option.");
        }

        if (status.IsSome)
        {
            if (status.Payload is null || status.Payload.Kind != ComponentValueKind.U16)
            {
                throw new FormatException("Status must be a u16.");
            }

            change.Status = status.Payload.AsU16();
        }

        var headers = RequireField(payload, "headers");
        if (headers.Kind != ComponentValueKind.Option)
        {
            throw new FormatException("Expected headers to be an option.");
        }

        if (headers.IsSome)
        {
            if (headers.Payload is null)
            {
                throw new FormatException("Header option carried no value.");
            }

            change.Headers = ReadHeaders(headers.Payload, limits.MaxHeaderCount, limits.MaxHeaderBytes);
        }

        var body = RequireField(payload, "body");
        if (body.Kind != ComponentValueKind.Option)
        {
            throw new FormatException("Expected body to be an option.");
        }

        if (body.IsSome)
        {
            if (body.Payload is null)
            {
                throw new FormatException("Body option carried no value.");
            }

            change.Body = DecodeBody(body.Payload, limits.MaxBodyBytes);
        }

        return change;
    }

    private static string? ReadOptionalString(ComponentValue record, string name)
    {
        var value = RequireField(record, name);
        if (value.Kind != ComponentValueKind.Option)
        {
            throw new FormatException($"Expected option for annotation '{name}'.");
        }

        if (!value.IsSome)
        {
            return null;
        }

        if (value.Payload is null || value.Payload.Kind != ComponentValueKind.String)
        {
            throw new FormatException($"Annotation '{name}' must be a string.");
        }

        return value.Payload.AsString();
    }

    private static bool? ReadOptionalBool(ComponentValue record, string name)
    {
        var value = RequireField(record, name);
        if (value.Kind != ComponentValueKind.Option)
        {
            throw new FormatException($"Expected option for annotation '{name}'.");
        }

        if (!value.IsSome)
        {
            return null;
        }

        if (value.Payload is null || value.Payload.Kind != ComponentValueKind.Bool)
        {
            throw new FormatException($"Annotation '{name}' must be a bool.");
        }

        return value.Payload.AsBool();
    }

    private static ComponentValue BuildHeader(PluginHeader header) =>
        ComponentValue.Record(new[]
        {
            Field("name", ComponentValue.String(header.Name)),
            Field("value", ComponentValue.String(header.Value)),
        });

    private static ComponentValue BuildBody(byte[] bytes)
    {
        var (encoding, data) = DescribeBody(bytes);
        return ComponentValue.Record(new[]
        {
            Field("encoding", ComponentValue.Enum(encoding)),
            Field("data", ComponentValue.String(data)),
        });
    }

    private static ComponentValue Option(ComponentValue? value) =>
        value is null ? ComponentValue.None() : ComponentValue.Some(value);

    private static KeyValuePair<string, ComponentValue> Field(string name, ComponentValue value) =>
        new(name, value);

    private static string RequireString(ComponentValue record, string name)
    {
        var value = RequireField(record, name);
        if (value.Kind != ComponentValueKind.String)
        {
            throw new FormatException($"Expected field '{name}' to be a string.");
        }

        return value.AsString();
    }

    private static ComponentValue RequireField(ComponentValue record, string name)
    {
        foreach (var field in record.AsRecord())
        {
            if (field.Key == name)
            {
                return field.Value;
            }
        }

        throw new FormatException($"Record is missing field '{name}'.");
    }
}

internal sealed class PluginResultError : Exception
{
    public PluginResultError(string message)
        : base(message)
    {
    }
}
