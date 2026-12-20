using System.Text.Json;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Core.Configuration;

/// <summary>
/// Thread-safe settings store. Readers get a detached clone, so request handlers always see
/// a consistent snapshot even while the UI saves changes.
/// </summary>
public sealed class SettingsStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private RouterSettings _current;

    public SettingsStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        RouterPaths.EnsureDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "settings.json");
        _current = Load();
    }

    public string DataDirectory { get; }
    public string FilePath => _path;
    public string? LoadWarning { get; private set; }

    public event EventHandler? Changed;

    public RouterSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current.Clone();
            }
        }
    }

    public void Save(RouterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = PrepareForSave(settings);
        var json = JsonSerializer.Serialize(normalized, JsonDefaults.Indented);
        lock (_gate)
        {
            RouterPaths.WriteAllTextAtomic(_path, json);
            _current = normalized.Clone();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies a mutation to a clone and saves the result.</summary>
    public RouterSettings Update(Action<RouterSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var next = Current;
        mutate(next);
        Save(next);
        return Current;
    }

    public static RouterSettings PrepareForSave(RouterSettings settings)
    {
        var result = settings.Clone();
        result.SchemaVersion = RouterSettings.CurrentSchemaVersion;

        if (result.Port is < 1024 or > 65535)
        {
            throw new ArgumentException("Port must be between 1024 and 65535.", nameof(settings));
        }

        result.Providers ??= new List<ProviderProfile>();

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in result.Providers)
        {
            provider.Id = (provider.Id ?? string.Empty).Trim().ToLowerInvariant();
            provider.Name = (provider.Name ?? string.Empty).Trim();
            provider.Description = (provider.Description ?? string.Empty).Trim();
            provider.ProtectedApiKey ??= string.Empty;

            if (provider.Id.Length == 0 || provider.Id.Length > 64 || provider.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            {
                throw new ArgumentException($"Provider id '{provider.Id}' is invalid. Use lowercase letters, digits and dashes.", nameof(settings));
            }

            if (provider.Name.Length == 0)
            {
                throw new ArgumentException("Every provider needs a name.", nameof(settings));
            }

            if (!ids.Add(provider.Id))
            {
                throw new ArgumentException($"Duplicate provider id '{provider.Id}'.", nameof(settings));
            }

            if (!names.Add(provider.Name))
            {
                throw new ArgumentException($"A provider named '{provider.Name}' already exists.", nameof(settings));
            }

            try
            {
                provider.BaseUrl = ProviderUrlHelper.NormalizeBaseUrl(provider.BaseUrl);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException($"{provider.Name}: {ex.Message}", nameof(settings), ex);
            }

            provider.ApiKeyHeader = string.IsNullOrWhiteSpace(provider.ApiKeyHeader)
                ? "Authorization"
                : provider.ApiKeyHeader.Trim();
            if (provider.ApiKeyHeader.Length > 128 || !IsHeaderName(provider.ApiKeyHeader))
            {
                throw new ArgumentException($"{provider.Name}: API key header name '{provider.ApiKeyHeader}' is invalid.", nameof(settings));
            }

            provider.ApiKeyPrefix ??= string.Empty;
            if (provider.ApiKeyPrefix.Length > 64 || provider.ApiKeyPrefix.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            {
                throw new ArgumentException($"{provider.Name}: API key prefix must be a single line of at most 64 characters.", nameof(settings));
            }

            provider.DefaultHeaders ??= new List<ProviderHeader>();
            if (provider.DefaultHeaders.Count > 32)
            {
                throw new ArgumentException($"{provider.Name}: at most 32 default headers are allowed.", nameof(settings));
            }

            var normalizedHeaders = new List<ProviderHeader>(provider.DefaultHeaders.Count);
            foreach (var header in provider.DefaultHeaders)
            {
                var headerName = (header?.Name ?? string.Empty).Trim();
                var headerValue = header?.Value ?? string.Empty;
                if (!IsHeaderName(headerName))
                {
                    throw new ArgumentException($"{provider.Name}: default header name '{headerName}' is invalid.", nameof(settings));
                }

                if (headerName.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
                    headerName.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"{provider.Name}: default header '{headerName}' is controlled by the HTTP stack.", nameof(settings));
                }

                if (headerValue.Length > 8192 || headerValue.Any(c => c is '\r' or '\n' or '\0'))
                {
                    throw new ArgumentException($"{provider.Name}: default header '{headerName}' has an invalid value.", nameof(settings));
                }

                normalizedHeaders.Add(new ProviderHeader(headerName, headerValue));
            }

            provider.DefaultHeaders = normalizedHeaders;
        }

        if (result.Providers.Count == 0)
        {
            result.ActiveProviderId = string.Empty;
        }
        else if (result.FindProvider(result.ActiveProviderId) is null)
        {
            result.ActiveProviderId = result.Providers[0].Id;
        }
        else
        {
            result.ActiveProviderId = result.FindProvider(result.ActiveProviderId)!.Id;
        }

        // Normalization of the old User-Agent values now happens when the bundled Header injection
        // plugin consumes them during migration.

        return result;
    }

    private static bool IsHeaderName(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }

        foreach (var ch in name)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~'))
            {
                return false;
            }
        }

        return true;
    }

    private RouterSettings Load()
    {
        if (!File.Exists(_path))
        {
            var defaults = RouterSettings.CreateDefault();
            TryPersistInitial(defaults);
            return defaults;
        }

        try
        {
            var json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<RouterSettings>(json, JsonDefaults.Indented);
            if (loaded is null)
            {
                throw new JsonException("Settings file was empty.");
            }

            return SanitizeLoaded(loaded);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            LoadWarning = $"settings.json could not be read ({ex.Message}). Defaults were restored.";
            TryBackupCorruptFile();
            var defaults = RouterSettings.CreateDefault();
            TryPersistInitial(defaults);
            return defaults;
        }
    }

    private RouterSettings SanitizeLoaded(RouterSettings loaded)
    {
        loaded.Providers ??= new List<ProviderProfile>();

        try
        {
            var prepared = PrepareForSave(loaded);
            return prepared;
        }
        catch (ArgumentException ex)
        {
            LoadWarning = $"Some saved settings were invalid ({ex.Message}). Defaults were restored.";
            return RouterSettings.CreateDefault();
        }
    }

    private void TryPersistInitial(RouterSettings settings)
    {
        try
        {
            var normalized = PrepareForSave(settings);
            RouterPaths.WriteAllTextAtomic(_path, JsonSerializer.Serialize(normalized, JsonDefaults.Indented));
        }
        catch
        {
            // The app can still run with in-memory defaults if the data directory is read-only.
        }
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            var backup = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
            File.Copy(_path, backup, overwrite: true);
        }
        catch
        {
            // best effort
        }
    }
}
