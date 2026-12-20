// Rebuilds and validates all bundled/test plugin components.
// Usage: dotnet run --file tools/build-plugins.cs
//        dotnet run --file tools/build-plugins.cs -- --skip-tool-check

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

var skipToolCheck = args.Any(arg => arg.Equals("--skip-tool-check", StringComparison.OrdinalIgnoreCase));
if (args.Any(arg => arg is "--help" or "-h" or "-?"))
{
    Console.WriteLine("Usage: dotnet run --file tools/build-plugins.cs [-- --skip-tool-check]");
    return;
}

var unknown = args
    .Where(arg => !arg.Equals("--skip-tool-check", StringComparison.OrdinalIgnoreCase))
    .ToArray();
if (unknown.Length > 0)
{
    Console.Error.WriteLine($"error: unknown argument(s): {string.Join(", ", unknown)}");
    Environment.ExitCode = 1;
    return;
}

try
{
    BuildAll(skipToolCheck);
    Console.WriteLine("Plugin components built successfully.");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    Environment.ExitCode = 1;
}

static string SourcePath([CallerFilePath] string path = "") => path;

static void BuildAll(bool skipToolCheck)
{
    var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourcePath())!, ".."));
    const string rustPrerequisites =
        "Run 'rustup target add wasm32-unknown-unknown' and 'cargo install wasm-tools --locked'.";

    var cargoPath = RequireTool("cargo", $"Required tool 'cargo' was not found on PATH. {rustPrerequisites}");
    var rustupPath = RequireTool("rustup", $"Required tool 'rustup' was not found on PATH. {rustPrerequisites}");
    var wasmToolsPath = RequireTool("wasm-tools", $"Required tool 'wasm-tools' was not found on PATH. {rustPrerequisites}");
    var dotnetPath = RequireTool("dotnet", "Required tool 'dotnet' was not found on PATH.");

    if (!skipToolCheck)
    {
        var targets = RunProcess(rustupPath, ["target", "list", "--installed"], root, echo: false);
        if (targets.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not list installed Rust targets. {targets.StandardError.Trim()} {rustPrerequisites}");
        }

        var installedTargets = targets.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!installedTargets.Contains("wasm32-unknown-unknown", StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "The wasm32-unknown-unknown Rust target is not installed. Run 'rustup target add wasm32-unknown-unknown'.");
        }
    }

    // Rust plugins: wasm32-unknown-unknown core module -> wasm-tools component new.
    // No WASI imports are allowed for these components; the .NET Wasmtime host only supplies
    // the router host imports to them.
    (string Name, string Directory, string CoreName, string OutputName)[] rustPlugins =
    [
        ("opencode-go-session", "plugins/opencode-go-session", "opencode_go_session.wasm", "opencode-go-session.wasm"),
        ("anthropic-provider", "plugins/anthropic-provider", "anthropic_provider.wasm", "anthropic-provider.wasm"),
        ("test-transform", "tests/fixtures/plugins/test-transform", "aipr_test_transform.wasm", "test-transform.wasm"),
    ];

    foreach (var plugin in rustPlugins)
    {
        var directory = Path.Combine(root, plugin.Directory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Plugin source directory '{directory}' was not found.");
        }

        Console.WriteLine($"Building {plugin.Name}...");

        var build = RunProcess(
            cargoPath,
            ["build", "--release", "--target", "wasm32-unknown-unknown"],
            directory);
        if (build.ExitCode != 0)
        {
            throw new InvalidOperationException($"cargo build failed for {plugin.Name} (exit code {build.ExitCode}).");
        }

        var core = Path.Combine(directory, "target", "wasm32-unknown-unknown", "release", plugin.CoreName);
        var output = Path.Combine(directory, plugin.OutputName);
        if (!File.Exists(core))
        {
            throw new FileNotFoundException($"Expected Rust core module was not produced at '{core}'.");
        }

        var wrap = RunProcess(wasmToolsPath, ["component", "new", core, "-o", output], directory);
        if (wrap.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"wasm-tools component new failed for {plugin.Name} (exit code {wrap.ExitCode}).");
        }

        var wit = RunProcess(wasmToolsPath, ["component", "wit", output], root, echo: false);
        if (wit.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"wasm-tools could not inspect the generated component {plugin.Name}: {wit.StandardError.Trim()}");
        }

        if (wit.StandardOutput.Contains("wasi:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Component {plugin.Name} imports a WASI interface. Rust plugins in this repository must have no WASI dependencies.");
        }

        PrintArtifact(output);
    }

    // C# Header injection plugin: componentize-dotnet / NativeAOT-LLVM -> WASI Preview 2 component.
    // The router supplies router host/config imports plus Wasmtime's WASI Preview 2 linker with a
    // minimal store context (no preopens/env/args; stdout/stderr go to plugin logs).
    Console.WriteLine("Building header-injection (C#)...");
    var csproj = Path.Combine(root, "plugins", "header-injection", "HeaderInjection.csproj");
    var csharpBuild = RunProcess(dotnetPath, ["build", csproj, "-c", "Release", "--nologo"], root);
    if (csharpBuild.ExitCode != 0)
    {
        throw new InvalidOperationException(
            $"C# Header injection plugin build failed (exit code {csharpBuild.ExitCode}).");
    }

    var csharpOutput = Path.Combine(root, "plugins", "header-injection", "header-injection.wasm");
    if (!File.Exists(csharpOutput))
    {
        throw new FileNotFoundException($"Expected C# component was not produced at '{csharpOutput}'.");
    }

    var csharpWit = RunProcess(wasmToolsPath, ["component", "wit", csharpOutput], root, echo: false);
    if (csharpWit.ExitCode != 0)
    {
        throw new InvalidOperationException(
            $"wasm-tools could not inspect the C# Header injection component: {csharpWit.StandardError.Trim()}");
    }

    if (!csharpWit.StandardOutput.Contains("export aiproviderrouter:plugins/transform@0.1.0", StringComparison.Ordinal) ||
        !csharpWit.StandardOutput.Contains("import aiproviderrouter:plugins/config@0.1.0", StringComparison.Ordinal))
    {
        throw new InvalidOperationException(
            "C# Header injection component does not export transform or import config as required.");
    }

    PrintArtifact(csharpOutput);
}

