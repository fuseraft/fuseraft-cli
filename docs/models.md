---
title: "Models & Providers"
description: "The Model field on any agent (or on a magentic Flow, Compaction or SkillCuration) accepts three forms:"
---

## Specifying a model

The `model` field on any agent (or on a `magentic` flow, `advanced.compaction` or `advanced.skillCuration`) accepts three forms:

### 1. Plain string — auto-detection

```yaml
model: gpt-4o
```

The provider, API endpoint, and API key environment variable are inferred from the model ID prefix. Nothing else needs to be configured.

### 2. Named alias — registry reference

Define aliases once in the top-level `models` dictionary, then reference by name:

```yaml
models:
  fast:
    modelId: grok-4.3
    reasoningEffort: none
  smart:
    modelId: grok-4.3
    reasoningEffort: low

agents:
  Planner:
    model: fast
  Developer:
    model: { modelId: fast, maxTokens: 16384 }
  Tester:
    model: { modelId: smart, maxTokens: 8192 }
```

Write just the alias name, or a model map whose `modelId` is the alias; per-agent `temperature` and `maxTokens` then override the alias values. A string that isn't an alias is used as a model ID.

### 3. Inline object — full manual control

```yaml
model:
  modelId: my-model
  provider: openai
  endpoint: https://my-proxy.example.com/v1
  apiKeyEnvVar: MY_PROXY_KEY
  maxTokens: 8192
  temperature: 0.2
```

Any field left empty falls back to auto-detection.

---

