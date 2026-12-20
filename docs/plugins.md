# Plugins

AiProvider Router supports local plugins implemented as **WebAssembly components** whose interface is described by a **WIT** contract. Plugins transform outgoing provider requests and incoming responses without running native code in the router process.

Three first-party plugins ship with the app:

- **OpenCode Go Visual Studio Adaptor** (`plugins/opencode-go-session`, Rust): replaces the old built-in `x-opencode-session` injection. It is enabled for the `opencode-go` provider on new installations and is migrated from the previous `Inject x-opencode-session` setting on upgrade.
- **Header injection** (`plugins/header-injection`, **C# compiled to WASM**): owns the old Settings card for `User-Agent` override/value and `stream_options.include_usage` on streaming Chat Completions requests. It applies to all providers by default, and its options are edited on the Plugins page. The old built-in settings are migrated into this plugin's configuration on first startup.
- **Anthropic provider** (`plugins/anthropic-provider`, Rust, `kind: "provider"`): contributes the **Anthropic** option to the **Add Provider** dialog, including `https://api.anthropic.com/v1`, `x-api-key` authentication for router-stored keys, and the `anthropic-version: 2023-06-01` default header. See [`plugins/anthropic-provider/README.md`](../plugins/anthropic-provider/README.md).

## Contract

The canonical plugin interface contract is [`wit/plugin-interface.wit`](../wit/plugin-interface.wit), package `aiproviderrouter:plugins@0.1.0`.

A plugin component exports `aiproviderrouter:plugins/transform@0.1.0`:

```wit
transform: func(context: request-context, message: http-message) -> result<outcome, string>;
flush: func(context: request-context) -> result<outcome, string>;
```

The component imports `aiproviderrouter:plugins/host@0.1.0`:

```wit
log: func(level: level, message: string);
random-u64: func() -> u64;
```

It may also import `aiproviderrouter:plugins/config@0.1.0` to read its manifest-declared settings:

```wit
get: func(key: string) -> option<string>;
```

Plugins declare their role with `kind` in `plugin.json`:

- **`transform`** (default when omitted): exports `aiproviderrouter:plugins/transform@0.1.0` (world `plugin`), runs request/response hooks, and uses permissions.
- **`provider`**: exports `aiproviderrouter:plugins/provider@0.1.0` (world `provider-plugin`) and contributes presets to the **Add Provider** dialog. The `presets` function returns `result<list<provider-preset>, string>` with `key`, `name`, `base-url`, `description`, `api-key-header`, `api-key-prefix` and default headers. Provider plugins have no hooks or HTTP-message permissions and never join the request pipeline. Presets are validated and duplicate names/keys/URLs are skipped with a log message.

The host invokes `transform` for hooks listed in the manifest:

| Hook | When | Input `message` |
| --- | --- | --- |
| `outgoing-request` | Before the upstream call | Outgoing request headers and body |
| `incoming-response` | After response headers arrive, before streaming starts | Status, readable response headers, and for buffered responses the full body |
| `incoming-response-chunk` | For each transformed response chunk (SSE or transformed stream) | Current chunk as body |
| `flush` (end hook) | Once per response that ran a response hook | Returns bytes to append |

`outcome.change` is optional. Present fields replace the corresponding message fields; absent fields are left alone. `outcome.annotations` carries optional host-recognized session metrics (`session-id`, `session-source`, `session-injected`, `body-modified`) so the bundled OpenCode Go plugin keeps the Dashboard and Activity session counters accurate.

Bodies are passed as a `body { encoding, data }` record:

- `utf-8` for valid UTF-8 payloads such as JSON, SSE and text.
- `base64` for arbitrary binary payloads. Plugins that do not understand binary bodies should leave them unchanged.

## Manifest

Each package contains `plugin.json`, the component `.wasm` named by the manifest, and optionally its README (ignored by the installer):

```json
{
  "schemaVersion": 1,
  "id": "opencode-go-session",
  "name": "OpenCode Go Visual Studio Adaptor",
  "version": "0.1.0",
  "description": "Adds OpenCode Go's required x-opencode-session header...",
  "apiVersion": "0.1.0",
  "component": "opencode-go-session.wasm",
  "publisher": "AiProvider Router",
  "homepage": "https://github.com/gitdonohue/AiProviderRouter",
  "hooks": ["outgoing-request", "incoming-response", "incoming-response-chunk"],
  "permissions": [
    "request.headers.read",
    "request.headers.write",
    "request.body.read",
    "response.headers.read",
    "response.body.read"
  ],
  "defaultProviderIds": ["opencode-go"]
}
```

A plugin can declare editable settings. The manifest describes their controls; values are stored per installed plugin in `plugins.json` and exposed to the component through `config.get`:

```json
"settings": [
  {
    "key": "override-user-agent",
    "label": "Override User-Agent",
    "description": "When off, forward the client's value, falling back to User-Agent value if absent.",
    "type": "bool",
    "default": "true"
  },
  {
    "key": "user-agent",
    "label": "User-Agent value",
    "type": "string",
    "default": "AiProviderRouter/1.0 (Visual Studio Copilot)",
    "placeholder": "AiProviderRouter/1.0 (Visual Studio Copilot)",
    "maxLength": 200,
    "required": true,
    "visibleWhen": "override-user-agent=true"
  }
]
```

- `type` is `bool` or `string`; defaults must match the type.
- `visibleWhen` references another `bool` setting as `key=true` / `key=false`.
- `required` string values are enforced when visible. Strings reject control characters and enforce `maxLength`.
- Open **Plugins → Header injection → Settings** to edit the migrated User-Agent and streaming-usage options.

- `id` must be lowercase letters, digits or dashes (1–64 characters). It is stable across updates.
- `version` must be semantic versioning (`1.2.3`, optional `-pre.release` and `+build`).
- `apiVersion` must currently be `0.1.0`.
- `kind` is `transform` (default) or `provider`.
- `component` must be a plain `.wasm` file name in the package root.
- `publisher` is metadata for display and future OCI discovery.
- `defaultProviderIds` controls the provider filter chosen on first installation. Omit it to apply the plugin to all providers; an explicit empty list applies to no providers until configured.
- Installed user configuration (enabled state, provider filter, order, retained previous version, source metadata) is kept separately in `plugins.json`, not in the package.

### Permissions

| Permission | Grants |
| --- | --- |
| `request.headers.read` | Receive outgoing request headers |
| `request.headers.write` | Replace outgoing request headers |
| `request.body.read` | Receive outgoing request bodies |
| `request.body.write` | Replace outgoing request bodies |
| `response.headers.read` | Receive incoming response status and headers |
| `response.headers.write` | Change response status/headers |
| `response.body.read` | Receive buffered response bodies and streaming chunks |
| `response.body.write` | Replace response bodies/chunks and append flush bytes |
| `sensitive.headers` | Read and modify `Authorization`, `Proxy-Authorization`, `x-api-key`, `api-key`, `x-goog-api-key`, `anthropic-api-key`, `Cookie` and `Set-Cookie` |

Write permissions require the corresponding read permission. Without `sensitive.headers`, credential and cookie headers are removed from the message the plugin sees and are restored verbatim if the plugin rewrites the header list. Router-stored API keys are always applied **after** plugins run and are never exposed to them.

Updates that request new permissions are rejected unless the user explicitly approves the escalation in the install/update confirmation.

### Protected fields

Plugins cannot change the upstream URL, HTTP method, API path, hop-by-hop headers, `Host`, `Content-Length` or `Accept-Encoding`. Response status changes must be in the 200–599 range. Once a streaming response has started, status and headers can no longer be changed; body transforms are still allowed per chunk and in `flush`. Invalid output fails the request locally with `plugin_error`.

## Execution and isolation

- Enabled transform plugins are compiled once per installed version with [Wasmtime](https://github.com/bytecodealliance/wasmtime-dotnet) 51.0.2. Provider-catalog plugins are compiled in the same way and invoked only when the Add Provider dialog requests presets. A Wasmtime `Store` per plugin serializes calls into its component instance and preserves plugin state (for example Responses API affinity) across requests.
- Provider presets may specify a custom credential header/prefix and default headers. When a provider profile is created from an Anthropic preset, for example, router-stored keys are sent as `x-api-key` and `anthropic-version` is applied before request plugins run. Anthropic clients can use the router's native `/v1/messages` path; the router does not translate OpenAI Chat Completions/Responses payloads into Anthropic format.
- The app still supplies built-in presets (OpenCode Go, OpenCode pay-as-you-go, OpenAI, OpenRouter, Ollama and Custom); provider-plugin presets are appended and reorderable by plugin order.
- Each request pins its pipeline to the runtimes that were loaded when it started. Installing, updating, disabling or removing a plugin retires old runtimes only after in-flight requests release their leases.
- Outgoing hooks run in the Plugins page order; incoming response hooks run in reverse order so layered transforms unwind symmetrically.
- Defaults per pipeline: 500,000,000 fuel units and a 2-second wall-clock limit per hook, 64 MiB linear memory, 16 MiB body payload limit, 200 headers, 32 KiB per header value and 128 KiB total headers. Exceeding a limit fails the request closed.
- Components must only import the router host interfaces and—when needed by a language runtime, as with the C# component—WASI Preview 2. The host links Wasmtime's WASI Preview 2 functions against a minimal store configuration: no preopened directories, no arguments, no environment, no sockets/HTTP, and stdout/stderr captured into the plugin log store. Rust plugins are built without WASI imports; filesystem/network access is not provided by the router.
- A trap, fuel exhaustion, timeout or memory-limit failure quarantines that runtime. Matching requests keep failing closed until the plugin is disabled/re-enabled, updated or the app restarts.
- Plugins can still log any payload their permissions expose. Do not grant a plugin more access than it needs.

## Local installation and management

Open **Plugins** in the app to install, update, enable/disable, reorder, assign providers and uninstall plugins.

Supported local package forms:

1. A `.zip` or `.aiprplugin` archive containing `plugin.json` and the component at the archive root, or both inside one top-level folder.
2. A `.wasm` component selected next to its sidecar `plugin.json`.
3. A directory for tests/tools via `PluginPackageReader.ReadFromDirectory`.

Installing is staged and validated before it changes the active state:

- Manifest fields, package paths and the WebAssembly component header are validated.
- The component is compiled and instantiated against the WIT contract before files are committed.
- Updates must use a newer semantic version; the currently installed version is archived under `plugins/previous/<id>/<old-version>/` and state keeps the last retained version. **Rollback** swaps back to it. The same version cannot be reinstalled with different bytes; bump the version instead.
- Busy files are backed up with `.corrupt-<timestamp>.json` and defaults/bundled state are restored.

```text
%LOCALAPPDATA%\AiProviderRouter\
  plugins.json                      installed state, filters, order, approvals
  plugins\installed\<id>\<version>\  active package (plugin.json + component)
  plugins\previous\<id>\<version>\   retained version for rollback
  logs\plugins\plugin.log           JSONL plugin logs (+ .1 / .2 rotation)
```

If the bundled plugin is missing, the Plugins page shows a warning and a **Restore bundled** action. Uninstalling it is allowed; it is not recreated until the user restores it.

### Current migration from built-in session and header injection

On first startup with plugin support:

- `Inject x-opencode-session = On` (or no previous setting) seeds the bundled `opencode-go-session` plugin **enabled**.
- `Inject x-opencode-session = Off` seeds it **disabled**.
- `Override User-Agent`, `User-Agent` and `Request token usage on streaming calls` seed the bundled `header-injection` plugin's `override-user-agent`, `user-agent` and `inject-stream-usage` settings. Missing legacy values use the plugin manifest defaults.
- Legacy keys are removed from `settings.json`; subsequent state is controlled only from **Plugins** (provider filters, enable/disable, order, per-plugin Settings).
- On existing installs upgraded to provider plugins, the bundled `anthropic-provider` plugin is seeded **enabled** and its preset appears in **Add Provider**. Uninstalling or disabling it removes the Anthropic preset until restored.
- The old Core session resolver and built-in User-Agent/stream-usage code have been removed. If a bundled plugin is missing, disabled, uninstalled or fails to load, no silent built-in fallback occurs.

## Developer mode and plugin logs

Enable **Settings → Developer mode** to reveal the plugin log viewer:

- Filter by plugin and level (`debug`, `info`, `warn`, `error`).
- Pause/resume live refresh, clear logs (including rotated files), or open the log folder.
- Entries include timestamp, plugin id/version, connected request id, hook and message. WASI stdout/stderr from components (for example the C# runtime's error output) is captured into the same log with the plugin identity.
- The host import is rate-limited to 100 messages per plugin per second, truncates messages to 2,000 characters, keeps the newest 2,000 entries in memory for the UI and rotates the on-disk JSONL file at 2 MiB (two rotated files retained).
- Activity request details and CSV export also show which plugin versions ran, hook call counts, duration and whether output was modified.

## Building a plugin

WIT bindings are language-neutral. The app ships plugins built two ways:

### C# compiled to WASM (`Header injection`)

- Project: [`plugins/header-injection/HeaderInjection.csproj`](../plugins/header-injection/HeaderInjection.csproj)
- Source: [`plugins/header-injection/Plugin.cs`](../plugins/header-injection/Plugin.cs)
- Output: [`plugins/header-injection/header-injection.wasm`](../plugins/header-injection/header-injection.wasm)

It targets `net11.0` / `wasi-wasm` with `BytecodeAlliance.Componentize.DotNet.Wasm.SDK` (componentize-dotnet + NativeAOT-LLVM + wit-bindgen) and imports the C# runtime bindings for `config.get`. A `NuGet.config` in the plugin folder adds the `dotnet-experimental` feed required by the toolchain. `HeaderInjection.csproj` copies the published component to `header-injection.wasm` after publish.

The C# runtime imports WASI Preview 2 (`wasi:io`, `wasi:cli`, `wasi:filesystem/types`, `wasi:clocks`, `wasi:random`, ...). That is why `PluginRuntime` links the router's host imports alongside Wasmtime's WASI Preview 2 definitions and gives each store a minimal WASI configuration (no filesystem preopens, args or environment; stdout/stderr become plugin log entries).

### Rust (`OpenCode Go Visual Studio Adaptor`, `Anthropic provider` and test fixture)

- Transform plugin: [`plugins/opencode-go-session`](../plugins/opencode-go-session)
- Provider plugin: [`plugins/anthropic-provider`](../plugins/anthropic-provider)
- Test fixture: [`tests/fixtures/plugins/test-transform`](../tests/fixtures/plugins/test-transform)

The Rust components target `wasm32-unknown-unknown` and are wrapped with `wasm-tools component new`; this emits self-contained components with no WASI imports, so they do not depend on a WASI host context.

Prerequisites for rebuilding (not needed for normal `dotnet build` / `dotnet test`, because the compiled `.wasm` files are committed):

```powershell
rustup target add wasm32-unknown-unknown
cargo install wasm-tools --locked
dotnet run --file tools/build-plugins.cs
```

The tool builds the C# component, builds/wraps all three Rust components, checks the expected imports/exports, verifies Rust components have no `wasi:` imports, and reports each SHA-256. It also requires the componentize-dotnet NuGet packages (restored from `nuget.org` and the `dotnet-experimental` feed). Commit the rebuilt `.wasm` alongside source and manifest changes. The normal .NET build copies all bundled plugins into every app/test output.

## Future distribution (not yet implemented)

This first milestone stores and manages plugins locally. Manifest publisher/homepage fields, immutable installed versions, package digests and runtime leases are already in place for a later OCI distribution milestone:

- user-managed OCI registries and discovery;
- default project catalog under `ghcr.io/gitdonohue/aiproviderrouter/plugins` with a catalog artifact because public GHCR has no anonymous registry-wide catalog;
- manual/automatic updates with the same digest, signature and permission-escalation checks.

No registry network calls are made in this version.
