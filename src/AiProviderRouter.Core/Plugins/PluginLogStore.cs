using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;

namespace AiProviderRouter.Core.Plugins;

/// <summary>
/// Bounded, rate-limited plugin log store. Entries are kept in memory for Developer mode and
/// appended as JSONL under logs/plugins/plugin.log with simple size-based rotation.
/// </summary>
public sealed class PluginLogStore
{
    public const int MaxEntries = 2000;
    public const int DefaultSnapshotLimit = 500;
    public const int MaxMessageLength = 2000;
    public const long MaxLogFileBytes = 2 * 1024 * 1024;
    public const int MaxRotatedFiles = 2;
    private const int MaxMessagesPerSecond = 100;

    private sealed class RateWindow
    {
        public Queue<long> Timestamps { get; } = new();
        public int Suppressed { get; set; }
    }

    private readonly object _gate = new();
    private readonly LinkedList<PluginLogEntry> _entries = new();
    private readonly Dictionary<string, RateWindow> _rates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _logDirectory;
    private readonly string _logPath;
    private long _fileBytes;
    private long _version;

    public PluginLogStore(string dataDirectory)
    {
        _logDirectory = Path.Combine(dataDirectory, "logs", "plugins");
        _logPath = Path.Combine(_logDirectory, "plugin.log");
        LoadExisting();
    }

    public string LogDirectory => _logDirectory;
    public string LogFilePath => _logPath;

    public long Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    public event EventHandler? Changed;

    public void Write(string level, string pluginId, string pluginVersion, string requestId, string hook, string message)
    {
        var normalizedLevel = NormalizeLevel(level);
        var normalizedMessage = SanitizeMessage(message);
        var entry = new PluginLogEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Level = normalizedLevel,
            PluginId = Truncate((pluginId ?? string.Empty).Trim(), 64),
            PluginVersion = Truncate((pluginVersion ?? string.Empty).Trim(), 64),
            RequestId = Truncate((requestId ?? string.Empty).Trim(), 64),
            Hook = Truncate((hook ?? string.Empty).Trim(), 64),
            Message = normalizedMessage,
        };

        var changed = false;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (!_rates.TryGetValue(entry.PluginId, out var rate))
            {
                rate = new RateWindow();
                _rates[entry.PluginId] = rate;
            }

            while (rate.Timestamps.Count > 0 && now - rate.Timestamps.Peek() >= 1000)
            {
                rate.Timestamps.Dequeue();
            }

            if (rate.Timestamps.Count >= MaxMessagesPerSecond)
            {
                rate.Suppressed++;
                return;
            }

            if (rate.Suppressed > 0)
            {
                entry.Message = Truncate(
                    $"[{rate.Suppressed} earlier message(s) suppressed by the log rate limit] {entry.Message}",
                    MaxMessageLength);
                rate.Suppressed = 0;
            }

            rate.Timestamps.Enqueue(now);
            _entries.AddFirst(entry);
            while (_entries.Count > MaxEntries)
            {
                _entries.RemoveLast();
            }

            _version++;
            changed = true;
            AppendToDiskLocked(entry);
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public IReadOnlyList<PluginLogEntry> GetEntries(string? pluginId = null, string? level = null, int limit = DefaultSnapshotLimit)
    {
        limit = Math.Clamp(limit, 1, MaxEntries);
        lock (_gate)
        {
            var result = new List<PluginLogEntry>(Math.Min(limit, _entries.Count));
            foreach (var entry in _entries)
            {
                if (!string.IsNullOrEmpty(pluginId) && !entry.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(level) && !entry.Level.Equals(level, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(entry);
                if (result.Count >= limit)
                {
                    break;
                }
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _rates.Clear();
            _version++;
            try
            {
                if (File.Exists(_logPath))
                {
                    File.Delete(_logPath);
                }

                for (var i = 1; i <= MaxRotatedFiles; i++)
                {
                    var rotated = RotatedPath(i);
                    if (File.Exists(rotated))
                    {
                        File.Delete(rotated);
                    }
                }

                _fileBytes = 0;
            }
            catch
            {
                // Clearing logs is best effort; in-memory entries are already gone.
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void LoadExisting()
    {
        try
        {
            if (!File.Exists(_logPath))
            {
                return;
            }

            var info = new FileInfo(_logPath);
            _fileBytes = info.Length;
            if (info.Length > MaxLogFileBytes)
            {
                return;
            }

            var lines = File.ReadAllLines(_logPath, Encoding.UTF8);
            for (var i = lines.Length - 1; i >= 0 && _entries.Count < MaxEntries; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                try
                {
                    var entry = JsonSerializer.Deserialize<PluginLogEntry>(lines[i], JsonDefaults.Compact);
                    if (entry is not null)
                    {
                        _entries.AddLast(entry);
                    }
                }
                catch (JsonException)
                {
                    // Ignore a torn final line from a previous crash.
                }
            }
        }
        catch
        {
            // Plugin logs never prevent startup.
        }
    }

    private void AppendToDiskLocked(PluginLogEntry entry)
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var line = JsonSerializer.Serialize(entry, JsonDefaults.Compact) + Environment.NewLine;
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (_fileBytes > 0 && _fileBytes + lineBytes > MaxLogFileBytes)
            {
                RotateLocked();
            }

            File.AppendAllText(_logPath, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _fileBytes += lineBytes;
        }
        catch
        {
            // Disk full, read-only data directories or locked files must not affect requests.
        }
    }

    private void RotateLocked()
    {
        try
        {
            var oldest = RotatedPath(MaxRotatedFiles);
            if (File.Exists(oldest))
            {
                File.Delete(oldest);
            }

            for (var i = MaxRotatedFiles - 1; i >= 1; i--)
            {
                var source = RotatedPath(i);
                if (File.Exists(source))
                {
                    File.Move(source, RotatedPath(i + 1), overwrite: true);
                }
            }

            if (File.Exists(_logPath))
            {
                File.Move(_logPath, RotatedPath(1), overwrite: true);
            }

            _fileBytes = 0;
        }
        catch
        {
            // If rotation fails, keep appending until it succeeds on a later write.
        }
    }

    private string RotatedPath(int index) => $"{_logPath}.{index}";

    private static string NormalizeLevel(string? level) => (level ?? "info").Trim().ToLowerInvariant() switch
    {
        "debug" => "debug",
        "info" => "info",
        "warn" or "warning" => "warn",
        "error" => "error",
        _ => "info",
    };

    private static string SanitizeMessage(string? message)
    {
        var text = (message ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new StringBuilder(Math.Min(text.Length, MaxMessageLength));
        foreach (var ch in text)
        {
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return Truncate(builder.ToString(), MaxMessageLength);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
