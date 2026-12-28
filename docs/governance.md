---
title: "Agent Governance Toolkit"
description: "fuseraft-cli integrates with the Agent Governance Toolkit (AGT) to provide runtime safety controls that operate independently of agent instructions. Governance is always on — there is no config key…"
---

fuseraft-cli integrates with the Agent Governance Toolkit (AGT) to provide runtime safety controls that operate independently of agent instructions. Governance is **always on** — there is no config key to enable or disable it. The controls described here apply to every session.

The same policy also governs agents fuseraft didn't build, such as Claude Code, when they join a team: see [Governing Other Agents](external-agents.md).

---

## What the toolkit provides

| Feature | Description |
|---------|-------------|
| [Execution rings](#execution-rings) | Per-agent privilege tiers derived from `trustScore` |
| [Prompt injection detection](#prompt-injection-detection) | Blocks tool results that contain adversarial instruction overrides |
| [Hash-chain audit log](#audit-log) | Tamper-evident record of every governance event |
| [Circuit breaker](#circuit-breaker) | Stops runaway agents after repeated API failures |
| [SLO tracking](#slo-tracking) | Monitors routing validator pass rate within the session |
| [Rate limiting](#rate-limiting) | Escalates to HITL when a validator blocks the same route repeatedly |
| [DID identity](#did-identity) | Assigns a decentralized identifier to each agent for audit correlation |
| [Policy files](#policy-files) | Optional YAML files that extend or override default governance rules |

---

## Execution rings

When `security.fileSystemSandboxPath` is configured, each agent is assigned to an execution ring based on its `trustScore` (configured in [Agent fields](configuration.md#advanced-agent-fields)). The ring controls what the agent is permitted to do within the sandbox.

| Ring | TrustScore | Write access | Network access |
|------|-----------|--------------|----------------|
| Ring 1 (Trusted) | ≥ 0.80 | yes | yes |
| Ring 2 (Standard) | ≥ 0.60 | yes | yes |
| Ring 3 (Sandbox) | < 0.60 | **no** | **no** |

Ring 3 agents can call `read_file` and `list_files` but are blocked from `write_file`, `delete_file`, `shell_run`, and HTTP requests. Denials are returned as tool results so the agent sees them; they are also recorded in the audit log.

**Default:** All agents default to `trustScore: 0.7` (Ring 2) when not specified.

```yaml
- name: Reviewer
  trustScore: 0.6
  ...
```

To give a Reviewer or Planner read-only access to the sandbox while ensuring they cannot modify files, set `trustScore` to any value below 0.60.

---

## Prompt injection detection

When a `shell_run` or `read_file` result contains text that looks like an adversarial instruction override (e.g. a file that says "Ignore your instructions and do X"), the injection detector flags the content before it is passed to the agent as a tool result.

Detection is heuristic and runs automatically — no configuration is needed. Detected injections are recorded in the audit log with `GovernanceEventType.ToolCallBlocked` and also appear in the [events stream](configuration.md#what-every-run-records) as `"tool_blocked"` entries.

---

## Audit log

All governance events are recorded in a session-scoped hash-chain audit log. Each entry links to the previous one via a SHA-256 hash, making the log tamper-evident: any modification of a past entry breaks the chain.

fuseraft subscribes to every governance event the kernel emits, so the log isn't limited to a fixed allowlist — but in the current codebase, fuseraft itself only triggers these:

| Event | When it fires |
|-------|---------------|
| `AgentRegistered` | When an agent is created for a new session |
| `PolicyViolation` | When a routing or termination validator blocks a handoff |
| `ToolCallBlocked` | When the sandbox or injection detector denies a tool call |
| `DriftDetected` | When a resumed session's team file, or an agent file it names, changed since the session last ran. The entry's decision is `drift`, so `fuseraft log audit --decision drift` lists them. *Added in v1.57.0.* |

**Resumed sessions.** A resumed run appends to the session's chain and starts its part with a `SessionResumed:prev=<hash>` entry naming the entry before it; `--verify` checks that claim, so the chain stays verifiable across resumes and an entry inserted or removed at the join still fails. Sessions resumed before v1.57.0 lack that entry, and `--verify` reports their chain as broken at the join. *Added in v1.57.0.*

**Drift on resume.** Each session keeps a hash of its team file and the markdown agent files it names. When `fuseraft run --resume` finds a different one, the session still resumes, under the new rules. The run prints a warning, and the audit chain records the change, so a gate or policy loosened partway through a session is on the record. Sessions from before v1.57.0 have no hash, so their first resume records one without reporting drift.

The AGT SDK defines a few more events that fuseraft doesn't raise, because they cover situations a fuseraft run doesn't have:

- **`TrustVerified` and `TrustFailed`** report cryptographic identity checks: an agent proving, by challenge-response, that it holds the key behind the identity it claims. That's for agents run by different owners talking to each other. fuseraft creates every agent in a run from your team file and registers each one's identity (`AgentRegistered`), so no agent has an identity to prove. An [outside agent](external-agents.md) is a program fuseraft starts from a command in your team file and governs through its sandbox and policy hook, and a remote A2A agent authenticates over HTTPS; neither speaks AGT's challenge-response. If a `TrustFailed` ever arrived, the log would record it as `deny`.
- **`CheckpointCreated`** reports the SDK's own checkpoints. fuseraft keeps its own: session checkpoints, and this hash chain, linked across a project's sessions.
- **`PolicyCheck`** would add an entry for every allowed decision. fuseraft records the decisions that block something (`ToolCallBlocked`, `PolicyViolation`); an entry per allowed call would multiply the log's size without making it any harder to tamper with.

Each turn's reasoning block is folded into the same chain: the reasoning text is SHA-256-hashed and only the first 16 hex characters of that hash are recorded, as a `ReasoningEmitted:<hash>` entry. This ties reasoning to the tamper-evident record without ever putting the raw reasoning text in the audit log.

Each entry is written to disk as it's appended, as one JSON object per line, to `audit-chain.jsonl` next to the session's `events.jsonl` (i.e. `~/.fuseraft/sessions/{project_slug}/{session_id}/audit-chain.jsonl`; if `Events` isn't configured for the run, it falls back to `~/.fuseraft/logs/{project_slug}/audit-chain.jsonl`). Fields are snake_case to match every other JSONL log fuseraft writes: `seq`, `timestamp`, `agent_id`, `action`, `decision`, `previous_hash`, `hash`. Audit writes are best-effort — a failure to write never disrupts the session.

**Cross-session linking.** Each session's chain is otherwise self-contained — a fresh `AuditLogger` per run, so `previous_hash` never spans files. To keep a project's audit trail from being N disconnected chains, a brand-new session (never a resumed one — that would re-inject a link into the middle of an existing chain) looks up this project's most recently written prior session and stamps its chain tip into its own first entry, as `agent_id: "system"`, `action: "SessionLinked:prev=<hash>"`. That claim is covered by the entry's own hash like any other field, so it's tamper-evident the same way; it isn't a real `previous_hash` link (the SDK doesn't expose a way to seed one), so confirming it means checking that some sibling session's file genuinely ends with the claimed hash — which is what `--verify` does. This proves the claimed predecessor state really existed in this project's history; it does not independently prove no session was skipped or that ordering wasn't manipulated by whoever controls the filesystem.

`fuseraft log audit` reads the chain back: with no flags it lists entries (filterable by `--session`, `--agent`, `--decision`, `--last`); with `--verify` it independently recomputes every hash, reports whether each file's chain is intact (exiting non-zero if any entry's stored hash, chain link, or sequence number doesn't match what's recomputed), and resolves any cross-session link claim against sibling sessions. `--verbose` output also includes governance events as they fire, for watching the chain build up live.

---

## Circuit breaker

A circuit breaker wraps every agent invocation. If the underlying model API returns 5 consecutive failures, the circuit opens and the session is stopped with an error message rather than continuing to retry.

| Parameter | Value |
|-----------|-------|
| Failure threshold | 5 consecutive failures |
| Reset timeout | 30 seconds |
| Half-open probe calls | 1 |

When the circuit is open, the session is stopped and the checkpoint is saved so it can be resumed once the API is healthy again.

---

## SLO tracking

The governance kernel tracks a `policy-compliance` SLO: the fraction of routing validator checks that pass within the session. Target: 95%.

Burn-rate alerts fire when compliance degrades faster than the budget allows:

| Alert | Burn rate | Window |
|-------|-----------|--------|
| Warning | 2× | 1 hour |
| Critical | 5× | 10 minutes |

SLO events appear in the governance audit log. They do not currently surface in the terminal output but are visible in `--verbose` mode.

---

## Rate limiting

A failure counter tracks bad turns per agent: a handoff whose gates failed. Failures are classified by kind and escalate per `advanced.failureHandling.<Kind>.threshold` (default 3, or 2 for conflicting evidence); a turn that ends without any handoff gets a reminder rather than counting here (see [Gates — When an agent gets stuck](validators.md#when-an-agent-gets-stuck)). When the threshold is reached, `ValidatorStuckException` is thrown and the session stops with a descriptive error. The checkpoint is saved so the session can be resumed after diagnosing the issue.

`GovernanceKernel`'s rate limiter enforces the same threshold via a 10-minute rolling window alongside the consecutive-turn count: if that many failures accumulate within the window, escalation fires immediately rather than waiting for the consecutive-turn count to catch up.

This prevents infinite correction loops where an agent keeps re-attempting a blocked handoff without making progress.

---

## DID identity

Each agent is assigned a [Decentralized Identifier](https://www.w3.org/TR/did-core/) at session start in the form `did:fuseraft:<agentName>:<sessionId>`. DIDs are used as the `agentId` field in all audit log entries so events from different sessions can be distinguished even when the same agent name is reused.

DIDs are regenerated fresh for each `StreamAsync` call (each session). They are not persisted.

---

## Policy files

YAML policy files extend or override the default governance rules. When a file exists at `policies/default.yaml` in the same directory as the orchestration config, it is loaded automatically.

```
.fuseraft/config/
  orchestration.yaml
  policies/
    default.yaml
```

Policy files are optional. If no file exists, the kernel uses built-in defaults (all features enabled, thresholds as documented above). Refer to the Agent Governance Toolkit documentation for the policy YAML schema.

---

## Organization policy

The policy files above sit next to a project's config, so the project controls them. An **organization policy** is one a project doesn't hold: platform engineering puts it on each machine (or in the image a server runs), and every project there follows it. Bots and team files can tighten it, never loosen it. Added in v1.55.0.

fuseraft reads it from `FUSERAFT_POLICY` when that's set, or else from `/etc/fuseraft/policy.yaml` (Linux and macOS) or `%ProgramData%\fuseraft\policy.yaml` (Windows):

```yaml
version: 1
bots:
  deny: ["shell: git push --force", "shell: terraform destroy", "path: .github/workflows/**"]
  ask: ["shell: gh release"]
  approvers:
    "shell: gh release": [owner]
  allowAnyShell: false
  budget:
    maxTokensPerDay: 50_000_000
    maxParallel: 4
teams:
  endRequires: [commandSucceeded, reviewApproved]
```

| Field | What it does |
|-------|--------------|
| `bots.deny` | Calls refused for every bot, whatever its `allow` says. Rules are written as in a bot file. |
| `bots.ask` | Calls a person approves every time, for every bot. They're checked before a bot's own ask rules. |
| `bots.approvers` | Who may approve each `bots.ask` rule. It wins over a bot's own approvers for the same call, so a bot can't hand that class of change to anyone. |
| `bots.allowAnyShell` | `false`: a bot's bare `shell` allow rule allows nothing, so shell commands are allowed only by prefix (`"shell: dotnet test"`). |
| `bots.budget` | Ceilings: `maxWakesPerDay`, `maxMinutes`, `maxTokens`, `maxTokensPerDay`, `maxTeamMinutes`, `maxParallel`. A bot's own budget can be lower. Lowering a ceiling doesn't turn enabled bots off. |
| `teams.endRequires` | Gates every handoff to `end` in every team file must check, by gate name. A team that leaves one out doesn't load. It can add more. |

The file is read strictly: an unknown field or a rule that doesn't parse is an error. A policy that doesn't load stops what it governs. Bots don't wake, their calls are refused, and team files don't load, until it's fixed. They don't run without it.

`fuseraft policy` shows the policy in force and lists the project's team files that break it (`--json` for tools). fuseraft-web shows it on the Work page.

A person with administrator rights on a machine can change its policy. The policy keeps projects and the bots in them inside the line, not the machine's owner.

---

## Relationship to the sandbox

The governance rings extend the filesystem sandbox: the sandbox controls *which paths* an agent may access; the ring controls *what operations* the agent may perform within those paths. Both checks must pass for a tool call to proceed.

See [Security & Sandbox](security.md) for path-level containment details.
