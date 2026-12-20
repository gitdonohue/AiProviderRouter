# Header injection plugin

This is the bundled **`header-injection`** plugin for AiProvider Router. It is the reference example
for a **C# plugin compiled to a WebAssembly component** with `componentize-dotnet` /
NativeAOT-LLVM and `wit-bindgen` C# bindings.

It replaces the old built-in **Settings → Header injection** card. The plugin owns:

- **Override User-Agent** and its **User-Agent value**
- **Request token usage on streaming calls** (`stream_options.include_usage`)

Existing values from the old settings are migrated into this plugin's configuration the first time
the upgraded app starts, and the legacy fields are removed from `settings.json`.

## What it does

On `outgoing-request` only:

- **User-Agent**
  - If `override-user-agent` is `true`, ensure there is exactly one `User-Agent` header with the
    configured value. A client-supplied value is replaced. An empty value is rejected because
    `user-agent` is required while that option is visible.
  - If `override-user-agent` is `false`, a non-empty client `User-Agent` is preserved verbatim. If
    the client sent none, the configured value is added as a fallback (an empty configured value
    adds nothing).
- **Streaming usage**
  - If `inject-stream-usage` is `true`, the path (trimmed of slashes, case-insensitive) is
    `chat/completions`, the body is UTF-8 JSON, and `stream` is the boolean `true`:
    - no `stream_options` → add `"stream_options":{"include_usage":true}`
    - `stream_options` is an object without `include_usage` → add `"include_usage":true` while
      preserving other options
    - `include_usage` already exists → leave the body byte-for-byte unchanged (even if `false`)
  - Non-streaming requests, other endpoints, Responses API requests, non-object/invalid JSON,
    non-object `stream_options` and body values encoded as base64 are left unchanged.
- It returns only changed fields in `http-message-change` and logs a debug message when anything
  changed (`adjusted outgoing request (...)`) through the host `log` import.
- `flush` returns an empty outcome; this plugin has no response hooks and no mutable host state.

Credentials and cookies are not exposed: the manifest does not request `sensitive.headers`, and the
router hides `Authorization`, `x-api-key`, cookies and similar headers before calling it.

## Files

| File | Purpose |
| --- | --- |
| `plugin.json` | Manifest: hooks, permissions, default providers and editable settings definitions |
| `Plugin.cs` | C# implementation of the exported WIT `transform` interface + host `config` import usage |
| `HeaderInjection.csproj` | `wasi-wasm` componentize-dotnet/NativeAOT-LLVM project and WIT binding input |
| `NuGet.config` | Adds the `dotnet-experimental` feed required by the NativeAOT-LLVM component packages |
| `header-injection.wasm` | Compiled component committed for app builds and tests |

The plugin id is `header-injection`; display name is **Header injection**.

## Interface used

The C# project references the shared interface file rather than keeping a copy of the contract:

```xml
<ItemGroup>
  <Wit Include="..\..\wit\plugin-interface.wit" World="plugin" Link="wit\plugin-interface.wit" />
</ItemGroup>
```

See [`wit/plugin-interface.wit`](../../wit/plugin-interface.wit). `wit-bindgen` generates bindings
under `obj/<Configuration>/<tfm>/wasi-wasm/wit_bindgen/` from the `plugin` world:

- **Export** `aiproviderrouter:plugins/transform@0.1.0`
  - implemented by `TransformExportsImpl : ITransformExports` in
    `namespace PluginWorld.wit.Exports.aiproviderrouter.plugins.v0_1_0`
- **Import** `aiproviderrouter:plugins/host@0.1.0`
  - `IHostImports.Log(...)`
- **Import** `aiproviderrouter:plugins/config@0.1.0`
  - `IConfigImports.Get(key)` returns `string?` (a WIT `option<string>`)

The project targets `net11.0` / `wasi-wasm` with:

- `BytecodeAlliance.Componentize.DotNet.Wasm.SDK` `0.8.0-preview00011`
- `runtime.win-x64.microsoft.dotnet.ilcompiler.llvm` `10.0.0-rc.1.26306.1`
- `Microsoft.NET.ILLink.Tasks` `11.0.0` (required when building this toolchain with the .NET 11 SDK;
  the explicit-reference warning is suppressed by the project property)

The SDK invokes `wit-bindgen`, NativeAOT-LLVM/LLVM, and `wasm-tools` to produce a WASI Preview 2
component. The C# runtime imports WASI interfaces (`wasi:io`, `wasi:cli`, `wasi:filesystem/types`,
`wasi:clocks`, `wasi:random`, ...). The router satisfies them with Wasmtime's WASI Preview 2 linker
and a minimal per-store configuration:

- no preopened directories
- no arguments or environment variables
- no sockets or HTTP imports
- stdin is empty; stdout/stderr are captured into the plugin log as `info`/`warn` entries under this
  plugin's id and active request id

That is why this plugin is a WASI component while the app's Rust plugins are built without WASI.

## Manifest and settings

[`plugin.json`](plugin.json):

- `hooks`: `outgoing-request`
- `permissions`: `request.headers.read`, `request.headers.write`, `request.body.read`,
  `request.body.write` (writes require reads)
- No `defaultProviderIds`: the plugin applies to **all providers** by default
- `settings`:

| Key | Type | Default | Notes |
| --- | --- | --- | --- |
| `override-user-agent` | `bool` | `true` | Replaces a client `User-Agent` when on |
| `user-agent` | `string` | `AiProviderRouter/1.0 (Visual Studio Copilot)` | `maxLength: 200`, `required: true`, visible only when `override-user-agent=true` |
| `inject-stream-usage` | `bool` | `true` | Adds `stream_options.include_usage=true` to eligible streaming Chat Completions bodies |

