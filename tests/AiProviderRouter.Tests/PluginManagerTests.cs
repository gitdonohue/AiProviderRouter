using System.Text.Json;
using System.Text.Json.Nodes;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginManagerTests
{
    private static string MakeBundleSource(string parent, string version = "0.1.0")
    {
        var directory = Path.Combine(parent, "bundled-" + version);
        return FixturePackages.ClonePackageDirectory(FixturePackages.Bundled(version), directory);
    }

    private static bool HasPipeline(PluginManager manager, string provider)
    {
        using var pipeline = manager.AcquirePipeline(provider);
        return !pipeline.IsEmpty;
    }

    private static bool ResponseHooks(PluginManager manager, string provider)
    {
        using var pipeline = manager.AcquirePipeline(provider);
        return pipeline.HasResponseHooks;
    }

    private static bool ProviderIsEmpty(PluginManager manager, string provider)
    {
        using var pipeline = manager.AcquirePipeline(provider);
        return pipeline.IsEmpty;
    }

    private static void RewriteManifestVersion(string directory, string version)
    {
        var path = Path.Combine(directory, PluginContract.PackageManifestFile);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), JsonDefaults.Indented)!;
        manifest.Version = version;
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
    }

    [Fact]
    public void Fresh_install_seeds_bundled_plugin_enabled_for_opencode_go()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings);

        Assert.Empty(manager.BundledStartupError);
        Assert.True(manager.BundledPluginInstalled);
        var status = Assert.Single(manager.GetStatuses());
        Assert.Equal(PluginManager.BundledPluginId, status.Config.Id);
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.True(status.Config.Enabled);
        Assert.False(status.Config.AllProviders);
        Assert.Equal(new[] { "opencode-go" }, status.Config.ProviderIds);
        Assert.True(status.RuntimeReady);
        Assert.Null(status.LoadError);
        Assert.True(File.Exists(Path.Combine(temp.Path, "plugins.json")));
        Assert.True(HasPipeline(manager, "opencode-go"));
        Assert.True(ProviderIsEmpty(manager, "other-provider"));
    }

    [Fact]
    public void Legacy_session_toggle_controls_initial_state_and_is_removed_from_settings()
    {
        using var temp = new TempDirectory();
        var initial = new SettingsStore(temp.Path);
        initial.Update(s => s.LegacyInjectSessionHeader = false);
        var node = JsonNode.Parse(File.ReadAllText(initial.FilePath))!.AsObject();
        node["schemaVersion"] = 1;
        File.WriteAllText(initial.FilePath, node.ToJsonString(JsonDefaults.Indented));

        var migratedSettings = new SettingsStore(temp.Path);
        Assert.False(migratedSettings.Current.LegacyInjectSessionHeader);
        using var manager = new PluginManager(migratedSettings);

        var status = Assert.Single(manager.GetStatuses());
        Assert.False(status.Config.Enabled);
        Assert.False(status.RuntimeReady);
        Assert.False(manager.HasEnabledPluginFor("opencode-go"));
        Assert.Null(migratedSettings.Current.LegacyInjectSessionHeader);
        Assert.DoesNotContain("injectSessionHeader", File.ReadAllText(migratedSettings.FilePath), StringComparison.OrdinalIgnoreCase);

        var state = JsonSerializer.Deserialize<PluginStateDocument>(File.ReadAllText(Path.Combine(temp.Path, "plugins.json")), JsonDefaults.Indented)!;
        Assert.True(state.BundledPluginSeeded);
        Assert.False(Assert.Single(state.Plugins).Enabled);

        manager.SetEnabled(PluginManager.BundledPluginId, true);
        Assert.True(manager.GetStatuses().Single().RuntimeReady);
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
        Assert.True(ResponseHooks(manager, "openrouter"));
        Assert.True(ProviderIsEmpty(manager, "opencode-go"));

        var source02 = MakeBundleSource(temp.Path, "0.2.0");
        var package02 = PluginPackageReader.ReadFromDirectory(source02);
        var preview = manager.Inspect(package02);
        Assert.True(preview.IsUpdate);
        Assert.Empty(preview.AddedPermissions);
        manager.Install(package02);

        var status = Assert.Single(manager.GetStatuses());
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.True(status.Config.Enabled);
        Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
        Assert.Equal("0.1.0", status.Config.PreviousVersion);
        Assert.True(status.HasPreviousVersion);
        Assert.True(status.RuntimeReady);
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.2.0")));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id, "0.1.0")));
        Assert.True(ProviderIsEmpty(manager, "opencode-go"));

        manager.Rollback(id);
        status = Assert.Single(manager.GetStatuses());
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.Equal("0.2.0", status.Config.PreviousVersion);
        Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
        Assert.True(status.RuntimeReady);
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id, "0.2.0")));

        var statusAfterRollback = manager.GetStatuses().Single();
        Assert.True(statusAfterRollback.RuntimeReady);
        manager.Uninstall(id);
        Assert.Empty(manager.GetStatuses());
        Assert.False(manager.BundledPluginInstalled);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "installed", id)));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "plugins", "previous", id)));
        Assert.True(ProviderIsEmpty(manager, "openrouter"));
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
            Assert.Equal(PluginManager.BundledPluginDisplayName, first.GetStatuses().Single().Name);
        }

        // Simulate an install created by an older app build that used the previous display name.
        var installedManifestPath = Path.Combine(temp.Path, "plugins", "installed", id, "0.1.0", PluginContract.PackageManifestFile);
        var installed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(installedManifestPath), JsonDefaults.Indented)!;
        installed.Name = "OpenCode Go session";
        File.WriteAllText(installedManifestPath, JsonSerializer.Serialize(installed, JsonDefaults.Indented));

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2, bundledDirectory: bundleDir);
        var status = Assert.Single(second.GetStatuses());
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
            var status = Assert.Single(second.GetStatuses());
            Assert.Equal("0.2.0", status.Config.Version);
            Assert.Equal("0.1.0", status.Config.PreviousVersion);
            Assert.False(status.Config.Enabled);
            Assert.Equal(new[] { "openrouter" }, status.Config.ProviderIds);
            Assert.False(status.RuntimeReady);
            second.SetEnabled(id, true);
            Assert.True(second.GetStatuses().Single().RuntimeReady);
        }
    }

    [Fact]
    public void Missing_bundled_plugin_is_reported_and_can_be_restored_later()
    {
        using var temp = new TempDirectory();
        var bundleDir = Path.Combine(temp.Path, "missing-bundled");
        var settings = new SettingsStore(temp.Path);
        using var manager = new PluginManager(settings, bundledDirectory: bundleDir);

        Assert.False(manager.BundledPluginInstalled);
        Assert.NotEmpty(manager.BundledStartupError);
        Assert.Empty(manager.GetStatuses());
        Assert.Throws<PluginInstallException>(() => manager.InstallBundledPlugin());

        FixturePackages.ClonePackageDirectory(FixturePackages.Bundled("0.1.0"), bundleDir);
        manager.InstallBundledPlugin();
        Assert.True(manager.BundledPluginInstalled);
        Assert.Empty(manager.BundledStartupError);
        var status = Assert.Single(manager.GetStatuses());
        Assert.True(status.Config.Enabled);
        Assert.True(status.RuntimeReady);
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
            Assert.Equal(new[] { PluginManager.BundledPluginId, "plugin-b", "plugin-a" }, first.GetStatuses().Select(s => s.Config.Id));
        }

        var settings2 = new SettingsStore(temp.Path);
        using var second = new PluginManager(settings2);
        var statuses = second.GetStatuses();
        Assert.Equal(new[] { PluginManager.BundledPluginId, "plugin-b", "plugin-a" }, statuses.Select(s => s.Config.Id));
        var a = statuses.Single(s => s.Config.Id == "plugin-a");
        Assert.False(a.Config.AllProviders);
        Assert.Equal(new[] { "openrouter" }, a.Config.ProviderIds);
        Assert.True(statuses.Single(s => s.Config.Id == "plugin-b").Config.AllProviders);

        using var pipeline = second.AcquirePipeline("openrouter");
        Assert.Equal(new[] { "plugin-b", "plugin-a" }, pipeline.PluginNames.Select(n => n.Split(' ')[2]));
        using var unmatched = second.AcquirePipeline("unmatched-provider");
        Assert.Equal(new[] { "plugin-b" }, unmatched.PluginNames.Select(n => n.Split(' ')[2]));
        Assert.True(a.RuntimeReady && second.GetStatuses().Single(s => s.Config.Id == "plugin-b").RuntimeReady);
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
        Assert.True(ProviderIsEmpty(host.Plugins, "test-provider"));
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
    public void Corrupt_state_file_is_backed_up_and_bundled_plugin_is_reseeded()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "plugins.json"), "{ not valid json");
        using var manager = new PluginManager(settings);

        Assert.Contains(Directory.GetFiles(temp.Path), file => file.Contains("plugins.json.corrupt-"));
        Assert.True(manager.BundledPluginInstalled);
        Assert.True(manager.GetStatuses().Single().RuntimeReady);
        Assert.Contains(manager.Logs.GetEntries(level: "error"), entry => entry.Hook == "state");
    }
}
