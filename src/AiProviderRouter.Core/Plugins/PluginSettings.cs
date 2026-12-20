namespace AiProviderRouter.Core.Plugins;

/// <summary>Validation and merging of manifest-declared per-plugin configuration values.</summary>
public static class PluginSettings
{
    public static Dictionary<string, string> Merge(
        PluginManifest manifest,
        IReadOnlyDictionary<string, string>? existing = null,
        IReadOnlyDictionary<string, string>? overrides = null,
        bool rejectUnknown = false)
    {
        var manifestKeys = manifest.Settings.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rejectUnknown)
        {
            foreach (var key in (overrides ?? new Dictionary<string, string>()).Keys.Concat((existing ?? new Dictionary<string, string>()).Keys))
            {
                if (!manifestKeys.Contains(key))
                {
                    throw new PluginSettingsException($"Unknown setting '{key}' for plugin '{manifest.Id}'.");
                }
            }
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in manifest.Settings)
        {
            string? raw = null;
            if (TryGet(overrides, definition.Key, out var overrideValue))
            {
                raw = overrideValue;
            }
            else if (TryGet(existing, definition.Key, out var existingValue))
            {
                raw = existingValue;
            }

            raw ??= definition.DefaultValue;
            result[definition.Key] = NormalizeAndValidate(definition, raw);
        }

        foreach (var definition in manifest.Settings)
        {
            if (!definition.Required || !IsVisible(definition, result))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(result[definition.Key]))
            {
                throw new PluginSettingsException($"'{definition.Label}' is required.");
            }
        }

        return result;
    }

    public static bool IsVisible(PluginSettingDefinition definition, IReadOnlyDictionary<string, string> values)
    {
        if (!TryParseVisibility(definition, out var key, out var expected))
        {
            return true;
        }

        return values.TryGetValue(key, out var raw) &&
               bool.TryParse(raw, out var actual) &&
               actual == expected;
    }

    public static bool TryParseVisibility(PluginSettingDefinition definition, out string key, out bool expected)
    {
        key = string.Empty;
        expected = false;
        var rule = (definition.VisibleWhen ?? string.Empty).Trim();
        if (rule.Length == 0)
        {
            return false;
        }

        var separator = rule.IndexOf('=');
        if (separator <= 0)
        {
            return false;
        }

        key = rule[..separator].Trim();
        return bool.TryParse(rule[(separator + 1)..].Trim(), out expected);
    }

    private static bool TryGet(IReadOnlyDictionary<string, string>? source, string key, out string value)
    {
        value = string.Empty;
        if (source is null)
        {
            return false;
        }

        foreach (var pair in source)
        {
            if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeAndValidate(PluginSettingDefinition definition, string? raw)
    {
        var value = raw ?? string.Empty;
        if (definition.Type.Equals("bool", StringComparison.OrdinalIgnoreCase))
        {
            if (!bool.TryParse(value.Trim(), out var parsed))
            {
                throw new PluginSettingsException($"'{definition.Label}' must be true or false.");
            }

            return parsed ? "true" : "false";
        }

        if (value.Any(c => c is '\r' or '\n' or '\0') || value.Any(char.IsControl))
        {
            throw new PluginSettingsException($"'{definition.Label}' must be a single line without control characters.");
        }

        var maxLength = definition.MaxLength > 0 ? definition.MaxLength : 200;
        if (value.Length > maxLength)
        {
            throw new PluginSettingsException($"'{definition.Label}' must be at most {maxLength} characters.");
        }

        return value;
    }
}
