---
name: wiretap
description: See exactly what fuseraft sends to the model — point a real `fuseraft repl` or `fuseraft run` at a fake OpenAI-compatible server that records every request body, then check each caller's requests are append-only (same system prompt, tools and tool_choice; earlier messages a prefix). Trigger when investigating prompt-cache misses, verifying a context, compaction or trimming change on the wire, or checking which headers and options a request carries.
compatibility: Requires python3 and a fuseraft binary. No API key: the fake server runs on 127.0.0.1, which fuseraft treats as a keyless local endpoint.
---

# Wiretap

Unit tests check the request a component builds; the provider sees the request the whole client chain
sends. This skill records the real wire traffic of a real run and checks it, so cache and context
claims rest on bytes, not on reading the code.

## Arguments

Text after `$wiretap`, for example `$wiretap run config/examples/brownfield.yaml --compare main`:

| Argument | Meaning |
|---|---|
| `repl` | Record a REPL session (the default). |
| `run <team file>` | Record a team run of that file. |
| `--compare <ref>` | Also record the same scenario on a build of `<ref>` and compare the break counts. |

Without arguments, it records a two-turn REPL session and checks it. Words that aren't listed here are context for the task, not errors.

## When to Use

- Cache hit rates are low and you need to know which request rewrote its prefix, and why.
- A change to trimming, compaction, context assembly, `sees:` or tool loading needs proof that each
  agent's requests stay append-only (AGENTS.md, "Shared history invariant").
- Checking headers (`x-litellm-session-id`, `User-Agent`), `tool_choice`, `stream`, or which tools a
  request carries.

For cache numbers from a real provider, use `fuseraft log cache` instead; this skill is for what is sent.

## Workflow

### 1. Isolate

Use a throwaway project and an isolated home with a clean environment, so the run can't touch real
sessions, settings or keys:

```bash
S=$(mktemp -d); mkdir -p "$S/home" "$S/proj"; cd "$S/proj" && git init -q
E="env -i HOME=$S/home FUSERAFT_HOME=$S/home/.fuseraft PATH=/usr/bin:/bin:$HOME/.local/bin TERM=dumb"
```

### 2. Start the fake server

```bash
python3 skills/wiretap/scripts/fake_openai.py --log "$S/req.jsonl" --port 8765 &
```

It answers `/v1/chat/completions` with a text reply (SSE when `stream` is true, JSON otherwise; the
REPL streams, orchestration agents don't) and records each body and its headers, minus authorization.
`--replies FILE` cycles through the file's lines, so a team's agents can be fed the handoff text their
routes expect.

### 3. Point fuseraft at it

REPL:

```bash
for kv in "provider.type openai" "provider.endpoint http://127.0.0.1:8765/v1" \
          "provider.modelId fake-model" "memory.autoSave false"; do $E fuseraft settings set $kv; done
printf 'first message\nsecond message\n/exit\n' | $E fuseraft repl --plain
```

Team run: give the team's model `endpoint: http://127.0.0.1:8765/v1` and `modelId: fake-model`, then
`$E fuseraft run team.yaml`.

### 4. Check the wire

```bash
python3 skills/wiretap/scripts/prefix_check.py "$S/req.jsonl"
python3 skills/wiretap/scripts/prefix_check.py "$S/req.jsonl" --by header:x-litellm-session-id
```

By default requests are grouped by system prompt (one agent, one system prompt). Each request after a
group's first is either `ok (extends previous)` or a `BREAK` naming what changed: tools, `tool_choice`,
or the first message index that differs, with both versions shown. For anything else, read the JSONL
directly (`python3 -c` over `body`).

Expected breaks are not bugs: a compaction summary, a trim down to the low-water mark, `/model` or
`/system`, and side calls with their own prompt (titles, memory). Everything else is.

### 5. Compare before and after

To show a change's effect, run the same script against the old build too (a temporary
`git worktree` at the base commit, built there) and compare the break counts.

### 6. Clean up

Stop the server (kill its saved PID, not `pkill -f` a pattern that matches your own shell) and delete
`$S`.

## Rules

- Never point a wiretap run at a real provider or a real home; the fake server is the point.
- Report break counts and the specific breaks, with request numbers, not a summary.
- A provider can still miss on a byte-identical prefix; the wire proves what fuseraft controls.
