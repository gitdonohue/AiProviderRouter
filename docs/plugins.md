# Plugins

AiProvider Router supports local plugins implemented as **WebAssembly components** whose interface is described by a **WIT** contract. Plugins transform outgoing provider requests and incoming responses without running native code in the router process.

The first bundled plugin, `opencode-go-session`, replaces the old built-in `x-opencode-session` injection. It is enabled for the `opencode-go` provider on new installations and is migrated from the previous `Inject x-opencode-session` setting on upgrade.

## Contract

The canonical contract is [`wit/http-transform.wit`](../wit/http-transform.wit), package `aiproviderrouter:plugins@0.1.0`.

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

- `id` must be lowercase letters, digits or dashes (1–64 characters). It is stable across updates.
- `version` must be semantic versioning (`1.2.3`, optional `-pre.release` and `+build`).
- `apiVersion` must currently be `0.1.0`.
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

- Enabled plugins are compiled once per installed version with [Wasmtime](https://github.com/bytecodealliance/wasmtime-dotnet) 51.0.2. A Wasmtime `Store` per plugin serializes calls into its component instance and preserves plugin state (for example Responses API affinity) across requests.
- Each request pins its pipeline to the runtimes that were loaded when it started. Installing, updating, disabling or removing a plugin retires old runtimes only after in-flight requests release their leases.
- Outgoing hooks run in the Plugins page order; incoming response hooks run in reverse order so layered transforms unwind symmetrically.
- Defaults per pipeline: 60,000,000 fuel units and a 2-second wall-clock limit per hook, 64 MiB linear memory, 16 MiB body payload limit, 200 headers, 32 KiB per header value and 128 KiB total headers. Exceeding a limit fails the request closed.
- Components must not import WASI or any host interface other than `aiproviderrouter:plugins/host@0.1.0`. Plugins needing filesystem, network, environment or subprocess access are rejected at load time because those capabilities are not provided.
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

### Current migration from built-in session injection

On first startup with plugin support:

- `Inject x-opencode-session = On` (or no previous setting) seeds the bundled `opencode-go-session` plugin **enabled**.
- `Inject x-opencode-session = Off` seeds it **disabled**.
- The legacy setting is removed from `settings.json`; subsequent state is controlled only from **Plugins → OpenCode Go Visual Studio Adaptor**.
- The old Core resolver has been removed. If the plugin is missing, disabled, uninstalled or fails to load, no silent built-in session injection occurs.

## Developer mode and plugin logs

Enable **Settings → Developer mode** to reveal the plugin log viewer:

- Filter by plugin and level (`debug`, `info`, `warn`, `error`).
- Pause/resume live refresh, clear logs (including rotated files), or open the log folder.
- Entries include timestamp, plugin id/version, connected request id, hook and message.
- The host import is rate-limited to 100 messages per plugin per second, truncates messages to 2,000 characters, keeps the newest 2,000 entries in memory for the UI and rotates the on-disk JSONL file at 2 MiB (two rotated files retained).
- Activity request details and CSV export also show which plugin versions ran, hook call counts, duration and whether output was modified.

## Building a plugin

WIT bindings are language-neutral. The bundled plugin and test fixture are written in Rust:

- Crate: [`plugins/opencode-go-session`](../plugins/opencode-go-session)
- Fixture: [`tests/fixtures/plugins/test-transform`](../tests/fixtures/plugins/test-transform)

The components target `wasm32-unknown-unknown` and are wrapped with `wasm-tools component new`; this emits a self-contained component with no WASI imports (Rust's `wasm32-wasip2` target imports WASI 0.2 resources that the .NET Wasmtime embedding cannot satisfy).

Prerequisites for rebuilding (not needed for normal `dotnet build` / `dotnet test`):

```powershell
rustup target add wasm32-unknown-unknown
cargo install wasm-tools --locked
pwsh -File tools/build-plugins.ps1
```

The script checks that generated components have no `wasi:` imports and reports their SHA-256. Commit the rebuilt `.wasm` alongside source and manifest changes. The normal .NET build copies the bundled plugin from `plugins/opencode-go-session/` into every app/test output.

## Future distribution (not yet implemented)

This first milestone stores and manages plugins locally. Manifest publisher/homepage fields, immutable installed versions, package digests and runtime leases are already in place for a later OCI distribution milestone:

- user-managed OCI registries and discovery;
- default project catalog under `ghcr.io/gitdonohue/aiproviderrouter/plugins` with a catalog artifact because public GHCR has no anonymous registry-wide catalog;
- manual/automatic updates with the same digest, signature and permission-escalation checks.

No registry network calls are made in this version.