Settings are declared by the manifest, edited in **Plugins → Header injection → Settings** (the
Settings button appears whenever a manifest has a `settings` list), stored per installed plugin in
`plugins.json`, validated by `PluginManager`/`PluginSettings` (bool parsing, single-line strings,
`maxLength`, required-when-visible, unknown-key rejection), and read by the component through
`config.get`. Saving settings rebuilds the plugin runtime; in-flight requests keep their pinned
runtime lease.

Legacy migration maps the old `settings.json` fields once:

- `overrideUserAgent` → `override-user-agent`
- `userAgent` → `user-agent`
- `injectStreamUsageOption` → `inject-stream-usage`

The plugin reads its configuration with small helpers:

```csharp
private static bool GetBool(string key, bool fallback)
{
    var value = IConfigImports.Get(key);
    return bool.TryParse(value?.Trim(), out var parsed) ? parsed : fallback;
}
```

## Build

The committed `header-injection.wasm` is built for Release; app and test builds do not require the
C# component toolchain unless you change the plugin.

Prerequisites: .NET 11 SDK and network access to `nuget.org` plus the `dotnet-experimental` feed in
[`NuGet.config`](NuGet.config) on first restore. `tools/build-plugins.cs` also uses `wasm-tools` to
inspect the generated component.

```powershell
# From the repository root — build this plugin and copy the output
dotnet build plugins/header-injection/HeaderInjection.csproj -c Release

# Or rebuild every bundled/test plugin and validate imports/exports
dotnet run --file tools/build-plugins.cs
```

`HeaderInjection.csproj`'s `CopyComponentToPackage` target copies
`bin/<Configuration>/net11.0/wasi-wasm/publish/HeaderInjection.wasm` to
`plugins/header-injection/header-injection.wasm` after publish. To inspect the actual component:

```powershell
wasm-tools component wit plugins/header-injection/header-injection.wasm
```

Expected root imports include `aiproviderrouter:plugins/host@0.1.0`,
`aiproviderrouter:plugins/config@0.1.0` and runtime WASI interfaces, with the export
`aiproviderrouter:plugins/transform@0.1.0`. Commit the updated `.wasm` with source and manifest
changes; normal .NET builds copy the committed manifest/component into output.

If you use a different OS/architecture to rebuild, replace the `runtime.win-x64...` LLVM package in
the `.csproj` with the matching runtime package (the app itself targets Windows x64).

## Package, install and configure

```powershell
Compress-Archive -Path plugins/header-injection/plugin.json, `
  plugins/header-injection/header-injection.wasm `
  -DestinationPath header-injection.zip -Force
```

Install the zip from **Plugins → Install package…**, then press **Settings** on the plugin card.
Updates require a higher semantic `version` and preserve existing setting values (new settings get
manifest defaults; removed settings are dropped). The Plugins page shows a warning with an **Install
bundled** action if the app's bundled copy is missing.

## Tests

- [`tests/AiProviderRouter.Tests/HeaderInjectionPluginTests.cs`](../../tests/AiProviderRouter.Tests/HeaderInjectionPluginTests.cs) —
  actual compiled C# component through `PluginManager`/`PluginPipeline`: defaults, custom UA,
  preserved client UA, fallback behavior, streaming rule matrix, logging metadata, disable/provider
  filtering.
- [`tests/AiProviderRouter.Tests/PluginManagerTests.cs`](../../tests/AiProviderRouter.Tests/PluginManagerTests.cs) —
  bundled seeding, legacy setting migration, settings validation/persistence, startup updates and
  missing-bundled restore.
- [`tests/AiProviderRouter.Tests/PluginPackageTests.cs`](../../tests/AiProviderRouter.Tests/PluginPackageTests.cs) —
  setting-definition validation and merge rules.
- [`tests/AiProviderRouter.Tests/RouterIntegrationTests.cs`](../../tests/AiProviderRouter.Tests/RouterIntegrationTests.cs) —
  end-to-end proxying with migrated/provided User-Agent and stream usage.

```powershell
dotnet test tests/AiProviderRouter.Tests/AiProviderRouter.Tests.csproj
```

## Using this as a template for another C# plugin

1. Copy `plugins/header-injection` to `plugins/<your-plugin>` and rename the `.csproj` and
   `AssemblyName`; keep `RuntimeIdentifier=wasi-wasm` and the componentize-dotnet/NativeAOT-LLVM
   package references.
2. Update the `<Wit Include="...">` path to `..\..\wit\plugin-interface.wit` with `World="plugin"`.
3. Change the `CopyComponentToPackage` destination and `plugin.json` (`id`, `name`, `version`,
   `component`, hooks, permissions, settings). Assembly output file names are case-sensitive in the
   copy target.
4. Implement `TransformExportsImpl : ITransformExports` under
   `PluginWorld.wit.Exports.aiproviderrouter.plugins.v0_1_0`; implement both `Transform` and
   `Flush`. Return an empty outcome (`change = null`) for hooks you do not handle. Throw
   `PluginWorld.WitException` to return a WIT `err` (the router fails closed).
5. For configurable behavior, declare `settings` in the manifest and read values with
   `IConfigImports.Get`. Always provide sensible fallbacks for missing values.
6. Keep NativeAOT trimming in mind: avoid reflection-heavy JSON/serialization. This example uses
   `JsonNode`/`JsonObject` only. Do not rely on console I/O; use `IHostImports.Log` for diagnostics.
7. Build, inspect with `wasm-tools component wit`, test the real `.wasm` through `PluginManager`,
   and add the manifest/components to `AiProviderRouter.Core.csproj` only if shipping as a bundled
   plugin.
