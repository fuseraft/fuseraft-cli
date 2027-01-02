---
title: "Sessions"
description: "REPL sessions (fuseraft repl) are automatically saved after every user turn to ~/.fuseraft/repl-sessions/repl-<id>.json. No configuration is needed — every session is resumable by default."
---

## REPL sessions

REPL sessions (`fuseraft repl`) are automatically saved after every user turn to `~/.fuseraft/repl-sessions/repl-<id>.json`. No configuration is needed — every session is resumable by default.

**What a chat leaves on disk, and how to get rid of it** (*added in v1.52.0*). Besides that snapshot, a chat writes an event log with every message and tool result (`~/.fuseraft/logs/<project>/repl_events/<id>.jsonl`) a folder of tool output and undo copies (`~/.fuseraft/sessions/<project>/<id>/`), and the model's reasoning (`~/.fuseraft/repl-sessions/reasoning/repl-<id>.jsonl`, *added in v1.53.0*). These hold whatever the chat read, so three settings control how long they stay:

- `fuseraft sessions --repl --delete <id>` deletes one chat completely: snapshot, log, folder, reasoning, and any image no other chat uses.
- `repl.keepChatsDays 30` deletes, when the REPL starts, every chat unused for 30 days, along with old logs of chats that were never saved. `fuseraft sessions --repl --cleanup --older-than 2w` does the same once.
- `repl.saveChats false` saves nothing: no snapshot, so no resume and no entry in the chat list, and the chat's log and folder are deleted when it ends. The REPL says so when it starts. Saved memories (`memory.autoSave`) and files the agent wrote in your project are separate and stay. If fuseraft is killed mid-chat, the log stays until `repl.keepChatsDays` clears it.

Images attached to a message (`/image`, `@shot.png`) are not embedded in this file. It stores a short reference, and the bytes live once — content-addressed by SHA-256, so the same screenshot re-attached or carried through a fork is one file — under `~/.fuseraft/repl-sessions/images/`. If that folder is cleared, the message still restores, with the image replaced by `[image no longer available: <name>]`.

The model's reasoning (thinking) isn't in this file either (*added in v1.53.0*). After each turn, the reasoning of each reply is added to `~/.fuseraft/repl-sessions/reasoning/repl-<id>.jsonl` (owner-only), one JSON line per reply, tied to it by its first tool call's id or a hash of its text. `/save` and `fuseraft sessions --repl --export` quote it before the reply it led to, after the REPL has exited and after a resume. It is never sent back to the model: a resumed chat sends the same requests whether the file exists or not. Thinking a provider redacted is noted as redacted, without its encrypted data. A fork gets a copy. `fuseraft settings set repl.persistReasoning false` stops writing it; the audit chain keeps only a hash either way.

**Starting and resuming**

```bash
# Start a new session — session ID is shown in the header
fuseraft repl

# List your resumable sessions from inside the REPL
/sessions

# Resume a specific session by ID
fuseraft repl --resume a87569bc

# Resume the most recent session from the current directory
fuseraft --resume
```

When resuming:

