---
title: "Configuration Reference"
description: "A team file defines agents, the files they hand each other, and the flow between them. Every fact is written once, and every handoff is gated the same way."
---

A team file defines your agents, the files they hand each other (**artifacts**), and the **flow** between them. It is YAML or JSON, and you pass its path to `fuseraft run`:

```bash
fuseraft run --config .fuseraft/config/team.yaml "Add pagination to the users API"
fuseraft validate .fuseraft/config/team.yaml
```

Without `--config`, commands use `.fuseraft/config/team.yaml`, which `fuseraft init` writes. A project set up before v1.62.0 has `.fuseraft/config/orchestration.yaml` instead; it is found the same way, and nothing needs renaming. *(team.yaml added in v1.62.0.)*

The smallest useful team:

```yaml
team: Solo
agents:
  Assistant:
    tools: [FileSystem, Shell]
    instructions: You are a careful assistant. Complete the task, then finish.
flow:
  start: Assistant
  steps:
    Assistant:
      - to: end
```

An agent with no `model` uses your default model from `~/.fuseraft/settings.json`. See `config/examples/team.yaml` for a complete team with artifacts and gated handoffs.

**Unknown fields are errors.** A misspelled field, check, agent or artifact name stops the run before the first turn, with a message naming the field. Nothing is silently ignored.

**Keys are camelCase** (`maxTurns`, `onStuck`), as in every example here. Matching ignores case, so a file written in PascalCase still loads, but writing the same field twice in different cases is an error. Names you choose (agents, artifacts, model aliases, environment variables) are used exactly as written, and an artifact can't share a version 1 gate's name: call a test report artifact `testResults`, not `testReport`.

**The format is stable.** Team file format version 1 is frozen: a team file that loads today keeps loading in every later release. See [Stability](#stability).

> **Older configs.** Files that start with `Orchestration:`, and agents that use `agentFile:`, are an earlier format that no longer loads. Rewrite them as a team file, with agents as markdown files.

**Editor support.** `fuseraft schema` prints the team file's JSON Schema, which is also published at [`schema/team.schema.json`](https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/schema/team.schema.json). With the YAML language server (VS Code's YAML extension, for example), add this as the file's first line to get completion and inline errors:

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/schema/team.schema.json
```

The schema describes the camelCase spelling. `fuseraft validate` remains the full check: it also catches what a schema can't, such as a flow naming an agent that isn't declared.

**Team files are data, not code.** There are no includes, overlays, variables or expressions, so every team file reads the same way and its handoff gates can always be checked before a run starts. (A [template](templates.md) has `{{variables}}`, but `fuseraft init` fills them all in once; the team file it writes has none. The `{session_id}` and `${ENV_VAR}` tokens the runtime expands are listed in [Variables & Special Strings](variables.md).) To share an agent between teams, give it its own [markdown file](#agent-files). If you need logic (one team per environment, generated agent lists), write a script in any language that produces the team file, and check the result with `fuseraft validate`.

---

## Top-level fields

| Field | Required | Description |
|-------|----------|-------------|
| `version` | no | The team file format: `1`. A file without it is read as version 1. Added in v1.47.0; leave it out for an older fuseraft. See [Stability](#stability). |
| `team` | yes | Team name, shown when a run starts. |
| `description` | no | One-line summary. |
| `models` | no | Named model aliases. See [Models](models.md). |
| `artifacts` | no | Files agents exchange, each declared once. See [Artifacts](#artifacts). |
| `agents` | yes | Agents keyed by name, each written inline or in its own markdown file. See [Agents](#agents). |
| `flow` | yes | Who runs next, and what each handoff requires. See [Flow](#flow). |
| `limits` | no | Hard caps on a run. See [Limits](#limits). |
| `security` | no | Sandbox, permissions and network rules. See [Security](#security). |
| `mcpServers` | no | MCP servers whose tools agents can use. An agent can also name a server saved in `~/.fuseraft/settings.json` (with the REPL's `/mcp add`) without declaring it here. See [MCP](mcp.md). |
| `advanced` | no | Opt-in layers: compaction, verifier, telemetry and more. See [Advanced](#advanced). |

---

## `artifacts`

An artifact is a file one agent writes and another reads: a brief, a test report, a review. Declare it once; checks and prompts refer to it by name.

```yaml
artifacts:
  brief:
    path: .fuseraft/artifacts/brief.json
    shape:
      goal: string
      files_to_change: [string]
      acceptance_criteria: [string]
      verify_command: string
  testResults:
    path: .fuseraft/artifacts/test-report.json
    shape:
      results:
        - criterion: string
          status: PASS|FAIL
          command: string
          exit_code: int
```

| Field | Required | Description |
|-------|----------|-------------|
| `path` | yes | File path, relative to the working directory. `{project_slug}` and `{session_id}` are expanded at run time ([all tokens](variables.md#runtime-tokens-name)). |
| `shape` | no | A sketch of the JSON the file must hold. Gates that name the artifact check the file against it. |

**Shape syntax**

| Sketch | Matches |
|--------|---------|
| `string`, `int`, `number`, `bool`, `any` | A value of that type. |
| `A\|B\|C` | One of those strings, e.g. `PASS\|FAIL`. |
| `[T]` | A list whose items all match `T`. |
| a nested map | An object with those fields. Extra fields are allowed. |
| a trailing `?` | An optional field, e.g. `notes: string?`. |

**What fuseraft does with an artifact**

- Agents list artifacts under `reads` and `writes`. fuseraft tells each agent the artifact's path and, for writers, its shape, so you never repeat them in `instructions`.
- A write that leaves an artifact without a field a gate reads (a `filesWritten: brief.files_to_change` field, a required `shape` field) is answered with an error in the writer's own turn, so the writer fixes it rather than a later agent stalling on a file it can't change. If the artifact had every field before, that version is put back.
- A `reads` artifact is included in the agent's context whenever the file exists.
- A gate that names the artifact checks that it exists and matches its shape. See [Gates](#gates).

Two names are conventional: an artifact named `brief` is the brief that brief-reading checks use, and one named `testResults` is the report `fuseraft run --ci` reads.

---

## `agents`

```yaml
agents:
  Developer:
    role: Implements the brief.
    model: fast
    tools: [FileSystem, Shell, Git, Search, Changes]
    reads: [brief]
    instructions: |
      Implement every file in the brief's files_to_change, run its
      verify_command, then commit.
    advanced:
      functionChoice: required
      maxInTurnToolPairs: 12
