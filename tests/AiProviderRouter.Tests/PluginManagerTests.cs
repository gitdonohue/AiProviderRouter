using System.Text.Json;
using System.Text.Json.Nodes;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginManagerTests
{
    private static string MakeBundleSource(string parent, string version = "0.1.0")
    {
        var directory = Path.Combine(parent, "bundled-" + version);
        return FixturePackages.ClonePackageDirectory(FixturePackages.Bundled(version), directory);
    }

    private static string MakeHeaderBundleSource(string parent, string version = "0.1.0")
    {
        var directory = Path.Combine(parent, "header-bundled-" + version);
        return FixturePackages.ClonePackageDirectory(FixturePackages.HeaderInjection(version), directory);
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
    public async Task Fresh_install_seeds_all_bundled_plugins()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings);

        Assert.Empty(manager.BundledStartupError);
        Assert.Empty(manager.HeaderInjectionStartupError);
        Assert.Empty(manager.ProviderPluginStartupError);
        Assert.True(manager.BundledPluginInstalled);
        Assert.True(manager.HeaderInjectionPluginInstalled);
        Assert.True(manager.ProviderPluginInstalled);

        var statuses = manager.GetStatuses();
        Assert.Equal(
            new[] { PluginManager.BundledPluginId, PluginManager.HeaderInjectionPluginId, PluginManager.ProviderPluginId },
            statuses.Select(s => s.Config.Id));

        var session = statuses[0];
        Assert.Equal("0.1.0", session.Config.Version);
        Assert.True(session.Config.Enabled);
        Assert.False(session.Config.AllProviders);
        Assert.Equal(new[] { "opencode-go" }, session.Config.ProviderIds);
        Assert.True(session.RuntimeReady);
        Assert.Null(session.LoadError);
        Assert.Equal(PluginManager.BundledPluginDisplayName, session.Name);

        var header = statuses[1];
        Assert.Equal("0.1.0", header.Config.Version);
        Assert.True(header.Config.Enabled);
        Assert.True(header.Config.AllProviders);
        Assert.True(header.RuntimeReady);
        Assert.Null(header.LoadError);
        Assert.Equal(PluginManager.HeaderInjectionPluginDisplayName, header.Name);
        Assert.Equal("true", header.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal(RouterSettings.DefaultUserAgent, header.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("true", header.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);

        var providerPlugin = statuses[2];
        Assert.Equal("0.1.0", providerPlugin.Config.Version);
        Assert.True(providerPlugin.Config.Enabled);
        Assert.True(providerPlugin.RuntimeReady);
        Assert.Null(providerPlugin.LoadError);
        Assert.Equal(PluginKinds.Provider, providerPlugin.Manifest?.Kind);
        Assert.Equal(PluginManager.ProviderPluginDisplayName, providerPlugin.Name);

        Assert.True(File.Exists(Path.Combine(temp.Path, "plugins.json")));
        Assert.True(HasPipeline(manager, "opencode-go"));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "other-provider"));

        var pluginPresets = await manager.GetProviderPresetsAsync();
        Assert.Single(pluginPresets);
        Assert.Equal("anthropic", pluginPresets[0].Key);
        Assert.Equal("Anthropic", pluginPresets[0].Name);
        Assert.Equal("https://api.anthropic.com/v1", pluginPresets[0].BaseUrl);
        Assert.Equal("x-api-key", pluginPresets[0].ApiKeyHeader);
        Assert.Equal(string.Empty, pluginPresets[0].ApiKeyPrefix);
        Assert.Equal(new[] { new ProviderHeader("anthropic-version", "2023-06-01") }, pluginPresets[0].DefaultHeaders);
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

        var session = Status(manager, PluginManager.BundledPluginId);
        Assert.False(session.Config.Enabled);
        Assert.False(session.RuntimeReady);

        var header = Status(manager, PluginManager.HeaderInjectionPluginId);
        Assert.True(header.Config.Enabled);
        Assert.Equal("false", header.Config.Settings[HeaderInjectionSettingKeys.OverrideUserAgent]);
        Assert.Equal("MyAgent/2.0", header.Config.Settings[HeaderInjectionSettingKeys.UserAgent]);
        Assert.Equal("false", header.Config.Settings[HeaderInjectionSettingKeys.InjectStreamUsage]);
        Assert.True(header.RuntimeReady);

        // Header injection applies to every provider and remains active even with the session plugin off.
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
        Assert.True(state.BundledPluginSeeded);
        Assert.True(state.HeaderInjectionPluginSeeded);
        Assert.True(state.ProviderPluginSeeded);
        Assert.Equal(3, state.Plugins.Count);
        Assert.False(state.Plugins.Single(p => p.Id == PluginManager.BundledPluginId).Enabled);

        manager.SetEnabled(PluginManager.BundledPluginId, true);
        Assert.True(Status(manager, PluginManager.BundledPluginId).RuntimeReady);
        Assert.Equal(
            new[] { "OpenCode Go Visual Studio Adaptor 0.1.0", "Header injection 0.1.0" },
            PipelineNames(manager, "opencode-go"));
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
        var bundleDir = MakeBundleSource(temp.Path, "0.1.0");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, bundledDirectory: bundleDir);
        var id = PluginManager.BundledPluginId;
        manager.SetProviders(id, allProviders: false, new[] { "openrouter" });
        Assert.Contains("OpenCode Go Visual Studio Adaptor 0.1.0", PipelineNames(manager, "openrouter"));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "opencode-go"));

        var source02 = MakeBundleSource(temp.Path, "0.2.0");
        var package02 = PluginPackageReader.ReadFromDirectory(source02);
        var preview = manager.Inspect(package02);
        Assert.True(preview.IsUpdate);
        Assert.Empty(preview.AddedPermissions);
        manager.Install(package02);

        var status = Status(manager, id);
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.True(status.Config.Enabled);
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
        Assert.False(manager.BundledPluginInstalled);
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId, PluginManager.ProviderPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id)));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id)));
        Assert.Equal(new[] { "Header injection 0.1.0" }, PipelineNames(manager, "openrouter"));
    }

    [Fact]
    public void Existing_bundled_install_refreshes_renamed_display_metadata_without_a_new_version()
    {
        using var temp = new TempDirectory();
        var bundleDir = MakeBundleSource(temp.Path, "0.1.0");
        var settings = new SettingsStore(temp.Path);
        var id = PluginManager.BundledPluginId;
        using (var first = new PluginManager(settings, bundledDirectory: bundleDir))
        {
            Assert.Equal(PluginManager.BundledPluginDisplayName, Status(first, id).Name);
        }

        // Simulate an install created by an older app build that used the previous display name.
        var installedManifestPath = Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0", PluginContract.PackageManifestFile);
        var installed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(installedManifestPath), JsonDefaults.Indented)!;
        installed.Name = "OpenCode Go session";
        File.WriteAllText(installedManifestPath, JsonSerializer.Serialize(installed, JsonDefaults.Indented));

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2, bundledDirectory: bundleDir);
        var status = Status(second, id);
        Assert.Equal("OpenCode Go Visual Studio Adaptor", status.Name);
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.Equal(string.Empty, status.Config.PreviousVersion);
        Assert.True(status.RuntimeReady);

        var refreshed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(installedManifestPath), JsonDefaults.Indented)!;
        Assert.Equal(PluginManager.BundledPluginDisplayName, refreshed.Name);
        Assert.Contains(second.Logs.GetEntries(id, "info"), entry => entry.Hook == "metadata");
    }

    [Fact]
    public void Bundled_update_on_startup_preserves_disabled_state_and_filters()
    {
        using var temp = new TempDirectory();
        var bundleDir = MakeBundleSource(temp.Path, "0.1.0");
        var settings = new SettingsStore(temp.Path);
        var id = PluginManager.BundledPluginId;
        using (var first = new PluginManager(settings, bundledDirectory: bundleDir))
        {
            first.SetProviders(id, allProviders: false, new[] { "openrouter" });
            first.SetEnabled(id, false);
        }

        RewriteManifestVersion(bundleDir, "0.2.0");
        using (var second = new PluginManager(settings, bundledDirectory: bundleDir))
        {
            var status = Status(second, id);
            Assert.Equal("0.2.0", status.Config.Version);
            Assert.Equal("0.1.0", status.Config.PreviousVersion);
            Assert.False(status.Config.Enabled);
            Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
            Assert.False(status.RuntimeReady);
            second.SetEnabled(id, true);
            Assert.True(Status(second, id).RuntimeReady);
        }
    }

    [Fact]
    public void Missing_bundled_session_plugin_is_reported_and_can_be_restored_later()
    {
        using var temp = new TempDirectory();
        var bundleDir = Path.Combine(temp.Path, "missing-bundled");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, bundledDirectory: bundleDir);

        Assert.False(manager.BundledPluginInstalled);
        Assert.NotEmpty(manager.BundledStartupError);
        Assert.Equal(
            new[] { PluginManager.HeaderInjectionPluginId, PluginManager.ProviderPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        Assert.Throws<PluginInstallException>(() => manager.InstallBundledPlugin());

        FixturePackages.ClonePackageDirectory(FixturePackages.Bundled("0.1.0"), bundleDir);
        manager.InstallBundledPlugin();
        Assert.True(manager.BundledPluginInstalled);
        Assert.Empty(manager.BundledStartupError);
        var status = Status(manager, PluginManager.BundledPluginId);
        Assert.True(status.Config.Enabled);
        Assert.True(status.RuntimeReady);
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
            new[] { PluginManager.BundledPluginId, PluginManager.ProviderPluginId },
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
                new[] { PluginManager.BundledPluginId, PluginManager.HeaderInjectionPluginId, PluginManager.ProviderPluginId, "plugin-b", "plugin-a" },
                first.GetStatuses().Select(s => s.Config.Id));
        }

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2);
        var statuses = second.GetStatuses();
        Assert.Equal(
            new[] { PluginManager.BundledPluginId, PluginManager.HeaderInjectionPluginId, PluginManager.ProviderPluginId, "plugin-b", "plugin-a" },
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
        using var host = new PluginTestHost(seedProviderPlugin: true);
        Assert.Equal(
            new[] { PluginManager.BundledPluginId, PluginManager.ProviderPluginId },
            host.Plugins.GetStatuses().Select(s => s.Config.Id));

        var status = Status(host.Plugins, PluginManager.ProviderPluginId);
        Assert.Equal(PluginKinds.Provider, status.Manifest?.Kind);
        Assert.True(status.RuntimeReady);
        Assert.True(status.IsBundled);
        Assert.Null(status.LoadError);

        var presets = await host.Plugins.GetProviderPresetsAsync();
        var anthropic = Assert.Single(presets);
        Assert.Equal("anthropic", anthropic.Key);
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

        host.Plugins.SetEnabled(PluginManager.ProviderPluginId, false);
        Assert.Empty(await host.Plugins.GetProviderPresetsAsync());

        host.Plugins.SetEnabled(PluginManager.ProviderPluginId, true);
        Assert.Single(await host.Plugins.GetProviderPresetsAsync());

        host.Plugins.Uninstall(PluginManager.ProviderPluginId);
        Assert.False(host.Plugins.ProviderPluginInstalled);
        Assert.Empty(await host.Plugins.GetProviderPresetsAsync());
    }

    [Fact]
    public async Task Missing_bundled_provider_plugin_is_reported_and_can_be_restored_later()
    {
        using var temp = new TempDirectory();
        var providerDir = Path.Combine(temp.Path, "missing-provider");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, providerPluginBundledDirectory: providerDir);

        Assert.False(manager.ProviderPluginInstalled);
        Assert.NotEmpty(manager.ProviderPluginStartupError);
        Assert.Equal(
            new[] { PluginManager.BundledPluginId, PluginManager.HeaderInjectionPluginId },
            manager.GetStatuses().Select(s => s.Config.Id));
        var installError = Assert.Throws<PluginInstallException>(() => manager.InstallBundledProviderPlugin());
        Assert.Contains("could not be read", installError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await manager.GetProviderPresetsAsync());

        FixturePackages.ClonePackageDirectory(FixturePackages.AnthropicProvider("0.1.0"), providerDir);
        manager.InstallBundledProviderPlugin();
        Assert.True(manager.ProviderPluginInstalled);
        Assert.Empty(manager.ProviderPluginStartupError);
        var status = Status(manager, PluginManager.ProviderPluginId);
        Assert.True(status.Config.Enabled);
        Assert.True(status.RuntimeReady);
        Assert.Equal("anthropic", Assert.Single(await manager.GetProviderPresetsAsync()).Key);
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
        Assert.Equal(new[] { PluginManager.BundledPluginId }, host.Plugins.GetStatuses().Select(s => s.Config.Id));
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
        Assert.True(manager.BundledPluginInstalled);
        Assert.True(manager.HeaderInjectionPluginInstalled);
        Assert.True(manager.ProviderPluginInstalled);
        Assert.True(Status(manager, PluginManager.BundledPluginId).RuntimeReady);
        Assert.True(Status(manager, PluginManager.HeaderInjectionPluginId).RuntimeReady);
        Assert.True(Status(manager, PluginManager.ProviderPluginId).RuntimeReady);
        Assert.Contains(manager.Logs.GetEntries(level: "error"), entry => entry.Hook == "state");
    }
}
