namespace AiProviderRouter.Core.Configuration;

/// <summary>Resolves the folder where the router keeps settings, metrics and backups.</summary>
public static class RouterPaths
{
    public const string DataDirectoryEnvVar = "AIPROVIDERROUTER_DATA_DIR";

    public static string GetDataDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Path.GetFullPath(overridden);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AiProviderRouter");
    }

    public static void EnsureDirectory(string directory) => Directory.CreateDirectory(directory);

    /// <summary>Writes a file atomically by writing a sibling temp file and replacing the target.</summary>
    public static void WriteAllTextAtomic(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(temp, contents, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* best effort */ }
            }
        }
    }
}
