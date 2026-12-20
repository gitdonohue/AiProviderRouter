# Common providers plugin

This bundled **`common-providers`** provider-catalog plugin adds the **Anthropic Claude Messages API**
preset plus **12 widely used OpenAI-compatible LLM providers** to the **Add Provider** dialog in
AiProvider Router. It is implemented in Rust as a WebAssembly component using the shared
`provider-plugin` WIT world.

The app also ships built-in presets for OpenCode Go, OpenCode pay-as-you-go, OpenAI, OpenRouter,
Ollama and Custom. This bundled plugin adds these 13 presets:

| Key | Provider | Base URL | Credential header |
| --- | --- | --- | --- |
| `anthropic` | Anthropic | `https://api.anthropic.com/v1` | `x-api-key` (no prefix) + `anthropic-version: 2023-06-01` |
| `gemini` | Google Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | `Authorization: Bearer` |
| `groq` | Groq | `https://api.groq.com/openai/v1` | `Authorization: Bearer` |
| `mistral` | Mistral AI | `https://api.mistral.ai/v1` | `Authorization: Bearer` |
| `deepseek` | DeepSeek | `https://api.deepseek.com/v1` | `Authorization: Bearer` |
| `xai` | xAI (Grok) | `https://api.x.ai/v1` | `Authorization: Bearer` |
| `together` | Together AI | `https://api.together.ai/v1` | `Authorization: Bearer` |
| `fireworks` | Fireworks AI | `https://api.fireworks.ai/inference/v1` | `Authorization: Bearer` |
| `perplexity` | Perplexity | `https://api.perplexity.ai/v1` | `Authorization: Bearer` |
| `cerebras` | Cerebras | `https://api.cerebras.ai/v1` | `Authorization: Bearer` |
| `cohere` | Cohere | `https://api.cohere.ai/compatibility/v1` | `Authorization: Bearer` |
| `moonshot` | Moonshot AI (Kimi) | `https://api.moonshot.ai/v1` | `Authorization: Bearer` |
| `qwen` | Alibaba Cloud Qwen (Model Studio) | `https://dashscope-intl.aliyuncs.com/compatible-mode/v1` | `Authorization: Bearer` |

The 12 OpenAI-compatible presets use the default `Authorization` header with a `Bearer ` prefix
and no extra default headers, so they work with either client-forwarded credentials or a
router-stored API key. The router forwards `/v1/...` paths underneath the configured base URL
(for example `POST /v1/chat/completions` goes to `{base-url}/chat/completions`). It does not
translate between OpenAI and non-OpenAI request formats; these presets target each provider's
OpenAI-compatible endpoint. Anthropic uses the native Messages API at `/v1/messages`.

## Build

```powershell
rustup target add wasm32-unknown-unknown
cargo install wasm-tools --locked
dotnet run --file tools/build-plugins.cs
```

Or build just this plugin:

```powershell
Set-Location plugins/common-providers
cargo build --release --target wasm32-unknown-unknown
wasm-tools component new target/wasm32-unknown-unknown/release/common_providers.wasm `
  -o common-providers.wasm
wasm-tools component wit common-providers.wasm
```

The component targets `wasm32-unknown-unknown`, has no WASI imports, and exports
`aiproviderrouter:plugins/provider@0.1.0` (`presets`). The compiled `common-providers.wasm` is
committed and copied into app and test output as a bundled plugin by the Core project, so no Rust
toolchain is needed for normal .NET builds.

## Bundled installation

**Common providers** is seeded enabled on startup as a bundled plugin, replacing the former
standalone `anthropic-provider` plugin. Upgrades from an earlier version remove the legacy bundled
`anthropic-provider` entry and seed this plugin automatically. Disabling or uninstalling it removes
all 13 plugin-provided presets from **Add Provider**; use the **Install** action in **Available Plugins** on the
**Plugins** page to reinstall it.

The catalog artifact format remains documented in [`docs/plugins.md`](../../docs/plugins.md).
