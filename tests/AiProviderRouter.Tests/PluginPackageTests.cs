using System.IO.Compression;
using System.Text;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginPackageTests
{
    private static PluginManifest ValidManifest() => new()
    {
        Id = "example-plugin",
        Name = "Example plugin",
        Version = "1.2.3",
        Description = "Test plugin",
        ApiVersion = PluginContract.ApiVersion,
        Component = "example.wasm",
        Hooks = new List<string> { PluginHooks.OutgoingRequest },
        Permissions = new List<string> { PluginPermissions.RequestHeadersRead, PluginPermissions.RequestHeadersWrite },
    };

    [Fact]
    public void Valid_manifest_is_normalized_and_roundtrips()
    {
        var manifest = ValidManifest();
        manifest.Id = "  Example-Plugin  ";
        manifest.Hooks = new List<string> { " Outgoing-Request " };
        manifest.Permissions = new List<string> { " Request.Headers.Read ", "REQUEST.HEADERS.WRITE" };
        manifest.DefaultProviderIds = new List<string> { " OpenCode-Go " };
        manifest.Homepage = "https://example.com/plugin";

        var normalized = PluginPackageReader.ValidateManifest(manifest);
        Assert.Equal("example-plugin", normalized.Id);
        Assert.Equal("outgoing-request", normalized.Hooks[0]);
        Assert.Equal(PluginPermissions.RequestHeadersRead, normalized.Permissions[0]);
        Assert.Equal("opencode-go", normalized.DefaultProviderIds![0]);

        var json = Encoding.UTF8.GetString(PluginPackageReader.ReadManifestBytes(normalized));
        var reread = PluginPackageReader.ReadManifest(Encoding.UTF8.GetBytes(json));
        Assert.Equal("example-plugin", reread.Id);
        Assert.Equal(new[] { "opencode-go" }, reread.DefaultProviderIds);
    }

    public static IEnumerable<object[]> InvalidManifests()
    {
        yield return new object[] { "bad id", (Action<PluginManifest>)(m => m.Id = "Bad_ID") };
        yield return new object[] { "empty name", (Action<PluginManifest>)(m => m.Name = " ") };
        yield return new object[] { "name newline", (Action<PluginManifest>)(m => m.Name = "bad\nname") };
        yield return new object[] { "bad version", (Action<PluginManifest>)(m => m.Version = "1.0") };
        yield return new object[] { "api mismatch", (Action<PluginManifest>)(m => m.ApiVersion = "9.9.9") };
        yield return new object[] { "component traversal", (Action<PluginManifest>)(m => m.Component = "../x.wasm") };
        yield return new object[] { "component extension", (Action<PluginManifest>)(m => m.Component = "x.wat") };
        yield return new object[] { "no hooks", (Action<PluginManifest>)(m => m.Hooks.Clear()) };
        yield return new object[] { "unknown hook", (Action<PluginManifest>)(m => m.Hooks.Add("on-boot")) };
        yield return new object[] { "duplicate hook", (Action<PluginManifest>)(m => m.Hooks.Add(PluginHooks.OutgoingRequest)) };
        yield return new object[] { "unknown permission", (Action<PluginManifest>)(m => m.Permissions.Add("filesystem.write")) };
        yield return new object[] { "duplicate permission", (Action<PluginManifest>)(m => m.Permissions.Add(PluginPermissions.RequestHeadersRead)) };
        yield return new object[] { "write without read", (Action<PluginManifest>)(m => m.Permissions = new List<string> { PluginPermissions.RequestHeadersWrite }) };
        yield return new object[] { "body write without read", (Action<PluginManifest>)(m => m.Permissions.Add(PluginPermissions.RequestBodyWrite)) };
        yield return new object[] { "hook without permission", (Action<PluginManifest>)(m => m.Hooks.Add(PluginHooks.IncomingResponse)) };
        yield return new object[] { "bad homepage", (Action<PluginManifest>)(m => m.Homepage = "file:///c:/plugin") };
        yield return new object[] { "bad default provider", (Action<PluginManifest>)(m => m.DefaultProviderIds = new List<string> { "bad provider" }) };
        yield return new object[] { "duplicate default provider", (Action<PluginManifest>)(m => m.DefaultProviderIds = new List<string> { "a", "A" }) };
        yield return new object[] { "manifest schema", (Action<PluginManifest>)(m => m.SchemaVersion = 99) };
    }

    [Theory]
    [MemberData(nameof(InvalidManifests))]
    public void Invalid_manifests_are_rejected(string label, Action<PluginManifest> mutate)
    {
        _ = label;
        var manifest = ValidManifest();
        mutate(manifest);
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ValidateManifest(manifest));
    }

    public static IEnumerable<object[]> InvalidSettingDefinitions()
    {
        yield return new object[] { "bad key", (Action<PluginManifest>)(m => m.Settings[0].Key = "Bad Key") };
        yield return new object[] { "duplicate key", (Action<PluginManifest>)(m => m.Settings.Add(new PluginSettingDefinition { Key = "flag", Label = "Again", Type = "bool", DefaultValue = "true" })) };
        yield return new object[] { "unknown type", (Action<PluginManifest>)(m => m.Settings[0].Type = "number") };
        yield return new object[] { "bad bool default", (Action<PluginManifest>)(m => m.Settings[0].DefaultValue = "yes") };
        yield return new object[] { "string max length", (Action<PluginManifest>)(m => m.Settings[1].MaxLength = 0) };
        yield return new object[] { "long string default", (Action<PluginManifest>)(m => m.Settings[1].MaxLength = 3) };
        yield return new object[] { "newline default", (Action<PluginManifest>)(m => m.Settings[1].DefaultValue = "a\nb") };
        yield return new object[] { "bad visibility rule", (Action<PluginManifest>)(m => m.Settings[1].VisibleWhen = "flag") };
        yield return new object[] { "unknown visibility dependency", (Action<PluginManifest>)(m => m.Settings[1].VisibleWhen = "missing=true") };
        yield return new object[] { "self visibility", (Action<PluginManifest>)(m => m.Settings[1].VisibleWhen = "text=true") };
        yield return new object[] { "non-bool visibility", (Action<PluginManifest>)(m => m.Settings[1].VisibleWhen = "text=true") };
        yield return new object[] { "invalid visibility value", (Action<PluginManifest>)(m => m.Settings[1].VisibleWhen = "flag=maybe") };
    }

    [Fact]
    public void Settings_definitions_are_normalized_and_roundtrip_in_the_manifest()
    {
        var manifest = ValidManifest();
        manifest.Settings = new List<PluginSettingDefinition>
        {
            new()
            {
                Key = "flag",
                Label = "Enable thing",
                Description = "A boolean.",
                Type = "BOOL",
                DefaultValue = "TRUE",
            },
            new()
            {
                Key = "text",
                Label = "Text value",
                Type = "string",
                DefaultValue = "hello",
                MaxLength = 20,
                Required = true,
                VisibleWhen = "flag=true",
            },
        };

        var normalized = PluginPackageReader.ValidateManifest(manifest);
        Assert.Equal("bool", normalized.Settings[0].Type);
        Assert.Equal("true", normalized.Settings[0].DefaultValue);
        Assert.Equal(0, normalized.Settings[0].MaxLength);
        Assert.Equal("flag=true", normalized.Settings[1].VisibleWhen);
        Assert.True(normalized.Settings[1].Required);

        var json = Encoding.UTF8.GetString(PluginPackageReader.ReadManifestBytes(normalized));
        Assert.Contains("\"default\": \"true\"", json);
        var reread = PluginPackageReader.ReadManifest(Encoding.UTF8.GetBytes(json));
        Assert.Equal(2, reread.Settings.Count);
        Assert.Equal("text", reread.Settings[1].Key);
        Assert.Equal("flag=true", reread.Settings[1].VisibleWhen);

        var values = PluginSettings.Merge(reread, null, new Dictionary<string, string> { ["text"] = "custom" });
        Assert.Equal("true", values["flag"]);
        Assert.Equal("custom", values["text"]);
    }

    [Theory]
    [MemberData(nameof(InvalidSettingDefinitions))]
    public void Invalid_setting_definitions_are_rejected(string label, Action<PluginManifest> mutate)
    {
        _ = label;
        var manifest = ValidManifest();
        manifest.Settings = new List<PluginSettingDefinition>
        {
            new() { Key = "flag", Label = "Flag", Type = "bool", DefaultValue = "true", MaxLength = 0 },
            new() { Key = "text", Label = "Text", Type = "string", DefaultValue = "hello", MaxLength = 20, VisibleWhen = "flag=true" },
        };
        mutate(manifest);
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ValidateManifest(manifest));
    }

    [Fact]
    public void Settings_values_enforce_types_visibility_and_required_fields()
    {
        var manifest = ValidManifest();
        manifest.Settings = new List<PluginSettingDefinition>
        {
            new() { Key = "flag", Label = "Flag", Type = "bool", DefaultValue = "true", MaxLength = 0 },
            new() { Key = "text", Label = "Text value", Type = "string", DefaultValue = "hello", MaxLength = 10, Required = true, VisibleWhen = "flag=true" },
        };
        manifest = PluginPackageReader.ValidateManifest(manifest);

        var defaults = PluginSettings.Merge(manifest);
        Assert.Equal("true", defaults["flag"]);
        Assert.Equal("hello", defaults["text"]);

        var hidden = PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["flag"] = "false", ["text"] = string.Empty });
        Assert.Equal(string.Empty, hidden["text"]);

        var required = Assert.Throws<PluginSettingsException>(() =>
            PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["flag"] = "true", ["text"] = "  " }));
        Assert.Contains("required", required.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<PluginSettingsException>(() =>
            PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["flag"] = "maybe" }));
        Assert.Throws<PluginSettingsException>(() =>
            PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["text"] = "line1\nline2" }));
        Assert.Throws<PluginSettingsException>(() =>
            PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["text"] = new string('x', 11) }));
        Assert.Throws<PluginSettingsException>(() =>
            PluginSettings.Merge(manifest, null, new Dictionary<string, string> { ["unknown"] = "x" }, rejectUnknown: true));
    }

    [Fact]
    public void Provider_kind_manifests_are_validated_separately_from_transform_plugins()
    {
        var package = FixturePackages.CommonProviders();
        Assert.Equal("0.2.0", package.Manifest.Version);
        Assert.Equal(PluginKinds.Provider, package.Manifest.Kind);
        Assert.Empty(package.Manifest.Hooks);
        Assert.Empty(package.Manifest.Permissions);
        Assert.Null(package.Manifest.DefaultProviderIds);

        PluginManifest ProviderManifest(Action<PluginManifest>? mutate = null)
        {
            var manifest = ValidManifest();
            manifest.Kind = PluginKinds.Provider;
            manifest.Hooks.Clear();
            manifest.Permissions.Clear();
            mutate?.Invoke(manifest);
            return manifest;
        }

        var valid = PluginPackageReader.ValidateManifest(ProviderManifest());
        Assert.Equal(PluginKinds.Provider, valid.Kind);

        Assert.Throws<PluginPackageException>(() =>
            PluginPackageReader.ValidateManifest(ProviderManifest(m => m.Hooks.Add(PluginHooks.OutgoingRequest))));
        Assert.Throws<PluginPackageException>(() =>
            PluginPackageReader.ValidateManifest(ProviderManifest(m => m.Permissions.Add(PluginPermissions.RequestHeadersRead))));
        Assert.Throws<PluginPackageException>(() =>
            PluginPackageReader.ValidateManifest(ProviderManifest(m => m.DefaultProviderIds = new List<string> { "opencode-go" })));
        Assert.Throws<PluginPackageException>(() =>
            PluginPackageReader.ValidateManifest(ProviderManifest(m => m.Kind = "catalog")));

        var transform = ValidManifest();
        transform.Kind = string.Empty;
        Assert.Equal(PluginKinds.Transform, PluginPackageReader.ValidateManifest(transform).Kind);
    }

    [Fact]
    public void Component_header_must_be_a_component_not_a_core_module()
    {
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ValidateComponentHeader(Array.Empty<byte>()));
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ValidateComponentHeader(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ValidateComponentHeader(new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 }));
        PluginPackageReader.ValidateComponentHeader(new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x0d, 0x00, 0x01, 0x00 });
    }

    [Fact]
    public void Directory_wasm_sidecar_and_zip_root_packages_are_read()
    {
        using var temp = new TempDirectory();
        var package = FixturePackages.OpenCodeGoSession();
        var directory = FixturePackages.ClonePackageDirectory(package, Path.Combine(temp.Path, "package"));

        var fromDirectory = PluginPackageReader.ReadFromDirectory(directory);
        var fromWasm = PluginPackageReader.ReadWasmWithSidecar(Path.Combine(directory, package.Manifest.Component));
        var fromFile = PluginPackageReader.ReadFile(Path.Combine(directory, package.Manifest.Component));

        Assert.Equal(package.Manifest.Id, fromDirectory.Manifest.Id);
        Assert.Equal(package.ComponentSha256, fromDirectory.ComponentSha256);
        Assert.Equal(package.ComponentSha256, fromWasm.ComponentSha256);
        Assert.Equal(package.ComponentSha256, fromFile.ComponentSha256);
        Assert.Equal("local-wasm", fromFile.SourceKind);

        var zipPath = Path.Combine(temp.Path, "plugin.zip");
        CreateZip(zipPath, new[]
        {
            (PluginContract.PackageManifestFile, File.ReadAllBytes(Path.Combine(directory, PluginContract.PackageManifestFile))),
            (package.Manifest.Component, package.ComponentBytes),
            ("README.md", Encoding.UTF8.GetBytes("ignored")),
        });
        var fromZip = PluginPackageReader.ReadArchive(zipPath);
        Assert.Equal(package.ComponentSha256, fromZip.ComponentSha256);
        Assert.Equal("local-archive", fromZip.SourceKind);

        var singleFolderZip = Path.Combine(temp.Path, "single-folder.aiprplugin");
        CreateZip(singleFolderZip, new[]
        {
            ("package/" + PluginContract.PackageManifestFile, File.ReadAllBytes(Path.Combine(directory, PluginContract.PackageManifestFile))),
            ("package/" + package.Manifest.Component, package.ComponentBytes),
        });
        Assert.Equal(package.ComponentSha256, PluginPackageReader.ReadFile(singleFolderZip).ComponentSha256);
    }

    [Fact]
    public void Zip_traversal_and_missing_or_mismatched_parts_are_rejected()
    {
        using var temp = new TempDirectory();
        var package = FixturePackages.OpenCodeGoSession();
        var manifestBytes = PluginPackageReader.ReadManifestBytes(package.Manifest);

        var traversalZip = Path.Combine(temp.Path, "traversal.zip");
        CreateZip(traversalZip, new[]
        {
            ("../evil.txt", Encoding.UTF8.GetBytes("evil")),
            (PluginContract.PackageManifestFile, manifestBytes),
            (package.Manifest.Component, package.ComponentBytes),
        });
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadArchive(traversalZip));

        var missingComponentZip = Path.Combine(temp.Path, "missing-component.zip");
        CreateZip(missingComponentZip, new[] { (PluginContract.PackageManifestFile, manifestBytes) });
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadArchive(missingComponentZip));

        var missingManifestZip = Path.Combine(temp.Path, "missing-manifest.zip");
        CreateZip(missingManifestZip, new[] { (package.Manifest.Component, package.ComponentBytes) });
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadArchive(missingManifestZip));

        var directory = FixturePackages.ClonePackageDirectory(package, Path.Combine(temp.Path, "mismatch"));
        var otherWasm = Path.Combine(directory, "other.wasm");
        File.WriteAllBytes(otherWasm, package.ComponentBytes);
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadWasmWithSidecar(otherWasm));

        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadFile(Path.Combine(directory, "missing.zip")));
        var text = Path.Combine(directory, "plugin.txt");
        File.WriteAllText(text, "not a plugin");
        Assert.Throws<PluginPackageException>(() => PluginPackageReader.ReadFile(text));
    }

    [Fact]
    public void Semantic_versions_follow_semver_precedence()
    {
        Assert.True(PluginVersion.TryParse("1.0.0", out var stable));
        Assert.True(PluginVersion.TryParse("1.0.0-alpha.1", out var alpha1));
        Assert.True(PluginVersion.TryParse("1.0.0-alpha.2", out var alpha2));
        Assert.True(PluginVersion.TryParse("1.0.0-beta", out var beta));
        Assert.True(PluginVersion.TryParse("1.0.0+build.5", out var build));
        Assert.False(PluginVersion.TryParse("1.0", out _));

        Assert.True(alpha1.CompareTo(alpha2) < 0);
        Assert.True(alpha2.CompareTo(beta) < 0);
        Assert.True(beta.CompareTo(stable) < 0);
        Assert.Equal(0, stable.CompareTo(build));
        Assert.True(stable.CompareTo(alpha1) > 0);
    }

    private static void CreateZip(string path, IEnumerable<(string Name, byte[] Bytes)> entries)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var entryStream = entry.Open();
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }
}
