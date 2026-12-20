using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Configuration;

namespace AiProviderRouter.Core.Plugins;

/// <summary>Reads and validates plugin packages from a directory, a .wasm with sidecar manifest, or a zip archive.</summary>
public static class PluginPackageReader
{
    public const int MaxComponentBytes = 32 * 1024 * 1024;
    public const int MaxManifestBytes = 64 * 1024;
    public const int MaxArchiveBytes = 48 * 1024 * 1024;

    private static readonly Regex IdPattern = new("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ComponentFilePattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\\.wasm$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static PluginPackage ReadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new PluginPackageException("Choose a plugin package file.");
        }

        if (!File.Exists(path))
        {
            throw new PluginPackageException($"Plugin package '{path}' was not found.");
        }

        var extension = Path.GetExtension(path);
        if (extension.Equals(".wasm", StringComparison.OrdinalIgnoreCase))
        {
            return ReadWasmWithSidecar(path);
        }

        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".aiprplugin", StringComparison.OrdinalIgnoreCase))
        {
            return ReadArchive(path);
        }

        throw new PluginPackageException("Choose a .zip/.aiprplugin package or a .wasm component with a sidecar plugin.json.");
    }

    public static PluginPackage ReadFromDirectory(string directory, string sourceKind = "local-directory")
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            throw new PluginPackageException($"Plugin package directory '{directory}' was not found.");
        }

        var manifestPath = Path.Combine(directory, PluginContract.PackageManifestFile);
        if (!File.Exists(manifestPath))
        {
            throw new PluginPackageException($"The package has no {PluginContract.PackageManifestFile}.");
        }

        var manifest = ReadManifest(File.ReadAllBytes(manifestPath));
        var componentPath = ResolveComponentPath(directory, manifest.Component);
        var bytes = ReadLimitedFile(componentPath, MaxComponentBytes, "component");
        return BuildPackage(manifest, bytes, sourceKind, Path.GetFullPath(directory));
    }

    public static PluginPackage ReadWasmWithSidecar(string wasmPath)
    {
        var fullPath = Path.GetFullPath(wasmPath);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var manifestPath = Path.Combine(directory, PluginContract.PackageManifestFile);
        if (!File.Exists(manifestPath))
        {
            throw new PluginPackageException($"A sidecar {PluginContract.PackageManifestFile} is required next to the .wasm component.");
        }

        var manifest = ReadManifest(File.ReadAllBytes(manifestPath));
        if (!Path.GetFileName(fullPath).Equals(manifest.Component, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPackageException(
                $"The selected component '{Path.GetFileName(fullPath)}' does not match manifest component '{manifest.Component}'.");
        }

        var bytes = ReadLimitedFile(fullPath, MaxComponentBytes, "component");
        return BuildPackage(manifest, bytes, "local-wasm", fullPath);
    }

    public static PluginPackage ReadArchive(string archivePath)
    {
        var fullPath = Path.GetFullPath(archivePath);
        if (new FileInfo(fullPath).Length > MaxArchiveBytes)
        {
            throw new PluginPackageException($"The archive is larger than {MaxArchiveBytes / (1024 * 1024)} MB.");
        }

        try
        {
            using var stream = File.OpenRead(fullPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            ZipArchiveEntry? manifestEntry = null;
            string basePrefix = string.Empty;

            foreach (var entry in archive.Entries)
            {
                var normalized = NormalizeArchivePath(entry.FullName);
                if (normalized.Length == 0 || normalized.EndsWith('/'))
                {
                    continue;
                }

                var parts = normalized.Split('/');
                if (parts.Length <= 2 &&
                    parts[^1].Equals(PluginContract.PackageManifestFile, StringComparison.OrdinalIgnoreCase))
                {
                    if (manifestEntry is not null)
                    {
                        throw new PluginPackageException("The archive contains more than one plugin.json.");
                    }

                    manifestEntry = entry;
                    basePrefix = parts.Length == 2 ? parts[0] + "/" : string.Empty;
                }
            }

            if (manifestEntry is null)
            {
                throw new PluginPackageException($"The archive has no {PluginContract.PackageManifestFile} at its root or in a single top-level folder.");
            }

            byte[] manifestBytes;
            using (var manifestStream = manifestEntry.Open())
            {
                manifestBytes = ReadLimited(manifestStream, MaxManifestBytes, "plugin.json");
            }

            var manifest = ReadManifest(manifestBytes);
            var componentPath = basePrefix + manifest.Component;
            var componentEntry = archive.Entries.FirstOrDefault(entry =>
                NormalizeArchivePath(entry.FullName).Equals(componentPath, StringComparison.OrdinalIgnoreCase));
            if (componentEntry is null)
            {
                throw new PluginPackageException($"The archive does not contain component '{componentPath}'.");
            }

            byte[] componentBytes;
            using (var componentStream = componentEntry.Open())
            {
                componentBytes = ReadLimited(componentStream, MaxComponentBytes, "component");
            }

            return BuildPackage(manifest, componentBytes, "local-archive", fullPath);
        }
        catch (PluginPackageException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new PluginPackageException("The file is not a valid zip archive: " + ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new PluginPackageException("The plugin archive could not be read: " + ex.Message, ex);
        }
    }

    public static PluginManifest ReadManifest(byte[] bytes)
    {
        if (bytes.Length > MaxManifestBytes)
        {
            throw new PluginPackageException($"plugin.json is larger than {MaxManifestBytes / 1024} KB.");
        }

        PluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(
                Encoding.UTF8.GetString(bytes),
                JsonDefaults.Indented);
        }
        catch (JsonException ex)
        {
            throw new PluginPackageException("plugin.json is not valid JSON: " + ex.Message, ex);
        }

        if (manifest is null)
        {
            throw new PluginPackageException("plugin.json is empty.");
        }

        return ValidateManifest(manifest);
    }

    public static PluginManifest ValidateManifest(PluginManifest source)
    {
        var manifest = source.Clone();
        manifest.Id = (manifest.Id ?? string.Empty).Trim().ToLowerInvariant();
        manifest.Name = (manifest.Name ?? string.Empty).Trim();
        manifest.Version = (manifest.Version ?? string.Empty).Trim();
        manifest.Description = (manifest.Description ?? string.Empty).Trim();
        manifest.ApiVersion = (manifest.ApiVersion ?? string.Empty).Trim();
        manifest.Component = (manifest.Component ?? string.Empty).Trim();
        manifest.Kind = string.IsNullOrWhiteSpace(manifest.Kind)
            ? PluginKinds.Transform
            : manifest.Kind.Trim().ToLowerInvariant();
        manifest.Publisher = (manifest.Publisher ?? string.Empty).Trim();
        manifest.Homepage = (manifest.Homepage ?? string.Empty).Trim();
        manifest.Hooks = manifest.Hooks?.Select(h => (h ?? string.Empty).Trim().ToLowerInvariant()).ToList() ?? new List<string>();
        manifest.Permissions = manifest.Permissions?.Select(p => (p ?? string.Empty).Trim().ToLowerInvariant()).ToList() ?? new List<string>();
        manifest.Settings ??= new List<PluginSettingDefinition>();

        if (manifest.SchemaVersion != PluginContract.ManifestSchemaVersion)
        {
            throw new PluginPackageException($"Unsupported plugin manifest schemaVersion {manifest.SchemaVersion}; expected {PluginContract.ManifestSchemaVersion}.");
        }

        if (!IdPattern.IsMatch(manifest.Id))
        {
            throw new PluginPackageException("Plugin id must be lowercase letters, digits or dashes (1-64 characters).");
        }

        if (manifest.Name.Length is < 1 or > 100 || ContainsLineBreakOrControl(manifest.Name))
        {
            throw new PluginPackageException("Plugin name must be a single line of 1-100 characters.");
        }

        if (manifest.Version.Length > 64 || !VersionPattern.IsMatch(manifest.Version))
        {
            throw new PluginPackageException("Plugin version must be semantic versioning such as 1.2.3.");
        }

        if (manifest.ApiVersion != PluginContract.ApiVersion)
        {
            throw new PluginPackageException($"Plugin targets API '{manifest.ApiVersion}', but this router supports '{PluginContract.ApiVersion}'.");
        }

        if (manifest.Kind is not (PluginKinds.Transform or PluginKinds.Provider))
        {
            throw new PluginPackageException($"Unsupported plugin kind '{manifest.Kind}'; use 'transform' or 'provider'.");
        }

        if (manifest.Component.Length > 128 || !ComponentFilePattern.IsMatch(manifest.Component))
        {
            throw new PluginPackageException("Component must be a plain .wasm file name in the package root.");
        }

        if (manifest.Kind == PluginKinds.Provider)
        {
            if (manifest.Hooks.Count > 0)
            {
                throw new PluginPackageException("Provider-catalog plugins cannot declare request/response hooks.");
            }

            if (manifest.Permissions.Count > 0)
            {
                throw new PluginPackageException("Provider-catalog plugins cannot declare request/response permissions.");
            }

            if (manifest.DefaultProviderIds is not null)
            {
                throw new PluginPackageException("Provider-catalog plugins supply Add Provider presets for all providers and must not declare defaultProviderIds.");
            }

            ValidateSettings(manifest);
            return manifest;
        }

        if (manifest.Description.Length > 1000)
        {
            throw new PluginPackageException("Plugin description must be at most 1000 characters.");
        }

        if (manifest.Publisher.Length > 100 || manifest.Publisher.Any(char.IsControl))
        {
            throw new PluginPackageException("Plugin publisher must be at most 100 characters with no control characters.");
        }

        if (manifest.Homepage.Length > 0)
        {
            if (manifest.Homepage.Length > 500 ||
                !Uri.TryCreate(manifest.Homepage, UriKind.Absolute, out var homepage) ||
                (homepage.Scheme != Uri.UriSchemeHttp && homepage.Scheme != Uri.UriSchemeHttps))
            {
                throw new PluginPackageException("Plugin homepage must be an absolute http(s) URL or omitted.");
            }
        }

        if (manifest.Hooks.Count == 0)
        {
            throw new PluginPackageException("A plugin must declare at least one hook.");
        }

        if (manifest.Hooks.Distinct(StringComparer.Ordinal).Count() != manifest.Hooks.Count)
        {
            throw new PluginPackageException("Plugin hooks must not contain duplicates.");
        }

        foreach (var hook in manifest.Hooks)
        {
            if (!PluginHooks.All.Contains(hook, StringComparer.Ordinal))
            {
                throw new PluginPackageException($"Unknown plugin hook '{hook}'.");
            }
        }

        if (manifest.Permissions.Distinct(StringComparer.Ordinal).Count() != manifest.Permissions.Count)
        {
            throw new PluginPackageException("Plugin permissions must not contain duplicates.");
        }

        foreach (var permission in manifest.Permissions)
        {
            if (!PluginPermissions.All.Contains(permission, StringComparer.Ordinal))
            {
                throw new PluginPackageException($"Unknown plugin permission '{permission}'.");
            }
        }

        RequireReadBeforeWrite(manifest, PluginPermissions.RequestHeadersWrite, PluginPermissions.RequestHeadersRead);
        RequireReadBeforeWrite(manifest, PluginPermissions.RequestBodyWrite, PluginPermissions.RequestBodyRead);
        RequireReadBeforeWrite(manifest, PluginPermissions.ResponseHeadersWrite, PluginPermissions.ResponseHeadersRead);
        RequireReadBeforeWrite(manifest, PluginPermissions.ResponseBodyWrite, PluginPermissions.ResponseBodyRead);

        if (manifest.Hooks.Contains(PluginHooks.OutgoingRequest) &&
            !manifest.Permissions.Any(p => p.StartsWith("request.", StringComparison.Ordinal)))
        {
            throw new PluginPackageException("The outgoing-request hook requires at least one request.* permission.");
        }

        if (manifest.Hooks.Any(h => h.StartsWith("incoming-response", StringComparison.Ordinal)) &&
            !manifest.Permissions.Any(p => p.StartsWith("response.", StringComparison.Ordinal)))
        {
            throw new PluginPackageException("Response hooks require at least one response.* permission.");
        }

        ValidateSettings(manifest);

        if (manifest.DefaultProviderIds is not null)
        {
            manifest.DefaultProviderIds = manifest.DefaultProviderIds
                .Select(id => (id ?? string.Empty).Trim().ToLowerInvariant())
                .ToList();
            if (manifest.DefaultProviderIds.Distinct(StringComparer.Ordinal).Count() != manifest.DefaultProviderIds.Count)
            {
                throw new PluginPackageException("defaultProviderIds must not contain duplicates.");
            }

            foreach (var providerId in manifest.DefaultProviderIds)
            {
                if (!IdPattern.IsMatch(providerId))
                {
                    throw new PluginPackageException($"Default provider id '{providerId}' is invalid.");
                }
            }
        }

        return manifest;
    }

    public static void ValidateComponentHeader(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            throw new PluginPackageException("The component file is empty.");
        }

        if (bytes.Length > MaxComponentBytes)
        {
            throw new PluginPackageException($"The component is larger than {MaxComponentBytes / (1024 * 1024)} MB.");
        }

        // Every WebAssembly binary, core module or component, starts with the same magic.
        if (bytes.Length < 8 ||
            bytes[0] != 0x00 || bytes[1] != 0x61 || bytes[2] != 0x73 || bytes[3] != 0x6D)
        {
            throw new PluginPackageException("The component is not a WebAssembly binary.");
        }

        // Component binaries use version 0x0d 0x00 0x01 0x00; reject core modules up front.
        if (bytes[4] != 0x0d || bytes[5] != 0x00 || bytes[6] != 0x01 || bytes[7] != 0x00)
        {
            throw new PluginPackageException("The .wasm file is a core module; plugins must be WIT WebAssembly components.");
        }
    }

    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static byte[] ReadManifestBytes(PluginManifest manifest) =>
        JsonSerializer.SerializeToUtf8Bytes(manifest, JsonDefaults.Indented);

    private static PluginPackage BuildPackage(PluginManifest manifest, byte[] componentBytes, string sourceKind, string sourceLocation)
    {
        ValidateComponentHeader(componentBytes);
        return new PluginPackage
        {
            Manifest = manifest,
            ComponentBytes = componentBytes,
            ComponentSha256 = Sha256Hex(componentBytes),
            SourceKind = sourceKind,
            SourceLocation = sourceLocation,
        };
    }

    private static void ValidateSettings(PluginManifest manifest)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in manifest.Settings)
        {
            if (setting is null)
            {
                throw new PluginPackageException("Plugin settings must not contain null entries.");
            }

            setting.Key = (setting.Key ?? string.Empty).Trim().ToLowerInvariant();
            setting.Type = (setting.Type ?? string.Empty).Trim().ToLowerInvariant();
            setting.Label = (setting.Label ?? string.Empty).Trim();
            setting.Description = (setting.Description ?? string.Empty).Trim();
            setting.DefaultValue = setting.DefaultValue ?? string.Empty;
            setting.Placeholder = (setting.Placeholder ?? string.Empty).Trim();
            setting.VisibleWhen = (setting.VisibleWhen ?? string.Empty).Trim();

            if (!IdPattern.IsMatch(setting.Key))
            {
                throw new PluginPackageException($"Setting key '{setting.Key}' must be lowercase letters, digits or dashes.");
            }

            if (!seen.Add(setting.Key))
            {
                throw new PluginPackageException($"Duplicate plugin setting key '{setting.Key}'.");
            }

            if (setting.Label.Length is < 1 or > 100 || ContainsLineBreakOrControl(setting.Label))
            {
                throw new PluginPackageException($"Setting '{setting.Key}' needs a single-line label of 1-100 characters.");
            }

            if (setting.Description.Length > 1000)
            {
                throw new PluginPackageException($"Setting '{setting.Key}' description must be at most 1000 characters.");
            }

            if (setting.Type is not ("bool" or "string"))
            {
                throw new PluginPackageException($"Setting '{setting.Key}' has unsupported type '{setting.Type}'; use bool or string.");
            }

            if (setting.Type == "bool")
            {
                setting.MaxLength = 0;
                setting.Required = false;
                if (!bool.TryParse(setting.DefaultValue.Trim(), out var parsedDefault))
                {
                    throw new PluginPackageException($"Boolean setting '{setting.Key}' needs a true/false default.");
                }

                setting.DefaultValue = parsedDefault ? "true" : "false";
            }
            else
            {
                if (setting.MaxLength is < 1 or > 2000)
                {
                    throw new PluginPackageException($"String setting '{setting.Key}' needs maxLength between 1 and 2000.");
                }

                if (setting.DefaultValue.Length > setting.MaxLength ||
                    setting.DefaultValue.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
                {
                    throw new PluginPackageException($"Setting '{setting.Key}' has an invalid default value.");
                }
            }

            if (setting.Placeholder.Length > 200 || ContainsLineBreakOrControl(setting.Placeholder))
            {
                throw new PluginPackageException($"Setting '{setting.Key}' placeholder must be a single line of at most 200 characters.");
            }
        }

        foreach (var setting in manifest.Settings)
        {
            if (setting.VisibleWhen.Length == 0)
            {
                continue;
            }

            if (!PluginSettings.TryParseVisibility(setting, out var dependencyKey, out _))
            {
                throw new PluginPackageException($"Setting '{setting.Key}' has an invalid visibleWhen rule; use another bool setting in the form key=true.");
            }

            if (dependencyKey.Equals(setting.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginPackageException($"Setting '{setting.Key}' cannot depend on itself.");
            }

            var dependency = manifest.Settings.FirstOrDefault(s => s.Key.Equals(dependencyKey, StringComparison.OrdinalIgnoreCase))
                ?? throw new PluginPackageException($"Setting '{setting.Key}' references unknown setting '{dependencyKey}'.");
            if (dependency.Type != "bool")
            {
                throw new PluginPackageException($"Setting '{setting.Key}' can only depend on a bool setting.");
            }

            PluginSettings.TryParseVisibility(setting, out _, out var expected);
            setting.VisibleWhen = $"{dependency.Key}={(expected ? "true" : "false")}";
        }
    }

    private static void RequireReadBeforeWrite(PluginManifest manifest, string write, string read)
    {
        if (manifest.Permissions.Contains(write) && !manifest.Permissions.Contains(read))
        {
            throw new PluginPackageException($"Permission '{write}' requires '{read}' so a plugin cannot replace content it has not seen.");
        }
    }

    private static bool ContainsLineBreakOrControl(string text) =>
        text.Any(c => c is '\r' or '\n' || char.IsControl(c));

    private static string ResolveComponentPath(string directory, string component)
    {
        if (component.IndexOfAny(new[] { '/', '\\' }) >= 0 || component is "." or "..")
        {
            throw new PluginPackageException("Component must be a plain file name in the package directory.");
        }

        var path = Path.Combine(directory, component);
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPackageException("Component path escapes the package directory.");
        }

        if (!File.Exists(full))
        {
            throw new PluginPackageException($"Component file '{component}' was not found in the package.");
        }

        return full;
    }

    private static string NormalizeArchivePath(string path)
    {
        var normalized = (path ?? string.Empty).Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            throw new PluginPackageException($"Archive entry '{path}' has an absolute or invalid path.");
        }

        var parts = normalized.Split('/');
        if (parts.Any(part => part is "." or ".."))
        {
            throw new PluginPackageException($"Archive entry '{path}' contains path traversal.");
        }

        return normalized;
    }

    private static byte[] ReadLimitedFile(string path, int maxBytes, string label)
    {
        using var stream = File.OpenRead(path);
        return ReadLimited(stream, maxBytes, label);
    }

    private static byte[] ReadLimited(Stream stream, int maxBytes, string label)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (memory.Length + read > maxBytes)
            {
                throw new PluginPackageException($"The {label} exceeds the {maxBytes / 1024} KB limit.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }
}

/// <summary>Semantic-version precedence used for update decisions.</summary>
public readonly record struct PluginVersion(int Major, int Minor, int Patch, string? PreRelease) : IComparable<PluginVersion>
{
    public static bool TryParse(string? text, out PluginVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            value = value[..plus];
        }

        string? preRelease = null;
        var dash = value.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = value[(dash + 1)..];
            value = value[..dash];
        }

        var parts = value.Split('.');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out var major) ||
            !int.TryParse(parts[1], out var minor) ||
            !int.TryParse(parts[2], out var patch) ||
            major < 0 || minor < 0 || patch < 0)
        {
            return false;
        }

        version = new PluginVersion(major, minor, patch, preRelease);
        return true;
    }

    public int CompareTo(PluginVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0) return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0) return result;
        result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;

        if (PreRelease is null && other.PreRelease is null) return 0;
        if (PreRelease is null) return 1;
        if (other.PreRelease is null) return -1;

        var left = PreRelease.Split('.');
        var right = other.PreRelease.Split('.');
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            if (i >= left.Length) return -1;
            if (i >= right.Length) return 1;
            var leftNumeric = int.TryParse(left[i], out var leftNumber);
            var rightNumeric = int.TryParse(right[i], out var rightNumber);
            result = (leftNumeric, rightNumeric) switch
            {
                (true, true) => leftNumber.CompareTo(rightNumber),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(left[i], right[i], StringComparison.Ordinal),
            };
            if (result != 0) return result;
        }

        return 0;
    }
}
