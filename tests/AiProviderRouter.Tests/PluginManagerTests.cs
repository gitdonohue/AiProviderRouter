using System.Text.Json;
using System.Text.Json.Nodes;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginManagerTests
{
    private static string MakeHeaderBundleSource(string parent, string version = "0.1.0")
    {
        var directory = Path.Combine(parent, "header-bundled-" + version);
        return FixturePackages.ClonePackageDirectory(FixturePackages.HeaderInjection(version), directory);
    }

    private static string MakeCommonProvidersBundleSource(string parent, string version = "0.2.0")
    {
        var directory = Path.Combine(parent, "common-providers-bundled-" + version);
        return FixturePackages.ClonePackageDirectory(FixturePackages.CommonProviders(version), directory);
    }

    private static List<string> PipelineNames(PluginManager manager, string provider)
    {
        using var pipeline = manager.AcquirePipeline(provider);
        return pipeline.PluginNames.ToList();
    }

    private static bool HasPipeline(PluginManager manager, string provider) => PipelineNames(manager, provider).Count > 0;

    private static PluginStatus Status(PluginManager manager, string id) =>
        manager.GetStatuses().Single(status => status.Config.Id == id);

    private static void RewriteManifestVersion(string directory, string version)
    {
        var path = Path.Combine(directory, PluginContract.PackageManifestFile);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), JsonDefaults.Indented)!;
        manifest.Version = version;
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
    }

    [Fact]
    public async Task Fresh_install_seeds_bundled_header_and_common_providers_plugins()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings);

        Assert.Empty(manager.HeaderInjectionStartupError);
        Assert.Empty(manager.CommonProvidersStartupError);
        Assert.True(manager.HeaderInjectionPluginInstalled);
        Assert.True(manager.CommonProvidersPluginInstalled);

        var statuses = manager.GetStatuses();
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId, PluginManager.CommonProvidersPluginId },
            statuses.Select(s => s.Config.Id));

        var header = statuses[0];
        Assert.Equal("0.1.0", header.Config.Version);
        Assert.True(header.Config.Enabled);
        Assert.True(header.Config.AllProviders);
        Assert.True(header.RuntimeReady);
        Assert.Null(header.LoadError);
        Assert.Equal(PluginManager.HeaderInjectionPluginDisplayName, header.Name);
        Assert.Equal("true", header.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal(RouterSettings.DefaultUserAgent, header.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("true", header.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);

        var common = statuses[1];
        Assert.Equal("0.2.0", common.Config.Version);
        Assert.True(common.Config.Enabled);
        Assert.True(common.Config.AllProviders);
        Assert.True(common.RuntimeReady);
        Assert.Null(common.LoadError);
        Assert.True(common.IsBundled);
        Assert.Equal(PluginKinds.Provider, common.Manifest?.Kind);
        Assert.Equal(PluginManager.CommonProvidersPluginDisplayName, common.Name);

        Assert.True(File.Exists(Path.Combine(temp.Path, "plugins.json")));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "opencode-go"));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "other-provider"));
        Assert.DoesNotContain(manager.GetStatuses(), status => status.Config.Id == PluginIds.OpenCodeGoSession);

        var pluginPresets = await manager.GetProviderPresetsAsync();
        Assert.Equal(13, pluginPresets.Count);
        var anthropic = Assert.Single(pluginPresets, preset => preset.Key == "anthropic");
        Assert.Equal("Anthropic", anthropic.Name);
        Assert.Equal("https://api.anthropic.com/v1", anthropic.BaseUrl);
        Assert.Equal("x-api-key", anthropic.ApiKeyHeader);
        Assert.Equal(string.Empty, anthropic.ApiKeyPrefix);
        Assert.Equal(new[] { new ProviderHeader("anthropic-version", "2023-06-01") }, anthropic.DefaultHeaders);
        Assert.Equal(12, pluginPresets.Count(preset => preset.Key != "anthropic"));

        var bundled = manager.GetBundledPlugins();
        Assert.Equal(2, bundled.Count);
        var bundledHeader = bundled.Single(item => item.Id == PluginManager.HeaderInjectionPluginId);
        Assert.Equal("Header injection", bundledHeader.Name);
        Assert.Equal("0.1.0", bundledHeader.Version);
        Assert.Equal(PluginKinds.Transform, bundledHeader.Kind);
        Assert.True(bundledHeader.Installed);
        Assert.True(bundledHeader.Enabled);
        Assert.NotEmpty(bundledHeader.Description);
        var bundledCommon = bundled.Single(item => item.Id == PluginManager.CommonProvidersPluginId);
        Assert.Equal("Common providers", bundledCommon.Name);
        Assert.Equal("0.2.0", bundledCommon.Version);
        Assert.Equal(PluginKinds.Provider, bundledCommon.Kind);
        Assert.True(bundledCommon.Installed);
        Assert.Contains("Anthropic", bundledCommon.Description);
    }

    [Fact]
    public void Legacy_toggles_and_header_values_migrate_into_bundled_plugins_and_are_removed_from_settings()
    {
        using var temp = new TempDirectory();
        var initial = new SettingsStore(temp.Path);
        initial.Update(s =>
        {
            s.LegacyInjectSessionHeader = false;
            s.LegacyOverrideUserAgent = false;
            s.LegacyUserAgent = "MyAgent/2.0";
            s.LegacyInjectStreamUsageOption = false;
        });
        var node = JsonNode.Parse(File.ReadAllText(initial.FilePath))!.AsObject();
        node["schemaVersion"] = 2;
        File.WriteAllText(initial.FilePath, node.ToJsonString(JsonDefaults.Indented));

        var migratedSettings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(migratedSettings);

        var header = Status(manager, PluginManager.HeaderInjectionPluginId);
        Assert.True(header.Config.Enabled);
        Assert.Equal("false", header.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal("MyAgent/2.0", header.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("false", header.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);
        Assert.True(header.RuntimeReady);
        Assert.True(Status(manager, PluginManager.CommonProvidersPluginId).RuntimeReady);
        Assert.DoesNotContain(manager.GetStatuses(), status => status.Config.Id == PluginIds.OpenCodeGoSession);

        // Header injection applies to every provider; the old built-in session toggle was removed.
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "opencode-go"));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "other-provider"));

        var current = migratedSettings.Current;
        Assert.Null(current.LegacyInjectSessionHeader);
        Assert.Null(current.LegacyOverrideUserAgent);
        Assert.Null(current.LegacyUserAgent);
        Assert.Null(current.LegacyInjectStreamUsageOption);
        var settingsText = File.ReadAllText(migratedSettings.FilePath);
        Assert.DoesNotContain("injectSessionHeader", settingsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overrideUserAgent", settingsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"userAgent\"", settingsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("injectStreamUsageOption", settingsText, StringComparison.OrdinalIgnoreCase);

        var state = JsonSerializer.Deserialize<PluginStateDocument>(File.ReadAllText(Path.Combine(temp.Path, "plugins.json")), JsonDefaults.Indented)!;
        Assert.True(state.HeaderInjectionPluginSeeded);
        Assert.True(state.CommonProvidersPluginSeeded);
        Assert.Equal(2, state.Plugins.Count);
        Assert.DoesNotContain(state.Plugins, plugin => plugin.Id == PluginIds.LegacyAnthropicProvider);
        Assert.DoesNotContain(state.Plugins, plugin => plugin.Id == PluginIds.OpenCodeGoSession);
    }

    [Fact]
    public async Task Upgrade_retires_legacy_bundled_anthropic_plugin_and_preserves_installed_opencode_plugin()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        var opencode = FixturePackages.OpenCodeGoSession("0.1.0");
        FixturePackages.ClonePackageDirectory(
            opencode,
            Path.Combine(temp.Path, "plugins", "installed", PluginIds.OpenCodeGoSession, "0.1.0"));
        var legacyAnthropicDir = Path.Combine(temp.Path, "plugins", "installed", PluginIds.LegacyAnthropicProvider, "0.1.0");
        Directory.CreateDirectory(legacyAnthropicDir);
        File.WriteAllText(Path.Combine(legacyAnthropicDir, "old.txt"), "legacy");

        var now = DateTimeOffset.UtcNow;
        var oldState = new
        {
            schemaVersion = 1,
            bundledPluginSeeded = true,
            headerInjectionPluginSeeded = true,
            providerPluginSeeded = true,
            plugins = new object[]
            {
                new
                {
                    id = PluginIds.OpenCodeGoSession,
                    version = "0.1.0",
                    enabled = true,
                    allProviders = false,
                    providerIds = new[] { "opencode-go" },
                    approvedPermissions = opencode.Manifest.Permissions.ToArray(),
                    settings = new Dictionary<string, string>(),
                    sourceKind = "bundled",
                    sourceLocation = "old-bundled-opencode",
                    componentSha256 = opencode.ComponentSha256,
                    installedAtUtc = now,
                    updatedAtUtc = now,
                    previousVersion = "",
                },
                new
                {
                    id = PluginIds.LegacyAnthropicProvider,
                    version = "0.1.0",
                    enabled = true,
                    allProviders = true,
                    providerIds = Array.Empty<string>(),
                    approvedPermissions = Array.Empty<string>(),
                    settings = new Dictionary<string, string>(),
                    sourceKind = "bundled",
                    sourceLocation = "old-bundled-anthropic",
                    componentSha256 = "sha256:legacy",
                    installedAtUtc = now,
                    updatedAtUtc = now,
                    previousVersion = "",
                },
            },
        };
        File.WriteAllText(
            Path.Combine(temp.Path, "plugins.json"),
            JsonSerializer.Serialize(oldState, JsonDefaults.Indented));

        var reloadedSettings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(reloadedSettings);

        var statuses = manager.GetStatuses();
        Assert.Equal(
            new[] { PluginIds.OpenCodeGoSession, PluginManager.CommonProvidersPluginId },
            statuses.Select(status => status.Config.Id));
        var opencodeStatus = statuses[0];
        Assert.Equal("bundled", opencodeStatus.Config.SourceKind);
        Assert.False(opencodeStatus.IsBundled);
        Assert.True(opencodeStatus.RuntimeReady);
        Assert.Equal(
            new[] { "OpenCode Go Visual Studio Adaptor 0.1.0" },
            PipelineNames(manager, "opencode-go"));

        var commonStatus = statuses[1];
        Assert.Equal("0.2.0", commonStatus.Config.Version);
        Assert.True(commonStatus.Config.Enabled);
        Assert.True(commonStatus.IsBundled);
        Assert.True(commonStatus.RuntimeReady);
        Assert.False(Directory.Exists(legacyAnthropicDir));
        Assert.Contains(manager.Logs.GetEntries(PluginIds.LegacyAnthropicProvider, "info"), entry => entry.Hook == "migration");

        var presets = await manager.GetProviderPresetsAsync();
        Assert.Equal(13, presets.Count);
        Assert.Contains(presets, preset => preset.Key == "anthropic");

        var saved = JsonSerializer.Deserialize<PluginStateDocument>(
            File.ReadAllText(Path.Combine(temp.Path, "plugins.json")),
            JsonDefaults.Indented)!;
        Assert.True(saved.CommonProvidersPluginSeeded);
        Assert.DoesNotContain(saved.Plugins, plugin => plugin.Id == PluginIds.LegacyAnthropicProvider);
        Assert.Contains(saved.Plugins, plugin => plugin.Id == PluginIds.OpenCodeGoSession);
    }

    [Fact]
    public async Task Bundled_common_providers_supersedes_existing_registry_install_and_preserves_filters()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        var oldPackage = FixturePackages.CommonProviders("0.1.0");
        FixturePackages.ClonePackageDirectory(
            oldPackage,
            Path.Combine(temp.Path, "plugins", "installed", PluginManager.CommonProvidersPluginId, "0.1.0"));
        var now = DateTimeOffset.UtcNow;
        var oldState = new
        {
            schemaVersion = 1,
            headerInjectionPluginSeeded = true,
            commonProvidersPluginSeeded = false,
            plugins = new[]
            {
                new
                {
                    id = PluginManager.CommonProvidersPluginId,
                    version = "0.1.0",
                    enabled = true,
                    allProviders = false,
                    providerIds = new[] { "openrouter" },
                    approvedPermissions = Array.Empty<string>(),
                    settings = new Dictionary<string, string>(),
                    sourceKind = "oci",
                    sourceLocation = "https://ghcr.io/gitdonohue/aiproviderrouter/plugins/common-providers@sha256:old",
                    componentSha256 = oldPackage.ComponentSha256,
                    installedAtUtc = now,
                    updatedAtUtc = now,
                    previousVersion = "",
                },
            },
        };
        File.WriteAllText(
            Path.Combine(temp.Path, "plugins.json"),
            JsonSerializer.Serialize(oldState, JsonDefaults.Indented));

        var reloadedSettings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(reloadedSettings);

        var status = Status(manager, PluginManager.CommonProvidersPluginId);
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.Equal("0.1.0", status.Config.PreviousVersion);
        Assert.Equal("bundled", status.Config.SourceKind);
        Assert.Equal("bundled", manager.GetStatuses().Single(item => item.Config.Id == PluginManager.CommonProvidersPluginId).Config.SourceKind);
        Assert.False(status.Config.AllProviders);
        Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
        Assert.True(status.HasPreviousVersion);
        Assert.True(status.RuntimeReady);
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", PluginManager.CommonProvidersPluginId, "0.2.0")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", PluginManager.CommonProvidersPluginId, "0.1.0")));
        Assert.Equal(13, (await manager.GetProviderPresetsAsync()).Count);
    }

    [Fact]
    public void Header_plugin_settings_can_be_updated_and_are_validated()
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);
        var id = PluginManager.HeaderInjectionPluginId;
        Assert.Equal("true", Status(host.Plugins, id).Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);

        host.Plugins.SetSettings(id, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.OverrideUserAgent] = "false",
            [HeaderInjectionSettingKeys.UserAgent] = string.Empty,
            [HeaderInjectionSettingKeys.InjectStreamUsage] = "false",
        });

        var status = Status(host.Plugins, id);
        Assert.Equal("false", status.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal(string.Empty, status.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("false", status.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);
        Assert.True(status.RuntimeReady);

        var required = Assert.Throws<PluginInstallException>(() =>
            host.Plugins.SetSettings(id, new Dictionary<string, string>
            {
                [HeaderInjectionSettingKeys.OverrideUserAgent] = "true",
                [HeaderInjectionSettingKeys.UserAgent] = "   ",
            }));
        Assert.Contains("User-Agent value", required.Message);
        Assert.Contains("required", required.Message, StringComparison.OrdinalIgnoreCase);

        var invalidBool = Assert.Throws<PluginInstallException>(() =>
            host.Plugins.SetSettings(id, new Dictionary<string, string>
            {
                [HeaderInjectionSettingKeys.InjectStreamUsage] = "maybe",
            }));
        Assert.Contains("true or false", invalidBool.Message);

        var unknown = Assert.Throws<PluginInstallException>(() =>
            host.Plugins.SetSettings(id, new Dictionary<string, string> { ["not-a-setting"] = "x" }));
        Assert.Contains("Unknown setting", unknown.Message);

        host.Plugins.SetSettings(id, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.OverrideUserAgent] = "true",
            [HeaderInjectionSettingKeys.UserAgent] = "Agent/2.0",
            [HeaderInjectionSettingKeys.InjectStreamUsage] = "true",
        });
        status = Status(host.Plugins, id);
        Assert.Equal("Agent/2.0", status.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.True(status.RuntimeReady);
    }

    [Fact]
    public void Header_plugin_update_on_startup_preserves_settings()
    {
        using var temp = new TempDirectory();
        var bundleDir = MakeHeaderBundleSource(temp.Path, "0.1.0");
        var settings = new SettingsStore(temp.Path);
        var id = PluginManager.HeaderInjectionPluginId;
        using (var first = new PluginManager(settings, headerInjectionBundledDirectory: bundleDir))
        {
            first.SetSettings(id, new Dictionary<string, string>
            {
                [HeaderInjectionSettingKeys.OverrideUserAgent] = "false",
                [HeaderInjectionSettingKeys.UserAgent] = "CustomAgent/9.0",
                [HeaderInjectionSettingKeys.InjectStreamUsage] = "false",
            });
        }

        RewriteManifestVersion(bundleDir, "0.2.0");
        using var second = new PluginManager(settings, headerInjectionBundledDirectory: bundleDir);
        var status = Status(second, id);
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.Equal("0.1.0", status.Config.PreviousVersion);
        Assert.True(status.Config.Enabled);
        Assert.True(status.Config.AllProviders);
        Assert.Equal("false", status.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal("CustomAgent/9.0", status.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("false", status.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);
        Assert.True(status.RuntimeReady);
        Assert.True(status.HasPreviousVersion);
    }

    [Fact]
    public void Install_update_preserves_provider_config_and_rollback_swaps_versions()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings);
        var id = "test-transform";
        manager.Install(FixturePackages.TestTransform(version: "0.1.0"));
        manager.SetProviders(id, allProviders: false, new[] { "openrouter" });
        Assert.Contains("Test transform 0.1.0", PipelineNames(manager, "openrouter"));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "opencode-go"));

        var package02 = FixturePackages.TestTransform(version: "0.2.0");
        var preview = manager.Inspect(package02);
        Assert.True(preview.IsUpdate);
        Assert.Empty(preview.AddedPermissions);
        manager.Install(package02);

        var status = Status(manager, id);
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.True(status.Config.Enabled);
        Assert.False(status.Config.AllProviders);
        Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
        Assert.Equal("0.1.0", status.Config.PreviousVersion);
        Assert.True(status.HasPreviousVersion);
        Assert.True(status.RuntimeReady);
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.2.0")));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id, "0.1.0")));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "opencode-go"));

        manager.Rollback(id);
        status = Status(manager, id);
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.Equal("0.2.0", status.Config.PreviousVersion);
        Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
        Assert.True(status.RuntimeReady);
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id, "0.2.0")));

        manager.Uninstall(id);
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId, PluginManager.CommonProvidersPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id)));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id)));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "openrouter"));
    }

    [Fact]
    public void Existing_bundled_install_refreshes_renamed_display_metadata_without_a_new_version()
    {
        using var temp = new TempDirectory();
        var bundleDir = MakeHeaderBundleSource(temp.Path, "0.1.0");
        var settings = new SettingsStore(temp.Path);
        var id = PluginManager.HeaderInjectionPluginId;
        using (var first = new PluginManager(settings, headerInjectionBundledDirectory: bundleDir))
        {
            Assert.Equal(PluginManager.HeaderInjectionPluginDisplayName, Status(first, id).Name);
        }

        // Simulate an install created by an older app build that used a previous display name.
        var installedManifestPath = Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0", PluginContract.PackageManifestFile);
        var installed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(installedManifestPath), JsonDefaults.Indented)!;
        installed.Name = "Old header injection name";
        File.WriteAllText(installedManifestPath, JsonSerializer.Serialize(installed, JsonDefaults.Indented));

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2, headerInjectionBundledDirectory: bundleDir);
        var status = Status(second, id);
        Assert.Equal("Header injection", status.Name);
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.Equal(string.Empty, status.Config.PreviousVersion);
        Assert.True(status.RuntimeReady);

        var refreshed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(installedManifestPath), JsonDefaults.Indented)!;
        Assert.Equal(PluginManager.HeaderInjectionPluginDisplayName, refreshed.Name);
        Assert.Contains(second.Logs.GetEntries(id, "info"), entry => entry.Hook == "metadata");
    }

    [Fact]
    public void Bundled_update_on_startup_preserves_disabled_state_and_filters()
    {
        using var temp = new TempDirectory();
        var bundleDir = MakeCommonProvidersBundleSource(temp.Path, "0.2.0");
        var settings = new SettingsStore(temp.Path);
        var id = PluginManager.CommonProvidersPluginId;
        using (var first = new PluginManager(settings, commonProvidersBundledDirectory: bundleDir))
        {
            first.SetProviders(id, allProviders: false, new[] { "openrouter" });
            first.SetEnabled(id, false);
        }

        RewriteManifestVersion(bundleDir, "0.3.0");
        using (var second = new PluginManager(settings, commonProvidersBundledDirectory: bundleDir))
        {
            var status = Status(second, id);
            Assert.Equal("0.3.0", status.Config.Version);
            Assert.Equal("0.2.0", status.Config.PreviousVersion);
            Assert.False(status.Config.Enabled);
            Assert.False(status.Config.AllProviders);
            Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
            Assert.False(status.RuntimeReady);
            second.SetEnabled(id, true);
            Assert.True(Status(second, id).RuntimeReady);
        }
    }

    [Fact]
    public void Missing_bundled_header_plugin_is_reported_and_can_be_restored_later()
    {
        using var temp = new TempDirectory();
        var headerDir = Path.Combine(temp.Path, "missing-header");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, headerInjectionBundledDirectory: headerDir);

        Assert.False(manager.HeaderInjectionPluginInstalled);
        Assert.NotEmpty(manager.HeaderInjectionStartupError);
        Assert.Equal(
            new[] { PluginManager.CommonProvidersPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        var headerInstall = Assert.Throws<PluginInstallException>(() => manager.InstallBundledHeaderPlugin());
        Assert.Contains("could not be read", headerInstall.Message, StringComparison.OrdinalIgnoreCase);

        FixturePackages.ClonePackageDirectory(FixturePackages.HeaderInjection("0.1.0"), headerDir);
        manager.InstallBundledHeaderPlugin();
        Assert.True(manager.HeaderInjectionPluginInstalled);
        Assert.Empty(manager.HeaderInjectionStartupError);
        var header = Status(manager, PluginManager.HeaderInjectionPluginId);
        Assert.True(header.Config.Enabled);
        Assert.True(header.RuntimeReady);
    }

    [Fact]
    public void Provider_filters_order_and_state_survive_restart()
    {
        using var temp = new TempDirectory();
        var settings1 = new SettingsStore(temp.Path);
        using (var first = new PluginManager(settings1))
        {
            first.Install(FixturePackages.TestTransform(id: "plugin-a"));
            first.Install(FixturePackages.TestTransform(id: "plugin-b"));
            first.SetProviders("plugin-a", allProviders: false, new[] { "openrouter", "OPENROUTER" });
            first.SetProviders("plugin-b", allProviders: true, Array.Empty<string>());
            first.Move("plugin-b", -1);
            Assert.Equal(
                new[] { PluginManager.HeaderInjectionPluginId, PluginManager.CommonProvidersPluginId, "plugin-b", "plugin-a" },
                first.GetStatuses().Select(s => s.Config.Id));
        }

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2);
        var statuses = second.GetStatuses();
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId, PluginManager.CommonProvidersPluginId, "plugin-b", "plugin-a" },
            statuses.Select(s => s.Config.Id));
        var a = statuses.Single(s => s.Config.Id == "plugin-a");
        Assert.False(a.Config.AllProviders);
        Assert.Equal(new[] { "openrouter" }, a.Config.ProviderIds);
        Assert.True(statuses.Single(s => s.Config.Id == "plugin-b").Config.AllProviders);

        Assert.Equal(
            new[] { "Header injection 0.1.0", "Test transform plugin-b 0.1.0", "Test transform plugin-a 0.1.0" },
            PipelineNames(second, "openrouter"));
        Assert.Equal(
            new[] { "Header injection 0.1.0", "Test transform plugin-b 0.1.0" },
            PipelineNames(second, "unmatched-provider"));
        Assert.True(a.RuntimeReady && statuses.Single(s => s.Config.Id == "plugin-b").RuntimeReady);
    }

    [Fact]
    public async Task Provider_plugin_contributes_anthropic_and_is_excluded_from_data_plane_pipelines()
    {
        using var host = new PluginTestHost(seedCommonProviders: true, installOpenCodeSession: false);
        Assert.Equal(
            new[] { PluginManager.CommonProvidersPluginId },
            host.Plugins.GetStatuses().Select(s => s.Config.Id));

        var status = Status(host.Plugins, PluginManager.CommonProvidersPluginId);
        Assert.Equal(PluginKinds.Provider, status.Manifest?.Kind);
        Assert.True(status.RuntimeReady);
        Assert.True(status.IsBundled);
        Assert.Null(status.LoadError);

        var presets = await host.Plugins.GetProviderPresetsAsync();
        Assert.Equal(13, presets.Count);
        var anthropic = Assert.Single(presets, preset => preset.Key == "anthropic");
        Assert.Equal("Anthropic", anthropic.Name);
        Assert.Equal("https://api.anthropic.com/v1", anthropic.BaseUrl);
        Assert.Equal("Anthropic Claude Messages API.", anthropic.Description);
        Assert.Equal("x-api-key", anthropic.ApiKeyHeader);
        Assert.Equal(string.Empty, anthropic.ApiKeyPrefix);
        Assert.Equal(new[] { new ProviderHeader("anthropic-version", "2023-06-01") }, anthropic.DefaultHeaders);

        // Provider catalog plugins never join outgoing request transformation pipelines.
        using (var pipeline = host.Plugins.AcquirePipeline("custom-provider"))
        {
            Assert.True(pipeline.IsEmpty);
        }

        host.Plugins.SetEnabled(PluginManager.CommonProvidersPluginId, false);
        Assert.Empty(await host.Plugins.GetProviderPresetsAsync());

        host.Plugins.SetEnabled(PluginManager.CommonProvidersPluginId, true);
        Assert.Equal(13, (await host.Plugins.GetProviderPresetsAsync()).Count);

        host.Plugins.Uninstall(PluginManager.CommonProvidersPluginId);
        Assert.False(host.Plugins.CommonProvidersPluginInstalled);
        Assert.Empty(await host.Plugins.GetProviderPresetsAsync());
    }

    [Fact]
    public async Task Common_providers_plugin_contributes_anthropic_and_twelve_common_provider_presets()
    {
        using var host = new PluginTestHost(installOpenCodeSession: false);
        var package = FixturePackages.CommonProviders();
        Assert.Equal("common-providers", package.Manifest.Id);
        Assert.Equal("0.2.0", package.Manifest.Version);
        Assert.Equal(PluginKinds.Provider, package.Manifest.Kind);
        host.Plugins.Install(package);

        var presets = await host.Plugins.GetProviderPresetsAsync();
        Assert.Equal(13, presets.Count);
        Assert.Equal(13, presets.Select(preset => preset.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(13, presets.Select(preset => preset.BaseUrl).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var anthropic = Assert.Single(presets, preset => preset.Key == "anthropic");
        Assert.Equal("Anthropic", anthropic.Name);
        Assert.Equal("https://api.anthropic.com/v1", anthropic.BaseUrl);
        Assert.Equal("x-api-key", anthropic.ApiKeyHeader);
        Assert.Equal(string.Empty, anthropic.ApiKeyPrefix);
        Assert.Equal(new[] { new ProviderHeader("anthropic-version", "2023-06-01") }, anthropic.DefaultHeaders);
        Assert.False(string.IsNullOrWhiteSpace(anthropic.Description));

        var expected = new Dictionary<string, (string Name, string BaseUrl)>
        {
            ["gemini"] = ("Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"),
            ["groq"] = ("Groq", "https://api.groq.com/openai/v1"),
            ["mistral"] = ("Mistral AI", "https://api.mistral.ai/v1"),
            ["deepseek"] = ("DeepSeek", "https://api.deepseek.com/v1"),
            ["xai"] = ("xAI (Grok)", "https://api.x.ai/v1"),
            ["together"] = ("Together AI", "https://api.together.ai/v1"),
            ["fireworks"] = ("Fireworks AI", "https://api.fireworks.ai/inference/v1"),
            ["perplexity"] = ("Perplexity", "https://api.perplexity.ai/v1"),
            ["cerebras"] = ("Cerebras", "https://api.cerebras.ai/v1"),
            ["cohere"] = ("Cohere", "https://api.cohere.ai/compatibility/v1"),
            ["moonshot"] = ("Moonshot AI (Kimi)", "https://api.moonshot.ai/v1"),
            ["qwen"] = ("Alibaba Cloud Qwen (Model Studio)", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1"),
        };

        foreach (var (key, values) in expected)
        {
            var preset = Assert.Single(presets, item => item.Key == key);
            Assert.Equal(values.Name, preset.Name);
            Assert.Equal(values.BaseUrl, preset.BaseUrl);
            Assert.Equal("Authorization", preset.ApiKeyHeader);
            Assert.Equal("Bearer ", preset.ApiKeyPrefix);
            Assert.Empty(preset.DefaultHeaders);
            Assert.False(string.IsNullOrWhiteSpace(preset.Description));
        }

        // Provider-catalog plugins never join the outgoing transform pipeline.
        using var pipeline = host.Plugins.AcquirePipeline("custom-provider");
        Assert.True(pipeline.IsEmpty);
    }

    [Fact]
    public async Task Missing_bundled_common_providers_plugin_is_reported_and_can_be_restored_later()
    {
        using var temp = new TempDirectory();
        var commonProvidersDir = Path.Combine(temp.Path, "missing-common-providers");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, commonProvidersBundledDirectory: commonProvidersDir);

        Assert.False(manager.CommonProvidersPluginInstalled);
        Assert.NotEmpty(manager.CommonProvidersStartupError);
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        var installError = Assert.Throws<PluginInstallException>(() => manager.InstallBundledCommonProvidersPlugin());
        Assert.Contains("could not be read", installError.Message, StringComparison.OrdinalIgnoreCase);

        FixturePackages.ClonePackageDirectory(FixturePackages.CommonProviders("0.2.0"), commonProvidersDir);
        manager.InstallBundledCommonProvidersPlugin();
        Assert.True(manager.CommonProvidersPluginInstalled);
        Assert.Empty(manager.CommonProvidersStartupError);
        var status = Status(manager, PluginManager.CommonProvidersPluginId);
        Assert.True(status.Config.Enabled);
        Assert.True(status.RuntimeReady);
        var presets = await manager.GetProviderPresetsAsync();
        Assert.Equal(13, presets.Count);
        Assert.Contains(presets, preset => preset.Key == "anthropic");
    }

    [Fact]
    public void Invalid_component_is_rejected_before_state_or_files_change()
    {
        using var host = new PluginTestHost();
        var valid = FixturePackages.TestTransform();
        var invalid = new PluginPackage
        {
            Manifest = valid.Manifest,
            ComponentBytes = new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x0d, 0x00, 0x01, 0x00, 1, 2, 3, 4 },
            ComponentSha256 = PluginPackageReader.Sha256Hex(new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x0d, 0x00, 0x01, 0x00, 1, 2, 3, 4 }),
            SourceKind = "test",
            SourceLocation = "memory",
        };

        var exception = Assert.Throws<PluginInstallException>(() => host.Plugins.Install(invalid));
        Assert.Contains("Component validation failed", exception.Message);
        Assert.Equal(new[] { PluginIds.OpenCodeGoSession }, host.Plugins.GetStatuses().Select(s => s.Config.Id));
        Assert.False(Directory.Exists(Path.Combine(host.Temp.Path, "plugins", "installed", "test-transform")));
        Assert.False(HasPipeline(host.Plugins, "test-provider"));
    }

    [Fact]
    public void Same_version_and_downgrade_installs_are_rejected()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(FixturePackages.TestTransform(version: "0.2.0"));
        Assert.Throws<PluginInstallException>(() => host.Plugins.Install(FixturePackages.TestTransform(version: "0.2.0")));
        var downgrade = Assert.Throws<PluginInstallException>(() => host.Plugins.Install(FixturePackages.TestTransform(version: "0.1.0")));
        Assert.Contains("older", downgrade.Message);
        Assert.Equal("0.2.0", host.Plugins.GetStatuses().Single(s => s.Config.Id == "test-transform").Config.Version);
    }

    [Fact]
    public void Tampered_installed_component_is_reported_as_a_load_error_and_fails_closed()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        using (var first = new PluginManager(settings))
        {
            first.Install(FixturePackages.TestTransform());
        }

        var wasmPath = Path.Combine(temp.Path, "plugins", "installed", "test-transform", "0.1.0", "test-transform.wasm");
        var bytes = File.ReadAllBytes(wasmPath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(wasmPath, bytes);

        using var second = new PluginManager(settings);
        var status = second.GetStatuses().Single(s => s.Config.Id == "test-transform");
        Assert.False(status.RuntimeReady);
        Assert.Contains("hash", status.LoadError, StringComparison.OrdinalIgnoreCase);
        var exception = Assert.Throws<PluginExecutionException>(() => second.AcquirePipeline("test-provider"));
        Assert.Contains("could not be loaded", exception.Message);
        Assert.Contains("hash", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Corrupt_state_file_is_backed_up_and_bundled_plugins_are_reseeded()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "plugins.json"), "{ not valid json");
        using var manager = new PluginManager(settings);

        Assert.Contains(Directory.GetFiles(temp.Path), file => file.Contains("plugins.json.corrupt-"));
        Assert.True(manager.HeaderInjectionPluginInstalled);
        Assert.True(manager.CommonProvidersPluginInstalled);
        Assert.True(Status(manager, PluginManager.HeaderInjectionPluginId).RuntimeReady);
        Assert.True(Status(manager, PluginManager.CommonProvidersPluginId).RuntimeReady);
        Assert.Contains(manager.Logs.GetEntries(level: "error"), entry => entry.Hook == "state");
    }
}
