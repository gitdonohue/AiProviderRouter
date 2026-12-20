# AiProvider Router

AiProvider Router is a Windows tray app that sits between your AI clients and the AI providers you use, transforming messages as they pass through. Point your clients at `http://127.0.0.1:8787/v1`, switch between providers without changing client settings, and watch usage from a built-in dashboard.

The value is in its sandboxed plugins: they can adapt requests and responses on the way through — for example adding provider-specific headers, changing payloads, or contributing provider presets — so a client can work with a provider it otherwise couldn't. The router runs quietly on your own PC and listens only on loopback, so nothing is exposed to your network.

![AiProvider Router diagram](docs/router-diagram.svg)

![Dashboard](docs/screenshots/dashboard.png)

## Features

- **Local OpenAI-compatible endpoint** — serves Chat Completions, Responses, Models, Embeddings, Anthropic-style Messages and any other `/v1/...` path at `http://127.0.0.1:8787/v1` (loopback only). Works with any client that accepts an OpenAI-compatible base URL, including Visual Studio 2026 Copilot's Custom Endpoint.
- **One endpoint, many providers** — manage providers on the **Providers** page and switch the active route with one click. Every provider is also reachable at its own `/p/{provider-id}/v1/...` URL.
- **Presets, plus anything custom** — OpenCode Go, OpenCode (pay-as-you-go), OpenAI, OpenRouter, Ollama and custom URLs are built in. The bundled **Common providers** plugin adds Anthropic plus 12 popular OpenAI-compatible providers to **Add provider**.
- **Flexible API keys** — forward the key each client sends, or let the router hold a per-provider key encrypted with Windows DPAPI.
- **Streaming and token usage** — streamed responses are relayed chunk by chunk, and token usage is captured when the provider reports it. The bundled **Header injection** plugin asks for usage on streaming Chat Completions calls by default.
- **Dashboard and activity log** — see request volume, success rate, latency, first-token latency, tokens, sessions, top models and recent requests; inspect any call in **Activity** and export it to CSV.
- **Sandboxed plugins** — extend the router with request/response transformations and provider presets, managed from the **Plugins** page (install, configure, reorder, update, roll back, OCI registries, automatic updates). See [Plugins](#plugins) for what plugins can do — including the [**OpenCode Go Visual Studio Adaptor**](#opencode-go-visual-studio-adaptor) plugin, which is what makes OpenCode Go work with Visual Studio 2026 Copilot.
- **Lives in the tray** — closing the window keeps the router serving in the background, and you can have it start automatically when you sign in to Windows.

## Requirements

- Windows 10 (version 1809 or later) or Windows 11, 64-bit (x64).
- An OpenAI-compatible client — any app that accepts a custom OpenAI-compatible base URL.
- For **OpenCode Go with Visual Studio 2026 Copilot**: Visual Studio 2026 with **Custom Endpoint** support, an OpenCode Go subscription/API key, and the **OpenCode Go Visual Studio Adaptor** plugin (see [OpenCode Go Visual Studio Adaptor](#opencode-go-visual-studio-adaptor)).

## Getting started

1. **Start AiProvider Router.** Launch `AiProviderRouter.exe`. On first run, the **Dashboard** opens with the router running at `http://127.0.0.1:8787/v1` and OpenCode Go set up as the active provider. Use **Copy endpoint** to copy the URL.
2. **Connect a client.** Point any OpenAI-compatible app at `http://127.0.0.1:8787/v1`. In Visual Studio 2026 Copilot, open Copilot Chat → model picker → **Manage models → Add model provider → Custom Endpoint** and enter the local URL.
   - **Using OpenCode Go with Visual Studio 2026 Copilot?** That combination needs the **OpenCode Go Visual Studio Adaptor** plugin, because OpenCode Go rejects requests that lack the `x-opencode-session` header Visual Studio doesn't send. See [OpenCode Go Visual Studio Adaptor](#opencode-go-visual-studio-adaptor) for the install steps and the full Visual Studio walkthrough.
3. **Watch your traffic.** Requests appear on the **Dashboard** and in **Activity** as soon as your client starts sending them.

> Closing the window hides AiProvider Router to the notification area; the endpoint keeps running until you choose **Exit** from the tray menu.

## OpenCode Go Visual Studio Adaptor

Making **OpenCode Go work with Visual Studio 2026 Copilot** is the job of this plugin, not of AiProvider Router itself. Visual Studio's **Custom Endpoint** doesn't send the `x-opencode-session` header OpenCode Go requires, so OpenCode Go rejects its chat requests with `400 MissingSessionID`. This plugin adds a stable per-conversation session id to outgoing OpenCode Go requests, which lets Visual Studio 2026 Copilot use OpenCode Go through the router.

### Install the plugin

The plugin is distributed through the optional AiProvider Router plugin catalog rather than bundled with the app.

1. On the **Plugins** page, click **Add AiProvider Router registry** under **Plugin registries** to opt in to the project catalog (`ghcr.io/gitdonohue/aiproviderrouter/plugins`) and wait for the check to finish. If the catalog is already configured, click **Check updates** instead.
2. In **Available Plugins**, find **OpenCode Go Visual Studio Adaptor** and choose **Install**.
3. Review the publisher and permissions and confirm. The plugin is enabled for the OpenCode Go provider by default.

To install without the catalog, choose **Install package…** on the **Plugins** page and select a local plugin package (`.zip` or `.aiprplugin`). See [plugins/opencode-go-session](plugins/opencode-go-session/README.md) for packaging and build instructions.

After installing, check the plugin card on the **Plugins** page: **OpenCode Go Visual Studio Adaptor** should be enabled and OpenCode Go should be in its provider filter. Make sure **OpenCode Go** is the active provider on the **Providers** page, or point Visual Studio at that provider's dedicated `http://127.0.0.1:8787/p/opencode-go/v1` URL.

### What the plugin does

Once installed, the plugin:

- preserves an `x-opencode-session` header sent by the client;
- otherwise adds a stable `ses_…` id per conversation, derived from the first user message, so it stays the same across turns even when the system prompt changes (or a random `ses_…` id when the request has no session anchor at all);
- understands explicit session keys (`prompt_cache_key`, `session_id`, `conversation_id`, `thread_id`, and the same keys inside `metadata`) and Responses API `previous_response_id` chains;
- leaves model listings, embeddings and `systemone` requests untouched.

To turn session injection off, disable or uninstall the plugin on the **Plugins** page, or change its provider filter so it no longer applies to OpenCode Go.

### Connect Visual Studio 2026 Copilot

1. Install and enable **OpenCode Go Visual Studio Adaptor** as described above, and make sure the **OpenCode Go** provider is the active route (or use that provider's `/p/{provider-id}/v1` URL as the endpoint).
2. In Visual Studio 2026, open Copilot Chat → model picker → **Manage models → Add model provider → Custom Endpoint**.
3. Name it (for example `OpenCode Go (Router)`) and set the endpoint URL to `http://127.0.0.1:8787/v1`. Pick **OpenAI-compatible Completions** as the API format (**Responses** also works).
4. API key: paste your OpenCode Go key (`oc_sk_...`).
   - By default AiProvider Router forwards the `Authorization` header Visual Studio sends, so leave **Use a router-stored API key** off on the OpenCode Go provider.
   - If you would rather keep the key in the router, edit the OpenCode Go provider on the **Providers** page, turn on **Use a router-stored API key** and paste the key there. Visual Studio's key can then be any non-empty placeholder.
   - Already using OpenCode Go directly in Visual Studio at `https://opencode.ai/inference/go/openai/v1`? Edit that provider and change its URL to the local endpoint instead.
5. Add or select a model (for example `deepseek-v4.1-flash`), choose it in the model picker, and start a chat.
6. Keep AiProvider Router running while you work. Traffic appears on the **Dashboard** and **Activity** pages. In **Activity**, open a request and check the **Session** detail: it should show an injected `ses_…` id (for example **Injected · first user message fingerprint**), confirming the plugin added the header.

## Providers

The **Providers** page decides where your requests go. The active provider answers everything sent to `/v1/...`; choose **Use** on another provider to switch the active route in one click. Every provider is also available directly at `http://127.0.0.1:8787/p/{provider-id}/v1/...`, which is handy for a second client that should always talk to a different upstream.

![Providers](docs/screenshots/providers.png)

- **Add provider** lets you start from a preset or configure any OpenAI-compatible URL. Built-in presets are OpenCode Go, OpenCode (pay-as-you-go), OpenAI, OpenRouter, Ollama (local) and Custom OpenAI-compatible. The bundled **Common providers** plugin adds **Anthropic** (the native Claude Messages API at `/v1/messages`, `x-api-key` authentication and an `anthropic-version: 2023-06-01` default header) plus 12 OpenAI-compatible presets: Google Gemini, Groq, Mistral AI, DeepSeek, xAI (Grok), Together AI, Fireworks AI, Perplexity, Cerebras, Cohere, Moonshot AI (Kimi) and Alibaba Cloud Qwen.
- **Edit, delete, switch.** Every provider, including the default OpenCode Go profile, can be edited or deleted. If you delete every provider, calls to `/v1/...` return HTTP 503 until you add one.
- **OpenCode URLs are normalized.** Pasting `https://opencode.ai/inference/go` or `https://opencode.ai/inference` is expanded to the OpenAI-compatible `/openai/v1` surface automatically.
- **API keys stay flexible.** With **Use a router-stored API key** off (the default), the router forwards the credentials each client sends. With it on, the router replaces the client's credentials with the provider's stored key, encrypted with Windows DPAPI for your Windows account and never written to disk in plain text. If the stored key is missing or cannot be decrypted, calls return HTTP 503 (`router_key_missing` or `router_key_error`).

> **Anthropic note:** the Anthropic preset targets Anthropic's native Messages API. The router does not translate OpenAI Chat Completions/Responses payloads into Anthropic's format, so Visual Studio's OpenAI-format Custom Endpoint still needs an OpenAI-compatible upstream.

## Plugins

Plugins let you change requests and responses on the fly, or add provider presets to the **Add provider** dialog. They are sandboxed WebAssembly components with granular permissions that you approve at install time. Building your own? Jump to [Plugin development](#plugin-development).

### Bundled plugins

| Plugin | What it does |
| --- | --- |
| **Header injection** | Applies the configurable **User-Agent** override (on by default, value `AiProviderRouter/1.0 (Visual Studio Copilot)`) and adds `stream_options.include_usage=true` to streaming Chat Completions requests (**Request token usage on streaming calls**, on by default; a value your client already set is never overridden). Change both under **Plugins → Header injection → Settings**. Turn the streaming option off if a custom provider rejects `stream_options`. |
| **Common providers** | Adds the Anthropic preset and 12 OpenAI-compatible presets to **Add provider**. |

Both ship with the app and are enabled by default. If you uninstall one, you can reinstall it from **Available Plugins**.

The **OpenCode Go Visual Studio Adaptor** is an optional plugin distributed through the AiProvider Router plugin catalog rather than bundled with the app. See [OpenCode Go Visual Studio Adaptor](#opencode-go-visual-studio-adaptor) for installation and Visual Studio setup.

### Managing plugins

The **Plugins** page is where you manage them:

- **Install package…** installs a local plugin package (`.zip` or `.aiprplugin`, or a `.wasm` component with its `plugin.json` beside it). Every install or update first shows the publisher and requested permissions for your approval.
- Each installed plugin card shows its source, hooks, provider filter and permissions, with a toggle to enable or disable it, **Settings** for its own options, **Providers** to choose which providers it applies to, arrows to reorder outgoing execution, **Rollback** to return to the previous version, and **Uninstall**.
- **Available Plugins** lists bundled plugins (so you can reinstall one you removed) and the latest release of each plugin offered by your registries.
- **Plugin registries**: add the AiProvider Router catalog with **Add AiProvider Router registry**, or **Add registry…** for any OCI registry (optional username and token, the token stored encrypted with DPAPI). **Check updates** refreshes catalogs and offers **Install** / **Update** actions.
- **Automatic updates** is off by default. When on, startup checks your registries and updates already-installed plugins to newer versions that request no new permissions. New plugins are never installed automatically, and updates that ask for new permissions are skipped for manual review. With no registries configured, nothing is fetched.

### Permissions and safety

- Every plugin declares the permissions it needs (for example reading or changing request headers and bodies). Write access requires read access, and credential or cookie headers are hidden from plugins unless they have the `sensitive.headers` permission.
- Updates that request additional permissions must be approved explicitly.
- Router-stored API keys are applied after plugins run and are never exposed to them.
- Plugins run with time, memory and payload limits. A plugin that fails stops the request with `500 plugin_error` (or ends the stream) rather than being silently skipped.
- Plugins can log messages, including payload data their permissions expose. Those logs are visible only when **Settings → Developer mode** is on, and are written to `logs\plugins\plugin.log`.

## Plugin development

Want to build your own plugin? See the plugin development guide in **[docs/plugins.md](docs/plugins.md)**. It covers the plugin contract, manifest, permissions, settings, local packaging and OCI registry publishing, with C# and Rust build instructions.

## How requests are routed

The local base URL is `http://127.0.0.1:8787/v1` (change the port in **Settings**).

| Your client calls | AiProvider Router forwards to (active provider) |
| --- | --- |
| `POST /v1/chat/completions` | `{provider base URL}/chat/completions` |
| `POST /v1/responses` | `{provider base URL}/responses` |
| `GET /v1/models` | `{provider base URL}/models` |
| `POST /v1/embeddings` | `{provider base URL}/embeddings` |
| `POST /v1/messages` | `{provider base URL}/messages` (Anthropic Messages API) |
| any other `/v1/...` | `{provider base URL}/...` |
| `POST /p/{provider-id}/v1/...` | same mapping, pinned to that provider |
| `GET /health` | router status JSON (not forwarded) |

Query strings are preserved. For providers whose base URL includes a path prefix (for example `https://opencode.ai/inference/go/openai/v1` or `https://api.anthropic.com/v1`), the path after `/v1/` is appended to it. Request and response bodies are passed through unchanged unless an enabled plugin modifies them, and upstream errors come back with their original status code and body. Clients that omit `/v1` can still call the known API paths (`/chat/completions`, `/responses`, `/models`, `/embeddings`, `/messages`).

### What the router changes

| Header | What happens |
| --- | --- |
| `x-opencode-session` | Added by the **OpenCode Go Visual Studio Adaptor** plugin when the client did not send one, unless disabled or the endpoint is a model listing, embeddings or `systemone`. |
| `User-Agent` | Replaced by the **Header injection** plugin when **Override User-Agent** is on. When off, the client's value is forwarded, falling back to the configured value if the client sent none. |
| `Authorization` / provider auth header | Forwarded from the client, or replaced with the router-stored key when **Use a router-stored API key** is enabled. |
| `Accept-Encoding` | Removed so upstream responses stay uncompressed and streaming or usage data is never hidden. |

Hop-by-hop headers such as `Connection`, `Transfer-Encoding`, `Content-Length` and `Host` are handled by the router automatically.

### Streaming and token usage

- Server-sent events (`text/event-stream`) are relayed chunk by chunk and flushed immediately, so responses stream in real time.
- The **Header injection** plugin requests token usage on streaming Chat Completions calls by default (`stream_options.include_usage=true`). Usage is read from OpenAI Chat Completions, OpenAI Responses and Anthropic-style responses.
- Token counts depend on what the provider reports; if it reports none, token fields show `—`. A plugin that rewrites the stream into a form the router cannot parse may hide usage while the stream itself is still delivered.

### Error responses

| HTTP | Code | Meaning |
| --- | --- | --- |
| 502 | `upstream_unreachable` | The router could not reach the provider. Check your connection and the provider's base URL. |
| 504 | `upstream_timeout` | The provider did not respond in time. |
| 503 | `router_key_missing` / `router_key_error` | The provider uses a router-stored key that is missing, or cannot be decrypted for this Windows user. |
| 500 | `plugin_error` | An enabled plugin failed. The request fails instead of silently skipping the plugin. |
| 503 / 404 | `router_route_error` | No provider is configured, or the provider id or endpoint is unknown. |

## Dashboard and Activity

The **Dashboard** is the at-a-glance view:

- Total requests with success rate, failed/canceled counts and in-flight requests
- Average latency and average first-token latency
- Prompt, completion and cached token totals
- Distinct sessions routed, with injected vs preserved session-header counts
- Request volume per minute over the last 30 minutes (failed requests in red)
- Top models by call count, with average latency and tokens
- The eight most recent requests, with **View all** to jump to Activity

The **Activity** page keeps the latest 500 calls:

- **Show in-flight** (on by default) lists active requests at the top of the log with a live elapsed time and their current phase: preparing, waiting for upstream, receiving response or streaming response.
- Search by model, session, provider, endpoint, status or error, and filter by outcome (success, errors, canceled). In-flight rows are shown with **All outcomes** and match the search box too.
- Click any row for full details: upstream URL, provider, model, result, latency, first-token time, streamed/buffered, token breakdown, session id and how it was obtained, payload sizes, whether a plugin changed the body, plugin hook counts and durations, client User-Agent and any error. Clicking an in-flight row shows what is known so far — started time, live elapsed time, phase, session, plugins, response bytes received and first-token time — without waiting for the request to finish.
- **Export CSV** saves the current filtered view of completed requests. **Clear log** resets counters, per-model statistics and the request log (providers and settings are kept).

![Activity](docs/screenshots/activity.png)

The router never stores or logs the content of your prompts or completions. Metrics are saved so they survive restarts; in-flight request details are kept in memory only and are not saved.

## Tray, startup and settings

AiProvider Router lives in the notification area:

- Closing the window hides it to the tray; the router keeps serving requests. The first time, a balloon explains this.
- Left-click or double-click the tray icon reopens the window.
- Right-click the tray icon for: **Open AiProvider Router**, a router status line, **Start router / Stop router**, **Copy endpoint URL**, **Open data folder** and **Exit**.
- **Exit** stops the router, saves metrics and removes the tray icon.
- Launching `AiProviderRouter.exe` while it is already running brings the existing window to the front.
- The tray tooltip shows whether the router is running, the port and the active provider.

**Settings** covers:

- **Listen port** (1024–65535). Saving while the router is running restarts it on the new port; update the base URL in your clients (such as Visual Studio) if you change it.
- **Start router when the app launches** (on by default). When off, the app starts with the endpoint stopped and you start it from the Dashboard or the tray.
- **Start automatically when I sign in to Windows** starts the app minimized in the tray at sign-in; no administrator rights are needed.
- **Developer mode** reveals the plugin log viewer: filter by plugin and level, pause or follow live, clear logs, and open the log folder.
- **Data folder** shows where local data is kept, with **Open folder**.

## Local data and privacy

Everything is stored per Windows user under `%LOCALAPPDATA%\AiProviderRouter` (open it from **Settings** or the tray menu):

| Item | What it holds |
| --- | --- |
| `settings.json` | App settings and provider profiles. Stored API keys are Windows DPAPI-encrypted for your account and never written in plain text. |
| `plugins.json`, `plugins\` | Installed plugins, their settings, provider filters and retained previous versions for rollback. |
| `registries.json` | Optional plugin registry definitions; registry tokens are DPAPI-encrypted. |
| `metrics.json` | Dashboard statistics, per-model stats and the latest 500 request records. |
| `logs\` | App diagnostics and plugin logs (the plugin log is shown in **Settings → Developer mode**). |

- Prompt and completion content is never stored or logged by the router.
- Plugins may log messages, including payload data their permissions expose; see **Settings → Developer mode**.
- AiProvider Router only makes network calls to the providers you configure and to the plugin registries you add. No plugin registry is configured by default, so plugin discovery and automatic updates stay offline until you add one.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| OpenCode Go returns `400 MissingSessionID` | Install and enable **OpenCode Go Visual Studio Adaptor** from the **Plugins** page (add the AiProvider Router registry first), and make sure its provider filter includes OpenCode Go. |
| Calls to `/v1/...` return 503 | No provider is configured, or the provider uses a router-stored key that is missing or cannot be decrypted. Check the **Providers** page and re-enter the key if needed. |
| A request returns `500 plugin_error` | An enabled plugin failed (for example a timeout, a limit or invalid output). Details are in **Activity**; disable or update the plugin on the **Plugins** page, or check plugin logs in **Settings → Developer mode**. |
| The router is stopped or will not start | Start it from the **Dashboard** or the tray menu. If the port is already in use, pick another port (1024–65535) in **Settings** and update your client's base URL. |
| Token counts are missing | The provider may not report usage. For streaming Chat Completions, keep **Request token usage on streaming calls** on for the **Header injection** plugin; some providers do not support `stream_options` and return no usage. |
| Visual Studio requests fail or time out | Confirm Visual Studio points at `http://127.0.0.1:8787/v1`, the router is running, and the API key is correct (or the router-stored key is set). Provider errors such as 401 or 429 are passed through unchanged and appear in **Activity**. |
| A plugin registry check fails | The registry row shows the error. Check the repository reference and credentials, or remove the registry and try again. |

## Notes and limitations

- The endpoint is HTTP on loopback only (`127.0.0.1`); there is no TLS or LAN exposure by design. Keep AiProvider Router running on the same machine as your clients.
- OpenCode Go's free-tier chat models are only available inside OpenCode; this router targets paid/Go models as described in OpenCode's docs.
- The Anthropic preset speaks Anthropic's native Messages API and does not translate OpenAI-formatted requests. Visual Studio's OpenAI-format custom endpoint needs an OpenAI-compatible upstream.
- Visual Studio's model features (tools, reasoning effort, vision, context limits) depend on both Visual Studio and the upstream model; AiProvider Router forwards requests and streams unchanged unless a plugin modifies them.
- Responses API `previous_response_id` tracking is kept in memory and resets when the router restarts. Other conversations still derive the same session id from their first message.
- Plugin execution fails closed: if a plugin is missing, disabled, uninstalled or fails, no built-in code silently takes over its transformation.
