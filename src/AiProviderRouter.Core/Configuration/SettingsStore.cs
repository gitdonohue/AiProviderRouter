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

        if (result.Providers is null || result.Providers.Count == 0)
        {
            throw new ArgumentException("At least one provider is required.", nameof(settings));
        }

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
        }

        var builtIn = result.Providers.FirstOrDefault(p => p.Id == RouterSettings.BuiltInOpenCodeGoId);
        if (builtIn is null)
        {
            throw new ArgumentException("The built-in OpenCode Go provider cannot be removed.", nameof(settings));
        }

        builtIn.IsBuiltIn = true;
        if (string.IsNullOrWhiteSpace(builtIn.BaseUrl))
        {
            builtIn.BaseUrl = RouterSettings.BuiltInOpenCodeGoBaseUrl;
        }

        if (result.FindProvider(result.ActiveProviderId) is null)
        {
            result.ActiveProviderId = result.Providers[0].Id;
        }
        else
        {
            result.ActiveProviderId = result.FindProvider(result.ActiveProviderId)!.Id;
        }

        if (string.IsNullOrWhiteSpace(result.UserAgent))
        {
            result.UserAgent = RouterSettings.DefaultUserAgent;
        }
        else
        {
            result.UserAgent = result.UserAgent.Trim();
            if (result.UserAgent.Length > 200 || result.UserAgent.Any(c => c is '\r' or '\n'))
            {
                throw new ArgumentException("User-Agent must be a single line of at most 200 characters.", nameof(settings));
            }
        }

        return result;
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

        var builtIn = loaded.Providers.FirstOrDefault(p => string.Equals(p.Id, RouterSettings.BuiltInOpenCodeGoId, StringComparison.OrdinalIgnoreCase));
        if (builtIn is null)
        {
            loaded.Providers.Insert(0, RouterSettings.CreateDefault().Providers[0]);
        }
        else
        {
            builtIn.IsBuiltIn = true;
            if (string.IsNullOrWhiteSpace(builtIn.BaseUrl))
            {
                builtIn.BaseUrl = RouterSettings.BuiltInOpenCodeGoBaseUrl;
            }
        }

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
