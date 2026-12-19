using System.Text.Json.Nodes;
using AiProviderRouter.Core.Integration;

namespace AiProviderRouter.Tests;

public class VsConfigIntegrationTests
{
    private const string GoBase = "https://opencode.ai/inference/go/openai/v1";

    private static string SampleConfig() => """
    [
      {
        "SchemaVersion": 5,
        "Name": "openai-compatible",
        "ReferenceId": "ref-1",
        "UserConfigurationId": "OpenCodeGo",
        "IsApiKeyAvailable": true,
        "Models": [
          {
            "Id": "deepseek-v4.1-flash",
            "DisplayName": "deepseek-v4.1-flash",
            "IsToolCallingEnabled": true,
            "IsVisionEnabled": false,
            "MaxInputTokens": 1000000,
            "MaxOutputTokens": 8192,
            "ProviderName": "openai-compatible",
            "IsCustom": false,
            "IsSelected": true,
            "CustomURL": "https://opencode.ai/inference/go/openai/v1",
            "WireApi": "Completions"
          },
          {
            "Id": "glm-5.3",
            "DisplayName": "glm-5.3",
            "IsToolCallingEnabled": true,
            "IsVisionEnabled": false,
            "MaxInputTokens": 1000000,
            "MaxOutputTokens": 8192,
            "ProviderName": "openai-compatible",
            "IsCustom": false,
            "IsSelected": true,
            "CustomURL": "https://opencode.ai/inference/go/openai/v1",
            "WireApi": "Completions"
          }
        ],
        "Endpoint": 11,
        "IsEnabled": true,
        "CustomURL": "https://opencode.ai/inference/go/openai/v1"
      },
      {
        "SchemaVersion": 5,
        "Name": "ollama",
        "UserConfigurationId": "LocalOllama",
        "Models": [
          {
            "Id": "qwen3-coder",
            "CustomURL": "http://127.0.0.1:11434/v1",
            "WireApi": "Completions"
          }
        ],
        "CustomURL": "http://127.0.0.1:11434/v1"
      }
    ]
    """;

    [Fact]
    public void Inspect_reports_opencode_entries_and_unrelated_providers()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "vs", "ConfiguredBringYourOwnModel_v2.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, SampleConfig());
        var service = new VsConfigIntegrationService(Path.Combine(temp.Path, "data"), configPath);

        var status = service.Inspect(8787);

        Assert.True(status.ConfigExists);
        Assert.Null(status.ParseError);
        Assert.True(status.HasOpenCodeGoEntries);
        var entry = Assert.Single(status.Entries);
        Assert.Equal("OpenCodeGo", entry.Label);
        Assert.Equal("OpenCodeGo", entry.UserConfigurationId);
        Assert.Equal(2, entry.ModelCount);
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", entry.EntryCustomUrl);
        Assert.False(entry.IsFullyRoutedToRouterPort);

