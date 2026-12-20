# OpenCode Go Visual Studio Adaptor plugin

This is the **`opencode-go-session`** plugin for AiProvider Router, distributed through the default
GitHub OCI plugin catalog (`ghcr.io/gitdonohue/aiproviderrouter/plugins`, tag `catalog`) rather than
bundled with the app. It is a Rust-authored WebAssembly component that implements the shared plugin
interface in [`wit/plugin-interface.wit`](../../wit/plugin-interface.wit), and it is also the
reference example for a **Rust plugin with response hooks and state across a request**.

It replaces the router's old built-in `x-opencode-session` injection. OpenCode Go rejects requests
that do not include this header (`400 MissingSessionID`); Visual Studio 2026's custom endpoint does
not add it itself.

## What it does

- Preserves a non-empty `x-opencode-session` supplied by the client.
- Otherwise adds a stable `ses_<32 lowercase hex>` session id derived deterministically from the
  conversation, or generates a random id when no anchor exists.
- Tracks Responses API `previous_response_id` chains by remembering which session produced each
  `resp_...` id. This works for buffered JSON responses and for SSE streams split at arbitrary
  chunk boundaries.
- Exposes session details to the router's Activity/Dashboard metrics through outcome annotations.
- Writes debug messages to the Developer-mode plugin log through the host `log` import.

The component has **no WASI imports**. It imports only the router host (`host@0.1.0`); it does not
import `config`, so it has no user-editable settings.

## Files

| File | Purpose |
| --- | --- |
| `plugin.json` | Package manifest: id, version, hooks, permissions and default provider filter |
| `src/lib.rs` | Plugin implementation and SSE parser |
| `Cargo.toml` / `Cargo.lock` | Rust crate and pinned dependencies (`wit-bindgen`, `serde_json`, `sha2`) |
| `opencode-go-session.wasm` | Compiled WIT component committed for packaging, OCI publication and tests |

The plugin id is `opencode-go-session`; the display name is **OpenCode Go Visual Studio Adaptor**.
The id stays stable across updates and renames.

## Interface used

The crate generates bindings from the canonical `wit/` directory:

```rust
wit_bindgen::generate!({
    path: "../../wit",
    world: "plugin",
});

export!(Component);
```

The `plugin` world requires:

- **Export** `aiproviderrouter:plugins/transform@0.1.0`
  - `transform(context, message) -> result<outcome, string>`
  - `flush(context) -> result<outcome, string>`
- **Import** `aiproviderrouter:plugins/host@0.1.0`
  - `log(level, message)` — debug progress messages
  - `random-u64()` — two calls build a random `ses_...` fallback id

`types`, `host` and `config` are defined in
[`wit/plugin-interface.wit`](../../wit/plugin-interface.wit). The host applies permission filtering
before calling the component. This plugin requests:

| Permission | Why |
| --- | --- |
| `request.headers.read` | Detect an existing `x-opencode-session` |
| `request.headers.write` | Add/replace the session header |
| `request.body.read` | Derive a stable id from message text, body keys or metadata |
| `response.headers.read` | Receive response metadata for observing hooks |
| `response.body.read` | Inspect buffered responses and SSE chunks for `resp_...` ids |

It deliberately does **not** request request/response body write permissions or
`sensitive.headers`; credentials are hidden from it and request/response bodies pass through
unchanged.

## Hooks and behavior

### `outgoing-request`

1. Requests to `embeddings`, `systemone`, and `GET`/`HEAD` `models` endpoints are exempt and returned
   unchanged with no annotations.
2. A non-empty `x-opencode-session` header is trimmed, clamped to 512 characters, preserved, and its
   session/response affinity is still tracked.
3. Without that header, precedence is:
   1. **Previous response affinity** — `previous_response_id` resolves through the plugin's bounded
      affinity map (2,000 entries).
   2. **Top-level body keys** — first non-empty `prompt_cache_key`, `session_id`,
      `conversation_id`, `thread_id`; material is `field:<key>:<value>`.
   3. **Metadata keys** — the same keys inside `metadata`; material is
      `metadata:<key>:<value>`.
   4. **Conversation fingerprint** — first non-empty user message text from chat/Anthropic
      `messages` or Responses `input` (string or array). Multimodal array parts add `[type]`
      markers. Material is `conversation:<text with normalized line endings and trimmed>`.
   5. **Random fallback** — `ses_` plus 16 bytes from two `random-u64` host calls.
4. For derived ids, `ses_` is followed by the first 16 bytes of SHA-256(material) as lowercase hex.

The plugin returns the updated header list as `change.headers`, leaving the body untouched. It also
returns `annotations`:

- `session-id` — resolved id
- `session-source` — `preserved`, `derived-previous-response`, `derived-key`,
  `derived-conversation` or `generated`
- `session-injected` — `true` when it was added/derived rather than preserved
- `body-modified` — absent

The router maps these strings back to its session metrics counters and Activity display.

### `incoming-response`

For a buffered response, the host passes the complete body as a `body { encoding, data }` record.
The plugin parses JSON and remembers an id starting with `resp_` (root `id` or `response.id`) for
the request's session. It does not modify status, headers or body.

### `incoming-response-chunk`

For SSE responses the host passes each chunk as UTF-8 body data. The plugin incrementally parses
SSE `data:` events (handling arbitrary split points, CRLF, multiline data and a UTF-8 BOM), looking
for a `resp_...` id in `response.id` or `id`. Chunks pass through unchanged.