- The full conversation history (text, tool calls, tool results) is restored.
- The system prompt is refreshed to pick up any new memories or `AGENTS.md` changes.
- The turn counter continues from where it left off.
- The last few turns are re-displayed (your messages, a summary of tools used, and the agent's replies) so you can see where you left off. Three turns by default; change it with `fuseraft settings set repl.resumeReplayTurns <n>` (`0` disables), or run `/replay [n|all]` at any time. The same applies to `/switch`, and the VS Code panel shows the replay as ordinary chat messages.

**Branching sessions**

A session can be forked at any point to create a diverging copy of the conversation from the current turn.

```bash
# Inside the REPL — snapshot to a new ID, stay in the current session
/fork

# Fork and immediately switch to it (original is already auto-saved)
/fork switch
```

`/fork` writes a complete snapshot — conversation history, plan queue, and halted-step state — to a new session ID and saves it immediately. The running session is not affected. Resume the fork later:

```bash
fuseraft repl --resume <fork-id>
```

`/fork switch` does the same but mutates the live session to become the fork: future auto-saves, events, and turn tracking all use the new ID. The original session is left on disk at the branch point (the last turn's auto-save).

All forks appear in `/sessions` and `fuseraft repl --resume` like any other saved session.

**Switching between sessions**

`/switch <id>` saves the current session and loads another one in its place — no exit or restart required. History, turn counter, plan state, and model (rebuilt if different) are all restored from the target snapshot.

```
8> /switch a3f1c9de
Switched to: a3f1c9de  (was b8fe12c0)
Model: claude-sonnet-5-5
5 turns · started 2026-05-25 14:32
```

Use `/sessions` to find IDs, then `/switch` to hop between them freely.

**Rewinding**

Use `/conversation` to list all turns in memory with their 1-based indices, then `/rewind` to truncate history to a chosen point:

```
/conversation           # see turn numbers and previews
/rewind 3               # keep turns 1–3, discard the rest
/rewind -1              # drop the last turn
/rewind 0               # drop all turns, keeping this chat (/clear starts a new one)
```

Rewind updates the turn counter, resets plan state, and adjusts token tracking. Out-of-range values are clamped silently — `/rewind -99` is always safe.

A common pattern: fork to preserve the current state, then rewind in the fork to explore a different direction from an earlier point.

**Session files**

REPL snapshots are stored at `~/.fuseraft/repl-sessions/repl-<id>.json` with owner-only permissions (Unix mode 0600). Each file contains:

| Field | Description |
|-------|-------------|
| `SessionId` | 8-character hex identifier shown in the REPL header |
| `modelId` | Model used for the session |
| `Cwd` | Working directory when the session was started |
| `StartedAt` | UTC timestamp when the session was first created |
| `LastUpdatedAt` | UTC timestamp of the most recent save |
| `TurnIndex` | Number of completed turns |
| `History` | Full serialized conversation (text, function calls, function results) |

Sessions are never automatically deleted. Remove old ones manually from `~/.fuseraft/repl-sessions/` when no longer needed.

---

## Session self-inspection (REPL agents)

The current session ID, start time, snapshot path, and event log path are injected into the system prompt so a REPL agent can orient itself immediately. The built-in `repl_session_*` tools read the rest:

| Tool | Who gets it | What it returns |
|------|-------------|----------------|
| `repl_session_get_context_status` | the chat model | `estimated_tokens`, `budget`, `pct_used`, `tokens_remaining`, and current `turn` index |
| `repl_session_current` | no model | Session ID, model, start time, working directory, snapshot path, and all log file locations |
| `repl_session_list` | no model | All saved sessions newest-first — the active session is marked `◄ current` |
| `repl_session_read_event_log` | no model | Entries from a session's `repl_events/{session_id}.jsonl` (current session by default; an ID or prefix reads another session's log) |
| `repl_session_read_log` | no model | Tail of any diagnostic log: `repl_events`, `events`, `provider_errors`, or `app` |

The four diagnostic tools can read another session's log, so no REPL model gets them (until v1.62.0, `/assist` did). To compact, use `/compact` — fuseraft also compacts on its own between turns.

**Log files (global, keyed by `{project_slug}` and — for `repl_events`/`events` — `{session_id}`):**

| Log name | Path | Contents |
|----------|------|----------|
| `repl_events` | `~/.fuseraft/logs/{project_slug}/repl_events/{session_id}.jsonl` | REPL lifecycle events tagged with session ID and turn index — one file per session, so no single file grows unbounded across sessions |
| `events` | `~/.fuseraft/sessions/{project_slug}/{session_id}/events.jsonl` | Events from `fuseraft run` team runs |
| `provider_errors` | `~/.fuseraft/logs/{project_slug}/provider_errors.jsonl` | Provider API errors and retry attempts |
| `app` | `~/.fuseraft/logs/{project_slug}/app.log` | Application diagnostic log |

`fuseraft log repl` reads every session's log by default; pass `--session <id or prefix>` to view just one.

**REPL event types** emitted to `repl_events/{session_id}.jsonl`:

| Event type | When emitted |
|------------|-------------|
| `session_start` | Session begins |
| `session_end` | Session exits cleanly |
| `user_input` | Each user message submitted |
| `turn_start` | Model starts processing a turn |
| `inner_call_context` | Snapshot of the exact message-content breakdown about to be sent, taken after in-turn compaction — payload: `seq`, `msg_counts` (`user`/`assistant`/`tool`), `content_chars` (`text`, `reasoning_text`, `fn_call_args`, `fn_results`, `tool_schema_est`, `grand_total`), `est_tokens` |
| `model_call` | One inner LLM HTTP request is about to be sent (a turn with tool calls fires several) — payload: `model`, `attempt`, `message_count`, `call_seq`, `streaming` — correlates with `inner_call_context` via `call_seq` |
| `model_response` | LLM response received for that inner call — payload: `model`, `finish_reason`, `input_tokens`, `output_tokens`, `prompt_tokens` (the whole prompt), `cached_input_tokens` (served from the provider's prompt cache), `cache_write_tokens` (newly cached; Anthropic, or a gateway such as LiteLLM in front of it), `prefix_changed_at` (the first message that differs from the previous request in the same conversation, which is where the cache stops serving it; null when that request was resent unchanged), `prefix_change_cause` (what changed it: `tools`, `history`, `stale_drop`, `user_drop` (`/context drop`), `in_turn_trim`, or `overflow_trim`), `tools_changed`, `previous_message_count`, `attempt`, `run` (the subagent run, or null on the main thread), `call_seq`. `fuseraft log cache` summarizes these |
| `turn_end` | Model finishes a turn — payload: `elapsed_ms`, `estimated_tokens`, `tool_rounds` (model calls the turn made, retried attempts included), `tool_count`, `is_step`, `is_correction` |
| `assistant_response` | Final assistant message for the turn |
| `context_efficiency` | End of each turn — payload: `turn` and `session`, each with `requests`, `prompt_tokens`, `cached_tokens`, `cache_write_tokens`, `cache_hit_rate`, `offloads`, `offloaded_tokens`, `retrievals`, `retrieval_tokens`, `evictions`, `evicted_tokens`, `evictions_by_kind` (`shortened`, `omitted`, `dropped`), `refetches`, `refetch_tokens`, `resent_tokens`, `unreferenced_resent_tokens`, `prefix_breaks` (by cause). See [Measuring context efficiency](context-management.md#measuring-context-efficiency) |
| `context_policy` | The [adaptive context policy](context-management.md#adaptive-context-policy) moved a limit at the end of a turn — payload: `setting` (`low_water_ratio` or `offload_scale`), `from`, `to`, `reason` |
| `tool_call` | Each individual tool invocation |
| `compaction` | Context compacted (manual `/compact` or the automatic threshold trigger, 75% by default) — payload: `before_tokens`, `after_tokens`, `source`, `focus` |
| `cancelled` | Turn cancelled by Ctrl+C |
| `context_warning` | Context usage crosses the auto-compact threshold (75% of the context budget by default; `repl.autoCompactThreshold`) — payload: `estimated_tokens`, `is_actual`, `budget`, `pct`, `auto_compact`. Also written, with `cold_cache: true`, `idle_seconds`, `cache_ttl_seconds`, `compacted` and `error`, when a chat near the threshold is compacted before a message sent after the prompt cache expired (see [Adaptive context policy](context-management.md#adaptive-context-policy)) |
| `goal_started` / `goal_audit` / `goal_ended` | A [`/goal`](repl.md#working-until-its-really-done-goal) run — payloads: the objective, audit budget and `continued` (true when a reply resumed a paused goal); per audit `iteration`, `score`, `complete`, `blocked`, `missing`, `action`; and the final `end` (`Complete`, `Capped`, `Stalled`, `Blocked`, `Interrupted`, `JudgeFailed`). |
| `user_input` images | A turn's `user_input` event carries `images` — how many were attached. The bytes are never logged. |
| `repl_warning` | Non-fatal issue with a turn's response — payload: `message` (`empty_response`, `invalid_response_content`, `hit_iteration_cap`, `hit_consecutive_failure_limit`, `hit_repeated_tool_call_limit`, or `hit_turn_token_budget`), plus `tool_rounds`/`limit` for `hit_iteration_cap`, `failures`/`last_tool` for `hit_consecutive_failure_limit`, `limit`/`detail` for `hit_repeated_tool_call_limit`, or `input_tokens`/`limit` for `hit_turn_token_budget` |
| `correction_injected` | Harness injects a write-tool correction after a mutation claim without a backing tool call — payload: `reason` |
| `plan_captured` | `/plan` stores a new step plan — payload: `step_count` |
| `step_complete` | `/execute` step passes postconditions — payload: `step`, `total`, `skipped`, `steps_left`, `hit_iteration_cap`, `hit_consecutive_failure_limit` |
| `step_halted` | `/execute` step fails postconditions — payload: `step`, `total`, `expected_tool`, `expected_creates`, `tool_calls`, `hit_iteration_cap`, `hit_consecutive_failure_limit` |
| `command` | Slash command issued |

All REPL events are tagged with the session ID (`session` field in the JSONL), so the agent can distinguish events from different sessions in the same log file.

---

**Team run event types** emitted to `events.jsonl` by `fuseraft run`:

*Session / turn lifecycle*

| Event type | When emitted |
|------------|-------------|
| `session_start` | Session begins |
| `session_end` | Session completes successfully |
| `session_error` | Unrecoverable session error |
| `session_recovered` | Session resumed from a prior checkpoint |
| `session_aborted` | Session stopped before completion |
| `session_summary` | Post-run summary written |
| `turn_start` | Agent turn begins |
| `turn_end` | Agent turn completes |

*Checkpointing / resume*

| Event type | When emitted |
|------------|-------------|
| `checkpoint_created` | Seed checkpoint written for a new session |
| `checkpoint_loaded` | Existing checkpoint loaded for a resume |
| `resume_started` | Resumed session is about to begin streaming |
| `resume_completed` | Resumed session ran to successful completion |
| `event_replay_start` | Prior message history is being replayed as context |
| `event_replay_complete` | Message history replay finished |
| `event_corruption_detected` | A session file failed to deserialise — payload: `session`, `source`, `error` |

*Agent execution*

| Event type | When emitted |
|------------|-------------|
| `agent_start` | Individual agent begins its turn |
| `agent_end` | Individual agent turn completes |
| `agent_error` | Agent threw an unhandled error |
| `agent_timeout` | Agent exceeded its time limit |
| `agent_blocked` | Agent declared an unrecoverable blocker |

*Model invocation*

| Event type | When emitted | Key payload fields |
|------------|-------------|-------------------|
| `model_call` | LLM HTTP request is about to be sent — payload: `model`, `attempt`, `message_count`, `call_seq` | correlates with `inner_call_context` via `call_seq` |
| `model_response` | LLM response received — payload: `model`, `finish_reason`, `input_tokens`, `output_tokens`, `prompt_tokens` (the whole prompt), `cached_input_tokens` (served from the provider's prompt cache), `cache_write_tokens` (newly cached; Anthropic, or a gateway such as LiteLLM in front of it), `prefix_changed_at` (the first message that differs from the previous request in the same conversation, which is where the cache stops serving it; null when that request was resent unchanged), `prefix_change_cause` (what changed it: `tools`, `history`, `stale_drop`, `user_drop` (`/context drop`), `in_turn_trim`, or `overflow_trim`), `tools_changed`, `previous_message_count`, `attempt`, `run` (the subagent run, or null on the main thread), `call_seq`. `fuseraft log cache` summarizes these | |
| `model_error` | LLM call failed (non-timeout) — payload: `model`, `attempt`, `call_seq`, `error` | includes context-limit exhaustion |
| `model_timeout` | LLM call or streaming response timed out — payload: `model`, `attempt`, `message` | |
| `context_efficiency` | An agent's turn ended — payload: `turn` and `session` context figures, as in the REPL table above | `agent` is the agent whose turn ended |
| `context_policy` | The adaptive context policy moved a limit after an agent's turn — payload: `setting`, `from`, `to`, `reason` | |

*Tool use*

| Event type | When emitted |
|------------|-------------|
| `tool_call` | Tool invoked by an agent |
| `tool_result` | Tool result returned |
| `tool_blocked` | Tool call denied by governance |
| `tool_error` | Tool threw an exception |
| `tool_timeout` | Tool execution timed out |

*Validation / governance*

| Event type | When emitted |
|------------|-------------|
| `validation_fail` | Validator rejected an agent response |
| `hitl_escalation` | Human-in-the-loop intervention required |
| `hitl_approved` | HITL operator approved continuation |
| `hitl_rejected` | HITL operator rejected continuation |
| `circuit_breaker_open` | Circuit breaker tripped on consecutive LLM failures |
| `retry_scheduled` | Retry attempt queued after a recoverable failure |
| `retry_exhausted` | All retry attempts consumed |
| `max_turns_exceeded` | Session hit the `MaxIterations` cap |
| `termination_satisfied` | Termination condition met naturally |
| `termination_forced` | Session forcibly stopped (budget, cap, etc.) |

*Cancellation*

| Event type | When emitted |
|------------|-------------|
| `cancellation_requested` | `OperationCanceledException` caught mid-turn (Ctrl+C during streaming) |
| `cancellation_observed` | Cancellation token checked between turns and loop is stopping cleanly |

*Compaction*

| Event type | When emitted |
|------------|-------------|
| `compaction` | Compaction applied to reduce history size |
| `compaction_resume_candidate` | Session paused to await resume after compaction |

All team run events include `ts` (ISO 8601 timestamp), `session` (8-char hex ID), `agent`, and `turn` fields alongside the `event_type` and `payload`. Use `fuseraft log` to view them in a formatted table.

---

## Team runs (`fuseraft run`)

## How sessions work

A session begins when you run `fuseraft run`. The orchestrator:

1. Generates an 8-character hex session ID (e.g. `a3f92c1d`)
2. Saves a checkpoint to `~/.fuseraft/sessions/<sessionId>.json` after every agent turn
3. Streams responses to the terminal as they arrive
4. Marks the session complete when the termination strategy fires

If the run is interrupted for any reason (network error, `Ctrl+C`, process kill), the checkpoint is already saved up to the last completed turn.

---

## Resuming a session

```bash
# Show a list of incomplete sessions and choose one
fuseraft run --resume

# Resume a specific session by ID
fuseraft run --resume a3f92c1d
```

The orchestrator re-injects the prior history into the group chat and continues from the next agent turn. The model receives the full conversation context (or a compacted summary if compaction fired).

You can resume with a different config or task — the session ID is what ties the checkpoint to the run, not the config file.

Only one process drives a session at a time. Resuming a session that is still running elsewhere (another terminal, a `serve` daemon, a web session) is refused before anything is read or changed, with the process that holds it:

```
✗ Session a3f92c1d is already running in process 48213 on build-01, since 2027-01-01 10:42:07 (fuseraft run). Only one process can drive a session: wait for it to finish or stop it, then resume it again.
```

The hold goes with the process, so a run that crashed or was killed can be resumed at once. *Added in v1.65.0.* See [Concurrent team runs](concurrency.md).

---

## Error recovery

fuseraft saves a checkpoint after every agent turn. If a session is interrupted for any reason, the checkpoint is already up to date.

**Checkpoint save failures** are non-fatal. If a checkpoint write fails (disk full, permissions error), a yellow warning is printed to the terminal and the session continues using its in-memory state. The next successful save will catch up. No in-progress work is lost.

**Unexpected errors** (exceptions not covered by a specific handler) write a crash dump to `~/.fuseraft/crashdumps/<id>.json` and print the dump path to the terminal. The session terminates, but the checkpoint is intact:

```bash
fuseraft run --resume <sessionId>
```

**Context window exceeded with no compactor** — if the model's context window fills and no `advanced.compaction` section is configured, fuseraft shows an actionable error message and saves the checkpoint. Resume after adding compaction to your config:

```yaml
advanced:
  compaction:
    mode: window        # simplest option — no LLM cost
    tokenBudget: 80000  # optional
```

Then:

```bash
fuseraft run --resume <sessionId>
```

---

## Session files

Sessions are stored at `~/.fuseraft/sessions/<sessionId>.json` with owner-only read/write permissions (Unix mode 0600).

**Checkpoint fields:**

| Field | Description |
|-------|-------------|
| `SessionId` | 8-character hex identifier |
| `Task` | Original task string |
| `ConfigPath` | Path to the team file used |
| `Messages` | All agent messages produced so far |
| `StartedAt` | UTC timestamp when session was first created |
| `LastUpdatedAt` | UTC timestamp of the most recent update |
| `IsComplete` | `true` once the session has run to completion |
| `StructuredTask` | `TaskModel` snapshot (`Goal`, `Constraints`, `ActiveTargets`, `Phase`) injected into agent context at session start. Populated automatically from the task string; can be enriched by the orchestrator as agents write files. |

**Message fields:**

| Field | Description |
|-------|-------------|
| `agentName` | Agent name, or `"Human"` for HITL injections |
| `Content` | Text content of the response |
| `Timestamp` | UTC timestamp |
| `TurnIndex` | Zero-based turn index within the session |
| `role` | `"assistant"` for agent turns, `"user"` for HITL injections |
| `Usage` | Token counts and estimated cost (null for HITL turns) |
| `IsCompactionSummary` | `true` if this message is a compaction summary |

---

## Managing sessions

```bash
# List all incomplete sessions
fuseraft sessions

# List all sessions including completed
fuseraft sessions --all

# Delete a session by ID
fuseraft sessions --delete a3f92c1d

# Purge all completed sessions
fuseraft sessions --delete all

# Remove orphaned sessions (config file no longer exists on disk)
fuseraft sessions --prune

# Age-based cleanup — deletes sessions older than 30 days (default)
fuseraft sessions --cleanup

# Cleanup with a custom threshold, scoped to one project
fuseraft sessions --cleanup --older-than 2w --project brewer
```

None of these touch a session that is running: `--prune`, `--cleanup` and `--delete all` skip it, and `--delete <id>` refuses.

A session is **orphaned** when its `ConfigPath` points to a team file that no longer exists — for example, after a project directory is deleted or the `.fuseraft/` workspace is reset. Orphaned sessions cannot be resumed and accumulate silently over time. `--prune` removes all of them in one pass.

**Age-based cleanup (`--cleanup`)**

`--cleanup` removes session index entries and artifact directories for sessions older than the `--older-than` threshold (`30d` by default; accepts `Nd`, `Nw`, `Nh`).

When `.fuseraft/.fuseraftignore` is present, only files marked ephemeral by the ignore rules are deleted — large reproducible artifacts like `read_cache.json`, `tool-results/`, `events.jsonl`, and `ctx_viz.html`. Handoff artifacts (`brief.json`, `conventions.json`, `context_summary.md`, `intents.json`) are preserved by the default `!`-prefixed keep rules. Empty directories are removed after the file sweep. When no `.fuseraftignore` exists, the entire session directory is deleted.

---

## Human-in-the-loop (HITL)

Run with `--hitl` to pause after every agent turn and review before continuing:

```bash
fuseraft run --hitl "Refactor the payment module"
```

After each turn you see:

```
[HITL] Press Enter to continue, type a message to inject it, or 'q' to quit:
```

| Input | Effect |
|-------|--------|
| Enter | Continue to the next agent turn |
| Any text | Inject that text as a user message, then continue |
| `q` | Save checkpoint and exit cleanly |

Injected messages are saved in the session checkpoint with `role: "user"` and `agentName: "Human"`. They are re-injected on resume so the conversation context is complete.

---

## Token tracking and cost estimation

Token counts and estimated costs are tracked per turn and accumulated for the session.

Token counts appear in `--verbose` mode and in the `--output` transcript. The session summary table shows input and output tokens per agent.

**Per-turn data:**

| Field | Description |
|-------|-------------|
| `InputTokens` | Tokens in the model's input (prompt + history) |
| `OutputTokens` | Tokens in the model's output |

**Token budget:** Set `limits.maxTokens` in the team file to stop the run before the next turn if the cumulative token count (input + output combined) exceeds the limit. The session is saved and can be resumed later.

```yaml
limits:
  maxTokens: 200000
```

Token counts are always exact — reported directly by the provider API.

---

## Conversation compaction

Long-running sessions will eventually exceed the model's context window. Compaction automatically reduces old turns to keep the session alive indefinitely.

```yaml
advanced:
  compaction:
    triggerTurnCount: 30
    keepRecentTurns: 8
    mode: intent      # or "llm" (default), "lossless", "hybrid", or "window"
```

**How it works (llm / lossless / hybrid / intent):**

1. When the assistant-turn count reaches `triggerTurnCount`, compaction fires.
2. All turns except the most recent `keepRecentTurns` are replaced by a single context message.
3. The checkpoint is saved with the compacted history.
4. The session continues with the context message providing background for older work.

`triggerTurnCount` must be greater than `keepRecentTurns`. An error is thrown at startup if this constraint is violated.

**How it works (window):**

1. After each checkpoint save, the estimated token count of the full history (characters ÷ 4) is compared against `tokenBudget`.
2. When over budget, the oldest user+assistant pairs are dropped one at a time until the count falls within the budget.
3. No LLM call is made and no summary message is injected — only the tail of the conversation is kept.
4. Prior compaction summaries (from an earlier `llm`/`lossless`/`hybrid` run) are pinned and never dropped.

**Compaction modes**

| Mode | Behavior |
|------|----------|
| `llm` | Default. An LLM call summarises the compacted turns using conversation history and `changes.json`. Requires a model. |
| `lossless` | Reconstructs context from durable disk artifacts only — the evidence graph, every gate's current result, and the current step. No LLM call is made. No hallucination is possible because every fact is read directly from disk. Falls back to `llm` for pattern flows. |
| `hybrid` | Prepends the lossless reconstruction before the LLM summary. Agents get authoritative ground-truth (what was actually done) plus narrative context (how it unfolded). |
| `window` | Sliding window: drops the oldest user+assistant pairs until the estimated token count is within `tokenBudget` (default 80,000). No LLM call; no summary message is injected. `triggerTurnCount` and `keepRecentTurns` are ignored. |
| `intent` | Reconstructs context from the intent log (`intents.json`). Produces a `✓`/`✗`/`⧖` per-operation block covering every tracked tool call in the compacted range. No LLM call; no hallucination. Falls back to `lossless` then `llm` when the intent log is unavailable. Works with any flow. |

**Intent compaction** is a good default for most runs. It works with any flow. The reconstructed context looks like:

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

**Lossless compaction** is recommended for `steps` flows. The reconstructed context message looks like:

```
[CONTEXT RECONSTRUCTION — derived from durable evidence, not summarised by LLM]

CURRENT STEP: Tester

GATE STATUS:
  ✓ brief
  ✓ CommandSucceeded brief.verify_command
  ✗ TestReport testResults
      Reason: test-report.json has 2 FAIL results

RECENT EVIDENCE (newest first):
  [CommandRun] go test ./... → exit 1 (turn 14, agent Developer)
  [FileWrite] wrote src/api/users.go (turn 13, agent Developer)
  ...

RESUMPTION NOTE: History compacted. ... Continue from step 'Tester'.
```

This is structurally superior to an LLM summary: the current step cannot drift, gate status is re-evaluated fresh at compaction time, and every evidence item is a real disk record.

**Change log grounding (`llm` and `hybrid` modes):** The compactor reads the run's `changes.json` at compaction time and injects it into the LLM summary prompt as authoritative ground truth. Fabricated progress reports are corrected before they are carried forward as fact.

**Compaction model:** By default, the first agent's model is used for generating summaries (`llm` and `hybrid` only). Override with `advanced.compaction.model`:

```yaml
advanced:
  compaction:
    triggerTurnCount: 50
    keepRecentTurns: 10
    mode: hybrid
    model:
      modelId: gpt-6-luna
```

**Window mode example:**

```yaml
advanced:
  compaction:
    mode: window
    tokenBudget: 60000   # optional — defaults to 80000
```

`triggerTurnCount` and `keepRecentTurns` have no effect in `window` mode and can be omitted.

**Cost accounting:** The summary message's cumulative cost includes all the turns it replaced, so budget tracking remains accurate after compaction. `lossless`, `intent`, and `window` modes incur no LLM cost at compaction time.

---

## Saving transcripts

Write the full session transcript to a Markdown file:

```bash
fuseraft run --output my-session.md "Build a CLI todo app"
```

The file includes every agent turn with agent name, timestamp, content, and per-turn token/cost data. Useful for review, sharing, or archiving completed sessions.
