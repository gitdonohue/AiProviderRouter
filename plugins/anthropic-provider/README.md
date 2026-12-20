# Anthropic provider plugin

This is the bundled **`anthropic-provider`** plugin for AiProvider Router. It is a Rust-authored
WebAssembly component implementing the `provider-plugin` world from
[`wit/plugin-interface.wit`](../../wit/plugin-interface.wit), and it is the reference example for a
**provider-catalog plugin** (manifest `kind: "provider"`).

Instead of transforming requests, a provider plugin contributes presets to the **Add Provider**
dialog. Selecting **Anthropic** fills in:

- Display name: `Anthropic`
- Base URL: `https://api.anthropic.com/v1`
- Description: `Anthropic Claude Messages API.`
- Credential header for router-stored keys: `x-api-key` with no prefix (instead of
  `Authorization: Bearer ...`)
- Default outgoing header: `anthropic-version: 2023-06-01`

The values are returned from the component export
`aiproviderrouter:plugins/provider@0.1.0 / presets`:

```wit
record provider-preset {
  key: string,
  name: string,
  base-url: string,
  description: string,
  api-key-header: string,
  api-key-prefix: string,
  default-headers: list<header>,
}

presets: func() -> result<list<provider-preset>, string>;
```

## What clients can call

The router itself remains a forwarding proxy; it does **not** translate OpenAI Chat Completions or
Responses payloads into Anthropic Messages format.

With an Anthropic profile added from this plugin:

- Local `POST /v1/messages` is forwarded to `https://api.anthropic.com/v1/messages` for clients
  that already speak the Anthropic Messages API.
- Client-sent `x-api-key` and `anthropic-version` headers are forwarded when router-stored key mode
  is off.
- With **Use a router-stored API key** on, the router removes client credential headers
  (`Authorization`, `x-api-key`, and the configured key header) and sends the DPAPI-stored key as
  `x-api-key: <key>`.
- `anthropic-version: 2023-06-01` is applied as a profile default header before request plugins run,
  so it overrides a conflicting incoming value while remaining visible to header-transform plugins.

The router's OpenAI-compatible presets (OpenCode Go, OpenAI, OpenRouter, Ollama, etc.) are still
provided by the app as built-ins; plugin provider presets are appended to that list, and **Custom**
remains the final option.

## Files

| File | Purpose |
| --- | --- |
| `plugin.json` | Manifest with `"kind": "provider"` and no hooks, permissions or default providers |
| `src/lib.rs` | Implements the `provider` WIT export and returns the Anthropic preset |
| `Cargo.toml` / `Cargo.lock` | Rust crate (`wit-bindgen`) |
| `anthropic-provider.wasm` | Compiled WIT component committed for app builds and tests |

## Manifest

[`plugin.json`](plugin.json) declares `kind: "provider"`. Provider-catalog manifests differ from
transform manifests:

- `hooks` must be empty; they never run in outgoing/incoming request pipelines.
- `permissions` must be empty; they receive no HTTP messages or credentials.
- `defaultProviderIds` must be omitted; presets apply globally to the Add Provider dialog.
- `settings` and the `host`/`config` imports are available to provider plugins, although this
  example uses neither. The component imports only the WIT types needed for the exported record and
  exports `aiproviderrouter:plugins/provider@0.1.0`.

The router validates each returned preset (key slug, single-line name/description, normalized
`http(s)` base URL, valid credential header/prefix, valid default headers) and rejects invalid,
failed or duplicate presets with a log entry instead of breaking the Add Provider dialog. Plugin
provider presets are disabled/hidden when the plugin is disabled, uninstalled or fails to load; a
warning with **Install bundled** appears on the Plugins page when the bundled copy is missing.

## Build

Prerequisites (the compiled `.wasm` is committed, so app/test builds do not need Rust):

```powershell
rustup target add wasm32-unknown-unknown
cargo install wasm-tools --locked
```

From the repository root:

```powershell
dotnet run --file tools/build-plugins.cs
```

Or build just this plugin:

```powershell
Set-Location plugins/anthropic-provider
cargo build --release --target wasm32-unknown-unknown
wasm-tools component new target/wasm32-unknown-unknown/release/anthropic_provider.wasm `
  -o anthropic-provider.wasm
wasm-tools component wit anthropic-provider.wasm
```

The component targets `wasm32-unknown-unknown` and has no WASI imports. The build tool wraps it
with `wasm-tools component new`, verifies that no `wasi:` import is present, and reports its
SHA-256. Commit `src/lib.rs`, `plugin.json` and the updated `.wasm`; normal .NET builds copy the
bundled files from this directory into app/test output.

## Package and install

```powershell
Compress-Archive -Path plugins/anthropic-provider/plugin.json, `
  plugins/anthropic-provider/anthropic-provider.wasm `
  -DestinationPath anthropic-provider.zip -Force
```

Install the zip from **Plugins → Install package…**. Newer versions require a higher semantic
`version`; the previous package is retained for **Rollback**. Provider presets follow plugin
enable/disable and ordering on the Plugins page. The bundled copy is seeded automatically on
existing installs, with `providerPluginSeeded` stored in `plugins.json`.

## Tests

- [`tests/AiProviderRouter.Tests/PluginManagerTests.cs`](../../tests/AiProviderRouter.Tests/PluginManagerTests.cs) —
  bundled seeding, `GetProviderPresetsAsync` output, exclusion from request pipelines,
  enable/disable/uninstall, and missing-bundled restore.
- [`tests/AiProviderRouter.Tests/PluginPackageTests.cs`](../../tests/AiProviderRouter.Tests/PluginPackageTests.cs) —
  `kind: "provider"` manifest rules and validation.
- [`tests/AiProviderRouter.Tests/RouterIntegrationTests.cs`](../../tests/AiProviderRouter.Tests/RouterIntegrationTests.cs) —
  end-to-end `/v1/messages` forwarding with an `x-api-key` stored key and
  `anthropic-version` default header.
- [`tests/AiProviderRouter.Tests/SettingsAndProtectionTests.cs`](../../tests/AiProviderRouter.Tests/SettingsAndProtectionTests.cs) —
  validation/normalization of provider credential header fields and default headers.

## Using this as a template for another provider plugin

1. Copy this directory and rename the crate, `.wasm` output and manifest `id`/`name`/`component`.
2. Keep `kind: "provider"` and omit `hooks`, `permissions` and `defaultProviderIds`.
3. Generate bindings from the shared contract:

   ```rust
   wit_bindgen::generate!({
       path: "../../wit",
       world: "provider-plugin",
   });
   ```

4. Implement `Guest::presets()` under
   `exports::aiproviderrouter::plugins::provider` and return one or more `ProviderPreset` records.
   Use a unique lowercase `key`, canonical `base-url` (the router appends the `/v1/...` tail below
   the base path), the provider's real credential header/prefix, and only required default headers.
5. Export the component and wrap it with `wasm-tools component new`; keep it free of WASI imports.
6. Add tests through `PluginManager.GetProviderPresetsAsync` and a router integration test if the
   credential/default-header behavior needs proving.
