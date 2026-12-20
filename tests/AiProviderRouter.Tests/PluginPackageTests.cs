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
        var package = FixturePackages.Bundled();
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
        var package = FixturePackages.Bundled();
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
