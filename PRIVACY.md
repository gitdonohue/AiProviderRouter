# Privacy Policy for AiProviderRouter

**Effective date:** December 19, 2026  
**Publisher:** Charles Donohue

## Overview

AiProviderRouter is a Windows desktop tray application that exposes a local, OpenAI-compatible HTTP endpoint on `127.0.0.1` (loopback only; default port `8787`) and forwards requests to the AI providers you configure, such as OpenCode Go, OpenAI, Anthropic, or a local server like Ollama.

AiProviderRouter does **not** operate any remote servers and does **not** collect telemetry, analytics, advertising identifiers, crash reports, or personal information. The publisher receives no data from the app.

## Data processed on your device

- **Settings and provider profiles:** App settings, provider names, base URLs, model settings, optional stored API keys, and optional plugin registry credentials are saved locally under `%LOCALAPPDATA%\AiProviderRouter`. Stored API keys and registry tokens are encrypted with Windows Data Protection API (DPAPI) for the current Windows user and are never written to disk in plain text.
- **Plugins:** Installed plugin state, plugin settings, provider filters, and installed/previous WebAssembly plugin packages are stored under `%LOCALAPPDATA%\AiProviderRouter`.
- **Metrics and activity:** Dashboard statistics, per-model usage totals, and the latest 500 request records (such as time, provider, model, endpoint, status, latency, token counts, session id, payload sizes, client User-Agent, and plugin invocation summaries) are stored in `%LOCALAPPDATA%\AiProviderRouter\metrics.json`. Prompt and completion content is not stored by the router itself. Plugins may log messages, including payload data their declared permissions allow them to read, in `%LOCALAPPDATA%\AiProviderRouter\logs`; those logs are exposed in the app only when Developer mode is enabled.
- **Local endpoint traffic:** Requests sent by apps on your PC to `http://127.0.0.1:<port>/v1` are processed locally and forwarded to the provider you selected. The endpoint is bound to loopback only and is not reachable from other devices on your network.

## Network access and third-party services

AiProviderRouter contacts only the network endpoints needed for the features you choose:

- **Your configured providers:** Requests you send through the local endpoint are forwarded to the upstream provider you select (for example OpenCode Go, Anthropic, or another OpenAI-compatible or custom provider). Those providers receive request data and handle it under their own terms and privacy policies. The publisher does not control those services.
- **Plugin registries:** If you add an OCI plugin registry, the app contacts that registry to discover, install, and update plugins. No registry is configured by default; the optional project catalog at `ghcr.io/gitdonohue/aiproviderrouter/plugins` is added only when you choose **Add AiProvider Router registry**. Automatic plugin updates are off by default.
- **Microsoft Store:** Installing or updating AiProviderRouter from the Microsoft Store is handled by Microsoft under Microsoft's privacy policy.

AI clients you connect to the router (for example Visual Studio 2026 Copilot) may send the requests you make to their own services under their own privacy policies. You choose which clients and providers to use. No usage data or diagnostics are sent to the publisher.

## Data retention and deletion

All app data stays on your device under `%LOCALAPPDATA%\AiProviderRouter`. You can open that folder from **Settings** or the tray menu. **Clear log** on the Activity page resets the stored metrics and request log. You can remove stored API keys by editing or deleting the provider or registry in the app. Deleting `%LOCALAPPDATA%\AiProviderRouter` removes settings, provider profiles, stored keys, plugins, registry configuration, metrics, and logs. Uninstalling AiProviderRouter does not automatically remove this folder; you can delete it manually.

## Security

Stored API keys and registry tokens are protected with Windows DPAPI for the current Windows user. The local router endpoint uses plain HTTP on loopback only and is not authenticated, so applications and users on your Windows account can reach it while the router is running. Keep your Windows account and local machine secure, and stop the router when you do not need it. No method of storage or transmission is completely secure.

## Children's privacy

AiProviderRouter is a developer and engineering tool and is not directed to children under the age of 13.

## Changes to this policy

If this policy changes, the updated version and effective date will be published at this URL.

## Contact

Questions about this policy can be raised at <https://github.com/gitdonohue/AiProviderRouter/issues>.