```

| Field | Description |
|-------|-------------|
| `role` | One-line description of what the agent does. |
| `model` | A [model alias](models.md) from `models`, or a full model map (`{ modelId: gpt-6.2-sol, maxTokens: 4096 }`). A map's `modelId` may also be an alias, with the other fields overriding it. Leave it out to use your default model. |
| `tools` | Tool groups: built-in plugins (see [Plugins](plugins.md)) or `mcpServers` names. `Handoff` is added automatically for agents in a `steps` flow. |
| `reads` | Artifacts this agent reads. Each is included in its context when the file exists. |
| `writes` | Artifacts this agent writes. Their paths and shapes go into its prompt. |
| `sees` | `handoff` (default), `conversation` or `fork`. See below. |
| `instructions` | Required. What the agent does and how. |
| `remoteAgent` | Run this agent on a remote A2A server. See [`remoteAgent`](#remoteagent). |
| `acpAgent` | Run another agent program, such as Claude Code, under fuseraft's policy. See [`acpAgent`](#acpagent). *Added in v1.56.0.* |
| `check` | Make this step run a command instead of a model. See [`check`](#check). *Added in v1.56.0.* |
| `advanced` | Per-agent knobs. See [Advanced agent fields](#advanced-agent-fields). |

### What an agent sees

| `sees` | Context each turn |
|--------|-------------------|
| `handoff` (default) | The task, or the `goal`/`background`/`constraints` the previous agent passed to `handoff`; the agent's `reads` artifacts; its own last few turns; and any correction addressed to it. It never sees other agents' transcripts. |
| `conversation` | The whole shared conversation. Use it for agents that genuinely need the discussion. |
| `fork` | The shared conversation, plus the handoff directive on top. |

A `conversation` or `fork` agent gets its context sources (and a `fork` agent its directive) after the conversation. On its later turns they stay where it saw them, and the new ones come at the end, so each request starts with the agent's previous one and the provider's cached prefix holds. Past about 40,000 characters of these, the earlier ones are dropped together, which costs one cache miss.

`handoff` keeps contexts small and stops agents copying each other's mistakes. It works because artifacts carry the durable facts and `handoff` carries the instructions.

### Generated prompt text

fuseraft appends a **Team protocol** section to every agent's instructions, built from the team file:

- each artifact the agent reads or writes, with its path, and the shape it must write;
- for agents in a `steps` flow, the routes it may hand off on, when to take each one, and the checks fuseraft runs before letting it through;
- for a gate that reads what the agent writes (`reviewJudgement`, and `testReport` with `hasAssertions`), the exact format it needs.

Agents also get short rules for the tools they have: how to read files efficiently with `FileSystem` (the same rule the REPL follows), and when to use `SessionContext` and `Subagent`.

Don't repeat any of that in `instructions`. Write about the work itself.

### Advanced agent fields

| Field | Default | Description |
|-------|---------|-------------|
| `functionChoice` | `auto` | `auto`, `required` (must call a tool every turn; use for agents that act), or `none` (only for pattern agents: an agent with `steps` routes has to call `handoff`). With `required`, an agent in a `steps` flow is asked for a tool call on every request of its turn, which ends with `handoff`, so the setting doesn't change mid-turn and cost the provider's cache. |
| `capabilities` | `{}` | Per-plugin tool filter. See [Capabilities](#capabilities). |
| `contextWindow` | — | Filters shared history for `conversation`/`fork` agents. See [`contextWindow`](#contextwindow). |
| `context` | — | Extra context sources: `session_context`, `changes_recent:N`, `brief_field:FIELD`, `file:PATH`, `own_history:N`, `execution_state`, `investigation_log`. |
| `maxToolCallsPerTurn` | `0` | Hard cap on tool calls per turn; `0` means no limit. |
| `maxInTurnContextTokens` | `0` | Soft cap on in-turn context tokens; the oldest tool results are replaced with placeholders to stay under it. |
| `maxInTurnToolPairs` | `0` | Keep only the last N tool call/result pairs in full once a turn nears the context budget. 8–16 suits agents that act a lot. |
| `deferTools` | `20` | Past this many MCP tools, their schemas aren't sent until the agent loads them with `find_tools`; tools its `instructions` name start out loaded. `0` sends every schema. See [MCP — Deferred tools](mcp.md#deferred-tools). |
| `trustScore` | `0.7` | Governance trust score (0.0–1.0). See [Governance](governance.md#execution-rings). |
| `subagentModel` | parent's model | Model for the `Subagent` plugin's explorer, e.g. a cheaper one. |
| `subagentPlugins` | read-only set | Plugins the subagent may use. |
| `subagentMaxToolCalls` | `20` | Round cap for `subagent_explore`. |
| `skipExecutionState` | `false` | Don't prepend the build/test execution state to this agent's context. |

### Capabilities

Per-plugin tool filter. Keys are plugin names; values are capability tags. Only tools whose tag is listed are registered. Leaving a plugin out grants all its tools.

```yaml
Reviewer:
  tools: [FileSystem, Git]
  advanced:
    capabilities:
      FileSystem: [read]
      Git:        [read]
```

| Plugin | Capability tags |
|--------|----------------|
| `FileSystem` | `read` (read_file, grep_file, get_file_summary, get_file_info, inspect_file, list_files) · `write` (write_file, patch_file, save_file_summary, create_directory, copy_file, move_file, set_permissions) · `delete` (delete_file, delete_directory) |
| `Shell` | `read` (shell_get_env, shell_get_job_status, shell_get_job_output, shell_which, shell_get_working_directory, shell_get_session_temp_dir) · `run` (shell_run, shell_run_script, shell_run_background, shell_set_env, shell_kill_job) |
| `Git` | `read` (git_status, git_diff, git_log, git_show, git_blame, git_branch_list, git_stash_list, git_is_inside_work_tree, git_is_repo_root) · `write` (git_add, git_commit, git_checkout, git_create_branch, git_init, git_push, git_pull, git_stash, git_stash_pop, git_reset, git_rebase) |
| `Http` | `get` (http_get, http_head) · `post` · `put` · `patch` · `delete` |
| `Json` | `read` · `write` (json_merge) |
| `Document` | `read` (document_extract_text, document_get_info, document_list_sheets, document_get_sheet) |
| `Search` | `read` |
| `Changes` | `read` |
| `Scratchpad` | `read` · `write` |
| `Chatroom` | `read` · `write` |
| `Probe` | `run` |
| `CodeExecution` | `read` (code_execution_check_docker) · `execute` (sandbox_run, repl_*) |

Tools not in this map, such as MCP tools, always pass through.

### Agent files

Instead of a map, an agent can be the path of a markdown file. The YAML frontmatter holds the same fields as an inline agent, and the body is its `instructions`. This is how one agent definition is shared across teams.

```markdown
---
role: Reviews changes for correctness and test coverage.
model: reasoning
tools: [FileSystem, Git, Changes]
advanced:
  functionChoice: required
---
You are a senior engineer reviewing code changes...
```

```yaml
agents:
  Reviewer: agents/reviewer.md