### `flush`

At the end of every response the host calls `flush`. The plugin finalizes any pending SSE line/event,
stores the response-id → session-id affinity and removes per-request state. This also runs as
cleanup when an upstream request fails before a response completes.

State is held in a process-wide `Mutex` inside the component instance and persists across requests
until the runtime is reloaded or the app restarts.

## Manifest

[`plugin.json`](plugin.json) declares:

- `hooks`: `outgoing-request`, `incoming-response`, `incoming-response-chunk`
- `permissions`: the five read permissions listed above
- `defaultProviderIds`: `["opencode-go"]` — on first migration it is assigned only to the
  `opencode-go` provider; you can change this under **Plugins → Providers**
- No `settings` block, so no Configure/Settings dialog is shown for this plugin

On first startup after upgrading from the pre-plugin app, the old **Inject x-opencode-session**
setting selected the initial enabled state (`On`/absent → enabled, `Off` → disabled) and the legacy
field was removed from `settings.json`. On current versions, enable/disable, provider filters and
order are managed on the **Plugins** page.

## Build

Prerequisites (only needed when rebuilding; the compiled `.wasm` is committed):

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
Set-Location plugins/opencode-go-session
cargo build --release --target wasm32-unknown-unknown
wasm-tools component new target/wasm32-unknown-unknown/release/opencode_go_session.wasm `
  -o opencode-go-session.wasm
wasm-tools component wit opencode-go-session.wasm
```

The build uses `wasm32-unknown-unknown` + `wit-bindgen` and lets `wasm-tools component new` wrap the
core module into a component. `wasm32-wasip2` is intentionally not used, so `std` does not pull in
WASI imports. After building, commit both source and the updated `.wasm`. Normal app builds do not
bundle this component into the app output; the tests project copies it so tests can install the
fixture package, and the OCI artifact is published from `plugins/opencode-go-session/`.

## Package and install

The installable package is just `plugin.json` next to the component:

```powershell
Compress-Archive -Path plugins/opencode-go-session/plugin.json, `
  plugins/opencode-go-session/opencode-go-session.wasm `
  -DestinationPath opencode-go-session.zip -Force
```

Install `opencode-go-session.zip` from **Plugins → Install package…**, or first opt in to the optional project catalog with **Plugins → Add AiProvider Router registry**, then check updates and install the published release from **Available Plugins**.
Updates require a higher semantic `version` in `plugin.json`; the previous version is retained
for **Rollback**, and provider filters, enabled state and order are preserved.

Published artifact layout:

- Plugin repository: `ghcr.io/gitdonohue/aiproviderrouter/plugins/opencode-go-session`, tag `0.1.0`
- Catalog: `ghcr.io/gitdonohue/aiproviderrouter/plugins`, tag `catalog`
- Catalog entry `digest`: the exact plugin manifest digest

Earlier app versions bundled a copy of this plugin. On upgrade, an already-installed copy stays
installed and functional (displayed as a legacy bundled copy); fresh installations obtain it
from the OCI catalog. Uninstalling the legacy copy and installing from the catalog switches it to
registry source metadata.

## Tests

Repository tests for this plugin use the compiled component through the real Wasmtime runtime:

- [`tests/AiProviderRouter.Tests/OpenCodePluginTests.cs`](../../tests/AiProviderRouter.Tests/OpenCodePluginTests.cs) -
  header preservation, fingerprints across turns, multimodal parts, body key precedence, Responses
  input forms, buffered and split-SSE affinity, exemptions, provider filtering and hidden credentials.
- [`tests/AiProviderRouter.Tests/RouterIntegrationTests.cs`](../../tests/AiProviderRouter.Tests/RouterIntegrationTests.cs) -
  end-to-end proxying with the component loaded by `PluginManager`.
- [`tests/AiProviderRouter.Tests/PluginManagerTests.cs`](../../tests/AiProviderRouter.Tests/PluginManagerTests.cs) -
  legacy upgrade behavior, registry installation and update/rollback flows.

```powershell
dotnet test tests/AiProviderRouter.Tests/AiProviderRouter.Tests.csproj
```

## Using this as a template for another Rust plugin

1. Copy this directory and choose new crate/package/component names.
2. Update `plugin.json` (`id`, `name`, `version`, `component`, hooks, permissions, optional
   `settings`) and rename the compiled output to match `component`.
3. Keep `path: "../../wit"` and `world: "plugin"` when building from `plugins/<your-plugin>/src` so
   bindings come from the shared interface, not a private copy.
4. Implement `Guest::transform` and `Guest::flush`; return `Outcome { change: None, .. }` when a hook
   should not modify anything.
5. Request the minimum permissions; header/body writes require their corresponding reads. Only add
   `sensitive.headers` if you genuinely need credentials or cookies.
6. Build with `wasm32-unknown-unknown` + `wasm-tools component new` unless your plugin needs WASI.
   If it does, remember the router provides only a minimal WASI Preview 2 context (no filesystem
   preopens, arguments, environment or sockets; stdout/stderr are logged).
7. Add package/manifest tests. Include its `plugin.json` and `.wasm` as `<Content>` in the tests
   project; if it should ship bundled with the app, also include them in
   [`src/AiProviderRouter.Core/AiProviderRouter.Core.csproj`](../../src/AiProviderRouter.Core/AiProviderRouter.Core.csproj)
   and register its bundled id in `PluginManager`.
