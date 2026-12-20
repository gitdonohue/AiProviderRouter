# AiProvider Router

A WinUI 3 tray application that puts a local, OpenAI-compatible endpoint in front of OpenCode Go (and any other OpenAI-compatible provider) so that clients which don't send OpenCode's required session header — most importantly **Visual Studio 2026 Copilot's Custom Endpoint** — just work.

```text
Visual Studio 2026 Copilot ──► http://127.0.0.1:8787/v1 ──► AiProvider Router ──► https://opencode.ai/inference/go/openai/v1
   (Custom Endpoint, OpenAI-compatible)      WIT/WASM plugin pipeline + usage capture       (requests/responses transformed by plugins)
```

OpenCode Go answers requests without `x-opencode-session` with:

```json
{"type":"error","error":{"type":"MissingSessionID","message":"Request is missing x-opencode-session and cannot be routed efficiently. ..."}}
```

AiProvider Router ships sandboxed **WIT/WebAssembly plugins**: the Rust `opencode-go-session` plugin (installed from the project's OCI plugin registry) injects a **stable per-conversation** `x-opencode-session`, the C#-compiled-to-WASM `header-injection` plugin applies the configurable `User-Agent` and streaming usage defaults, and the bundled Rust `common-providers` plugin contributes Anthropic and 12 popular provider presets. Plugins are managed from the **Plugins** page, can be installed from local packages or discovered/updated from OCI registries, and can transform outgoing provider requests and incoming responses/chunks. The router records metrics for every call it ushers through.

![Dashboard](docs/screenshots/dashboard.png)

## Features

- **Local endpoint** — Kestrel on `127.0.0.1:8787` (loopback only, configurable port). OpenAI-compatible paths under `/v1/...`: Chat Completions, Responses, Models, Embeddings and any future `/v1/*` route are passed through.
- **Fixes `400 MissingSessionID` via a real plugin** - opt in to the AiProvider Router plugin registry on the **Plugins** page and install the `opencode-go-session` WebAssembly component from **Available Plugins**. It derives `ses_<32 hex>` from the first user message, so it stays stable across turns even when system prompts change; also understands `prompt_cache_key`, `session_id` / `conversation_id` / `thread_id`, `metadata.*`, and Responses API `previous_response_id` chains. An existing `x-opencode-session` from the client is always preserved. The old built-in Core resolver has been removed; disabling or uninstalling the plugin disables session injection. Earlier app versions that seeded a bundled copy keep that installed copy on upgrade.
- **WIT/WASM plugin system** - plugins are WebAssembly components implementing [`wit/plugin-interface.wit`](wit/plugin-interface.wit), compiled and run in Wasmtime with fuel, wall-clock, memory, header and payload limits. Transform plugins can have manifest-declared settings and transform outgoing request headers/bodies and incoming response bodies/chunks. **Provider-catalog plugins** (`kind: "provider"`) contribute options to the Add Provider dialog and never run in the request pipeline. Install/update/rollback/uninstall, enable/disable, provider filters, execution order and per-plugin settings are managed on the **Plugins** page. Plugins can also be discovered, installed and updated from user-managed **OCI registries** (generic OCI Distribution v2 registries such as GHCR). No registry is configured by default; the optional project catalog at `ghcr.io/gitdonohue/aiproviderrouter/plugins` (tag `catalog`, currently advertising OpenCode Go Visual Studio Adaptor 0.1.0) is opt-in via **Add AiProvider Router registry** on the Plugins page. Manual **Check updates** and per-plugin Install/Update actions sit beside an opt-in automatic-update startup pass that skips permission escalations for approval. Bundled plugins are the C# `header-injection` plugin and Rust `common-providers` plugin; the Rust `opencode-go-session` plugin is distributed from the OCI catalog. Compiled components are committed. See [docs/plugins.md](docs/plugins.md).
- **User-Agent and streaming usage are plugins** — the C# `Header injection` plugin owns the former Settings card: `Override User-Agent` + value (default `AiProviderRouter/1.0 (Visual Studio Copilot)`) and `Request token usage on streaming calls` (`stream_options.include_usage=true` for streaming Chat Completions unless already set). Existing settings migrate into the plugin automatically.
- **Multiple providers, one endpoint** - manage provider profiles with built-in presets for OpenCode Go, OpenCode pay-as-you-go, OpenAI, OpenRouter, Ollama and custom URLs, plus presets contributed by plugins. The bundled Rust **Common providers** plugin adds the **Anthropic** preset (`https://api.anthropic.com/v1`, native Messages API `/v1/messages`, `x-api-key` credential header and `anthropic-version: 2023-06-01` default header) plus 12 OpenAI-compatible presets: Google Gemini, Groq, Mistral AI, DeepSeek, xAI, Together AI, Fireworks AI, Perplexity, Cerebras, Cohere, Moonshot AI and Alibaba Cloud Qwen. OpenCode Go starts as the default profile on first run but is not special: it can be edited or deleted like any other provider. Switch the active route with one click; every provider also gets a dedicated prefix `/p/{provider-id}/v1/...`.
- **API key flexibility** - forward the key each client sends (default; Visual Studio already holds your OpenCode key) or store a per-provider key encrypted with Windows DPAPI that replaces the client's `Authorization` header.
- **Tray icon** — closing the window hides it to the notification area; the router keeps serving. Left-click reopens the window; right-click opens the menu: Open, Start/Stop router, Copy endpoint URL, Open data folder, Exit. Launching the `.exe` again brings the running instance to the front.
- **Observability** — live dashboard (requests, success rate, average latency and first-token latency, prompt/completion/cached tokens, sessions routed, 30-minute request-volume chart, top models, recent requests), an Activity log with filters, plugin invocation details and CSV export, and a **Developer mode** in Settings that reveals filterable/live plugin logs.
- **Streaming aware** — SSE bytes are relayed and flushed chunk-by-chunk while plugins can transform chunks and the router watches events for usage. The bundled Header injection plugin optionally adds `stream_options.include_usage=true` to streaming Chat Completions requests (on by default) so token counts are reported.

## Requirements

- Windows 10 1809+ / Windows 11 (developed and tested on Windows 11, build 26300)
- .NET 11 SDK (the projects target `net11.0` / `net11.0-windows10.0.19041.0`); the `Wasmtime` 51.0.2 NuGet package supplies the component runtime and Windows x64 native library
- Rust + `wasm-tools` and the componentize-dotnet/NativeAOT-LLVM NuGet packages only if you want to rebuild plugin `.wasm` components from source; the compiled bundled/registry plugin components and test fixture are committed
- Windows App SDK 2.7 (restored automatically via NuGet; the app is unpackaged, x64, and self-contained for Windows App SDK)
- Visual Studio 2026 18.12+ with **Bring Your Own Model / Custom Endpoint** and an OpenCode Go subscription/API key for the end-to-end scenario

## Build, run, test

```powershell
# From the repository root
dotnet build AiProviderRouter.sln -c Debug
dotnet test tests/AiProviderRouter.Tests/AiProviderRouter.Tests.csproj

# Optional: rebuild the bundled/test WIT components (committed .wasm files are used otherwise)
dotnet run --file tools/build-plugins.cs

# Run the app (unpackaged WinUI 3 exe)
.\src\AiProviderRouter.App\bin\x64\Debug\net11.0-windows10.0.19041.0\win-x64\AiProviderRouter.exe
```

Publish a release folder:

```powershell
dotnet publish src/AiProviderRouter.App/AiProviderRouter.App.csproj -c Release -r win-x64 --self-contained false -o publish
.\publish\AiProviderRouter.exe
```

`--self-contained true` also bundles the .NET runtime if you want a fully standalone folder. Icons are generated by `dotnet run --file tools/generate-icons.cs`.

## Connect Visual Studio 2026 Copilot

1. Start AiProvider Router and keep it running. The Dashboard header shows **Router running**, the local endpoint URL, a Copy endpoint button and a Start/Stop router button.
2. In Visual Studio 2026, open Copilot Chat → model picker → **Manage models → Add model provider → Custom Endpoint**.
3. Name it (for example `OpenCode Go (Router)`), set the endpoint URL to `http://127.0.0.1:8787/v1` (use **Copy endpoint** on the Dashboard or Providers page), and pick **OpenAI-compatible Completions** as the API format (Responses also works).
4. API key: paste your OpenCode Go key (`oc_sk_...`).
   - By default the router forwards the `Authorization` header Visual Studio sends. Leave router-stored API key off unless you want the router to substitute its own key (then Visual Studio's key can be any non-empty placeholder).
   - If you previously configured OpenCode Go directly against `https://opencode.ai/inference/go/openai/v1`, edit that custom provider and change its URL to the local endpoint.
5. Add/select a model (for example `deepseek-v4.1-flash`), choose it in the model picker, and start an Agent chat. Traffic appears on the Dashboard/Activity pages.
6. Keep the router running - closing its window hides it to the tray and does not stop the endpoint.

![Providers](docs/screenshots/providers.png)

## How requests are routed

Local base URL: `http://127.0.0.1:8787/v1` (change the port in Settings).

| Client calls | Router forwards to (active provider) |
| --- | --- |
| `POST /v1/chat/completions` | `{provider.BaseUrl}/chat/completions` |
| `POST /v1/responses` | `{provider.BaseUrl}/responses` |
| `GET /v1/models` | `{provider.BaseUrl}/models` |
| `POST /v1/embeddings` | `{provider.BaseUrl}/embeddings` |
| `POST /v1/messages` | `{provider.BaseUrl}/messages` (Anthropic Messages API path) |
| any other `/v1/...` | `{provider.BaseUrl}/...` (catch-all pass-through) |
| `POST /p/{provider-id}/v1/...` | same mapping, but pinned to that provider |
| `GET /health` | router status JSON (not proxied) |
| `GET /` | small service description JSON |

For OpenCode Go, `provider.BaseUrl` is `https://opencode.ai/inference/go/openai/v1` (the `chat-completions` base URL returned by `GET https://opencode.ai/inference/go/v1/models`). If you paste `https://opencode.ai/inference/go` or `https://opencode.ai/inference`, the app normalizes it to the OpenAI-compatible surface automatically.

Other clients can address `/chat/completions` and `/models` without the `/v1` prefix too. Query strings are preserved. Request/response bodies are relayed byte-for-byte except when an enabled plugin changes them. Plugin failures are fail-closed: a request that matches a plugin which traps, times out, exceeds limits or returns invalid output receives a local `500 plugin_error` (or the stream is aborted) rather than silently skipping the plugin.

### Plugins

Each routed request acquires a pipeline containing the enabled plugins assigned to its provider, in the order shown on the **Plugins** page:

1. **Outgoing** — plugins run top-to-bottom against request headers/body. Router-stored API keys are applied after plugins run and are never exposed to them; sensitive headers are hidden unless a plugin has the `sensitive.headers` permission.
2. **Upstream** — the request is sent with the transformed headers/body; `Content-Length` is recalculated by the HTTP stack.
3. **Incoming** — response hooks run in reverse plugin order. Buffered responses allow status/header/body changes, while streaming responses transform each chunk and can append bytes in `flush`. Hop-by-hop headers and `Content-Length` stay router-controlled.

Installed package state lives in `plugins.json`; packages live under `plugins/installed/<id>/<version>/`. Configured OCI registries live in `registries.json` (opt-in; empty until you add one; tokens DPAPI-protected); the Plugins page discovers plugin releases from their catalog artifacts, verifies pinned manifest/config/component SHA-256 digests, and offers manual installs/updates plus opt-in automatic startup updates that never approve new permissions. Transform plugins run in the request pipeline; provider-catalog plugins (`kind: "provider"`) are invoked only when **Add Provider** is opened to list plugin-provided presets. The bundled **Common providers** plugin supplies Anthropic and 12 popular provider presets (`key`, `name`, `base-url`, `description`, `api-key-header`, `api-key-prefix` and default headers) from its Rust component; provider profiles created from them store those auth/header choices. The default **OpenCode Go Visual Studio Adaptor** transform plugin is installed from the OCI catalog. Presets are validated and duplicate keys/names/URLs are ignored with a log entry. See [docs/plugins.md](docs/plugins.md) and the example READMEs in [`plugins/opencode-go-session`](plugins/opencode-go-session/README.md), [`plugins/header-injection`](plugins/header-injection/README.md) and [`plugins/common-providers`](plugins/common-providers/README.md) for the WIT contract, manifest, provider-catalog interface, OCI artifact layout, permissions, sandbox limits, migration and build instructions.

### What gets injected

| Header | Behavior |
| --- | --- |
| `x-opencode-session` | The **OpenCode Go Visual Studio Adaptor** plugin (installed from the opt-in OCI registry) preserves an existing non-empty value. Otherwise it adds one (unless disabled/uninstalled or the endpoint is exempt - `GET/HEAD models`, `embeddings`, `systemone`). It is assigned to the `opencode-go` provider by default. |
| `User-Agent` | The bundled **Header injection** plugin (C# → WASM): when **Override User-Agent** is on (default), replaced with the configured value. When off, the client's value is forwarded (falling back to the configured value if the client sent none). |
| `Authorization` | Built in: forwarded from the client, or replaced with `Bearer <router-stored key>` when the provider has **Use a router-stored API key** enabled. With stored-key mode, a missing key returns `503` JSON (`router_key_missing`) without calling upstream. |
| `Accept-Encoding` | Dropped so upstream responses are never compressed in a way that hides usage events or breaks SSE relaying. |

Hop-by-hop headers (`Connection`, `Transfer-Encoding`, `Content-Length`, `Host`, etc.) are handled by the HTTP stack.

#### Session id derivation (bundled plugin)

The `opencode-go-session` component (`plugins/opencode-go-session`, installed from the plugin registry) implements this precedence when the client does not send `x-opencode-session`:

1. **Previous response affinity** — for Responses API calls with `previous_response_id`, the router remembers which session produced that response id (`resp_...`) and reuses it.
2. **Explicit body keys** — top-level `prompt_cache_key`, `session_id`, `conversation_id`, `thread_id`, or the same keys inside `metadata`.
3. **Conversation fingerprint** — the first `user` message text (chat/Anthropic `messages`, or Responses `input` string/array). Multimodal parts contribute their type marker (for example `[image_url]`), so different first turns don't collide. The id is `"ses_" + first 16 bytes of SHA-256("conversation:" + normalized text)` in lowercase hex. It does **not** depend on the system prompt or later turns, so it stays stable across turns and is deterministic across restarts.
4. **Random** — a random `ses_...` id if there is no anchor at all, so a chat request never reaches OpenCode Go without the header.

Embeddings, `systemone` and models listing are exempt from session injection, matching OpenCode Go's docs. To disable injection, disable or uninstall **OpenCode Go Visual Studio Adaptor** on the Plugins page (or change its provider filter).

#### Streaming and usage

- SSE (`text/event-stream`) responses are forwarded chunk-by-chunk and flushed immediately; enabled plugins may transform chunks and append bytes in `flush`, while the router parses the final client-facing SSE events for usage. Plugin hooks run in reverse order on responses.
- The bundled C# **Header injection** plugin adds `stream_options.include_usage=true` to streaming Chat Completions bodies that don't already specify it when **Request token usage on streaming calls** is on (default). An explicit `include_usage` chosen by the caller is never overridden. Turn this off in **Plugins → Header injection → Settings** if a custom provider rejects `stream_options`.
- Usage extraction understands OpenAI Chat Completions (`prompt_tokens`, `completion_tokens`, `prompt_tokens_details.cached_tokens`), OpenAI Responses (`input_tokens`, `output_tokens`, `input_tokens_details.cached_tokens`), and Anthropic-style `usage` objects. If a provider reports no usage, token fields show `—`.
- Upstream errors are passed through with their original status code and body; router/connectivity failures return JSON errors (`upstream_unreachable` 502, `upstream_timeout` 504, `router_key_missing`/`router_key_error` 503, etc.).

## Observability

The **Dashboard** shows:

- Total requests, success rate, failed/canceled counts, in-flight count
- Average latency and average first-token/first-byte latency
- Prompt, completion and cached token totals
- Distinct sessions routed, plus injected vs client-preserved header counts
- Request volume per minute for the last 30 minutes (failed requests in red)
- Top models by call count, with average latency and tokens
- The eight most recent requests

The **Activity** page keeps the latest 500 calls with search, outcome filters, click-for-details (upstream URL, provider, model, result, latency, first token, streamed/buffered, token breakdown, session id and derivation source, payload sizes, whether the body was modified, plugin names/versions, hook invocation counts and durations, client User-Agent, error) and **Export CSV** of the filtered view. **Clear log** resets counters, per-model stats and records.

Prompt and completion **content is never stored or logged** by the router. Metrics are persisted to `%LOCALAPPDATA%\AiProviderRouter\metrics.json` (debounced) so they survive restarts; in-flight requests are not persisted. Plugins may write their own log messages (including payload data their permissions expose) through the host logging import; these are shown only in **Settings → Developer mode** and in `logs/plugins/plugin.log`.

![Activity](docs/screenshots/activity.png)

## Tray behavior and startup

- Closing the window (X) hides it to the notification area; the router keeps running. The first close shows a tray balloon explaining this.
- Left-click (or double-click) the tray icon to reopen the window; right-click for:
  - Open AiProvider Router
  - Router status line
  - Start router / Stop router
  - Copy endpoint URL
  - Open data folder
  - Exit (stops the router, flushes metrics and removes the tray icon)
- The exe is single-instance: launching it again while it is running in the tray brings the existing window to the front.
- **Settings → Start automatically when I sign in to Windows** adds/removes `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\AiProviderRouter` with `--minimized`, so sign-in starts directly in the tray (no elevation needed).
- Tray tooltip shows whether the router is running/stopped, the port, and the active provider.

## Settings

- **Listen port** - 1024-65535; saving while running restarts Kestrel on the new port. If a client such as Visual Studio already points at the router, update its base URL to the new port.
- **Start router when the app launches** — default on.
- **Plugins** - install local `.zip`/`.aiprplugin` packages or `.wasm` + sidecar `plugin.json`, enable/disable, edit provider filters, configure manifest-declared plugin settings, reorder plugins, update, roll back to the retained previous version, uninstall, and restore missing bundled plugins. The **Plugin registries** card adds/removes OCI registry repositories, checks catalogs for updates, shows one latest release per plugin with Install/Update actions (currently **OpenCode Go Visual Studio Adaptor** when the optional catalog is enabled) and toggles **Automatic updates**. No registry is configured by default; use **Add AiProvider Router registry** to opt in to `ghcr.io/gitdonohue/aiproviderrouter/plugins` or **Add registry…** for a custom OCI repository. Installed plugins show their source (bundled, legacy bundled copy, local package or OCI registry reference/digest). The C# **Header injection** plugin receives the migrated User-Agent and streaming-usage settings; the bundled Rust **Common providers** plugin supplies the Add Provider Anthropic preset and 12 common OpenAI-compatible providers. The former Settings **Header injection** card was removed.
- **Developer mode** — reveals plugin logs with plugin/level filters, live/pause refresh, clear logs and open log folder.
- **Provider profiles** - add/edit/delete, activate, choose key mode. Profiles store a credential header/prefix (default `Authorization` / `Bearer `) and optional default headers from the selected preset (Anthropic uses `x-api-key` with an empty prefix and `anthropic-version: 2023-06-01`). Add Provider lists built-in presets plus enabled provider-plugin presets. Every provider, including the default OpenCode Go profile, is regular and editable/deletable. If you delete every provider, `/v1/...` returns HTTP 503 until you add one.
- **Stored API keys** — encrypted with Windows DPAPI (current-user scope) before being written to `settings.json`; plaintext never touches disk. If DPAPI decryption fails (for example, the file was copied from another Windows account), calls return `503 router_key_error`.

## Local data

Everything lives in `%LOCALAPPDATA%\AiProviderRouter` (override the folder with `AIPROVIDERROUTER_DATA_DIR` for testing):

| File | Purpose |
| --- | --- |
| `settings.json` | Port, provider profiles, Developer mode, automatic plugin updates and startup settings. Protected keys are DPAPI blobs. Corrupt files are backed up as `settings.json.corrupt-*.json` and defaults are restored. |
| `plugins.json` | Installed plugin enabled state, provider filters, order, approved permissions, per-plugin settings, source metadata, retained previous versions and bundled-seed migration markers. |
| `registries.json` | User-managed OCI registry definitions, catalog tags and optional DPAPI-protected registry credentials. Created when you add a registry; no registry is configured by default. |
| `plugins/installed/<id>/<version>/` | Active plugin package (`plugin.json` + `.wasm` component). `plugins/previous/...` keeps the rollback version. |
| `metrics.json` | Aggregates, per-minute buckets (24 h retention), per-model stats, session ids and latest 500 request records (including plugin invocation summaries). |
| `logs/app.log` | App-level diagnostics (startup/tray/UI failures). |
| `logs/plugins/plugin.log` | JSONL plugin logs written through the host import, with size rotation and filters in Settings → Developer mode. |

## Architecture

```
wit/plugin-interface.wit             Canonical plugin interface WIT contract (aiproviderrouter:plugins@0.1.0)
plugins/opencode-go-session/         OpenCode Go Visual Studio Adaptor transform plugin distributed via GHCR (Rust source + compiled .wasm + manifest)
plugins/header-injection/            Bundled Header injection transform plugin (C# source, componentize-dotnet project + compiled WASM component + manifest)
plugins/common-providers/            Bundled Common providers provider-catalog plugin (Anthropic + 12 OpenAI-compatible providers; Rust source + .wasm + manifest)
src/
  AiProviderRouter.Core/            net11.0 class library (no UI dependencies)
    Configuration/                  SettingsStore, DPAPI protection, JSON/atomic file helpers
    Models/                         RouterSettings, ProviderProfile, presets, RequestRecord
    Plugins/                        Plugin package/manifest/settings validation, PluginManager (install/update/
                                    rollback/providers/order/configuration), PluginRuntime (Wasmtime + WASI/config
                                    host imports), PluginPipeline (permissions/transforms/trace), PluginLogStore, WIT codec,
                                    PluginRegistryStore/Service, OciRegistryClient (OCI Distribution v2 catalogs, artifacts,
                                    Bearer/Basic auth, digest verification)
    Sessions/                       SseEventAccumulator (session derivation now lives in the WIT plugin)
    Proxy/                          RouterRequestHandler, UsageParser, RouterServer (Kestrel), RouterEngine (lifecycle)
    Metrics/                        MetricsStore, MetricsSnapshot
  AiProviderRouter.App/             Unpackaged WinUI 3 app (net11.0-windows10.0.19041.0, x64)
    App.xaml(.cs)                   Theming, single-instance mutex, tray wiring, clean exit
    MainWindow.xaml(.cs)            Custom title bar, NavigationView with footer Settings item, toast
    Views/                          Dashboard, Providers, Plugins, Activity, Settings pages
    Controls/MiniBarChart.cs        Shape-based request-volume chart (no chart library)
    Services/                       AppServices, TrayIcon (Win32 Shell_NotifyIcon), clipboard,
                                    auto-start, app log
    ViewModels/, UiHelpers.cs       Row view models (including plugin log rows), formatting, theme brush lookup
tests/
  AiProviderRouter.Tests/           xUnit tests (148 tests)
  fixtures/plugins/test-transform/  Rust fixture WIT component + manifest for transform/sandbox tests
tools/generate-icons.cs             Single-file C# tool: generates AppIcon.ico / AppIconStopped.ico / AppIcon.png
tools/build-plugins.cs              Single-file C# tool: rebuilds and validates committed Rust and C# WIT component binaries
```

`RouterRequestHandler` is the core: it resolves the provider from the path, reads the request body once, acquires a pinned plugin pipeline, runs outgoing plugins, applies stored credentials, sends upstream, runs incoming plugins (headers/body or streaming chunks + flush), relays the final response, extracts usage, and records the result in `MetricsStore`. There is no built-in User-Agent, streaming-usage or OpenCode session injection in the proxy: those transformations are performed by bundled or registry-installed WIT/WASM plugins. `PluginRuntime` compiles each component once, uses one Wasmtime store per plugin serialized by a semaphore, supplies host/config imports and a minimal WASI Preview 2 context for the C# component, and enforces per-hook fuel/time, memory, header and body limits. Settings are cloned on read; plugin updates retire old runtimes only after in-flight request leases finish.

### Tests

```powershell
dotnet test tests/AiProviderRouter.Tests/AiProviderRouter.Tests.csproj
```

Coverage highlights (148 tests):

- **Common providers** - all 13 presets (Anthropic with `x-api-key` and `anthropic-version`, plus 12 Bearer/OpenAI-compatible providers), bundled seeding, provider-catalog exclusion from transform pipelines, URL/auth metadata validation, legacy `anthropic-provider` migration, OCI-install upgrade to bundled 0.2.0, and missing-bundled restore.
- OCI registry distribution: opt-in project-catalog behavior (no registry or network calls by default), legacy auto-seed cleanup, registry reference validation, add/removal persistence and corrupt-state recovery, DPAPI-protected registry tokens, catalog discovery and latest-version selection across registries, per-registry error reporting, Bearer token challenge flow with token caching, Basic challenge flow, digest/size/media-type/id/version/kind tamper rejection, manual update permission approval, and automatic updates that install safe updates, skip permission escalations, make no network calls when disabled and report failures without disturbing the installed plugin.
- Provider-catalog plugin rules: `kind: "provider"` manifest validation, preset output validation, exclusion from transform pipelines, enable/disable/uninstall, plus end-to-end `/v1/messages` forwarding using router-stored credentials with custom `x-api-key` auth and default headers.
- Header injection plugin (C# compiled to WASM): defaults, custom User-Agent value, preservation when override is off, fallback when the client sends none, streaming-usage rule matrix (existing options, explicit `include_usage`, non-streaming, Responses, malformed JSON), manifest settings validation, disable/provider filtering, migration from old settings and startup updates preserving settings.
- OpenCode Go plugin parity: existing header preservation, stable first-user-message fingerprints across turns/system changes, content arrays and multimodal markers, Responses string/array inputs, explicit body keys, metadata keys, buffered and split-chunk SSE `previous_response_id` affinity, exempt endpoints, generated ids, Anthropic messages, provider filtering, and hidden credential preservation.
- Plugin runtime/pipeline: real WIT component transforms for request/response headers and bodies, streaming chunk transform + flush bytes, reverse incoming ordering, sensitive-header permission gating and escalation, fail-closed errors/invalid output, trap quarantine and reload, fuel/time/memory limits, payload/header limits, and host-import logging with request metadata.
- Local package lifecycle: manifest/digest validation, zip/sidecar/directory package reading and traversal rejection, semver precedence, bundled seeding for Header injection and Common providers, legacy setting/plugin migration, update/rollback/uninstall, provider filters/order persistence across restarts, permission escalation approval, corrupt state recovery, tamper detection/load errors, and rate-limited/rotating/clearing plugin logs.
- Proxy integration with real Kestrel mock upstreams: all existing routing, stored key, streaming passthrough/usage, error passthrough tests plus end-to-end plugin request/response transformations, streaming chunk/flush relay, and local `500 plugin_error` fail-closed behavior with no upstream call.
- Stream/usage parsing helpers, metrics aggregation/persistence/clear, settings validation/normalization/corrupt recovery, DPAPI round-trip, engine start/stop/restart/port conflict.

Manual smoke test against the real OpenCode Go endpoint (through the running app):

```powershell
# Without a valid key: OpenCode Go should answer 401 "Invalid credential" / "requires an API key"
# instead of 400 MissingSessionID, proving the bundled plugin's x-opencode-session reached it.
$body = '{"model":"deepseek-v4.1-flash","messages":[{"role":"user","content":"Say hello"}],"max_tokens":16}'
Invoke-WebRequest http://127.0.0.1:8787/v1/chat/completions -Method Post -ContentType 'application/json' -Body $body -SkipHttpErrorCheck

# Models listing works through the proxy even without a key.
(Invoke-WebRequest http://127.0.0.1:8787/v1/models).Content | ConvertFrom-Json | Select-Object -ExpandProperty data | Measure-Object
```

## Notes and limitations

- The endpoint is HTTP on loopback only; there is no TLS or LAN exposure by design.
- OpenCode Go's free-tier chat models are only available inside OpenCode; this router targets paid/Go models per OpenCode's harness docs.
- Token counts depend on what upstream reports. Chat Completions streaming usage generally requires `stream_options.include_usage` (injected by the bundled Header injection plugin by default); some custom providers may not return usage. If a plugin rewrites the final SSE bytes into a form the usage parser cannot read, token counts may be missing while the transformed stream is still delivered.
- `previous_response_id` session affinity is kept in the plugin runtime's memory (up to 2,000 response ids) and resets when the router restarts or the plugin runtime is reloaded; stateless conversations still derive the same deterministic session from their first user message.
- Plugins are distributed from OCI Distribution v2 registries. No registry is configured by default. The optional project catalog `ghcr.io/gitdonohue/aiproviderrouter/plugins` (advertising `opencode-go-session` 0.1.0 / OpenCode Go Visual Studio Adaptor) is opt-in on the **Plugins** page; `common-providers` is bundled with the app. Anonymous public repositories and optional username/token credentials (Bearer token endpoint or Basic challenge) are supported; registry tokens are DPAPI-protected locally. Artifacts are verified by pinned SHA-256 manifest, descriptor and component digests and validated exactly like local packages. The catalog and plugin packages must be public on GHCR for anonymous access (new GHCR packages start private and visibility is changed once in GitHub package settings). See [docs/plugins.md](docs/plugins.md).
- Plugin execution is fail-closed. If a bundled plugin or registry-installed plugin is missing, disabled, uninstalled or has a load error, its transformation is not silently performed by built-in code.
- The bundled Common providers plugin supplies the native Anthropic Messages API preset (`POST /v1/messages` → `https://api.anthropic.com/v1/messages` with `x-api-key` and `anthropic-version`). It does not translate OpenAI Chat Completions/Responses payloads into Anthropic's request/response format, so Visual Studio's OpenAI-format custom endpoint still needs an OpenAI-compatible upstream or a future translation plugin.
- Visual Studio's BYOM capabilities (tools, reasoning effort, vision, context limits) depend on both VS and the upstream model; the router forwards bodies and streaming responses unchanged. Configure the Custom Endpoint with `http://127.0.0.1:<port>/v1`.
- The app is unpackaged (`WindowsPackageType=None`) and built for x64.