static string RequireTool(string name, string message) =>
    FindOnPath(name) ?? throw new InvalidOperationException(message);

static string? FindOnPath(string tool)
{
    var path = Environment.GetEnvironmentVariable("PATH");
    if (string.IsNullOrWhiteSpace(path))
    {
        return null;
    }

    var extensions = OperatingSystem.IsWindows()
        ? (Environment.GetEnvironmentVariable("PATHEXT")?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [".EXE", ".CMD", ".BAT"])
        : [string.Empty];

    foreach (var rawDirectory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var directory = rawDirectory.Trim('"');
        if (directory.Length == 0)
        {
            continue;
        }

        foreach (var extension in extensions)
        {
            var candidate = Path.Combine(directory, tool + extension);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    return null;
}

static ProcessResult RunProcess(string executable, IReadOnlyList<string> arguments, string workingDirectory, bool echo = true)
{
    var startInfo = new ProcessStartInfo
    {
        FileName = executable,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException($"Could not start '{executable}'.");
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    var stderrTask = process.StandardError.ReadToEndAsync();
    process.WaitForExit();

    var stdout = stdoutTask.GetAwaiter().GetResult();
    var stderr = stderrTask.GetAwaiter().GetResult();
    if (echo)
    {
        if (stdout.Length > 0)
        {
            Console.Write(stdout);
        }

        if (stderr.Length > 0)
        {
            Console.Error.Write(stderr);
        }
    }

    return new ProcessResult(process.ExitCode, stdout, stderr);
}

static void PrintArtifact(string path)
{
    var file = new FileInfo(path);
    using var stream = file.OpenRead();
    var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    Console.WriteLine($"  {file.Name}: {file.Length} bytes, sha256 {hash}");
}

internal readonly record struct ProcessResult(int ExitCode, string StandardOutput, string StandardError);