```

The file is the whole agent: there's no merging with inline fields, so a team that needs a different model for the reviewer uses a different file. Paths are relative to the team file. A missing file, a file without a `---` frontmatter block, an unknown field, and an `instructions` field in the frontmatter (the body is the instructions) are load errors that name the file.

Team agent files use the team's fields (`role`, `tools` as tool groups, `reads`, `writes`, ...). They aren't the same as the REPL's [subagent files](subagents.md), whose frontmatter uses `description`, `tools` as tool names and `max_iterations`.

### Subagent

With `Subagent` in `tools`, an agent gets `subagent_explore` (a multi-hop read-only exploration loop), `subagent_explore_many` (up to four explorations at once) and `subagent_locate` (a single-target lookup capped at 5 rounds). The subagent never sees the parent's conversation.

```yaml
Developer:
  tools: [FileSystem, Shell, Subagent]
  advanced:
    subagentModel: claude-haiku-5-5
    subagentMaxToolCalls: 25
    subagentPlugins: [FileSystem, Search, Git]
```

### `remoteAgent`

Runs an agent on a remote server that speaks the [A2A protocol](https://a2a-protocol.org/). The agent card is fetched from `{Url}/.well-known/agent-card.json` when the run starts.

```yaml
RemoteReviewer:
  instructions: You are a code reviewer. Be thorough.
  remoteAgent:
    url: https://reviewer.internal
    timeoutSeconds: 60
    headers:
      Authorization: Bearer ${REVIEWER_TOKEN}
```

| Field | Default | Description |
|-------|---------|-------------|
| `url` | — | Base URL of the remote agent. |
| `timeoutSeconds` | `120` | Timeout for card resolution and each turn. |
| `headers` | — | Headers sent with every request; values support `${ENV_VAR}`. Sent only to `url`'s origin. |
| `allowedHosts` | `[]` | Other hosts the agent card may send turns to, such as `api.example.com` or `api.example.com:8443`. Headers still go only to `url`'s origin. *Added in v1.48.0.* |

The agent card names the address each turn is sent to. It may name only `url`'s own host, or a host in `allowedHosts`, and it may use `http` only when `url` does, so a card can't move turns elsewhere or downgrade an `https` agent. A card that breaks either rule stops the run at startup and names the address it gave. *Since v1.48.0; earlier releases accepted any address.*

A remote agent runs on its own server, so `model`, `tools`, `sees` and `advanced` don't apply and are rejected. It is sent only its own `instructions`; fuseraft's base prompt and local environment details never leave this machine. A remote agent hands off by writing a route name on its own line.

The remote side can be another fuseraft team: `fuseraft serve --a2a` hosts each agent at `{host}:{port}/{AgentName}`. See [Serve — Hosting agents over A2A](serve.md#hosting-agents-over-a2a).

### `acpAgent`

*Added in v1.56.0.* Runs another agent program as a member of the team: Claude Code (through its ACP adapter), Codex, Gemini CLI or anything else that speaks the [Agent Client Protocol](https://agentclientprotocol.com) over stdio. fuseraft starts it inside the OS sandbox, sends it each turn, and governs it: every permission it asks for is answered by fuseraft's policy, Claude Code's own tool calls go through a fuseraft hook, the files it changes count as evidence for gates, and the tokens it reports count toward the run's. See [Governing other agents](external-agents.md).

```yaml
Coder:
  role: Implements the brief with Claude Code.
  reads: [brief]
  instructions: Implement the brief. Don't commit.
  acpAgent:
    command: claude-agent-acp
    sessionMeta:
      claudeCode:
        options:
          settingSources: []
