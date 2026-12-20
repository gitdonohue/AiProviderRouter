using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginLogStoreTests
{
    [Fact]
    public void Entries_are_filtered_newest_first_and_persisted()
    {
        using var temp = new TempDirectory();
        var store = new PluginLogStore(temp.Path);
        store.Write("info", "plugin-a", "1.0.0", "req-1", "outgoing-request", "first");
        store.Write("warn", "plugin-b", "2.0.0", "req-2", "incoming-response", "second");
        store.Write("error", "plugin-a", "1.0.0", "req-3", "incoming-response-chunk", "third");

        var all = store.GetEntries();
        Assert.Equal(new[] { "third", "second", "first" }, all.Select(e => e.Message));
        Assert.Equal(new[] { "third", "first" }, store.GetEntries("plugin-a").Select(e => e.Message));
        Assert.Equal(new[] { "third" }, store.GetEntries("plugin-a", "error").Select(e => e.Message));
        Assert.True(File.Exists(store.LogFilePath));
        Assert.Equal(3, File.ReadAllLines(store.LogFilePath).Length);
        foreach (var line in File.ReadAllLines(store.LogFilePath))
        {
            Assert.NotNull(JsonSerializer.Deserialize<PluginLogEntry>(line, JsonDefaults.Compact));
        }

        var reloaded = new PluginLogStore(temp.Path);
        Assert.Equal(3, reloaded.GetEntries().Count);
        Assert.Equal("third", reloaded.GetEntries()[0].Message);
    }

    [Fact]
    public void Messages_are_sanitized_and_truncated_before_storage()
    {
        using var temp = new TempDirectory();
        var store = new PluginLogStore(temp.Path);
        var longMessage = new string('a', PluginLogStore.MaxMessageLength + 500);
        store.Write("INFO", "plugin-a", "1.0.0", "req", "hook", "line1\r\nline2\u0001\t" + longMessage);

        var entry = Assert.Single(store.GetEntries());
        Assert.Equal("info", entry.Level);
        Assert.Contains("line1\nline2\t", entry.Message);
        Assert.DoesNotContain('\u0001', entry.Message);
        Assert.Equal(PluginLogStore.MaxMessageLength, entry.Message.Length);
    }

    [Fact]
    public async Task Rate_limit_suppresses_excess_messages_and_reports_the_count_later()
    {
        using var temp = new TempDirectory();
        var store = new PluginLogStore(temp.Path);
        for (var i = 0; i < 130; i++)
        {
            store.Write("debug", "noisy", "1.0.0", "req", "hook", $"msg-{i}");
        }

        Assert.Equal(100, store.GetEntries("noisy", limit: 500).Count);
        Assert.Empty(store.GetEntries("other", limit: 500));

        await Task.Delay(1100);
        store.Write("debug", "noisy", "1.0.0", "req", "hook", "after-limit");
        var entries = store.GetEntries("noisy", limit: 500);
        Assert.Equal(101, entries.Count);
        Assert.Contains("30 earlier message(s) suppressed", entries[0].Message);
        Assert.EndsWith("after-limit", entries[0].Message);
    }

    [Fact]
    public void Oversized_log_file_is_rotated_and_clear_removes_every_part()
    {
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Path, "logs", "plugins");
        Directory.CreateDirectory(directory);
        var main = Path.Combine(directory, "plugin.log");
        File.WriteAllBytes(main, new byte[PluginLogStore.MaxLogFileBytes + 100]);
        File.WriteAllText(main + ".1", "older-1");
        File.WriteAllText(main + ".2", "older-2");

        var store = new PluginLogStore(temp.Path);
        store.Write("info", "plugin-a", "1.0.0", "req", "install", "fresh entry");

        Assert.True(File.Exists(main + ".1"));
        Assert.True(new FileInfo(main + ".1").Length > PluginLogStore.MaxLogFileBytes);
        Assert.Equal("older-1", File.ReadAllText(main + ".2"));
        Assert.True(new FileInfo(main).Length < 2048);
        Assert.Single(store.GetEntries());

        store.Clear();
        Assert.Empty(store.GetEntries());
        Assert.False(File.Exists(main));
        Assert.False(File.Exists(main + ".1"));
        Assert.False(File.Exists(main + ".2"));
    }

    [Fact]
    public void Corrupt_lines_do_not_prevent_loading_valid_entries()
    {
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Path, "logs", "plugins");
        Directory.CreateDirectory(directory);
        var main = Path.Combine(directory, "plugin.log");
        var entry = new PluginLogEntry
        {
            Level = "info",
            PluginId = "plugin-a",
            Message = "valid",
        };
        File.WriteAllText(
            main,
            JsonSerializer.Serialize(entry, JsonDefaults.Compact) + Environment.NewLine + "{torn json",
            Encoding.UTF8);

        var store = new PluginLogStore(temp.Path);
        var loaded = Assert.Single(store.GetEntries());
        Assert.Equal("valid", loaded.Message);
    }
}
