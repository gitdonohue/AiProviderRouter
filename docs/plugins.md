# Plugins

AiProvider Router supports plugins implemented as **WebAssembly components** whose interface is described by a **WIT** contract. Plugins can be installed from local package files or discovered and updated from **OCI registries** while still running sandboxed without native code in the router process.

Two plugins ship **bundled** with the app:

- **Header injection** (`plugins/header-injection`, **C# compiled to WASM**): owns the old Settings card for `User-Agent` override/value and `stream_options.include_usage` on streaming Chat Completions requests. It applies to all providers by default, and its options are edited on the Plugins page. The old built-in settings are migrated into this plugin's configuration on first startup.
- **Common providers** (`plugins/common-providers`, Rust, `kind: "provider"`): contributes the **Anthropic** preset (`https://api.anthropic.com/v1`, `x-api-key` authentication, `anthropic-version: 2023-06-01` default header) plus 12 common OpenAI-compatible providers (Google Gemini, Groq, Mistral AI, DeepSeek, xAI, Together AI, Fireworks AI, Perplexity, Cerebras, Cohere, Moonshot AI and Alibaba Cloud Qwen) to the **Add Provider** dialog. See [`plugins/common-providers/README.md`](../plugins/common-providers/README.md).

One first-party plugin is distributed through the optional project OCI catalog rather than bundled:

- **OpenCode Go Visual Studio Adaptor** (`plugins/opencode-go-session`, Rust): replaces the old built-in `x-opencode-session` injection. It is published at `ghcr.io/gitdonohue/aiproviderrouter/plugins/opencode-go-session:0.1.0` and advertised by the project catalog (`ghcr.io/gitdonohue/aiproviderrouter/plugins`, tag `catalog`). The project catalog is **opt-in**: add it with **Add AiProvider Router registry** on the **Plugins** page, check for updates, then install the plugin from **Available Plugins**. It is enabled for the `opencode-go` provider by default. See [`plugins/opencode-go-session/README.md`](../plugins/opencode-go-session/README.md).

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

`outcome.change` is optional. Present fields replace the corresponding message fields; absent fields are left alone. `outcome.annotations` carries optional host-recognized session metrics (`session-id`, `session-source`, `session-injected`, `body-modified`) so the OpenCode Go plugin keeps the Dashboard and Activity session counters accurate.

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
- `publisher` is metadata for display and registry discovery.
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

Open **Plugins** in the app to install, update, enable/disable, reorder, assign providers and uninstall plugins. The same page manages OCI registries, discovery and automatic updates (see below).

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
  plugins.json                      installed state, filters, order, approvals, source metadata
  registries.json                   configured OCI registries (+ DPAPI-protected credentials)
  plugins\installed\<id>\<version>\  active package (plugin.json + component)
  plugins\previous\<id>\<version>\   retained version for rollback
  logs\plugins\plugin.log           JSONL plugin logs (+ .1 / .2 rotation)
```

If a bundled plugin is not installed, it is listed in **Available Plugins** with an **Install** action and its bundled source. Uninstalling it is allowed; it is not recreated until the user installs it again. Registry-distributed plugins are installed, updated and uninstalled through the same list without a bundled fallback.

### Migration from earlier bundled plugins and settings

On first startup with plugin support:

- `Override User-Agent`, `User-Agent` and `Request token usage on streaming calls` seed the bundled `header-injection` plugin's `override-user-agent`, `user-agent` and `inject-stream-usage` settings. Missing legacy values use the plugin manifest defaults.
- The legacy `Inject x-opencode-session` setting is removed from `settings.json`. Session injection is no longer bundled; on a fresh installation, opt in to the project OCI catalog and install the `opencode-go-session` plugin. If an earlier app version already seeded the bundled `opencode-go-session` plugin, that installed copy remains in `plugins.json` and keeps working (shown as a legacy bundled copy) until updated or uninstalled.
- The former standalone bundled `anthropic-provider` plugin is retired automatically: a bundled entry from an earlier version is removed from `plugins.json` (and its installed files deleted), and bundled `common-providers` 0.2.0 is seeded **enabled** with the Anthropic preset plus the 12 OpenAI-compatible providers. An existing `common-providers` registry install (for example 0.1.0) is upgraded in place to the bundled 0.2.0 while preserving provider filters and enabled state; the previous version is retained for rollback.
- Older `registries.json` files that recorded `defaultRegistrySeeded: true` have the pristine automatically seeded project catalog removed once on load so the catalog is opt-in for upgrades too. Custom registries are preserved and the catalog can be re-added with **Add AiProvider Router registry**.
- Existing `common-providers` 0.1.0 registry installs with a retained previous version follow the normal update/rollback flow.
- Legacy keys are removed from `settings.json`; subsequent state is controlled only from **Plugins** (provider filters, enable/disable, order, per-plugin Settings).
- The old Core session resolver and built-in User-Agent/stream-usage code have been removed. If a bundled plugin or the registry-distributed session plugin is missing, disabled, uninstalled or fails to load, no silent built-in fallback occurs.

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

### Rust (`OpenCode Go Visual Studio Adaptor`, `Common providers` and test fixture)

- Transform plugin (distributed through the default OCI catalog): [`plugins/opencode-go-session`](../plugins/opencode-go-session)
- Provider plugin (bundled): [`plugins/common-providers`](../plugins/common-providers)
- Test fixture: [`tests/fixtures/plugins/test-transform`](../tests/fixtures/plugins/test-transform)

The Rust components target `wasm32-unknown-unknown` and are wrapped with `wasm-tools component new`; this emits self-contained components with no WASI imports, so they do not depend on a WASI host context.

Prerequisites for rebuilding (not needed for normal `dotnet build` / `dotnet test`, because the compiled `.wasm` files are committed):

```powershell
rustup target add wasm32-unknown-unknown
cargo install wasm-tools --locked
dotnet run --file tools/build-plugins.cs
```

The tool builds the C# component and all three Rust components (the registry-distributed OpenCode Go transform plugin, the bundled Common providers plugin and the test fixture), checks the expected imports/exports, verifies the Rust components have no `wasi:` imports, and reports each SHA-256. It also requires the componentize-dotnet NuGet packages (restored from `nuget.org` and the `dotnet-experimental` feed). Commit the rebuilt `.wasm` alongside source and manifest changes. The normal .NET build copies the bundled `header-injection` and `common-providers` plugins into app/test output; the tests project separately copies `opencode-go-session` so tests can install it, while the app obtains it from the OCI catalog.

## OCI registries, discovery and updates

Plugins can be distributed through any OCI Distribution Spec v2 registry (for example GHCR). **No registry is configured by default.** The app provides an opt-in project catalog:

```text
https://ghcr.io/gitdonohue/aiproviderrouter/plugins   catalog tag: catalog
```

Use **Add AiProvider Router registry** on the **Plugins** page (or **Add registry…**) to opt in. Public GHCR has no generally usable anonymous registry-wide catalog endpoint, so the project catalog uses a **catalog artifact** at that repository and tag. You can add any number of custom registry repositories, remove registries (including the project catalog), and re-add the project catalog with the same opt-in button. Installing or removing a registry never uninstalls plugins already installed on the machine. With no registries configured, discovery and automatic updates make no registry network calls.

### Configured registries

Registries are stored in `registries.json` (created when you opt in or add a registry; the document is empty by default):

```json
{
  "schemaVersion": 2,
  "registries": [
    {
      "id": "aiproviderrouter",
      "name": "AiProvider Router plugins",
      "reference": "https://ghcr.io/gitdonohue/aiproviderrouter/plugins",
      "catalogTag": "catalog",
      "username": "",
      "protectedToken": "",
      "addedAtUtc": "2026-12-19T00:00:00+00:00",
      "updatedAtUtc": "2026-12-19T00:00:00+00:00"
    }
  ]
}
```

The example above shows the project catalog after clicking **Add AiProvider Router registry**.

- `reference` is a repository URL without a tag or digest. `https://` is assumed when no scheme is given; `http://` is allowed for local/test registries. Repository path segments must be plain lowercase letters, digits and single `.`, `_` or `-` separators.
- `catalogTag` defaults to `catalog` and names the catalog artifact within that repository.
- Optional `username` and password/token authenticate to the registry. The password/token is encrypted with Windows DPAPI (current-user scope) before being written as `protectedToken`; plaintext is never persisted.
- No registry is seeded automatically. If `registries.json` is corrupt it is backed up as `registries.json.corrupt-<timestamp>.json`, the registry list is reset to empty and the file is rewritten (the project catalog is not re-added without opt-in).
- Discovery errors are shown on the registry row and logged (hook `registry`); one unreachable registry does not hide plugins offered by other registries.

### Catalog artifact format

A catalog artifact is an OCI image manifest at `GET /v2/<catalog-repository>/manifests/<catalogTag>`:

```json
{
  "schemaVersion": 2,
  "mediaType": "application/vnd.oci.image.manifest.v1+json",
  "artifactType": "application/vnd.aiproviderrouter.catalog.v1+json",
  "config": {
    "mediaType": "application/vnd.aiproviderrouter.catalog.v1+json",
    "digest": "sha256:<catalog-json-digest>",
    "size": 1234
  },
  "layers": []
}
```

The config blob at `GET /v2/<catalog-repository>/blobs/<catalog-json-digest>` is a JSON catalog:

```json
{
  "schemaVersion": 1,
  "plugins": [
    {
      "id": "opencode-go-session",
      "name": "OpenCode Go Visual Studio Adaptor",
      "version": "0.1.0",
      "description": "Adds OpenCode Go's required x-opencode-session header using stable per-conversation ids, explicit body keys or Responses API affinity, and preserves a session supplied by the client.",
      "publisher": "AiProvider Router",
      "homepage": "https://github.com/gitdonohue/AiProviderRouter",
      "kind": "transform",
      "digest": "sha256:<plugin-manifest-digest>"
    }
  ]
}
```

- `id`, `version`, `name`, `kind` (`transform` or `provider`), `digest` (SHA-256 of the plugin artifact manifest) and optional description/publisher/homepage are validated. A catalog may list multiple versions of the same plugin id; discovery keeps the highest semantic version per registry. Duplicate `id` + `version` entries or malformed catalogs reject that catalog with a visible error.
- When several reachable registries advertise the same plugin id, discovery chooses the highest semantic version; earlier registries in `registries.json` win ties.

### Plugin artifact format

Each release is an OCI image manifest in the repository `<catalog-repository>/<plugin-id>` (for example `ghcr.io/gitdonohue/aiproviderrouter/plugins/opencode-go-session`), normally tagged with its semantic version. The catalog entry's `digest` pins the exact manifest:

```json
{
  "schemaVersion": 2,
  "mediaType": "application/vnd.oci.image.manifest.v1+json",
  "artifactType": "application/vnd.aiproviderrouter.plugin.v1",
  "config": {
    "mediaType": "application/vnd.aiproviderrouter.plugin.manifest.v1+json",
    "digest": "sha256:<plugin.json digest>",
    "size": 812
  },
  "layers": [
    {
      "mediaType": "application/vnd.aiproviderrouter.plugin.wasm.v1",
      "digest": "sha256:<component digest>",
      "size": 17983
    }
  ]
}
```

- The config blob is the exact `plugin.json` bytes validated by `PluginPackageReader` and must identify the same plugin `id`, `version` and `kind` as the catalog entry.
- The single layer blob is the `.wasm` WebAssembly component bytes.
- The client fetches manifests and blobs from `/v2/<repository>/manifests/<tag-or-digest>` and `/v2/<repository>/blobs/<digest>` with standard `Accept` headers.

### Authentication and integrity checks

- **Bearer challenge** (GHCR/Docker style): on `401` with `WWW-Authenticate: Bearer realm="...",service="...",scope="..."`, the router requests a token from the realm for the repository pull scope, retries with `Authorization: Bearer <token>`, and caches the token in memory per repository until the realm-reported `expires_in` (with a 30-second safety margin). When a username and protected token are configured, they are sent as Basic credentials to the token endpoint (and `account=<username>` is included).
- **Basic challenge**: registries that return `WWW-Authenticate: Basic` receive the configured username and password/token directly.
- **Anonymous access** is used when no credentials are configured. GHCR allows anonymous pulls only after the package visibility is set to Public; new packages start private.
- Every fetched manifest pinned by digest, config blob, and component layer is verified against its declared descriptor size and SHA-256 digest. Secret or tampered content, wrong media types, unsupported image indexes, invalid `plugin.json` content, catalog/manifest id/version/kind mismatches and invalid WebAssembly headers are rejected before installation.
- Installing or updating from a registry still runs `PluginManager` validation: semantic-version update rules, component compilation against the WIT contract, permission-escalation approval, digest checks, previous-version retention for rollback and atomic package storage.

### Discovery interface

The **Plugins** page includes **Plugin registries** and **Available Plugins** cards. No registry is present initially; **Add AiProvider Router registry** opts in to the project catalog. **Available Plugins** lists bundled plugins alongside the latest registry-discovered plugin releases, with the plugin's source shown before its description.

- **Add AiProvider Router registry** (shown while the project catalog is absent) opts in to `ghcr.io/gitdonohue/aiproviderrouter/plugins` and immediately checks it.
- **Add registry…** asks for a name, repository reference, catalog tag and optional username/token. Validation errors (bad reference, duplicate repository, incomplete credentials) appear inline in the dialog. **Remove** removes a registry without uninstalling its installed plugins.
- **Check updates** fetches all configured catalogs. Each registry row reports its plugin count or the check error; the **Available Plugins** list includes bundled plugins plus one latest release per plugin from reachable registries with name, version, source, description, publisher, homepage and registry.
- **Install** downloads and validates the package, shows the normal permission/publisher confirmation (including the registry name and reference) and installs it.
- **Update** appears when the discovered release is newer than the installed version. The normal update confirmation requires explicit approval for any added permissions. Installed plugins show **INSTALLED vX.Y.Z** (and **DISABLED** when disabled).
- Plugin cards show their source (`Bundled with app`, `OCI registry · <repository>/<plugin-id>@sha256:...`, or local package type).
- **Automatic updates** (off by default) correspond to `autoUpdatePlugins` in `settings.json`. When enabled, startup checks registry catalogs and automatically updates already-installed plugins to newer releases when no new permissions are requested. Updates that add permissions, failed downloads/checks or missing catalog entries are logged (`registry-update`) and skipped; new plugins are never installed automatically. When disabled, startup performs no registry network calls.
- Removing a registry only stops future discovery/updates from it; installed plugins remain until uninstalled.
- GitHub Container Registry creates new packages as **private** even when pushed from a public repository. To let the opt-in project catalog be read anonymously, set the catalog package and each new plugin package to **Public** once in GitHub package settings (Package settings → Change visibility → Public). Private registries can instead be added to the app with a username and DPAPI-protected token.

### Publishing plugins

Any OCI client that can push custom media types and raw blobs can publish the two artifacts above. The optional project catalog currently advertises `opencode-go-session` 0.1.0 (OpenCode Go Visual Studio Adaptor) using the `plugin.json` and compiled `.wasm` committed under [`plugins/opencode-go-session`](../plugins/opencode-go-session); bundled plugins (`header-injection` and `common-providers`) ship inside the app instead. Installed packages remain immutable under `plugins/installed/<id>/<version>/`; registry updates create a retained previous version exactly like local updates, and **Rollback** swaps back to it.

Registry tokens and installed plugin packages are local to the Windows user profile. Registry distribution does not change the WIT contract, the sandbox limits or the proxy pipeline.
