using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiProviderRouter.Core.Configuration;

/// <summary>Shared System.Text.Json settings so every on-disk file uses the same conventions.</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Indented = Create(writeIndented: true);
    public static readonly JsonSerializerOptions Compact = Create(writeIndented: false);

    private static JsonSerializerOptions Create(bool writeIndented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = writeIndented,
        Converters = { new JsonStringEnumConverter() },
    };
}
