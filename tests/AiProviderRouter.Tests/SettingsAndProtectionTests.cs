using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;

namespace AiProviderRouter.Tests;

public class SettingsAndProtectionTests
{
    [Fact]
    public void Defaults_contain_opencode_go_as_a_regular_provider()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        var settings = store.Current;

        Assert.Equal(8787, settings.Port);
        Assert.Equal("opencode-go", settings.ActiveProviderId);
        var provider = settings.GetActiveProvider();
        Assert.NotNull(provider);
        Assert.Equal("opencode-go", provider!.Id);
        Assert.Equal("OpenCode Go", provider.Name);
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", provider.BaseUrl);
        Assert.Null(settings.LegacyInjectSessionHeader);
        Assert.Null(settings.LegacyOverrideUserAgent);
        Assert.Null(settings.LegacyUserAgent);
        Assert.Null(settings.LegacyInjectStreamUsageOption);
        Assert.False(settings.DeveloperMode);
        Assert.False(settings.AutoUpdatePlugins);
        Assert.True(File.Exists(store.FilePath));
    }

    [Fact]
    public void Automatic_plugin_updates_setting_roundtrips()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        Assert.False(store.Current.AutoUpdatePlugins);

        store.Update(settings => settings.AutoUpdatePlugins = true);
        Assert.True(store.Current.AutoUpdatePlugins);
        Assert.True(new SettingsStore(temp.Path).Current.AutoUpdatePlugins);

        var clone = store.Current;
        clone.AutoUpdatePlugins = false;
        Assert.True(store.Current.AutoUpdatePlugins);
    }

    [Fact]
    public void OpenCode_go_can_be_removed_and_empty_provider_lists_roundtrip()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);

        store.Update(s =>
        {
            s.Providers.Clear();
            s.ActiveProviderId = RouterSettings.OpenCodeGoProviderId;
        });

        var loaded = new SettingsStore(temp.Path).Current;
        Assert.Empty(loaded.Providers);
        Assert.Equal(string.Empty, loaded.ActiveProviderId);
        Assert.Null(loaded.GetActiveProvider());

        // Adding another provider while ActiveProviderId still names the removed one selects the new provider.
        store.Update(s =>
        {
            s.Providers.Add(new ProviderProfile { Id = "openrouter", Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1" });
        });
        Assert.Equal("openrouter", new SettingsStore(temp.Path).Current.ActiveProviderId);

        // Re-adding OpenCode Go works like any provider, and removing it leaves the other provider active.
        store.Update(s =>
        {
            s.Providers.Add(new ProviderProfile { Id = RouterSettings.OpenCodeGoProviderId, Name = "OpenCode Go", BaseUrl = RouterSettings.OpenCodeGoBaseUrl });
            s.ActiveProviderId = RouterSettings.OpenCodeGoProviderId;
        });
        store.Update(s =>
        {
            s.Providers.RemoveAll(p => p.Id == RouterSettings.OpenCodeGoProviderId);
            s.ActiveProviderId = s.Providers.FirstOrDefault()?.Id ?? string.Empty;
        });

        var afterDelete = store.Current;
        var remaining = Assert.Single(afterDelete.Providers);
        Assert.Equal("openrouter", remaining.Id);
        Assert.Equal("openrouter", afterDelete.ActiveProviderId);
    }

    [Fact]
    public void Save_roundtrips_and_readers_get_detached_clones()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        var edited = store.Current;
        edited.Port = 9111;
        edited.DeveloperMode = true;
        edited.Providers[0].BaseUrl = "https://opencode.ai/inference/go/";
        edited.Providers.Add(new ProviderProfile
        {
            Id = "openrouter",
            Name = "OpenRouter",
            BaseUrl = "https://openrouter.ai/api/v1/",
            Description = "Gateway",
        });
        edited.ActiveProviderId = "openrouter";

        store.Save(edited);

        var loaded = new SettingsStore(temp.Path).Current;
        Assert.Equal(9111, loaded.Port);
        Assert.True(loaded.DeveloperMode);
        Assert.Equal("openrouter", loaded.ActiveProviderId);
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", loaded.Providers[0].BaseUrl);
        Assert.Equal("https://openrouter.ai/api/v1", loaded.Providers[1].BaseUrl);

        var snapshot = store.Current;
        snapshot.Port = 1234;
        snapshot.Providers.Clear();
        Assert.Equal(9111, store.Current.Port);
        Assert.Equal(2, store.Current.Providers.Count);
    }

    [Fact]
    public void Url_normalization_handles_opencode_gateway_urls_and_rejects_bad_input()
    {
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", ProviderUrlHelper.NormalizeBaseUrl("https://opencode.ai/inference/go"));
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", ProviderUrlHelper.NormalizeBaseUrl("https://opencode.ai/inference/go/"));
        Assert.Equal("https://opencode.ai/inference/openai/v1", ProviderUrlHelper.NormalizeBaseUrl("https://opencode.ai/inference"));
        Assert.Equal("http://127.0.0.1:11434/v1", ProviderUrlHelper.NormalizeBaseUrl(" http://127.0.0.1:11434/v1/ "));

        Assert.Throws<FormatException>(() => ProviderUrlHelper.NormalizeBaseUrl("not a url"));
        Assert.Throws<FormatException>(() => ProviderUrlHelper.NormalizeBaseUrl("ftp://example.com/v1"));
        Assert.Throws<FormatException>(() => ProviderUrlHelper.NormalizeBaseUrl("https://user:pass@example.com/v1"));
        Assert.Throws<FormatException>(() => ProviderUrlHelper.NormalizeBaseUrl(" "));
    }

    [Fact]
    public void Validation_allows_empty_providers_but_rejects_bad_port_and_duplicates()
    {
        var settings = RouterSettings.CreateDefault();
        settings.Port = 80;
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));

        settings = RouterSettings.CreateDefault();
        settings.Providers.Clear();
        var empty = SettingsStore.PrepareForSave(settings);
        Assert.Empty(empty.Providers);
        Assert.Equal(string.Empty, empty.ActiveProviderId);

        settings = RouterSettings.CreateDefault();
        settings.Providers[0].Id = "renamed-provider";
        var withoutOpenCodeGo = SettingsStore.PrepareForSave(settings);
        var onlyProvider = Assert.Single(withoutOpenCodeGo.Providers);
        Assert.Equal("renamed-provider", onlyProvider.Id);
        Assert.Equal("renamed-provider", withoutOpenCodeGo.ActiveProviderId);

        settings = RouterSettings.CreateDefault();
        settings.Providers.Add(new ProviderProfile { Id = "dup", Name = "Dup", BaseUrl = "https://example.com/v1" });
        settings.Providers.Add(new ProviderProfile { Id = "dup", Name = "Dup2", BaseUrl = "https://example.com/v1" });
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));

        settings = RouterSettings.CreateDefault();
        settings.Providers.Add(new ProviderProfile { Id = "other", Name = "OpenCode Go", BaseUrl = "https://example.com/v1" });
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));
    }

    [Fact]
    public void Provider_custom_auth_and_default_headers_are_normalized_and_validated()
    {
        var settings = RouterSettings.CreateDefault();
        var provider = settings.Providers[0];
        provider.ApiKeyHeader = " x-api-key ";
        provider.ApiKeyPrefix = string.Empty;
        provider.DefaultHeaders.Add(new ProviderHeader(" anthropic-version ", "2023-06-01"));

        var prepared = SettingsStore.PrepareForSave(settings);
        Assert.Equal("x-api-key", prepared.Providers[0].ApiKeyHeader);
        Assert.Equal(string.Empty, prepared.Providers[0].ApiKeyPrefix);
        Assert.Equal(new ProviderHeader("anthropic-version", "2023-06-01"), Assert.Single(prepared.Providers[0].DefaultHeaders));

        settings = RouterSettings.CreateDefault();
        settings.Providers[0].ApiKeyHeader = "bad header";
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));

        settings = RouterSettings.CreateDefault();
        settings.Providers[0].DefaultHeaders.Add(new ProviderHeader("X-Test", "line1\r\nline2"));
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));

        settings = RouterSettings.CreateDefault();
        settings.Providers[0].DefaultHeaders.Add(new ProviderHeader("Host", "evil.example"));
        Assert.Throws<ArgumentException>(() => SettingsStore.PrepareForSave(settings));
    }

    [Fact]
    public void Corrupt_settings_are_backed_up_and_defaults_restored()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{not valid json");

        var store = new SettingsStore(temp.Path);

        Assert.NotNull(store.LoadWarning);
        Assert.Equal(RouterSettings.OpenCodeGoProviderId, store.Current.ActiveProviderId);
        Assert.Contains(Directory.GetFiles(temp.Path), f => f.Contains(".corrupt-"));
    }

    [Fact]
    public void Dpapi_roundtrip_works_and_ciphertext_does_not_contain_plaintext()
    {
        const string secret = "oc_sk_test_secret_key_12345";
        var encrypted = ApiKeyProtector.Protect(secret);

        Assert.NotEqual(secret, encrypted);
        Assert.DoesNotContain("secret_key", encrypted);
        Assert.Equal(secret, ApiKeyProtector.Unprotect(encrypted));
        Assert.Equal(string.Empty, ApiKeyProtector.Protect(string.Empty));
        Assert.Equal(string.Empty, ApiKeyProtector.Unprotect(string.Empty));
        Assert.ThrowsAny<Exception>(() => ApiKeyProtector.Unprotect("not-base64!!"));
    }
}