## ModelConfig fields

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `modelId` | string | — | Model identifier sent to the API. |
| `provider` | string | auto | Connector type: `openai`, `anthropic`, `azure`, `google`, `mistral`, `ollama`. Auto-detected from `modelId` if omitted. |
| `endpoint` | string | auto | API base URL. Auto-detected from provider if omitted. Required for `azure`. Falls back to `endpoint` in `~/.fuseraft/config` when blank. |
| `apiKeyEnvVar` | string | auto | Name of the environment variable holding the primary API key. Auto-detected from provider if omitted. Leave empty for `ollama`. Falls back to `apiKeyEnvVar` in `~/.fuseraft/config` when blank. |
| `apiKey` | string | — | Literal API key. Takes precedence over `apiKeyEnvVar`. Used by the REPL wizard; not recommended in YAML configs. |
| `apiKeys` | array | — | Additional literal API keys for pool rotation. See [Credential pool rotation](#credential-pool-rotation). |
| `apiKeyEnvVars` | array | — | Additional environment variable names each holding an API key, for pool rotation. See [Credential pool rotation](#credential-pool-rotation). |
| `maxTokens` | int | `0` | Max tokens per response. `0` = use model default. |
| `maxContextTokens` | int | `0` | Input context window limit (≈85% of the model's advertised maximum). Requests that would exceed this value are rejected before the API call — prevents expensive failures on models with hard limits. `0` disables the check. |
| `maxPayloadBytes` | integer | `0` | Maximum serialized request body size in bytes. When set, the agent middleware estimates the outgoing JSON payload size (content × 1.2 + tool schemas × 1.1 + 2 KB envelope) before each API call and rejects it if it would exceed this limit — preventing HTTP 413 errors from upstream proxies (e.g. nginx). Set to your proxy's `client_max_body_size` minus ~10% headroom. `0` = no limit enforced. |
| `temperature` | number | — | Sampling temperature (0.0–2.0). Omit for reasoning models that reject this parameter. |
| `reasoningEffort` | string | — | Reasoning depth for models that support it (e.g. `grok-4.3`). Passed through verbatim — not validated against a fixed list, since accepted values are provider- and model-specific and keep growing (common: `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`). Injected as `"reasoning": {"effort": "..."}` in the request. Omit for models that do not support this parameter. |
| `headers` | map | — | Extra HTTP headers sent with this model's requests, such as a gateway's `x-litellm-tags`. Sent only to the model's own endpoint, and they win over the [global and project headers](#custom-request-headers). Values may use `${VAR}`. Credentials and headers fuseraft sets itself (`Authorization`, `x-api-key`, `Content-Type`, `x-litellm-session-id`, …) are refused at load. |
| `falloverModels` | array | — | Ordered list of fallover models to try when this model fails with a classifiable error. Each entry supports the same shorthand as `modelId` (a plain string in YAML). See [Fallover chain](#fallover-chain). |
| `falloverOn` | array | — | Error reasons that trigger fallover. Defaults to all recoverable reasons: `RateLimit`, `ContextExceeded`, `QuotaExceeded`, `ServerError`. `AuthError` is never fallover-able. Only relevant when `falloverModels` is set. |

---

## Auto-detection table

When `endpoint` and `apiKeyEnvVar` are not specified, they are filled in based on the model ID prefix:

| Model prefix | Provider | Default endpoint | API key env var |
|-------------|----------|-----------------|-----------------|
| `gpt-*` | openai | `https://api.openai.com/v1` | `OPENAI_API_KEY` |
| `o1*`, `o3*`, `o4*` | openai | `https://api.openai.com/v1` | `OPENAI_API_KEY` |
| `grok-*` | openai | `https://api.x.ai/v1` | `XAI_API_KEY` |
| `claude-*` | anthropic | `https://api.anthropic.com` | `ANTHROPIC_API_KEY` |
| `gemini-*`, `learnlm-*` | google | `https://generativelanguage.googleapis.com/v1beta/openai` | `GOOGLE_AI_API_KEY` |
| `mistral-*`, `mixtral-*` | mistral | `https://api.mistral.ai/v1` | `MISTRAL_API_KEY` |
| `codestral-*`, `pixtral-*` | mistral | `https://api.mistral.ai/v1` | `MISTRAL_API_KEY` |
| `deepseek-*` | openai | `https://api.deepseek.com/v1` | `DEEPSEEK_API_KEY` |
| `llama*`, `phi*`, `qwen*`, `gemma*`, `codellama*`, `smollm*` | ollama | `http://localhost:11434` | *(none)* |
| `name:tag` (colon format) | ollama | `http://localhost:11434` | *(none)* |

For any model not matching the table, specify `provider`, `endpoint`, and `apiKeyEnvVar` explicitly.

A table entry's key variable goes only to that entry's endpoint. A `claude-*` model behind a gateway at another address doesn't get `ANTHROPIC_API_KEY`: name the gateway's key with `apiKeyEnvVar`, or save it for the gateway's endpoint.

---

## Global config defaults

`~/.fuseraft/config`'s `provider` section can define a default `endpoint` and `apiKeyEnvVar` that are applied to every agent model (and named alias) that doesn't set those fields itself. This means you only need to configure the provider once — generated agent files work out of the box without repeating the values. The same file's `telemetry` section also seeds `telemetry.otlpEndpoint`/`serviceName` for any project config that doesn't declare its own (see [Telemetry](configuration.md#telemetry)).

```json
{
  "provider": {
    "modelId": "anthropic.claude-sonnet-4-6-20250929-v1:0",
    "endpoint": "http://localhost:3000/api/openai/v1",
    "apiKeyEnvVar": "OPENWEBUI_API_KEY"
  },
  "repl": {
    "contextBudget": 400000
  }
}
```

Set individual fields from the command line with `fuseraft settings set <key> <value>` (e.g. `fuseraft settings set provider.apiKeyEnvVar OPENWEBUI_API_KEY`), inspect the whole file with `fuseraft settings show`, run `fuseraft repl` or `fuseraft models` (the setup wizard runs automatically on first use), edit the file directly, or change just the default model with `fuseraft repl --model <id> --save`. See [CLI Reference — `fuseraft settings`](cli-reference.md#fuseraft-settings) for the full list of keys. Run `fuseraft models` to see all models available from the configured provider, or use `/models` inside a REPL session for the same list.

### `repl.contextBudget` — REPL working-context override

The REPL trims conversation history against a working-context-token budget (`ctx.ContextTokenBudget`, shown in `/context`), separate from `maxContextTokens` above. By default this budget comes from a per-model-family heuristic (256K for `grok-*`, 150K for other 1M/128K+-class frontier models like `claude-*`/`gemini-*`/`gpt-5*`, 100K for ~128K-class models like `gpt-4*`/`mistral-*`/`deepseek-*`, 80K otherwise) — deliberately conservative, since the REPL's char-based token estimate doesn't account for tool-schema tokens.

Set `repl.contextBudget` in `~/.fuseraft/config` (a positive integer, in tokens — `fuseraft settings set repl.contextBudget 400000`) to override that heuristic for every model used in the REPL session, regardless of family. Leave it unset to keep the built-in heuristic. This is REPL-only and does not affect `maxContextTokens` above (a separate per-agent hard ceiling enforced before each API call in non-REPL agent/orchestration contexts), nor the unrelated `contextBudget` YAML block used in `orchestration.yaml` (warn/cutover/tool-result trimming for multi-agent orchestration runs) — the similarly-named field intentionally lives under the `repl` section to keep the two apart.

The same budget sizes how much file content `read_file` can return in one turn: half of it, in characters (about 4 per token). That's ~512K chars for a `grok-*` model, ~300K for another 150K-token model, and ~160K for an unrecognized one. A turn that uses it up gets a `[DENIED]` for further reads until the next message, so on a model with a larger real context window, raising `repl.contextBudget` lets the agent read more before stopping. Each subagent run gets its own budget of the same size.

### Timeouts and retries

Every model call goes through one HTTP client with a fixed retry and timeout policy. Three keys in the `provider` section tune it — for a slow local model, a reasoning model that thinks for minutes before its first token, or a flaky gateway. They apply to `fuseraft repl` and `fuseraft run` alike.

| Key | Default | Range | Meaning |
|-----|---------|-------|---------|
| `provider.requestTimeoutSeconds` | `1200` (20 min) | 30–7200 | Timeout for a model request. For a streaming reply this is the wait for the first byte (the response headers); once the stream is open the two idle timeouts below take over. |
| `provider.streamIdleTimeoutSeconds` | `300` (5 min) | 30–3600 | How long a streaming reply may go without a *content* event before it is treated as stalled. Keep-alive pings don't count. The 2-minute dead-socket check (no bytes at all) is raised to match if this is set higher, so it never fires first. |
| `provider.maxRetries` | `3` | 0–10 | Retries of a transient failure (429, 5xx, a dropped connection) per model call, with exponential back-off of 2 s, 4 s, 8 s, … capped at 60 s (a `Retry-After` header is honoured as given). `0` means exactly one attempt. |

```bash
fuseraft settings set provider.requestTimeoutSeconds 3600
fuseraft settings set provider.streamIdleTimeoutSeconds 900
fuseraft settings set provider.maxRetries 5
```

Each accepts `""` to go back to the default.

**Retries don't stack.** The OpenAI and Azure SDKs' own retry is switched off, so `provider.maxRetries` is exact whether you set it or not: *N* retries, *N* + 1 attempts (4 by default). Behind a gateway this matters for cost as well as time — a gateway that times out (504) after the model behind it has already answered can bill every retry.

**Ollama** is built on its own HTTP client, with the same `provider.requestTimeoutSeconds` (20 minutes by default) rather than OllamaSharp's built-in 100 s, which a slow local model reading a long prompt could run out of before the first token. Ollama streams NDJSON rather than SSE, so `streamIdleTimeoutSeconds` and `maxRetries` don't apply to it.

In the REPL a stream that drops mid-reply is also retried automatically, separately from the above — see `repl.maxStreamRetries` under [`fuseraft settings`](cli-reference.md#fuseraft-settings). A stall that trips the idle timeout counts as such a drop, so with the defaults a fully stalled model costs up to `5 min × (1 + 2 retries)` before the turn fails.

### Custom request headers

Gateways often read extra headers: LiteLLM's `x-litellm-tags` for spend tracking and tag routing, a team or cost-center header, and so on. fuseraft adds them to model requests from three places. A later one replaces an earlier one with the same name:

1. **Global**, in `~/.fuseraft/config`: sent with every request to `provider.endpoint`.

   ```bash
   fuseraft settings set provider.headers.x-litellm-tags "cli,team-payments"
   fuseraft settings set provider.headers.x-team '${TEAM_ID}'    # read from the environment
   fuseraft settings set provider.headers.x-team ""              # remove it
   ```

2. **Per project**, in `.fuseraft/settings.json` in the directory fuseraft runs in, so each project can carry its own tags:

   ```bash
   fuseraft settings set --project provider.headers.x-litellm-tags "payments-api"
   ```

   ```json
   {
     "provider": {
       "headers": { "x-litellm-tags": "payments-api" }
     }
   }
   ```

   Commit the file, and everyone who works on the project sends the same tags.

3. **Per model**, in a team file's `headers` under `models.<name>` or an agent's inline `model` (see [ModelConfig fields](#modelconfig-fields)).

**A project's settings are used once you approve them.** A project's `.fuseraft/settings.json` arrives with a clone, and some gateway headers change who pays for a request or where it goes (such as `x-litellm-api-key`, or a gateway's routing config). So fuseraft uses a project's settings only after you've seen them:

```bash
fuseraft settings trust            # shows what the file sets, and asks
fuseraft settings trust --yes      # approves without asking, e.g. in a script
fuseraft settings trust --revoke   # stops using them
```

`fuseraft repl` at a terminal asks the same question when it starts in a project whose settings you haven't approved. Elsewhere (VS Code, fuseraft-web, `fuseraft run`, a bot's wake), a project's unapproved settings are left out, with a warning saying to run `fuseraft settings trust`.

An approval is for exactly what the file sets. If the file changes (a pull adds a header, or someone edits one), its settings stop being used until you approve it again, the same rule as [enabling a bot](bots.md#enabling-a-bot). Settings you approved are used wherever the same file turns up, such as another clone of the project or a bot's worktree. Your own `fuseraft settings set --project` keeps a file you'd approved (or a new one) approved. Approvals are kept in `~/.fuseraft/trusted-settings.json`, and a bot can't write that file, the global config or a bot file.

A project file holds literal values only: `${VAR}` is refused there, so a cloned project can't make fuseraft read your environment. Put a header that needs a secret in `~/.fuseraft/config`. The file takes only `provider.headers` for now: anything else in it is reported and ignored.

**Headers go only where they were set.** Global and project headers go only to the global `provider.endpoint` (or, when it's empty, the provider's own server for `provider.modelId`). A model on another endpoint, such as a team-file model or one picked with `/model`, doesn't get them. A model's own `headers` go only to its own endpoint. Credentials and the headers fuseraft sets itself (`Authorization`, `x-api-key`, `api-key`, `Cookie`, `Content-Type`, `Host`, `x-litellm-session-id`, `x-grok-conv-id`, …) can't be set, and a value with a line break is refused.

`fuseraft settings show` lists the global headers and the current project's, and whether the project's are approved.

### OS keychain fallback

If an agent model has neither `apiKey` nor `apiKeyEnvVar` set after global defaults are applied, fuseraft retrieves the key stored in the OS keychain (set via `fuseraft keychain --set` or the REPL wizard) and injects it as a literal `apiKey`. This means the full auth resolution order for any agent model is:

1. Explicit `apiKey` in the agent file (literal value)
2. `apiKeyEnvVar` from the agent file (env var lookup)
3. `provider.apiKeyEnvVar` from `~/.fuseraft/config` (env var lookup)
4. OS keychain: the key saved for that model's endpoint (retrieved once at startup, injected as literal key). A model on another endpoint never gets it.
5. Nothing — Ollama and other unauthenticated providers work without a key

Per-agent values always win; global values only fill in empty fields.

---

## Supported providers

### openai — OpenAI and OpenAI-compatible APIs

Uses `Microsoft.Extensions.AI` with the OpenAI connector. Works with any API that follows the OpenAI chat completions format.

Compatible services include: OpenAI, xAI (Grok), DeepSeek, OpenRouter, Groq, Together AI, LM Studio, vLLM, and many others. Anthropic also exposes an OpenAI-compatible endpoint, reachable this way with an explicit `endpoint` override, but `claude-*` model IDs default to the native `anthropic` provider below instead — the OpenAI-compatible endpoint does not support prompt caching.

A provider's prompt cache lives on the server that wrote it, so the REPL names its session on every request: an `x-litellm-session-id` header, which a LiteLLM gateway with session affinity uses to keep the session on one deployment, and for xAI, or a Grok model behind a gateway, an `x-grok-conv-id` header, which Grok's cache routes by (a gateway has to forward it; LiteLLM doesn't pass client headers on unless it's set up to). Services that don't use them ignore them. Through a LiteLLM gateway, Claude models also get Anthropic `cache_control` breakpoints, which LiteLLM passes to Bedrock as cache points; each `model_response` event in the session log reports how much of the request was cached (see [Sessions](sessions.md)).

```bash
export OPENAI_API_KEY=sk-...
```

```yaml
model: gpt-4o
```

### anthropic — Claude via the native Messages API

Uses `Anthropic.SDK` directly against `https://api.anthropic.com`, rather than the OpenAI-compatible endpoint the `openai` provider would use. This is required for prompt caching: requests are sent with a 3-breakpoint caching strategy (system prompt, tool definitions, and the tail of the conversation history), so the growing multi-turn history gets cached on the provider side too, not just the static prefix. Cache-read tokens are surfaced cumulatively in the REPL's `--verbose` per-turn line and in `/context`'s session usage summary (see [CLI Reference](cli-reference.md#fuseraft-repl)).

`claude-*` model IDs auto-detect this provider — no explicit `provider` needed.

```bash
export ANTHROPIC_API_KEY=sk-ant-...
```

```yaml
model: claude-sonnet-4-6
```

To route a Claude model through a custom proxy instead of `api.anthropic.com`, set `endpoint` explicitly; anything other than the native default is passed to the SDK's URL formatter as-is (no `/v1` suffix — the SDK builds the full path itself).

### azure — Azure OpenAI Service

Uses `Microsoft.Extensions.AI` with the Azure OpenAI connector. Requires `endpoint` (your Azure resource URL) and `apiKeyEnvVar`.

```bash
export AZURE_OPENAI_API_KEY=...
```

```yaml
model:
  modelId: gpt-4o
  provider: azure
  endpoint: https://my-resource.openai.azure.com/
  apiKeyEnvVar: AZURE_OPENAI_API_KEY
```

`modelId` maps to the Azure deployment name, not the underlying model name.

### google — Google AI Gemini

Uses `Microsoft.Extensions.AI` with the Google connector. Connects via the Google AI API.

```bash
export GOOGLE_AI_API_KEY=...
```

```yaml
model: gemini-2.0-flash
```

### mistral — Mistral AI

Uses `Microsoft.Extensions.AI` with the Mistral connector.

```bash
export MISTRAL_API_KEY=...
```

```yaml
model: mistral-large-latest
```

### ollama — Local models via Ollama

Uses `OllamaApiClient` from [OllamaSharp](https://github.com/awaescher/OllamaSharp). No API key required. The default endpoint is `http://localhost:11434`.

```yaml
model: llama3.2
```

To use a custom Ollama endpoint:

```yaml
model:
  modelId: llama3.2
  endpoint: http://192.168.1.50:11434
```

**Context window.** Ollama runs a model with its server's default window (a few thousand tokens) unless a request asks for more, and when a prompt doesn't fit it drops the start of it without an error. fuseraft's system prompt and tool definitions alone take about 3K tokens, so on the default window a model loses its instructions and the request it was given, and answers something else. fuseraft therefore sends every chat a `num_ctx`:

1. `provider.ollamaContextLength` in `~/.fuseraft/config`, when set;
2. else the model's own `num_ctx` parameter (from its Modelfile), when it has one;
3. else the model's trained window, up to 32768 tokens.

The window is asked once per model with `POST /api/show`, and the REPL's context budget is 90% of it (see `/context`), so compaction runs before a prompt outgrows it. A larger window takes more memory: on a machine that can't hold 32K, lower it with `fuseraft settings set provider.ollamaContextLength 8192`, or raise it for a model and machine that can take more.

Ollama's OpenAI-compatible `/v1` endpoint takes no `num_ctx`, so a connection saved as `openai` that points at a local server's `/v1` (the VS Code extension saves Ollama this way) is checked once with `GET /api/version`: when Ollama answers, its chats go through the native API instead. A server with an API key configured, or one that isn't on this machine or the local network, is never checked.

---

## Using Open WebUI

[Open WebUI](https://github.com/open-webui/open-webui) exposes an OpenAI-compatible API. Use the `openai` provider with your Open WebUI instance URL.

```bash
export OPENWEBUI_API_KEY=<key-from-owui-settings>
```

```yaml
models:
  local-llama:
    modelId: llama3.2
    provider: openai
    endpoint: http://localhost:3000/api/openai/v1
    apiKeyEnvVar: OPENWEBUI_API_KEY
```

Generate the API key in Open WebUI under **Settings → Account → API Keys**.

---

## Mixing providers across agents

Each agent gets its own chat client and its own model. You can freely mix providers in a single config:

```yaml
models:
  planner-model:
    modelId: gpt-4o
  coder-model:
    modelId: claude-3-5-sonnet-20241022
  local-reviewer:
    modelId: llama3.2

agents:
  Planner:
    model: planner-model
    ...
  Developer:
    model: coder-model
    ...
  Reviewer:
    model: local-reviewer
    ...
```

Each agent's API calls are made with its own key and endpoint. Token costs are tracked and summed across all agents.

---

---

## Credential pool rotation

When multiple API keys are available for the same provider, fuseraft-cli automatically rotates between them on 429 Too Many Requests responses. This keeps long sessions alive when a single API key hits its rate limit.

### How it works

1. All keys from `apiKey`, `apiKeyEnvVar`, `apiKeys`, and `apiKeyEnvVars` are collected and deduplicated at session start.
2. Requests use the current slot (round-robin starting at 0).
3. When a 429 is returned — after [`TransientRetryHandler`](https://github.com/fuseraft/fuseraft-cli) exhausts its own per-request retries — the slot is marked with a 60-second cooldown and the next available slot is tried.
4. If all slots are simultaneously rate-limited, the session surfaces the error rather than busy-waiting.
5. Single-key configs (the common case) are unaffected: `KeyPoolChatClient` is only activated when more than one distinct key resolves.

### Configuration

```yaml
model:
  modelId: gpt-4o
  apiKeyEnvVar: OPENAI_API_KEY_1       # primary key (env var)
  apiKeyEnvVars:
    - OPENAI_API_KEY_2                 # rotated to on 429
    - OPENAI_API_KEY_3

# Or mix literal keys:
model:
  modelId: claude-sonnet-4-6
  apiKeyEnvVar: ANTHROPIC_API_KEY
  apiKeys:
    - sk-ant-...second-key...
    - sk-ant-...third-key...
```

Keys can also be sourced entirely from env vars:

```yaml
model:
  modelId: gpt-4o
  apiKeyEnvVars:
    - OPENAI_KEY_TEAM_1
    - OPENAI_KEY_TEAM_2
    - OPENAI_KEY_TEAM_3
```

### Named alias with a pool

```yaml
models:
  gpt4-pool:
    modelId: gpt-4o
    apiKeyEnvVar: OPENAI_API_KEY_1
    apiKeyEnvVars:
      - OPENAI_API_KEY_2
      - OPENAI_API_KEY_3

agents:
  Developer:
    model: gpt4-pool
```

All agents that reference the same alias share the same `KeyPoolChatClient` instance, so rotation state is shared across agents. Cooldowns from one agent's 429 apply to all agents using that pool for the duration of the cooldown window.

---

## Fallover chain

When a provider call fails with a classifiable error (rate limit, context exceeded, quota exhausted, or server error), fuseraft-cli can automatically retry on a different model. Configure an ordered `falloverModels` list on any `ModelConfig` and the primary model is tried first; on failure the next entry is tried, and so on until one succeeds or all are exhausted.

```yaml
model:
  modelId: claude-opus-4-7
  falloverModels:
    - gpt-4o           # tried if Anthropic returns 429 or 5xx
    - gemini-2.0-flash # final fallback
```

Each fallover entry supports the same shorthand as `modelId` (a plain string) and goes through the full model resolution pipeline — including its own key pool if you configure `apiKeys` or `apiKeyEnvVars` on the fallover model.

### How it works

1. The primary model is tried first.
2. If it throws an exception whose cause is in `falloverOn`, the error is logged to stderr and the next model in the chain is tried.
3. For streaming responses, fallover only fires before the first chunk is delivered — mid-stream exceptions propagate as-is (the caller has already received partial output).
4. If all models in the chain fail, the last exception is re-thrown.

### Fallover reasons

| Reason | HTTP status | Trigger condition |
|--------|-------------|-------------------|
| `RateLimit` | 429 | Request-rate limit hit (not billing-related). |
| `ContextExceeded` | 400 | Prompt exceeded the model's context window. |
| `QuotaExceeded` | 429 + quota/billing message | Account-level quota or billing limit reached. |
| `ServerError` | 5xx | Provider-side server error after all per-request retries. |
| `AuthError` | 401 / 403 | Invalid or missing credentials — **not** fallover-able by default. |

The default `falloverOn` value covers all four recoverable reasons. Override it to restrict fallover to specific conditions:

```yaml
model:
  modelId: gpt-4o
  falloverModels:
    - gemini-2.0-flash
  falloverOn:
    - ContextExceeded   # only fallover when the prompt is too long
```

### Combining with credential pool rotation

`falloverModels` and [credential pool rotation](#credential-pool-rotation) work independently and compose well. The key pool rotates between API keys for the **same model**; the fallover chain switches to a **different model** when all keys on the primary are exhausted:

```yaml
model:
  modelId: claude-opus-4-7
  apiKeyEnvVar: ANTHROPIC_KEY_1
  apiKeyEnvVars:
    - ANTHROPIC_KEY_2     # rotated to on 429
  falloverModels:
    - gpt-4o              # tried after all Anthropic keys are rate-limited
```

### Named alias with a fallover chain

```yaml
models:
  robust:
    modelId: claude-opus-4-7
    falloverModels:
      - gpt-4o
      - gemini-2.0-flash

agents:
  Developer:
    model: robust
```

---

## Reasoning models

Reasoning models (OpenAI `o1`/`o3`/`o4`, xAI `grok-4.3`) reject the `temperature` parameter. Leave `temperature` unset (null) for these models.

### xAI reasoning effort

`grok-4.3` supports four reasoning depth levels controlled by the `reasoningEffort` field:

| Value | Behaviour |
|-------|-----------|
| `none` | Reasoning disabled — fastest, cheapest. Use for structured output, routing, and summarisation agents. |
| `low` | Light reasoning (default when unset on `grok-4.3`). Balances speed and analytical depth. |
| `medium` | More thinking tokens. Good for complex analysis, planning, and code review. |
| `high` | Maximum reasoning — slowest and most expensive. Reserve for the hardest problems. |

```yaml
models:
  fast:
    modelId: grok-4.3
    apiKeyEnvVar: XAI_API_KEY
    reasoningEffort: none      # structured output, routing agents

  reasoning:
    modelId: grok-4.3
    apiKeyEnvVar: XAI_API_KEY
    reasoningEffort: low       # general agentic work

  deep:
    modelId: grok-4.3
    apiKeyEnvVar: XAI_API_KEY
    reasoningEffort: high      # complex planning or review
```

The value is injected at the HTTP layer as `"reasoning": {"effort": "..."}` — no SDK-level support is required.

For OpenAI `o1`/`o3`/`o4`, leave `reasoningEffort` unset; those models use a separate SDK-native mechanism (`ReasoningEffortLevel`) that the OpenAI SDK applies automatically.