```

| Field | Default | Description |
|-------|---------|-------------|
| `command` | — | Required. The program to start, on `PATH` or as a path. |
| `args` | `[]` | Its arguments. |
| `env` | `{}` | Environment variables set for it; values support `${ENV_VAR}`. |
| `sessionMeta` | — | Sent as `_meta` when the session starts. For Claude Code, `claudeCode.options` passes options to it; `settingSources: []` stops it loading your own settings, whose allow-lists would let calls through without fuseraft seeing them. |
| `mode` | — | The session mode to switch to once started. Unset, a session that starts in a mode that approves on its own (`auto`, `bypassPermissions`, `acceptEdits`) is moved to one that asks, so fuseraft decides. |
| `sandbox` | `os` | `os` runs the program in the operating system's sandbox (bubblewrap on Linux, Seatbelt on macOS): files under a deny rule and credential folders are hidden from it, and it writes only to the workspace, its own state folders and `writable`. `none` runs it unsandboxed. On a machine without the sandbox (Windows, or Linux without `bwrap`), `os` stops the agent from starting; see [the OS sandbox](external-agents.md#the-os-sandbox). |
| `writable` | `[]` | More files or folders the sandboxed program may write to (`~` is home). The workspace, the folders of the artifacts the agent `writes`, and the state folders of the agents fuseraft knows (`~/.claude`, `~/.claude.json`, `~/.codex`, `~/.gemini`, `~/.cache`, `~/.npm`, `~/.local/state`) are always writable. |
| `timeoutSeconds` | `1800` | The longest one turn may take; past it the turn is cancelled. |

The program runs its own model, so `model` and `advanced` don't apply and are rejected. `tools` may list only `FileSystem` and `Shell`: they let the agent read and write files and run commands *through fuseraft* (ACP's `fs/*` and `terminal/*` requests), recorded like fuseraft's own tool calls. Its own tools need neither. It's sent its own `instructions` and the spec, never fuseraft's base prompt, and hands off by writing a route name on its own line.

### `check`

*Added in v1.56.0.* Makes a step run a command instead of a model: tests, a linter, a build. Its edges are chosen by the exit code, so a check step has exactly one edge with `when: passed` (exit 0) and one with `when: failed`. The run is recorded like any shell command, so gates such as `commandSucceeded` see it, and the end of its output goes to the next agent.

```yaml
agents:
  Tests:
    role: Runs the tests.
    check:
      run: npm test
      timeoutSeconds: 900
flow:
  steps:
    Tests:
      - to: Reviewer
        when: passed
        requires:
          - commandSucceeded: npm test
      - to: Coder
        when: failed
```

| Field | Default | Description |
|-------|---------|-------------|
| `run` | — | Required. The shell command, run from the workspace. |
| `timeoutSeconds` | `600` | The longest it may take; past it the command is stopped and counts as failed. |

A check takes only `role` and `check`. Its command goes through the same shell policy as any other, but it's never put to a person for approval: the team file named it. Unlike a gate, a check is a step of its own, so gates stay free of side effects.

### `contextWindow`

Filters the shared history passed to an agent that sees the conversation (`sees: conversation` or `fork`).

```yaml
Reviewer:
  sees: conversation
  advanced:
    contextWindow:
      textOnly: true
```

| Field | Default | Description |
|-------|---------|-------------|
| `textOnly` | `false` | Strip tool calls and results; keep only text. Often cuts a late-stage agent's input by 90%. |
| `excludeAgents` | `[]` | Remove everything these agents wrote. |
| `maxTurnAge` | `0` | Keep only the last N agent turns. |
| `maxTailMessages` | `0` | After the other filters, keep only the last N messages. |
| `maxToolResultChars` | `0` | Truncate replayed tool results to this many characters. |
| `toolResultCharOverrides` | `{}` | Per-tool overrides for `maxToolResultChars`. |
| `maxReplayChars` | `0` | Truncate replayed assistant messages; `0` uses a 2,000-character fallback. |

Filters apply in order: `textOnly`/`excludeAgents`, then `maxTurnAge`, then `maxTailMessages`. Shared history itself is never changed.

---

## `flow`

`flow` is a set of **steps**: you draw the flow and gate each handoff.

### Steps

```yaml
flow:
  start: Planner
  steps:
    Planner:
      - to: Developer
        requires: [brief]
    Developer:
      - to: Tester
        requires:
          - commandSucceeded: brief.verify_command
      - to: Planner
        when: the plan needs rethinking
    Tester:
      - to: Reviewer
        when: every criterion passes
        requires:
          - testReport: testResults
        onStuck: Developer
      - to: Developer
        when: a criterion fails
    Reviewer:
      - to: end
        when: the work is approved
      - to: Developer
        when: the code needs fixing
```

`start` names the agent that runs first. Each key under `steps` is an agent, followed by the edges it may take when it finishes. An edge to `end` finishes the run.

| Edge field | Description |
|------------|-------------|
| `to` | An agent, `end`, or a list of agents to run in parallel. |
| `when` | When to take this edge, in words. The agent sees it as the route's description. |
| `requires` | Gates that must pass before the handoff goes through. See [Gates](#gates). |
| `onStuck` | An agent to call in after the gates on this edge fail twice in a row, e.g. a Developer to fix what a Tester can't. |
| `name` | The route name the agent hands off with. Defaults to the target agent (or `end`); only needed when one step has two edges to the same agent. |
| `join` | For a parallel `to` or an `each` edge, the agent that runs after every branch finishes. Required with either. |
| `merge` | For a parallel `to` or an `each` edge, how branch outputs are combined before `join`: `strategy`, and `agent` for the strategies that need one. See [Merging branches](#merging-branches). |
| `each` | Run the `to` agent once per item of a JSON list in an artifact, in parallel: `plan.items` (a field) or `plan` (the file is the list). Needs `join`. See [Fan-out](#fan-out). |
| `maxConcurrency` | With `each`, the most items running at once. Default `4`; `0` is unlimited. |
| `maxRevisits` | On a loop back to an earlier step, escalate after this many repeats. The escalation quotes the first artifact this step's agent `writes` (e.g. a review), so the earlier agent sees the outstanding objections. |
| `approve` | `true` to have a person approve the handoff after its gates pass. A refusal sends the work back to the agent. Asked in the terminal, over `run --bridge`, or by `serve`; with no one to ask (piped stdin), the handoff goes through. |

**How handoffs work.** Every agent in a `steps` flow gets the `handoff` tool. Its `route_keyword` argument only accepts the routes of the agent's current step, so a model can't name a route that doesn't exist. Before the handoff goes through, fuseraft runs the edge's gates; if one fails, the agent gets a message naming what's missing and runs again.

**Every flow must reach `end`.** A flow with no edge to `end` is rejected, because the run could only stop at `limits.maxTurns`. Every agent an edge points to must have its own entry under `steps`, except parallel and fan-out branches.

#### Parallel branches

```yaml
Lead:
  - to: [Backend, Frontend]
    join: Integrator
    merge: { strategy: Union }
```

`Backend` and `Frontend` run at the same time, each with its own snapshot of the history, and then `Integrator` runs with their merged results.

#### Fan-out

```yaml
artifacts:
  plan: { path: .fuseraft/artifacts/plan.json, shape: { items: [string] } }
# ...
Splitter:
  - to: Mapper
    each: plan.items
    join: Reducer
```

`Mapper` runs once per item of the list in `plan.items`, up to `maxConcurrency` at a time, and then `Reducer` runs with every result. The edge checks that the artifact exists, matches its shape and holds a list at `plan.items` before anything runs. A fan-out counts as one turn toward `limits.maxTurns`. See [Flows → Fan-out over a list](strategies.md#fan-out-over-a-list).

#### Merging branches

`merge.strategy` decides what the `join` agent receives. With one branch, it gets that branch's output as is.

| Strategy | What the join agent gets |
|----------|--------------------------|
| `Union` (default) | Every branch's output, in order. |
| `Consensus` | When every branch ends on the same last line, that line marked as agreed, then every output. Otherwise the same as `Union`. |
| `Vote` | The last line most branches end on, marked as the winner, then every output. On a tie, the same as `Union`. |
| `Ranked` | The reply of `merge.agent`, which is given every output and picks the best or combines the strongest parts. |
| `SemanticDiff` | The reply of `merge.agent`, which reconciles the outputs: keeps what they agree on, resolves conflicts and adds what only one branch found. |

`Ranked` and `SemanticDiff` need `agent`, naming an agent declared under `agents`; leaving it out is a load error.

```yaml
Lead:
  - to: [ReviewerA, ReviewerB, ReviewerC]
    join: Editor
    merge: { strategy: Ranked, agent: Judge }
```

There are no flow patterns. `magentic`, `adversarial`, `scattergather` and `mapreduce` were removed: each is a steps flow now, described in [Flows → Common shapes](strategies.md#common-shapes), and a team file that names one is rejected with a pointer to its recipe.

---

## Gates

A gate is a check that must pass before a handoff goes through. Gates read files on disk and the run's recorded actions; they never call a model. Every edge uses the same `requires:` list, and an item takes one of three forms:

```yaml
requires:
  - brief # an artifact: exists and matches its Shape
  - relatedTestsPass # a check with no argument
  - commandSucceeded: brief.verify_command   # a check with an argument
  - testReport: testResults                   # a check with an argument and options
    noFailures: true
```

| Check | Argument | Passes when |
|-------|----------|-------------|
| *artifact name* | — | The artifact's file exists and, if it declares a `shape`, matches it. |
| `fileExists` | a path | The file exists. |
| `filesWritten` | `artifact.field` | Every path listed in that field of the artifact has been written this run. |
| `checklistComplete` | `artifact.field` | Every file-writing step listed in that field has been written this run. |
| `commandSucceeded` | `artifact.field`, or a pattern | The command in that field (or the pattern, or any part of it between single `\|`s) ran, whole and exactly as written (whitespace aside, case kept), and exited 0 this run, in the foreground, with an exit status that can show a failure (not `cmd \|\| true`), and no file it depends on changed after it ran. Options: `fallback`, a pattern used when the field is empty. `dependsOn` (*added in v1.64.0*): a glob or list of globs naming the files it depends on; default, every file fuseraft saw change other than the team's artifacts; files the globs match are hashed whether or not a tool opened them. |
| `testReport` | a test report artifact | The report exists and has results. Options: `noFailures` (default `true`): no result is `FAIL`. `hasAssertions` (default `true`): every `PASS` names, verbatim, a command this run ran that exited 0, with an exit status that can show a failure; a negative test gives `expected_exit_code` and `expected_output` instead, and a run must match both. Either way, no file the command depends on changed after it ran. `dependsOn` (*added in v1.64.0*): a glob or list of globs naming those files; default, every file fuseraft saw change other than the team's artifacts; files the globs match are hashed whether or not a tool opened them. |
| `relatedTestsPass` | — | The tests related to the files changed this run pass. Needs `advanced.testSelector`. |
| `acceptanceCriteriaPassed` | the brief artifact | Every acceptance criterion with `expected_output_contains` names a `test_command` whose last run this session, matched exactly, exited 0 with an exit status that can show a failure and printed that text (case kept), with no file it depends on (its `depends_on` globs under the work folder, *added in v1.64.0*, hashed whether or not a tool opened them; or every file fuseraft saw change other than the team's artifacts) changed since. |
| `reviewJudgement` | optionally, the brief artifact | The agent's last message holds a ```` ```json {"review": [...]} ```` block with a PASS/FAIL verdict and evidence per criterion, no FAIL, and a successful shell command since the agent took over if any verdict is PASS. |
| `anyFileWritten` | — | The agent wrote at least one file since it took over (corrections included). Option: `fallback`, a command pattern that also counts. |
| `noRepeatedShellFailures` | a pattern | The agent's recent runs of matching commands aren't failing over and over. |
| `sessionContextWritten` | — | The agent wrote a summary with `session_context_write` since it took over. |

All gates on an edge must pass. Unknown check names, unknown options and references to undeclared artifacts are load errors.

**When a gate fails**, the agent gets a correction message naming what's missing, and runs again. Failures are classified (missing evidence, conflicting evidence, no progress) and escalate after a threshold; tune that with `advanced.failureHandling` ([Failure handling](#failure-handling)). With `onStuck`, the named agent is called in after two consecutive failures on that edge.

The brief schema and the test report schema the checks expect are in [Validators](validators.md).

---

## `limits`

```yaml
limits:
  maxTurns: 40
  maxTokens: 200000
```

| Field | Default | Description |
|-------|---------|-------------|
| `maxTurns` | `40` | The run stops after this many agent turns. |
| `maxTokens` | — | The run stops before the next turn once total tokens (input + output) pass this. The session is saved and can be resumed. |

---

## `security`

```yaml
security:
  fileSystemSandboxPath: /home/user/projects/myapp
  fileSystemPermissions:
    read:  [src/**, docs/**]
    write: [tests/**, docs/**]
    deny:  [secrets/**, infra/prod/**]
  shellPolicy:
    allow: ["go test", "npm test"]
    deny:  ["rm -rf", "curl | bash"]
  httpAllowedHosts:
    - api.github.com
    - registry.npmjs.org
```

| Field | Default | Description |
|-------|---------|-------------|
| `fileSystemSandboxPath` | — | Restricts the FileSystem, Shell and Git plugins to this directory tree. |
| `fileSystemPermissions` | — | Read/write/deny globs within the sandbox. Needs `fileSystemSandboxPath`. See [Security → Filesystem permissions](security.md#filesystem-permissions-read--write--deny-globs). |
| `shellPolicy.Allow` | `[]` | When set, commands must contain one of these patterns (or, with `AllowMode: segments`, every command in the string must start with one). |
| `shellPolicy.AllowMode` | `substring` | `substring` or `segments`. See [Security → Per-segment allow lists](security.md#per-segment-allow-lists). |
| `shellPolicy.deny` | `[]` | Commands containing any of these are blocked. Checked first. |
| `changeEnvelope` | — | Globs that writes must match. Seeded from the brownfield discovery brief when `advanced.brownfield.seedEnvelopeFromBrief` is on. See [Security → Change envelope](security.md#change-envelope). |
| `httpAllowedHosts` | `[]` | Host allowlist for the Http plugin; supports `${ENV_VAR}`. Private IPs are always blocked. |
| `denyCredentialFiles` | `true` | Deny SSH keys, `.aws/credentials`, `.netrc`, `.pgpass` and `.git-credentials`. `.env` is always denied. See [Security → Credential files](security.md#credential-files). |
| `allowPrivateHosts` | `false` | Allow private/loopback hosts. Local development only. |
| `readFileSizeLimit` | `20000` | Max characters one `read_file` call returns. |
| `shellContainer` | — | Run every shell command in one podman or docker container for the run, with the workspace mounted and no network. Fields: `image` (default: the project's dev container image, else a general image without language toolchains), `network` (`false`), `runtime` (`podman` or `docker`; default podman if installed). `{}` takes every default. See [Shell in a Container](shell-container.md). |

See [Security](security.md) for full detail.

---

## `advanced`

Everything most teams never touch lives under `advanced`. Each key binds to the section documented below.

| Key | Purpose |
|-----|---------|
| `systemPrompt`, `systemPromptPath` | Replace the base prompt. See [Base system prompt](#base-system-prompt). |
| `compaction` | Summarize long histories. See [Conversation compaction](#conversation-compaction). |
| `contextBudget` | Per-agent input-token budget that triggers compaction. See [Context budget](#context-budget). |
| `warnTurnTokens` | Warn when one turn's input passes this many tokens. |
| `failureHandling` | How gate failures escalate. See [Failure handling](#failure-handling). |
| `verifier` | A meta-agent that audits claims against the change log. See [Verifier](#verifier). |
| `brownfield` | Recon-phase support for existing codebases. See [Brownfield mode](#brownfield-mode). |
| `testSelector` | Commands for finding and running related tests. See [Test selector](#test-selector). |
| `memory` | A live memory provider around each turn. See [Pluggable memory provider](#pluggable-memory-provider). |
| `skillCuration` | Author a reusable skill from each finished run. See [Skill curation](#skill-curation). |
| `telemetry` | OpenTelemetry export. See [Telemetry](#telemetry). |
| `checkpoint` | Where checkpoints are stored. See [Checkpoint](#checkpoint). |
| `output` | Reporting defaults for scripted runs. See [Output](#output). |
| `apiProfiles` | Named endpoints for the Http plugin. See [`apiProfiles`](#apiprofiles). |
| `scratchpad`, `chatroom` | Storage paths for those plugins. |

### Base system prompt

Every agent's instructions are prefixed with a shared base prompt: by default the embedded `FUSERAFT.md`, which sets tool-use discipline, format rules and safety constraints. Replace it per team:

```yaml
advanced:
  systemPromptPath: ./prompts/my-harness.md   # relative to the team file
```

```yaml
advanced:
  systemPrompt: |
    You are part of a data-engineering team.
    Always produce deterministic, idempotent SQL.
```

**Precedence:** `systemPromptPath`, then `systemPrompt`, then the embedded `FUSERAFT.md`. `fuseraft validate` reports a missing `systemPromptPath` file.

Each agent's final prompt is assembled in this order: base prompt; the agent's `instructions` with the generated team protocol; a manifest of the `.fuseraft/` runtime folder; the context store summary (when `.fuseraft/context/index.json` has entries, see [Context store](context-store.md)); the brownfield convention profile; and the test selector hint.

### Conversation compaction

```yaml
advanced:
  compaction:
    triggerTurnCount: 30
    keepRecentTurns: 8
    mode: lossless
```

| Field | Default | Description |
|-------|---------|-------------|
| `triggerTurnCount` | `50` | Compact when the assistant-turn count reaches this. Ignored in `window` mode. Must exceed `keepRecentTurns`. |
| `keepRecentTurns` | `10` | Turns kept verbatim after compaction. Ignored in `window` mode. |
| `model` | first agent's model | Model for the summary (`llm` and `hybrid` modes). |
| `mode` | `llm` | See below. |
| `tokenBudget` | `80000` | Token budget for `window` mode. |
| `includeReasoning` | `true` | Prepend `[REASONING EXCERPTS]` from the run's reasoning events. |
| `includeSymbolGraph` | `true` | Prepend the symbol dependency graph for files written this run. |
| `includeExploration` | `true` | Prepend an `[EXPLORATION HISTORY]` block: files read and grepped, and shell search patterns, from the run's tool calls. See [Context Management](context-management.md). |
| `maxCharsPerHistoryMessage` | `8000` | Truncate any single message passed to the summarizer. `0` disables. Not used when the summary starts from the last agent's cached request (see [Context Management](context-management.md#summarizing-from-the-cached-conversation)). |
| `antiThrashMinSavingsRatio` | `0.10` | Skip compaction while recent ones saved less than this fraction. `0` disables. |
| `antiThrashWindow` | `10` | How many recent compactions the anti-thrash guard looks at. |
| `summaryTemplate` | built-in | Custom summary prompt; see below. |
| `pinLastRoutingSignal` | `true` | If compaction would drop the most recent `handoff` call and its route hasn't been taken yet, put it back at the start of the kept turns. Only the last one is kept, so with parallel branches earlier ones can still go. |

| Mode | Behaviour |
|------|-----------|
| `llm` | An LLM call summarizes the compacted turns. |
| `lossless` | Rebuilds context from the evidence graph, gate results and the current step; no LLM call. |
| `hybrid` | `lossless` reconstruction followed by an LLM summary. |
| `window` | Drops the oldest message pairs until the estimate fits `tokenBudget`; no summary. |
| `intent` | Rebuilds a deterministic per-operation log from the intent log; no LLM call. |

The default summary prompt produces four sections agents can rely on after a compaction boundary: `## Completed` (files written, commands with exit codes, commits), `## Open Questions`, `## Remaining Work` and `## Key Findings`. To override it:

```yaml
advanced:
  compaction:
    summaryTemplate: |
      Summarize the following {{$turn_count}} turns for task: {{$task}}
      Change log:
      {{$change_log}}
      History:
      {{$history}}
```

Tokens: `{{$task}}`, `{{$turn_count}}`, `{{$change_log}}` (the run's `changes.json`), `{{$history}}`. See [Sessions](sessions.md).

### Context budget

Counts input tokens per agent and compacts, rather than stopping, when a budget is reached.

```yaml
advanced:
  contextBudget:
    warnAt: 60000
    cutoverAt: 100000
    maxSingleTurnInputTokens: 200000
```

| Field | Default | Description |
|-------|---------|-------------|
| `warnAt` | `0` | Warn once per agent per cycle at this many cumulative input tokens. |
| `cutoverAt` | `0` | Compact before the next turn at this many. Needs `compaction`. Must exceed `warnAt`. |
| `maxSingleTurnInputTokens` | `0` | Compact before the next turn when one turn's input passed this. Needs `compaction`. |
| `maxToolResultTokens` | `0` | Cap on tool-result tokens per invocation; older results become one-line tombstones. An eviction goes down to 60% of the cap, and an evicted result stays evicted, so an agent's next turns keep its cached prefix. |
| `inTurnToolWindow` | `20` | Most-recent tool results always kept when `maxToolResultTokens` applies. |

Counters reset after each compaction, and the first turn after one is exempt, so the compacted history can't trigger an immediate second compaction. Set `warnTurnTokens` below `cutoverAt`. Events: `context_budget_warn`, `context_budget_cutover`.

`limits.maxTokens` stops the run; `contextBudget` keeps it going by compacting.

### Failure handling

Classifies gate failures and decides how each kind escalates. The values shown are the defaults.

```yaml
advanced:
  failureHandling:
    missingEvidence:     { action: Reinstruct, threshold: 3 }
    invalidTransition:   { action: Reinstruct, threshold: 3 }
    conflictingEvidence: { action: Reinstruct, threshold: 2 }
    noProgress:          { action: Abort,      threshold: 3 }
    maxConsecutiveContractFailures: 6     # default 0 (off)
    maxConsecutiveTurnsWithoutSignal: 8   # default 0 (off)
```

| Type | Detected when |
|------|--------------|
| `missingEvidence` | The failure names something not found, missing or absent. |
| `invalidTransition` | The agent handed off without completing prerequisites. |
| `conflictingEvidence` | The failure points to fabricated or inconsistent evidence. |
| `noProgress` | The agent handed off again without calling any tool since the last correction. |

| Action | Behaviour |
|--------|-----------|
| `Reinstruct` | Inject a targeted correction and run the agent again. |
| `ActivateRecovery` | Call in the edge's `onStuck` agent immediately. |
| `EscalateToHuman` | Stop and escalate immediately. |
| `Abort` | Keep correcting until `threshold` consecutive failures, then escalate. |

`maxConsecutiveContractFailures` caps consecutive gate failures on one edge across all types, so a `Reinstruct` policy can't loop forever on a gate that can't pass. `maxConsecutiveTurnsWithoutSignal` escalates when an agent runs that many turns without handing off.

### `verifier`

A meta-agent that audits what agents claim against what the change log recorded. It is a regular agent in `agents`, usually with `sees: fork` and the `Changes` tool, and isn't part of the flow.

```yaml
advanced:
  verifier:
    agentName: Verifier
    everyNTurns: 5
    triggerOnSuspiciousTransition: true
    findingsKeyword: INCONSISTENCY
```

| Field | Default | Description |
|-------|---------|-------------|
| `agentName` | — | Required. An agent declared under `agents`. |
| `everyNTurns` | `0` | Run the verifier every N turns. `0` disables periodic runs. |
| `triggerOnSuspiciousTransition` | `true` | Run it after a conflicting-evidence or no-progress gate failure. |
| `findingsKeyword` | `INCONSISTENCY` | When the verifier's reply contains this, a correction goes to the next agent. |

See `config/examples/team.yaml` for a Verifier agent's instructions.

### Brownfield mode

Recon-phase support for large existing codebases: the change envelope is seeded from the Archaeologist's discovery brief, and the detected convention profile is injected into every agent's prompt.

```yaml
advanced:
  brownfield:
    entryPoints: [src/cmd/server/main.go]
    discoveryBriefPath: ~/.fuseraft/sessions/{project_slug}/{session_id}/brief.brownfield.json
    conventionProfilePath: ~/.fuseraft/sessions/{project_slug}/{session_id}/conventions.json
    seedEnvelopeFromBrief: true
```

| Field | Default | Description |
|-------|---------|-------------|
| `entryPoints` | `[]` | Files or directories that seed the Archaeologist's dependency walk. |
| `discoveryBriefPath` | session `brief.brownfield.json` | Where the Archaeologist writes the discovery brief. Its `in_scope_files` are merged into `security.changeEnvelope` at startup. |
| `conventionProfilePath` | session `conventions.json` | Where the Archaeologist writes the convention profile, which is prepended to every agent's prompt. |
| `seedEnvelopeFromBrief` | `true` | Merge `in_scope_files` into the change envelope. Needs `security.fileSystemSandboxPath`. |

The discovery brief holds `entry_points`, `in_scope_files`, `fragility_signals`, `test_coverage_gaps` and `summary`. The convention profile holds `language`, `naming_patterns`, `error_handling`, `forbidden_patterns`, `test_patterns`, `structural_notes`, `build_command` and `test_command`. A complete runnable example is `config/examples/brownfield.yaml`; see [Examples → Brownfield pipeline](examples.md#brownfield-pipeline).

### Test selector

The commands agents and the `relatedTestsPass` gate use to find and run the tests for a changed file.

```yaml
advanced:
  testSelector:
    findRelatedCommand: "go test -list . $(go list -f '{{.Dir}}' {file}) 2>/dev/null | head -40"
    fullSuiteCommand: "go test ./..."
```

| Field | Description |
|-------|-------------|
| `findRelatedCommand` | Finds tests covering `{file}`. |
| `fullSuiteCommand` | Runs when `findRelatedCommand` finds nothing. |

| Language | `findRelatedCommand` |
|----------|---------------------|
| Go | `go test -list . $(go list -f '{{.Dir}}' {file}) 2>/dev/null \| head -40` |
| Python (pytest) | `pytest --collect-only -q {file} 2>/dev/null \| grep '::' \| head -40` |
| TypeScript (jest) | `jest --listTests --testPathPattern=$(dirname {file}) 2>/dev/null` |
| Rust | `cargo test --list 2>/dev/null \| grep $(basename {file} .rs) \| head -20` |

### Pluggable memory provider

Runs load and save hooks around every agent turn.

```yaml
advanced:
  memory:
    provider: webhook
    webhook:
      loadUrl: https://memory.example.com/load
      saveUrl: https://memory.example.com/save
      headers:
        Authorization: "Bearer ${MEMORY_TOKEN}"
      timeoutSeconds: 10
      saveEveryNTurns: 10
```

`local` (the default) reads each agent's file-backed memory at `~/.fuseraft/memory/agents/{Name}/`. `webhook` POSTs `{"agent": "<name>"}` to `LoadUrl` and expects `{"block": "<text>"}`; it POSTs `{"agent", "history"}` to `SaveUrl` every `SaveEveryNTurns` turns, fire-and-forget.

Agent memories are stored as Markdown files with YAML frontmatter, ranked by relevance and injected before each turn without any config. See [Context Management — Layer 2](context-management.md#layer-2-persistent-memory-pipeline-injected).

### Skill curation

After a run finishes, one LLM call decides whether it produced portable knowledge and, if so, writes a `SKILL.md` to the library. At the start of later runs, the most relevant skills are injected by full-text search on the task.

```yaml
advanced:
  skillCuration:
    enabled: true
    libraryPath: ~/.fuseraft/skills
    indexTopN: 5
```

| Field | Default | Description |
|-------|---------|-------------|
| `enabled` | `false` | Turn curation on. |
| `libraryPath` | `~/.fuseraft/skills` | Where skills are written, one `{slug}/SKILL.md` each. |
| `model` | first agent's model | Model for the curation call; a cheaper one works well. |
| `minTurns` | `5` | Skip runs shorter than this. |
| `digestTurns` | `30` | Recent turns included in the curation prompt. |
| `indexPath` | `~/.fuseraft/skills/index.db` | SQLite FTS5 index, updated after each new skill. |
| `indexTopN` | `5` | Skills injected at the start of a run. `0` disables injection. |
| `logPath` | `~/.fuseraft/skill-curation.jsonl` | Append-only log of every attempt and its outcome (`created`, `updated`, `skipped`, `no_skill`, `failed`). |

For the REPL, use `fuseraft settings set skillCuration.enabled true`. See [Skills](skills.md).

### `telemetry`

Exports traces and metrics to any OpenTelemetry backend.

```yaml
advanced:
  telemetry:
    otlpEndpoint: http://localhost:4317
    serviceName: my-team
```

| Field | Default | Description |
|-------|---------|-------------|
| `otlpEndpoint` | `http://localhost:4317` | OTLP gRPC endpoint for traces and metrics. |
| `serviceName` | the `team` name | Service name on traces and metrics. |

A team with no `telemetry` inherits the global default set with `fuseraft settings set telemetry.otlpEndpoint <url>`.

*Traces:* one span per agent turn (`agent.turn/<AgentName>`) tagged with agent, model, turn index, tokens and duration; Agent Framework's own spans are forwarded too.

*Metrics:* `fuseraft.agent.turns`, `fuseraft.tokens.input`, `fuseraft.tokens.output`, `fuseraft.agent.duration_seconds`, `fuseraft.tool.calls`; per run `fuseraft.session.completed` and `fuseraft.session.duration_seconds`; and reliability counters `fuseraft.compaction.count`, `fuseraft.retry.attempts`, `fuseraft.retry.exhausted`, `fuseraft.circuit_breaker.opens`, `fuseraft.hitl.escalations`, `fuseraft.hitl.rejections`, `fuseraft.context_budget.warnings`, `fuseraft.context_budget.cutovers` and `fuseraft.session.max_turns_exceeded`.

*Bot metrics* (added in v1.55.1): with the global `telemetry.otlpEndpoint` set, every [bot](bots.md) wake that ends is counted as `fuseraft.bot.wakes`, tagged `bot.name`, `bot.trigger` (`schedule`, `work`, `poll`, `mail`, `ciFailed`, `issueOpened` or `other`) and `outcome` (`complete`, `failed`, `timedOut`, `overBudget`, …), with `fuseraft.bot.wake.duration_seconds` and `fuseraft.bot.tokens` (by `direction`). Alert on wakes whose outcome isn't `complete` to see a crew that's stuck.

Quick start: `docker run --rm -p 4317:4317 -p 16686:16686 jaegertracing/all-in-one`, then open `http://localhost:16686`.

### `checkpoint`

Checkpoints are saved as JSON under `~/.fuseraft/sessions/` by default, which is what `--resume` reads.

```yaml
advanced:
  checkpoint:
    mode: json
    path: .fuseraft/checkpoints
```

| Field | Default | Description |
|-------|---------|-------------|
| `mode` | `json` | `json` writes checkpoint files; `memory` keeps them in memory only, so `--resume` isn't available (useful in CI). |
| `path` | `~/.fuseraft/sessions/` | Directory for checkpoint files. A project-local path keeps them out of `fuseraft sessions`, which reads the global store. |

### `output`

```yaml
advanced:
  output:
    json: true
```

`json: true` has the same effect as passing `--json` on every run: no banner or panels, status on stderr, and one JSON summary object on stdout. The `--json` flag always wins. See [Scripting & Automation](scripting.md).

### `apiProfiles`

Named endpoints the `Http` plugin's `profile` parameter refers to, so agents can call authenticated APIs without credentials in their instructions.

```yaml
advanced:
  apiProfiles:
    github:
      baseUrl: "https://api.github.com"
      timeoutSeconds: 30
      defaultHeaders:
        Authorization: "token ${GITHUB_TOKEN}"
        Accept: "application/vnd.github+json"
```

| Field | Default | Description |
|-------|---------|-------------|
| `baseUrl` | `""` | Prepended to relative paths. |
| `defaultHeaders` | `{}` | Merged into every request; per-call headers win. Values support `${ENV_VAR}`. |
| `timeoutSeconds` | `30` | Request timeout. |

`${ENV_VAR}` tokens in `httpAllowedHosts` and profile values are expanded at startup and never written back to disk or logs; unset variables become empty strings. `httpAllowedHosts` is still enforced after a profile resolves. An agent calls `http_get(url="/repos/o/r", profile="github")`. See [Plugins → Http](plugins.md#http).

---

## Stability

Team files are written in format **version 1**, which is frozen. Write `version: 1` at the top to say so; a file without it is read as version 1.

**What version 1 guarantees.** A team file that loads in a release keeps loading, and means the same thing, in every later release. That covers:

- every field on this page and its accepted values, in team files and in [agent files](#agent-files)
- the [gate](#gates) names and their options
- the built-in tool groups in [Plugins](plugins.md)
- `sees` values, edge fields, `end`, and merge strategies
- the `${ENV_VAR}` and `{session_id}` tokens in [Variables & Special Strings](variables.md)
- the documented defaults of every field outside `advanced`, except that a security fix can make a `security` default stricter

The published [schema](https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/schema/team.schema.json) always accepts every version 1 file.

**What can still change in version 1:**

- **Additions.** New optional fields, gates, gate options, tool groups, merge strategies and values can be added. A file that uses one needs a fuseraft at least as new as the release that added it; an older fuseraft rejects it as an unknown field.
- **Wording.** Error and warning messages, the generated [Team protocol](#generated-prompt-text) text and the base system prompt are improved freely.
- **Fixes.** A run that behaved against this page is a bug, and is fixed.

**`advanced` is provisional.** Its fields keep loading for all of version 1, but their behaviour and defaults can change between releases, and a field can be retired: it then loads with a warning that says it no longer does anything. Nothing under `advanced` is ever ignored without that warning.

**Deprecation.** A field or value can be deprecated. It keeps loading and working for all of version 1, and `fuseraft validate` warns about it and names what to use instead. Only a future format version can remove it.

**Gate names and artifact names.** An artifact can't share the name of a version 1 gate (`testReport`, `filesWritten`, …). A gate added later never conflicts with your artifacts: if you already have an artifact with its name, a bare name in `requires` still means your artifact.

**A future version 2.** If the format ever changes incompatibly, the new format will be opt-in with `version: 2`, and version 1 files will keep loading alongside it. A version 2 file given to an older fuseraft fails with a message naming the version, not with an unknown field.

**Not covered:** CLI flags and output, session and checkpoint files, and the content of `fuseraft init` [templates](templates.md). The team files templates wrote keep loading. The older `Orchestration:` format came before version 1 and is not supported.

---

## What every run records

These are always on and have fixed locations; there is nothing to configure.

| Record | Location | Used by |
|--------|----------|---------|
| Change log | `~/.fuseraft/sessions/{project_slug}/{session_id}/changes.json` | Gates, the `Changes` plugin, compaction summaries. Every file write, shell command and git commit, per turn. |
| Intent log | `~/.fuseraft/sessions/{project_slug}/{session_id}/intents.json` | Resume and `intent` compaction. Each tracked operation before it runs, then `APPLIED` or `FAILED`. |
| Evidence graph | `~/.fuseraft/sessions/{project_slug}/{session_id}/evidence.json` | Gates and `lossless` compaction. Typed nodes (`FileWrite`, `FileDelete`, `CommandRun`, `CommandStarted`, `GitCommit`, `SymbolDefinition`, `SymbolReference`, and `FileChangedByStoppedTry` for a file a stopped try left changed) linked by `produced_by`, `verified_by` and `depends_on` edges. |
| Event stream | `~/.fuseraft/sessions/{project_slug}/{session_id}/events.jsonl` | Diagnostics, telemetry, `fuseraft sessions`. One JSON object per line. |
| App log | `~/.fuseraft/logs/{project_slug}/app.log` | Warnings and errors, with secrets masked. |

*Changed in v1.65.0:* the change log and evidence graph moved from `~/.fuseraft/state/{project_slug}/` into each session's folder, so runs in one project at the same time keep their records apart. See [Concurrent team runs](concurrency.md).

Each event line looks like:

```json
{ "ts": "2026-10-01T12:00:00Z", "session": "a3f92c1d", "agent": "Tester", "turn": 5, "event_type": "turn_end", "payload": { "input_tokens": 1200, "output_tokens": 340 } }
```

Event types include: `session_start`, `session_end`, `session_summary`, `compaction`, `session_error`; `turn_start`, `turn_end`, `reasoning`, `context_assembly`; `selection_evaluated`, `back_edge_escalation`, `correction_injected`; `validation_fail`, `hitl_escalation`; `context_budget_warn`, `context_budget_cutover`; `tool_blocked`, `tool_call`, `policy_violation` (an [outside agent](external-agents.md) ran a call fuseraft's policy refuses, without asking), `circuit_breaker_open`; and `subagent_start`, `subagent_tool_call`, `subagent_end`.

`context_assembly` reports how each agent's context was built: `context_strategy` is `artifact_spec` for `handoff` agents and `shared_history_fallback` for agents that see the conversation, and `empty_sources` lists declared sources that resolved to nothing, such as an artifact nobody wrote.