        // The Ollama entry is a separate local provider and must not be counted as an OpenCode Go route.
        Assert.Equal(2, status.ModelCount);
        Assert.Equal(0, status.RoutedModelCount);
        Assert.False(status.IsFullyRouted);
        Assert.False(status.HasBackup);
    }

    [Fact]
    public void Apply_backs_up_repoints_only_opencode_urls_and_restore_reverts()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "vs-config.json");
        File.WriteAllText(configPath, SampleConfig());
        var originalText = File.ReadAllText(configPath);
        var service = new VsConfigIntegrationService(Path.Combine(temp.Path, "data"), configPath);

        var before = service.Inspect(8787);
        Assert.True(before.ConfigExists);
        Assert.Null(before.ParseError);
        Assert.True(before.HasOpenCodeGoEntries);
        Assert.Single(before.Entries);
        Assert.Equal(2, before.ModelCount);
        Assert.Equal(0, before.RoutedModelCount);
        Assert.False(before.IsFullyRouted);

        var applied = service.Apply(8787);

        Assert.True(applied.Success, applied.Message);
        Assert.Equal(3, applied.UrlsUpdated);
        Assert.Equal("http://127.0.0.1:8787/v1", applied.LocalBaseUrl);
        Assert.NotNull(applied.BackupPath);
        Assert.True(File.Exists(applied.BackupPath!));
        Assert.Equal(originalText, File.ReadAllText(applied.BackupPath!));

        var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsArray();
        var goEntry = root[0]!.AsObject();
        Assert.Equal("http://127.0.0.1:8787/v1", goEntry["CustomURL"]!.GetValue<string>());
        foreach (var model in goEntry["Models"]!.AsArray())
        {
            Assert.Equal("http://127.0.0.1:8787/v1", model!["CustomURL"]!.GetValue<string>());
            Assert.Equal("Completions", model["WireApi"]!.GetValue<string>());
        }

        // Unrelated local provider is untouched.
        Assert.Equal("http://127.0.0.1:11434/v1", root[1]!["CustomURL"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:11434/v1", root[1]!["Models"]![0]!["CustomURL"]!.GetValue<string>());

        var after = service.Inspect(8787);
        Assert.True(after.IsFullyRouted);
        Assert.False(after.IsPartiallyRouted);
        Assert.Equal(2, after.RoutedToRouterPortModelCount);
        Assert.True(after.HasBackup);

        // Idempotent second apply.
        var again = service.Apply(8787);
        Assert.True(again.Success);
        Assert.True(again.AlreadyPointing);
        Assert.Equal(0, again.UrlsUpdated);

        // Port change repoints local URLs and keeps the original upstream URL for restore.
        var moved = service.Apply(9000);
        Assert.True(moved.Success, moved.Message);
        Assert.Equal(3, moved.UrlsUpdated);
        var movedStatus = service.Inspect(9000);
        Assert.True(movedStatus.IsFullyRouted);
        Assert.False(service.Inspect(8787).IsFullyRouted);
        Assert.True(service.Inspect(8787).IsPartiallyRouted);

        var restored = service.Restore();
        Assert.True(restored.Success, restored.Message);
        Assert.Equal(3, restored.UrlsUpdated);

        var restoredRoot = JsonNode.Parse(File.ReadAllText(configPath))!.AsArray();
        Assert.Equal(GoBase, restoredRoot[0]!["CustomURL"]!.GetValue<string>());
        foreach (var model in restoredRoot[0]!["Models"]!.AsArray())
        {
            Assert.Equal(GoBase, model!["CustomURL"]!.GetValue<string>());
        }

        Assert.Equal("http://127.0.0.1:11434/v1", restoredRoot[1]!["CustomURL"]!.GetValue<string>());
        Assert.False(service.Inspect(8787).HasBackup);
        Assert.Equal(0, service.Inspect(8787).RoutedModelCount);
    }

    [Fact]
    public void Apply_without_opencode_entry_reports_failure_and_leaves_file_alone()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "vs-config.json");
        File.WriteAllText(configPath, """[{"SchemaVersion":5,"Name":"ollama","UserConfigurationId":"Local","Models":[],"CustomURL":"http://127.0.0.1:11434/v1"}]""");
        var original = File.ReadAllText(configPath);
        var service = new VsConfigIntegrationService(Path.Combine(temp.Path, "data"), configPath);

        var result = service.Apply(8787);

        Assert.False(result.Success);
        Assert.Contains("No OpenCode Go", result.Message);
        Assert.Equal(original, File.ReadAllText(configPath));
    }

    [Fact]
    public void Missing_and_malformed_configs_are_reported_cleanly()
    {
        using var temp = new TempDirectory();
        var missingPath = Path.Combine(temp.Path, "missing.json");
        var missingService = new VsConfigIntegrationService(Path.Combine(temp.Path, "data1"), missingPath);
        var missingStatus = missingService.Inspect(8787);
        Assert.False(missingStatus.ConfigExists);
        Assert.False(missingService.Apply(8787).Success);
        Assert.False(missingService.Restore().Success);

        var badPath = Path.Combine(temp.Path, "bad.json");
        File.WriteAllText(badPath, "{ this is not json");
        var badService = new VsConfigIntegrationService(Path.Combine(temp.Path, "data2"), badPath);
        var badStatus = badService.Inspect(8787);
        Assert.True(badStatus.ConfigExists);
        Assert.NotNull(badStatus.ParseError);
        Assert.False(badService.Apply(8787).Success);
    }

    [Fact]
    public void Restore_uses_original_url_when_opencode_url_has_different_gateway_variant()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "vs-config.json");
        var original = "https://opencode.ai/zen/go/v1";
        File.WriteAllText(configPath, $$"""
        [
          {
            "UserConfigurationId": "OpenCodeGo",
            "Models": [
              { "Id": "glm-5.3", "CustomURL": "{{original}}" }
            ],
            "CustomURL": "{{original}}"
          }
        ]
        """);
        var service = new VsConfigIntegrationService(Path.Combine(temp.Path, "data"), configPath);

        var applied = service.Apply(8888);
        Assert.True(applied.Success, applied.Message);
        Assert.Equal(2, applied.UrlsUpdated);
        Assert.True(service.Restore().Success);

        var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsArray();
        Assert.Equal(original, root[0]!["CustomURL"]!.GetValue<string>());
        Assert.Equal(original, root[0]!["Models"]![0]!["CustomURL"]!.GetValue<string>());
    }
}
