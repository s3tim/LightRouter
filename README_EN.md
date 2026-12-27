<div align="center">

# LightRouter

### CONTROL THE FLOW. NOT THE BILL.

**A local AI API router for OpenCode and other OpenAI-compatible clients.**

One endpoint. Multiple providers. Cost checks before every upstream request.

[Features](#features) · [Quick Start](#quick-start) · [Routing Modes](#routing-modes) · [Architecture](#how-it-works) · [OpenCode](#opencode) · [Security](#security)

[Русский](README.md)

</div>

---

> [!CAUTION]
> ### DOWNLOAD ONLY FROM THIS REPOSITORY
> Use source code and builds published in [s3tim/LightRouter](https://github.com/s3tim/LightRouter). Do not run EXE files or scripts sent by unknown accounts or hosted on third-party websites claiming to distribute LightRouter. Never share provider API keys, your client key or the administrator password.

> [!IMPORTANT]
> ### ZERO COST IS NOT A SUBSTITUTE FOR CHECKING BILLING
> ZERO COST blocks models that LightRouter cannot identify as free and does not allow paid fallback. However, model prices and status come from provider metadata and may change or be incomplete. Check the provider's current terms and billing dashboard before use. LightRouter's local statistics are not an official invoice.

> [!WARNING]
> ### NETWORK SECURITY
> LightRouter binds to `127.0.0.1` by default — do not expose its port to the public internet. Enabling LAN access without a VPN or properly configured reverse proxy may expose the API to other devices. Built-in TLS is not included. Windows SmartScreen may also warn about the unsigned EXE.

## What is LightRouter?

LightRouter is a local AI API router for Windows 10/11. It sits between your AI client and model providers, selects eligible models using rules and metadata, enforces cost limits, and falls back to another candidate when an upstream request fails.

Instead of changing model IDs and endpoints in every application, point your client to one local address:

`http://127.0.0.1:18787/v1`

**Core principle:** a free-model workflow must not silently turn into a paid request. LightRouter checks permissions and cost before every upstream call. If no eligible model is available, the request fails instead of being routed somewhere unexpected.

## Features

| | |
|---|---|
| **Smart Routing** | Rule-based task classification: Coding, General, Reasoning, Vision, Research and Simple. No extra LLM call to select a model. |
| **Cost Firewall** | Checks model pricing, routing mode, budget and per-request limits before sending. Unknown pricing is blocked in ZERO COST. |
| **Failover** | Tries the next candidate on 429, 5xx, timeout or network failure; respects Retry-After and cooldown. |
| **Model Registry** | Unified catalog of model prices, context windows and capabilities: vision, tools, streaming and JSON. |
| **Profiles & Pools** | Explicit model allowlists per profile. Requests for models outside the active pool are rejected. |
| **One Local API** | OpenAI-compatible Chat Completions endpoint for OpenCode and compatible clients. |
| **Windows Tray** | Tray icon, local dashboard, user-level autostart and background operation. |
| **Privacy by default** | Loopback binding by default, Windows DPAPI for provider secrets, no prompts or API keys in logs. |

## Quick Start

### Option A — portable EXE

1. Get `dist/LightRouter-win-x64/LightRouter.exe`.
2. Run it. LightRouter starts in the background and appears in the system tray.
3. On first launch, the app displays the dashboard address, client key and administrator password.
4. Open the dashboard: [http://127.0.0.1:18787/](http://127.0.0.1:18787/).
5. Add a provider connection and save its API key.
6. Refresh the model catalog, allow the required models in the active profile and choose a routing mode.

### Option B — install from source

.NET 8 SDK is required.

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

The installer copies the app to `%LOCALAPPDATA%\LightRouter\app\`, creates a Start Menu shortcut, enables current-user autostart and launches the app. Administrator privileges are not required.

Uninstall:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
```

Remove the configuration and secrets as well:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1 -RemoveData
```

## Routing Modes

| Mode | Policy |
|---|---|
| **ZERO COST** | Only models with a confirmed free status are eligible. Paid and unknown-cost models are blocked. No paid fallback. |
| **FREE FIRST** | Free models come first. Paid models are allowed only when the profile explicitly permits them and no free candidate is available. |
| **BALANCED** | Free models are preferred; paid models are allowed within the monthly budget and per-request limit. |
| **MANUAL** | Only models pinned in the active profile can be used. |

### Cost Firewall

Cost and permissions are checked twice: while building the routing plan and immediately before every upstream call.

- In ZERO COST, only a known `free` status is accepted.
- Paid models require `allowPaid`.
- Unknown pricing is blocked unless `allowUnknownCost` is explicitly enabled.
- `maxCostPerRequestUsd` and the monthly budget are enforced.
- Actual usage is taken from the provider's `usage` field when available; otherwise, LightRouter uses an estimate.

**Note:** LightRouter's cost estimate is not provider billing. Local quota counters do not replace official provider limits.

### Model Pools

A model can only be selected if it is allowed by the active profile.

- `profiles[].allowed` defines permitted `connection → model` pairs.
- `deniedConnections` excludes an entire connection.
- MANUAL mode additionally checks `manualModels`.
- An explicit request outside the pool returns `403 model_not_in_pool`.
- Account rotation to bypass provider quotas is not implemented.

## How It Works

```mermaid
flowchart TD
    A["AI client<br/>OpenCode / compatible app"] --> B["Local OpenAI-compatible API"]
    B --> C["Request classifier"]
    C --> D["Profile & model pool"]
    D --> E["Capability and availability filters"]
    E --> F["Cost Firewall"]
    F --> G["Candidate ranking"]
    G --> H["Provider request"]
    H --> I{"Success?"}
    I -->|Yes| J["Return response / SSE"]
    I -->|Retryable failure| K["Cooldown + next candidate"]
    K --> G
    I -->|No candidates| L["OpenAI-compatible error"]
```

Routing is based on rules and model metadata. LightRouter does not call another language model to decide which model should handle the request.

### Technology

- **Runtime:** .NET 8, ASP.NET Core Minimal API.
- **UI:** HTML, CSS and vanilla JavaScript.
- **Storage:** JSON configuration, Windows DPAPI for secrets.
- **API:** OpenAI-compatible Chat Completions, SSE streaming.
- **Packaging:** self-contained single-file EXE for Windows x64.

## Providers and Models

LightRouter uses a generic OpenAI-compatible adapter. A new provider can usually be added by configuring its Base URL, paths and authentication type — without changing the router code.

Authentication modes:

- `bearer` — Bearer token;
- `header` — custom header;
- `query` — key in the query string;
- `none` — local endpoint without a key.

Tested connection options include OpenRouter, OpenAI-compatible endpoints, DeepSeek, Google AI through its OpenAI-compatible endpoint, and local mock/Ollama/vLLM endpoints.

The model catalog can contain pricing, free/paid/unknown status, context window, vision, tools, streaming, JSON and priority. If a provider does not publish pricing, LightRouter does not guess: the status remains `unknown`.

## OpenCode

Full guide: [docs/OPENCODE.md](docs/OPENCODE.md).

Minimal OpenCode V2 configuration:

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "model": "lightrouter/auto",
  "providers": {
    "lightrouter": {
      "name": "LightRouter",
      "env": ["LIGHTROUTER_API_KEY"],
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": {
        "baseURL": "http://127.0.0.1:18787/v1"
      },
      "models": {
        "auto": {
          "name": "Auto (free-first)",
          "modelID": "auto"
        }
      }
    }
  }
}
```

Get the client key from the LightRouter dashboard or tray menu. OpenCode needs the client key `lr-…`, not the administrator password.

## API

Base URL: `http://127.0.0.1:18787/v1`

| Method | Endpoint | Purpose |
|---|---|---|
| POST | `/v1/chat/completions` | Chat, streaming and tool calling |
| GET | `/v1/models` | Models available in the active profile and mode |
| GET | `/health` | Status, version and uptime |
| GET | `/admin/config` | Configuration without secrets |
| POST | `/admin/config` | Validate and atomically apply configuration |
| GET | `/admin/stats` | Statistics and usage |
| GET | `/admin/models` | Model registry and runtime status |
| POST | `/admin/models/refresh` | Refresh a provider catalog |
| POST | `/admin/mode` | Change routing mode |
| POST | `/admin/rollback` | Roll back configuration |

Client requests require a local key:

```http
Authorization: Bearer lr-...
```

Admin endpoints require the administrator password via `X-Admin-Password` (or Bearer with the admin password). `/health` is public.

## Security

- The server binds to `127.0.0.1` by default.
- Provider API keys are stored with Windows DPAPI (CurrentUser), not in `config.json`.
- Local client/admin tokens are stored as SHA-256 hashes.
- Prompts, request bodies and authorization headers are not written to logs.
- The admin dashboard is password-protected.
- Request size and concurrent request limits are enforced.
- TLS is not enabled. Do not expose LAN access on an untrusted network without a VPN or reverse proxy.

## Performance

Measurements on Windows 10 22H2, Intel Core i3-6100T, self-contained EXE:

| Scenario | Working set | Private memory |
|---|---:|---:|
| Idle | 136.5 MB | 64.9 MB |
| After 10 chats and one stream | 145.3 MB | 71.7 MB |
| Tray mode, idle | 155.5 MB | 70.9 MB |

Time to `/health`: 0.88 s on a warm start, 2.54 s on the first cold start.

Methodology: [docs/MEASUREMENTS.md](docs/MEASUREMENTS.md).

## Tests

Run the test suite:

```powershell
dotnet test LightRouter.sln -c Release
```

Coverage includes routing and model pools, Cost Firewall, fallback, cooldown, streaming, tool calling, JSON mode, hot reload, configuration import/rollback, authentication and secret protection.

The latest project report describes 68 passing tests and a manual OpenCode v2.3.0 check. See [docs/REPORT.md](docs/REPORT.md).

## Project Structure

```text

src/LightRouter/
  Api/              HTTP endpoints and OpenAI-compatible responses
  Background/       Watchers, statistics and catalog refresh
  Configuration/   Config store, validation and DPAPI
  Hosting/          Windows tray and startup
  Logging/          Application logging
  Models/           Model descriptors and registry
  Providers/        Provider transport and authentication
  Routing/          Classifier, ranking and Cost Firewall
  Security/         Authentication and security headers
  wwwroot/          Local control panel
tests/LightRouter.Tests/
samples/
scripts/
dist/LightRouter-win-x64/
docs/
```

## Limitations

- OpenAI Chat Completions is supported. Native Anthropic Messages, OpenAI Responses API and Google `generateContent` are not translated.
- Built-in TLS and reverse proxy are not included.
- Provider pricing and quotas may be unknown or approximate.
- Streaming usage may be estimated from SSE size when the provider does not return exact `usage`.
- Changing the bind address or port requires a restart.
- The EXE is not publisher-signed, so Windows SmartScreen may show a warning.

## Documentation

| Document | Contents |
|---|---|
| [OpenCode](docs/OPENCODE.md) | OpenCode setup and configuration |
| [Measurements](docs/MEASUREMENTS.md) | Performance methodology and results |
| [Report](docs/REPORT.md) | Implemented features, tests and limitations |
| [Sample config](samples/config.sample.json) | Example configuration |

---

<div align="center">

**LightRouter — one endpoint. Explicit rules. Predictable costs.**

</div>
