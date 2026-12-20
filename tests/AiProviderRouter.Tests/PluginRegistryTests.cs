using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginRegistryTests
{
    private static HttpClient ClientFor(FakeOciRegistry registry) => new(registry);

    private static PluginRegistryService CreateService(
        PluginTestHost host,
        FakeOciRegistry fake,
        HttpClient? http = null)
    {
        var store = new PluginRegistryStore(host.Temp.Path);
        return new PluginRegistryService(host.Settings, host.Plugins, http ?? ClientFor(fake), store);
    }

    [Fact]
    public void Registry_reference_normalization_and_validation()
    {
        Assert.Equal(
            "https://ghcr.io/gitdonohue/aiproviderrouter/plugins",
            PluginRegistryReference.Normalize("ghcr.io/gitdonohue/aiproviderrouter/plugins"));
        Assert.Equal(
            "https://ghcr.io/gitdonohue/aiproviderrouter/plugins",
            PluginRegistryReference.Normalize("  https://GHCR.io/gitdonohue/aiproviderrouter/plugins/  "));
        Assert.Equal(
            "http://127.0.0.1:5000/team/plugins",
            PluginRegistryReference.Normalize("http://127.0.0.1:5000/team/plugins"));

        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize(" "));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("ftp://example.com/plugins"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://user:pass@example.com/plugins"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com/Plugins"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com/plugins/../other"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com/plugins\\other"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com/plugins?x=1"));
        Assert.Throws<PluginRegistryException>(() => PluginRegistryReference.Normalize("https://example.com/plugins#frag"));

        Assert.True(PluginRegistryReference.IsValidCatalogTag("catalog"));
        Assert.True(PluginRegistryReference.IsValidCatalogTag("v1.2_catalog-beta"));
        Assert.False(PluginRegistryReference.IsValidCatalogTag(""));
        Assert.False(PluginRegistryReference.IsValidCatalogTag("../catalog"));
    }

    [Fact]
    public void Registry_store_is_empty_by_default_and_project_catalog_is_opt_in()
    {
        using var temp = new TempDirectory();
        var logs = new PluginLogStore(temp.Path);
        var store = new PluginRegistryStore(temp.Path, logs: logs);
        Assert.Empty(store.GetRegistries());
        Assert.False(File.Exists(store.FilePath));

        var defaultRegistry = store.AddDefaultRegistry();
        Assert.Equal(PluginRegistryContract.DefaultId, defaultRegistry.Id);
        Assert.Equal(PluginRegistryContract.DefaultName, defaultRegistry.Name);
        Assert.Equal("https://ghcr.io/gitdonohue/aiproviderrouter/plugins", defaultRegistry.Reference);
        Assert.Equal("catalog", defaultRegistry.CatalogTag);
        Assert.False(defaultRegistry.HasCredentials);
        Assert.Single(store.GetRegistries());

        // A second opt-in is idempotent.
        Assert.Equal(defaultRegistry.Id, store.AddDefaultRegistry().Id);
        Assert.Single(store.GetRegistries());

        var custom = store.Add(
            "Team OCI!",
            "registry.example.test/team/plugins",
            "builder",
            "super-secret-token",
            "stable");
        Assert.Equal("team-oci", custom.Id);
        Assert.Equal("https://registry.example.test/team/plugins", custom.Reference);
        Assert.Equal("stable", custom.CatalogTag);
        Assert.True(custom.HasCredentials);

        var json = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("super-secret-token", json, StringComparison.Ordinal);
        Assert.Contains("\"protectedToken\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("defaultRegistrySeeded", json, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<PluginRegistryException>(() =>
            store.Add("Duplicate reference", "registry.example.test/team/plugins"));
        Assert.Throws<PluginRegistryException>(() =>
            store.Add("Incomplete", "registry.example.test/other", username: "user"));
        Assert.Throws<PluginRegistryException>(() =>
            store.Add("Bad tag", "registry.example.test/other", catalogTag: "../../bad"));
        Assert.Throws<PluginRegistryException>(() =>
            store.Add("", "registry.example.test/other"));
        Assert.Throws<PluginRegistryException>(() =>
            store.Add("Bad ref", "https://user:pass@registry.example.test/other"));

        store.Remove(custom.Id);
        Assert.Single(store.GetRegistries());
        store.Remove(PluginRegistryContract.DefaultId);
        Assert.Empty(store.GetRegistries());

        var second = new PluginRegistryStore(temp.Path, logs: logs);
        Assert.Empty(second.GetRegistries());
        var optedIn = second.AddDefaultRegistry();
        Assert.Equal(PluginRegistryContract.DefaultId, optedIn.Id);
        Assert.Single(second.GetRegistries());

        var third = new PluginRegistryStore(temp.Path, logs: logs);
        Assert.Equal(PluginRegistryContract.DefaultId, Assert.Single(third.GetRegistries()).Id);
    }

    [Fact]
    public void Corrupt_registry_state_is_backed_up_and_reset_without_auto_seeding()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "registries.json"), "{ not valid json");
        var logs = new PluginLogStore(temp.Path);
        var store = new PluginRegistryStore(temp.Path, logs: logs);

        Assert.Empty(store.GetRegistries());
        Assert.Contains(Directory.GetFiles(temp.Path), file => file.Contains("registries.json.corrupt-"));
        Assert.Contains(logs.GetEntries(level: "error"), entry => entry.Hook == "registry");
        var rewritten = JsonSerializer.Deserialize<PluginRegistryStateDocument>(
            File.ReadAllText(store.FilePath),
            JsonDefaults.Indented)!;
        Assert.Equal(PluginRegistryContract.SchemaVersion, rewritten.SchemaVersion);
        Assert.Empty(rewritten.Registries);
    }

    [Fact]
    public void Upgrade_removes_previously_auto_seeded_default_registry_but_keeps_custom_registries()
    {
        using var temp = new TempDirectory();
        var now = DateTimeOffset.UtcNow;
        var legacy = new
        {
            schemaVersion = 1,
            defaultRegistrySeeded = true,
            registries = new object[]
            {
                new
                {
                    id = PluginRegistryContract.DefaultId,
                    name = PluginRegistryContract.DefaultName,
                    reference = "https://ghcr.io/gitdonohue/aiproviderrouter/plugins",
                    catalogTag = PluginRegistryContract.DefaultCatalogTag,
                    username = "",
                    protectedToken = "",
                    addedAtUtc = now,
                    updatedAtUtc = now,
                },
                new
                {
                    id = "team-oci",
                    name = "Team OCI",
                    reference = "https://registry.example.test/team/plugins",
                    catalogTag = "stable",
                    username = "",
                    protectedToken = "",
                    addedAtUtc = now,
                    updatedAtUtc = now,
                },
            },
        };
        File.WriteAllText(
            Path.Combine(temp.Path, "registries.json"),
            JsonSerializer.Serialize(legacy, JsonDefaults.Indented));

        var logs = new PluginLogStore(temp.Path);
        var store = new PluginRegistryStore(temp.Path, logs: logs);
        var remaining = Assert.Single(store.GetRegistries());
        Assert.Equal("team-oci", remaining.Id);
        Assert.Equal("https://registry.example.test/team/plugins", remaining.Reference);
        Assert.Contains(logs.GetEntries(level: "info"), entry =>
            entry.Hook == "registry" && entry.Message.Contains("opt-in", StringComparison.OrdinalIgnoreCase));

        var savedText = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("defaultRegistrySeeded", savedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PluginRegistryContract.DefaultReference, savedText, StringComparison.OrdinalIgnoreCase);
        var saved = JsonSerializer.Deserialize<PluginRegistryStateDocument>(savedText, JsonDefaults.Indented)!;
        Assert.Equal(PluginRegistryContract.SchemaVersion, saved.SchemaVersion);
        Assert.Equal("team-oci", Assert.Single(saved.Registries).Id);

        // Opting in again restores the project catalog alongside the custom registry.
        Assert.Equal(PluginRegistryContract.DefaultId, store.AddDefaultRegistry().Id);
        Assert.Equal(2, store.GetRegistries().Count);
    }

    [Fact]
    public async Task Service_defaults_to_no_registries_and_makes_no_network_calls_until_opted_in()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        using var http = ClientFor(fake);
        var store = new PluginRegistryStore(host.Temp.Path);
        using var service = new PluginRegistryService(host.Settings, host.Plugins, http, store);

        Assert.Empty(service.GetRegistries());
        var snapshot = await service.DiscoverAsync();
        Assert.Empty(snapshot.Registries);
        Assert.Empty(fake.Requests);

        var optedIn = service.AddDefaultRegistry();
        Assert.Equal(PluginRegistryContract.DefaultId, optedIn.Id);
        Assert.Equal("https://ghcr.io/gitdonohue/aiproviderrouter/plugins", optedIn.Reference);
        Assert.Single(service.GetRegistries());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Discovery_fetches_catalog_latest_version_and_plugin_package()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        var package02 = FixturePackages.TestTransform(version: "0.2.0");
        fake.PublishPlugin("org/plugins", package02);
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        var added = service.AddRegistry("Test registry", "registry.test/org/plugins", catalogTag: "catalog");
        Assert.Equal("https://registry.test/org/plugins", added.Reference);

        var snapshot = await service.DiscoverAsync();
        var check = Assert.Single(snapshot.Registries);
        Assert.Null(check.Error);
        var entry = Assert.Single(check.Plugins);
        Assert.Equal("test-transform", entry.Id);
        Assert.Equal("0.2.0", entry.Version);
        Assert.Equal("Test transform", entry.Name);
        Assert.Equal(PluginKinds.Transform, entry.Kind);
        Assert.StartsWith("sha256:", entry.Digest);

        var discovered = Assert.Single(snapshot.LatestPlugins());
        var fetched = await service.FetchPackageAsync(check.Registry, entry);
        Assert.Equal("oci", fetched.SourceKind);
        Assert.Equal(package02.Manifest.Id, fetched.Manifest.Id);
        Assert.Equal("0.2.0", fetched.Manifest.Version);
        Assert.Equal(package02.ComponentSha256, fetched.ComponentSha256);
        Assert.Equal(package02.ComponentBytes, fetched.ComponentBytes);
        Assert.Equal(
            $"https://registry.test/org/plugins/test-transform@{entry.Digest}",
            fetched.SourceLocation);

        var status = host.Plugins.Install(fetched);
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.Equal("oci", status.Config.SourceKind);
        Assert.True(status.RuntimeReady);
        Assert.Contains(entry.Digest, status.Config.SourceLocation);
    }

    [Fact]
    public async Task Discovery_reports_registry_errors_without_hiding_reachable_registries()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Broken", "broken.test/org/plugins");
        service.AddRegistry("Good", "registry.test/org/plugins");

        var snapshot = await service.DiscoverAsync();
        Assert.Equal(2, snapshot.Registries.Count);
        var broken = snapshot.Registries.Single(result => result.Registry.Name == "Broken");
        Assert.NotNull(broken.Error);
        Assert.Contains("not found", broken.Error, StringComparison.OrdinalIgnoreCase);
        var good = snapshot.Registries.Single(result => result.Registry.Name == "Good");
        Assert.Null(good.Error);
        var entry = Assert.Single(snapshot.LatestPlugins());
        Assert.Equal("Good", entry.Registry.Name);
        Assert.Equal("test-transform", entry.Entry.Id);
        Assert.Contains(host.Plugins.Logs.GetEntries(level: "warn"), log => log.Hook == "registry" && log.Message.Contains("Broken"));
    }

    [Fact]
    public async Task Registry_bearer_challenge_uses_credentials_and_caches_tokens()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry
        {
            RequireBearer = true,
            RequireTokenBasic = true,
            ExpectedBearer = "oci-test-token",
            ExpectedUsername = "octocat",
            ExpectedPassword = "s3cret",
        };
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Private", "registry.test/org/plugins", "octocat", "s3cret");

        var snapshot = await service.DiscoverAsync();
        var check = Assert.Single(snapshot.Registries);
        Assert.Null(check.Error);
        var entry = Assert.Single(check.Plugins);
        var fetched = await service.FetchPackageAsync(check.Registry, entry);
        Assert.Equal("test-transform", fetched.Manifest.Id);

        // One token per repository: the catalog repository, then the plugin repository
        // (reused for its manifest and component blobs).
        Assert.Equal(2, fake.TokenCalls);
        var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("octocat:s3cret"));
        Assert.Equal(expectedBasic, fake.LastTokenAuthorization);
        Assert.Contains("service=registry.test", fake.LastTokenQuery);
        Assert.Contains("scope=repository%3Aorg%2Fplugins%2Ftest-transform%3Apull", fake.LastTokenQuery);
        Assert.All(
            fake.Requests.Where(request => request.Url.Contains("/v2/org/plugins/test-transform/blobs/", StringComparison.Ordinal)),
            request => Assert.Equal("Bearer oci-test-token", request.Authorization));

        fake.RequireTokenBasic = true;
        using var wrongHost = new PluginTestHost();
        using var wrongHttp = ClientFor(fake);
        using var wrongService = CreateService(wrongHost, fake, wrongHttp);
        wrongService.AddRegistry("Wrong", "registry.test/org/plugins", "octocat", "wrong-password");
        var failed = await wrongService.DiscoverAsync();
        var failedCheck = Assert.Single(failed.Registries);
        Assert.NotNull(failedCheck.Error);
        Assert.Contains("authentication failed", failedCheck.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_basic_challenge_uses_configured_credentials()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry
        {
            RequireBasic = true,
            ExpectedUsername = "octocat",
            ExpectedPassword = "s3cret",
        };
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Basic", "registry.test/org/plugins", "octocat", "s3cret");
        var snapshot = await service.DiscoverAsync();
        var check = Assert.Single(snapshot.Registries);
        Assert.Null(check.Error);
        var fetched = await service.FetchPackageAsync(check.Registry, Assert.Single(check.Plugins));
        Assert.Equal("0.1.0", fetched.Manifest.Version);

        using var anonymousHost = new PluginTestHost();
        using var anonymousHttp = ClientFor(fake);
        using var anonymousService = CreateService(anonymousHost, fake, anonymousHttp);
        anonymousService.AddRegistry("Anonymous", "registry.test/org/plugins");
        var anonymousSnapshot = await anonymousService.DiscoverAsync();
        var anonymousCheck = Assert.Single(anonymousSnapshot.Registries);
        Assert.NotNull(anonymousCheck.Error);
        Assert.Contains("requires authentication", anonymousCheck.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_rejects_tampered_blobs_and_invalid_catalogs()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        var package = FixturePackages.TestTransform(version: "0.1.0");
        fake.PublishPlugin("org/plugins", package);
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Test", "registry.test/org/plugins");
        var snapshot = await service.DiscoverAsync();
        var entry = Assert.Single(snapshot.LatestPlugins()).Entry;

        // Same length, different bytes: the component descriptor digest must not match.
        var componentDigest = "sha256:" + package.ComponentSha256;
        var tampered = package.ComponentBytes.ToArray();
        tampered[^1] ^= 0xFF;
        fake.PutBlob("org/plugins/test-transform", componentDigest, tampered);
        var tamperError = await Assert.ThrowsAsync<PluginRegistryException>(() =>
            service.FetchPackageAsync(snapshot.Registries[0].Registry, entry));
        Assert.Contains("SHA-256 digest", tamperError.Message, StringComparison.OrdinalIgnoreCase);

        // Restore the component and corrupt the catalog schema instead.
        fake.PutBlob("org/plugins/test-transform", componentDigest, package.ComponentBytes);
        fake.PublishCatalog(
            "org/plugins",
            catalogJson: JsonSerializer.SerializeToUtf8Bytes(
                new PluginCatalogDocument { SchemaVersion = 99, Plugins = new List<PluginCatalogEntry>() },
                JsonDefaults.Compact));
        var invalidSnapshot = await service.DiscoverAsync();
        var invalidCheck = Assert.Single(invalidSnapshot.Registries);
        Assert.NotNull(invalidCheck.Error);
        Assert.Contains("schemaVersion", invalidCheck.Error, StringComparison.OrdinalIgnoreCase);

        // Catalog metadata that does not match the signed/pinned artifact manifest is rejected.
        var mismatched = new PluginCatalogDocument
        {
            SchemaVersion = 1,
            Plugins = new List<PluginCatalogEntry>
            {
                new()
                {
                    Id = entry.Id,
                    Name = entry.Name,
                    Version = "9.9.9",
                    Description = "Mismatched catalog version.",
                    Kind = entry.Kind,
                    Digest = entry.Digest,
                },
            },
        };
        fake.PublishCatalog(
            "org/plugins",
            catalogJson: JsonSerializer.SerializeToUtf8Bytes(mismatched, JsonDefaults.Compact));
        var mismatchSnapshot = await service.DiscoverAsync();
        var mismatchEntry = Assert.Single(Assert.Single(mismatchSnapshot.Registries).Plugins);
        var mismatchError = await Assert.ThrowsAsync<PluginRegistryException>(() =>
            service.FetchPackageAsync(mismatchSnapshot.Registries[0].Registry, mismatchEntry));
        Assert.Contains("does not match", mismatchError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_rejects_manifest_with_wrong_digest_or_media_type()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        var package = FixturePackages.TestTransform(version: "0.1.0");
        fake.PublishPlugin("org/plugins", package);
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Test", "registry.test/org/plugins");
        var snapshot = await service.DiscoverAsync();
        var entry = Assert.Single(snapshot.LatestPlugins()).Entry;

        // Publish a new manifest digest with the wrong config media type and point the catalog at it.
        var originalManifest = fake.GetManifest("org/plugins/test-transform", "0.1.0")!;
        var manifestNode = JsonNode.Parse(originalManifest)!.AsObject();
        manifestNode["config"]!["mediaType"] = "application/octet-stream";
        var mutatedManifest = Encoding.UTF8.GetBytes(manifestNode.ToJsonString(JsonDefaults.Compact));
        var mutatedDigest = "sha256:" + PluginPackageReader.Sha256Hex(mutatedManifest);
        fake.PutManifest("org/plugins/test-transform", mutatedDigest, mutatedManifest);
        fake.PublishCatalog(
            "org/plugins",
            catalogJson: JsonSerializer.SerializeToUtf8Bytes(
                new PluginCatalogDocument
                {
                    SchemaVersion = 1,
                    Plugins = new List<PluginCatalogEntry>
                    {
                        new()
                        {
                            Id = entry.Id,
                            Name = entry.Name,
                            Version = entry.Version,
                            Description = entry.Description,
                            Kind = entry.Kind,
                            Digest = mutatedDigest,
                        },
                    },
                },
                JsonDefaults.Compact));
        var mediaSnapshot = await service.DiscoverAsync();
        var mediaEntry = Assert.Single(Assert.Single(mediaSnapshot.Registries).Plugins);
        var error = await Assert.ThrowsAsync<PluginRegistryException>(() =>
            service.FetchPackageAsync(mediaSnapshot.Registries[0].Registry, mediaEntry));
        Assert.Contains("manifest", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("media type", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_add_remove_persists_and_updates_snapshot()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        var store = new PluginRegistryStore(host.Temp.Path);
        using (var service = new PluginRegistryService(host.Settings, host.Plugins, http, store))
        {
            var added = service.AddRegistry("Test", "registry.test/org/plugins");
            var snapshot = await service.DiscoverAsync();
            Assert.Single(service.Snapshot!.LatestPlugins());
            service.RemoveRegistry(added.Id);
            Assert.Empty(service.GetRegistries());
            Assert.Empty(service.Snapshot!.Registries);
        }

        var reopened = new PluginRegistryStore(host.Temp.Path);
        Assert.Empty(reopened.GetRegistries());
    }

    [Fact]
    public async Task Auto_update_installs_safe_updates_and_skips_permission_escalations()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Test", "registry.test/org/plugins");
        var initial = await service.DiscoverAsync();
        var initialEntry = Assert.Single(initial.LatestPlugins());
        host.Plugins.Install(await service.FetchPackageAsync(initialEntry.Registry, initialEntry.Entry));
        Assert.Equal("0.1.0", host.Plugins.GetStatuses().Single(status => status.Config.Id == "test-transform").Config.Version);

        host.Settings.Update(settings => settings.AutoUpdatePlugins = true);
        var update = FixturePackages.TestTransform(version: "0.2.0");
        fake.PublishPlugin("org/plugins", update);
        fake.PublishCatalog("org/plugins");
        var applied = await service.RunAutoUpdatesAsync();
        var record = Assert.Single(applied.Updated);
        Assert.Equal("test-transform", record.PluginId);
        Assert.Equal("0.1.0", record.FromVersion);
        Assert.Equal("0.2.0", record.ToVersion);
        Assert.Empty(applied.Skipped);
        Assert.Empty(applied.Failed);
        var status = host.Plugins.GetStatuses().Single(item => item.Config.Id == "test-transform");
        Assert.Equal("0.2.0", status.Config.Version);
        Assert.Equal("0.1.0", status.Config.PreviousVersion);
        Assert.Equal("oci", status.Config.SourceKind);
        Assert.True(status.RuntimeReady);

        var escalation = FixturePackages.TestTransform(
            version: "0.3.0",
            mutate: manifest => manifest.Permissions.Add(PluginPermissions.SensitiveHeaders));
        fake.PublishPlugin("org/plugins", escalation);
        fake.PublishCatalog("org/plugins");
        var skipped = await service.RunAutoUpdatesAsync();
        Assert.Empty(skipped.Updated);
        var skippedRecord = Assert.Single(skipped.Skipped);
        Assert.Equal("0.2.0", skippedRecord.FromVersion);
        Assert.Equal("0.3.0", skippedRecord.ToVersion);
        Assert.Contains("new permissions", skippedRecord.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("0.2.0", host.Plugins.GetStatuses().Single(item => item.Config.Id == "test-transform").Config.Version);
        Assert.Contains(host.Plugins.Logs.GetEntries(level: "warn", pluginId: "test-transform"), entry => entry.Hook == "registry-update");

        // A manual update previews the added permission and only installs when approved.
        var snapshot = await service.DiscoverAsync();
        var candidate = Assert.Single(snapshot.LatestPlugins());
        var manualPackage = await service.FetchPackageAsync(candidate.Registry, candidate.Entry);
        var preview = host.Plugins.Inspect(manualPackage);
        Assert.True(preview.IsUpdate);
        Assert.Contains(PluginPermissions.SensitiveHeaders, preview.AddedPermissions);
        Assert.Throws<PluginInstallException>(() => host.Plugins.Install(manualPackage));
        var approved = host.Plugins.Install(manualPackage, approveAddedPermissions: true);
        Assert.Equal("0.3.0", approved.Config.Version);
        Assert.Contains(PluginPermissions.SensitiveHeaders, approved.Config.ApprovedPermissions);
    }

    [Fact]
    public async Task Auto_update_is_off_by_default_and_makes_no_network_calls()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Test", "registry.test/org/plugins");
        Assert.False(host.Settings.Current.AutoUpdatePlugins);

        var result = await service.RunAutoUpdatesAsync();
        Assert.Empty(result.Updated);
        Assert.Empty(result.Skipped);
        Assert.Empty(result.Failed);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Auto_update_reports_download_failures_without_changing_installed_plugin()
    {
        using var host = new PluginTestHost();
        var fake = new FakeOciRegistry();
        fake.PublishPlugin("org/plugins", FixturePackages.TestTransform(version: "0.1.0"));
        fake.PublishCatalog("org/plugins");

        using var http = ClientFor(fake);
        using var service = CreateService(host, fake, http);
        service.AddRegistry("Test", "registry.test/org/plugins");
        var initial = await service.DiscoverAsync();
        var initialEntry = Assert.Single(initial.LatestPlugins());
        host.Plugins.Install(await service.FetchPackageAsync(initialEntry.Registry, initialEntry.Entry));
        host.Settings.Update(settings => settings.AutoUpdatePlugins = true);

        var update = FixturePackages.TestTransform(version: "0.2.0");
        fake.PublishPlugin("org/plugins", update);
        fake.PublishCatalog("org/plugins");
        // Corrupt the component blob after publishing.
        var digest = "sha256:" + update.ComponentSha256;
        var tampered = update.ComponentBytes.ToArray();
        tampered[^1] ^= 0xFF;
        fake.PutBlob("org/plugins/test-transform", digest, tampered);

        var result = await service.RunAutoUpdatesAsync();
        Assert.Empty(result.Updated);
        Assert.Empty(result.Skipped);
        var failure = Assert.Single(result.Failed);
        Assert.Equal("0.2.0", failure.ToVersion);
        var status = host.Plugins.GetStatuses().Single(item => item.Config.Id == "test-transform");
        Assert.Equal("0.1.0", status.Config.Version);
        Assert.True(status.RuntimeReady);
        Assert.Contains(host.Plugins.Logs.GetEntries(level: "error", pluginId: "test-transform"), entry => entry.Hook == "registry-update");
    }

    [Fact]
    public async Task Snapshot_prefers_highest_version_across_registries()
    {
        var check1 = new PluginRegistryCheckResult
        {
            Registry = new PluginRegistry { Id = "one", Name = "One", Reference = "https://one.test/plugins" },
            Plugins = new[]
            {
                new PluginCatalogEntry { Id = "demo", Name = "Demo", Version = "0.2.0", Kind = "transform", Digest = "sha256:" + new string('a', 64) },
                new PluginCatalogEntry { Id = "demo", Name = "Demo", Version = "0.3.0", Kind = "transform", Digest = "sha256:" + new string('b', 64) },
            },
        };
        var check2 = new PluginRegistryCheckResult
        {
            Registry = new PluginRegistry { Id = "two", Name = "Two", Reference = "https://two.test/plugins" },
            Plugins = new[]
            {
                new PluginCatalogEntry { Id = "demo", Name = "Demo", Version = "0.3.0", Kind = "transform", Digest = "sha256:" + new string('c', 64) },
            },
        };
        var snapshot = new PluginDiscoverySnapshot { Registries = new[] { check1, check2 } };
        var selected = Assert.Single(snapshot.LatestPlugins());
        Assert.Equal("one", selected.Registry.Id);
        Assert.Equal("0.3.0", selected.Entry.Version);

        var higherSecond = new PluginDiscoverySnapshot
        {
            Registries = new[]
            {
                check1,
                new PluginRegistryCheckResult
                {
                    Registry = check2.Registry,
                    Plugins = new[]
                    {
                        new PluginCatalogEntry { Id = "demo", Name = "Demo", Version = "0.4.0", Kind = "transform", Digest = "sha256:" + new string('d', 64) },
                    },
                },
            },
        };
        var best = Assert.Single(higherSecond.LatestPlugins());
        Assert.Equal("two", best.Registry.Id);
        Assert.Equal("0.4.0", best.Entry.Version);
    }
}
