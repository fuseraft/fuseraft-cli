---
title: "Context Management"
description: "Context is the most important resource in a long-running agent session. Every token an agent sees costs money and time; everything it misses is a potential hallucination or regression. fuseraft…"
---

Context is the most important resource in a long-running agent session. Every token an agent
sees costs money and time; everything it misses is a potential hallucination or regression.
fuseraft manages context through a unified assembly pipeline that fires every agent turn, plus
several independent layers that augment it:

```
Session start
  └─ Auto-injection              → runtime environment + .gitignore (always on, no config)
  └─ Layer 1: Context Store      → files imported before the session

Each agent turn — ContextAssemblyPipeline (always on)
  └─ Intent analysis             → keywords, PascalCase symbols, failure patterns extracted from task
  └─ Memory block                → per-agent memories ranked by relevance (not alphabetical)
  └─ Context window filter       → per-agent history slice (ContextWindow config)
  └─ Session context injection   → session summary prepended (if present)
  └─ Artifact offloading         → tool results > 40k chars stored to disk; stub replaces inline (always on)
  └─ Task Reminder               → task repeated at recency end when context > 2 000 chars (primacy+recency sandwich)

History too long
  └─ Compaction                  → replace old turns with a summary + tool-call trace
  └─ Context Budget              → token-based compaction trigger per agent

After each run
  └─ Visualization               → HTML chart of cumulative input tokens per agent
```

The pipeline is the single entry point for every agent invocation across all orchestrator
types — every turn of `AgentOrchestrator` (sequential, parallel and fan-out branches, verifier)
calls `AssembleAsync` identically. Nothing reaches an agent that the team file doesn't
account for: its instructions, its memory, and the history its `sees:` setting gives it.

---

## Automatic runtime injection

Before any configurable layer runs, fuseraft injects two blocks into every agent's system prompt automatically — no configuration required.

**Runtime environment** — OS, CPU architecture, shell, working directory, and current date/time:

```
## Runtime Environment
OS: Linux
Architecture: x64
Shell: /usr/bin/bash
Working directory: /home/dev/my-project
Date/time: 2026-05-27 10:30:00 -05:00 (America/Chicago)
```

This prevents agents from spending tool calls probing for environment details they can read directly from their instructions.

**`.gitignore`** — the project's `.gitignore` (capped at 100 lines) is read from the session working directory and injected so agents know which paths to avoid writing to without discovering the file via tool calls. Omitted silently when no `.gitignore` is present.

---

## Layer 1: Context Store

The context store pre-loads static reference files into `.fuseraft/context/` before a session
starts. Every agent sees a compact index block at the top of its system prompt listing what is
available, and can access the full content with `read_file`.

```yaml
# No config required — populated by CLI before running:
#   fuseraft context add ~/docs/schema.sql --name db-schema
#   fuseraft context add ~/specs/          --name specs
#   fuseraft context add ~/docs/design.pdf --name design   # text extracted automatically
```

**When to use:** Database schemas, API specs, architecture docs, slide decks, spreadsheets,
task briefs — anything too large to paste into the task argument but that agents should know
exists from turn one.

**Binary documents:** When you import a `.pdf`, `.docx`, `.pptx`, or `.xlsx` file, fuseraft
extracts the plain text at import time and stores a `.txt` file instead. Agents access it
via `read_file` with no extra plugin. For documents found *during* a session — or when you
need individual Excel sheets — use the [`Document` plugin](plugins.md#document) directly.

See [Context Store](context-store.md) for the full CLI reference.

---

## Layer 2: Persistent Memory (pipeline-injected)

Every agent's persistent memory store is loaded and ranked by relevance before each turn.
Memories survive between sessions — they accumulate over time, giving agents a working
knowledge of the project.

The memory block is automatically injected into the agent's system prompt by the pipeline.
No per-agent config is required.

```
## MEMORY: facts recalled from prior sessions
[feedback] preferred-test-runner: Use `go test -race ./...` for all test runs.
  Always pass -race; CI rejects runs without it.
[project] auth-middleware: The auth middleware was rewritten in v2.3 — do not touch the legacy layer.
```

**Ranking:** Memories are ranked by relevance to the current task. Each term extracted from the
task (keywords, PascalCase symbols, failure patterns) adds 2 to an entry's score when it appears in
the entry's name or description, or 1 when it appears only in the body. Type priority (`feedback` 4,
`project` 3, `user` 2, `reference` 1) is added to the score, so with no overlap the order is
`feedback` > `project` > `user` > `reference`, then by name. The prompt block is capped at 8,000
characters: once the budget runs short, lower-ranked entries are cut to their one-line header, and
after it is exhausted the rest are silently dropped.

The REPL builds its memory block once at session start, before there is a task, so it orders by
type priority alone.

**Storage locations:**

| Context | Path |
|---|---|
| REPL sessions | `~/.fuseraft/memory/repl/` |
| Team agents | `~/.fuseraft/memory/agents/{AgentName}/` |

**Memory scoping:** In a project directory that has `.fuseraft/`, only memories saved in that
directory are loaded. Directories without `.fuseraft/` fall back to all global memories.

**REPL:** Memories are always loaded in the REPL. New ones are extracted on `/memory save`, or
automatically at the end of each session with `memory.autoSave` on, and are scoped to the working directory via
`~/.fuseraft/sessions/{project_slug}/{session_id}/memory_refs.json`. Use `/memory` commands to inspect or delete them.

