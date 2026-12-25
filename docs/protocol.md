---
title: "Wire Protocol"
description: "The versioned JSON contract that tools built on fuseraft — the VS Code extension, fuseraft-web, CI scripts — use to drive and query the CLI without linking its code."
---

Tools built on fuseraft talk to it **out of process**: they spawn the CLI or connect to a running `fuseraft serve` daemon, and exchange JSON. They never reference fuseraft's assemblies. This page is that contract. If you build on fuseraft, depend on what's written here, not on internal types or the layout of files under `~/.fuseraft/`, which can change in any release.

There are two parts:

- **[Resource queries](#resource-queries)** — one-shot `--json` flags on the list commands (sessions, memory, context, schedules, plugins, models).
- **[Live sessions](#live-sessions)** — a JSONL event stream for driving a chat (`fuseraft repl --vscode`), an orchestration run (`fuseraft run --bridge`), or a daemon (the `fuseraft serve` Unix socket).

## Versioning

The current protocol version is **1**. Every JSON document fuseraft emits for this protocol carries it as `protocolVersion`: the envelope of every `--json` command, the `ready` event of `repl --vscode` and `run --bridge`, and the `hello` event on the serve socket and WebSocket.

- **Additive changes don't bump the version.** New fields, new event types, new `approval_request` kinds and new commands can arrive in any release. Clients must ignore fields and event types they don't recognize.
- **Breaking changes do.** Removing or renaming a field or event, or changing what one means, increments `protocolVersion`. A client should check it and refuse (or degrade) on a version it wasn't built for.

Field names are camelCase. Timestamps are ISO 8601 strings in UTC. A field documented as nullable is present with `null`, not omitted.

## Resource queries

Each of these commands accepts `--json` and then prints **exactly one line** to stdout. Without `--json`, the human-readable output is unchanged.

```json
{"protocolVersion":1,"items":[ ... ]}
```

On failure the command exits with status `1` and prints an error envelope instead:

```json
{"protocolVersion":1,"error":"fuseraft is not configured. No API key for https://api.openai.com: none is stored in GNOME Keyring (secret-tool), and OPENAI_API_KEY isn't set. Store a key with FUSERAFT_API_KEY=<key> fuseraft keychain --set, or run fuseraft repl in a terminal to set one up."}
```

A command that returns one thing uses `"item":{ ... }` in place of `items`. An empty result is `"items":[]`, never a missing field. Diagnostics may still appear on stderr, so parse stdout only.

| Command | Item type | Notes |
|---------|-----------|-------|
| `fuseraft sessions --json` | [Session](#session) | Incomplete sessions only; add `--all` for completed ones. `--project` filters. `--json` can't be combined with `--prune`, `--cleanup` or `--delete`. |
| `fuseraft sessions --show <id> --json` | [SessionDetail](#sessiondetail) (as `item`) | An unknown or malformed ID is an error envelope. |
| `fuseraft sessions --repl --json` | [ReplSession](#replsession) | REPL chats, newest first. `--project` filters on the chat's directory. |
| `fuseraft memory list --json` | [Memory](#memory) | `--agent <name>` targets an agent's store. |
| `fuseraft memory agents --json` | [MemoryAgent](#memoryagent) | Agents with at least one memory. |
| `fuseraft context list --json` | [ContextItem](#contextitem) | `--dir` picks the project. |
| `fuseraft schedule list --json` | [ScheduledJob](#scheduledjob) | Ordered by next run. |
| `fuseraft plugins --json` | [Plugin](#plugin) | `--plugin <name>` filters; no match is an error envelope. |
| `fuseraft models --json` | [Model](#model) | Queries the configured provider. Never starts the setup wizard; unconfigured is an error envelope. |
| `fuseraft models --json --provider <p> --endpoint <url>` | [Model](#model) | Queries that connection instead, with the key in `FUSERAFT_API_KEY` (none for a local server), without reading the config. Either flag alone works: `--provider` defaults to the provider's public endpoint, and `--endpoint` alone is OpenAI-compatible. No model is `current`. |
| `fuseraft settings show --json` | [Setting](#setting) | Every key `fuseraft settings set` takes, in display order, then one `provider.headers.<name>` entry per global header set. With no config yet, every `value` is `null`. |
| `fuseraft settings tools --json` | [ToolCategory](#toolcategory) | The chat tools new chats start with on or off, by category. |
| `fuseraft settings set <key> <value> --json` | [Setting](#setting) (as `item`) | The setting after the change. An unknown key or a rejected value is an error envelope, and nothing is saved. |
| `fuseraft config --list --json` | [ConfigSummary](#configsummary) | `--dir` picks the directory (default `.fuseraft/config`). Files in an `agents/` folder are skipped. |
| `fuseraft validate <path> --json` | [Validation](#validation) (as `item`) | Exits `1` when the config has errors, but still prints the item, not an error envelope. Can't be combined with `--diagram` or `--show-paths`. |
| `fuseraft init --list-templates --json` | [Template](#template) | |
| `fuseraft init [path] --json` | [InitResult](#initresult) (as `item`) | Writes the config, like `--no-interactive`. Run it in the project directory, since it also sets up `.fuseraft/` and `.gitignore` there. An unknown template, a missing required `--var`, a template that doesn't produce a valid team, or files that exist without `--force`, is an error envelope. |
| `fuseraft templates list --json` | [Template](#template) | The same list as `init --list-templates --json`. Since 1.38.0. |
| `fuseraft bot list --json` | [Bot](#bot) | The bots of the current directory. A bot file with errors is left out and reported on stderr. Since 1.40.0. |
| `fuseraft bot show <name> --json` | [Bot](#bot) (as `item`) | With `notes`. An unknown or broken bot is an error envelope. |
| `fuseraft bot log <name> --json` | [BotRun](#botrun) | Newest first; `-n` limits. |
| `fuseraft bot inbox [name] --json` | [BotInboxItem](#botinboxitem) | Pending items, oldest first; `--all` adds resolved ones. |
| `fuseraft bot new <name> --json` | [Bot](#bot) (as `item`) | Needs `--description` and `--goal`. |
| `fuseraft bot wake <name> --json` | [BotRun](#botrun) (as `item`) | Waits for the wake to end. Exits `1` when it failed; a wake that didn't run (not enabled, busy, paused, out of budget) is an error envelope. Progress goes to stderr. |
| `fuseraft bot enable <name> --json` | [Bot](#bot) (as `item`) | Enables the bot without asking: the host shows the person what it may do first. Since 1.40.0. |
| `fuseraft bot approve\|deny\|answer <name> <id> --json` | [BotInboxItem](#botinboxitem) (as `item`) | The item after the change. |
| `fuseraft bot pause\|resume <name> --json` | [Bot](#bot) (as `item`) | |

Commands that only change something report success by exit status: `memory delete`, `context add` / `remove`, `schedule add` / `remove` / `enable` / `disable`, `sessions --delete`, `bot send` / `rm`.

### Session

An orchestration session (`fuseraft run`).

| Field | Type | Description |
|-------|------|-------------|
| `sessionId` | string | Pass to `fuseraft run --resume <id>`. |
| `task` | string | First line of the task, up to 120 characters. |
| `workingDirectory` | string \| null | Directory the session ran in. Null for very old sessions. |
| `configPath` | string \| null | The orchestration config it ran with. |
| `startedAt`, `lastUpdatedAt` | timestamp | |
| `isComplete` | bool | |
| `turnCount` | int | |

### SessionDetail

A [Session](#session)'s `sessionId`, `task`, `workingDirectory`, `configPath`, `startedAt`, `lastUpdatedAt` and `isComplete`, plus `messages`: an array of [AgentMessage](#agentmessage).

### AgentMessage

One message in an orchestration session. It's used both in [SessionDetail](#sessiondetail) and in `run --bridge`'s `agent_message` event.

| Field | Type | Description |
|-------|------|-------------|
| `agentName` | string | The agent; `Human` for a human's message, `Orchestrator` for an injected correction. |
| `role` | string | `assistant` for an agent's turn, `user` for injected text. |
| `content` | string | |
| `turnIndex` | int | |
| `timestamp` | timestamp | |
| `inputTokens`, `outputTokens` | int \| null | Null when the provider didn't report usage. |
| `isCompactionSummary` | bool | The message is a summary that replaced earlier turns. |
| `toolCalls` | array | `{name, argsSummary, succeeded}` for each tool call in the turn. |

### ReplSession

A REPL chat.

| Field | Type | Description |
|-------|------|-------------|
| `sessionId` | string | Pass to `fuseraft repl --resume <id>`. |
| `modelId` | string | |
| `cwd` | string | Directory the chat runs in. |
| `title` | string \| null | Set with `/title`. |
| `autoTitle` | string \| null | Generated from the first exchange. Show it when `title` is null. |
| `startedAt`, `lastUpdatedAt` | timestamp | |
| `turnIndex` | int | |
| `firstUserMessage` | string | Preview of the first message, up to 500 characters. Empty if there isn't one yet. |
| `bot` | string \| null | The [bot](bots.md) whose conversation this is. It resumes only as that bot (`fuseraft bot chat`); `repl --resume` refuses it, and a chat list should leave it out. Since 1.40.0. |
| `profile` | string | `coding` or `work`: the chat's `--profile`. A host can list only the chats it made. Since 1.50.0. |

### Memory

| Field | Type | Description |
|-------|------|-------------|
| `guid` | string | |
| `name` | string | The name `fuseraft memory delete` takes. |
| `type` | string | `user`, `feedback`, `project` or `reference`. |
| `description` | string | One-line summary. |
| `body` | string | The memory's content. |

### MemoryAgent

| Field | Type | Description |
|-------|------|-------------|
| `agent` | string | Pass to `fuseraft memory list --agent <agent>`. |
| `count` | int | |

### ContextItem

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | The name `fuseraft context remove` takes. |
| `description` | string \| null | |
| `sourcePath` | string | Where it was imported from. |
| `importedAt` | timestamp | |
| `sizeBytes` | int | Total of all files. |
| `files` | array | `{relativePath, sizeBytes}` for each file. |

### ScheduledJob

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | The name `fuseraft schedule remove` takes. |
| `description` | string \| null | |
| `cron` | string | 5-field cron expression, UTC. |
| `task` | string | |
| `config`, `workDir` | string \| null | |
| `enabled` | bool | |
| `due` | bool | Enabled and its next run time has passed. |
| `createdAt` | timestamp | |
| `lastRun`, `nextRun` | timestamp \| null | |
| `lastExitCode` | int \| null | The last run's exit code: 0 when it succeeded. Null if it hasn't run, or last ran before fuseraft 1.21. |

### Bot

| Field | Type | Description |
|-------|------|-------------|
| `name`, `description`, `goal` | string | From the bot file. |
| `model` | string \| null | Null: the configured model. |
| `tools` | string[] \| null | Null: read-only. `["*"]`: the REPL's usual set. |
| `triggers` | object[] | `{kind, cron, event, branch, label, message, description, next}`. `kind` is `cron` or `event`; `next` is the next cron time (null for events). Since 1.55.0 also `command` (a poll trigger's), `forge` (`gitlab` or `azure`; null for GitHub) and `queue` (the station its items are queued at). |
| `allow` | string[] | The bot file's rules plus the ones approved "always" from the inbox. |
| `ask`, `deny` | string[] | The bot file's `approvals.ask` (a person approves each time) and `approvals.deny` (refused outright). Since 1.41.0. |
| `approvers` | object | `approvals.approvers`: each `ask` rule that names approvers, mapped to the user names and roles who may approve it. Empty when none do. Since 1.41.0. |
| `workspace` | string | `shared` or `worktree`. |
| `timeZone` | string | |
| `budget` | object | `{maxWakesPerDay, maxAudits, maxMinutes, maxTokens, maxTokensPerDay, maxTeamMinutes, maxItemMinutes, maxParallel}`. `maxTeamMinutes` since 1.53.0; `maxItemMinutes` and `maxParallel` since 1.55.0. An [organization policy](governance.md#organization-policy)'s ceilings are applied. |
| `escalate` | string \| null | Who its stuck work items go to. Since 1.55.0. |
| `lanes` | string[] | The work items a parallel wake of it holds now. Since 1.55.0. |
| `teams` | object[] | `{name, path}`: the team files it may run with `bot_run_team`. Since 1.53.0. |
| `enablement` | string | `enabled`, `notEnabled` (never enabled by this user) or `changed` (its model, tools, approvals, triggers, workspace or budget changed since). Only an enabled bot wakes. |
| `tokensToday` | int | Tokens its wakes used today, in the bot's time zone. |
| `paused` | bool | |
| `busy` | string \| null | Who holds the bot's lock ("a wake (pid …)", "a chat (pid …)"), or null. |
| `wakesToday` | int | Counted in the bot's time zone. |
| `lastWakeAt` | timestamp \| null | |
| `lastRun` | [BotRun](#botrun) \| null | |
| `pendingInbox`, `unreadMail` | int | |
| `sessionId` | string \| null | The REPL session its wakes and chats resume. |
| `sourcePath`, `stateDir` | string | The bot file, and the directory with its notes, runs, inbox and mail. |
| `notes` | string \| null | Its `notes.md`. Only from `bot show`. |
| `personal` | bool | A [personal bot](bots.md#personal-bots): its file is in the fuseraft home, and it runs outside the project's crew. Since 1.41.0. |

### BotRun

| Field | Type | Description |
|-------|------|-------------|
| `id` | string | |
| `trigger` | string | What woke it, e.g. `schedule '0 9 * * 1-5'`, `a failed CI run on main`. |
| `startedAt`, `endedAt` | timestamp | `endedAt` is null while it runs. |
| `sessionId` | string \| null | |
| `outcome` | string | `running`, `complete`, `blocked`, `stalled`, `capped`, `interrupted`, `judgeFailed`, `timedOut`, `overBudget` or `failed`. A run is logged as `running` when it starts; one whose process was killed reads as `interrupted`. |
| `score` | number \| null | The goal judge's last confidence, 0–1. |
| `missing` | string \| null | What the judge said was still missing. |
| `report` | string \| null | The bot's last reply. |
| `toolCalls` | int | |
| `inputTokens`, `outputTokens` | int | |
| `denied` | string[] | The calls its approvals denied. |
| `filesChanged` | string[] | |
| `error` | string \| null | |
| `lane` | string \| null | For a parallel wake, the work item its lane was for. Since 1.55.0. |
| `items` | string[] | The work items the wake changed; each was charged a share of its tokens. Since 1.55.0. |
| `teamRuns` | object[] | The team runs the wake started (since 1.53.0): `{team, task, startedAt, endedAt, sessionId, outcome, turns, inputTokens, outputTokens, report, denied[], eventsPath, error}`, plus (since 1.55.0) `agent`, the agent whose turn ended last, `resumedFrom`, the session a resumed run continued, `item`, the work item it was for, and `gateReport`, the report it wrote (`.fuseraft/reports/…`, in the workspace). A running team run's `sessionId`, `turns`, `agent` and tokens are updated after each turn. `outcome` is `running`, `complete`, `failed`, `timedOut`, `overBudget` or `interrupted`. The run's `inputTokens` and `outputTokens` include them. `eventsPath` holds the team run's `run --bridge` events, one a line. |

### BotInboxItem

| Field | Type | Description |
|-------|------|-------------|
| `bot`, `id` | string | What `bot approve <bot> <id>` takes. |
| `kind` | string | `approval` or `question`. |
| `status` | string | `pending`, `approved`, `denied` or `answered`. |
| `description` | string | One line: "run `make deploy`", "write_file README.md", or the question. |
| `request` | object \| null | For an approval: `{kind, plugin, action, subject}`, where `kind` is `shell_command`, `tool_action` or `file_write`. |
| `suggestedRule` | string \| null | The rule `approve --always` adds. Null for a question, or a call that can only be approved once: one that chains or redirects, or one an `ask` rule covers. |
| `answer` | string \| null | The answer, or a denial's reason. |
| `always` | bool | |
| `createdAt` | timestamp | |
| `resolvedAt` | timestamp \| null | |
| `runId` | string \| null | The wake that asked. |
| `ruleAddedTo` | string \| null | For an "always" approval, the bot file its rule was written into; null when it was kept as a grant on that machine. Since 1.41.0. |
| `resolvedBy` | string \| null | Who resolved it: "<git user.name> on <host>" at a terminal, the `--by` a program passed, or over [bot serve](#bot-serve) the person the dashboard named and the token it used ("alice (fuseraft-web) (token web)"). Since 1.41.0. |
| `approvers` | string[] | Who may approve it: the `approvers` of the first `ask` rule that covers the call, from the bot file as it is now. Empty means anyone who may answer. fuseraft doesn't enforce it; a host that signs people in does. Since 1.41.0. |

### Crew

Where the project's crew runs ([Crews across machines](bots.md#crews-across-machines)), from `fuseraft crew … --json`. Since 1.41.0.

| Field | Type | Description |
|-------|------|-------------|
| `mode` | string | `local` (no shared crew: no remote, the lease is off, or nobody runs it), `here` (this machine runs it), `elsewhere` (another machine does; shared bots don't wake here) or `unavailable` (the remote couldn't be reached; shared bots don't wake). |
| `holder` | string \| null | The machine that runs it, as "<git user.name> on <host>". |
| `renewedAt`, `expiresAt` | timestamp \| null | When the lease was last renewed, and when it lapses unless it's renewed again. |
| `problem` | string \| null | Why it's `unavailable`. |
| `leaseOff` | bool | `crew lease off` on this machine. |
| `tookOverFrom` | string \| null | Set when this command just took the crew over: whose it was. |

### Work items

A crew's [work item](bots.md#work-items), from `fuseraft work … --json`. Since 1.55.0.

| Field | Type | Description |
|-------|------|-------------|
| `id`, `title` | string | |
| `detail` | string \| null | The task in full, as whoever added it wrote it. |
| `source` | string \| null | Where it came from: `person:<name>`, or `<bot>:<trigger>:<id>` for one a trigger queued. |
| `station` | string | The bot whose station it's at. |
| `state` | string | `queued`, `claimed`, `building`, `inReview`, `waitingOnPerson`, `done`, `failed` or `cancelled`. |
| `owner` | string \| null | The bot working on it. |
| `dependsOn` | string[] | Items that must be done before it's ready. |
| `createdAt`, `updatedAt` | timestamp | `updatedAt` is its last move. |
| `waitingOn` | object \| null | In the exception queue: `{reason, person, since}`; `person` is null for anyone. |
| `tokens`, `wakes` | int | Its share of the tokens of the wakes that changed it, and how many did. |
| `returns` | int | Times it was sent back to a station it had already been at. |
| `branch` | string \| null | |
| `reports` | string[] | Gate reports its team runs wrote, as paths in the workspace. |
| `nudges`, `nudgedAt` | int, timestamp \| null | Whether its owner was nudged for making no change. |
| `history` | object[] | `{at, by, state, station, note, run}`: every move, oldest first. `by` is `bot:<name>`, `person:<name>` or `fuseraft`; `run` is the wake that made it. |

### Policy

The [organization policy](governance.md#organization-policy), from `fuseraft policy --json`. Since 1.55.0.

| Field | Type | Description |
|-------|------|-------------|
| `path` | string | Where it's read from. |
| `present` | bool | False when there's no policy file; the other fields are then empty. |
| `deny`, `ask` | string[] | `bots.deny`, `bots.ask`. |
| `approvers` | object | `bots.approvers`. |
| `allowAnyShell` | bool | |
| `budget` | object \| null | `{maxWakesPerDay, maxMinutes, maxTokens, maxTokensPerDay, maxTeamMinutes, maxParallel}`, each null when not capped. |
| `endRequires` | string[] | `teams.endRequires`. |
| `broken` | string[] | The project's team files that break it, each with why. |

A policy that doesn't load is an error response.

### Bot serve

`fuseraft bot serve`'s HTTP API, for a dashboard. Every response is JSON with `protocolVersion`, and an error is `{"protocolVersion": 1, "error": "<message>"}` with a 4xx status. With a token configured, every request sends `Authorization: Bearer <token>`. Since 1.41.0.

| Request | |
|---------|---|
| `GET /bots` | `{machine, project, crew, bots, inbox, problems}`: the machine's name in the crew, the project directory, a [Crew](#crew) (null when every bot is personal), each [Bot](#bot) (without `notes`), the pending [BotInboxItem](#botinboxitem)s oldest first, and bot files that didn't load. Any token. |
| `GET /bots/{name}/audit?after=&expect=` | `{check, entries}`: the [audit log](bots.md#the-audit-log)'s check (`{bot, intact, lines, head, problem}`) and its entries after sequence number `after` (at most the last 500). Each entry has `seq`, `at`, `event` (`wake`, `wakeEnd`, `allowed`, `asked`, `refused`, `approved`, `denied`, `answered`, `enabled`, `paused`, `resumed`, `message`), and as they apply `runId`, `where` (`wake`, `chat`, `inbox`, `cli`), `request`, `rule`, `by`, `detail`, `prev` and `hash`. Pass a head you kept as `expect` to learn whether the log was cut short or rewritten since. Any token. |
| `POST /bots/{name}/inbox/{id}` | Body `{action, text, always, by}`: `action` is `approve`, `deny` or `answer`, as `bot approve\|deny\|answer`. `by` names the person the dashboard answers for; it's recorded with the token's name, which is what vouches for it. Returns `{item}`, the resolved [BotInboxItem](#botinboxitem). `404` for an unknown bot or item, `409` when it's already resolved or the action doesn't fit it. |
| `POST /bots/{name}/wake` | Body `{message}`, which may be empty. Starts a wake and returns `202` without waiting for it; `GET /bots` shows it running. `409` when the bot is busy, or another machine runs the crew. |

A `POST` needs a token without `read` scope (`403`), `Content-Type: application/json` (`415`), and no `Origin` header (`403`): the API is for programs, not web pages. On loopback, a `Host` header naming anything else is refused (`421`), against DNS rebinding.

`/attach` answers like [`fuseraft serve`](serve.md)'s, with a `hello` that has `"bots": true`, so a client that lists daemons can list this one. It takes no tasks: a line sent to it gets an `error` event.

### ConfigSummary

| Field | Type | Description |
|-------|------|-------------|
| `path` | string | Absolute. |
| `name`, `description` | string \| null | Null when the file didn't load. |
| `agents` | array | Agent names. |
| `selectionType` | string \| null | How the flow runs: `statemachine` for a `Steps` flow, or the pattern name. |
| `error` | string \| null | Why the file didn't load; null when it did. |
| `agentFiles` | array | Absolute paths of the markdown agent files the team names, whether or not they exist. Empty when the file doesn't parse. Since 1.35.0. |

### Validation

| Field | Type | Description |
|-------|------|-------------|
| `path` | string | Absolute. |
| `valid` | bool | No issue has level `error`. |
| `issues` | array | `{level, message}`; `level` is `error` or `warning`. |
| `config` | [ConfigSummary](#configsummary) \| null | Null when the file didn't parse. |
| `agentFiles` | array | As in [ConfigSummary](#configsummary), and there even when the team doesn't load, such as when an agent file it names is missing. Since 1.35.0. |

### Template

| Field | Type | Description |
|-------|------|-------------|
| `key` | string | Pass to `fuseraft init --template <key>`. |
| `label`, `description` | string | |
| `source` | string | `built-in`, `user` (`~/.fuseraft/templates/`) or `project` (`.fuseraft/templates/`). Since 1.38.0. |
| `location` | string | The template's folder, or `built-in:<key>`. Since 1.38.0. |
| `variables` | array | `{name, description, default, required}` for each variable the template declares, to pass as `--var name=value`. `required` is true when there's no `default`. The built-in `model`, `endpoint` and `project` aren't listed. Since 1.38.0. |

### InitResult

| Field | Type | Description |
|-------|------|-------------|
| `template`, `model` | string | |
| `endpoint` | string \| null | |
| `configPath` | string | Absolute path of the config written. |
| `agentFiles` | array | Absolute paths of the other files the template wrote alongside it, such as markdown agent files. |
| `variables` | object | Every variable's value, by name, including `model`, `endpoint` and `project`; `null` when unset. Since 1.38.0. |

### Plugin

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | |
| `source` | string | `builtin` or `mcp`. |
| `functions` | array | `{name, description}` for each tool the plugin provides. |

### Model

| Field | Type | Description |
|-------|------|-------------|
| `id` | string | Pass to `fuseraft repl --model <id>`. |
| `current` | bool | The configured default. |

### Setting

| Field | Type | Description |
|-------|------|-------------|
| `key` | string | Dotted key, as `fuseraft settings set` takes it. The part before the dot is its section. |
| `kind` | string | `text`, `bool`, `integer`, `number`, `choice` or `list` (comma-separated). |
| `description` | string | What the setting does. |
| `value` | string, nullable | What the config file holds, as `settings set` would take it. `null` when unset. |
| `default` | string, nullable | What applies when `value` is `null`. `null` means the provider's or model's own. |
| `min` / `max` | number, nullable | Inclusive range for `integer` and `number` settings. |
| `choices` | array, nullable | Allowed values for a `choice` setting. |
| `clearable` | bool | Whether `""` resets it. A `bool` setting is always `false` here: it can only be set to `true` or `false`. |

### ToolCategory

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | `FileSystem`, `Shell`, …, or `mcp:<server>`. Pass it to `/tools enable` or `/tools disable`. |
| `description` | string | One line on what the category is for. |
| `optional` | bool | An optional plugin: off unless `repl.plugins` (or `--plugins`) names it. |
| `enabled` | bool | Whether new chats start with it on. |
| `tools` | array, nullable | `{name, description, enabled}` for each tool. `null` for Skills and MCP servers, whose tools are known once a chat loads them. |

## Live sessions

A live session is a stream of JSONL: one JSON object per line, each with a `type`. There are two transports. Both use the same event shapes and the same input lines.

| Transport | How to connect | First event |
|-----------|----------------|-------------|
| **stdio** | Spawn `fuseraft repl --vscode --no-banner` with piped stdin/stdout. One process is one chat. | `ready` |
| **run bridge** | Spawn `fuseraft run --bridge -c <config> "<task>"` (or `--resume <id>`) with piped stdin/stdout. One process is one orchestration session, and it exits when the session ends. | `ready` |
| **serve socket** | Connect to the Unix socket of a running `fuseraft serve` (the path `fuseraft attach` uses). Many clients can attach to one daemon. | `hello` |
| **serve WebSocket** | Open a WebSocket to `ws://<host>:<port>/attach` (`wss://` when the daemon has `--tls-cert`) on a running `fuseraft serve` (the MCP port). Same events and inputs as the serve socket; each text message is one line. Send `Authorization: Bearer <token>` when the daemon has `FUSERAFT_SERVE_TOKEN` set. A handshake with an `Origin` header is refused. Send `Fuseraft-Client-Id: <id>` (1–64 of `A-Z a-z 0-9 - _`, the same every time) to keep your tasks across reconnects; see `hello`. | `hello` |

Ignore any stdout line that doesn't parse as JSON. Slash-command output can occasionally leak through as plain text.

### Handshake events

| Event | Fields | |
|-------|--------|---|
| `ready` | `protocolVersion`, `sessionId`, `model`, `title`, `autoTitle`, `bot`, `profile`, `midTurnCommands[]`, `commands[]` | `repl --vscode`. The chat is ready for input. `bot` is the [bot](bots.md) the chat runs as (`--bot`), or null (since 1.40.0). `profile` is `coding` or `work` (`--profile`, since 1.50.0). `midTurnCommands` lists the slash commands that take effect at once when sent while the REPL is busy: during a turn, a whole `/goal` run, or another command. `commands` is `/help` as `{usage, description}`, such as `{"usage": "/model <id> [effort]", …}`, for a command menu; the `!` shell entries are in it too, and the full-screen terminal's own commands are not. |
| `ready` | `protocolVersion`, `sessionId`, `task`, `config`, `resumed`, `agents[]` | `run --bridge`. The session is about to start. |
| `hello` | `protocolVersion`, `clientId`, `readOnly`, `inFlight`, `pendingResults[]` | Serve socket and WebSocket. Sent as soon as you connect. `clientId` echoes your `Fuseraft-Client-Id` (null without one). `readOnly` is true when your bearer token is a `read` token: the daemon answers any `user_input` with an `error` event instead of queuing it. `inFlight` is your task that's still queued or running (`{sessionId, task, status, position}`), or null; its pending approval, if any, is asked again right after. `pendingResults` lists the session IDs of your tasks that finished while you were away; their `result` events follow the `hello`. |

### Input (client → fuseraft)

| Line | Fields | |
|------|--------|---|
| `user_input` | `text`, `images?[]` (`{name, data}` with `data` a base64 data URL), `quiet?` | A message, or a slash command. On the serve socket, each message is dispatched as a new task; a plain text line works too, and images aren't supported there. `quiet: true` on a slash command (stdio) leaves its printed output out of the stream, for a control that shows the result itself, as the VS Code tools menu does from the `tools` event. |
| `approval_response` | `approved` (bool), optional `answer` (`"always"` or `"never"`) | Answers the pending `approval_request`; `answer` widens a yes to always or a no to never when the request offered it. Anything malformed counts as **denied**, and so does an `interrupt` while it's pending. |
| `question_response` | `answer` (string, or `null` to skip) | Answers the pending `question`. An `interrupt` while it's pending dismisses it. |
| `interrupt` | — | Cancels the running turn. Use it on Windows; elsewhere, sending `SIGINT` to the process does the same. |

There are no request IDs. A response is simply the next matching line on stdin, so send exactly one response per `approval_request` or `question`. Other lines sent while one is pending, `user_input` included, aren't taken as the answer: they keep their place as input. A response sent when nothing is pending is ignored.

### Turn events (stdio)

| Event | Fields | |
|-------|--------|---|
| `turn_start` | `text` | A turn began; `text` is a message carried over from mid-turn input, if any. |
| `token` | `text` | A streamed chunk of the reply. |
| `thinking` | `text` | Model reasoning, when the provider exposes it. |
| `tool_call` | `id`, `name`, `summary`, `args?`, `agent?` | `agent` is set when a subagent made the call. |
| `tool_result` | `id`, `name`, `ok`, `output` | `output` is capped at 100,000 characters. |
| `file_changed` | `id`, `path`, `sigil`, `added`, `removed`, `oldText`, `newText` | One file changed, with line counts. `id` is the `tool_call` that changed it (since 1.39.0). `oldText` and `newText` are the file before and after, sent only when the client spawned the CLI with `FUSERAFT_BRIDGE_DIFFS=1` and both together are under 100,000 characters; otherwise null. |
| `file_changes` | `changes[]` (`{sigil, path}`) | Every file the turn changed, sent at the end. |
| `usage` | `inputTokens`, `outputTokens`, `cachedInputTokens` | One model call's tokens, as soon as the provider reports them, so a host can hold a session to a budget within a turn. `inputTokens` is the whole prompt, the cached part included, for every provider (`message_end`'s leaves out Anthropic's cache). Since 1.40.0. |
| `message_end` | `turnIndex`, `toolCalls[]`, `inputTokens?`, `outputTokens?`, `cachedInputTokens?`, `cumulativeCacheReadTokens?` | The turn finished. |
| `cancelled` | — | The turn was interrupted. |
| `retrying` | `attempt`, `max` | The stream dropped and is being retried. |
| `interjection` | `status` (`joined`, `carried`, `dropped`), `count` | What happened to messages sent while a reply was streaming. |
| `status` | `model`, `turn`, `context` (0–1), `level`, `modes[]`, `input`, `output`, `cached` | Status-line numbers. |
| `compacted` | — | History was replaced with a summary. |
| `goal_audit` | `iteration`, `max`, `score`, `complete`, `blocked`, `missing` | A `/goal` judge's verdict after one turn. Since 1.40.0. |
| `goal_end` | `objective`, `end`, `audits`, `score`, `missing` | A `/goal` run ended. `end` is `Complete`, `Blocked`, `Stalled`, `Capped`, `Interrupted` or `JudgeFailed`. Since 1.40.0. |
| `todo` | `items[]` (`{content, status}`) | The model's whole to-do list, after each `todo_write` that succeeded, and right after `ready` when a resumed chat has one. `status` is `pending`, `in_progress` or `completed`. Draw it as a checklist; each event replaces the last. Since 1.50.0. |
| `plan` | `steps[]` | |
| `step_status` | `step`, `total`, `status`, `stepsLeft` | |
| `shell_start` / `shell_output` / `shell_end` | `command` / `text` / — | A `!command` shell escape. |
| `replay` | `total`, `compacted`, `turns[]` (`{user, assistant, toolCalls[]}`) | Earlier turns, re-sent after a resume. |
| `title` | `sessionId`, `title`, `autoTitle` | The chat's name changed, or the chat switched to another session (`/switch`, `/fork switch`, `/clear`): `sessionId` is the one it now runs as. |
| `cleared` | `sessionId`, `previousSessionId` | `/clear` started a new chat in this process: clear the transcript. `sessionId` is the new chat; `previousSessionId` is the one left behind, saved, or `null` when it was empty. A `title` event follows. |
| `tools` | `safeMode`, `active`, `matchesDefaults`, `categories[]` | The chat's tools, sent after `ready` and after anything changes them (`/tools`, `/safe-mode`, `/mcp`). Each category is `{name, description, optional, enabled, blocked, tools[]}` and each tool `{name, description, enabled, blocked}`; `blocked` is `"safe mode"`, `"restricted"` or `null`. `active` counts the tools the model is offered; `matchesDefaults` is false when the chat's switches differ from what new chats start with (`/tools save` makes them the defaults, `/tools reset` goes back). |
| `applied` | `command`, `message` | A mid-turn command took effect. |
| `copy` | `text` | Text the user asked to copy to the clipboard. |
| `text` / `info` / `warning` / `error` | `text` | Messages for the user. `text` is pre-rendered Markdown. |
| `session_end` | — | The process is about to exit. |

### Run events (run bridge)

| Event | Fields | |
|-------|--------|---|
| `agent_starting` | `agent` | |
| `tool_calling` | `agent`, `tool`, `argsSummary` | |
| `token_budget_warning` | `agent`, `inputTokens`, `warnThreshold` | |
| `usage` | `agent`, `inputTokens`, `outputTokens`, `cachedInputTokens` | One model call's tokens, as the REPL's `usage`: `inputTokens` is the whole prompt, the cached part included. Lets a host hold a run to a budget inside one long turn. Since 1.53.0. |
| `agent_message` | `message` ([AgentMessage](#agentmessage)), `elapsedMs` | One completed turn. Messages with `agentName: "Orchestrator"` are routing corrections; most UIs hide them. |
| `route` | `from`, `to`, `gates[]`, `passed`, `failedGate`, `error`, `attempt`, `threshold` | A handoff the flow checked, after the turn that asked for it. `to` is `end` for the end of the flow. `gates` are the edge's gates as the team file names them. When `passed` is false, `failedGate` and `error` say what stopped it, the work goes back to `from`, and `attempt` of `threshold` counts the failures in a row before the run stops as stuck. Since 1.55.0. |
| `result` | `sessionId`, `task`, `config`, `succeeded`, `errorMessage`, `exitCode`, `turns`, `elapsedSeconds`, `inputTokens`, `outputTokens` | The last event. The process exits with `exitCode`. A run that fails before it starts sends only `result`, with `sessionId` null. |

Input is `approval_response` and `interrupt`; `user_input` isn't read. An interrupt (or `SIGINT`) cancels the session, which then sends `result` with `succeeded: false`. A cancelled session can be continued with `run --bridge --resume <id>`.

`--bridge` gates shell commands, file writes and other mutating tool actions with `approval_request`, the same way `fuseraft serve` does. It never pauses after each turn, so it can't be combined with `--hitl`.

### Prompts

| Event | Fields | Answer with |
|-------|--------|-------------|
| `approval_request` | `kind` plus fields per kind (below) | `approval_response` |
| `question` | `question`, `options[]`, `allowOther` | `question_response` |
| `team_run_request` | `team`, `task`, `resume`, `item` | `team_run_response` with `text`, the tool's result. `resume` (since 1.55.0) is the session id of an unfinished team run to continue, or null. `item` (since 1.55.0) is the work item the run is for, or null. Only sent by a bot's wake (`repl --bot`, with `FUSERAFT_BOT_RUN` set) when the bot calls `bot_run_team`; the wake that started the REPL answers it. Since 1.53.0. |

`approval_request` kinds:

| `kind` | Fields |
|--------|--------|
| `shell_command` | `command` |
| `tool_action` | `plugin`, `action`, `detail` |
| `file_write` | `plugin`, `action`, `path`, `oldContent`, `newContent`. Render it as a diff. |
| `route_approval` | `keyword`, `sourceAgent`, `targetAgent` (serve and run bridge: a flow edge with `Approve: true`; `keyword` is the route name) |

`shell_command`, `tool_action` and `file_write` from the REPL may also carry:

| Field | Meaning |
|-------|---------|
| `reason` | Why the approval policy (`repl.approvalPolicy`, `/hitl smart`) asked instead of letting the call through. Show it with the request. |
| `always` | What an "always" answer would cover ("commands using npm (saved for this directory)"). Offer "always" only when it's present. |
| `never` | What a "never" answer would cover. Offer "never" only when it's present. |
| `callId` | The `id` of the `tool_call` being approved, when the call came from the model (since 1.39.0). Null for a subagent's call or a slash command. |

Each is absent or null when it doesn't apply. To answer "always", send `{"type":"approval_response","approved":true,"answer":"always"}`; for "never", `"approved":false,"answer":"never"`. `approved` still decides whether the call runs: an `answer` that contradicts it is ignored, and a CLI too old to know `answer` reads only `approved`.

New kinds may be added. If a client doesn't recognize a kind, it should show the raw event and ask, or deny it. It must never auto-approve.

On stdio, `question` is only sent when the client spawned the CLI with `FUSERAFT_VSCODE_QUESTIONS=1`. Without that, the agent isn't offered the `ask_user` tool, so a client that can't answer questions never stalls on one.

### Daemon events (serve socket)

| Event | Fields | |
|-------|--------|---|
| `queued` | `sessionId`, `position` | Your task was accepted; `position` is how many are ahead of it. |
| `auto_dispatched` | `sessionId`, `objectiveId`, `task` | The daemon started a task on its own (`--auto-objective`). |
| `agent_starting` | `agent` | |
| `tool_calling` | `agent`, `tool`, `argsSummary` | |
| `token_budget_warning` | `agent`, `inputTokens`, `warnThreshold` | |
| `a2a_call` | `agent`, `sessionId` | An A2A caller started a call to a hosted agent (`--a2a`). |
| `task_resumed` | `sessionId`, `task` | The daemon restarted while this task ran, and is resuming it from its saved session. Its approvals, and its `result`, still go to the client that sent it. |
| `result` | `sessionId`, `task`, `succeeded`, `errorMessage`, `lastAgent`, `lastMessage` | Your task finished. |

Progress events are broadcast to every attached client. Approval prompts go only to the client that dispatched the task. With a client id, that client is every connection with the id: when a connection drops mid-approval, the daemon waits `--reconnect-grace` for the next one and asks it instead. A newer connection with the same id closes the older one. Client ids are scoped to the bearer token the connection authenticated with (see `--tokens-file`), so the same id under another token is another client. A daemon restart keeps clients' unfinished tasks and uncollected results, so a client reconnecting afterwards gets them in its `hello` as usual.

The daemon also exposes `dispatch_task`, `get_status` and `get_result` as MCP tools over HTTP, and can host an A2A endpoint. See [Serve](serve.md).
