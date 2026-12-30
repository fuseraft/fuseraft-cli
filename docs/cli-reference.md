---
title: "CLI Reference"
description: "Run a task against the orchestration team."
---

## Commands by purpose

`fuseraft --help` lists the commands in these groups; `fuseraft <command> --help` shows one. A mistyped command (`fuseraft sesions`) suggests the one meant, and an option a command doesn't know is named in a warning rather than ignored without a word.

| Group | Commands |
|-------|----------|
| Chat | `repl` (the same as `fuseraft` alone), `exec`, `sessions`, `models`, `memory`, `skills`, `extensions` |
| Teams of agents | `init`, `run`, `validate`, `config`, `templates`, `context`, `eval`, `schema` |
| Running unattended | `serve`, `attach`, `bot`, `crew`, `work`, `schedule`, `objective`. A bot works toward a goal on its own; the crew decides which machine runs a project's bots; `work` shows what they're doing and what waits on you. |
| Editors and other agents | `acp`, `govern` |
| Setup | `settings`, `doctor`, `plugins`, `log`, `policy`, `completion`, `update`, `uninstall` |

## `fuseraft run`

Run a task against the orchestration team.

```
fuseraft run [task] [options]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `[task]` | Task description. If omitted, you are prompted interactively. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-c, --config <path>` | `.fuseraft/config/team.yaml` | Path to the orchestration config file. YAML (`.yaml` / `.yml`) and JSON (`.json`) are both accepted. |
| `-f, --task-file <path>` | — | Read the task from a plain-text file instead of the command line. Useful for long or multi-line tasks. Ignored when resuming. |
| `-r, --resume [sessionId]` | — | Resume an incomplete session. Omit the ID to choose from a list. |
| `--hitl` | off | Human-in-the-loop mode. Pauses after every agent turn; you can inject a message, press Enter to continue, or type `q` to quit. |
| `-o, --output <path>` | — | Write the full session transcript to a Markdown file. |
| `--verbose` | off | Enable debug logging, and print the policy-compliance SLO after the run. |
| `--tools` | off | List every tool call under each turn. Without it, a turn lists its first six and counts the rest. |
| `--no-banner` | off | Skip the header (team, agents, models, limits, session). Useful for CI or piped output. |
| `--ci` | off | CI mode. After the session ends, reads `.fuseraft/artifacts/test-report.json` and exits with code `2` if any criterion has `status: FAIL`. Exits `0` if the report is absent or all criteria pass. |
| `--work-dir <path>` | — | Set the working directory for the session. Priority: flag > `security.fileSystemSandboxPath` in the config > current directory. |
| `--context-file <path>` | — | Attach a file as context. Its content is appended to the task. PDF, DOCX, PPTX, and XLSX files are extracted to plain text automatically; other files are read as UTF-8. Repeatable — specify once per file. Ignored when resuming. |
| `--spec <path>` | — | Path to a spec file (Markdown, plain text, or JSON) that anchors all agents to an agreed specification. The spec is injected into every agent's system prompt as the authoritative source of truth and appended to the task at turn 0. Ignored when resuming. See [Spec-Driven Development](spec-driven.md). |
| `--no-replan` | off | Drop every route back to the flow's `start` step, so a run never returns to it. Useful in CI, where a replanning loop only burns tokens. |
| `--snapshot` | off | Capture per-turn postmortem snapshots to `~/.fuseraft/snapshots/<project>/<session>/`. Writes `turns.jsonl` (one record per agent turn: content, tool calls, token usage) and `manifest.json` (run summary: task, success/failure, elapsed). Useful for debugging and postmortem analysis. |
| `--json` | off | Suppress the banner, turn panels, and spinner; send all human-readable status to stderr; print one JSON summary object to stdout when the session ends. For scripted/automated invocations. Same effect as `output.json: true` in the config (this flag always wins). See [`--json` output](#--json-output) below. |
| `--bridge` | off | Stream the session as JSONL events on stdout and read approvals and interrupts on stdin, for tools built on fuseraft. Shell commands, file writes and other mutating actions wait for an `approval_response`. Human-readable status goes to stderr. Can't be combined with `--hitl`. See [Wire Protocol — Live sessions](protocol.md#live-sessions). |
| `--vscode` | off | VS Code mode. Reads the API key from the `FUSERAFT_API_KEY` environment variable (injected by the fuseraft VS Code extension) instead of the OS keychain. Automatically passed by the extension — not intended for manual use. |

**Examples**

```bash
# Run with default config and inline task
fuseraft run "Add pagination to the user list endpoint"

# Read the task from a file (useful for long or multi-line tasks)
fuseraft run -f task.md
fuseraft run -f task.md -c my-team.yaml -o transcript.md

# Use a custom config — JSON or YAML both work
fuseraft run -c configs/research-team.json "Summarise recent papers on diffusion models"
fuseraft run -c configs/my-team.yaml "Refactor the auth module"

# Resume a specific session
fuseraft run --resume a3f92c1d

# Resume interactively (shows a selection list)
fuseraft run --resume

# Human-in-the-loop: review each turn before it continues
fuseraft run --hitl "Refactor the payment module"

# List every tool call under each turn
fuseraft run --tools "Refactor the auth module"
fuseraft run --tools --hitl "Build a REST API in Go with JWT auth"

# Save a transcript
fuseraft run -o transcript.md "Build a REST API"

# Set the working directory explicitly (useful when the config has no sandbox path)
fuseraft run --work-dir ~/github/fuseraft/kiwi -c kiwi-dev.yaml "Add a string interpolation function to lib/string.kiwi"

# Work-dir is also inferred automatically from Security.FileSystemSandboxPath in the config
fuseraft run -c kiwi-dev.yaml "Add a string interpolation function to lib/string.kiwi"

# Attach a source file as context — content is appended to the task
fuseraft run --context-file src/Button.tsx "Fix the button accessibility issues"

# Attach multiple files (repeat the flag once per file)
fuseraft run --context-file schema.sql --context-file openapi.yaml "Add a /users endpoint"

# Binary documents are extracted to plain text automatically
fuseraft run --context-file requirements.pdf "Implement the auth flow described in the requirements"
fuseraft run --context-file design.docx --context-file data-model.xlsx "Generate the API layer"

# Spec-driven development — spec anchors every agent and drives the Planner brief
fuseraft run --spec spec.md
fuseraft run --spec spec.md "Add authentication to the API"
fuseraft run --spec spec.json -c swe.yaml

# Capture postmortem snapshots for debugging or failure analysis
fuseraft run --snapshot "Refactor the auth module"
fuseraft run --snapshot -c my-team.yaml "Add integration tests"

# Scripted invocation — stdout is one JSON summary line, everything else is on stderr
fuseraft run -c pipeline.yaml -f task.md --json --ci --no-banner
```

**What a run prints**

A run prints a header, then each agent's turn as it ends, then the handoff the flow checked after it:

```
◆ Duo  fuseraft run v1.55.0
  Writer · Reviewer
  grok-4.7 · max 8 turns · session fc4c5511

Task  Create hello.py that prints Hello, factory!

● Writer  turn 1 · 11.1s · 14k tokens
  I'll create hello.py and hand off to Reviewer.
  ✓ write_file  hello.py
  ↺ Reviewer blocked · back to Writer · attempt 1 of 3
    ✗ No shell command matching 'python3 hello.py' in session log.

● Writer  turn 2 · 12.6s · 29k tokens
  ✓ shell_run  python3 hello.py
  ↳ Reviewer  ✓ anyFileWritten  ✓ commandSucceeded python3 hello.py

● Reviewer  turn 3 · 13.6s · 24k tokens
  File is correct. Approving and finishing the run.
  ✓ read_file  hello.py
  ↳ end

───
✓ Complete · Reviewer ended the flow  37.4s · 3 turns · 67k tokens · 13 tool calls
  Writer 2× 43k   Reviewer 1× 24k
  1 gate failure corrected · 2 duplicate reads
```

`↳` is a handoff that went through, with the gates it passed. `↺` is one a gate stopped: the reason, and how many failures in a row are left before the run stops as stuck. A failed or stopped run ends with the command that resumes it.

**Task input priority**

When multiple task inputs are provided, the following order applies:

1. **Session checkpoint** — when resuming, the original task is always used; `[task]`, `--task-file`, `--context-file`, and `--spec` are ignored with a warning
2. **`--task-file`** — if supplied, the file contents are used as the task
3. **`[task]`** — the positional argument
4. **Interactive prompt** — if nothing is supplied, you are asked to type a task
5. **`--spec` default** — if `--spec` is provided with no task, the task defaults to `"Implement the specification."` instead of prompting
6. **Built-in demo** — if the prompt is left blank and no spec is set, a default demo task runs

The task file is read as plain UTF-8 text. Leading and trailing whitespace is trimmed. The file can contain any content — Markdown, plain prose, bullet lists, structured specs.

`--context-file` is a modifier on top of whatever task source is used: after the task text is resolved, each context file's content is appended as a fenced code block under an `--- Attached files:` section. PDF, DOCX, PPTX, and XLSX files are automatically extracted to plain text; all other files are appended as UTF-8. Files that cannot be found or read emit a warning and are skipped without aborting the run.

`--spec` differs from `--context-file` in two ways: (1) the spec is injected into every agent's system prompt — not just the task message — so it remains visible after context compaction, and (2) the spec is framed as the single authoritative source of truth that `brief.json` must derive from. Use `--spec` to run a [spec-driven development](spec-driven.md) workflow; use `--context-file` for supplementary reference material.

### Human-in-the-loop controls

**`--hitl` mode pauses after every agent turn.**

When `--hitl` is active, after each agent turn you see a prompt:

```
  ↩ Enter to continue  ·  type a message to redirect  ·  q to stop:
```

- **Enter** — continue to the next agent turn
- **Any text** — inject that text as a user message into the conversation, then restart the stream
- **q** — save the checkpoint and exit cleanly

After the termination condition fires (e.g. `TASK_COMPLETE`), the session does not exit silently. A distinct post-session prompt appears:

```
  Session complete.
  Type a follow-up message to continue  ·  press Enter to exit:
```

- **Enter** — end the session cleanly
- **Any text** — inject a follow-up message and continue the session (the termination condition resets for the next run of the orchestrator)

This lets you keep interacting with the agent after a task completes without needing to restart or resume.

**Shell/FileSystem/Git/Http write approval in `--hitl` mode**

When `--hitl` is active, every `shell_run`, `shell_run_script`, and `shell_run_background` call pauses for approval before executing:

```
⏸ Shell command requested:
  python google_search.py "test"
Allow? (y/N):
```

- **y / yes** — the command runs normally
- **Enter / anything else** — the command is blocked; the agent receives `[DENIED]` and can try an alternative or ask you what to do

The same gate also covers every FileSystem write/delete tool (`write_file`, `patch_file`, `delete_file`, `delete_directory`, `copy_file`, `move_file`, `create_directory`, `set_permissions`, `save_file_summary`), every Git write operation (`git_add`, `git_commit`, `git_push`, `git_reset`, `git_rebase`, …), and the write-ish HTTP verbs (`http_post`, `http_put`, `http_patch`, `http_delete`):

```
⏸ FileSystem action requested:
  write_file — /repo/src/app.py
Allow? (y/N):
```

Read-only tools (`read_file`, `git_status`, `http_get`, …) are never gated.

This approval gate only applies in `--hitl` mode. In normal runs, these calls execute without prompting.

The REPL has its own toggle for the same approval gate — see `/hitl` under `fuseraft repl` below. Unlike this flag, it has no "pause after every turn" behavior.

**Stuck-agent escalation**

If an agent fails the same gate enough consecutive times — the `advanced.failureHandling` threshold, 3 by default — the session pauses regardless of `--hitl` mode:

```
⚠ HITL intervention required.
  Agent:    Developer
  Blocked:  RequireWriteFile (3 consecutive failures)
  Last error: ...

Redirect Developer (Enter to abort session):
```

- **Any text** — inject a redirect message and restart the stream
- **Enter** — abort the session (checkpoint is saved for `--resume`)

### `--json` output

For scripts and event-driven invocations that need a structured result instead of parsing the transcript or console output. Enable it per-invocation with `--json`, or set `output.json: true` in the config to make it the default for every run of that orchestration (see [Output](configuration.md#output)) — the CLI flag always takes precedence. See [Scripting & Automation](scripting.md) for a full walkthrough with wrapper-script examples.

**Stream contract:** stdout carries *only* the final JSON summary — no banner, no turn panels, no spinner. Every human-readable status line, including setup diagnostics (bad config, missing work dir, spec file not found) is written to stderr instead, regardless of whether JSON mode is even active — this makes `stdout` safe to pipe straight into `jq` or `json.loads()` in every case, never just the happy path.

**Early failures** (before a session starts — bad `--work-dir`, unresolvable `--resume`, missing `--spec` file, or the config itself failing to load) also emit a JSON summary (`succeeded: false`, `error_message` set) whenever `--json` was passed, since the flag makes JSON mode known from the first line of the command. The one case that can't produce a JSON summary: JSON mode enabled *only* via `output.json` (not `--json`), failing *before* the config finishes loading — `output.json` genuinely cannot be read from a config that hasn't loaded yet. That case still guarantees stdout stays completely empty (never wrong, never mixed with plain text); the failure is reported via exit code and a stderr message only. Scripts should treat "stdout didn't parse as JSON" as its own failure case, not just check the JSON body — pass `--json` explicitly if you want a JSON summary for every outcome, not just successful ones.

**Example:**

```bash
$ fuseraft run -c pipeline.yaml -f task.md --json --ci --no-banner
{"session_id":"a3f92c1d","task":"...","config":"/abs/path/pipeline.yaml","succeeded":true,"error_message":null,"exit_code":0,"turns":4,"elapsed_seconds":38.12,"tokens":{"input":41203,"output":1877},"transcript_path":null,"ci":{"passed":true,"skipped":false,"failed_criteria":[]}}
```

**Summary fields** (snake_case, matching the rest of fuseraft's JSON output — event log, `--snapshot` manifest):

| Field | Type | Description |
|-------|------|-------------|
| `session_id` | string | The session's ID — pass to `--resume` if the caller wants to continue it later. |
| `task` | string | The resolved task text (after `--task-file` / `--context-file` / `--spec` expansion). |
| `config` | string | Absolute path to the config file used. |
| `succeeded` | bool | Whether the orchestration session itself completed successfully. |
| `error_message` | string \| null | Set when `succeeded` is `false`. |
| `exit_code` | int | The process's own exit code (`0`, `1`, or `2` — same meaning as [`--ci`](#fuseraft-run) and the non-JSON path). Redundant with the shell's `$?`, included so the summary is self-contained when captured by a caller that only sees stdout. |
| `turns` | int | Number of assistant turns in the session. |
| `elapsed_seconds` | number | Wall-clock duration of the session. |
| `tokens.input` / `tokens.output` | int | Summed input/output tokens across all turns. |
| `transcript_path` | string \| null | Set when `-o/--output` was also passed. |
| `ci` | object \| null | Present only when `--ci` was passed and the session succeeded. `passed` (bool), `skipped` (bool, true if `test-report.json` was absent or unparseable), `failed_criteria` (array of criterion names with `status: FAIL`). |

---

## `fuseraft repl`

Start an interactive chat session with a single model. No config file needed. Includes built-in tools for filesystem access, shell execution, code search, git, and HTTP.

Running `fuseraft` with no subcommand is equivalent to `fuseraft repl`.

The assistant identifies itself as the fuseraft assistant and knows which model it is running on, so asking "who are you?" or "what model are you?" will give an accurate answer.

```
fuseraft [options]
fuseraft repl [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-m, --model <id>` | see below | Model ID to use (e.g. `gpt-6.2-sol`, `claude-sonnet-5-5`). Overrides `~/.fuseraft/settings.json` when set. |
| `--save` | off | Persist `--model` as the new default in `~/.fuseraft/settings.json`. No effect without `--model`. |
| `--endpoint <url>` | config | Provider base URL for this session (e.g. `https://api.x.ai/v1`, `http://localhost:11434`). Overrides `~/.fuseraft/settings.json` without changing it, and is kept across `/model` and `/resume`, except that a vendor's own API (`https://api.x.ai/v1`) gives way when `/model` picks another vendor's model. |
| `--provider <type>` | config | Provider type for this session: `openai` (any OpenAI-compatible API), `anthropic`, `azure` or `ollama`. Overrides `~/.fuseraft/settings.json` without changing it. |
| `-s, --system <prompt>` | — | System prompt. Defaults to a coding/research prompt when tools are enabled. |
| `--resume <id>` | — | Resume a previous REPL session by its session ID. The session's last few turns are re-displayed on startup (`repl.resumeReplayTurns`, default 3; `/replay` shows more). Use `/sessions` inside the REPL to list resumable sessions. Resuming from a different directory than the session ran in moves back into that directory first, so the sandbox, approvals and project instructions match the paths the session already uses. |
| `--no-banner` | off | Skip the ASCII banner. Persist as the default with `fuseraft settings set repl.noBanner true`. |
| `--no-tools` | off | Disable all built-in tools and start a plain chat session. |
| `--plain` | off | Use the line-based REPL instead of the full-screen one. Piped stdin or stdout, and `--vscode`, always get the line-based REPL. |
| `--verbose` | off | Enable debug logging: prints per-turn detail (token estimate, tool-round count, total tool calls, and cache-read tokens when the provider reports any) and shows the event log path at startup. Persist as the default with `fuseraft settings set repl.verbose true`. |
| `--vscode` | off | VS Code mode. When stdin is also redirected (the process is spawned by the fuseraft VS Code extension's REPL panel), switches to JSON bridge mode: all output is emitted as JSONL events to stdout and input is read as JSONL from stdin. In this mode the ASCII banner, ANSI prompts, spinner, and status lines are suppressed; the API key is read from `FUSERAFT_API_KEY` instead of the OS keychain. Automatically passed by the extension — not intended for manual use. |
| `--yolo` | off | Skip the REPL's default safety gates: HITL approval is off instead of on, FileSystem/Shell/Git/Search are not sandboxed to the launch directory, and any `repl.safeMode` default from `fuseraft settings` is ignored. Restores the fully-open behavior for trusted, unattended sessions. Prints a warning banner when active. Make it the default with `fuseraft settings set repl.yolo true`. |
| `--sandbox <MODE>` | `path` | Where shell commands run. `path`: on this machine, in the launch folder. `os` (*added in v1.54.0*): on this machine under bubblewrap (Linux) or Seatbelt (macOS); writes only to the project, credential folders hidden, no network. `container`: in a podman or docker container with the project mounted and no network. File tools stay behind the path sandbox in every mode. `os` and `container` aren't on native Windows. See [Shell in a Container](shell-container.md). Default with `repl.sandbox`. |
| `--worktree [NAME]` | off | Work in a git worktree of this repository on branch `fuseraft/<name>` (a new name without one), kept under `~/.fuseraft/worktrees/`. Removed on exit when nothing changed, kept otherwise. Not with `--resume`. See [REPL — Worktrees and background tasks](repl.md#worktrees-and-background-tasks). *Added in v1.54.0.* |
| `--sandbox-network` | off | Give the shell container, or the OS sandbox, a network. Needs `--sandbox container` or `os`. |
| `--sandbox-image <IMAGE>` | the dev container's image, else a general one | Image for the shell container. Needs `--sandbox container`. |
| `--bot <name>` | — | Run as one of this project's [bots](bots.md): its instructions, goal, notes and tools are added, its approvals are its own (your saved `repl.yolo` and `repl.approvalPolicy` don't apply), and the session is recorded as the bot's. `fuseraft bot chat` runs this, resuming the bot's session. |
| `--profile <name>` | `coding` | What the chat is for. `coding`: the coding and research assistant. `work`: an assistant for documents, spreadsheets, presentations, research and files, for people who may not write code. It plans in plain words with the to-do list, talks without jargon, and writes real Word, Excel and PowerPoint files; the `Documents` and `Http` plugins start on and `Git` starts off. A resumed chat keeps its profile unless you pass another. Can't be combined with `--bot`. Added in v1.50.0. |
| `--include <dir>` | — | Add an additional allowed root directory alongside the launch directory, for a session spanning more than one project tree. Repeatable (`--include ../shared-lib --include ../other-service`). Shown in the startup banner as `Included:` and listed for the model in its system prompt. Ignored (with a warning) under `--yolo`, since there's no sandbox to add to. See [Filesystem sandbox](security.md#filesystem-sandbox) for how a path outside every allowed root is handled — a HITL grant on demand, not just a hard error. |

A `repl.*` default from `fuseraft settings` only ever *adds* to what a flag for this invocation already requests — e.g. `repl.noBanner: true` can't be un-set from the command line; there's no `--banner` flag to force it back on for one run.

**Startup display**

On launch a compact header shows the model name, a single info line listing active tool categories, loaded context (agents/memory/skills), and available subagent commands, and the session ID:

```
── claude-sonnet-5-5 ─────────────────────────────────────
  FileSystem  Shell  Search  Git  ·  memory  ·  3 skills  ·  /help
  session: a87569bc
```

The session ID is shown on every startup so you can note it down for later resumption with `--resume`. The event log path is only shown with `--verbose`.

> **VS Code webview panel** — When the fuseraft VS Code extension opens a REPL panel it spawns the CLI with `--vscode --no-banner` and piped stdin/stdout. The CLI detects the redirected stdin and switches to JSON bridge mode automatically. In this mode the startup header and all ANSI output are suppressed; the session communicates over a JSONL protocol instead:
>
> Every event and input line, with all of their fields, is documented in [Wire Protocol — Live sessions](protocol.md#live-sessions). The first event is `ready`, which carries the `protocolVersion`.
>
> Non-JSON lines emitted by the CLI (e.g. from slash-command output) are silently ignored by the extension.
>
> **Questions (`ask_user`)** — the protocol has no request ids: a response is simply the next line on stdin, so an extension that doesn't know `question` would leave the turn waiting forever. The extension opts in by spawning the CLI with `FUSERAFT_VSCODE_QUESTIONS=1`; without it, `ask_user` isn't offered in `--vscode` sessions. A `null`, empty or malformed `question_response` dismisses the question.
>
> **Cancelling a turn ("Stop" button)** — the extension needs to interrupt a turn that's already streaming. On Linux/macOS it sends a real `SIGINT` to the CLI process, which the REPL's `Console.CancelKeyPress` handler turns into a clean cancellation (emits `cancelled`) instead of killing the session. Windows has no way to deliver a signal to a specific child process, so the extension instead writes an in-band `{"type":"interrupt"}` line to the CLI's stdin. A dedicated background reader (`ReplStdinPump`) owns stdin for the life of the session specifically so this line is acted on the instant it arrives — cancelling whatever turn is active — rather than waiting for the main loop to next read a line at a turn boundary, which would leave a mid-stream interrupt sitting unread until the turn finished on its own.

**First-time setup**

If `~/.fuseraft/settings.json` is missing or incomplete, `fuseraft repl` runs an interactive setup wizard before starting the session. It prompts for a provider URL and API key (leave the key blank for Ollama), tests the endpoint's model listing (`GET {endpoint}/models`, falling back to Ollama's `GET {endpoint}/api/tags`), and lets you pick a model from the live results — falling back to a free-typed model ID if neither endpoint responds. Settings are saved after the first successful reply — the wizard only ever fills in the `provider` section; the API key goes into the OS keychain, never the file. Use `/provider setup` to reconfigure at any time.

`~/.fuseraft/settings.json` also holds sampling defaults, other REPL startup defaults, MCP servers, a global telemetry default, and skill-curation settings — see [`fuseraft settings`](#fuseraft-settings) below for the full picture and how to edit it from the command line.

**Custom and enterprise providers** — the wizard accepts any OpenAI-compatible endpoint. Supply the full base URL (e.g. `https://chat.mycompany.com/openai/`); if the endpoint exposes a models listing you can pick from the live results, otherwise type the model ID manually, including non-standard formats such as AWS Bedrock deployment IDs (`anthropic.claude-sonnet-4-6-20250929-v1:0`). When both a custom endpoint and an API key are provided, auto-detection is skipped entirely and the endpoint is treated as OpenAI-compatible.

See [Getting Started — Set your API key](getting-started.md#set-your-api-key) and [Security — API key storage](security.md#api-key-storage) for more detail.

**Model resolution order**

1. `--model` flag (if passed)
2. `provider.modelId` in `~/.fuseraft/settings.json` (if the config is complete)
3. First provider with an API key in the environment (fallback auto-detection):

| Environment variable | Default model |
|---------------------|---------------|
| `ANTHROPIC_API_KEY` | `claude-sonnet-5-5` |
| `OPENAI_API_KEY` | `gpt-6.2-sol` |
| `XAI_API_KEY` | `grok-4.7` |
| `GOOGLE_AI_API_KEY` | `gemini-helium` |
| `MISTRAL_API_KEY` | `mistral-small-latest` |
| `DEEPSEEK_API_KEY` | `deepseek-flash` |

`--model` alone only overrides the model for that session. Add `--save` to also write it to `~/.fuseraft/settings.json` as the new default (e.g. `fuseraft repl --model claude-sonnet-5-5 --save`).

`--endpoint` and `--provider` point one session at a different connection, e.g. a local Ollama or a gateway, without touching the config: `fuseraft repl --model llama3.1:8b --provider ollama --endpoint http://gpu-box:11434`. Giving either one replaces both of the config's values, so the config's endpoint is never called as another provider. With only `--endpoint`, the model ID's prefix picks the provider, or an OpenAI-compatible API is assumed when it doesn't match one. Neither is ever saved, even with `--save`; `/provider` (re)configures the connection interactively and replaces them.

In `--vscode` mode (how fuseraft-web and the VS Code extension run the REPL), `--model` plus `FUSERAFT_API_KEY` is a complete setup without a `~/.fuseraft/settings.json`.

**Built-in tools**

Unless `--no-tools` is passed, the REPL gives the model access to a curated core set — the
common, low-risk operations that cover a typical session (read, edit, search, status, commit):

| Plugin | Tools |
|--------|-------|
| FileSystem | `read_file`, `write_file`, `patch_file`, `edit_notebook` (cells of a `.ipynb`; added in v1.54.0), `get_file_summary`, `list_files`, `grep_file`, `get_file_info`, `inspect_file`, `create_directory`, `delete_file`, `move_file` |
| Shell | `shell_run`, `shell_run_script`, `shell_get_env`, `shell_set_env`, `shell_which`, `shell_get_working_directory` |
| Search | `search_content`, `search_symbol`, `search_callers` |
| Git | `git_status`, `git_diff`, `git_log`, `git_show`, `git_blame`, `git_branch_list`, `git_add`, `git_commit`, `git_stash_list` |
| Todo | `todo_write`, `todo_read` — self-directed checklist the model uses to plan and track multi-step work within the session (in-memory only, not persisted). |
| Ask | `ask_user` — asks you a multiple-choice question when the model is blocked on a decision only you can make (see [Ask](plugins.md#ask)). Offered in an interactive terminal and in the VS Code panel; not offered with piped stdin or to subagents. |
| Settings | `settings_list`, `settings_set` — reads and changes your global settings, or this project's (`scope: project`), with the same keys as [`fuseraft settings set`](#fuseraft-settings), when you ask in plain words. Every change is shown to you and needs your yes, even under `--yolo` or `/hitl off` (see [Settings](plugins.md#settings)). Not offered with piped stdin or to subagents. |
| Subagent | `subagent_explore`, `subagent_locate`, `subagent_delegate` — the same tools behind `/explore`, `/locate` and `/delegate` (see below), also callable by the model directly mid-turn; `subagent_explore_many` runs up to 4 read-only explorations at the same time (`subagent.maxParallelExplores` changes the number); `subagent_run` appears too when [custom subagents](subagents.md) are defined. Explore/locate are built from the full, unfiltered FileSystem/Shell/Git read tools regardless of whether `Extended` is enabled; delegate gets the same write-capable tool set as the main REPL agent (never the Subagent category, so it can't recurse). |
| WebSearch | `web_search`, when a search backend is available: a Brave or Tavily key, a SearXNG server, or the search a Claude model has on the Anthropic API (see [WebSearch](plugins.md#websearch) and `webSearch.provider`). Added in v1.54.0. |
| Lsp | `lsp_definition`, `lsp_references`, `lsp_hover`, `lsp_diagnostics` from the language servers in `lsp.servers`; offered only when that names one (see [Lsp](plugins.md#lsp)). Added in v1.54.0. |
| Session | `repl_session_get_context_status`. The diagnostic tools (`repl_session_current`, `repl_session_list`, `repl_session_read_event_log`, `repl_session_read_log`) go only to `/assist`; see [Session](plugins.md#session). |
| Skills | `load_skill`, `run_skill_script` (only when skills are installed — see [Skills](skills.md)) |

**Optional plugins** — not loaded by default; pass `--plugins <name>,<name>` (comma-separated) to enable them. Kept opt-in because every registered tool adds its schema to every request — a smaller default tool surface means smaller, faster requests and less chance of tripping a provider's tool-schema limits. Persist a set of plugins you always want with `fuseraft settings set repl.plugins <name>,<name>` — they're unioned with whatever `--plugins` passes for that invocation. Every chat still builds them, switched off, so `/tools enable Http` (or the tools menu in VS Code) can turn one on partway through a chat.

**Choosing tools.** `/tools disable` and `/tools enable` change the current chat; `/tools save` keeps that set for new chats, in `repl.plugins` and `repl.disabledTools` (whole categories such as `Shell` or `mcp:github`, or single tools such as `git_push`). `fuseraft settings tools` lists what new chats start with. In VS Code, the tools count on the chat's status line opens a menu with a switch for each category and tool, and the settings panel has the same switches for new chats.

| Plugin | Tools |
|--------|-------|
| `Extended` | The rarer/destructive half of FileSystem, Shell, and Git: `delete_directory`, `copy_file`, `set_permissions`, `save_file_summary`, `list_directory`; `shell_get_session_temp_dir`, `shell_run_background`, `shell_get_job_status`, `shell_get_job_output`, `shell_kill_job`; `git_checkout`, `git_create_branch`, `git_init`, `git_is_inside_work_tree`, `git_is_repo_root`, `git_push`, `git_pull`, `git_stash`, `git_stash_pop`, `git_reset`, `git_rebase`. |
| `Documents` | `document_extract_text`, `document_get_info`, `document_list_sheets`, `document_get_sheet` (read PDF, Word, PowerPoint, Excel, OpenDocument, email, RTF, HTML and CSV files); `write_docx` (a Word document from Markdown, with images), `write_xlsx` (a workbook from rows, with column formats such as currency and percent, dates and `=` formulas), `write_pptx` (a 16:9 deck from titles, bullets and images). A write is approved like `write_file`, showing the document's text before and after, and needs nothing installed. On in `--profile work`. Added in v1.50.0. |
| `Http` | `http_get`, `http_post`, ... |
| `Browser` | `browser_open`, `browser_click`, `browser_type`, `browser_text`, `browser_screenshot`, `browser_console`, `browser_close`: a headless Chrome for testing web apps, with `http_get`'s host policy on every request the page makes. See [Browser testing](browser.md). Added in v1.54.0. |
| `Changes` | `changes_read`, `changes_read_latest` |
| `Chatroom` | `chatroom_send`, `chatroom_read` |
| `SessionContext` | `session_context_read`, `session_context_write` |
| `Scratchpad` | `scratchpad_write`, `scratchpad_read`, `scratchpad_read_all`, `scratchpad_search`, `scratchpad_delete` |

**Forced evidence collection** — when a message looks like an identify/locate/find-style question ("locate X", "where is Y", "which file...", "does Z exist"), the REPL forces at least one tool call before the model may answer, instead of letting it answer from memory. This applies only to that one turn; it does not affect unrelated questions.

When the model invokes tools, the spinner label updates live to show the accumulating chain:

```
⠋ conjuring…  read_file → grep_file → write_file
```

Once the model begins streaming its response, the spinner clears and a compact summary of all tools called this turn is printed before the reply:

```
  ⚙  read_file → grep_file → write_file
assistant:
…
```

Use `/tools` to see the full list at runtime.

**Shell escape**

Prefix any line with `!` to run it as a real shell command without leaving the REPL for another terminal — e.g. `!git status`, `!npm test`. The child process inherits the console's stdio directly, so interactive programs (`less`, `vim`, `ssh`, an installer prompt) and live-streaming output work exactly as they would in a real terminal, and a Ctrl+C during the command interrupts it without ending the REPL session. The command and its output are never added to conversation history — the model never sees it. In the full-screen REPL and the VS Code panel the output is written into the conversation as it arrives instead, and the command gets no input, so run interactive programs from a terminal (`fuseraft --plain`); the panel's Stop button interrupts it.

| Command | Description |
|---------|-------------|
| `!<command>` | Run `<command>` in a shell. Not sandboxed, not gated by `/hitl` — this is you running a command directly, not the model. |
| `!!` | Repeat the last `!` command |
| `!cd <dir>` | Change the shell escape's working directory. Persists across later `!` commands (each still runs in its own process, so a plain `!cd` inside a compound command like `!cd foo && ls` would not persist — only a bare `cd` is special-cased). |
| `!cd` | `cd` to your home directory |
| `!cd -` | `cd` to the previous shell-escape directory |

**Slash commands**

| Command | Description |
|---------|-------------|
| `/help` | Show the everyday commands and what `@`, `$` and `!` do. `/help all` lists every command; `/help <topic>` one group of them (`chats`, `work`, `plans`, `agents`, `tools`, `safety`, `context`, `memory`, `output`, `shell`, `yours`); `/help <command>` one command. A mistyped command or topic suggests the one meant. |
| `/sessions` | List resumable REPL sessions with their IDs, model, turn count, age, and title, marking this chat. Continue one here with `/switch <id>`, or start fuseraft with `--resume <id>`. |
| `/title [name]` | Name the chat. The title is saved with the session and shown by `/sessions` and the VS Code Chats list, which otherwise shows the chat's first message. `/title` alone shows the current title; `/title --clear` removes it. `/clear` starts a new chat, which has none. Without one, a chat is named automatically from its first prompt and reply — one short extra model call, made in the background on `memory.model` if set, and never repeated — and `/title --clear` falls back to that name. `fuseraft settings set repl.autoTitle false` turns this off. Unlike other commands, `/title` doesn't wait for a running reply to finish — it takes effect at once. |
| `/fork` | Snapshot the current session to a new ID. The snapshot is saved immediately; the current session continues unchanged. Use `fuseraft repl --resume <id>` to open the fork later. |
| `/fork switch` | Fork and immediately become the fork. The original session is already checkpointed on disk; the live session continues under the new ID. |
| `/switch <id>` | Save the current session and load another saved session in its place. History, turn counter, model (if different), and plan state are all restored, and the session's most recent turns are re-displayed (see `repl.resumeReplayTurns`). A session that ran in another directory isn't loaded; `/switch` prints the `cd … && fuseraft --resume <id>` that resumes it there. Use `/sessions` to find IDs. |
| `/conversation` | List all turns in memory with 1-based turn numbers and a one-line preview of each user message and assistant response. Use this to find the right turn number before running `/rewind`. |
| `/rewind <n>` | Keep turns 1…n and discard all later turns. Turn count is the number of User messages currently in memory. Clamps safely — passing a number larger than the current turn count is a no-op. |
| `/rewind -<n>` | Step back n turns from the current position (relative rewind). `/rewind -1` drops the last turn; `/rewind -99` clamps to 0 and clears all turns. |
| `/retry` | Resend your last message, for when the reply was poor |
| `/clear` | Start a new chat, as New Chat does in VS Code. The current chat is saved first and stays in `/sessions` and the VS Code Chats list — `/switch <id>` (or Continue on the new chat's start screen in VS Code) goes back to it. The new chat has a new session ID, an empty history (the system prompt is kept), no title, an empty todo list and plan, and fresh token counts. Also clears the terminal and redraws the startup banner, unless `--no-banner` was passed at launch (in which case it just prints a confirmation line). |
| `/compact` | Ask the model to summarise everything older than a recent verbatim tail into a handoff document, then replace history with `[system, summary, ...recent turns]`. The system prompt, tools/skills catalog, and the most recent turns (~20% of the context budget by default — `repl.compactPreserveTailRatio` — kept as whole turn-groups) are preserved as-is; only the older portion is folded into the summary. Declines with a message rather than mutating history if there's nothing old enough to summarise, or if the result wouldn't actually be smaller. Facts the assistant stated without a backing tool call are tombstoned as `[UNVERIFIED ASSUMPTION: ...]` rather than carried forward as established facts. Use this when context is filling up but you want to continue in the same session. The same logic fires automatically at 75% of the context budget (`repl.autoCompactThreshold`) unless disabled — see "Compacting a session" below. |
| `/compact <focus>` | Same as `/compact`, but passes a focus hint to the model so the summary is tailored toward the next task (e.g. `/compact fix the auth bug next`) |
| `/history` | Show a condensed view of the conversation (role + preview of each message) |
| `/replay [n\|all]` | Re-display the last `n` turns in full — your message, a one-line summary of the tools used, and the agent's rendered reply. Defaults to `repl.resumeReplayTurns` (3 if unset or 0); `all` shows every turn still in memory. This is the same view shown automatically when a session is resumed. Internal messages (self-correction nudges, plan-step summaries, `/run` results, the `/compact` summary) are left out. |
| `/system` | Print the current system prompt |
| `/system <prompt>` | Replace the system prompt for the rest of the session |
| `/skills` | List the skills the chat can use, with what changed since you last looked. A skill installed, edited or removed during a chat is picked up on its own: fuseraft scans the skill folders again before each message and when a skill tool runs, and tells the model in a note after your message. `/skills reload` scans now. Added in v1.50.0. |
| `/tools` | List the chat's tools grouped by category, with enabled/disabled status. Tools turned off one at a time are marked `(disabled)`, restricted ones `(restricted)`; any active capability restrictions are listed underneath. |
| `/tools disable <category\|tool>` | Turn a whole category (`Shell`, `Git`, `mcp:github`, …) or one tool (`git_push`) off for this chat |
| `/tools enable <category\|tool>` | Turn it back on. Optional plugins (`Http`, `Extended`, `Scratchpad`, …) can be turned on mid-chat this way too. A tool in a category that's off stays unavailable until the category is on. |
| `/tools save` | Make new chats start with the tools this chat has on now (writes `repl.plugins` and `repl.disabledTools`) |
| `/tools reset` | Put this chat's tools back to the saved defaults |
| `/tools restrict <plugin> <tag…>` | Allow only tools tagged with one of `<tag…>` for that plugin (e.g. `/tools restrict Git read`), using the same capability vocabulary as orchestration's [`capabilities`](configuration.md#capabilities) |
| `/tools unrestrict <plugin>` | Remove a plugin's capability restriction |
| `/undo` | Revert files written, patched, copied, moved, or deleted in the most recent turn. Repeatable — walks back one turn at a time. Only affects the filesystem; use `/rewind` to also roll back conversation history. |
| `/init [notes]` | Explore the project and write its instructions file (`AGENTS.md`, or the first of `instructions.files`), or improve the one already in this folder. The model reads first, then writes, and the write shows its diff for your approval like any other. Words after it are extra notes for the file. *Added in v1.54.0.* |
| `/style [name]` | List the output styles, or switch this chat to one: `default`, `concise`, `explanatory`, `learning`, or yours in `~/.fuseraft/styles/` or `.fuseraft/styles/`. `repl.outputStyle` sets new chats'. See [REPL — Output styles](repl.md#output-styles). *Added in v1.54.0.* |
| `/delegate --background [--approve edits\|all\|read-only] <task>` | Hand the task to a `fuseraft exec` run in its own git worktree and keep chatting; you're told at the next prompt when it finishes. *Added in v1.54.0.* |
| `/tasks [id]`, `/tasks drop <id>` | List background tasks, show one's reply and changed files, or stop one and remove its worktree. *Added in v1.54.0.* |
| `/apply <id>` | Put a finished background task's changes in your working tree (staged, not committed) and remove its worktree. *Added in v1.54.0.* |
| `/cost` | Show this chat's tokens (from cache, written to cache, uncached, output) and what they cost at list prices; see [Prices](#fuseraft-settings). The status line shows the running cost too. *Added in v1.54.0.* |
| `/diff [path]` | Show the uncommitted changes (staged, unstaged and new files), or one path's, without asking the model. *Added in v1.54.0.* |
| `/review [--staged\|--base <ref>\|--commit <sha>] [focus]` | Review a change with a read-only subagent and list its findings, most severe first, each with `path:line`. With no target it reviews the uncommitted changes, or the branch against the default branch when there are none. Words that aren't flags say what to focus on. Your next message carries the findings, so "fix 1 and 3" works. Rules in `.fuseraft/review.md` (the project's) and `~/.fuseraft/review.md` (yours) are added to every review. Under [`fuseraft exec`](#fuseraft-exec) the review is the reply: `fuseraft exec "/review --base main"`. *Added in v1.54.0.* |
| `/copy [code]` | Copy the last reply to the clipboard as the Markdown the model wrote, or with `code` one of its code blocks without the fences (pick one when there are several). Uses OSC 52, which works over SSH and in most terminals (in tmux, `set -g set-clipboard on`), plus `wl-copy`, `xclip`, `xsel`, `pbcopy` or `clip.exe` when one is there. |
| `/theme [name]` | Full-screen REPL: list color themes, switch to one for this session, or `/theme save <name>` to write the current colors to `~/.fuseraft/themes/<name>.json`. |
| `/dock [top\|bottom]` | Full-screen REPL: show where the prompt is, or move it and the status line to the top or bottom of the screen for this session. |
| `/mcp` | List MCP servers connected this session and their tools |
| `/mcp add` | Interactive wizard to connect an MCP server (stdio or HTTP). Persists to the `mcpServers` section of `~/.fuseraft/settings.json` so it reconnects automatically on future REPL launches. |
| `/mcp add --session-only` | Same as `/mcp add`, but don't persist past this session |
| `/mcp enable <name>` / `/mcp disable <name>` | Turn a saved server on or off, in this chat and in `~/.fuseraft/settings.json` (its `enabled` field). Off stops its process and drops its tools; on connects it again. `/mcp` lists servers that are off. A project's or the launcher's server can't be switched here. Added in v1.52.0 |
| `/mcp log <name>` | Show the last 200 lines a stdio server wrote to stderr, which is where servers write their own logs; also kept for Ctrl+O |
| `/mcp reconnect <name>` | Connect a server again with the settings it was connected with — saved or `--session-only` — after its process exited or its connection dropped. `/mcp` marks such a server `not running` |
| `/mcp remove <name>` | Disconnect a server (closing its connection immediately, not just at session end), stop offering its tools, and delete it from `~/.fuseraft/settings.json` — also clears any cached OAuth token for it. |
| `/mcp login <name>` | (Re)connect a saved server by name — e.g. one that failed to auto-connect at REPL startup. Reuses a still-valid cached OAuth token if present; run `/mcp logout` first to force a fresh browser login. |
| `/mcp logout <name>` | Clear a saved OAuth-configured server's cached token and disconnect it, without removing it from the saved config — `/mcp login <name>` (or the next REPL launch) will prompt for a fresh login. No-op message if the server isn't configured for OAuth. |
| `/plan <task>` | Ask the model to produce a structured JSON plan (no tool calls). Each step has a description, an expected tool name, and an optional expected artifact path. |
| `/plan` | Show the currently stored plan |
| `/execute` | Run each plan step as a separate turn. After each step the REPL verifies postconditions (tool called, artifact created) and halts with a warning if a step fails. |
| `/resume` | Retry the halted step and continue the remaining steps as-is. Use this after manually fixing the issue. |
| `/recover` | Inject a failure context hint into the step prompt and retry from the halted step. The agent is told which tool was expected, which tools were actually called, and why the step failed — giving it a better chance of self-correcting. |
| `/assist` | Diagnose a stalled or broken conversation. A subagent reads the history, identifies the root cause, and injects a corrective instruction to redirect the REPL agent. |
| `/goal [--max N] <objective>` | Work until an independent audit confirms the objective is provably met. After each turn a separate tool-less model call reads the transcript, and anything the agent only *claims* counts as unverified; if something is missing the agent is re-prompted with exactly what. Stops on `complete`, `paused` (needs your input), `not verified` (budget of `N` audits, default 5 or `goal.maxIterations`, max 50), `token budget reached` (`goal.maxTokenBudget`), `stalled` (same gap 3 audits running), `interrupted` (Ctrl+C) or a failed audit. See [REPL — `/goal`](repl.md#working-until-its-really-done-goal). |
| `/goal resume [--max N]` | Pick up the last goal that did not complete, with a fresh audit budget (the same `N` it had, unless `--max` gives a new one). The goal is saved with the session, so this also works after `--resume` or `/switch`. A goal that is `paused` on a question doesn't need this: your next plain message answers it and continues the goal (the agent may ask again if the answer doesn't settle it). |
| `/goal drop` | Forget the last goal, so the next message is an ordinary turn instead of the answer to a paused goal. |
| `/image <path>… [message]` | Send one or more images (PNG, JPEG, GIF, WebP — up to 8, 20 MB each) with a message. Quote paths containing spaces; with no message the model is asked to describe the image. An inline `@shot.png` in an ordinary message attaches it too. Needs a vision-capable model. See [REPL — Images](repl.md#images). |
| `/memory` | List all stored memories (name, type, description) |
| `/memory list` | Same as `/memory` |
| `/memory show <name>` | Show the full body of a stored memory |
| `/memory delete <name>` | Delete a stored memory by name |
| `/memory save` | Extract memories from the current session and save them now (also runs automatically on `/exit` when `memory.autoSave` is on) |
| `/paste` | Enter multi-line paste mode; type `.done` on its own line to finish. The full-screen REPL takes a multi-line paste in its prompt directly, so there it only says so |
| `/save` | Save a Markdown transcript to `repl-<sessionId>.md` in the current directory: every message, and every tool call with its arguments and the start of its result (the first 20 lines or 2,000 characters; arguments are cut only past 100 lines or 10,000 characters, and each cut says how much it shows). Messages fuseraft sent the model on its own are labelled; the system prompt is left out. The model's reasoning, when the chat kept it, is quoted before the reply it led to (*added in v1.53.0*) |
| `/save <file>` | Save the transcript to a specific file. `~/` at the start is your home directory. |
| `/last` | Print the last reply again. |
| `/snapshot` | Write a full debug snapshot of the current session state — metadata, active modes, context stats, tool inventory, plan state, and full message history — to a timestamped JSON file in `/tmp/fuseraft/`. Prints the file path on completion. |
| `/context` | Show context window usage: token count vs. budget, explicit budget label, completed turn count, per-role message counts, per-category breakdown, delta since last check, and projected turns remaining after 2+ turns. The headline token count uses the real size the provider reported for the most recently completed turn's opening request when available, falling back to a char-based estimate before the first turn or when the provider never reports usage (e.g. Ollama); the per-category breakdown always stays estimated. Also shows cumulative session usage — actual input/output tokens reported by the provider across every LLM call so far, summed across tool-call round trips since the chat started (not reset by `/rewind` or `/compact`; `/clear` starts a new chat, so it starts again), plus a cumulative cache-read count when the provider reports prompt-cache hits (native Anthropic Messages API, and OpenAI-compatible providers that report `cached_tokens`) |
| `/events` | Show event stats for the current session: turns, total tool calls, per-turn tool breakdown, top tools by frequency, and total plus per-turn actual input/output tokens (real provider-reported usage, shown only for turns where the provider reported it) |
| `/events stats` | Same as `/events` |
| `/explore <query>` | Run a subagent exploration loop over the codebase and return a prose summary. The subagent uses read-only tools and runs in an isolated context with no shared history from the main session. |
| `/locate <symbol>` | Run a subagent symbol lookup and return a `path:line` result. Faster and more targeted than `/explore` for single-symbol lookups. |
| `/agents` | List your [user-defined subagents](subagents.md) (Markdown files in `.fuseraft/agents/` or `.agents/agents/`) with scope, model and tools, plus any problems found loading them. |
| `/agent <name> <task>` | Run one of your subagents directly on a task and show its report. The model can also call them itself through the `subagent_run` tool. |
| `/run <task>`, `/run <file>` | Give the task (or a task read from a file) to a team with `fuseraft run`, and add the result to this chat as context. Asks which team file when there are several |
| `/safe-mode` | Show current safe mode status |
| `/safe-mode on` | Block Shell, Git, and Http tools by owning plugin (including those in the Extended bucket), and MCP tools their server doesn't mark read-only (`readOnlyHint`) |
| `/safe-mode off` | Restore tool categories to their state before safe mode was enabled |
| `/sandbox` | Show where files and shell commands are confined: the folders the tools may use, and whether commands run in a container (its image and why, network, status) |
| `/hitl` | Show current HITL (human-in-the-loop) mode status |
| `/hitl on` | Require y/N approval before each shell run, and before every FileSystem write/delete, Git write, or write-ish Http call |
| `/approvals [clear]` | List the "always" and "never" answers given to HITL approvals, saved for this directory and for this session only; `clear` forgets them all |
| `/hitl auto` | Like `on`, but shell commands that are provably read-only (`ls`, `git status`, `grep`, `git log \| head`, …) run without asking. Everything that can change something — including every FileSystem write, Git write, and write-ish Http call — still asks. See [Read-only auto-approval](#read-only-auto-approval-hitl-auto) |
| `/hitl smart` | Like `on`, but a small model lets through calls a built-in rule finds safe (reads, builds, tests, project edits) and asks about the rest, with its reason. See [Approval policy](#approval-policy-hitl-smart-hitl-policy) |
| `/hitl policy [<rule> \| off]` | The same with your own rule in plain words; with no rule, shows the current one; `off` removes it |
| `/hitl off` | Run those calls without approval again ("never" answers still block) |
| `/adversarial` | Show adversarial mode status |
| `/adversarial on` | Enable a critic agent that reviews each `/execute` step after postconditions pass, and every free-form response. The critic judges whether the response was correct, grounded in actual tool output, and complete — halting the plan on a step rejection, or injecting one correction turn on a free-form rejection. |
| `/adversarial off` | Disable the critic agent |
| `/provider` | Show the current model, endpoint, and API key store |
| `/provider setup` | Reconfigure provider URL and API key, then pick a model from the live provider list; saves immediately |
| `/model` | Show current model and reasoning effort |
| `/model <id>` | Switch to a different model without clearing history |
| `/model <id> <effort>` | Switch model and set reasoning effort in one step (e.g. `/model grok-4.3 low`) |
| `/models` | List all models available from the current provider. Highlights the active model. |
| `/reasoning` | Show current reasoning effort |
| `/reasoning <effort>` | Set reasoning effort for the current model. Accepted values are provider-specific (common: `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`) — fuseraft passes the value through as-is rather than validating against a fixed list. Injected as `"reasoning": {"effort": "..."}` in the request. |
| `/max-tokens <n>` | Cap the model's output to `n` tokens per response |
| `/max-tokens reset` | Restore the provider's default max output tokens |
| `/temperature <n>` | Set sampling temperature (`0.0`–`2.0`; lower is more deterministic) |
| `/temperature reset` | Restore the provider's default temperature |
| `/top-p <n>` | Set nucleus sampling top-p (`0.0`–`1.0`) |
| `/top-p reset` | Restore the provider's default top-p |
| `/seed <n>` | Fix the sampling seed for reproducible output (provider support varies) |
| `/seed reset` | Clear the sampling seed |
| `/exit` | End the session |

**Switching models and reasoning effort**

`/model <id>` switches the LLM mid-session without clearing history. `/reasoning <effort>` adjusts the reasoning depth of the current model without switching it. Both can be combined: `/model grok-4.3 high` switches to grok-4.3 and sets high reasoning effort in a single command.

`/model` stays on the session's connection, the server `/models` lists, when that connection was named: an endpoint or provider in `~/.fuseraft/settings.json`, `--endpoint` or `--provider`, or a key a host injected. Only the model changes, so a gateway can switch to any model it serves, including other vendors'. `/model` moves to another provider, such as from `claude-sonnet-5-5` to `gpt-6.2-sol`, when the connection came from the model's name (no endpoint or provider set), or when the connection is a vendor's own API and the new model is another vendor's: `api.x.ai` serves no Claude model, so `/model claude-sonnet-5-5` goes to Anthropic. A host-injected key never moves. It then uses that provider's own key: the one saved for its endpoint, or its environment variable (`OPENAI_API_KEY`). The current key never goes along.

Reasoning effort support and accepted values vary by provider and model — e.g. xAI `grok-4.3` accepts `none` / `low` / `medium` / `high`, and some newer models add finer tiers like `minimal` or `xhigh`/`max` for the low and high ends. `none` disables thinking tokens entirely for fast structured output; the highest tier a model supports uses maximum reasoning for complex tasks. The level is injected at the HTTP layer — no provider-specific SDK support is required, so the same mechanism works for any model that accepts a top-level `reasoning` object. fuseraft does not validate the value against a fixed list, so new provider tiers work without a CLI update; an unsupported value is rejected by the provider's API.

**Sampling knobs (`/temperature`, `/top-p`, `/seed`)**

These three, along with `/max-tokens`, are runtime settings applied to every request's `ChatOptions` for the rest of the session (or until changed again). A session starts from the `sampling` defaults in `~/.fuseraft/settings.json`, if any are set (`fuseraft settings set sampling.temperature 0.7`, etc. — see [`fuseraft settings`](#fuseraft-settings)); these four commands only ever change the *current session's* values in memory and never write back to that file. Run with no argument to see the current value; `reset` clears it back to the provider's default (unset for `/seed`, since there's no "default" seed to restore). Some models reject `temperature` or `top_p` outright (e.g. reasoning models tuned to always sample at a fixed setting) — the provider's error surfaces immediately on the next turn if so.

This is distinct from `fuseraft run`, where `temperature` is set per-model in the team file's `models` registry (see [`fuseraft run`](#fuseraft-run) above) — the REPL has no equivalent registry and does not read that file.

**Connecting an MCP server (`/mcp`)**

`/mcp add` opens the same style of interactive wizard as `/provider setup`: pick a transport (`stdio` or `http`), supply the command, arguments and any environment variables (stdio) or URL (http), and fuseraft connects immediately and registers the server's tools under an `mcp:<name>` category — available to the model on the very next turn.

```
3> /mcp add
Add MCP server
Server name           › filesystem
Transport             › stdio
Command               › npx
Arguments             › -y @modelcontextprotocol/server-filesystem /tmp
Environment variables ›
Connecting to 'filesystem'…
Connected 'filesystem' — 8 tool(s) available.
Saved — will reconnect automatically on future REPL sessions.
```

By default the server is saved to the `mcpServers` section of `~/.fuseraft/settings.json` (`fuseraft settings show` lists connected server names) and reconnects automatically the next time you start `fuseraft repl` in any directory — pass `/mcp add --session-only` to skip persistence for a one-off connection. Environment variables are saved as typed, so give a secret as a `${ENV_VAR}` token (`DB_PASSWORD=${PROD_DB_PASSWORD}`) rather than its value; the token is filled in from fuseraft's own environment each time the server starts. A token whose variable isn't set is passed as empty, and the REPL warns which setting and variable when it starts the server. `/mcp` lists what's currently connected; `/mcp remove <name>` disconnects a server immediately and deletes it from the saved config. When a server's error points at its log, `/mcp log <name>` shows what it wrote to stderr. If a server stops mid-session (its process exits, or its connection drops), the model is told so on its next call to one of its tools, rather than a bare "Function failed", and asked not to keep calling them; `/mcp` marks the server `not running`, and `/mcp reconnect <name>` connects it again without going through `/mcp add`.

For an `http` server, `/mcp add` also asks how to authenticate: a static header (API key or bearer token — supports `${ENV_VAR}` tokens) or OAuth (opens your browser to authorize; see [MCP Integration — OAuth login](mcp.md#oauth-login)). For an OAuth-configured server, `/mcp login <name>` reconnects it (e.g. after it failed to auto-connect at startup), reusing a cached token if one is still valid; `/mcp logout <name>` clears the cached token and disconnects without forgetting the server's config, so the next `/mcp login` (or REPL launch) prompts for a fresh login.

Servers saved before this file was sectioned lived in a standalone `~/.fuseraft/repl-mcp-servers.json` — it's folded into `~/.fuseraft/settings.json` and deleted automatically the next time any `fuseraft` command runs, no action needed.

This is the REPL's interactive alternative to hand-editing `mcpServers` in a team file — see [MCP Integration](mcp.md) for the config-file approach used by `fuseraft run`.

**Subagent model (`/explore`, `/locate`, `/delegate`)**

By default, `/explore`, `/locate`, and `/delegate` (and their model-callable equivalents, `subagent_explore` / `subagent_locate` / `subagent_delegate`) run on the same model as the main REPL chat. Set `subagent.model` in `~/.fuseraft/settings.json` to run them on a different — e.g. cheaper or faster — model instead:

```bash
fuseraft settings set subagent.model gpt-6-luna
```

The model ID picks its provider by prefix (`gpt-*` → OpenAI, `claude-*` → Anthropic, …), using that vendor's own endpoint and the API key in that vendor's usual env var (`OPENAI_API_KEY`, `XAI_API_KEY`, …). A key that lives only in the OS keychain belongs to your *main* provider, so a recognized ID that isn't served by it needs `subagent.endpoint` (below) or that env var — otherwise the REPL refuses to start with `API key environment variable '…' is not set`. An ID the prefix table doesn't recognize — a gateway's own names, say `openrouter/some-model` — rides the REPL's main provider connection instead of failing. When the gateway serves a name the table *does* recognize (a LiteLLM proxy answering `gpt-6-luna`), point it there explicitly:

```bash
fuseraft settings set subagent.model gpt-6-luna
fuseraft settings set subagent.endpoint https://litellm.example/v1   # reuses the main provider's API key…
fuseraft settings set subagent.apiKeyEnvVar LITELLM_KEY              # …unless you name another
```

`subagent.provider` (`openai`, `anthropic`, …) overrides the detected provider. These three only take effect together with `subagent.model`; `""` clears each. See [`fuseraft settings`](#fuseraft-settings). This mirrors `subagentModel` in orchestration YAML (see [Agent configuration](configuration.md#advanced-agent-fields)), which does the same for `fuseraft run` agents.

**Subagent round caps and timeouts**

A subagent's loop is capped in *rounds* — one model call each, so tools it fires in parallel count once. `/locate` is fixed at 5 rounds; `/explore` defaults to 20 and `/delegate` to 40. Raise (or reset) them in `~/.fuseraft/settings.json`:

```bash
fuseraft settings set subagent.exploreMaxIterations 30
fuseraft settings set subagent.delegateMaxIterations 60
```

Each accepts 1–100, or `""` to go back to the default. A run that hits its cap stops with a `stopped after N rounds without finishing` notice and any partial output rather than passing itself off as done. Custom subagents set their own cap with `max_iterations` ([Subagents](subagents.md)); the orchestration equivalent is `subagentMaxToolCalls`.

Each subagent also has a wall-clock limit, separate from the round cap — on a slow model a run can hit the clock long before it runs out of rounds. Defaults are 8 minutes for `/explore`, 2 for `/locate` and 15 for `/delegate` (custom subagents use the `/delegate` limit):

```bash
fuseraft settings set subagent.delegateTimeoutMinutes 45
fuseraft settings set subagent.exploreTimeoutMinutes 15
fuseraft settings set subagent.locateTimeoutMinutes 5
```

Each accepts 1–240 minutes, or `""` to reset. A run that hits its limit reports `Subagent timed out after N minutes.`

`subagent_explore_many` runs up to 4 explorations at once. *Added in v1.52.0:* `subagent.maxParallelExplores` changes that, from 1 to 128. Each exploration is its own model loop, so a high number uses up tokens and your provider's rate limit quickly:

```bash
fuseraft settings set subagent.maxParallelExplores 16
```

**Prompt and status line**

In the full-screen REPL (the default at a terminal) you type at the `›` prompt at the bottom. Under it the status line shows the model, the turns finished so far, how full the context is (green, yellow when a turn like the last one would start compaction, red once past it), the chat's tokens and how many came from the cache, and the modes that are on:

```
›
grok-4.7 · 4 turns · 2% context · 148k tokens (85% cached) · hitl
```

With `--plain`, or when input or output is piped, the prompt is the number of the turn you're typing, with `[safe]`, `[hitl]` or `[safe·hitl]` in front when those modes are on:

```
[hitl] 2> your message here
```

After each reply, both show a line with the turn's number, its estimated tokens, the tool calls it made and how long it took:

```
  ── turn 1 · ~3,200 tok · 2 tools · 9s
```

**Shell/FileSystem/Git/Http write approval (`/hitl`)**

`/hitl on` gates every `shell_run`, `shell_run_script`, and `shell_run_background` call, every FileSystem write/delete tool, every Git write operation, the write-ish HTTP verbs, and every MCP tool whose server doesn't mark it read-only (`readOnlyHint`) behind the same y/N approval prompt `fuseraft run --hitl` uses (see [Shell/FileSystem/Git/Http write approval in `--hitl` mode](#human-in-the-loop-controls)):

```
[hitl] 2> delete the build artifacts and rerun the tests
⏸ Shell command requested:
  rm -rf dist/ && npm test
Allow? (y/N):  n
Command blocked.
```

```
[hitl] 3> update the config file
⏸ FileSystem action requested:
  write_file — /repo/config.json
Allow? (y/N):  y
Action allowed.
```

- **y / yes** — the call runs normally
- **a / always** — the call runs, and so does every later one the prompt's "always" covers (see below), without asking
- **v / never** — the call is blocked, and so is every later one the prompt's "never" covers, without asking (see below)
- **Enter / anything else** — the call is blocked; the agent receives `[DENIED]` and can try an alternative or ask what to do

In the full-screen REPL the prompt takes a single key, `Allow? [y]es [n]o [a]lways: commands using npm ne[v]er: commands using npm`, and Esc means no; keys typed just as it appears are ignored, so a `y` meant for your message never approves anything.

##### "Always" answers

The REPL offers "always" when it can say exactly what it would cover, and remembers the answer:

| Approval | "Always" covers | Kept |
|---|---|---|
| A shell command | Commands using the same programs (`npm install && npm test` → commands using `npm`); a later command is approved without asking only when every program in it is covered | Saved for the directory in `~/.fuseraft/approvals.json` |
| A shell command using an interpreter or shell (`python3`, `node`, `bash`, `eval`, `xargs`, `npx`, …) | The same, but these can run any code | This session only |
| `write_file` / `patch_file` inside the launch directory | All file writes there; seeing each diff is the point of asking, so it's never saved | This session only |
| A FileSystem action inside the launch directory (`delete_file`, `move_file`, …) | Every call to that action there | This session only |
| A Git, Http or MCP action (`git_commit`, `http_post`, `github.create_issue`, …) | Every call to that tool (for MCP, that tool on that server) | Saved for the directory |

"Always" isn't offered for a command it can't name with confidence: one that sets environment variables first (`LD_PRELOAD=… ls`), runs a program by path (`./build.sh`), or hides a command substitution in quotes. It is never offered for, and never answers, a prompt to grant a directory outside the sandbox. Hard denials (dangerous commands, credential files, deny rules) and the sandbox still apply to everything an "always" answer covers. The saved file belongs to you, so a cloned project can't grant itself anything. `/approvals` lists what's saved and what holds for this session; `/approvals clear` forgets all of it. Saved answers apply wherever the REPL asks, and the VS Code panel and fuseraft-web offer "always" and "never" too.

##### "Never" answers

"Never" is the other side of "always": answer `v` and the call is blocked, and so is every later call it covers, without a prompt. The agent gets `[DENIED]` each time, so it can look for another way or ask you.

| Approval | "Never" covers | Kept |
|---|---|---|
| A shell command that runs one program (`git push origin main`) | Every command using that program: in a chain or pipeline (`make && git push`), by path (`/usr/bin/git`), and named anywhere in a command that runs other code (`bash -c "git push"`, `eval`, `$(…)`, `python3 -c …`) | Saved for the directory |
| A FileSystem action inside the launch directory | Every call to that action there | This session only |
| A Git, Http or MCP action | Every call to that tool | Saved for the directory |

A "never" wins over any "always", and holds with HITL off (`/hitl off`, `--yolo`) too: it's a rule you set, not a prompt. It isn't offered for a command that runs several programs (it would be unclear which one you meant), for file writes, or for a sandbox grant. It can't see into a script file: `bash deploy.sh` runs whatever `deploy.sh` runs. `/approvals` lists "never" answers next to "always" ones, and `/approvals clear` forgets both.

##### Approval policy (`/hitl smart`, `/hitl policy`)

An approval policy is a rule in plain words that decides which calls you're asked about. Before a prompt is shown, a small model judges the call against it: if the rule clearly allows the call, it runs without asking; otherwise you're asked, with the model's reason above the prompt.

```
1> /hitl policy reading and running the tests is fine; anything that changes git history or leaves this machine needs me
Approval policy: reading and running the tests is fine; ...
1> push the fix
⏸ Shell command requested:
  git push origin fix/login
  policy: pushing sends commits to a remote repository
Allow? (y/N/a/v):
```

- `/hitl smart` uses a built-in rule: reading, inspecting, routine builds, tests and edits to the project are fine; anything that deletes data or is hard to undo, changes shared or remote systems, publishes, deploys or sends something, touches credentials or personal data, or affects many files at once asks.
- `/hitl policy <rule>` sets your own; `/hitl policy` shows it and `/hitl policy off` removes it. Either turns HITL on.
- `fuseraft settings set repl.approvalPolicy smart` (or a rule) makes it the default for every session.

The policy only ever **skips** a prompt:

- It runs only where you would otherwise be asked, so it never sees a call that a "never" blocks or that HITL lets through (`/hitl off`), and the hard denials and sandbox still apply first.
- It never answers a prompt to grant a directory outside the sandbox.
- If the check fails — no model, an error, a timeout after 30 seconds, a reply it can't read — you're asked.
- An "always" answer still skips the check entirely.

The check runs on `memory.model` when that's set (a cheap model is a good fit), otherwise on the chat's own model, and costs one small call per prompt it might skip. Each call it lets through is written to the session's event log as `approval_policy_allowed`, with the call and the reason, so `fuseraft log` shows what ran without you. A policy is guidance for a model, not a security boundary: use "never" answers, `/tools restrict` and deny rules for what must never happen.

##### Read-only auto-approval (`/hitl auto`)

Prompting for every `ls` and `git status` trains people to press `y` without reading, which is worse than a prompt that only appears when something can change. `/hitl auto` (or `fuseraft settings set repl.hitlAutoApproveReadOnly true` to make it the default) skips the prompt for a shell command only when it is **provably** read-only. The bar is high, and when in doubt it asks:

- Every simple command in it must be on a fixed allowlist — `ls`, `cat`, `head`, `tail`, `wc`, `grep`/`rg`, `find`, `sort`, `diff`, `stat`, `du`, `df`, `which`, `echo`, `date`, `jq`, checksums, and the read-only `git` subcommands (`status`, `diff`, `log`, `show`, `blame`, `branch` (listing), `tag` (listing), `remote -v`, `config --get`, `rev-parse`, `ls-files`, …). Pipelines and `;`/`&&`/`||` chains qualify only if *every* segment does.
- No flag may turn it into a writer or an executor: `find -exec`/`-delete`, `sort -o`, `rg --pre`, `git -c core.pager=…`, `git diff --output=…`, `date -s`, `uniq in out`.
- Any redirection to a file disqualifies it (`ls > out.txt`); `2>&1` and `/dev/null` are fine.
- An environment assignment disqualifies it (`LD_PRELOAD=… ls`, `PATH=./evil:$PATH; ls`), as does a command path that isn't a bare name or a system directory (`./ls` is not `ls`).
- A command substitution hidden inside quotes (`echo "$(rm x)"`) can't be inspected, so it isn't auto-approved.

"Read-only" is about side effects, not secrecy, and it is checked *after* the hard denials: a read-only command that names a `.env` or a credentials file, or that leaves the sandbox, is still denied first, so auto mode can't be used to read a key. `/hitl on` withdraws the auto-approval again. Auto mode is REPL-only; `fuseraft run --hitl` is unchanged.

HITL mode is **on by default** and toggles instantly — no need to restart the session or wait for the next tool-schema rebuild. `/hitl off` disables it for the rest of the session, or launch with `--yolo` to start with it already off. Unlike `--hitl` in `fuseraft run`, the REPL's `/hitl` has no "pause after every turn" behavior, since the REPL is already interactive turn-by-turn. Read-only tools (`read_file`, `git_status`, `http_get`, …) are never gated; use `/safe-mode` to disable whole categories outright, or `/tools restrict` below for a finer-grained lock.

The REPL also sandboxes FileSystem/Shell/Git/Search to the launch directory (plus any `--include` roots) by default. (The grant prompt below is only for the *sandbox boundary*. A path that matches a [deny rule](security.md#a-deny-rule-is-never-a-prompt) — `.env`, a credentials file — is never offered for approval.) For most tools a path outside it is rejected outright; for the FileSystem read/write surface, a denied path instead offers a HITL prompt to grant it on the spot for the rest of the session — see [Filesystem sandbox](security.md#filesystem-sandbox) for exactly which tools and how the grant persists. `--yolo` removes this sandbox too.

Safe mode itself (`/safe-mode`, distinct from HITL) is off by default; engage it on every REPL launch with `fuseraft settings set repl.safeMode true` (skipped in VS Code/JSON-bridge mode, and skipped under `--yolo`) instead of typing `/safe-mode on` each session.

**Capability restriction (`/tools restrict`)**

`/safe-mode` and `/tools disable` work at the category level — a category is either fully on or fully off. `/tools restrict <plugin> <tag…>` is finer-grained: it filters a plugin's tools down to only those tagged with one of the given capability tags, using the exact tag vocabulary and enforcement function (`PluginCapabilityMap.IsAllowed`) that orchestration's per-agent [`capabilities`](configuration.md#capabilities) config is filtered through.

```
1> /tools restrict Git read
Restricted Git to: read
1> commit these changes
◆ I don't have a git_commit tool available.
1> /tools unrestrict Git
Restriction on Git removed.
```

- `/tools restrict <plugin> <tag> [tag2 …]` — e.g. `/tools restrict Git read` leaves `git_status`/`git_diff`/`git_log`/… available but removes `git_commit`/`git_push`/`git_reset`/… from the model's tool schema entirely (not a runtime approval prompt — the tool is simply absent)
- `/tools restrict` with no arguments shows active restrictions
- `/tools unrestrict <plugin>` removes a plugin's restriction
- Run `/tools restrict` with no arguments to see which plugin names have capability tags at all (`FileSystem`, `Shell`, `Git`, `Http`, `Json`, `Document`, `Search`, `Changes`, `Scratchpad`, `Chatroom`, `Probe`, `CodeExecution`) — plugins without fine-grained tags (`Todo`, `Subagent`, MCP servers, …) can only be turned on or off via `/tools disable`/`/tools enable`, not restricted by tag

**Owning-plugin filtering reaches across category buckets.** Both `/tools restrict` and `/safe-mode` filter per-tool by which plugin actually owns the tool (`PluginCapabilityMap.GetPlugin`), not only by which REPL tool-category dictionary key currently holds it. That distinction matters once `--plugins Extended` is enabled: `git_push` and `shell_run_background` live in the `Extended` category, not `Git`/`Shell`, but both commands still block them. `/safe-mode` leaves FileSystem-owned Extended tools (e.g. `delete_file`) alone; use `/tools restrict FileSystem …` when you need that lock too.

**Input and line editing**

On a terminal the REPL is full screen: the conversation scrolls above a prompt editor, and a status line at the bottom shows the model, the turn, how full the context is, and the active modes, with a spinner and the time so far while a turn runs. The context percentage is green while auto-compaction is out of reach, yellow when a turn as big as the last one would reach it, and red once it's past. Replies are styled as Markdown as they stream in (headings, bold, lists, quotes, links, tables fitted to the screen, and code blocks highlighted for the languages VS Code knows). Each tool call shows as one line (`↳ read_file src/app.py`), a failing one adds its first line of output, a subagent's calls are nested under it and tagged with its name, and each changed file shows as `✎ path +added -removed`. The model's thinking, when the provider streams it, shows dimmed under a `∴` and folds into one line once the model moves on.

You can type while a turn runs. A message joins the running turn: the model reads it right after its current tool calls, so you can correct course mid-turn. If the turn ends before that, the message starts the next turn, or joins the next turn of a `/goal` run. A `/command` or `!command` waits until the turn ends, shown above the prompt as `queued › /command`; ↑ on an empty prompt takes the last one back to edit or delete. Cancelling the turn with Ctrl+C drops what was queued. Approvals (`Allow? [y]es [n]o`), `ask_user` questions, and the prompts of `/mcp add` and `/provider setup` take the prompt's place; keys typed just as one appears are ignored, so a `y` meant for your message never approves anything. When the session ends, the conversation is printed to the terminal so it stays in the scrollback.

The prompt's keys can be rebound in `~/.fuseraft/keybindings.json`, and `repl.editorMode vim` gives it vim's normal and insert modes. See [REPL — Keys and vim mode](repl.md#keys-and-vim-mode). *Added in v1.54.0.*

Naming a file or directory with `@` hands it to the model with your message (`why does @src/parser.py reject @tests/bad.json?`). It's read through the session's own `read_file` or `list_files` tool, so the sandbox and deny rules apply exactly as when the model reads it: a `.env` file is never attached. Only existing paths inside the working directory count, up to 10 a message; anything else after an `@` stays plain text, and `@shot.png` still attaches an image. As you type after `@`, the prompt suggests paths: the entries one level down, then files anywhere whose name starts with what you typed. Files git ignores and deny-ruled files aren't suggested. This works in the line-based REPL too, without the suggestions.

| Key | Action |
|-----|--------|
| Enter | Send the message (or take the highlighted suggestion) |
| Ctrl+J / Alt+Enter / Shift+Enter | Start a new line (on Windows, use Ctrl+J: Windows Terminal takes Alt+Enter for full screen, and Shift+Enter reaches the REPL only in terminals that report it); a multi-line paste is one message, and one longer than 10 lines or 2,000 characters shows in the draft as `[pasted #1 · 40 lines]` (sent in full, and kept for Ctrl+O) |
| Up / Down arrow | Walk input history at the first or last line, or move through suggestions; on an empty prompt, ↑ first takes back a queued message |
| Alt+Up / Alt+Down | Scroll to the message you sent before or after the one in view |
| Ctrl+G | Write the draft in `$VISUAL` or `$EDITOR` (`vi` if neither is set); saving and quitting puts it back in the prompt. Not on Windows |
| Tab | Complete a slash command, the word it takes, a `$skill`, or an `@path` |
| Esc | Hide suggestions; cancel a question, or deny an approval |
| PgUp / PgDn, mouse wheel | Scroll the conversation |
| Ctrl+Home / Ctrl+End | Jump to the top, or back to following new output |
| Ctrl+F | Find text in the conversation (Enter or ↑ for older matches, ↓ for newer, Esc to close) |
| Ctrl+R | Search earlier messages; the chosen one replaces the draft |
| Ctrl+O | Show the latest tool output (with the arguments the call was made with; an MCP server's JSON answer is indented), approval diff, or thinking in full, in place of the conversation: ←/→ for older and newer (the last 100 are kept), ↑/↓ and PgUp/PgDn to scroll, Esc to close |
| Click a `↳` tool line or `∴` thought line | Show that call's output (or that thinking) in full, the same way; the line underlines while the mouse is over it. Works for any of the last 100 |
| Ctrl+V | Paste the system clipboard into the prompt or the field being asked (an API key, say). Your terminal's own paste (Ctrl+Shift+V, right-click) works too. Over SSH, only the terminal's paste reaches your clipboard |
| Ctrl+U | Delete from the cursor to the start of the line |
| Ctrl+C | Cancel the running turn (denying an open approval), else close or clear what's open; twice on an empty prompt exits. Pressed again on a turn that hasn't stopped, it kills the commands the turn's tools are waiting on |
| Ctrl+D | Exit, on an empty prompt |

The terminal bell rings when a turn finishes or a question waits after you've been away from the keyboard for 10 seconds; `fuseraft settings set repl.bell false` turns it off.

**Themes and docking.** `/theme` lists color themes (default, bright, light, mono, rust, and any in `~/.fuseraft/themes/`) and `/theme <name>` switches for the session; keep one with `fuseraft settings set repl.theme <name>`. `/theme save <name>` writes the current colors to a theme file to edit. Theme files use the same format as [anchor's](https://fuseraft.ai/anchor/guides/themes/), and the repository's `themes/` folder has samples to copy in. `repl.colors` in `~/.fuseraft/settings.json` sets single roles on top of the theme (`"colors": { "accent": "bold magenta" }`). `/dock top` moves the prompt and status line to the top of the screen; keep it with `fuseraft settings set repl.dock top`. The conversation sits two columns in from each side of the terminal; change it with `fuseraft settings set repl.margin <0-8>` (0 uses the full width). The prompt and status line start at the left edge, under the rule. A terminal narrower than about 60 columns gets no margin.

With `--plain`, or when stdin or stdout is piped, the REPL reads plain lines instead, with history navigation and in-line editing:

| Key | Action |
|-----|--------|
| Up / Down arrow | Navigate through input history for the current session |
| Left / Right arrow | Move cursor one character |
| Ctrl+Left / Ctrl+Right | Jump one word left or right |
| Home / Ctrl+A | Move to the beginning of the line |
| End / Ctrl+E | Move to the end of the line |
| Backspace | Delete the character before the cursor |
| Delete / Ctrl+D | Delete the character under the cursor (Ctrl+D on an empty line exits) |
| Ctrl+U | Kill (delete) from the cursor to the start of the line |
| Ctrl+K | Kill from the cursor to the end of the line |
| Ctrl+W | Kill the word before the cursor |
| Ctrl+C | Cancel the current line and exit the session |

**Plan / execute workflow**

`/plan` and `/execute` give you explicit control over when the model thinks versus when it acts.

```
1> /plan create a Hello World C# console app in ./hello
  planning…
  Plan (3 steps). Review, then run /execute.

  1. Create the project directory
     tool: CreateDirectory  creates: hello/
  2. Write Program.cs with a Hello World entry point
     tool: WriteFile  creates: hello/Program.cs
  3. Write hello.csproj targeting net10.0
     tool: WriteFile  creates: hello/hello.csproj

2> /execute
  Executing 3-step plan…

  Execute step 1 of 3: Create the project directory
  ⠋ conjuring…  create_directory
  ⚙  create_directory
  assistant: Directory created.
  ✓ Step 1 complete.  2 steps remaining.

  Execute step 2 of 3: Write Program.cs …
  …
  ✓ Step 3 complete.  Plan finished.
```

`/plan <task>` sends the task to the model with tools disabled and instructs it to output a machine-readable JSON array. Each element carries a `step` number, a `description` of the action, an optional `tool` (the tool name the step is expected to call), and an optional `creates` (a path that should exist after the step completes).

`/execute` loads the steps into an execution queue. The REPL drives each step as its own turn — there is no single "run everything" prompt. After each turn it verifies postconditions: if a `tool` was declared the REPL checks that tool was actually called; if a `creates` path was declared it checks the file or directory exists. A postcondition failure halts the queue immediately with a warning so you can investigate before anything else is touched.

**Recovering from a halted plan**

When a step fails the REPL preserves the halted step and all remaining steps. You can interact with the agent freely before deciding how to continue.

`/resume` re-queues the halted step verbatim. Use it when you have already fixed the underlying issue yourself and just want execution to continue.

`/recover` re-queues the halted step but prepends a recovery context block to the step prompt. The block tells the agent which tool was expected, which tools were actually called, and what the step was trying to accomplish. Use it when you want the agent to diagnose and self-correct without manual intervention.

```
> /execute
  Executing 9-step plan…

  ⚠ Step 2: expected tool 'search_content' was not called.
  Plan halted. Run /recover to let the agent diagnose and retry, or /resume to retry directly.

> /recover
  Halted step: 2 of 9 — Search codebase for .NET 9 references
  Expected tool: search_content
  Tools called:  patch_file, patch_file, patch_file
  Recovery context set. Retrying from step 2…

  ✓ Step 2 complete.  7 steps remaining.
  …
```

If the retry fails again the plan halts a second time and both `/recover` and `/resume` remain available. `/clear` starts a new chat without it; the halted chat stays saved.

**Branching and rewinding**

`/fork`, `/fork switch`, `/conversation`, and `/rewind` give you git-like control over conversation history without leaving the REPL.

**/fork — save a branch point**

`/fork` writes a complete snapshot of the current session — history, plan state, halted-step state — to a new session ID and saves it to disk. The current session keeps running unchanged.

```
5> /fork
Forked to: a3f1c9de  (5 turns copied)
Resume with: fuseraft repl --resume a3f1c9de
Or: /fork switch to branch and continue as the fork right now.
```

Open the fork later in a separate terminal:

```bash
fuseraft repl --resume a3f1c9de
```

**/fork switch — branch and continue**

`/fork switch` does the same thing but immediately becomes the fork. The original session is already checkpointed from the last turn's auto-save; the live session continues under the new ID. All subsequent auto-saves, events, and turn tracking use the fork's ID.

```
5> /fork switch
Switched to fork: a3f1c9de  (was b8fe12c0)
```

This is the recommended flow when you want to explore a different direction from the current point without losing the original thread.

**/switch — jump between sessions**

`/switch <id>` saves the current session and loads another one in its place — no exit required. History, turn counter, plan state, and model (if different) are all restored from the snapshot. Use `/sessions` to find IDs.

```
8> /sessions
  a3f1c9de  claude-sonnet-5-5  5 turns  2m ago  fuseraft-cli
  b8fe12c0  claude-sonnet-5-5  8 turns  now     fuseraft-cli

8> /switch a3f1c9de
Switched to: a3f1c9de  (was b8fe12c0)
Model: claude-sonnet-5-5
5 turns · started 2026-05-25 14:32

6>
```

If the target session used a different model, `fuseraft` rebuilds the chat client automatically. If the model can't be loaded (missing key, unavailable endpoint), it warns and keeps the current model.

**/conversation — see what's in memory**

`/conversation` lists all turns currently in memory with their 1-based indices — use it to find a turn number before running `/rewind`.

```
5> /conversation
5 turns:

    1  you: "can you help me refactor this module?"
       asst: "Sure — here's a plan. First we'll extract the interface, then…"
    2  you: "looks good, let's do it"
       asst: "Done. I've updated Foo.cs and Bar.cs with the new interface…"
    3  you: "actually let's try a different approach"
       asst: "Of course. What direction did you have in mind?"
    4  you: "use a strategy pattern instead"
       asst: "Good call. Here's the revised design…"
    5  you: "write the code"
       asst: "Here it is…"

  /rewind <n>   — keep turns 1…n, discard the rest
  /rewind -<n>  — step back n turns from current
```

If `TrimHistory` has evicted early turns to fit the context window, a note is shown and numbering starts from the oldest turn still in memory.

**/rewind — go back**

`/rewind` truncates history to a chosen point, updates the turn counter, resets plan state, and adjusts token tracking to match. The model picks up from the new tail of the conversation as if the discarded turns never happened.

| Command | Effect |
|---------|--------|
| `/rewind 2` | Keep turns 1–2, discard turns 3 and beyond |
| `/rewind -1` | Drop the most recent turn |
| `/rewind -3` | Drop the last 3 turns |
| `/rewind 0` | Drop all turns, keeping this chat (`/clear` starts a new one instead) |
| `/rewind -99` | Clamped to 0 — always safe |
| `/rewind 99` | Clamped to current end — no-op with message |

**Typical workflows**

*Try two approaches from the same starting point:*
```
3> /fork switch          # branch; original is saved at turn 3
4> take the strategy pattern approach
…
8> /switch b8fe12c0      # jump back to the original without exiting
4> take the adapter pattern approach instead
```

*Undo the last turn and try again:*
```
5> /rewind -1
Rewound to after turn 4 — 1 turn removed.
5> let's try that differently…
```

*Rewind to a specific decision point:*
```
8> /conversation         # find the right turn number
8> /rewind 3             # discard turns 4–8
4> here's a better approach…
```

*Flip between two parallel threads of work:*
```
/sessions                # note the IDs of both sessions
/switch <id-a>           # work on thread A
…
/switch <id-b>           # work on thread B
…
```

**`/undo` — revert file changes**

`/rewind` only rewrites conversation history — it never touches files an agent already wrote. `/undo` is the filesystem counterpart: it reverts whatever `write_file`, `patch_file`, `copy_file`, `move_file`, or `delete_file` did in the most recent turn.

```
3> create hello.txt with "hello world"
Created hello.txt.

4> /undo
Restored 1 file(s) from turn 3:
  · hello.txt (deleted (did not exist before this turn))
```

One snapshot is taken per file *per turn* — the first mutation of a path captures its state before the turn started, so `/undo` always reverts to "before this turn," not to some intermediate state if the same file was touched more than once in one turn. Calling `/undo` again walks back the turn before that, and so on, for as long as recorded turns remain; there is no redo. A `move_file` snapshots both the source and destination, so undoing a move (including a directory move) recreates every file back where it started and removes it from the destination.

Snapshots live under the session's directory (`~/.fuseraft/sessions/<slug>/<sessionId>/undo/`), so `/undo` still works after `--resume`.

**Known limitations:** `create_directory`/`delete_directory` on their own (not part of a move) aren't covered; if a file was edited outside the agent after the snapshot was taken, `/undo` restores over that edit with no conflict detection; and this only applies to the REPL — `fuseraft run` sessions don't have `/undo`.

**Adversarial mode**

Enable adversarial mode with `/adversarial on` to add a critic agent as an extra gate on both `/execute` steps and ordinary chat turns.

For `/execute` steps: after the deterministic postcondition check passes (tool called, file created), the critic receives an isolated view of the step — its description, the tools called, and the agent's response — and judges whether the step was actually completed correctly. If it approves, execution continues. If it rejects, the plan halts just as a postcondition failure would, with the critic's reason stored as a recovery hint. Running `/recover` then injects that reason into the retry prompt so the agent knows exactly what the critic found wrong.

```
> /adversarial on
  Adversarial mode on: critic agent will review every /execute step and free-form response.

> /execute
  Executing 4-step plan…

  ⚙  patch_file
  assistant: Updated the handler.
  ✗ Critic rejected step 2: The patch changed `HandleRequest(HttpContext)` but the
    interface expects `HandleRequest(HttpContext, CancellationToken)`.
  Plan halted. Run /recover to let the agent diagnose and retry, or /resume to retry directly.

> /recover
  Recovery context set. Retrying from step 2…
  ✓ Step 2 complete.  2 steps remaining.
```

For ordinary chat turns (outside `/execute`): the critic reviews the question, the tools called, and the response after every free-form reply, checking that claims are grounded in actual tool output rather than fabricated. On rejection, fuseraft injects one correction turn telling the agent what the critic found wrong and asking it to verify with a tool call; the correction turn itself is not re-reviewed, so a second rejection just stands.

```
> Where is the retry limit for streaming errors defined?
  assistant: It's set to 5 in ReplTurn.cs.
  ✗ Critic: No tool was called to verify this — MaxStreamRetries is unconfirmed and the value is
    likely wrong.
  ↺ (correction turn) assistant: grep_file → MaxStreamRetries = 2 in ReplTurn.cs:20.
```

The critic runs in an isolated context with no shared history from the main session — the same subagent infrastructure used by `/explore` and `/locate`. It requires tools to be active; `/adversarial on` will warn if `--no-tools` was set at startup. On timeout or error the critic degrades to approved so a transient failure never blocks execution. Every free-form turn under adversarial mode costs one extra LLM call for the critic review.

**Getting unstuck with /assist**

When a session has stalled — the agent keeps making the same mistake, misunderstood the task early on, or is caught in a loop — run `/assist`. A subagent reads the conversation history, identifies the root cause, and writes a corrective instruction addressed to the REPL agent. That instruction is shown to you and then injected into the conversation as a user message, redirecting the main agent without requiring you to diagnose the problem yourself.

```
> /assist
  diagnosing…
  assist →
  You have been repeatedly patching src/Auth/Handler.cs but the interface mismatch is
  in src/Auth/IHandler.cs. Update the interface definition first, then re-patch the
  implementation to match.

  assistant: You're right — I missed the interface. Let me fix IHandler.cs first...
```

`/assist` does not modify the plan queue or halted state. It injects one message and then the session continues normally. Use it at any point — during plan execution, after a halt, or in a free-form conversation that has drifted off track.

### Memory commands

The REPL maintains a persistent memory store at `~/.fuseraft/memory/repl/`. Each entry is identified by a UUID and stored as `memory_{guid}.md`. Memories are **scoped to the working directory** where they were created: when a memory is saved, its GUID is registered in `~/.fuseraft/sessions/{project_slug}/{session_id}/memory_refs.json`, and a session loads the memories registered by every session of its directory. Memories from other directories are never loaded.

Names are unique within a directory: saving a memory under a name the directory already has updates that entry in place, while another project can keep its own memory of the same name.

At session start, the directory's memories are injected into the system prompt. New memories are saved when you run `/memory save`, which prompts the model to extract key facts from the conversation.

Automatic saving is off by default. Turn it on with `fuseraft settings set memory.autoSave true`, and the REPL also extracts memories:

- when the session ends (via `/exit` or Ctrl+C), giving up after 60 seconds;
- before the conversation is discarded: `/clear`, `/switch`, `/provider setup`, and compaction (`/compact` or automatic), which extracts from the older turns while it summarizes them.

The extractor is told to save only what will still be true later: standing preferences you state as general rules, lessons about what worked, and decisions or constraints the code doesn't show. It skips task progress, descriptions of the code, and instructions meant for one reply. It also keeps the set small: it updates an existing memory on the same topic rather than adding a near-duplicate, and removes memories it merged into another, that the conversation showed wrong, or that only tracked finished work. Saves and removals are both reported, e.g. `memory: 2 entries saved, 1 removed.`

With automatic saving on, extraction runs only when there are turns it hasn't seen, so resuming a session and exiting without a new turn doesn't extract it again. When the extraction call fails, the REPL says so and tries again at the next of these points.

This extraction call uses the REPL's main chat model by default. Set `memory.model` (see [`fuseraft settings`](#fuseraft-settings)) to run it on a different — e.g. cheaper — model instead; the same model also names new chats (`repl.autoTitle`):

```bash
fuseraft settings set memory.model gpt-6-luna
```

Provider selection follows the same rules as the subagent model above: by ID prefix, falling back to the main provider's connection for an unrecognized ID, with `memory.provider` / `memory.endpoint` / `memory.apiKeyEnvVar` for a gateway that serves a recognized name. See [Memory](configuration.md#pluggable-memory-provider) for details.

```
> /memory
  [user_role] (user): Senior engineer working on fuseraft-cli
  [feedback_terse] (feedback): Prefers concise responses without trailing summaries

> /memory show user_role
  ---
  guid: 3f1a8c2e...
  name: user_role
  type: user
  ---
  Senior software engineer working on the fuseraft-cli codebase. Expert in C# and
  distributed systems. Prefers direct answers over lengthy explanations.

> /memory delete feedback_terse
  Deleted memory 'feedback_terse'.

> /memory save
  saving memory…  2 entries saved.
```

Each memory file lives at `~/.fuseraft/memory/repl/memory_{guid}.md`. Use `/memory save` whenever the conversation has produced something worth keeping.

**Agent reliability guardrails**

The REPL harness applies several layers of runtime checking to catch common model failure modes before they propagate.

*Mutation-claim correction* — After each free-form turn, the harness checks whether the assistant claimed a write action (e.g. "I updated the file", "I created the directory") without having called a write tool in that same turn. When this is detected it auto-injects a correction turn:

```
You described changes above but did not call any write tool.
Please call write_file or patch_file now to actually apply the changes.
Do not re-describe the changes — just call the tool.
```

If the agent still does not call a write tool on the correction turn, a warning is printed to the terminal so you can verify the result manually.

*Refusal-claim correction* — A model sometimes says a tool call "was blocked" when it never made the call, then stops and gives you commands to run yourself. When a reply claims a call was blocked or denied, but every tool call in that turn succeeded, the harness sends it back once to make the call. A turn that had a real `[DENIED]` result, or any failed call, is left alone.

*Completion checklist* — The agent's system prompt includes a structured self-verification checklist that fires before every response:

- **Tools & verification:** every action was performed with a tool call — not described as if done; tool calls succeeded (no errors, exit code 0 for shell)
- **Files:** a successful `write_file`/`patch_file` result is trusted; the agent re-reads only the changed range, and only when the result leaves doubt (e.g. the content was normalised)
- **Shell:** shell output is shown and confirms the goal was met
- **Completeness:** every part of the request was addressed; nothing was deferred or skipped without explaining why

*Unverified assumption tombstoning* — Covered in the `/compact` section below.

**Compacting a session**

As a conversation grows, token usage climbs and the model's effective context window shrinks. Use `/compact` to reset history without losing continuity — or let it happen automatically:

1. Everything older than a recent verbatim tail (~20% of the context budget, kept as whole turn-groups so a tool call is never separated from its result) is summarised into a handoff document — what was being worked on, key decisions, current state, and what comes next.
2. History is replaced with `[system, summary, ...recent turns]`. The recent turns survive exactly as they happened — not paraphrased — so tool-call detail from the last few turns isn't lost. The system prompt, tools, and skills catalog are kept intact too.
3. The session continues with the summary plus the preserved tail as its opening context.

**The summary call reads from the prompt cache.** When the provider served the session's last request from its cache and that cache is still warm, the summary call is that request again with the summary prompt after it, and the prompt names the message where the summary stops (the first of the turns kept word for word). The provider reads the whole conversation from its cache and bills only the prompt in full. Otherwise (a cold cache, a provider that doesn't cache, or a model switch since that request), the older part is sent on its own, as before. Either way the call names the session, as every request does.

Two safeguards protect against a compaction that would do more harm than good: if recent history alone already fits inside the preserved window, there's nothing old enough to summarise and compaction declines rather than spending an LLM call on nothing; if the summarizer's result isn't actually smaller than what it replaced, compaction is rejected outright and history is left completely untouched.

**Pasted logs and files:** a message longer than 40,000 characters (a 3,000-line build log, say) is saved to a file in the session's folder under `~/.fuseraft/sessions/`. The model gets only its start and end and the file's path, and it reads or searches the rest with `read_file` and `grep_file`. The REPL tells you where the file was saved. This needs the FileSystem tools on. Without them the message is sent whole, and if it takes a quarter of the budget or more, the REPL warns you, because it's resent with every request. At compaction, any message bigger than the preserved window is folded into the summary, which quotes only its start and end.

If history still outgrows the budget, the oldest turns are dropped, and the REPL (and the VS Code panel) says so. The summary from an earlier compaction is kept: the turns after it are dropped first.

**Automatic compaction:** the same logic fires on its own once context usage crosses 75% of the budget, so a long session doesn't have to be babysat with manual `/compact` calls. Usage here is the larger of the provider's reported input for the turn's first call and the estimated size of the history the REPL is keeping — the provider's figure is measured after in-turn trimming, so on its own it can stay well under the threshold while the kept history grows past it. Disable it with `fuseraft settings set repl.autoCompact false` — at the threshold you'll then just see a warning suggesting `/compact` instead.

**The context budget** is the model's real input limit when its provider reports one: the model's `max_input_tokens`, or 90% of its context window, leaving the rest for the reply. The REPL asks when it starts and when you switch model, through the same endpoint and key it chats with: Anthropic's models API, the model list of providers that include a window there (xAI, OpenRouter, Groq, Mistral, vLLM, LM Studio), or a LiteLLM gateway's `/model_group/info`. For Ollama it is 90% of the `num_ctx` fuseraft asks for (see [Ollama](models.md#ollama--local-models-via-ollama)). The answer is cached in `~/.fuseraft/cache/model-limits.json` for a week (a provider that doesn't say is asked again after a day; a server on this machine or the local network is asked at every start), and a lookup gives up after 3 seconds. When the provider doesn't report a limit (OpenAI), the budget is estimated from the model's name: 256K tokens for Grok, 150K for Claude, Gemini, and GPT-5, less for others. `repl.contextBudget` overrides both. `/context` and `fuseraft log cache` show which one applies.

Two values here are tunable: `repl.autoCompactThreshold` (0.5–0.95, default `0.75`) sets where the warning or auto-compaction fires — lower it for a model that degrades well before its window is full, raise it if compacting feels premature — and `repl.compactPreserveTailRatio` (0.05–0.5, default `0.2`) sets how much of the budget is kept verbatim as recent turns rather than folded into the summary. The most recent turn is always kept, whatever the ratio.

**Unverified assumption tombstoning**

During compaction, the summarizing model scans for turns where the assistant stated facts about files, code, or system state without a corresponding tool call in that same turn. Those claims are not carried forward as established facts — instead they become compact tombstone markers:

```
[UNVERIFIED ASSUMPTION: claimed src/api/users.go defines a CreateUser function]
```

Facts confirmed by actual tool output (`read_file`, `shell_run`, `grep_file`, etc.) are summarised normally. The REPL agent is instructed to treat any `[UNVERIFIED ASSUMPTION: ...]` marker it encounters as an unconfirmed claim that requires tool verification before acting on it. This prevents bad early claims from silently propagating across a compaction boundary.

Pass an optional focus hint to steer the summary toward the next task:

```
> /compact fix the auth middleware next
  compacting…
  Earlier messages summarized to save context.

> What was the last thing we did?
  assistant: Earlier in this chat we finished wiring the JWT validation
  middleware and left off on ...
```

Use `/context` before compacting to see how full the window is. `/compact` is additive with the [handoff skill](skills.md) — the skill writes a doc to disk for handing off to a *different* session, while `/compact` resets the *current* session in place.

**Event log**

Every session appends structured JSONL events to its own `~/.fuseraft/logs/{project_slug}/repl_events/{session_id}.jsonl` (created automatically) — one file per session, so no single log grows unbounded across sessions. Each record is tagged with a UTC timestamp, session ID, and turn index. `fuseraft log repl` reads every session's log by default; pass `--session <id or prefix>` to view just one. The full set of event types:

| Event type | When emitted |
|------------|-------------|
| `session_start` | Session begins |
| `session_end` | Session exits cleanly |
| `user_input` | Each user message submitted |
| `turn_start` | Model starts processing a turn |
| `turn_end` | Model finishes a turn — includes `elapsed_ms`, `estimated_tokens`, `tool_rounds` (model calls the turn made), `tool_count` |
| `assistant_response` | Final assistant message for a turn |
| `tool_call` | Each individual tool invocation |
| `compaction` | Compaction actually applied — manual `/compact` or the automatic threshold trigger (75% by default) — includes `before_tokens`, `after_tokens`, `source`, `focus` |
| `cancelled` | Turn cancelled by Ctrl+C |
| `context_warning` | Context usage crosses the auto-compact threshold (75% of the context budget by default) — includes `estimated_tokens`, `is_actual`, `budget`, `pct`, `auto_compact` |
| `correction_injected` | Harness injects a write-tool correction after a mutation claim with no tool call |
| `plan_captured` | `/plan` stores a new plan — includes `step_count` |
| `step_complete` | `/execute` step passes postconditions — includes `step`, `total`, `steps_left` |
| `step_halted` | `/execute` step fails postconditions — includes `step`, `total`, `expected_tool`, `tool_calls` |
| `command` | Slash command issued |

Use `/events` to view a summary of the current session without leaving the REPL.

**Examples**

```bash
# Start a REPL with auto-detected model and built-in tools (both forms are equivalent)
fuseraft
fuseraft repl

# Use a specific model
fuseraft repl --model grok-4.7

# Plain chat — no tools
fuseraft repl --model grok-4.7 --no-tools

# Set a system prompt at startup
fuseraft repl --model grok-code-fast-1 --system "You are a Rust expert."

# Switch models and make it the new default
fuseraft repl --model claude-sonnet-5-5 --save
```

Press Ctrl+C during a streaming response to cancel that request and return to the prompt. If the turn doesn't stop because a tool is still waiting on a command (common on Windows, where commands a tool runs never see Ctrl+C themselves), press Ctrl+C again to kill the commands it's waiting on; if even that doesn't free it, a third press quits. Press Ctrl+C at the prompt or type `/exit` to end the session. The readline layer intercepts Ctrl+C at the prompt so the process exits cleanly rather than abruptly.

---

## `fuseraft exec`

*Added in v1.54.0.* Runs the chat agent (the same one as `fuseraft repl`) on one task and exits: for scripts, git hooks and CI jobs. It never prompts. What the model may do without asking comes from `--approve`, everything it prints along the way goes to stderr, and stdout carries only the result.

```
fuseraft exec [TASK] [options]
```

| Flag | Default | Description |
|------|---------|-------------|
| `[TASK]` | stdin | The task. Without it, the task is read from stdin. |
| `--stdin` | off | Also read stdin, and add it after the task inside `<stdin>` tags. Off by default because a CI step's stdin can be a pipe that never closes. |
| `-o, --output <FORMAT>` | `text` | `text`: the final reply. `json`: one summary object (below). `stream-json`: the session's [bridge events](protocol.md#live-sessions) as JSONL, then an `exec_result` event holding the summary. |
| `--approve <MODE>` | `read-only` | `read-only`: reads, searches and provably read-only shell commands. `edits`: also file writes, patches, moves and deletes inside the sandbox. `all`: also shell commands, git and http writes. The folder sandbox still applies; add `--yolo` to lift it as well. |

The REPL's other options work too: `--model`, `--provider`, `--endpoint`, `--resume <id>` (continue a saved chat), `--include`, `--sandbox`, `--profile`, `--plugins`, `--no-tools`, `--system`. Saved "always" and "never" answers for the folder apply as they do in the REPL. `--bot`, `--plain` and `--vscode` can't be combined with it.

The `json` summary:

```json
{
  "ok": true,
  "sessionId": "c0dbbe8a",
  "reply": "b.txt was created. The shell command rm a.txt was blocked…",
  "error": null,
  "files": [{ "change": "A", "path": "b.txt" }],
  "denied": ["shell_run: rm a.txt"],
  "approve": "edits",
  "usage": { "inputTokens": 19139, "outputTokens": 113, "cachedInputTokens": 10496, "costUsd": 0.034212 }
}
```

`usage.costUsd` is the run's cost at list prices, or null when the model has no price (see **Prices** under [`fuseraft settings set`](#fuseraft-settings-set)). `denied` lists each action `--approve` refused; the model is told it was refused and carries on. `sessionId` is null when `repl.saveChats` is off.

**Exit codes:** `0` the turn finished; `1` it failed (a provider error, a cancelled turn, a setup problem); `2` the command line was wrong (an unknown `--output` or `--approve`, no task).

```bash
# Answer a question about the code
fuseraft exec "Where is the retry policy configured?"

# Let it edit files, not run commands, and keep the summary
fuseraft exec --approve edits -o json "Add a Usage section to the README" > result.json

# Review a diff from stdin
git diff main... | fuseraft exec --stdin "Review this diff for bugs. List each with file:line."

# Continue the same chat in a later step
id=$(fuseraft exec -o json "Plan the migration" | jq -r .sessionId)
fuseraft exec --resume "$id" --approve all "Do step 1 of the plan"
```

---

## `fuseraft doctor`

*Added in v1.54.0.* Checks what a chat needs and says how to fix what's wrong:

```bash
fuseraft doctor              # every check, including a call to the model's endpoint
fuseraft doctor --offline    # skip the endpoint
fuseraft doctor --json       # {"ok": …, "checks": [{"name", "level", "detail", "fix"}]}
```

| Check | What it looks at |
|---|---|
| fuseraft | the version, .NET runtime and OS (for bug reports) |
| Settings, Home folder | `settings.json` parses; the fuseraft folder (or `FUSERAFT_HOME`) is writable |
| Keychain, Model, API key | an OS keychain exists; a model is set; a key is stored, in the named variable, or not needed (a local model). The key itself is never printed |
| Endpoint | `GET /v1/models` with your key and headers: accepted, rejected (401/403), unreachable, or another answer (a warning: some gateways don't serve the list) |
| git, Shell, Container sandbox, OS sandbox | the programs the tools run are on `PATH`; the container runtime when `repl.sandbox` is `container`, `bwrap` (or `sandbox-exec`) when it's `os` |
| Hooks, MCP servers | each hook's program and each stdio server's command exist; servers aren't started |
| LSP *languages*, Browser | each server in `lsp.servers` is on `PATH`; a Chrome for the Browser tools is found, or `browser.executable` names one that's missing (a failure) |
| Project instructions, Custom commands, Prices | what this folder adds, any problems loading your commands, and whether your model has a price |

The exit code is 1 when a check fails (`✗`), 0 otherwise; warnings (`!`) don't fail it.

## `fuseraft extensions`

*Added in v1.54.0.* Installs bundles of skills, subagents, commands, output styles, MCP servers and hooks. See [Extensions](extensions.md).

| Command | Does |
|---|---|
| `fuseraft extensions add <git-url\|folder> [--ref <ref>] [--yes]` | Installs it into `~/.fuseraft/extensions/<name>`. Its MCP servers and hooks are listed and run only once approved; `--yes` approves them. |
| `fuseraft extensions list` | Installed extensions: version, source, enabled, and whether their programs are approved. |
| `fuseraft extensions update [name] [--yes]` | Gets the latest from each source. Changed MCP servers or hooks are asked about again. |
| `fuseraft extensions enable <name>`, `disable <name>` | Turns one on or off for new chats, keeping it installed. |
| `fuseraft extensions approve <name>` | Lists its MCP servers and hooks and asks to approve them. |
| `fuseraft extensions remove <name>` | Uninstalls it. |

## `fuseraft completion`

*Added in v1.54.0.* Prints a tab-completion script for your shell. Load it from your shell's startup file:

| Shell | Add to |
|---|---|
| bash | `~/.bashrc`: `eval "$(fuseraft completion bash)"` |
| zsh | `~/.zshrc`, after `compinit`: `source <(fuseraft completion zsh)` |
| fish | `~/.config/fish/config.fish`: `fuseraft completion fish \| source` |
| PowerShell | `$PROFILE`: `fuseraft completion powershell \| Out-String \| Invoke-Expression` |

It completes commands, subcommands and options; an option's value and a command's argument fall back to file names (except in fish). The script asks `fuseraft` itself for candidates, so it stays right after an update. The command list is cached per version under `~/.fuseraft/cache/`.

## `fuseraft sessions`

Manage session checkpoints.

```
fuseraft sessions [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-a, --all` | off | Include completed sessions (default shows only incomplete). |
| `-d, --delete <target>` | — | Delete session by ID, or `all` to delete all completed sessions. With `--repl`, deletes one REPL chat with its event log, tool output, reasoning and unused images (added in v1.52.0; reasoning since v1.53.0). |
| `--prune` | off | Delete sessions whose config file no longer exists on disk. |
| `--project <fragment>` | — | Filter by working directory fragment (e.g. `brewer` or `fuseraft-cli`). |
| `--cleanup` | off | Delete sessions older than `--older-than`, removing both index entries and session artifact directories. With `--repl`, deletes REPL chats unused for that long, completely (added in v1.52.0). |
| `--older-than <age>` | `30d` | Age threshold for `--cleanup`. Accepts `Nd` (days), `Nw` (weeks), `Nh` (hours). |
| `--show <id>` | — | Show one orchestration session's messages. With `--json`, prints the session and its messages as one JSON object. |
| `--repl` | off | List REPL chats instead of orchestration sessions. Can't be combined with `--prune`, `--cleanup` or `--delete`. |
| `--export <id>` | — | Write one REPL chat as Markdown, the same transcript `/save` writes: every message, and each tool call with its arguments and the start of its result. Editor context the VS Code chat panel sent with a message is shown after it, labelled. To stdout as UTF-8, unless `--output` is given; errors go to stderr with exit code 1. Can't be combined with the other options. |
| `-o`, `--output <file>` | — | With `--export`: write the transcript to this file (its directory is created) instead of stdout. |
| `--json` | off | Print the listing as one JSON object (see [Wire Protocol](protocol.md#resource-queries)). Listing only. |

The listing is read from `~/.fuseraft/sessions/index.json` — a lightweight per-session metadata file kept in sync by the session store. No checkpoint files are opened, so listing is fast regardless of message history size.

**`--cleanup` and `.fuseraftignore`**

When `.fuseraft/.fuseraftignore` is present, `--cleanup` deletes only the files within each session directory that are marked ephemeral by the ignore rules — preserving handoff artifacts such as `brief.json`, `conventions.json`, `context_summary.md`, and `intents.json`. Empty directories are removed after the file sweep. When `.fuseraftignore` is absent, the entire session directory is deleted.

**Examples**

```bash
# List incomplete sessions
fuseraft sessions

# List all sessions including completed
fuseraft sessions --all

# List only sessions for a specific project
fuseraft sessions --all --project brewer

# Delete a specific session
fuseraft sessions --delete a3f92c1d

# Purge all completed sessions
fuseraft sessions --delete all

# Remove sessions whose config file is gone
fuseraft sessions --prune

# Delete sessions older than 30 days (default threshold)
fuseraft sessions --cleanup

# Delete sessions older than 2 weeks, scoped to one project
fuseraft sessions --cleanup --older-than 2w --project brewer

# Save a REPL chat as Markdown (IDs are listed by --repl)
fuseraft sessions --export 3b264d9f --output chat.md
```

Session files are stored in `~/.fuseraft/sessions/` with owner-only permissions.

---

## `fuseraft plugins`

List all registered plugins and their functions.

```
fuseraft plugins [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-p, --plugin <name>` | — | Filter to plugins whose name contains this substring (case-insensitive). |
| `--json` | off | Print one JSON object instead of tables (see [Wire Protocol](protocol.md#resource-queries)). |

**Examples**

```bash
# Show all plugins
fuseraft plugins

# Show only the Shell plugin
fuseraft plugins --plugin shell

# Show only MCP-sourced plugins (by partial name match)
fuseraft plugins --plugin demo
```

Output shows built-in plugins (C# methods decorated with `[Description]`) and MCP-sourced plugins (tools from connected servers) separately.

---

## `fuseraft validate`

Validate a config file without starting a session.

```
fuseraft validate [path] [options]   # path defaults to .fuseraft/config/team.yaml
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<path>` | Path to the team file. JSON (`.json`) and YAML (`.yaml` / `.yml`) are both accepted. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--strict` | off | Fail if any agent references a plugin not in the default built-in registry. |
| `--diagram` | off | Print a Mermaid flowchart of the workflow after validation. |
| `--check-connectivity` / `-c` | off | Make a minimal live test call to each unique provider endpoint to verify the API key is valid and the endpoint is reachable. See below. |
| `--show-paths` | off | Print every runtime path after its tokens are filled in, to check that `{project_slug}` and `{session_id}` resolve where you expect. See [Variables](variables.md). |
| `--session-id <id>` | a preview ID | With `--show-paths`, the session ID to fill in. |
| `--json` | off | Print one JSON object listing every issue instead of the report (see [Wire Protocol](protocol.md#resource-queries)). The exit code is the same. Can't be combined with `--diagram` or `--show-paths`. |

**Checks performed**

1. The file exists and is valid YAML or JSON.
2. It loads as a team file: every field is known, every agent, artifact and step a flow names is declared, every gate is a real check with valid options, artifact shapes are well formed, and the flow can reach `end`. A file in the old `Orchestration:` format, or one naming a removed `flow.pattern`, is reported as no longer supported.
3. Every agent has a model, or a default model is set in `~/.fuseraft/settings.json`; a model ID with no known provider prefix has an `endpoint`.
4. `functionChoice`, `trustScore` and `contextWindow` values are in range.
5. `advanced` sections are consistent (e.g. `contextBudget.cutoverAt` needs `compaction`; `telemetry.otlpEndpoint` is a valid URI).
6. MCP servers are complete for their transport, and `security.shellPolicy.AllowMode` is valid.
7. With `--strict`: every tool group in an agent's `tools` is registered.
8. For every `apiKeyEnvVar` referenced: the environment variable is set in this shell (warning if not). Keys held in the OS keychain are only checked with `--check-connectivity`.

**Exit codes**

- `0` — validation passed (warnings may still be printed)
- `1` — one or more errors found

**`--check-connectivity` / `-c`**

After all static checks, makes a 1-token chat request to each unique provider endpoint. Providers are deduplicated by `(endpoint, modelId, apiKey)` so a config with five agents on the same Claude model only hits Anthropic once. Covers every model slot: agent models and the compaction model.

```bash
fuseraft validate .fuseraft/config/team.yaml --check-connectivity
fuseraft validate .fuseraft/config/team.yaml -c
```

Sample output:

```
✓ claude-opus-5-5 (api.anthropic.com) — key valid   agents: Planner, Developer, Tester
✗ gpt-6.2-sol (api.openai.com)        — invalid API key (HTTP 401)   agents: Reviewer
```

Failures are counted as errors and reflected in the exit code. The check has a 15-second timeout per endpoint. **Each call costs approximately 1 input + 1 output token** — negligible, but non-zero.

Models with no resolvable API key (env var unset and no literal `apiKey`) are skipped; the missing-key warning from the static checks already covers them.

**`--diagram` output**

Prints a Mermaid `flowchart LR` after the validation result. Each flow edge becomes an arrow labelled with its gates; an edge's route name is shown only when it differs from the target.

```bash
fuseraft validate config/examples/orchestration.yaml --diagram
```

```
flowchart LR

  Task([Task])
  Planner["Planner"]
  Developer["Developer"]
  Tester["Tester"]
  Reviewer["Reviewer"]
  n_end(["end ✓"])

  Task --> Planner
  Planner -->|"brief"| Developer
  Developer -->|"CommandSucceeded brief.verify_command"| Tester
  Developer --> Planner
  Tester -->|"TestReport testResults"| Reviewer
  Tester --> Developer
  Reviewer --> n_end
  Reviewer --> Developer
  Reviewer --> Planner
```

Paste the output into [mermaid.live](https://mermaid.live) to render it. The diagram is printed whether or not validation passed, so it helps debug a broken flow.

---

## `fuseraft schema`

Print the JSON Schema for team files.

```
fuseraft schema [--output <path>]
```

| Flag | Description |
|------|-------------|
| `-o`, `--output <path>` | Write the schema to a file instead of printing it. |

Point your editor at it for completion and inline errors (see [Configuration — Editor support](configuration.md)), or use it to check team files that a script generates. The same schema is in the repository at `schema/team.schema.json`. A schema check is a subset of `fuseraft validate`, which also checks names across the file, gates and the flow.

---

## `fuseraft govern`

*Added in v1.56.0.* A Claude Code `PreToolUse` hook that applies fuseraft's policy to each tool call Claude Code is about to make, including the reads and commands it runs without asking.

```
fuseraft govern [--policy <path>]
```

| Flag | Description |
|------|-------------|
| `--policy <path>` | The policy a fuseraft run wrote for this session. Without it, fuseraft's defaults apply with the project as the sandbox. |

It reads the hook's JSON on stdin. A call the policy refuses (a path outside the sandbox or under a deny rule, a command the shell policy blocks or one that names a protected file) gets a `deny` decision with the reason, which Claude Code shows the model. Otherwise it prints nothing and Claude Code carries on as usual. A run adds it to each Claude Code session it starts on its own; to use it with Claude Code alone, see [Governing Other Agents — Claude Code on its own](external-agents.md#claude-code-on-its-own).

---

## `fuseraft config`

Display or list *project* team files (`.fuseraft/config/team.yaml` and any others under `.fuseraft/config/`). For the machine-wide `~/.fuseraft/settings.json` (provider, sampling, REPL, telemetry, and skill-curation defaults), see [`fuseraft settings`](#fuseraft-settings) instead.

```
fuseraft config [path] [options]
```

**Arguments**

| Argument | Default | Description |
|----------|---------|-------------|
| `[path]` | `.fuseraft/config/team.yaml` | Config file to display. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-l, --list` | off | List all `.json`, `.yaml`, and `.yml` files found under `.fuseraft/config/` instead of displaying a single file. |
| `--dir <directory>` | `.fuseraft/config` | With `--list`, search this directory instead. |
| `--json` | off | With `--list`, print one JSON object instead of a table (see [Wire Protocol](protocol.md#resource-queries)). |

**Examples**

```bash
# Display default config as formatted tables
fuseraft config

# Display a specific config
fuseraft config config/examples/devops-team.yaml

# List all configs in the configs/ directory
fuseraft config --list
```

---

## `fuseraft init`

Write a ready-to-run team file from a [template](templates.md), in a short wizard or with flags.

```
fuseraft init [output] [options]
```

**Arguments**

| Argument | Default | Description |
|----------|---------|-------------|
| `[output]` | `.fuseraft/config/team.yaml` | Where to write the team file. The template's other files (such as `agents/*.md`) go next to it. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-t, --template <name\|path>` | interactive; `swe` with `--no-interactive` | A template name (see `--list-templates`), or the path to a template folder or a team file. |
| `-m, --model <id>` | auto-detected | The `{{model}}` variable. Auto-detected if omitted (see below). |
| `-e, --endpoint <url>` | `~/.fuseraft/settings.json` | The `{{endpoint}}` variable: the provider URL. Defaults to the endpoint saved in `~/.fuseraft/settings.json`. When it's empty, the template's `endpoint:` lines are left out. |
| `--var <name=value>` | — | Set a template variable. Repeat for each one. The wizard asks for any you leave out; with `--no-interactive`, a required one you leave out is an error. |
| `--no-interactive` | off | Skip all prompts and generate with the supplied options and defaults. |
| `-f, --force` | off | Overwrite the team file and every file the template writes without prompting, even if they already exist. |
| `--list-templates` | off | List the templates (built-in, yours and the project's) and exit. |
| `--json` | off | Print one JSON object naming the files written, or the templates with `--list-templates` (see [Wire Protocol](protocol.md#resource-queries)). Implies `--no-interactive`. |

**Checked before writing**

`init` renders every file in memory and loads the result exactly as `fuseraft run` would before it writes anything. An unknown `{{variable}}` or a team that doesn't load is an error, and leaves the disk untouched. Then, if any file it would write already exists, it lists them and asks for confirmation; declining, or `--no-interactive` without `--force`, aborts with nothing written.

**Templates**

| Template | Description |
|----------|-------------|
| `solo` | One agent with file and shell tools. The right start for simple tasks, scripts and one-shot jobs. |
| `swe` | Preflight → Planner → PlannerCritic → Developer → Tester → Reviewer, every handoff gated on evidence, with a periodic Verifier and lossless compaction. |
| `brownfield` | An Archaeologist maps an existing codebase and its conventions once, then Planner → Developer → Reviewer work inside them. |
| `research` | Researcher gathers cited findings → Critic reviews them for gaps → Writer produces the final document. |
| `debate` | Proposer argues a position → Challenger attacks it → Moderator writes the verdict. |
| `manager` | A Manager plans the work, keeps a ledger and hands each step to one of five specialists, who report back. |

Your own templates and the project's (`.fuseraft/templates/`) appear alongside these, and can replace one by using its name. See [Templates](templates.md) to write and share one, and [`fuseraft templates`](#fuseraft-templates) to manage them. `pipeline`, `greenfield`, `data`, `devops`, `audit` and `magentic` were retired; asking for one says what to use instead.

**Model auto-detection**

If `--model` is not provided, `init` first checks the `modelId` saved in `~/.fuseraft/settings.json`. If no model is saved there, it inspects environment variables in this order and picks the default model for the first provider that has a key set:

| Environment variable | Default model |
|---------------------|---------------|
| `OPENAI_API_KEY` | `gpt-6.2-sol` |
| `ANTHROPIC_API_KEY` | `claude-sonnet-5-5` |
| `XAI_API_KEY` | `grok-4.7` |
| `GOOGLE_AI_API_KEY` | `gemini-helium` |
| `MISTRAL_API_KEY` | `mistral-large` |
| `DEEPSEEK_API_KEY` | `deepseek-v4-pro` |

If no key is set, `gpt-6.2-sol` is used as the fallback default.

**Examples**

```bash
# Interactive wizard (template, model, provider URL, the template's own variables, output path)
fuseraft init

# Write to a custom path
fuseraft init .fuseraft/config/my-team.yaml

# Single agent — simplest starting point
fuseraft init --template solo --no-interactive

# Full SWE pipeline on a chosen model and provider
fuseraft init --template swe --model claude-sonnet-5-5
fuseraft init --template brownfield --model claude-sonnet-5-5 --endpoint https://api.anthropic.com

# A template folder, with its own variables
fuseraft init --template ./review-team --var ticket=SHOP-12 --var testCommand="pytest -q"

# Start from an example team file
fuseraft init --template config/examples/research-team.yaml

# CI / scripted usage
fuseraft init .fuseraft/config/ci-team.yaml --template swe --model gpt-6.2-sol --no-interactive

# Regenerate without prompting
fuseraft init --template swe --model claude-sonnet-5-5 --no-interactive --force
```

After generating, `init` prints the next steps:

```
Review:   fuseraft config .fuseraft/config/team.yaml
Validate: fuseraft validate .fuseraft/config/team.yaml
Run:      fuseraft run --config .fuseraft/config/team.yaml "Your task"
```

`init` also writes `.fuseraft/.fuseraftignore` the first time it runs in a directory, marking which session files `fuseraft sessions --cleanup` may prune. An existing one is left alone.

---

## `fuseraft memory`

Persistent REPL/agent memories (`list`, `agents`, `delete`), stored in `~/.fuseraft/memory/`.

### `fuseraft memory list`

List stored REPL or agent memories.

```
fuseraft memory list [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--agent <agent>` | — | Target the named agent's memory store (`~/.fuseraft/memory/agents/<agent>`) instead of the REPL memory store. |
| `--json` | off | Print one JSON object instead of a table, including each memory's body (see [Wire Protocol](protocol.md#resource-queries)). |

**Examples**

```bash
# List REPL memories
fuseraft memory list

# List a specific agent's memories
fuseraft memory list --agent reviewer
```

### `fuseraft memory agents`

List the agents that have stored memories, with how many each has.

```
fuseraft memory agents [--json]
```

`--json` prints one JSON object instead of a table (see [Wire Protocol](protocol.md#resource-queries)). Use `fuseraft memory list --agent <agent>` to see an agent's memories.

### `fuseraft memory delete`

Delete a stored REPL or agent memory by name, wipe the entire store, or clear all generated history.

```
fuseraft memory delete [name] [options]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `[name]` | Name of the memory to delete (as shown by `fuseraft memory list` or `/memory` in the REPL). |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--all` | off | Delete every stored memory instead of a single named entry. |
| `--agent <agent>` | — | Target the named agent's memory store (`~/.fuseraft/memory/agents/<agent>`) instead of the REPL memory store. |
| `--everything` | off | Clear all generated history under `~/.fuseraft/` for **every project**: logs, memories, session checkpoints and snapshots, orchestration run state, crash dumps and scratchpad. Provider config, API keys, schedules, installed skills and each project's own `.fuseraft/` are kept, including the objectives of a project in your home folder, which live in `~/.fuseraft/knowledge/objectives`. Lists what it will delete and asks first. Can't be combined with a name, `--all` or `--agent`. |
| `-y, --yes` | off | Skip the confirmation prompt for `--all` or `--everything`. Without it, a non-interactive session is refused. |

**Examples**

```bash
# Delete a single REPL memory by name
fuseraft memory delete build-command

# Wipe all REPL memories (prompts for confirmation)
fuseraft memory delete --all

# Wipe all memories for a specific agent, skipping confirmation
fuseraft memory delete --all --agent reviewer --yes

# Clear all generated history for every project (lists it, then asks)
fuseraft memory delete --everything
```

## `fuseraft objective`

Long-horizon objective tracking — create and monitor objectives that span multiple sessions.

Active objectives are summarised in the system prompt of every agent session and in compaction summaries so the team never loses sight of the big picture.

### `fuseraft objective create`

Create a new long-horizon objective.

```
fuseraft objective create [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-t, --title <text>` | interactive | Short title for the objective. |
| `-d, --description <text>` | — | What the objective achieves and why it matters. |
| `--tasks <list>` | — | Comma-separated initial remaining tasks. |

**Examples**

```bash
# Interactive (prompts for title)
fuseraft objective create

# Non-interactive
fuseraft objective create --title "Ship auth refactor" --description "Replace session tokens with JWTs" --tasks "Design,Implement,Test,Deploy"
```

---

### `fuseraft objective list`

List all objectives, optionally filtered by status.

```
fuseraft objective list [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-s, --status <status>` | — | Filter: `Active`, `Paused`, `Completed`, `Abandoned`. |
| `-a, --all` | off | Show all objectives regardless of status. |

**Examples**

```bash
# Show all objectives
fuseraft objective list

# Show only active objectives
fuseraft objective list --status Active
```

---

### `fuseraft objective status`

Show detailed status and progress for a single objective.

```
fuseraft objective status <id>
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<id>` | Objective ID (e.g. `OBJ-0001`). |

**Examples**

```bash
fuseraft objective status OBJ-0001
```

Output includes the title, description, status, computed completion percentage, completed and remaining task lists, and all session IDs that contributed work.

---

## `fuseraft context`

Manage reference material that is automatically available to all agents in a session.

When a session starts, fuseraft reads the context index and appends a summary block to every agent's system prompt. Agents can then call `read_file` to access the files — no extra tool is needed and no discovery step is required.

Files are stored in `.fuseraft/context/<name>/` inside the project working directory, so they are always inside the sandbox.

### `fuseraft context add`

Import a file or directory into the context store.

```
fuseraft context add <source> [options]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<source>` | Path to the file or directory to import. Supports `~` expansion. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --name <alias>` | Filename without extension (files) or directory name (dirs) | Short alias used to reference this item in agent prompts. Only letters, digits, hyphens, and underscores are allowed. |
| `-d, --description <text>` | — | Human-readable description appended to the context entry in agent prompts. |
| `--dir <path>` | Current directory | Project directory containing `.fuseraft/`. |

**Examples**

```bash
# Import a single file (name derived from filename: "architecture")
fuseraft context add ~/docs/architecture.pdf

# Import with an explicit alias and description
fuseraft context add ~/data/schema.sql --name db-schema --description "Production database schema"

# Import an entire directory
fuseraft context add ~/specs/ --name specs --description "Product specifications"

# Target a specific project directory
fuseraft context add ~/docs/runbook.md --dir ~/projects/my-app
```

**Binary document extraction:** When the source is a `.pdf`, `.docx`, `.pptx`, or `.xlsx` file, fuseraft automatically extracts the plain text and stores it as a `.txt` file. Agents read the extracted text via `read_file` — no `Document` plugin required. A note is printed on import:

```
✓ architecture — 1 file(s), 48.2 KB
  Extracted from architecture.pdf: PDF — 24 page(s) → architecture.txt
```

If extraction fails (encrypted file, corrupt format), the binary is stored with a warning and will not be readable by agents via `read_file`.

After importing, agents see an entry like this at the top of their system prompt:

```
CONTEXT — reference material imported for this session (use read_file to access):
  [db-schema] — Production database schema
    .fuseraft/context/db-schema/schema.sql  (12.4 KB, imported 2026-04-12)
```

### `fuseraft context replay`

Replays a saved REPL chat's requests under each [context policy](context-management.md#adaptive-context-policy), without calling a model, and compares what each would have sent: tokens, the share a warm cache would serve, tool results cut, and how many of those a later reply needed again.

```
fuseraft context replay <chat-id> [options]
```

| Option | Description |
|--------|-------------|
| `--budget <tokens>` | Context budget to replay with. Default: the chat model's window, as the REPL would use it |
| `--json` | One JSON object per policy on stdout |

```bash
fuseraft context replay 8af2106f
fuseraft context replay 8af2106f --budget 32000   # as if on a 32K model
```

See [Replaying a chat under each policy](context-management.md#replaying-a-chat-under-each-policy).

### `fuseraft context list`

List all imported context items.

```
fuseraft context list [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--dir <path>` | Current directory | Project directory containing `.fuseraft/`. |
| `--json` | off | Print one JSON object instead of a table (see [Wire Protocol](protocol.md#resource-queries)). |

**Examples**

```bash
fuseraft context list
fuseraft context list --dir ~/projects/my-app
```

### `fuseraft context remove`

Remove a context item and delete its copied files.

```
fuseraft context remove <name> [options]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<name>` | Alias of the context item to remove. |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--dir <path>` | Current directory | Project directory containing `.fuseraft/`. |

**Examples**

```bash
fuseraft context remove db-schema
fuseraft context remove specs --dir ~/projects/my-app
```

When the last item is removed the `index.json` file is also deleted, leaving the context directory clean.

---

## `fuseraft schedule`

Create, list, remove, and run scheduled fuseraft sessions using cron expressions. Jobs are stored as YAML files in `~/.fuseraft/schedule/`. No daemon is required — `fuseraft schedule run` is designed to be called by `cron`, `systemd.timer`, or any periodic scheduler.

### `fuseraft schedule add`

Create a new scheduled job.

```
fuseraft schedule add <name> --cron <expr> --task <description> [options]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<name>` | Unique job name, used as the YAML filename slug (e.g. `nightly-audit` → `~/.fuseraft/schedule/nightly-audit.yaml`). |

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--cron <expr>` | — | **Required.** Standard 5-field cron expression (minute hour day month weekday). Example: `"0 2 * * *"` for 2 AM UTC daily. |
| `-t, --task <text>` | — | **Required.** Task description passed to `fuseraft run` as the session goal. |
| `-c, --config <path>` | `.fuseraft/config/team.yaml` | Path to the orchestration config YAML used for this job. |
| `--work-dir <path>` | — | Working directory passed to `fuseraft run --work-dir`. |
| `-o, --output <path>` | — | Output transcript path template. Supports `{name}`, `{date}` (`yyyy-MM-dd`), and `{time}` (`HHmm`) substitutions. `~` is expanded. Example: `~/.fuseraft/logs/{name}-{date}.txt`. |
| `-d, --description <text>` | — | Human-readable description shown in `fuseraft schedule list`. |

**Examples**

```bash
# Run a security audit every night at 2 AM UTC
fuseraft schedule add nightly-audit \
  --cron "0 2 * * *" \
  --task "Run a security audit of the codebase and report findings" \
  --config .fuseraft/config/security-team.yaml \
  --output "~/.fuseraft/logs/nightly-audit-{date}.txt"

# Generate a weekly status report every Monday at 9 AM UTC
fuseraft schedule add weekly-report \
  --cron "0 9 * * 1" \
  --task "Generate a weekly status report" \
  --config .fuseraft/config/report.yaml \
  --description "Weekly stakeholder report"

# Run in a specific working directory
fuseraft schedule add dependency-check \
  --cron "0 6 * * *" \
  --task "Check for outdated dependencies and open a PR if any are found" \
  --work-dir ~/projects/my-app
```

The job file is written to `~/.fuseraft/schedule/{slug}.yaml`. The next scheduled run time is computed and saved immediately.

---

### `fuseraft schedule list`

List all scheduled jobs.

```
fuseraft schedule list
```

Displays a table with name, cron expression, next run time (UTC), last run time, and enabled status. Jobs that are currently due are highlighted in yellow with a `(due)` indicator.

Pass `--json` to print one JSON object instead (see [Wire Protocol](protocol.md#resource-queries)).

**Examples**

```bash
fuseraft schedule list
```

```
╭──────────────────┬─────────────┬──────────────────────┬──────────────────────┬─────────╮
│ Name             │ Cron        │ Next Run (UTC)        │ Last Run (UTC)       │ Enabled │
├──────────────────┼─────────────┼──────────────────────┼──────────────────────┼─────────┤
│ nightly-audit    │ 0 2 * * *   │ 2026-05-18 02:00      │ 2026-05-17 02:00     │ yes     │
│ weekly-report    │ 0 9 * * 1   │ 2026-05-18 09:00      │ never                │ yes     │
╰──────────────────┴─────────────┴──────────────────────┴──────────────────────┴─────────╯
```

---

### `fuseraft schedule remove`

Remove a scheduled job.

```
fuseraft schedule remove <name>
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<name>` | Name of the job to remove. |

Deletes the YAML file and any associated `.lock` file.

**Examples**

```bash
fuseraft schedule remove nightly-audit
```

---

### `fuseraft schedule enable` / `disable`

Turn a job on or off without removing it.

```
fuseraft schedule enable <name>
fuseraft schedule disable <name>
```

`schedule run` skips a disabled job unless it's named with `--name`. Enabling a job sets its next run to the next cron occurrence from now, so a run missed while it was disabled doesn't fire on the next tick.

---

### `fuseraft schedule run`

Execute all due jobs, or force-run a specific job by name.

```
fuseraft schedule run [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --name <name>` | — | Force-run a specific job, ignoring its schedule and enabled status. Omit to tick all due jobs. |
| `--dry-run` | off | Show which jobs would execute without actually running them. |

**How it works**

For each due job (or the named job when `-n` is used):

1. A `.lock` file (`{slug}.lock`) is created to prevent concurrent execution. If the lock already exists, the job is skipped with a warning.
2. The session is launched via `fuseraft run <task> --no-banner [--config …] [--work-dir …]`, capturing output to the configured `OutputPath` (or stdout if none is set).
3. After the run completes, `last_run` is set to the current UTC time, `last_exit_code` to the run's exit code (0 when it succeeded), and `next_run` is computed from the cron expression. The job YAML is updated atomically.
4. The lock file is removed.

The command exits with 1 if any job failed or a job file couldn't be read, and 0 otherwise, including when nothing was due. If it's stopped while a job runs (Ctrl+C, or a service manager), it stops the job too, saves what the job had printed, and leaves the job due, so the next tick runs it again.

**Examples**

```bash
# Tick all due jobs (designed to be called by cron every minute)
fuseraft schedule run

# Preview what would run without executing anything
fuseraft schedule run --dry-run

# Force-run a specific job now, regardless of schedule
fuseraft schedule run --name nightly-audit
```

**Setting up system cron**

Add a crontab entry that calls `fuseraft schedule run` every minute:

```
# m h dom mon dow command
* * * * * /usr/local/bin/fuseraft schedule run --no-banner >> ~/.fuseraft/logs/schedule.log 2>&1
```

Or use `systemd.timer` for finer control:

```ini
# ~/.config/systemd/user/fuseraft-schedule.service
[Unit]
Description=fuseraft scheduled session runner

[Service]
ExecStart=/usr/local/bin/fuseraft schedule run --no-banner
```

```ini
# ~/.config/systemd/user/fuseraft-schedule.timer
[Unit]
Description=Run fuseraft schedule every minute

[Timer]
OnCalendar=minutely
Persistent=true

[Install]
WantedBy=timers.target
```

```bash
systemctl --user enable --now fuseraft-schedule.timer
```

**Job YAML format**

Each job is stored as a plain YAML file in `~/.fuseraft/schedule/`:

```yaml
name: nightly-audit
description: Nightly security audit
cron: 0 2 * * *
task: Run a security audit of the codebase and report findings
config: .fuseraft/config/security-team.yaml
work_dir: ~/projects/my-app
output_path: ~/.fuseraft/logs/nightly-audit-{date}.txt
enabled: true
created_at: 2026-05-17T10:00:00+00:00
last_run: 2026-05-17T02:00:00+00:00
last_exit_code: 0
next_run: 2026-05-18T02:00:00+00:00
```

Jobs can be edited by hand — `fuseraft schedule run` reads the YAML fresh on each tick. Set `enabled: false` to temporarily pause a job without removing it.

---

## `fuseraft bot`

Create, run and answer [bots](bots.md): long-lived agents with a goal, triggers that wake them, their own notes and an inbox. A bot only wakes once you've enabled it (`bot new` enables the bot it creates). When the project has a git remote, one machine runs its bots at a time: see [Crews across machines](bots.md#crews-across-machines). Bot files are `.fuseraft/bots/<name>.md` in the current directory; their state is under `~/.fuseraft/bots/`. Every command works on the bots of the current directory.

### `fuseraft bot new`

```
fuseraft bot new <name> [options]
```

Writes `.fuseraft/bots/<name>.md`, checked before it's written, and enables it. Edit its instructions afterwards. With `--personal`, the file goes in your fuseraft home instead (`~/.fuseraft/bots/<project>/.personal/<name>.md`): a [personal bot](bots.md#personal-bots) runs on this machine, outside the project's crew.

| Flag | Default | Description |
|------|---------|-------------|
| `-d, --description <text>` | asked | One line saying what the bot is for. Required; asked for at a terminal. |
| `-g, --goal <text>` | asked | The ongoing outcome it works toward. Required; asked for at a terminal. |
| `-m, --model <id>` | your model | Model to run it on. |
| `--tools <list>` | read-only | Comma-separated tool names, or `*` for the REPL's usual set. |
| `--cron <expr>` | — | Wake on this cron schedule, in local time. Repeatable. |
| `--event <name>` | — | Wake on `ciFailed`, `issueOpened` or `mail`. Repeatable. |
| `--allow <rule>` | — | Allow a tool call while nobody is watching: a tool or plugin name, `shell`, or `shell: <command prefix>`. Repeatable. |
| `--team <path>` | — | A team file it may run with `bot_run_team`, as a path from the project root (`.fuseraft/config/swe.yaml`). Repeatable. See [Running a team](bots.md#running-a-team). Added in v1.55.0. |
| `--team-minutes <n>` | 120 | Wall-clock minutes one team run may take (`budget.maxTeamMinutes`). Needs `--team`. Added in v1.55.0. |
| `--worktree` | off | Give it its own git worktree on branch `bots/<name>`. |
| `--by <name>` | your user on this machine | Who created it, for the audit log, when a program acts for a person. |
| `--ask <rule>` | — | Have a person approve a call every time, even where `--allow` covers it: a tool, `shell: <command prefix>` or `path: <glob>`. Repeatable. |
| `--deny <rule>` | — | Refuse a call outright, with nobody asked. The same forms as `--ask`. Repeatable. See [Asking every time, and refusing](bots.md#asking-every-time-and-refusing). |
| `--personal` | off | Keep it out of the project: yours, on this machine. Refused if the project has a bot by that name. |
| `--json` | off | Print the new [Bot](protocol.md#bot) as one JSON object. |

### `fuseraft bot list` / `show` / `log`

```
fuseraft bot list [--json]
fuseraft bot show <name> [--json]
fuseraft bot log <name> [-n <count>] [--json]
```

`list` shows each bot's triggers (with the next cron time), last wake, wakes used today and pending inbox items. `show` adds its settings, notes, inbox and last five wakes. `log` prints its wakes newest first (default 10), with each one's outcome, denials, changed files and report.

### `fuseraft bot audit`

```
fuseraft bot audit <name> [-n <count>] [--json]
fuseraft bot audit <name> --verify [--expect <hash>] [--json]
```

Prints the bot's audit log, oldest first (the last 50 lines by default): every call its rules allowed, asked about or refused, with the rule; inbox answers with who gave them; chat calls; wakes; enables. `--verify` checks the hash chain instead, prints its head, and exits 1 when a line was changed, inserted, removed or moved. `--expect <hash>` also fails unless that line, a head printed earlier (its first 12 characters are enough), is still in the log. `--json` prints the entries as a list, or the check as `{bot, intact, lines, head, problem}`. See [The audit log](bots.md#the-audit-log).

### `fuseraft bot enable`

```
fuseraft bot enable <name> [--yes] [--by <name>] [--json]
```

Shows what the bot may do with nobody asked (model, tools, allowed calls, triggers, workspace, budget, and warnings for GitHub-woken bots and rules that allow any code), and enables it once you agree. Until then, and again after any of those change in its file, `bot tick` skips it and `bot wake` refuses. `--yes` enables without asking and is required when nobody is at the terminal. `--json` enables without asking and prints the [Bot](protocol.md#bot): the host is expected to have shown the person the bot first. `--by` names who enabled it in the audit log, when a program acts for a person. See [Enabling a bot](bots.md#enabling-a-bot).

### `fuseraft bot wake`

```
fuseraft bot wake <name> [message] [--sandbox <mode>] [--sandbox-network] [--sandbox-image <image>] [--by <name>] [--json]
```

Wakes the bot now and waits for the wake to end. The message is what you want done; without one, the bot checks on its goal. It counts against `budget.maxWakesPerDay`, and is stopped when it has used its tokens (`budget.maxTokens`, or what's left of `maxTokensPerDay`). Nothing is asked while it runs: approvals follow the bot's allow list, and the rest go to its inbox. Exits `1` when the wake didn't run (not enabled, busy, paused, out of budget), failed or timed out. `--sandbox` and its options run the bot's shell commands as `fuseraft repl` would ([Shell in a Container](shell-container.md)). `--by` names who asked for the wake, in its run log and audit log, when a program wakes it for a person. `--json` prints the run.

### `fuseraft bot tick`

```
fuseraft bot tick [--watch] [--interval <seconds>] [--dry-run] [--sandbox <mode>] [...]
```

Checks every bot's triggers and wakes the ones that are due, side by side, each at most once. Bots that aren't enabled, or have changed since, are skipped with a warning (said once with `--watch`). Paused and busy bots are skipped too. A trigger whose wake never started (no model configured, no worktree) stays due for the next tick. Without `--watch`, it checks once and exits, for cron or a systemd timer. With `--watch`, it checks every `--interval` seconds (default 60, at least 10) until Ctrl+C. `--dry-run` says which bots would wake and why, without waking them. The event triggers need the `gh` CLI, signed in.

When the project has a git remote, a tick first checks the [crew lease](bots.md#crews-across-machines): on the machine that runs the crew, every enabled bot is checked, and each wake claims what it's for on the remote first. On any other machine only personal bots are. If the remote can't be reached, no shared bot wakes and the tick exits `1`.

### `fuseraft bot serve`

```
fuseraft bot serve [--interval <seconds>] [--http-port <port>] [--bind <address>] [--tokens-file <file>] [--tls-cert <file>] [--tls-key <file>] [--sandbox <mode>] [...]
```

Runs `bot tick --watch` and serves the project's bots to a dashboard such as fuseraft-web: `GET /bots`, and `POST` to answer an inbox item or wake a bot ([Wire Protocol](protocol.md#bot-serve)). fuseraft-web adds it at `ws://<host>:<port>/attach` like any daemon. The port defaults to one derived from the project, two above `fuseraft serve`'s. `--bind`, `--tokens-file`, `--tls-cert` and `--tls-key` work as for [`fuseraft serve`](#fuseraft-serve): anything but loopback needs `FUSERAFT_SERVE_TOKEN` or a tokens file, and a `read` token can look but not answer or wake. Stops on Ctrl+C or SIGTERM.

### `fuseraft bot chat`

```
fuseraft bot chat <name> [--plain] [--sandbox <mode>] [...]
```

Opens the REPL as the bot (`fuseraft repl --bot <name>`), resuming its session in its workspace, with you there to approve. No wake starts while the chat is open.

### `fuseraft bot inbox`

```
fuseraft bot inbox [name] [--all] [--json]
```

What the bots are waiting on you for: tool calls their allow lists didn't cover, and questions. `--all` includes resolved items.

### `fuseraft bot approve` / `deny` / `answer`

```
fuseraft bot approve <name> <id> [--always]
fuseraft bot deny <name> <id> [reason]
fuseraft bot answer <name> <id> <answer>
```

Resolves an inbox item. The bot is told at its next wake. `approve` lets that exact call through once. `--always` adds the item's rule (for a shell command, `shell: <program> <first argument>`) to the bot file's `approvals.allow`, as a one-line edit you commit, and the bot stays enabled; a file it can't edit safely gets a grant on this machine instead. A chained, piped or redirected command can only be approved once. `deny`'s reason is passed to the bot. Who resolved it is recorded with the item: your git `user.name` on this machine, or `--by <name>` when a program answers for a person, as fuseraft-web does. Each takes `--json` and prints the resolved [BotInboxItem](protocol.md#botinboxitem).

### `fuseraft bot send`

```
fuseraft bot send <name> <message> [--by <name>]
```

Leaves the bot a message for its next wake, and records it in the audit log. A bot with an `event: mail` trigger is woken at the next tick. `--by` names the sender, to the bot and in the log, when a program sends for a person.

### `fuseraft bot pause` / `resume` / `rm`

```
fuseraft bot pause <name> [--by <name>]
fuseraft bot resume <name> [--by <name>]
fuseraft bot rm <name> [--yes] [--keep-state]
```

`pause` stops the bot's triggers waking it (`bot wake` refuses too) until `resume`. Both are recorded in the audit log, with `--by` as who did it when a program acts for a person. `rm` deletes the bot file and its state. Its worktree is removed only when it has no uncommitted changes. `--keep-state` deletes only the file. `rm` asks first unless `--yes`.

---

## `fuseraft crew`

Which machine runs the project's bots, when several could ([Crews across machines](bots.md#crews-across-machines)). Every command works on the project in the current directory and takes `--json`, printing a [Crew](protocol.md#crew).

```
fuseraft crew [status] [--cached] [--json]
fuseraft crew take [--yes] [--json]
fuseraft crew release [--json]
fuseraft crew lease on|off
```

| Command | |
|---------|---|
| `status` | Where the crew runs, checked on the remote now. `--cached` uses this machine's last check while it's recent, for an editor or dashboard that asks often. Exits `1` when the remote can't be reached. |
| `take` | Run the crew here from now on. When another machine runs it, asks first; `--yes` doesn't. That machine stops waking shared bots at its next check. |
| `release` | Hand the crew off: the lease lapses now, keeping where each bot's triggers stand, and the next machine that ticks takes it. |
| `lease off` / `on` | Stop or start coordinating through the remote, on this machine only. With the lease off, this machine wakes the bots on its own whatever other machines do. |

---

## `fuseraft work`

The crew's [work items](bots.md#work-items): what each station has, what waits on a person, and what finished work cost. Every command works on the project in the current directory. `--json` prints a [work item](protocol.md#work-items) (`list`: a list of them). `--by <name>` names who acted in the item's history, for a program that acts for a person. Added in v1.55.0.

```
fuseraft work [list] [--state <state>] [--station <bot>] [--all] [--json]
fuseraft work show <item> [--json]
fuseraft work add "<title>" --station <bot> [--detail <text>] [--after <item>]... [--source <text>] [--json]
fuseraft work resolve <item> "<answer>" [--to <bot>] [--json]
fuseraft work pass <item> <bot> [--note <text>] [--json]
fuseraft work cancel <item> [--note <text>] [--json]
fuseraft work retry <item> [--to <bot>] [--json]
```

| Command | |
|---------|---|
| `list` | Open items, those waiting on a person first. `--all` adds finished ones (kept 30 days); `--state` and `--station` narrow it. |
| `show` | One item in full: detail, branch, gate reports, cost, and its history. |
| `add` | Queue work at a station, a bot of the crew. It wakes that bot if it has an `event: work` trigger. `--after` makes it wait for another item; `--source` keeps the same source from being queued twice. |
| `resolve` | Answer an item in the exception queue. It's queued again at its station, or at `--to`, with the answer in its history for the bot to read. |
| `pass` | Move an open item to another station's queue. |
| `cancel` / `retry` | Stop an open item; queue a failed or cancelled one again. |

---

## `fuseraft policy`

Shows the [organization policy](governance.md#organization-policy) in force, from `FUSERAFT_POLICY`, `/etc/fuseraft/policy.yaml` or `%ProgramData%\fuseraft\policy.yaml`, and lists the team files in the project's `.fuseraft/config/` that break it. Exits `1` when one does, or when the policy doesn't load. `--json` prints a [Policy](protocol.md#policy). Added in v1.55.0.

```
fuseraft policy [--json]
```

---

## `fuseraft serve`

Starts a long-lived idle-mode daemon: the agent team is built once, then the process waits for a human (`fuseraft attach`) or another agent (over MCP) to dispatch a task, instead of exiting after a single run the way `fuseraft run`/`fuseraft schedule run` do. One daemon serves one working directory and one orchestration config for its whole lifetime; tasks are processed one at a time (fuseraft's orchestrators assume a single shared conversation history), so dispatching is fire-and-forget — poll for the result.

```
fuseraft serve [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-c, --config <path>` | `.fuseraft/config/team.yaml` | Orchestration config the daemon runs for its whole lifetime. |
| `--work-dir <path>` | config's `security.fileSystemSandboxPath`, else current directory | Working directory for the daemon's whole lifetime. |
| `--http-port <port>` | derived from the project path (like `--socket`) | Port for the MCP (streamable-HTTP) endpoint at `/mcp`. Fixed rather than OS-assigned because another agent needs a stable address to configure ahead of time, unlike a human who can read a printed URL — but per-project rather than one hardcoded number for every project, so two daemons for two different projects don't collide on the same default port. |
| `--bind <address>` | `localhost` | Address the HTTP listener (MCP at `/mcp`, attach WebSocket at `/attach`) listens on: `localhost`, an interface IP, or `0.0.0.0` for every interface. Anything but loopback requires the `FUSERAFT_SERVE_TOKEN` environment variable. When it's set, every request to `/mcp` and `/attach` must send `Authorization: Bearer <token>`. |
| `--socket <path>` | `~/.fuseraft/run/<project-hash>.sock` | Unix domain socket `fuseraft attach` connects to. Lives in a short, flat directory (not under the per-project state tree) because AF_UNIX socket paths are capped at 108 bytes on Linux. |
| `--tls-cert <file>` | off | Serve `/mcp`, `/attach` and the A2A endpoints over TLS (`https://`, `wss://`). A PEM certificate, with its key in `--tls-key` or the same file, or a `.pfx`/`.p12` whose password is in `FUSERAFT_SERVE_TLS_PASSWORD`. The daemon prints the certificate's SHA-256 fingerprint, for clients that pin a self-signed certificate. |
| `--tls-key <file>` | — | The PEM private key for `--tls-cert`. |
| `--tokens-file <file>` | — | Named bearer tokens, one `name token [full\|read]` per line (`#` starts a comment; tokens are at least 16 characters), so each client gets its own. A `read` token can watch over `/attach` and call `get_status`/`get_result`, but can't dispatch tasks. Re-read when it changes: a removed or rescoped token stops working as it was and its connections are closed. Client ids are kept per token. Must be readable only by you (`chmod 600`). Works alongside `FUSERAFT_SERVE_TOKEN`, which is the token named `default`. |
| `--reconnect-grace <seconds>` | `60` | How long a running task's approval waits for its client to reconnect after the connection drops, before `--unattended-policy` decides. Applies to WebSocket clients that send a `Fuseraft-Client-Id` header (fuseraft-web does); such a client also gets the results that finished while it was away. `0` decides at once. |
| `--unattended-policy <deny\|allow>` | `deny` | What happens to a mutating tool call (shell/write/git-push/etc.) when nobody is attached. `deny` — a task dispatched by another agent with no human watching is denied by default. `allow` — auto-approve, for trusted unattended pipelines. |
| `--auto-objective <id>` | — | Objective ID (e.g. `OBJ-0001`, from `fuseraft objective list`) whose `RemainingTasks` the daemon pulls from and runs on its own whenever idle, instead of only running tasks it's explicitly dispatched. Repeatable. |
| `--a2a` | off | Also host the config's agents over A2A, one endpoint per agent at `/{AgentName}`, so another fuseraft team can add them as `remoteAgent` members. A call runs only that agent, under `--unattended-policy`. See [Serve — Hosting agents over A2A](serve.md#hosting-agents-over-a2a). |
| `--a2a-port <port>` | MCP port + 1 | Port for the A2A endpoints. |
| `--a2a-bind <address>` | `localhost` | Address the A2A endpoints listen on: `localhost`, an interface IP, or `0.0.0.0` for every interface. Anything but loopback requires the `FUSERAFT_A2A_TOKEN` environment variable or `--a2a-tokens-file`; every request must then send `Authorization: Bearer <token>`. |
| `--a2a-tokens-file <file>` | — | Named bearer tokens for the A2A endpoints, in the `--tokens-file` format, so each caller gets its own and can't continue another's conversations. Re-read when it changes. Must be readable only by you (`chmod 600`). A `read` token is refused, since every A2A call runs an agent. Works alongside `FUSERAFT_A2A_TOKEN`, which is the token named `default`. Added in v1.51.0. |
| `--a2a-isolate` | off | Run each A2A caller's agents in a container of its own (podman or docker, Linux only), with its own clone of the project's current branch. What its agents change stays in the clone. Needs a token per caller. See [Serve — A container per caller](serve.md#a-container-per-caller). Added in v1.51.0. |
| `--a2a-image <image>` | the dev container's image, else a general one | The image `--a2a-isolate` uses. It needs `git` and the project's toolchain. Added in v1.51.0. |
| `--a2a-agent <name>` | every local agent | Agent to host over A2A. Repeatable. An agent that is itself a `remoteAgent` can't be hosted. |

Only one daemon may run per project at a time, enforced by a pidfile at `~/.fuseraft/state/{project}/serve.pid`; a second `fuseraft serve` in the same working directory refuses to start while the first is alive. `Ctrl+C` shuts the daemon down gracefully — it finishes the in-flight task (if any), then removes the pidfile and socket.

**Autonomous objective work.** `--auto-objective` is opt-in and explicit — an objective sitting in `.fuseraft/knowledge/objectives/` never runs on its own just because it exists; you have to name it. Once named, whenever the daemon goes idle it checks that objective's `RemainingTasks` and, if there's an entry, runs it exactly like any other dispatched task (same queue, same live broadcast to attached observers as an `auto_dispatched` event, same checkpointing) — no external `dispatch_task` call or human involved. It keeps chugging through `RemainingTasks` until the list is empty, then goes back to idle. Two safety notes:
- **No extra trust.** A self-picked task has no attach-connection origin, so its mutating tool calls are still gated by `--unattended-policy` exactly like an MCP-dispatched task — self-initiated work doesn't get a free pass. Pair `--auto-objective` with `--unattended-policy allow` if you actually want it to get things done unattended.
- **Failure-skip, not infinite retry.** A task that fails 3 times in a row (in-memory count, reset on success, not persisted) stops being auto-picked — it's still visible in `RemainingTasks` for you to inspect, fix, or re-run explicitly via `dispatch_task`, but the daemon won't keep burning API calls retrying it unattended.

**MCP tool surface** (at `http://localhost:<port>/mcp`, streamable-HTTP; localhost-only and unauthenticated unless `--bind` and `FUSERAFT_SERVE_TOKEN` say otherwise):

| Tool | Description |
|------|-------------|
| `dispatch_task(task, objectiveId?)` | Enqueues a task and returns immediately with `{ sessionId, status: "queued", position }`. `position` is how many tasks are ahead of it (running + earlier-queued) — `0` means it runs next. `objectiveId` (e.g. `OBJ-0001`) optionally links the task's progress to an existing `fuseraft objective`. |
| `get_status(sessionId)` | Current status (`queued`/`running`/`completed`/`failed`), queue position (while queued), turn count, last agent, and a short excerpt of the last message. |
| `get_result(sessionId)` | Final result once the task has finished: success flag, error message (if any), and the full message list. Returns `{ status: "queued" }`/`{ status: "running" }` if it hasn't finished yet — poll again. |

A mutating tool call in an MCP-dispatched task is gated by `--unattended-policy` regardless of whether a human happens to be attached at the time — attaching doesn't retroactively make a bystander an approver for work they didn't ask for (see `fuseraft attach` below for what *is* shared with attached observers).

**Examples**

```bash
# Start a daemon for the current project, deny unattended mutating actions (default)
fuseraft serve

# Point at a specific config, allow trusted unattended pipelines to skip approval
fuseraft serve --config .fuseraft/config/devops-team.yaml --unattended-policy allow

# Accept attach and MCP clients from other machines
FUSERAFT_SERVE_TOKEN=... fuseraft serve --bind 0.0.0.0

# The same, over TLS
FUSERAFT_SERVE_TOKEN=... fuseraft serve --bind 0.0.0.0 --tls-cert serve.crt --tls-key serve.key

# A token per client, revocable by editing the file
fuseraft serve --bind 0.0.0.0 --tls-cert serve.crt --tls-key serve.key --tokens-file /etc/fuseraft/tokens

# Host the Tester agent for teams on other machines
FUSERAFT_A2A_TOKEN=... fuseraft serve --a2a --a2a-bind 0.0.0.0 --a2a-agent Tester

# The same, with a token per caller, so callers can't continue each other's conversations
fuseraft serve --a2a --a2a-bind 0.0.0.0 --a2a-agent Tester --a2a-tokens-file /etc/fuseraft/a2a-tokens
```

```bash
# From another agent/process, over MCP (any MCP client works — this is the
# ModelContextProtocol C# client SDK's shape):
dispatch_task(task: "Add input validation to the signup form")
# → { "sessionId": "58440fde", "status": "queued" }
get_result(sessionId: "58440fde")
# → { "status": "completed", "succeeded": true, "messages": [...] }
```

Unfinished tasks survive a restart: the queue is saved under `~/.fuseraft/state/<project>/serve-queue.json`, and on the next start the task that was running resumes from its saved session, followed by the queued ones. SIGTERM shuts down like Ctrl+C. See [Serve — restarting the daemon](serve.md#from-another-machine-over-websocket).

**Not yet supported:** multiple concurrent working directories behind one daemon, hosting the whole team as one A2A agent, A2A streaming, and a Windows named-pipe equivalent for `--socket` (Unix domain sockets only).

---

## `fuseraft acp`

Serves the [Agent Client Protocol](https://agentclientprotocol.com) over stdio, so editors such as Zed and JetBrains IDEs can run fuseraft chats. The editor starts it; you don't run it yourself. Setup for each editor is in [Editors (ACP)](acp.md).

```bash
fuseraft acp [--model <id>] [--plugins <list>] [--yolo] [--sandbox container]
```

| Option | Description |
|--------|-------------|
| `--model <id>` | Model for every chat, instead of the configured default. |
| `--plugins <list>` | Comma-separated optional plugins to enable, as for `fuseraft repl`. |
| `--yolo` | No approval prompts and no sandbox, as for `fuseraft repl`. |
| `--sandbox <MODE>`, `--sandbox-network`, `--sandbox-image <IMAGE>` | Run the agent's shell commands in a container, as for `fuseraft repl`. |

Each thread the editor opens is a `fuseraft repl --vscode` process. Approvals become permission requests, with Allow, Always allow, Deny and Never allow. MCP servers the editor passes join that chat. Reopening a thread resumes the chat and sends the whole conversation back. stdout carries only JSON-RPC; logs go to stderr.

---

## `fuseraft attach`

Connects to a running `fuseraft serve` daemon's socket and lets you dispatch tasks to it interactively — a human front door alongside the MCP one. Whatever you type is sent as a task; the daemon streams back a `queued` acknowledgement (with your queue position), live progress for *whatever task is currently running* (not just your own), and a final result, before prompting you for the next task.

```
fuseraft attach [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--socket <path>` | `~/.fuseraft/run/<project-hash>.sock` | Path to the daemon's attach socket. Must match the daemon's actual socket (same project directory, or an explicit `--socket` passed to both). |
| `--url <ws-url>` | — | Attach over WebSocket instead, e.g. `ws://build-box.lan:24601/attach` (the daemon prints its URL). Sends `FUSERAFT_SERVE_TOKEN` as a bearer token when it's set. Can't be combined with `--socket`. |
| `--cert-sha256 <fingerprint>` | — | With a `wss://` `--url`: trust the daemon's certificate only if its SHA-256 fingerprint is this, the one `fuseraft serve --tls-cert` prints (colons optional). For a self-signed certificate; any other certificate is refused. |
| `--client-id <id>` | — | With `--url`: attach as this client (1–64 of `A-Z a-z 0-9 - _`). Attach again with the same id within the daemon's `--reconnect-grace` and you pick up your running task and its approval, and see the results that finished while you were away. |

With a read-only token (`read` in the daemon's `--tokens-file`), `fuseraft attach` only watches: it shows the daemon's progress without a task prompt.

Any number of clients may attach concurrently. Every attached connection sees the daemon's live progress (which agent is working, which tool it's calling) regardless of who dispatched the running task — it's a shared view, like several people watching one dashboard. Approval prompts for mutating tool calls, however, go only to the connection that actually dispatched the task in question; a connection that's just watching is never asked to approve someone else's (or an agent's) action.

**Example** — two people attached at once; one dispatches, the other just watches:

```bash
fuseraft attach   # first terminal
```

```
Attached → /home/user/.fuseraft/run/1f92641edb0442bd.sock. Type a task and press Enter. Ctrl+C to detach.
> Run the test suite and tell me if anything fails
queued → session a1b2c3d4 (running next)
→ Assistant is working...
  Assistant → shell_run(npm test)
Approval requested (shell_command):
{"type":"approval_request","kind":"shell_command","command":"npm test"}
Approve? (y/N): y
✓ done
All 42 tests passed.
>
```

```bash
fuseraft attach   # second terminal, attached at the same time
```

```
Attached → /home/user/.fuseraft/run/1f92641edb0442bd.sock. Type a task and press Enter. Ctrl+C to detach.
> → Assistant is working...
  Assistant → shell_run(npm test)
```

The second terminal sees the same `agent_starting`/`tool_calling` progress live, but never the `approval_request` — that went only to the terminal that dispatched the task.

---

## `fuseraft templates`

Manage the templates `fuseraft init` writes from. See [Templates](templates.md) for the format.

### `fuseraft templates list`

```
fuseraft templates list [--json]
```

Lists every template `init` can use: the project's (`.fuseraft/templates/`), yours (`~/.fuseraft/templates/`) and the built-ins, with each one's source and variables. Notes any template hidden by another of the same name, and any that failed to load. `--json` prints the same list as `init --list-templates --json`.

### `fuseraft templates validate`

```
fuseraft templates validate [template]
```

| Argument | Default | Description |
|----------|---------|-------------|
| `[template]` | `.` | A template name, or the path to a template folder or team file. |

Renders the template with sample values, with and without an endpoint, and loads the result as `fuseraft run` would. Writes nothing. Exits 1 on an error (an unknown variable, a team that doesn't load); warns about routes an agent is told to take but doesn't have, unused variables, and a template that never uses `{{model}}`.

### `fuseraft templates add`

```
fuseraft templates add <path> [--project] [--force]
```

| Flag | Description |
|------|-------------|
| `--project` | Install into `.fuseraft/templates/` to share it through the repo, instead of `~/.fuseraft/templates/`. |
| `-f, --force` | Replace an installed template of the same name. Files the new version dropped are removed. |

Checks a template folder as `validate` does, then copies it (without `.git/`) under its name. Installing one with a built-in's name replaces that built-in for you, or for the project.

### `fuseraft templates remove`

```
fuseraft templates remove <name> [--project]
```

Deletes an installed template; `--project` removes the project's copy. Built-ins can't be removed.

---

## `fuseraft skills`

Install, list, remove, and validate global skills available to all agent sessions. Skills are stored in `~/.fuseraft/skills/` and registered in an FTS5 search index so fuseraft can automatically identify which ones are relevant to a given task.

See [Skills](skills.md) for an overview of how skills work and how to write them.

### `fuseraft skills add`

Copy a skill into `~/.fuseraft/skills/` and add it to the search index.

```
fuseraft skills add <source> [--path <dir>] [--ref <name>]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<source>` | Path to a skill directory (containing `SKILL.md`) or directly to a `SKILL.md` file. Supports `~` expansion. Or a git repository URL: `https://`, `ssh://`, `git@host:path` or `file://`, on any host. Git URLs added in v1.50.0. |

**Options**

| Option | Description |
|--------|-------------|
| `--path <dir>` | For a git repository: the skill's folder in it. Needed when the repository holds more than one skill; without it, the error lists them. Added in v1.50.0. |
| `--ref <name>` | For a git repository: the branch or tag to install from. Default: the repository's default branch. Added in v1.50.0. |

From a git repository, fuseraft makes a shallow clone with the `git` on your PATH, installs the skill at the repository's root (or the only one in it, or the one `--path` names) and deletes the clone. Git never asks for a password, so a private repository needs credentials git already has, such as an SSH key or a credential helper. Symbolic links in the repository are left out, so a repository can't link to a file elsewhere on your machine and have it copied in. Plain `http://` and `git://` URLs are refused. A skill's scripts run on your machine when it's used: read a skill before you install it from a source you don't know.

The slug is derived from the `name:` field in the `SKILL.md` frontmatter. If no `name:` field is present, the source directory name is used. If a skill with the same slug already exists it is updated in place — the installed copy is made to mirror the source exactly, so a file deleted or renamed at the source since the last `add` is pruned from `~/.fuseraft/skills/<slug>/` too, not just left behind, and directories left empty by that pruning are removed. The whole skill directory is copied except for a `.git` directory or `.git` file, which is never copied; pointing at a bare `SKILL.md` file copies only that file.

**Examples**

```bash
# Install a skill from a sibling repository
fuseraft skills add ../skills/sandbox-test

# Install from a personal skills library
fuseraft skills add ~/my-skills/triage

# Point directly at a SKILL.md file
fuseraft skills add ~/my-skills/triage/SKILL.md

# Install one skill from a git repository that holds several
fuseraft skills add https://github.com/fuseraft/skills.git --path commit

# Install from a tag
fuseraft skills add git@gitlab.example.com:team/skills.git --path triage --ref v2.0.0
```

A REPL chat that's already open picks up the new skill before its next message; there's no need to restart it.

---

### `fuseraft skills list`

List all installed global skills.

```
fuseraft skills list
```

Displays a table with the slug, description, `compatibility` field (if any), and Agent Skills specification conformance (`✓`/`✗`) for each skill found under `~/.fuseraft/skills/`. Run `fuseraft skills validate` for details on any `✗` entries.

**Examples**

```bash
fuseraft skills list
```

---

### `fuseraft skills remove`

Remove an installed global skill and drop it from the search index.

```
fuseraft skills remove <slug>
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `<slug>` | Slug of the skill to remove, as shown by `fuseraft skills list`. |

**Examples**

```bash
fuseraft skills remove triage
```

---

### `fuseraft skills curation-log`

View the skill curation log. Every curation attempt — success, skip, or failure — is recorded in `~/.fuseraft/skill-curation.jsonl`.

```
fuseraft skills curation-log [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --last <N>` | all | Show only the last N entries. |
| `--outcome <outcome>` | — | Filter by outcome: `created`, `updated`, `skipped`, `no_skill`, `failed`. |
| `--source <source>` | — | Filter by source: `run` or `repl`. |
| `--path <path>` | `~/.fuseraft/skill-curation.jsonl` | Override the log file path. |

**Examples**

```bash
# View the full curation log
fuseraft skills curation-log

# Show only failures
fuseraft skills curation-log --outcome failed

# Show the last 20 entries from REPL sessions
fuseraft skills curation-log --last 20 --source repl
```

See [Configuration → Skill curation](configuration.md#skill-curation) for the log format and outcome reference.

---

### `fuseraft skills validate`

Validate a `SKILL.md`'s frontmatter against the [Agent Skills specification](https://agentskills.io/specification) — fuseraft's equivalent of the spec's own recommended `skills-ref validate` tool. Checks the `name` field's format, length, and match against its parent directory name; the `description` field's presence and length; and the `compatibility` field's length. Uses the same validator fuseraft's orchestration skills provider applies at load time, so a skill that passes here is guaranteed to load identically in both the REPL and `fuseraft run` sessions.

```
fuseraft skills validate [path]
```

**Arguments**

| Argument | Description |
|----------|-------------|
| `[path]` | Path to a skill directory to validate. Omitted: validates every skill under `~/.fuseraft/skills/`. |

Exits with status `0` when every checked skill is fully conformant, `1` otherwise.

**Examples**

```bash
# Validate every installed skill
fuseraft skills validate

# Validate a skill before installing it
fuseraft skills validate ../skills/sandbox-test
```

---

## `fuseraft log`

View fuseraft log files. Orchestration session logs (`fuseraft log events`) are read from the global `~/.fuseraft/logs/sessions/` directory. REPL and application logs are read from the current project's `.fuseraft/logs/` directory.

### `fuseraft log events`

View the orchestration event log produced by `fuseraft run` sessions.

```
fuseraft log events [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --last <N>` | all | Show only the last N entries. |
| `--session <id>` | — | Filter by session ID (prefix match). |
| `--event <type>` | — | Filter by event type (e.g. `session_error`, `tool_blocked`, `validation_fail`). |
| `--path <path>` | session-scoped | Override the log file path. Omit to read all sessions, or use `--session` to scope to one. |

**Examples**

```bash
# Tail the 50 most recent events
fuseraft log events --last 50

# Show all errors from the current project
fuseraft log events --event session_error

# Show all events for a specific session
fuseraft log events --session a3f92c1d
```

---

### `fuseraft log repl`

View the REPL event log produced by interactive `fuseraft repl` sessions.

```
fuseraft log repl [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --last <N>` | all | Show only the last N entries. |
| `--session <id>` | — | Show only the matching session's log (ID or unique prefix), instead of every session. |
| `--event <type>` | — | Filter by event type (e.g. `command`, `skill_curation_complete`, `assistant_response`). |
| `--path <path>` | all session logs under `~/.fuseraft/logs/{project_slug}/repl_events/` | Override the log file path. |

**Examples**

```bash
# Show the last 50 REPL events
fuseraft log repl --last 50

# Show all slash commands issued in the current project
fuseraft log repl --event command

# Show curation events only
fuseraft log repl --event skill_curation_complete
```

---

### `fuseraft log cache`

Summarize how much of each REPL request the provider served from its prompt cache, and why the requests that mostly missed did. Run it from the directory you started `fuseraft repl` in. It reads the session's REPL event log and prints counts only: no prompts, code, or file contents.

```
fuseraft log cache [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--session <id>` | the latest session | Report on the matching session (ID or prefix). |
| `--all` | — | Report on every session in the project, one line each, then all of them together. |
| `--path <path>` | — | Read this REPL event log file instead. |

**Example**

```
$ fuseraft log cache
Session 380abb9b · grok-4.7 · 9 requests · 3 turns
  Prompt tokens   68.6K   cached 32%   written 0
  Subagents       3 of those requests
  Cache misses    6 of 9 requests under 50% cached
    first request          2        9K uncached
    idle over 5 min        1      9.2K uncached
    nothing changed        3       27K uncached
  Compactions     none
  Budget          200K (repl.contextBudget) · compacts at 75% (150K)
```

A request is a miss when less than half its prompt came from cache (prompts under 1,024 tokens, too small to cache, aren't counted). Each miss is put down to one of:

| Reason | What happened | What to look at |
|--------|---------------|-----------------|
| `first request` | The first request of the session or of a subagent run: nothing was cached yet. | Expected. |
| `idle over 5 min` | Nothing changed, but more than 5 minutes passed since the previous request, the shortest common cache lifetime. | Expected after a pause. |
| `nothing changed` | The request resent the previous one unchanged and still missed: the provider's cache was cold or evicted, or the request reached a different server. | The provider or gateway: session affinity, or a model whose caching is best effort. |
| `compaction` | Compaction replaced the history with a summary. | How often it compacts: `repl.contextBudget`, `repl.autoCompactThreshold`. |
| `history trim` | The oldest turns were dropped to fit the budget. | As for compaction. |
| `history rewritten` | The stored history changed some other way, such as a resumed or forked chat. | |
| `stale-read drop` | Superseded file reads, writes, or shell output were removed from the request. | |
| `in-turn trim` | A long turn neared the budget and its older rounds were shortened. | The budget. |
| `overflow retry` | The provider rejected the request as too large and it was retried with tool results cut down. | The budget is above the model's real limit. |
| `tools changed` | The tool list changed (`/tools`, `/model`, an MCP server), and providers put tools ahead of every message. | Expected after a change. |

`written` is how many tokens were stored in the cache. It's reported for Claude, natively or through a gateway such as LiteLLM; 0 there means the requests' cache breakpoints aren't reaching the provider. The `Budget` line is the context budget the REPL compacts against and where it came from: `repl.contextBudget`, the model's input limit from its provider, or an estimate from the model's name (see "Compacting a session").

---

### `fuseraft log app`

View the application log. fuseraft writes Warning-level and above messages here for diagnostics that survive past the terminal session.

```
fuseraft log app [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `-n, --last <N>` | `50` | Show the last N lines. |
| `--level <level>` | — | Filter by Serilog level token: `inf`, `wrn`, `err`, `dbg`. |
| `--path <path>` | `~/.fuseraft/logs/{project_slug}/app.log` | Override the log file path. |

**Examples**

```bash
# Show the last 50 lines
fuseraft log app

# Show only errors
fuseraft log app --level err

# Show the last 200 lines
fuseraft log app --last 200
```

---

## `fuseraft models`

List all models available from the configured provider.

```
fuseraft models
```

Reads `~/.fuseraft/settings.json` to resolve the provider endpoint and API key, then calls the provider's models listing endpoint (`GET {endpoint}/models` for OpenAI-compatible providers; `GET {endpoint}/api/tags` for Ollama; `GET {endpoint}/v1/models` with `x-api-key` auth via `Anthropic.SDK` for the native `anthropic` provider). The currently configured model is highlighted.

If `~/.fuseraft/settings.json` is missing or incomplete, the command runs the same interactive setup wizard as `fuseraft repl` — prompting for a provider URL and API key, then a model picked from the live list — and saves the result before fetching the model list. Use `fuseraft settings show` to inspect the rest of the file (sampling, REPL, telemetry, and skill-curation defaults) without making a network call.

The output ends with a hint pointing at `fuseraft repl --model <id>` (and `--save` to make it the default) — see [`fuseraft repl`](#fuseraft-repl) above.

Pass `--json` to print one JSON object instead, marking the configured model `current` (see [Wire Protocol](protocol.md#resource-queries)). With `--json` an unconfigured install is an error rather than a setup wizard.

To list another connection's models without touching the config, name it with `--provider` (`openai`, `anthropic`, `xai`, `google`, `mistral`, `deepseek` or `ollama`, which use their public endpoint) and/or `--endpoint` (alone, an OpenAI-compatible server). The key comes from `FUSERAFT_API_KEY`, never from the config or keychain, and a local server needs none. fuseraft-web's profile form uses this.

```bash
FUSERAFT_API_KEY=… fuseraft models --provider xai
fuseraft models --provider ollama --endpoint http://gpu-box:11434
```

**Example**

```bash
fuseraft models
```

```
  Available models from https://api.anthropic.com (12)

  claude-3-5-haiku-20241022
  claude-3-5-sonnet-20241022
  claude-3-haiku-20240307
  claude-sonnet-5-5  ← current
  …
```

---

## `fuseraft update`

Fetch the latest release from GitHub and atomically replace the running binary.

```
fuseraft update [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--check` | off | Report whether a newer release is available without downloading or installing anything. |

The command detects the current platform and architecture, downloads the matching release archive (`fuseraft-<version>-<rid>.tar.gz`), and installs the new binary.

**Linux / macOS** — the new binary is written to a `.new` sidecar file and atomically renamed over the original. This works even while fuseraft is running because `rename()` is inode-level.

**Windows** — Windows locks the running executable and cannot rename it in place. `fuseraft update` instead writes the new binary as `fuseraft.exe.pending` in the same directory, then launches `fuseraft-update.exe` in a new console window and exits. The updater:
1. Waits a moment for the calling fuseraft process to exit.
2. Checks for any remaining fuseraft instances and asks whether to kill them.
3. Renames `fuseraft.exe` → `fuseraft.exe.backup` (blocks new launches during the swap).
4. Moves `fuseraft.exe.pending` → `fuseraft.exe`.
5. Deletes the backup and reports success.

`fuseraft-update.exe` lives alongside `fuseraft.exe`; it is included in every Windows release archive, and `install.ps1` installs both. If it's missing (installs made with `install.ps1` before October 2026 only got `fuseraft.exe`), `fuseraft update` restores it from the release it just downloaded.

After a successful update, the command clears the runtime cache: the folder each release unpacks its native libraries into on its first run (`~/.net/fuseraft`, or `%TEMP%\.net\fuseraft` on Windows). On Linux and macOS it keeps the running version's folder for anything still running it. On Windows, `fuseraft-update.exe` clears all of them, since no fuseraft is running by then. A folder that another fuseraft process still has open is skipped, and the next update tries it again.

If the current version already matches or exceeds the latest release the command exits immediately with no changes.

**Examples**

```bash
# Check whether an update is available
fuseraft update --check

# Download and install the latest release
fuseraft update
```

---

## `fuseraft uninstall`

Remove the fuseraft CLI. With `--purge`, also remove everything it keeps on this machine.

```
fuseraft uninstall [options]
```

**Options**

| Flag | Default | Description |
|------|---------|-------------|
| `--purge` | off | Also delete your fuseraft home (`~/.fuseraft`, or `FUSERAFT_HOME`), every fuseraft entry in the OS keychain, and fuseraft's temp files. Running fuseraft in your home folder puts that folder's project files (a team file, bots, docs, objectives) in `~/.fuseraft` too; the plan names them, since a purge removes them with the rest. |
| `--dry-run` | off | Show what would be removed and change nothing. |
| `-y`, `--yes` | off | Don't ask for confirmation. Required when stdin isn't a terminal. |

It lists what it will remove and what it leaves, then asks before changing anything.

**Removed**

- The binary that's running, and the files an install or update leaves beside it (`fuseraft.new`; on Windows also `fuseraft-update.exe`, `fuseraft.exe.pending`, `fuseraft.exe.backup`).
- The runtime cache: the native libraries each release unpacks on its first run, one folder per version. It's `~/.net/fuseraft`, or `%TEMP%\.net\fuseraft` on Windows, or `fuseraft` under `DOTNET_BUNDLE_EXTRACT_BASE_DIR` when that's set.
- On Windows, the `PATH` entry `install.ps1` added, and the `%LOCALAPPDATA%\fuseraft\bin` folder. This happens only when that folder holds nothing but fuseraft, because a custom `-InstallDir` may be shared with other tools. A running exe can't delete itself on Windows, so `fuseraft.exe` is removed a few seconds after the command exits. Terminals that are already open keep the old `PATH` until you reopen them.
- With `--purge`:
  - Your fuseraft home: config, chats and sessions, memory, skills, logs, schedules.
  - Every keychain entry fuseraft saved under the service `fuseraft-cli`: API keys for each endpoint and MCP OAuth sign-ins. These are listed by name before anything is deleted, and checked again afterwards. Keychain entries belong to your OS user, not to a `FUSERAFT_HOME`, so this removes the ones every fuseraft home on this account saved.
  - Temp files: `fuseraft/` and leftover drafts in the system temp folder.

**Left in place**

- **Project `.fuseraft/` folders.** They can hold team files, agents and skills you wrote and committed, so they're never deleted. The command lists the ones it finds by looking at where your saved chats and sessions ran.
- **Whatever runs `fuseraft schedule run`.** The command shows the crontab lines and systemd user units it finds that run fuseraft. Remove them yourself; on Windows, check Task Scheduler.
- **`~/.fuseraft` while `FUSERAFT_HOME` points somewhere else.** The command names it. Run the command again with `FUSERAFT_HOME` unset to purge it.
- **The VS Code extension.** The command says so if it's installed. See [VS Code — Uninstalling](vscode.md#uninstalling).

**Safety checks**

- `--purge` refuses to run while another fuseraft process is running, including VS Code chats and `fuseraft serve`, because it would write new data as soon as the old data is gone. On Windows this applies without `--purge` too, since a running `fuseraft.exe` is locked.
- `--purge` refuses a fuseraft home that is your home folder, contains it, is the root of a drive, or doesn't look like a fuseraft home (no config, sessions or logs in it). This guards against a mistaken `FUSERAFT_HOME`.
- `--purge` refuses to run under `sudo`, where it would delete root's data and keys instead of yours. For a `--system` install in `/usr/local/bin`, run `fuseraft uninstall --purge` as yourself. It removes your data first, then prints the `sudo rm` command for the binary.
- A development build run through `dotnet` has no binary to remove. `--purge` still works.

The exit code is 0 when everything listed was removed, and 1 when something was refused, declined, or left behind. The output says what was left and how to remove it.

**Examples**

```bash
# See what would go, without changing anything
fuseraft uninstall --purge --dry-run

# Remove the CLI, keep your chats, settings and keys
fuseraft uninstall

# Remove the CLI and everything it keeps
fuseraft uninstall --purge
```

**By hand**, if the binary is already gone:

| | Linux | macOS | Windows |
|---|---|---|---|
| Binary | `rm ~/.local/bin/fuseraft` (or `sudo rm /usr/local/bin/fuseraft`) | same as Linux | delete `%LOCALAPPDATA%\fuseraft`, then remove `%LOCALAPPDATA%\fuseraft\bin` from your user `PATH` |
| Runtime cache | `rm -rf ~/.net/fuseraft` | `rm -rf ~/.net/fuseraft` | delete `%TEMP%\.net\fuseraft` |
| Data | `rm -rf ~/.fuseraft` | `rm -rf ~/.fuseraft` | delete `%USERPROFILE%\.fuseraft` |
| Keychain | `secret-tool clear service fuseraft-cli` | `security delete-generic-password -s fuseraft-cli`, repeated until it reports nothing found | Credential Manager → Windows Credentials → remove entries starting `fuseraft-cli/` |

---

## `fuseraft keychain`

View or update the API key stored in the OS-native credential store — the same store `/provider setup` and the first-run wizard write to. See [Security — API key storage](security.md#api-key-storage) for the full storage model (no plaintext fallback, migration from older configs, the VS Code extension's separate path).

```
fuseraft keychain [options]
```

**Options**

| Flag | Description |
|------|-------------|
| `--set` | Read `FUSERAFT_API_KEY` from the environment and store it, overwriting any existing entry. |
| `--get` | Print the stored key to stdout. Exits 1 if none is stored. |
| `--delete` | Remove the stored key. |
| `--endpoint <URL>` | The provider endpoint the key is for. Defaults to the one in `~/.fuseraft/settings.json`. |

With no flags, prints whether a key is currently stored (never the key itself).

Keys are stored per endpoint origin (`scheme://host:port`), and a key is only ever sent to the origin it was saved for. Switching `provider.endpoint` to another server doesn't carry the old key there: save one for the new server with `--set`, or leave it without one (a server on this machine, such as Ollama, needs none).

**Updating an expired or rotated key**

```bash
export FUSERAFT_API_KEY=sk-...new-key...
fuseraft keychain --set
```

This is the mechanism `fuseraft settings set provider.apiKey` deliberately refuses to do inline — API keys are never written to `~/.fuseraft/settings.json`. Inside the REPL, `/provider setup` does the equivalent interactively and rebuilds the session's chat client immediately, no restart needed.

**Examples**

```bash
# Check whether a key is stored
fuseraft keychain

# Rotate the key after your provider issues a new one
export FUSERAFT_API_KEY=sk-ant-...
fuseraft keychain --set

# Print the stored key, e.g. to export it into another tool's environment
export SOME_OTHER_TOOL_KEY=$(fuseraft keychain --get)
```

---

## `fuseraft settings`

View or edit the global `~/.fuseraft/settings.json` file — provider, sampling, REPL, telemetry, skill-curation, and model-override defaults shared by every project on the machine. For a project's own `orchestration.yaml`/`.json`, see [`fuseraft config`](#fuseraft-config) instead.

```
fuseraft settings show [--json]
fuseraft settings tools [--json]
fuseraft settings set [key] [value] [--json] [--project]
fuseraft settings trust [--yes] [--revoke] [--json]
```

### `fuseraft settings show`

Prints the whole file as one aligned list, grouped into Provider, Sampling, REPL, Memory, Subagents, Telemetry, Skills, and MCP servers. Each row is labelled with the same dotted key `fuseraft settings set` takes (e.g. `repl.autoCompactThreshold`), so a value can be changed by copying its key; the few rows that aren't settable that way (whether an API key is stored in the OS keychain — the key itself is never shown — model-override connections, skill-curation details, MCP server names) carry a plain label instead. Values left at their built-in default are dimmed and marked `(default)`. If no config exists yet, prints a pointer to `/provider setup` or `settings set` instead of erroring.

```bash
fuseraft settings show
```

With `--json`, prints every settable key instead, with its value, default, type and allowed range, as one [Setting](protocol.md#setting) list. This is what the VS Code extension's settings panel reads.

### `fuseraft settings tools`

Lists the tools a new chat starts with, by category, marking the ones that start off: optional plugins not named in `repl.plugins`, and everything in `repl.disabledTools`. Skills and MCP servers are listed as categories only; their tools are known once a chat loads them. With `--json`, prints a [ToolCategory](protocol.md#toolcategory) list, which the VS Code settings panel's Tools section reads.

```bash
fuseraft settings tools
fuseraft settings set repl.disabledTools Shell,git_push
```

### `fuseraft settings set`

Sets one field by a dotted, case-insensitive key. Loads the existing config (or starts a fresh one if none exists yet — a non-interactive alternative to the REPL's `/provider setup` wizard, handy for scripting or CI) and saves after applying the change. Run with no arguments to print the full list of valid keys.

**Arguments**

| Argument | Description |
|----------|-------------|
| `[key]` | Dotted setting key, e.g. `sampling.temperature`. Omit it to list every key. |
| `[value]` | New value. Omit or pass an empty string (`""`) to clear a value back to its default. A `true`/`false` setting, `provider.modelId` and `repl.resumeReplayTurns` can't be cleared; set them to the value you want. |
| `--project` | Set it in the current directory's `.fuseraft/settings.json` instead of the global config: `provider.headers.<name>`, `provider.modelId`, `repl.safeMode`, `repl.sandbox` (`container`), `repl.disabledTools`, `repl.maxTurnInputTokens`, `repl.approvalPolicy`, `repl.plugins`, `subagent.model`, `memory.model`, `security.fileSystemDeny`, `security.shellDeny` or `security.denyCredentialFiles`, with literal values. An empty value removes it. A file you'd approved, or one that needed no approval, stays approved; see [Project settings](repl.md#project-settings). |

Numbers are checked against the range in the table below, and `repl.dock` against its two choices, before anything is saved. With `--json`, the updated [Setting](protocol.md#setting) is printed as `item`, or a rejected value as an error envelope.

**Valid keys**

| Key | Description |
|-----|-------------|
| `provider.modelId` | Model ID, e.g. `claude-sonnet-5-5` |
| `provider.endpoint` | Provider base URL |
| `provider.type` | Provider identifier, e.g. `openai`, `anthropic`, `ollama` |
| `provider.apiKeyEnvVar` | Env var name to read the API key from |
| `provider.requestTimeoutSeconds` | Whole-request timeout for model calls, Ollama included, 30–7200 (default `1200`), or `""` to reset — see [Timeouts and retries](models.md#timeouts-and-retries) |
| `provider.streamIdleTimeoutSeconds` | Seconds a streaming reply may go without content before it is treated as stalled, 30–3600 (default `300`), or `""` to reset |
| `provider.maxRetries` | Retries of a transient HTTP failure (429, 5xx, network) per model call, 0–10 (default `3`), or `""` to reset. Setting it also switches off the OpenAI/Azure SDK's own stacked retries, so `0` means exactly one attempt |
| `provider.reasoningEffort` | Reasoning effort every chat starts with, one word such as `low`, `medium`, `high` or `xhigh` (which ones a model takes depends on its provider), or `""` to leave it to the provider. `/reasoning` changes it for one chat. Added in v1.52.0 |
| `provider.ollamaContextLength` | Context window in tokens (`num_ctx`) to ask an Ollama server for, 2048–1048576, or `""` to reset to the model's own `num_ctx`, else its trained window up to 32768 — see [Ollama](models.md#ollama--local-models-via-ollama) |
| `mcp.<server>.<field>` | A saved MCP server's `enabled`, `enabledTools`, `disabledTools`, `startupTimeoutSeconds` or `toolTimeoutSeconds`, e.g. `mcp.github.enabled false`. A running REPL reconnects the server when the chat's settings tool changes one. See [MCP — McpServerConfig fields](mcp.md#mcpserverconfig-fields). Added in v1.52.0 |
| `provider.headers.<name>` | A header sent with every request to `provider.endpoint`, e.g. `provider.headers.x-litellm-tags`. `${VAR}` reads an environment variable; `""` removes it. With `--project`, it's set in the project's `.fuseraft/settings.json` instead. See [Custom request headers](models.md#custom-request-headers) |
| `sampling.temperature` | `0.0`–`2.0`, or `""` to clear |
| `sampling.topP` | `0.0`–`1.0`, or `""` to clear |
| `sampling.seed` | Integer, or `""` to clear |
| `sampling.maxOutputTokens` | Integer, or `""` to clear |
| `repl.contextBudget` | Token budget override, or `""` to clear |
| `repl.autoCompact` | `true`/`false` — auto-compact at 75% context instead of only warning (default `true`) |
| `repl.approvalPolicy` | With HITL on, a rule in plain words, or `smart` for the built-in one: calls the rule allows run without a prompt, the rest ask with a reason (default off — every call asks). See [Approval policy](#approval-policy-hitl-smart-hitl-policy) |
| `repl.hitlAutoApproveReadOnly` | `true`/`false` — start every session in `/hitl auto`: with HITL on, provably read-only shell commands skip the y/N prompt (default `false` — every shell command asks) |
| `repl.resumeReplayTurns` | Integer ≥ 0 — how many recent turns to re-display when a session is resumed with `--resume` or `/switch` (default `3`; `0` turns it off, and `/replay` still works on demand) |
| `repl.theme` | Full-screen REPL color theme: `default`, `bright`, `light`, `mono`, `rust`, or a file in `~/.fuseraft/themes`; `""` resets |
| `repl.dock` | `bottom` (default) or `top`: where the full-screen REPL puts the prompt; `""` resets |
| `repl.margin` | `0`–`8` (default `2`): blank columns the full-screen REPL leaves at each side of the conversation (the prompt and status line use the full width); `""` resets |
| `repl.bell` | `true`/`false`: ring the bell when a turn ends or a question waits while you're away (default `true`) |
| `repl.saveChats` | `true`/`false`: save chats for resuming and the chat list (default `true`). Off, nothing is kept and each chat's log and tool output are deleted when it ends. See [Sessions — What a chat leaves on disk](sessions.md#repl-sessions). Added in v1.52.0 |
| `repl.keepChatsDays` | Delete saved chats, with their logs and tool output, once unused this many days, 1–3650, checked when the REPL starts; `""` keeps them. Added in v1.52.0 |
| `repl.tips` | `true`/`false`: show a one-line tip the first time a feature would have helped, such as `/undo` after the first edit or `/hitl smart` after several approvals; each tip shows once (default `true`). Added in v1.62.0 |
| `repl.showReasoning` | `true`/`false`: show the model's reasoning as it streams, in the full-screen REPL and the VS Code panel (default `true`). Added in v1.52.0 |
| `repl.persistReasoning` | `true`/`false`: keep the model's reasoning with each saved chat, in `~/.fuseraft/repl-sessions/reasoning/`, so `/save` and `sessions --repl --export` show it after the REPL exits. It is never sent back to the model (default `true`). See [Sessions](sessions.md#repl-sessions). Added in v1.53.0 |
| `repl.autoTitle` | `true`/`false`: name each chat from its first exchange, using `memory.model` if set (default `true`) |
| `repl.deferTools` | Integer ≥ 0 — past this many MCP tools, their schemas aren't sent until the model loads the ones it needs with `find_tools` (default `20`; `0` never defers). See [MCP — Deferred tools](mcp.md#deferred-tools) |
| `repl.editorMode` | `emacs` (default) or `vim`: how the full-screen prompt edits; Esc goes to vim's normal mode. Keys can be rebound in `~/.fuseraft/keybindings.json`. See [Keys and vim mode](repl.md#keys-and-vim-mode). Added in v1.54.0 |
| `repl.outputStyle` | The output style new chats start with: `default`, `concise`, `explanatory`, `learning`, or one of yours in `~/.fuseraft/styles/<name>.md`; `/style` switches the current chat. Added in v1.54.0 |
| `repl.statusLine` | A command that prints your own status line, its words comma-separated (`sh,-c,~/bin/status.sh`); it reads the status as JSON on stdin. `""` goes back to the built-in line. See [Your own status line](repl.md#your-own-status-line). Added in v1.54.0 |
| `repl.noBanner` | `true`/`false` |
| `repl.verbose` | `true`/`false` |
| `repl.safeMode` | `true`/`false` — engage `/safe-mode` at startup |
| `repl.yolo` | `true`/`false` — start every session as if `--yolo` were passed: HITL off, no filesystem/shell/git sandbox, `repl.safeMode` ignored (default `false`). Like the other REPL defaults it can't be turned off for one launch from the command line; run `fuseraft settings set repl.yolo false` instead |
| `repl.sandbox` | `path`/`os`/`container` — where shell commands run, as `--sandbox` (default `path`; `os` added in v1.54.0). `--sandbox path` overrides a `container` or `os` default for one launch. See [Shell in a Container](shell-container.md) |
| `repl.sandboxImage` | Image for the shell container (default: the image in `.devcontainer/devcontainer.json`, else a general image without language toolchains) |
| `repl.sandboxNetwork` | `true`/`false` — give the shell container a network (default `false`) |
| `repl.sandboxRuntime` | `podman`/`docker` — container runtime (default: podman if installed, else docker) |
| `repl.autoCompactThreshold` | Context fraction at which the REPL warns and (with `repl.autoCompact`) auto-compacts, 0.5–0.95 (default `0.75`), or `""` to reset |
| `repl.compactPreserveTailRatio` | Context fraction kept verbatim as recent turns when compacting, 0.05–0.5 (default `0.2`), or `""` to reset |
| `repl.maxConsecutiveToolFailures` | Rounds of tool calls in a row in which every call failed before a turn stops (or, at the REPL, asks whether to keep going), 2–50 (default `3`), or `""` to reset |
| `repl.maxIdenticalToolCalls` | Consecutive identical tool calls (same name and arguments) that end a turn, 3–50 (default `5`), or `""` to reset |
| `repl.warnIdenticalToolCalls` | Identical calls in a row at which the model is nudged to change course, 2–49, always kept below `repl.maxIdenticalToolCalls` (default `3`), or `""` to reset |
| `repl.maxStreamRetries` | Automatic retries of a stream that dropped mid-response, 0–5 (default `2`), or `""` to reset |
| `repl.maxTodoNudges` | Follow-up turns sent when the model stops with todo items it wrote during the current request still open, 0–10 (default `2`; `0` turns them off), or `""` to reset |
| `repl.maxTurnInputTokens` | Uncached input tokens one turn may spend across all of its model calls before it stops (prompt-cache reads don't count), 100,000–100,000,000 (default `1000000`), or `""` to reset |
| `repl.plugins` | Comma-separated plugin list, e.g. `Scratchpad,Http` |
| `repl.disabledTools` | Comma-separated tools every chat starts with off: categories (`Shell`, `mcp:github`) or single tools (`git_push`). `fuseraft settings tools` lists them; `/tools save` writes it from a chat. |
| `webSearch.provider` | Where `web_search` searches: `auto` (default), `brave` (needs `BRAVE_API_KEY`), `tavily` (needs `TAVILY_API_KEY`), `searxng` (needs `webSearch.url`), `anthropic` (an Anthropic model's own search) or `off`. See [Plugins — WebSearch](plugins.md#websearch). Added in v1.54.0 |
| `webSearch.url` | A SearXNG server's base URL for `web_search`, e.g. `http://localhost:8888`. Added in v1.54.0 |
| `browser.allowLocalhost` | `true`/`false`: let the Browser tools load pages from this machine (`localhost`, `127.0.0.1`, `::1`), to test a dev server; other private addresses stay blocked (default `false`). Added in v1.54.0 |
| `browser.executable` | The Chrome, Chromium or Edge the Browser tools run, or `""` to find one on `PATH`, in the usual install folders or Playwright's cache. Added in v1.54.0 |
| `browser.headed` | `true`/`false`: show the browser window instead of running headless (default `false`). Added in v1.54.0 |
| `shell.inheritEnv` | `all` or `core`: which of your environment variables shell commands get. `core` passes only what's needed to run programs (`PATH`, `HOME`, locale, temp folders), so no API keys or tokens (default `all`). See [Security — What shell commands inherit](security.md#what-shell-commands-inherit). Added in v1.52.0 |
| `shell.excludeEnv` | Variables shell commands never get, comma-separated case-insensitive globs such as `AWS_*,*_TOKEN`, or `""` to reset. Added in v1.52.0 |
| `shell.excludeSecretEnv` | `true`/`false`: leave every secret-named variable out of shell commands' environment (default `false`). Added in v1.52.0 |
| `goal.maxIterations` | Audits a `/goal` gets without `--max`, 1–50 (default `5`). Added in v1.52.0 |
| `goal.maxTokenBudget` | Input and output tokens a `/goal`'s turns may use before it stops, at least 1000, or `""` for no limit. Added in v1.52.0 |
| `goal.judgeModel` | Model that audits a `/goal`, e.g. a cheaper one, or `""` to use the chat's model. Added in v1.52.0 |
| `instructions.fileNames` | Instruction files a chat reads in each folder from the repository's root down to where it starts, first found wins, e.g. `AGENTS.md,CLAUDE.md` (default `AGENTS.md`). Relative `.md` paths only. See [REPL — Instruction files](repl.md#instruction-files). Added in v1.52.0 |
| `instructions.maxBytes` | Most bytes of project instruction files read in all, 1024–1048576; the rest is cut. `""` reads them whole. Added in v1.52.0 |
| `instructions.text` | Your own standing instructions, added to every chat along with `~/.fuseraft/AGENTS.md`, or `""` to remove them. Added in v1.52.0 |
| `telemetry.otlpEndpoint` | OTLP endpoint URL, or `""` to disable |
| `telemetry.serviceName` | Requires `telemetry.otlpEndpoint` to already be set |
| `skillCuration.enabled` | `true`/`false` |
| `context.policy` | `adaptive` (default) or `fixed` — `adaptive` scales the offload threshold to the model's window, trims by use and when the cache has gone cold, and tunes itself as the chat goes; `fixed` keeps the old constant limits. Applies to the REPL and `fuseraft run`. See [Adaptive context policy](context-management.md#adaptive-context-policy); `""` resets |
| `files.trackedFiles` | Integer 0–5000 — how many recently read or written files are checked for changes around each tool call, in the REPL and in `fuseraft run` (default `50`; lower it on a slow network share, `0` turns change tracking off); `""` resets |
| `skills.searchDepth` | Directory levels scanned inside each skill for resources and scripts, 1–10 (default `5`; `3` reaches `references/components/x.md`), or `""` to reset |
| `memory.autoSave` | `true`/`false` — extract memories automatically on exit and before `/clear`, `/switch`, `/provider setup` or compaction discards the conversation (default `false`; `/memory save` always works) |
| `memory.model` | Model ID for the REPL's memory-extraction call, or `""` to use the main chat model |
| `memory.provider` / `memory.endpoint` / `memory.apiKeyEnvVar` | Connection for `memory.model`: provider, base URL, and API-key env var. `endpoint` reuses the main provider's key unless `apiKeyEnvVar` is set. Only apply with `memory.model` |
| `subagent.model` | Model ID for `/explore`, `/locate`, `/delegate` subagents, or `""` to use the main chat model |
| `subagent.provider` / `subagent.endpoint` / `subagent.apiKeyEnvVar` | Connection for `subagent.model`, as for `memory.*` above. Only apply with `subagent.model` |
| `subagent.exploreMaxIterations` | Round cap for `/explore` and `subagent_explore`, 1–100 (default `20`), or `""` to reset |
| `subagent.delegateMaxIterations` | Round cap for `/delegate` and `subagent_delegate`, 1–100 (default `40`), or `""` to reset |
| `subagent.maxParallelExplores` | Most explorations one `subagent_explore_many` call runs at once, 1–128 (default `4`), or `""` to reset. Added in v1.52.0 |
| `subagent.exploreTimeoutMinutes` | Wall-clock limit for `/explore`, and for `/assist`'s diagnosis (*added in v1.62.0*), 1–240 minutes (default `8`), or `""` to reset |
| `subagent.locateTimeoutMinutes` | Wall-clock limit for `/locate`, 1–240 minutes (default `2`), or `""` to reset |
| `subagent.reasoningEffort` | Reasoning effort for `/explore`, `/locate`, `/delegate` and their tools, or `""` to use the chat's when they run on its model. Added in v1.52.0 |
| `subagent.delegateTimeoutMinutes` | Wall-clock limit for `/delegate` and custom subagents, 1–240 minutes (default `15`), or `""` to reset |

**Prices.** *Added in v1.54.0.* The status line, `/cost` and `fuseraft exec`'s summary (`usage.costUsd`) show what a chat cost at list prices. Claude models are priced from a built-in table. For any other model, add its prices (USD per million tokens) under `prices` in `settings.json`, keyed by model id or an id prefix; yours win over the built-in ones:

```json
"prices": {
  "grok-4": { "input": 3, "output": 15, "cacheRead": 0.75 },
  "gpt-5":  { "input": 1.25, "output": 10 }
}
```

`cacheRead` defaults to a tenth of `input`, and `cacheWrite` to 1.25 × `input`. A model with no price shows no cost; nothing is guessed. Subagent runs (`/explore`, `/review`, subagent tools) count toward the token totals but not the cost.

*Added in v1.56.0.* Team runs show cost too: `fuseraft run`'s summary gives the run's cost, the share of prompt tokens its cache served, and each agent's cost; `--json` adds `cost_usd` and `tokens.cache_read`/`cache_write`; and on the bridge each `agent_message` carries `promptTokens`, `cacheReadTokens`, `cacheWriteTokens`, `costUsd` and `costReported`, and `result` carries `costUsd`. An [outside agent](external-agents.md#tokens-and-cost)'s cost is the one it reports.

`provider.apiKey` is deliberately not a valid key — API keys are never written to this file. Set `FUSERAFT_API_KEY` and run `fuseraft keychain --set` instead. MCP servers (`/mcp add` in the REPL) and the rest of `skillCuration` (see [Skill curation](configuration.md#skill-curation)) also aren't exposed here yet — edit the file directly for those.

**Examples**

```bash
# Bootstrap a config non-interactively (e.g. in CI)
fuseraft settings set provider.modelId claude-sonnet-5-5
fuseraft settings set provider.type anthropic

# Persist a default sampling temperature
fuseraft settings set sampling.temperature 0.7

# Always start with the banner suppressed
fuseraft settings set repl.noBanner true

# Run memory extraction and subagent tool calls on a cheaper model
fuseraft settings set memory.model gpt-6-luna
fuseraft settings set subagent.model gpt-6-luna

# Give a slow local or reasoning model more room
fuseraft settings set provider.requestTimeoutSeconds 3600
fuseraft settings set provider.streamIdleTimeoutSeconds 900

# Compact earlier, and let a stuck-loop-prone model retry a little longer before the turn is stopped
fuseraft settings set repl.autoCompactThreshold 0.6
fuseraft settings set repl.maxConsecutiveToolFailures 6

# Clear a previously set value
fuseraft settings set sampling.temperature ""

# List all valid keys
fuseraft settings set
```

### Tool-loop guards

A REPL turn stops itself, keeping the progress so far, when it looks stuck: after `repl.maxConsecutiveToolFailures` rounds of tool calls in a row in which every call failed, or `repl.maxIdenticalToolCalls` identical calls in a row (or an A/B/A/B alternation between two calls, which is fixed). A round is one model call's worth of tool calls, so three calls made together that all fail count once, and any call that works resets the count. At the failure cutoff the REPL asks you whether to keep going (in the full-screen REPL you can add a note for the model, read before its next call); with no one to ask (`--yolo`, the VS Code panel, or input that isn't a terminal) the turn stops, and the model then gets one reply with tools off to tell you what it tried and what went wrong. One round short of the failure cutoff, and at `repl.warnIdenticalToolCalls` identical calls, the model gets a `[SYSTEM NOTICE]` appended to that tool's result so it can change course before being stopped. The warning is always kept below the cutoff — set the cutoff to 3 and the warning lands at 2 — however the two are configured. A turn also stops once the uncached input tokens its model calls have reported add up to `repl.maxTurnInputTokens` — the one guard that stops a turn that is making progress, just too expensively. Tokens the provider served from its prompt cache don't count: every call resends the whole conversation, so counting them would stop a turn after a number of calls that shrinks as the context grows, whatever the turn actually cost. It stops between rounds, so the last round's tool results are kept, and needs a provider that reports usage on streamed responses (Ollama doesn't, so the budget never fires there). A stopped turn keeps every tool call and result it made, even when the model hadn't written any text yet, and no automatic follow-up turn runs after it, apart from that one reply without tools. The same goes for a turn cut short by Ctrl+C or an error: the rounds that finished (every model call whose tool results came back) stay in the history, so the next message carries on from them instead of redoing them. A stream that drops and is retried (`repl.maxStreamRetries`) resumes from those rounds too, rather than re-running the turn — tool calls included — from the start. Raise the limits for a model that legitimately needs more attempts; lowering them trades patience for fewer wasted tokens. Out-of-range values in a hand-edited file are clamped to the ranges above rather than disabling a guard.

Settings are read when the REPL starts, so `settings set` from another shell doesn't affect a session that's already running.

### Migrating from the old flat config

Configs created before this file was sectioned (a flat `{"modelId": ..., "endpoint": ..., "provider": ...}` object, and — if you'd added MCP servers — a separate `~/.fuseraft/repl-mcp-servers.json`) are migrated automatically and transparently the first time any `fuseraft` command runs: the fields are mapped into the new `provider`/`repl` sections, any standalone MCP servers file is folded into `mcpServers` and deleted, and the file is rewritten in place. No action needed — just run `fuseraft settings show` afterward to confirm.

The file used to be named `~/.fuseraft/config`. fuseraft still reads a file by that name, and renames it to `settings.json` the first time it reads it. If both exist, `settings.json` is used and `config` is left alone.

### `fuseraft settings trust`

Shows what the current directory's `.fuseraft/settings.json` would change and asks whether to use it. A project's headers, models, plugins, MCP servers, approval policy and `security.denyCredentialFiles` aren't used until you approve them, and stop being used when they change, until you approve the file again; its restrictions (safe mode, the container sandbox, disabled tools, deny rules, a lower turn cap, `approvalPolicy: off`) always apply. See [Project settings](repl.md#project-settings).

| Option | Description |
|--------|-------------|
| `--yes` | Approve without asking. |
| `--revoke` | Withdraw this project's approval, so its settings stop being used. |
| `--json` | Print `{"approved": …, "message": …}` as one item on stdout, or an error. Needs `--yes` or `--revoke`. |