See [Configuration — Memory](configuration.md#pluggable-memory-provider) for the full field reference.

---

## Layer 2b: Memory provider (per-turn)

The `memory:` top-level config key activates a live provider that runs pre- and post-turn hooks around every agent turn. The provider can persist the accumulated history after each turn and supply additional context from external sources.

```yaml
memory:
  provider: local    # or "webhook"
```

Two built-in providers are available:

- **`local`** — refreshes the file-backed memory store every turn and ranks it by relevance to the task (see [Layer 2](#layer-2-persistent-memory-pipeline-injected)). Useful when another process is writing new memories during the session.
- **`webhook`** — delegates load and save to an HTTP endpoint you control (vector store, knowledge graph, managed memory service). It is sent only the agent name, so any ranking is up to your endpoint.

A custom `IMemoryProvider` wired in code can receive the task terms by implementing the `LoadAsync(agentName, relevanceTerms, ct)` overload; providers that don't inherit a default that ignores them.

See [Configuration — Pluggable memory provider](configuration.md#pluggable-memory-provider) for the full reference.

---

## Layer 3: `contextWindow` (per-agent history filter)

An agent with `sees: conversation` or `fork` receives the accumulated conversation, including
tool-call frames and tool-result messages from all prior turns. In a long multi-agent session
this can reach hundreds of thousands of tokens — most of it irrelevant to late-stage agents.
(Agents on the default `sees: handoff` never replay the conversation; see Layer 3a.)

`contextWindow` lets each such agent declare a lighter view. The shared history is never mutated;
only the slice passed to that agent's turn is affected.

### Filters and their order

Filters are applied in this order every turn:

1. **TextOnly / ExcludeAgents** — strip tool noise or specific agents' output
2. **MaxTurnAge** — keep only messages from the last N agent turns (semantic cut)
3. **MaxTailMessages** — hard cap: keep only the last N messages (raw count)

```yaml
agents:
  Reviewer:
    sees: conversation
    advanced:
      contextWindow:
        textOnly: true          # strip all tool-call frames and tool results
        excludeAgents:          # also strip all output from these agents
          - Tester
        maxTurnAge: 5           # only keep messages from the last 5 assistant turns
        maxTailMessages: 40     # hard cap after the above filters
        maxToolResultChars: 8000  # truncate individual tool results in replayed history
        toolResultCharOverrides:  # raise the cap for specific tools
          search_content: 20000
          grep_file: 20000
        maxReplayChars: 4000    # truncate verbose assistant messages in replayed history
```

### TextOnly

Strips all tool-call frames (assistant messages containing only a function-call request) and
all tool-result messages from the history slice. Text-bearing assistant messages and all user
messages are kept.

**This is the primary lever for context reduction.** A Reviewer that independently re-reads
files and re-runs commands gains nothing from seeing the hundreds of tool results produced by
the Developer — stripping them can reduce input tokens by 90%+ in typical sessions.

When `excludeAgents` is set, tool-result messages are stripped automatically even when
`textOnly` is false. Tool results are not attributed to a specific agent; leaving them without
their corresponding call frames produces a malformed context with orphaned result IDs.

### ExcludeAgents

Names of agents whose messages should be excluded entirely — both text-bearing replies and
tool-call frames.

### MaxTurnAge

Keeps only messages from the last N *agent turns*, where each turn ends with an assistant
reply. Unlike `maxTailMessages` (a raw message count), `maxTurnAge` is semantic: it counts
backward from the end of history and discards everything before the cut-point.

Use this to discard early-session context from phases or agents no longer relevant to the
current work — without needing to know the exact message count.

### MaxTailMessages

Hard cap applied after the other filters. When the filtered list still exceeds this count,
the oldest messages are dropped.

### Replay truncation (`maxReplayChars`)

Agents sometimes produce verbose stream-of-consciousness output (3–5k tokens). When that text
is replayed verbatim in every subsequent turn, compaction summaries grow each cycle and input
tokens balloon. fuseraft truncates verbose non-summary assistant messages to 2,000 characters
by default when replaying them; set `maxReplayChars` to override this cap per agent.
Compaction summaries are never truncated regardless of this setting.

```yaml
agents:
  Developer:
    sees: conversation
    advanced:
      contextWindow:
        maxReplayChars: 4000   # truncate replayed assistant messages to 4 000 chars
```

Default: `0` (uses the global 2,000-character fallback).

### Tool-result truncation (`maxToolResultChars`)

A large tool result — for example, a `read_file` on a 200 KB source file — is replayed
verbatim into every subsequent agent turn, compounding context growth each cycle. Set
`maxToolResultChars` to truncate `FunctionResultContent` strings in the replayed history
slice. A suffix noting the omitted character count is appended so agents know the result
was cut.

Unlike `textOnly` (which drops tool messages entirely), this keeps the result visible
but bounded:

```yaml
agents:
  Developer:
    sees: conversation
    advanced:
      contextWindow:
        maxToolResultChars: 8000   # truncate tool results in replayed history to 8 000 chars
        toolResultCharOverrides:   # per-tool overrides (search tools can afford a higher cap)
          search_content: 20000
          grep_file: 20000
```

Default: `0` (no truncation). `toolResultCharOverrides` is only meaningful when `maxToolResultChars` is also set; a value of `0` in the overrides map disables truncation for that specific tool entirely.

**Consumed-read optimisation:** fuseraft distinguishes between `read_file` results that
the agent has already acted on and those that are still load-bearing:

- **Consumed read** — a `write_file` or `patch_file` to the same path appears later in
  the history. The content is stale (the file has since been rewritten). These are capped
  at 500 characters regardless of `maxToolResultChars`, with a stub noting that the file
  was subsequently modified and can be re-read if needed.
- **Unconsumed read** — no downstream write to the same path exists. The model may still
  need this content to plan its next action, so it is left at the full `maxToolResultChars`
  limit.
- **All other tool results** (shell output, grep results, etc.) are truncated uniformly
  at `maxToolResultChars`.

This means a file that was read and then immediately patched stops consuming context across
all subsequent turns, while a file that was read but not yet written remains fully visible.

---

## Handoffs (what moves between agents)

In a `steps` flow, two things travel with every handoff:

- **The handoff directive.** The `goal`, `background` and `constraints` the agent passes to `handoff` become the next agent's task. An agent with `sees: handoff` (the default) gets this instead of the conversation. The directive is saved with the session, so the next agent gets it after a resume or a compaction too.
- **Artifacts.** Each artifact the receiving agent lists in `reads` is included in its context whenever the file exists.

For anything else an agent should start with, add sources to its `advanced.context` (Layer 3a):

```yaml
agents:
  Tester:
    reads: [brief]
    advanced:
      context:
        - source: session_context
        - source: changes_recent:5
```

---

## Layer 3a: Context spec (artifact-first assembly)

An agent with `sees: handoff` (the default) has its context assembled from disk artifacts instead of the shared transcript: the task or handoff directive, its `reads` artifacts, its own last few turns, any correction addressed to it, and any extra sources in `advanced.context`. No Planner analysis, no Developer tool traces, nothing from other agents.

> **Recommended for judgment-independent roles.** When every agent shares the same growing
> transcript (Layer 3), a downstream agent can't distinguish a verified fact from an earlier
> agent's unverified claim — the conversation itself becomes evidence, and claims compound
> into hallucinations several turns later. Artifact-first assembly is the fix: an agent's
> information diet is exactly what was deliberately packaged for it (artifacts, the change
> log, the evidence graph) instead of replayed chat. That's why `sees: handoff` is the default;
> reserve `sees: conversation` for agents that genuinely need the discussion.
>
> **Exception:** an agent whose job is specifically to catch a mismatch between what other
> agents *claimed* and what the change log / execution state actually shows (e.g. an
> evidence-auditor `verifier` that cross-checks "claimed success without evidence" patterns)
> needs to see the claims to audit them — isolating it would remove the very signal it exists
> to check. Give such an agent `sees: fork`, as the `swe` template's Verifier does.
>
> A declared source resolving to no content is itself a signal worth watching, not just a
> silent gap — see `empty_sources` in the [`context_assembly` event payload](configuration.md#what-every-run-records).

```yaml
agents:
  Tester:
    advanced:
      context:
        - source: session_context
        - source: changes_recent:5        # last 5 change-log entries
        - source: brief_field:test_targets
        - source: brief_field:build_command
        - source: own_history:4           # agent's own last 4 turns, text-only, char-bounded
```

**`ContextSource` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `source` | string | — | Required. One of: `session_context`, `changes_recent[:N]`, `brief_field:FIELD`, `file:PATH`, `own_history[:N]` |
| `maxChars` | int | 4000 (artifacts) / 8000 (own_history) | Per-source character cap |
| `label` | string | derived from source type | Section header override |

**`own_history` semantics:** text-only (tool-call frames and tool results stripped), char-bounded to `maxChars`, oldest turns dropped first if the cap is reached. If the last surviving turn is still over the cap, it is truncated at the cap boundary.

**Architectural shift:**

| Mode | What the agent receives |
|------|------------------------|
| `sees: conversation` / `fork` | `filtered_history` (via `contextWindow`) |
| `sees: handoff` (default) | task or handoff directive + `own_history` + `reads` artifacts + `advanced.context` sources |

Token cost with `sees: handoff` is O(relevant artifacts + own recent work) rather than O(session length).

**`contextWindow` interaction:** `contextWindow` only applies to agents that see the conversation. Shared history is still written after each turn so routing and termination strategies work normally; only what the model receives changes.

---

## Layer 4: Compaction

When conversation history grows long enough to approach a model's context window, compaction
fires. It replaces the oldest turns with a single context message that agents treat as
background, then resumes from the retained tail.

### Trigger

```yaml
advanced:
  compaction:
    triggerTurnCount: 50   # fire when assistant-turn count reaches this
    keepRecentTurns: 10    # keep this many turns verbatim; compact the rest
```

Compaction fires in three situations:
- Before a session stream starts, when resuming a checkpoint already over the threshold.
- Mid-session, after each checkpoint save, once the live history crosses the threshold.
- On demand, when an agent calls `compact_conversation` via the [`Compaction` plugin](plugins.md#compaction).

`triggerTurnCount` must be greater than `keepRecentTurns`.

### Modes

| Mode | How context is reconstructed | LLM call? | Requirements |
|---|---|---|---|
| `llm` | LLM summarizes the compacted turns | Yes | A model |
| `intent` | Deterministic `✓`/`✗`/`⧖` per tool call from `intents.json` | No | — |
| `lossless` | Evidence graph + gate status + current step | No | A `steps` flow |
| `hybrid` | Lossless reconstruction prepended before the LLM summary | Yes | A `steps` flow |
| `window` | Oldest user+assistant pairs dropped until within `tokenBudget` | No | — |

**`intent` is a good default.** It works with any flow and produces a deterministic record
of every tool call:

```
[INTENT-DERIVED RECONSTRUCTION — covers turns 1–20]

OPERATIONS (chronological):
  ✓ write_file → "src/api/users.go" (turn 3, Developer)
  ✗ patch_file → "src/api/auth.go" — oldText not found… (turn 4, Developer)
  ✓ shell_run → "go test ./..." (turn 5, Tester)

RESUMPTION NOTE: History compacted from intent log — deterministic ground truth.
Do not re-execute operations marked ✓ (applied).
Operations marked ✗ (failed) should be retried if the task requires them.
```

**`lossless` is the recommended mode** for `steps` flows.
Instead of summarizing the conversation, it reads disk state directly — the current step,
gate pass/fail, evidence items — and injects it as ground truth. No hallucination is
possible because no LLM generates the summary.

**`window` mode** trades context continuity for simplicity. No summary is injected; the oldest
turns are silently dropped. Useful for exploratory sessions where older context genuinely
doesn't matter, or when you want no compaction LLM cost at all.

### Pinned summaries

Prior compaction summaries (`IsCompactionSummary`) are pinned and never dropped by `window`
mode. This preserves the head of the conversation — each compaction cycle adds a new summary
at the front while the window trims from behind it.

### Compaction model

By default, `llm` and `hybrid` modes use the first agent's model to generate the summary.
Override with `compaction.model` (an alias or a model map) to use a cheaper model for compaction:

```yaml
advanced:
  compaction:
    triggerTurnCount: 50
    keepRecentTurns: 10
    mode: hybrid
    model: gpt-6-luna
```

### Enriching summaries

Several structured context blocks are automatically prepended before the LLM summary text.
When all are enabled, they appear in this order: brief snapshot, symbol graph, objectives,
reasoning excerpts, exploration history.

**`[BRIEF SNAPSHOT]`** — always prepended when the team has a brief artifact and the
brief file exists. Embeds the brief's `goal`, `files_to_change`, `verify_command`, and
`execution_checklist` directly in every compaction summary. With the brief content in the
summary, agents resuming after compaction do not need to re-read `brief.json` — the resumption
note's step (1) becomes a no-op. No configuration flag: the block is present whenever
the brief file exists.

**`includeReasoning`** (default `true`) — prepends a `[REASONING EXCERPTS]` block containing
the model's thinking for each compacted turn (truncated to ~500 tokens per turn). Useful when
the *why* behind prior decisions matters as much as the *what*. Reasoning excerpts are read
from the run's event log; when it contains no reasoning events the block is omitted silently.

**`includeSymbolGraph`** (default `true`) — prepends a `[SYMBOL DEPENDENCY GRAPH]` block
listing every `SymbolDefinition` and `SymbolReference` node in the evidence store for files
written during the session. Gives agents an explicit map of what symbols were in scope during
the compacted turns. When no symbol nodes exist the block is omitted silently.

**`includeExploration`** (default `true`) — prepends an `[EXPLORATION HISTORY]` block listing
files read, files grepped, and shell searches performed before compaction. When the session
events log has no reads yet (e.g. on the first compaction), the block falls back to
`read_cache.json` (written synchronously on every `read_file` call) so the history is never
empty due to event-log timing. Omitted silently when both sources are empty.

```yaml
advanced:
  compaction:
    triggerTurnCount: 40
    keepRecentTurns: 8
    mode: hybrid
    includeReasoning: true    # default; set to false to suppress
    includeSymbolGraph: true  # default; set to false to suppress
    includeExploration: true  # default; set to false to suppress
```

**Conditional resumption note** — the `RESUMPTION NOTE` appended to every compaction summary
instructs agents to re-read `brief.json` only when the brief's `goal` and `files_to_change`
are not already visible in the summary. When the `[BRIEF SNAPSHOT]` block is present, agents
skip the re-read automatically.

### History pre-pruning

Before passing conversation history to the LLM summarizer, fuseraft truncates any single
message whose content exceeds `maxCharsPerHistoryMessage` (default 8 000 characters, ≈2 000
tokens). Long messages receive a `[TRUNCATED — N chars total]` suffix, and any tool calls
recorded for that turn are appended as a compact one-line list so the summarizer still knows
what operations were attempted.

This prevents a single verbose agent turn — a large shell output or a file read embedded in the
reply — from dominating the summary prompt and inflating LLM cost.

### Summarizing from the cached conversation

When the agent that ran last sees the whole conversation (`sees: conversation` or `fork`, with no
`contextWindow` filter), its last request already holds the history, and the provider has just
cached it. If that agent's model is the compaction model and the provider reported serving part of
that request from its cache, the summary call is that request again, with the summary prompt after
it: the same client, the same tools (as declarations only, so none can run) and the same
`tool_choice` (a forced tool call is relaxed so the model can answer in text). The provider then
reads the conversation from its cache and bills only the prompt in full. In `summaryTemplate`,
`{{$history}}` becomes a pointer to the conversation above.

Otherwise (a `handoff` agent ran last, the models differ, or the provider isn't caching), the
history is pre-pruned as above and summarized as text: a full-price copy of a capped history costs
less than an uncached copy of the whole conversation. The same happens if the cached call fails or
comes back empty, or if the run sat idle longer than the model's cache lifetime since that request.
The REPL's `/compact` and auto-compaction work the same way (see
[Compacting a session](cli-reference.md#fuseraft-repl)).

```yaml
advanced:
  compaction:
    triggerTurnCount: 50
    keepRecentTurns: 10
    maxCharsPerHistoryMessage: 4000   # stricter; ~1 000 tokens per message max
```

Set to `0` to disable truncation and restore the previous behaviour (full content verbatim).

### Anti-thrash protection

If repeated compactions save very little — for example, a conversation that is near the trigger
threshold but whose LLM summary is nearly as long as the history it replaced — fuseraft
suppresses further compaction until the history grows meaningfully.

The guard tracks the savings ratio of the last `antiThrashWindow` compactions (default 10). If
every entry in that window is below `antiThrashMinSavingsRatio` (default 10%), `ShouldCompact`
returns `false`. The guard resets automatically as new turns extend the conversation past the
trigger again.

```yaml
advanced:
  compaction:
    triggerTurnCount: 20
    keepRecentTurns: 5
    antiThrashMinSavingsRatio: 0.15   # suppress if saving less than 15% (default: 0.10)
    antiThrashWindow: 4               # look at last 4 compactions (default: 10)
```

Set either field to `0` to disable the guard entirely.

### Failure resilience

When the LLM summary call fails (network error, rate limit, model timeout), fuseraft injects a
`[COMPACTION FAILED]` marker message that tells agents the history for that range could not be
preserved, and instructs them to read disk state directly rather than relying on memory. The
session then continues from the retained tail.

For `hybrid` mode specifically, if the LLM call fails the session falls back to the lossless
reconstruction alone — still useful, just without the narrative summary layer.

If compaction itself fails for any other reason (infrastructure error, serialization failure),
the session terminates gracefully with a crash dump written to `~/.fuseraft/crashdumps/` and a
resume hint printed to the terminal. The checkpoint saved before compaction began is intact and
can be resumed.

### Change log grounding

The `llm` and `hybrid` compactors read the run's `changes.json` at compaction time and inject it into the summary prompt as
authoritative ground truth. Agent success claims are overridden by what `changes.json` actually
records — exit codes and file writes are facts; assistant self-reports are not.

### Cost accounting

The summary message's cumulative cost includes all the turns it replaced. Budget tracking
remains exact across compaction boundaries. `intent`, `lossless`, and `window` modes incur
no LLM cost at compaction time.

---

## Layer 5: Context Budget (per-agent token trigger)

While Layer 4 Compaction fires on *turn count*, the Context Budget fires on *cumulative input tokens* — a more direct measure of context pressure. Each agent's input token consumption is tracked independently across turns, and two thresholds can be configured:

```yaml
advanced:
  contextBudget:
    warnAt: 80000      # warn when any agent exceeds this
    cutoverAt: 120000  # compact when any agent exceeds this
```

**Why input tokens?** Turn count is a coarse proxy — a single tool-heavy turn can consume as many tokens as ten brief turns. Tracking cumulative input tokens catches context rot directly, regardless of turn count.

**Warn phase (`warnAt`):** when a single agent's cumulative input tokens since the last compaction reach `warnAt`, a yellow warning is printed to the console and a `context_budget_warn` event is emitted. This is a signal that compaction is coming soon. The warning fires at most once per agent per compaction cycle so it doesn't spam.

**Cutover phase (`cutoverAt`):** when a single agent's cumulative input tokens reach `cutoverAt`, compaction triggers immediately (same as if turn-count compaction had fired). The per-agent counters reset after compaction, so the next context window starts with a fresh budget — allowing the session to run indefinitely.

**Relationship to turn-count compaction:** both triggers are active simultaneously. Whichever fires first wins. If turn-count compaction fires, the context budget counters reset too. The two mechanisms complement each other: turn count protects against verbose-but-sparse sessions; token budget protects against dense, token-heavy turns.

**Requires `advanced.compaction`:** `cutoverAt` cannot fire without a configured compactor. `fuseraft validate` reports an error if `cutoverAt > 0` without an `advanced.compaction` section.

See [Configuration — Context budget](configuration.md#context-budget) for the full field reference.

---

## In-turn tool-result sliding window

Compaction and Context Budget operate across turns. The in-turn sliding window operates
*within* a single agent turn — before each inner LLM call in the tool-calling loop.

Without a cap, N sequential tool calls cost O(N²) cumulative tokens across the turn because
each iteration resends all prior tool results. The sliding window keeps this cost at O(window)
by replacing every tool result older than the last `maxInTurnToolPairs` with a compact
placeholder when a request is trimmed:

```yaml
agents:
  Developer:
    advanced:
      maxInTurnToolPairs: 12   # keep only the last 12 tool call/result pairs in full
```

**Append-only between trims:** each request resends exactly what the previous request in
the same conversation sent, plus the messages added since. Nothing earlier in the request is
rewritten, so a provider's prompt cache can serve all of it. This matters most on providers
that serve nothing from cache once any earlier message changes (Grok on Bedrock is one of these).

**Trimmed in one step, well below the budget:** once a request passes its in-turn budget
(the agent's `maxInTurnContextTokens`, or its context budget), fuseraft trims it once. That
single trim does three things. It drops superseded pairs (see below), applies the sliding
window, and replaces the oldest remaining results with placeholders, down to 60% of the budget.
That one trim is one cache miss. Requests then grow, append-only and cached, back toward the
budget before the next trim. If the request can't get under the budget (one message is bigger
than it, say), it isn't trimmed again until it has grown by another 40% of the budget, so it
doesn't miss the cache on every round.

**`maxInTurnToolPairs` vs. `maxInTurnContextTokens`:**

| Field | When it fires | Guarantee |
|-------|--------------|-----------|
| `maxInTurnToolPairs` | At each trim | At most N whole tool rounds after a trim |
| `maxInTurnContextTokens` | Sets the budget that triggers a trim | The request is cut to 60% of it |

Use `maxInTurnToolPairs` when you want a hard bound regardless of result sizes. Use
`maxInTurnContextTokens` when result sizes vary and you want to preserve more context for
turns with small results. Both can be set simultaneously; a trim applies the sliding window first.

**Replaced results:** replaced pairs become `[result omitted — sliding window]`. The
`CallId` on each `FunctionResultContent` is preserved so the conversation structure stays
valid for strict providers. The agent can re-read a file or re-run a command if it needs
the full content again.

**Recommended values:** 8–16 for high-volume action agents (Developer, Tester, Operator).

### Superseded-pair batching

Independently of the sliding window, fuseraft also drops tool-call/result pairs that a later
call has made redundant: an earlier `write_file`/`patch_file` superseded by a later write to
the same path, an earlier observational read (`read_file`, `grep_file`, `list_files`, `git_status`,
etc.) superseded by a later identical call, and repeated `shell_run` invocations of the same
command (whose earlier results collapse to a one-line outcome).

These pairs are dropped only as part of a trim. Below the budget they stay in the request
as they were sent, so the request's prefix stays cached.

---

### Token-budget-based tool-result window (`maxToolResultTokens` / `inTurnToolWindow`)

A complementary mechanism in `contextBudget` applies a token-budget cap across all tool results in the context slice sent to the model on any single invocation — not just per agent-config:

```yaml
advanced:
  contextBudget:
    maxToolResultTokens: 80000   # evict oldest tool results once total exceeds this
    inTurnToolWindow:    20      # always retain at least the last 20 results verbatim
```

When the cumulative estimated token cost of all tool-result messages in the context slice exceeds `maxToolResultTokens`, the oldest results beyond the last `inTurnToolWindow` are replaced with enriched tombstones that include the tool name, a key argument label, and up to 300 characters of the original content as a preview:

```
[tool result — evicted: read_file(src/LargeService.cs). Preview: "using System;…". Re-read with targeted ranges if needed.]
```

When evictions occur, a `[Context Manifest]` message is also appended at the end of the context slice listing active tool results still in context alongside the superseded (evicted) ones, so the agent knows which reads are still available and which must be re-issued with targeted ranges.

**Evictions stick, so the cache holds.** Each agent's evictions are remembered across its turns: a result evicted once is sent as the same tombstone from then on, and an eviction goes down to 60% of `maxToolResultTokens`, not just under it. The agent's next few turns then grow its request without evicting again, so they reuse its cached prefix; only the turn that evicts a new batch misses the cache. The manifest is sent on that turn only.

**Key difference from `maxInTurnToolPairs`:** `maxInTurnToolPairs` is an agent-level count-based cap that engages once a turn crosses the size trigger described above (see [In-turn tool-result sliding window](#in-turn-tool-result-sliding-window)). `maxToolResultTokens` is a session-level token-budget cap applied at the `contextBudget` layer — it only fires when the total tool-result token footprint actually exceeds the threshold, preserving full context for turns with few or small results.

**Audit trail:** the full tool results remain in the shared conversation history and on-disk artifacts. Only the slice passed to the model is trimmed — compaction and session replay are unaffected.

**Recommended values:** set `maxToolResultTokens` to 50–80% of your model's context window and `inTurnToolWindow` to 15–25 for action agents that call many tools per turn.

---

## Tool-result artifact offloading

When a tool returns a result too large to keep in context (see **Threshold** below; 40,000 characters, about 10k tokens, on most models), fuseraft offloads the full content to disk and replaces the inline result with a compact reference stub before it enters the conversation history.

**Why this matters:** a large result injected once is replayed on every subsequent agent turn. In a long session with many tool calls, that compounds quadratically. Offloading prevents the payload from ever landing in history — the stub is what all future turns replay, not the raw content.

**What the agent sees instead of the full result:**

```
[result offloaded — 52,000 chars stored to artifact store]
Tool: read_file | path=src/LargeService.cs
Artifact: a3f9c20b1d7e
Full result: /home/you/.fuseraft/sessions/my-project/1a2b3c4d/tool-results/a3f9c20b1d7e.txt
Outline: 1,412 lines
First lines:
  1: using System;
  …
Last lines:
  1412: }
Errors and warnings (2 lines):
  873: // TODO: this throws an exception when the cache is empty
  …
Read sections of that file with read_file (startLine/maxLines), or search it with grep_file, rather than running the tool again.
```

The stub is actionable: it tells the agent what happened, which tool produced the result, where the full result is, and what's in it, so it can read or search just the part it needs without pulling the whole payload back into context. The outline (at most about 1,500 characters) depends on the content: the line count; the first and last lines; up to ten error and warning lines with their line numbers; for search results, the number of matches in each file; for JSON, the top-level keys or the array's length and item keys.

**Searches that hit their limit.** `search_content`, `search_callers` and `search_symbol` show at most `maxResults` matches. When more exist, they keep looking (up to 20 times the limit, at most 10,000 matches), save every match they found to the same directory, and say where: `(showing the first 100 of 1,840; all 1,840 are saved at …/tool-results/9c1e….txt — read or grep that file rather than searching again)`. The agent reads the rest from that file instead of searching again with a bigger limit. Without a session directory to save to, they keep the old advice to raise `maxResults`.

**Storage:** the full content is written to `~/.fuseraft/sessions/{project_slug}/{session_id}/tool-results/`, as `{id}.txt` (the text itself, which the stub names) and `{id}.json` (the same content with the tool name and arguments). The file tools may read that directory even when they're sandboxed to the project: in `fuseraft repl` only this session's `tool-results` directory is allowed, in `fuseraft run` all of `~/.fuseraft/`. An MCP server's JSON answer is stored indented, a value per line, so `grep_file` finds one row of a large query result instead of returning the whole answer as one line.

**Coverage:** applies to all tools in both `fuseraft run` sessions and `fuseraft repl` sessions, including MCP servers' tools and servers connected mid-session with `/mcp add`. No configuration is required.

**Threshold:** scales with the model's context window: 8% of the window (in characters, at 4 a token), never more than 40,000 characters and never less than 4,000 (or a quarter of a very small window). A model with a 32K-token window offloads results over about 10,000 characters; any model with a window of 125K tokens or more offloads at 40,000. With `context.policy` set to `fixed` (see [Adaptive context policy](#adaptive-context-policy)) it's 40,000 characters whatever the model. In `fuseraft run` each agent's threshold follows its own model. Results below the threshold are passed through unchanged.

**Relationship to `maxToolResultChars`:** these two mechanisms are complementary and both may be active simultaneously. Artifact offloading fires at production time — large results never enter history. `maxToolResultChars` fires at replay time — medium-sized results already in history are truncated before being sent to the model. Together they form a two-stage defence against context inflation from tool outputs.

---

## Session read cache (cross-turn file deduplication)

Every `fuseraft run` session maintains a per-session read cache keyed by resolved file path, validated by mtime + file size, and persisted to `read_cache.json` in the session directory. Its purpose is to prevent agents from re-injecting full file content into the conversation on every turn.

**How it works:**

When an agent calls `read_file` without `startLine`/`maxLines`:

1. The cache checks whether the file has changed since it was last read or written this session.
2. If unchanged, the tool returns a hint message instead of the full content:
   - **Write-primed entry** (`ReadCount = 0`): the file was written via `write_file` this session and not yet read. The hint says the content is in history via the `write_file` call.
   - **Read-primed entry** (`ReadCount ≥ 1`): the file was previously read this session. The hint says the content is in history from that earlier read, and reports how many times and how long ago.
3. Both hints include the caveat "(unless compacted away)" so agents know to force a re-read with `startLine`/`maxLines` if the turn is post-compaction.
4. The hint is given once. The cache can't see whether compaction has since replaced the earlier content with an `[ELIDED …]` placeholder, so a second `read_file` of the same file right after a hint returns the content. The same applies to the within-turn "already read this turn" hint. A real read re-arms the hint.

**Write priming (`write_file`):**

When `write_file` succeeds, the session cache is primed with `ReadCount: 0` rather than invalidated. This prevents the next cross-turn read of an unchanged written file from re-injecting its full content into context — the agent already has the content from the write call itself.

Within the same turn, the cache hint is suppressed so the agent can immediately read back and verify what it just wrote. The suppression is cleared at the next `BeginTurn()`.

**`patch_file` is not write-primed:** `patch_file` gives the agent a delta, not full content, so the patched file's cache entry is invalidated rather than primed. A subsequent cross-turn `read_file` will read the actual content.

**Bypassing the cache:** pass `startLine` and/or `maxLines` to any `read_file` call to bypass the session cache and force a targeted re-read, or repeat the same `read_file` call after a hint (see step 4). Either is the recovery path after compaction removes earlier file content from context.

**Storage:** the cache is persisted to `read_cache.json` in the session directory and survives compaction. Cache entries record `mtime`, `size`, `reads` (read count), and `last` (last read or write timestamp).

No configuration is required — the session read cache is always active when `fuseraft run` is used.

---

## Files that change under the agent

An agent works from the copy of a file it last read, but the file can change without it: a shell command it ran (`sed`, a formatter, a code generator), the user's editor, or another process. Both `fuseraft repl` and `fuseraft run` keep track of every file the agent has read or written with the file tools (size, timestamp and a hash; the 50 most recent by default), and tell it when one of them changes.

**Where the agent hears about it.** Before and after every tool call, the tracked files are checked, and anything that changed is added to that tool's result:

```
[fuseraft: files you've seen changed while shell_run ran]
1. `src/Foo.cs` changed.
Your copies of these are out of date. Re-read before editing; write_file on them is refused until you do.
```

- A change found **before** a call was made outside fuseraft; one found **after** a call happened while that tool ran, and the notice names the tool.
- In the REPL, files that changed while the agent waited for you (an edit in your editor, say) are reported as a separate message right after yours, before the model answers.

Each change is reported once, by name only (up to 10 files). The notice carries none of the file's content: the agent re-reads what it needs with `read_file`, whose own limits apply, so a file with long lines (JSONL, minified code) can't flood the context.

**Stale rewrites are refused.** `write_file` on a file that changed after the agent last read or wrote it fails with `WRITE BLOCKED`, because content built from its old copy would undo the change. Reading the file again (any range) lifts this. `patch_file` still works, since it only replaces text it finds in the file as it is now.

**In a team run**, a file a tool changed this way counts as written (or deleted) in the [change log](#change-log-grounding), so `filesWritten` and the other gates that read it see a `sed` edit like a `write_file`.

**Network shares.** Every tracked file is looked up before and after each tool call, and on a network share each lookup is a round trip to the server. `fuseraft settings set files.trackedFiles <n>` changes how many files are tracked (default 50, in the REPL and in `fuseraft run`); `0` turns tracking off, along with the change notices and the stale-write refusal.

**What's not covered.** Only files the agent has read or written are tracked, so a file a shell command creates is not reported. A subagent's changes are reported to its parent, on the call that ran the subagent. `/clear`, `/switch` and starting a new task in `fuseraft serve` forget the tracked files.

---

## Adaptive context-trim retry

When a provider call fails due to a context or payload size error — HTTP 413, a Bedrock
thinking-budget mismatch, or an orphaned tool-call pair — fuseraft automatically retries
with progressively reduced tool-result content rather than failing the session outright.

**Retry stages (non-streaming path):**

| Stage | Action |
|-------|--------|
| 1 | Truncate all `FunctionResultContent` to 4,000 chars; consumed `read_file` results capped at 500 chars |
| 2 | Truncate all `FunctionResultContent` to 500 chars; consumed `read_file` results capped at 500 chars |
| 3 | Drop all tool messages entirely (text-only nuclear option) |

The consumed-read cap applies at every stage: a `read_file` result whose file was
subsequently written or patched is always capped at 500 characters because the content is
stale regardless of how aggressive the retry is.

Each stage re-runs the pre-flight budget/payload checks on the trimmed context before
calling the provider, so both fuseraft's own pre-flight throws and provider 400/413
rejections recover automatically.

**Streaming path:** when `maxContextTokens` or `maxPayloadBytes` is configured, fuseraft
proactively pre-trims before streaming begins (streaming cannot retry mid-response). Without
explicit limits, provider errors on the streaming path surface normally.

No configuration is required — the retry logic fires automatically on every classifiable
context error.

---

## Measuring context efficiency

Every layer above trades two costs against each other. Cut too much, and the agent fetches
again what it already had. Keep too much, and every request resends content the agent no
longer uses. On top of both, every rewrite of an earlier message costs the provider's prompt
cache from that point on. fuseraft measures all three, for the REPL and for orchestrated runs,
so you can see which way a session leans.

The meter watches each request as stored and as sent. It never changes a request.

| Figure | Meaning |
|---|---|
| Cache hit rate | Share of prompt tokens the provider served from its cache |
| Resent | Tool-result tokens sent again in later requests: the cost of keeping |
| Resent, never named again | The part of that for results whose file or path no later call or reply mentioned. A heuristic: results without a path argument (a shell command's output, say) aren't scored |
| Kept on disk / read back | Tokens [offloading](#tool-result-artifact-offloading) kept out of context, and what the agent read back from those files |
| Cut | Tool results trimmed from what the model sees: `shortened` (replaced by a placeholder or truncated), `omitted` (in the history but left out of the request), `dropped` (removed from the history by trimming or compaction) |
| Re-fetched | A tool call that brought back the same content as a result that was cut, with the same arguments: the cost of cutting too much. Changed content (the file was edited in between) doesn't count |

Token figures for tool results are estimates (about 4 characters per token, as `/context` uses); prompt and cache
figures are the provider's own.

**Where to see it**

- `/context` in the REPL shows the cache figures and the rest of these for the chat so far, and suggests what to do about them (see [The /context view](#the-context-view)).
- A `context_efficiency` event is written to the session's event log at the end of every
  turn, with the turn's figures and the session's totals. See [Sessions](sessions.md).

**Reading it**

- Many re-fetches: trimming is cutting what the agent still needs. The adaptive policy keeps
  more after each trim when it sees them; you can also `/context pin` what the agent keeps
  coming back to, or give the model a larger context budget.
- A large share resent but never named again: the agent is carrying results it's done with.
  `/context drop` them, or compact sooner.
- A low cache hit rate with many prefix breaks: see `fuseraft log cache` for what changed the
  prefix.

---

## Adaptive context policy

The meter above shows the trade-off; the context policy acts on it. `fuseraft settings set context.policy adaptive` (the default) or `fixed` chooses it, for the REPL and for `fuseraft run`.

| | `adaptive` | `fixed` |
|---|---|---|
| Offload threshold | Scales with the model's window (see [offloading](#tool-result-artifact-offloading)) | 40,000 characters |
| What a trim cuts first | Results nothing named again, then those named longest ago. Results from the last three model calls go last, since the model may not have used them yet | The oldest results |
| How far a trim cuts | Starts at 60% of the budget and moves (below) | 60% of the budget |
| Trim when the cache is cold | Yes (below) | No |

**Trimming by use.** A result counts as used when a later reply or tool call names its file: the path, the file name, or the file's name without its extension (`ContextMeter` for `ContextMeter.cs`). In the REPL the char-budget trim does the cutting. The sliding window of recent tool calls, which collapses whole rounds oldest first and can't tell a result in use from one that isn't, runs only when shortening results can't get the request under its budget on its own (a very long turn whose tool calls alone fill it). In `fuseraft run`, the cross-turn trimmer (`maxToolResultTokens`) evicts by use as well.

**Cold-cache trims and compaction.** A provider keeps a prompt cache warm for a while after the last request that used it: five minutes on Anthropic by default, an hour with its extended cache, and it varies elsewhere. Once a conversation has been idle that long, its next request misses the cache anyway, so a cut that's coming soon costs nothing extra if it's made then:

- In the REPL, when you send a message after the cache has expired and the chat is within 10 points of its auto-compaction threshold (`repl.autoCompactThreshold`, 75% by default), it's compacted before your message goes out. Compacting rewrites the history, so the request after it always misses the cache; done now, that miss is one the cold cache was going to cost anyway. Off when `repl.autoCompact` is off.
- Within a turn, and for `fuseraft run` agents, a request sent after the cache expired that's past 85% of its budget is trimmed then rather than a few requests later.

**Learning how long the cache lasts.** fuseraft starts from five minutes for every model and learns from what the provider reports. When a request whose prefix hasn't changed is sent after a pause, the cached-token count says whether the cache survived it: at least half the prompt served from the cache is a hit, none of it a miss. Two hits after pauses longer than the current figure raise it; two complete misses after shorter pauses (a minute or more) lower it. Newer evidence wins, so a miss sets aside earlier hits at that pause or longer, and one unusual hit or miss doesn't change the figure for every later chat. A prompt under 4,096 tokens (possibly below the provider's minimum for caching), a partial hit, and a retry after an oversized request teach nothing, and neither does a provider that has never reported a cached token, so one that doesn't report caching isn't taken to have a cold cache. What's learned is kept per model in `~/.fuseraft/state/cache-lifetimes.json`, so it carries over to the next chat; delete the file to start over. `/context` shows the figure in use and whether it was learned.

**Adapting.** At the end of each turn the policy moves at most one step on each of two settings, within bounds, and logs a `context_policy` event saying what it changed and why:

- **How far a trim cuts**: a trim cuts down to a low-water mark, which starts at 60% of the budget and stays between 45% and 80%. A re-fetch of an unchanged cut result means the trim cut something still needed, so the mark rises by 5 points and later trims keep more. A turn that trimmed and re-fetched nothing lowers it by 5 points when most of the tool-result tokens resent this chat were for results nobody named again.
- **The offload threshold** (0.5× to 2× its window-scaled value): when the agent has read back more than half of what was offloaded this session, offloading is costing reads, so the threshold rises by a quarter. When offloaded results are never read back, offloading more is free, so it falls by a tenth.

`/clear`, switching chats, and each `fuseraft run` start the policy over.

**Steering it yourself (REPL).**

| Command | Effect |
|---|---|
| `/context pin <path>` | Tool results for paths containing that text are never trimmed from requests (compaction can still summarize them). `/context pin` alone lists the pins |
| `/context unpin <path>` | Removes a pin |
| `/context drop <path>` | The tool results already in the chat for paths containing that text are replaced by a note in every request from now on. The history keeps them (`/save` and `sessions --export` still show them). The next request is served from the cache only up to the first dropped result |

`/context` also lists the chat's largest tool results, with whether each is pinned, dropped, already shortened in requests by trimming, or not named since, and suggests which to drop or pin.

### The /context view

```
  Context  ████████████████████░░┃░░░░░░░  68%  9,964 / 14,500 tokens
           auto-compacts at 75% · ~2 turns to go at +700 a turn
           budget: repl.contextBudget · 4 turns, 19 messages · 61K in / 1.2K out this chat

  Try
    /context drop Big.cs     frees ~10K tokens; nothing has named it since it was read
    /context pin Router.cs   cut and then read again unchanged twice; a pin keeps it in

  In context (estimated)
    system prompt      6.4K   45%  ▪▪▪▪▪▪▪▪▪
    tools (36)         2.2K   16%  ▪▪▪ every request
    ...

  Largest tool results
     ~10K  read_file(src/Big.cs)       not named since
      ~5K  read_file(src/Router.cs)    pinned

  Cache    69% of 35K prompt tokens served from cache over 3 requests · assumed warm for 5 min after the last request
           ~667 tool-result tokens resent, ~667 of them for results never named again
```

- **The bar** marks the auto-compaction threshold (`┃`). The turns-to-go figure divides what's left before it by the chat's average growth per turn.
- **Try** appears only when something is worth doing:
  - `/context drop` for a result of at least 2,000 tokens that nothing has named since and that requests still carry whole, once the chat is 40% full (or the result alone is a tenth of the budget).
  - `/context pin` for a path that was cut and then read again unchanged.
  - `/compact` when auto-compaction is off and the chat is 75% full.
  - `fuseraft log cache` when the cache hit rate is under half and one cause accounts for most misses.
- **Cache** is the share of prompt tokens the provider served from its cache, and how long the cache is taken to stay warm (see [learning how long the cache lasts](#adaptive-context-policy)).

In VS Code and the web app, `/context` shows the same view as Markdown tables.

## Replaying a chat under each policy

`fuseraft context replay <chat-id>` runs a saved REPL chat's requests (everything recorded before each model reply) through the real trimming under each policy, without calling a model, and compares them:

```
$ fuseraft context replay 8af2106f --budget 20000
╭──────────┬──────────┬────────┬───────────┬────────────┬────────────┬────────────╮
│ policy   │ requests │   sent │ cacheable │        cut │     needed │ re-fetched │
├──────────┼──────────┼────────┼───────────┼────────────┼────────────┼────────────┤
│ fixed    │       30 │ 416K   │       93% │ 23 (9.3K)  │ 14 (5.2K)  │      0 (0) │
│ adaptive │       30 │ 417.2K │       93% │ 22 (9.7K)  │  9 (5.4K)  │      0 (0) │
╰──────────┴──────────┴────────┴───────────┴────────────┴────────────┴────────────╯
```

- **sent**: tokens across every request.
- **cacheable**: the share each request shared, message for message, with the one before it: what a warm cache would serve.
- **cut**: tool results trimmed at some point.
- **needed**: cut results whose path a later reply or call in the recording named. Fewer is better.
- **re-fetched**: re-reads in the recording whose earlier copy the policy had cut.

`--budget <tokens>` replays as if the model had a smaller (or larger) window, to see how a chat would fare on a different model. `--json` prints one object per policy. Recordings carry no timing, so replay never trims for a cold cache.

---

## Context window visualization

After every `fuseraft run`, fuseraft automatically writes a Chart.js HTML file that shows
how each agent's cumulative input token count grew turn by turn.

**Files written to `~/.fuseraft/logs/sessions/{project_slug}/{session_id}/`:**

| File | Contents |
|------|----------|
| `ctx_snapshots.jsonl` | Raw per-turn snapshots (one JSON line per turn) |
| `ctx_viz.html` | Self-contained Chart.js visualization |

The path to the HTML file is printed at the end of the run:

```
context: ~/.fuseraft/logs/sessions/home-scs-github-myproject/abc123/ctx_viz.html
```

Open the file in a browser. It requires internet access for the Chart.js CDN.

**What the chart shows:**

- One line per agent — cumulative input tokens on the Y axis, turn number on the X axis.
- **Compaction events** appear as vertical dashed grey lines labelled `⚡ compact`.
- **`warn_at` threshold** appears as a horizontal dashed yellow line (when `contextBudget.warnAt` is set).
- **`cutover_at` threshold** appears as a horizontal dashed red line (when `contextBudget.cutoverAt` is set).
- Hovering a point shows the turn's per-turn input and output token counts alongside the cumulative total.

**Why it's useful:** Visual inspection quickly reveals which agent is consuming the most context, whether compaction is firing at the right threshold, and whether any single turn caused a spike that warrants `textOnly` or `maxTurnAge` tuning on that agent.

---

## How the layers fit together

Here is the full sequence from session start through a long-running session:

```
1. fuseraft run
   ├─ Auto-injection     → runtime environment block + .gitignore (always on)
   └─ Context Store index → injected into every agent's system prompt

2. Each agent turn — ContextAssemblyPipeline
   ├─ Intent analysis    → keywords + PascalCase symbols + failure patterns from task
   ├─ Memory block       → aggregated via MemoryManager (all providers)
   ├─ System prompt      → instructions + memory block (unified)
   ├─ Sees: handoff → task or handoff directive + Reads artifacts + own turns + Advanced.Context sources
   ├─ Sees: conversation / fork → ContextWindow filter over the shared history
   │  ├─ TextOnly / ExcludeAgents strip tool noise
   │  ├─ MaxTurnAge semantic cut
   │  ├─ MaxTailMessages hard cap
   │  ├─ MaxToolResultChars — truncate large tool results in replayed history
   │  └─ SanitizeToolPairs — strip orphaned assistant tool-call frames (strict providers)
   ├─ Session context injection → context_summary.md prepended when present
   ├─ Task Reminder appended when context > 2 000 chars — primacy+recency sandwich reduces lost-in-the-middle drift
   └─ Assembled context → sent to LLM
      ├─ Session read cache — read_file returns hint instead of full content if file unchanged since last read/write this session
      ├─ Tool-result artifact offloading — results > 40k chars stored to disk; stub replaces inline content
      ├─ MaxInTurnToolPairs — sliding window: keep only last N tool pairs per inner call
      ├─ MaxInTurnContextTokens — budget-reactive: trim oldest pairs when over budget
      ├─ MaxToolResultTokens / InTurnToolWindow — tombstone oldest results with label+preview; append [Context Manifest] when evictions occur
      └─ On context/413 error → adaptive trim retry (up to 3 stages)

   Post-turn
   └─ Memory provider    → post-turn hooks (if Memory: is configured)

3. After each checkpoint save
   └─ Compaction check
      ├─ (llm/intent/lossless/hybrid) assistant-turn count ≥ TriggerTurnCount?
      │     YES → compact oldest (Count − KeepRecentTurns) turns into one message
      │           save checkpoint with compacted history → continue
      ├─ (window) estimated token count > TokenBudget?
      │     YES → drop oldest user+assistant pairs until within budget
      │           (pinned summaries are never dropped)
      ├─ (ContextBudget) any agent's cumulative input tokens ≥ CutoverAt?
      │     YES → compact (same as turn-count trigger)
      │           reset per-agent token counters → continue
      └─ (Compaction plugin) agent called compact_conversation()?
            YES → compact (same as turn-count trigger)

4. After run completes
   └─ Context window visualization rendered to ~/.fuseraft/logs/sessions/{project_slug}/{session_id}/ctx_viz.html
```

---

## Choosing a strategy

**For most sessions:** use `intent` mode.

```yaml
advanced:
  compaction:
    triggerTurnCount: 40
    keepRecentTurns: 8
    mode: intent
```

**For `steps` flows:** use `lossless` or `hybrid`.

```yaml
advanced:
  compaction:
    triggerTurnCount: 50
    keepRecentTurns: 10
    mode: lossless   # or "hybrid" to add an LLM narrative on top
```

**For exploratory / throw-away sessions:** use `window` to avoid any compaction cost.

```yaml
advanced:
  compaction:
    mode: window
    tokenBudget: 60000
```

**For a judgment-independent agent (Reviewer, Tester, Critic, Auditor) in production:** keep
the default `sees: handoff` (Layer 3a) — see below. It's the recommended default for these roles because
it assembles from durable artifacts rather than replayed chat, so the agent can't mistake an
earlier agent's unverified claim for a fact. The remaining examples below (`contextWindow`
filtering of shared history) are the lighter/compatibility path — reach for them when you're
prototyping a new pipeline and haven't yet worked out which artifacts a role needs, or for
roles that are meant to see prior claims (see the exception noted in Layer 3a above).

**For a downstream agent still on shared history that just needs less of it:** use `contextWindow`.

```yaml
agents:
  Reviewer:
    sees: conversation
    advanced:
      contextWindow:
        textOnly: true
        maxTurnAge: 3
```

**For an agent that should know nothing about earlier phases but is still on shared history:**
combine `excludeAgents` with `maxTailMessages` so it only sees the final handoff.

```yaml
agents:
  Auditor:
    sees: conversation
    advanced:
      contextWindow:
        excludeAgents:
          - Developer
          - Tester
        maxTailMessages: 20
```

**For sessions where turns vary wildly in token size** (e.g. a Developer that runs large shell
commands or reads big files), add `contextBudget` so compaction tracks actual context pressure
rather than a coarse turn count:

```yaml
advanced:
  contextBudget:
    warnAt: 80000
    cutoverAt: 120000
  compaction:
    triggerTurnCount: 40
    keepRecentTurns: 8
    mode: intent
```

Both triggers are active simultaneously — whichever fires first wins.

**For an agent that should see NO cross-agent history — only artifacts and its own work:**

```yaml
agents:
  Tester:
    advanced:
      context:
        - source: session_context
        - source: changes_recent:5
        - source: brief_field:test_targets
        - source: own_history:4
          maxChars: 8000
```

**For action agents that make many sequential tool calls** (Developer, Tester, Operator), set
`maxInTurnToolPairs` to keep within-turn context cost at O(N) regardless of how many tool
calls the agent makes in a single turn:

```yaml
agents:
  Developer:
    advanced:
      maxInTurnToolPairs: 12
```

Combine with `contextBudget` to protect against both within-turn spikes and across-turn accumulation.
