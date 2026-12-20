using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

internal static class FixturePackages
{
    public static string BundledPluginDirectory =>
        Path.Combine(AppContext.BaseDirectory, "plugins", PluginManager.BundledPluginId);

    public static string BundledHeaderInjectionDirectory =>
        Path.Combine(AppContext.BaseDirectory, "plugins", PluginManager.HeaderInjectionPluginId);

    public static string BundledAnthropicProviderDirectory =>
        Path.Combine(AppContext.BaseDirectory, "plugins", PluginManager.ProviderPluginId);

    public static PluginPackage AnthropicProvider(string version = "0.1.0")
    {
        var directory = BundledAnthropicProviderDirectory;
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            File.ReadAllText(Path.Combine(directory, "plugin.json")),
            JsonDefaults.Indented)!;
        manifest.Version = version;
        manifest = PluginPackageReader.ValidateManifest(manifest);
        var bytes = File.ReadAllBytes(Path.Combine(directory, manifest.Component));
        return new PluginPackage
        {
            Manifest = manifest,
            ComponentBytes = bytes,
            ComponentSha256 = PluginPackageReader.Sha256Hex(bytes),
            SourceKind = "bundled",
            SourceLocation = directory,
        };
    }

    public static PluginPackage HeaderInjection(string version = "0.1.0")
    {
        var directory = BundledHeaderInjectionDirectory;
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            File.ReadAllText(Path.Combine(directory, "plugin.json")),
            JsonDefaults.Indented)!;
        manifest.Version = version;
        manifest = PluginPackageReader.ValidateManifest(manifest);
        var bytes = File.ReadAllBytes(Path.Combine(directory, manifest.Component));
        return new PluginPackage
        {
            Manifest = manifest,
            ComponentBytes = bytes,
            ComponentSha256 = PluginPackageReader.Sha256Hex(bytes),
            SourceKind = "bundled",
            SourceLocation = directory,
        };
    }

    public static PluginPackage TestTransform(Action<PluginManifest>? mutate = null, string version = "0.1.0", string? id = null)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "plugins", "test-transform");
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            File.ReadAllText(Path.Combine(directory, "plugin.json")),
            JsonDefaults.Indented)!;
        manifest.Version = version;
        if (id is not null)
        {
            manifest.Id = id;
            manifest.Name = "Test transform " + id;
        }

        mutate?.Invoke(manifest);
        manifest = PluginPackageReader.ValidateManifest(manifest);
        var bytes = File.ReadAllBytes(Path.Combine(directory, "test-transform.wasm"));
        return new PluginPackage
        {
            Manifest = manifest,
            ComponentBytes = bytes,
            ComponentSha256 = PluginPackageReader.Sha256Hex(bytes),
            SourceKind = "test",
            SourceLocation = directory,
        };
    }

    public static PluginPackage Bundled(string version = "0.1.0")
    {
        var package = PluginPackageReader.ReadFromDirectory(BundledPluginDirectory, "bundled");
        package.Manifest.Version = version;
        return new PluginPackage
        {
            Manifest = PluginPackageReader.ValidateManifest(package.Manifest),
            ComponentBytes = package.ComponentBytes,
            ComponentSha256 = package.ComponentSha256,
            SourceKind = "bundled",
            SourceLocation = package.SourceLocation,
        };
    }

    public static string ClonePackageDirectory(PluginPackage package, string? directory = null, Action<PluginManifest>? mutate = null)
    {
        directory ??= Path.Combine(Path.GetTempPath(), "AiProviderRouterTests", "packages", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var manifest = package.Manifest.Clone();
        mutate?.Invoke(manifest);
        manifest = PluginPackageReader.ValidateManifest(manifest);
        File.WriteAllText(
            Path.Combine(directory, PluginContract.PackageManifestFile),
            JsonSerializer.Serialize(manifest, JsonDefaults.Indented),
            new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(directory, manifest.Component), package.ComponentBytes);
        return directory;
    }
}

internal sealed class PluginTestHost : IDisposable
{
    public PluginTestHost(
        PluginRuntimeLimits? limits = null,
        string? bundledDirectory = null,
        bool seedHeaderInjection = false,
        bool seedProviderPlugin = false)
    {
        Temp = new TempDirectory();
        Settings = new SettingsStore(Temp.Path);
        if (!seedHeaderInjection || !seedProviderPlugin)
        {
            // Mark bundled plugins not under test as "already seeded" with no installed entry so
            // isolated runtime/pipeline tests do not compile them on every host.
            var headerSeeded = seedHeaderInjection ? "false" : "true";
            var providerSeeded = seedProviderPlugin ? "false" : "true";
            File.WriteAllText(
                Path.Combine(Temp.Path, "plugins.json"),
                $"{{\"schemaVersion\":1,\"bundledPluginSeeded\":false,\"headerInjectionPluginSeeded\":{headerSeeded},\"providerPluginSeeded\":{providerSeeded},\"plugins\":[]}}");
        }

        Plugins = new PluginManager(Settings, limits, bundledDirectory);
    }

    public TempDirectory Temp { get; }
    public SettingsStore Settings { get; }
    public PluginManager Plugins { get; }

    public void Dispose()
    {
        Plugins.Dispose();
        Temp.Dispose();
    }

    public static RequestContext NewContext(string provider = "opencode-go", string method = "POST", string path = "chat/completions", string? requestId = null) => new()
    {
        RequestId = requestId ?? Guid.NewGuid().ToString("N")[..12],
        ProviderId = provider,
        Method = method,
        Path = path,
        Hook = PluginHooks.OutgoingRequest,
    };

    public static PluginHttpMessage Message(string? json = null, params (string Name, string Value)[] headers)
    {
        var message = new PluginHttpMessage
        {
            Headers = headers.Select(h => new PluginHeader(h.Name, h.Value)).ToList(),
            Body = json is null ? null : Encoding.UTF8.GetBytes(json),
        };
        return message;
    }

    public static string? Header(PluginHttpMessage message, string name) =>
        message.Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
}
