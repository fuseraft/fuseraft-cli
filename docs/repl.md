---
title: "REPL"
description: "fuseraft repl (or just fuseraft with no subcommand) is a terminal chat session with a single model that can read and edit files, run shell commands, search your codebase, and use git — no config file…"
---

`fuseraft repl` (or just `fuseraft` with no subcommand) is a terminal chat session with a single model that can read and edit files, run shell commands, search your codebase, and use git — no config file required. It's the fastest way to get fuseraft doing real work; reach for [multi-agent orchestration](getting-started.md) (`fuseraft run`) once a task genuinely needs more than one agent working from a declarative plan.

This page is a guided walkthrough of what the REPL can do and how its pieces fit together. For the exhaustive flag-by-flag and command-by-command listing, see [CLI Reference — `fuseraft repl`](cli-reference.md#fuseraft-repl).

---

## Starting a session

```bash
fuseraft
# or, equivalently:
fuseraft repl
```

If `~/.fuseraft/settings.json` doesn't exist yet, a setup wizard asks for a provider URL and API key and lets you pick a model from the live results — see [Getting Started](getting-started.md#set-your-api-key). After that, every future launch starts chatting immediately.

```bash
fuseraft --model claude-sonnet-5-5      # override the model for this session
fuseraft --resume a87569bc              # continue a previous session
fuseraft --no-tools                     # plain chat, no filesystem/shell/git/search
```

Every session gets an 8-character session ID (shown in the startup header) and auto-saves after every turn — closing the terminal never loses work. See [Sessions](sessions.md#repl-sessions) for resuming, forking, and rewinding.

---

## The prompt

The REPL fills the terminal: the conversation scrolls above a prompt editor, and a status line at the bottom shows the model, the turn, how full the context is (green, then yellow as auto-compaction nears, red once it's past), the tokens the session has used (and how many of its input tokens came from the provider's cache), and whether HITL or safe mode is on. Replies stream in styled as Markdown, with highlighted code blocks; each tool call shows as a line of its own (`↳ shell_run dotnet test`) that counts up while it runs and turns ✓ or ✗ with how long it took, each changed file as `✎ src/app.cs +4 -1`, and the model's thinking dims under a `∴` while it lasts. Click a tool or thought line to read its output in full (it underlines under the mouse), however far back it is; Ctrl+O opens the latest of the last 100 tool outputs (each beside the arguments it was called with), approval diffs or thoughts, and ←/→ steps through the rest.

While a turn runs you can keep typing: a message joins the turn right after its current tool calls, and a `/command` waits for the turn to end, queued above the prompt. Approvals and questions appear in place of the prompt. Name files with `@` (`explain @src/parser.py`) to attach them to your message, read through the same tools and rules the model uses. `/copy` copies the last reply (`/copy code` a code block from it), `/theme` changes the colors, and `/dock top` moves the prompt to the top. `--plain` (or piped input or output) gives you the line-based REPL instead.

`/help` shows the dozen commands most chats need, grouped by what you want to do, and what the prompt's prefixes mean: `@file` attaches a file, `$skill` runs a skill, `!cmd` runs a shell command. `/help all` lists every command, `/help <topic>` one group (`chats`, `work`, `plans`, `agents`, `tools`, `safety`, `context`, `memory`, `output`, `shell`, `yours`) and `/help <command>` one command. A mistyped command (`/hlep`) or skill (`$comit`) suggests the one you meant.

The REPL also shows a one-line tip the first time a feature would have helped: `/diff` and `/undo` after the first turn that changes files, `/hitl smart` after several one-off approvals, `$name` when the model loads a skill you could run yourself, `/goal` after a long turn, and `fuseraft --resume` when a folder already has several chats. Each tip shows once; `fuseraft settings set repl.tips false` turns them off.

In the line-based REPL each message you send follows a marker:

```
1> your message here
```

The leading number is the turn count. When [safe mode](#the-safety-model) or [HITL](#the-safety-model) is active, the prompt grows a tag:

```
[hitl] 1> delete the build output and rerun the tests
```

After each response, a compact status line reports what happened:

```
  ── turn 1 · ~3,200 tok · 2 tools
```

Enter sends and Alt+Enter starts a new line (Ctrl+J works everywhere, and is the one to use on Windows); Ctrl+V pastes the clipboard; ↑/↓ walk your history, Tab completes slash commands, `$skills` and `@paths`, PgUp/PgDn scroll, Ctrl+F finds text in the conversation, Ctrl+R searches what you've sent, Alt+↑/↓ move between your messages, Ctrl+G opens the draft in `$EDITOR`, and Ctrl+O shows a tool's whole output. See the full key tables, for both the full-screen and the line-based REPL, in [CLI Reference — Input and line editing](cli-reference.md#fuseraft-repl).

---

## What the model can do

Unless `--no-tools` is passed, the model gets a curated core toolset by default:

| Plugin | What it's for |
|--------|----------------|
| FileSystem | Read, write, patch, list, search files |
| Shell | Run commands and scripts, manage environment variables |
| Search | Search file content, find symbols, find callers |
| Git | Status, diff, log, add, commit |
| Todo | A self-directed checklist the model uses to plan and track multi-step work |
| Subagent | `subagent_explore` / `subagent_locate` / `subagent_delegate` — the same tools behind [`/explore`, `/locate` and `/delegate`](#subagents-and-getting-unstuck), callable mid-turn; `subagent_explore_many` to run up to 4 read-only explorations at the same time (or as many as `subagent.maxParallelExplores` allows); plus `subagent_run` when you've defined [custom subagents](subagents.md) |
| Ask | `ask_user` — asks you a multiple-choice question when the model is blocked on a decision only you can make |
| Settings | `settings_list` / `settings_set` — reads and changes your `~/.fuseraft/settings.json`, or the project's `.fuseraft/settings.json`, when you ask ("give /explore 40 rounds and turn off the bell"). You approve every change, even with approvals off |
| Session | `repl_session_get_context_status` — how much of the context budget is used |
| Skills | `load_skill` / `run_skill_script`, when [skills](#skills) are installed |

Rarer or destructive operations (`delete_directory`, `git_push`, `shell_run_background`, ...) are opt-in via `--plugins Extended`, and `Documents` (read PDFs and Office files, write Word, Excel and PowerPoint files), `Http` and a few session-scoping plugins are opt-in the same way — kept out of the default set so every request's tool schema stays small. See [CLI Reference — Built-in tools](cli-reference.md#fuseraft-repl) for the full lists, or [Plugins](plugins.md) for what each tool actually does.

Run `/tools` at any time to see what's active right now.

### Work that isn't code: `--profile work`

`fuseraft repl --profile work` makes the chat an assistant for documents, spreadsheets, presentations, research and files, for people who may not write code. It plans with the to-do list in plain words, reads the files you give it (PDFs, scanned ones too, Office and LibreOffice files, saved emails with their attachments, CSVs, photos), and hands back real files: `write_docx` for reports and letters, `write_xlsx` for anything with numbers (totals as formulas, so they stay right when edited), `write_pptx` for slides. `Documents` and `Http` start on, `Git` starts off, and the same approvals and sandbox apply. A resumed chat keeps its profile. Added in v1.50.0.

When the model asks for several tools in one response, the read-only ones run at the same time: searches, git reads, `subagent_explore` / `subagent_locate`, `http_get`, and MCP tools their server marks read-only. File reads take turns with each other but overlap the rest. Anything that can change something (a write, a shell command, a commit, a tool fuseraft can't vouch for) waits for every call before it, and the calls after it wait for it, so the model's order still holds. Approval prompts are asked one at a time, and shell commands from explorations running side by side never overlap.

---

## The safety model

Everything in this section is about controlling what the **model** can do on its own, unsupervised. Three independent layers, on by default:

**Sandboxing** — FileSystem, Shell, and Git are confined to the directory you launched from. A path outside it is rejected before anything else runs.

**HITL (human-in-the-loop)** — every shell command, every FileSystem write/delete, every Git write, write-ish HTTP calls, and every MCP tool its server doesn't mark read-only pause for a y/N approval:

```
[hitl] 2> delete the build artifacts and rerun the tests
⏸ Shell command requested:
  rm -rf dist/ && npm test
Allow? (y/N):  n
Command blocked.
```

Answer `a` (always) to stop being asked about that kind of action: commands using the same programs (saved for the directory, except interpreters such as `python3` or `bash`, which last the session), file writes in the workspace for this session, or a Git, Http or MCP tool. Answer `v` (never) to block that kind of action without being asked again, even with HITL off. `/approvals` lists both and `/approvals clear` forgets them; see [CLI Reference — "Always" answers](cli-reference.md#always-answers) and ["Never" answers](cli-reference.md#never-answers).

Toggle it with `/hitl on` / `/hitl off`, or run `/hitl auto` to stop being asked about commands that are provably read-only (`ls`, `git status`, `grep`, … — see [Read-only auto-approval](cli-reference.md#read-only-auto-approval-hitl-auto)). `/hitl smart`, or `/hitl policy <rule>` with a rule in your own words, has a small model let through the calls the rule allows and ask about the rest, with its reason (see [Approval policy](cli-reference.md#approval-policy-hitl-smart-hitl-policy)). Or skip it for the whole session with `--yolo` (which also drops the sandbox — full unattended access, for trusted use only), or make that the default for every session with `fuseraft settings set repl.yolo true`.

Working across more than one project tree in a session? `--include <dir>` (repeatable) adds more allowed roots alongside the launch directory — shown in the banner as `Included:`. A path outside every allowed root isn't always a hard stop either: for the FileSystem read/write tools, a denied path offers a HITL prompt to grant it on the spot, and the grant covers the rest of the session. See [CLI Reference](cli-reference.md#fuseraft-repl) and [Security — Multi-root sessions](security.md#multi-root-sessions) for the full picture.

**Capability restriction** — `/safe-mode on` blocks Shell/Git/Http outright, and every MCP tool its server doesn't mark read-only; `/tools restrict <plugin> <tag…>` is finer-grained (e.g. `/tools restrict Git read` removes `git_commit`/`git_push` from the model's tool schema entirely, while leaving `git_status`/`git_diff` available). Both also bind [subagents](subagents.md#safety): a delegated agent cannot use a tool the session has closed off.

None of this touches read-only tools (`read_file`, `git_status`, `http_get`, ...) — approval gates are for actions with side effects. See [CLI Reference — Shell/FileSystem/Git/Http write approval](cli-reference.md#fuseraft-repl) for prompts, defaults, and how restriction reaches across the `Extended` tool bucket.

---

## Instruction files

A chat starts with two kinds of standing instructions:

- **Yours**, for every project: `~/.fuseraft/AGENTS.md`, and the `instructions.text` setting (`fuseraft settings set instructions.text "Use British spelling."`, or ask the chat to set it). *Added in v1.52.0.*
- **The project's**: the `AGENTS.md` in the folder you start in. *Added in v1.52.0:* inside a git repository, the one in each folder from the repository's root down to that folder is read too, root first, so starting in `src/api` gets the root's rules and then the API's.

Two settings change what's read, from the next chat:

- `instructions.fileNames` sets the names to look for in each folder, first found wins: `AGENTS.md,CLAUDE.md` reads a `CLAUDE.md` where there's no `AGENTS.md`. Names must be `.md` files inside each folder (`.github/copilot-instructions.md` works), so a setting can't send `.env` or a file outside the project to the model.
- `instructions.maxBytes` caps the project files in all. Past it they're cut at a line, and the chat is told so. Unset reads them whole.

The instructions are read once when the chat starts and kept as they are, so the provider can cache them. An edit made mid-chat applies the next time fuseraft starts (`/clear` keeps the instructions the chat started with).

## Reviewing changes

*Added in v1.54.0.* `/diff` shows what you've changed since the last commit, new files included, without a model call. `/review` hands the change to a subagent that can read the code and run read-only commands but can't edit anything, and lists what it finds, most severe first, each with `path:line`:

```
1> /review
Reviewing uncommitted changes…
1. [high] calc.py:5 — average subtracts 1 from the mean: average([2, 4]) is 2, not 3. Return total / len(values).
2. [medium] calc.py:5 — average([]) raises ZeroDivisionError. Reject an empty input first.

Your next message includes these findings, so you can ask to fix any of them.
2> fix both
```

- With no target it reviews the uncommitted changes, or, when there are none, the branch against the default branch (`origin/HEAD`, else `main` or `master`). `--staged`, `--base <ref>` and `--commit <sha>` pick a target; other words say what to focus on (`/review --base main the retry logic`).
- Put your team's review rules in `.fuseraft/review.md` in the project, or yours in `~/.fuseraft/review.md`; both are added to every review.
- In CI: `fuseraft exec -o json "/review --base main"` prints the review as the summary's `reply`.

## Custom commands

*Added in v1.54.0.* A custom command is a prompt you save once and send with `/name`. Each is a markdown file: the file name is the command, the body is the prompt.

| Folder | Scope |
|--------|-------|
| `.fuseraft/commands/` or `.agents/commands/` in the project | project: shared with everyone who clones it |
| `~/.fuseraft/commands/` or `~/.agents/commands/` | user: yours, in every project |

```markdown
---
description: Fix a GitHub issue
argument-hint: <number>
---
Read issue #$1 with `gh issue view $1`, find the cause, fix it, and add a test that fails without the fix.
```

Saved as `.fuseraft/commands/fix-issue.md`, `/fix-issue 123` sends that prompt with `123` in place of `$1`.

- **`$ARGUMENTS`** is everything after the command; **`$1`** to **`$9`** are its words one at a time, with quotes grouping words (`/compare "old api" new` makes `$1` `old api`). A prompt with neither gets the arguments added at the end, as `ARGUMENTS: …`.
- **`description`** shows in `/help` and in completion; without one, the body's first line is used. **`argument-hint`** shows after the name.
- A project command wins over a user one with the same name. A built-in command always wins, and a file named like one (`clear.md`) is reported in `/help` and ignored.
- Files are read again each time a command runs, so a new or edited one works without restarting.
- A command is only a prompt: it can't change tools, approvals or the model, so a project's commands are safe to use from a repository you cloned. Fields it doesn't use, such as another tool's `allowed-tools`, are reported and ignored.

Commands also work in [`fuseraft exec`](cli-reference.md#fuseraft-exec): `fuseraft exec "/fix-issue 123"`.

## Hooks

*Added in v1.52.0.* Hooks are your own programs, run by the REPL at set moments: before and after a tool call, when a turn ends, when it asks you to approve something, and (*added in v1.54.0*) when you send a message, when a chat starts and ends, before compaction, and when a subagent finishes. Use them to enforce a rule the model can't argue with, run a formatter after every edit, or get a desktop notification when a long turn finishes. They're set only by editing `~/.fuseraft/settings.json`:

```json
"hooks": {
  "preToolUse":  [{ "match": "shell_run|write_file", "command": ["/home/me/bin/guard.sh"] }],
  "postToolUse": [{ "match": "write_file|patch_file", "command": ["/home/me/bin/format.sh"], "timeoutSeconds": 30 }],
  "turnEnd":     [{ "command": ["notify-send-fuseraft"] }],
  "approvalRequested": [{ "command": ["/home/me/bin/ping-phone.sh"] }]
}
```

- **`command`** is the program and its arguments, run directly (not through a shell) in the folder fuseraft started in. The event is JSON on its standard input, and `FUSERAFT_SESSION_ID` is set.
- **`match`** picks tools by name, as a case-insensitive glob with `|` between alternatives (`shell_*`, `write_file|patch_file`). Leave it out to match every tool. It applies to the two tool events; the others ignore it.
- **`timeoutSeconds`** (default 10, at most 600) stops a hook that runs too long.

| Event | Payload | What its exit code does |
|-------|---------|-------------------------|
| `preToolUse` | `type: "pre-tool-use"`, `session-id`, `cwd`, `tool`, `arguments` | `2` blocks the call; what it wrote to stderr goes to the model as the reason. Anything else lets the call run. |
| `postToolUse` | the same, `type: "post-tool-use"`, plus `result` (up to 20,000 characters) | `2` adds its stderr to the result the model sees, e.g. "formatted 2 files". |
| `turnEnd` | Codex's notify payload: `type: "agent-turn-complete"`, `thread-id`, `turn-id`, `cwd`, `input-messages`, `last-assistant-message`. Also passed as the last argument, so a Codex `notify` script works as it is. | None: it runs in the background. |
| `approvalRequested` | `type: "approval-requested"`, `thread-id`, `cwd`, `kind` (`shell`, `file`, `tool` or `question`), `summary` | None: it runs in the background while you're asked. |
| `userPromptSubmit` | `type: "user-prompt-submit"`, `session-id`, `cwd`, `prompt` | `2` blocks the message, and its stderr tells you why (under `fuseraft exec` the run fails). On `0`, what it printed is added to the message as context, e.g. the branch or a ticket's text. Runs for typed messages, `/commands` that send a prompt and `$skills`, not for a `/goal`'s own turns. *Added in v1.54.0.* |
| `sessionStart` | `type: "session-start"`, `session-id`, `cwd`, `source` (`startup`, `resume` or `clear`) | On `0`, what it printed is added to the chat's next message. *Added in v1.54.0.* |
| `sessionEnd` | `type: "session-end"`, `session-id`, `cwd`, `turns` | None, but the REPL waits for it (up to its timeout) before exiting. *Added in v1.54.0.* |
| `preCompact` | `type: "pre-compact"`, `session-id`, `cwd`, `trigger` (`manual` for `/compact`, else `auto`) | On `0`, what it printed is added to what the summary must keep. Save the transcript here before it's summarized. *Added in v1.54.0.* |
| `subagentStop` | `type: "subagent-stop"`, `session-id`, `cwd`, `agent` (the subagent tool, or the `/explore`, `/locate`, `/delegate` command or `/agent` name), `task`, `report` (up to 20,000 characters) | None: it runs in the background. *Added in v1.54.0.* |

What hooks print is added inside `<hook-context>` tags at the end of the message, so it never changes what was sent earlier in the chat.

A hook that fails (it won't start, exits with something other than 0 or 2, or times out) is reported in the chat, and the call goes ahead. A broken hook can't stop every tool, but it also means a guard that must never fail open should exit 2 when in doubt. Tool hooks also run for the tools of `/explore`, `/locate` and `/delegate` subagents. `turnEnd` runs after each chat turn, including each turn of a `/goal`, but not after a slash command such as `/delegate`.

Hooks run whatever you put there, every time, so only you can set them: the chat's settings tool doesn't take them, and a project's `.fuseraft/settings.json` can't hold them. When any are set, the REPL says so when it starts ("Hooks from your settings: 1 preToolUse, 1 turnEnd"), so a hook you didn't add can't go unnoticed. They apply in the REPL (terminal, VS Code, bots), not to `fuseraft run` teams.

## Worktrees and background tasks

*Added in v1.54.0.* `fuseraft --worktree [name]` (or `fuseraft exec --worktree …`) starts the chat in a git worktree of the repository, on its own branch `fuseraft/<name>`, so its edits stay apart from your checkout and from other chats. Without a name, each run gets a new one. Worktrees live in `~/.fuseraft/worktrees/<project>/`, not in the project, so your searches don't find a second copy of every file. When the chat ends, a worktree where nothing changed is removed. One with changes or commits is kept, and you're told how to merge it (`git merge fuseraft/<name>`) or drop it. Run `fuseraft --worktree <name>` again to keep working in it.

To hand off a task and keep chatting:

```
1> /delegate --background add retries to the HTTP client, with tests
Background task 1 started on branch fuseraft/task-a1b2c3d4-1 (file edits allowed, commands denied).
2> …
● Background task 1 finished: add retries to the HTTP client, with tests. /tasks 1 shows what it did; /apply 1 brings its changes here.
```

- The task runs as `fuseraft exec` in its own worktree, with the chat's model. `--approve edits` (the default) lets it edit files but not run commands; `--approve all` also runs commands, inside its worktree; `--approve read-only` only reads. See [`fuseraft exec`](cli-reference.md#fuseraft-exec).
- `/tasks` lists the tasks, and `/tasks <id>` shows one's reply and changed files. `/tasks drop <id>` stops one and throws away its worktree.
- `/apply <id>` puts a finished task's changes in your working tree, staged but not committed, so you review them with `/diff` before committing. Then its worktree is removed. If they don't apply cleanly, the worktree is kept and its branch can be merged by hand.
- Tasks still running when the chat ends are stopped, and their worktrees are kept.

## Output styles

*Added in v1.54.0.* An output style changes how the model writes its replies, not what it can do. `/style` lists them and `/style <name>` switches the current chat; `fuseraft settings set repl.outputStyle <name>` sets the one new chats start with.

| Style | Replies |
|---|---|
| `default` | fuseraft's usual replies |
| `concise` | the result first, no preamble or recap |
| `explanatory` | adds a short "Why:" note on its choices and the trade-offs, tied to your code |
| `learning` | does the routine parts and leaves one or two small, meaningful pieces as `TODO(human)` for you to write, then reviews them |

Add your own as a markdown file in `~/.fuseraft/styles/<name>.md`, or in a project's `.fuseraft/styles/` to share it with the team. The body is the instruction, and `description` in the frontmatter is what `/style` shows:

```markdown
---
description: Answers for a reviewer skimming on a phone
---
Lead with a one-line verdict. Then at most five bullets, each under 15 words. No code blocks over 10 lines.
```

A built-in style's name can't be taken by a file. Switching styles changes the system prompt, so the next request misses the provider's prompt cache once.

## Keys and vim mode

*Added in v1.54.0.* The full-screen prompt's keys can be rebound in `~/.fuseraft/keybindings.json`. Each action takes a key or a list; actions you leave out keep their defaults:

```json
{
  // Enter makes a new line; Ctrl+S sends.
  "submit": "ctrl+s",
  "newline": ["enter", "ctrl+j"]
}
```

| Action | Default keys |
|---|---|
| `submit` | `enter` |
| `newline` | `shift+enter`, `alt+enter`, `ctrl+alt+m`, `ctrl+enter`, `ctrl+j` |
| `clearLine` | `ctrl+u` |
| `historyPrevious`, `historyNext` | `up`, `down` (at the first or last line) |
| `acceptSuggestion` | `tab`, `enter` (while completions are shown) |

Keys are `ctrl`, `alt` and `shift` joined with `+` to a letter, a digit, `f1`–`f12` or a named key (`enter`, `tab`, `esc`, `space`, `backspace`, `delete`, `up`, `down`, `left`, `right`, `home`, `end`, `pageup`, `pagedown`). A bad entry keeps that action's default and is reported when the REPL starts. Session keys (Ctrl+C, Ctrl+O, Ctrl+R, Ctrl+F, Ctrl+G) aren't rebindable.

For vim's modes, `fuseraft settings set repl.editorMode vim`. The prompt starts in insert mode; Esc goes to normal mode (Esc still hides completions first) and the `›` before the prompt turns to `N`. Normal mode has the motions `h l j k w b e 0 ^ $ gg G`, the operators `d c y` with a motion or doubled (`dd`, `cw`, `y$`), `diw`/`ciw`, `x X D C s S r p P u`, counts (`3w`, `2dd`), and `i a I A o O` to insert. Enter sends from either mode, and `k`/`j` past the first or last line walk your history. It's the full-screen prompt only: the line-based REPL keeps its keys.

## Your own status line

*Added in v1.54.0.* The full-screen REPL's bottom line shows the model, the turn, how full the context is, tokens, cost and modes. To show your own line instead, point `repl.statusLine` at a command; its words are comma-separated:

```bash
fuseraft settings set repl.statusLine 'sh,-c,~/bin/fuseraft-status.sh'
```

Before each prompt the command reads the status as JSON on stdin and prints the line to show:

```json
{"model":"claude-opus-5-5","turn":3,"context":0.42,"level":"clear","modes":["plan"],"inputTokens":1000,"outputTokens":200,"cachedInputTokens":800,"costUsd":0.0123,"cwd":"/work/app","sessionId":"a1b2c3d4"}
```

```sh
#!/bin/sh
# ~/bin/fuseraft-status.sh: model, branch and cost
jq -r '"\(.model) · \(.context * 100 | floor)% · $\(.costUsd // 0)"' | tr -d '\n'
printf ' · %s' "$(git branch --show-current 2>/dev/null)"
```

The first line it prints is shown; colors (ANSI SGR codes) are kept and other control sequences are dropped. The built-in line shows until the command answers. If the command exits non-zero, prints nothing or takes over two seconds, the built-in line stays. The VS Code panel gets the line as the status event's `custom` field. `fuseraft settings set repl.statusLine ""` goes back to the built-in line. It's a global setting only: a project's settings can't set it.

## Project settings

A project can carry settings for everyone who works on it, in `.fuseraft/settings.json` in the directory fuseraft runs in. It uses the same keys as `~/.fuseraft/settings.json`, but takes only these (in your home directory the two are the same file, so there it's read only as your global settings, and `settings set --project` refuses):

| Key | What it does | Needs your approval |
|-----|--------------|---------------------|
| `provider.headers.<name>` | Adds a header to model requests to your `provider.endpoint` (see [Custom request headers](models.md#custom-request-headers)) | Yes |
| `provider.modelId` | The model chats here use, on your provider and with your key | Yes |
| `repl.safeMode` | `true` starts every chat here in `/safe-mode` | No |
| `repl.sandbox` | `container` runs shell commands in a [container](shell-container.md) | No |
| `repl.disabledTools` | Tools or tool categories chats here start with off | No |
| `repl.maxTurnInputTokens` | A lower cap on the uncached input tokens one turn may spend; it never raises yours | No |
| `repl.approvalPolicy` | The [approval policy](cli-reference.md#approval-policy-hitl-smart-hitl-policy) for chats here, e.g. `writes under ./out are fine`. `off` (every call asks) applies at once | Yes, except `off` |
| `repl.plugins` | Optional plugins chats here start with on (`Extended`, `Http`, `Scratchpad`) | Yes |
| `subagent.model` | The model for `/explore`, `/locate` and `/delegate`, on your subagent provider | Yes |
| `memory.model` | The model for saving memories, titling chats and judging calls against the approval policy | Yes |
| `mcpServers` | [MCP servers](mcp.md) chats here connect to, after yours (see below) | Yes |
| `security.fileSystemDeny` | Globs the file, search and Git tools may never touch, such as `secrets/**` (see [deny rules](security.md#filesystem-permissions-read--write--deny-globs)) | No |
| `security.shellDeny` | Text a shell command may not contain, such as `terraform apply` | No |
| `security.denyCredentialFiles` | `false` lets chats here read [credential files](security.md#credential-files) such as SSH keys; `.env` stays blocked | Yes |

```bash
fuseraft settings set --project provider.modelId claude-haiku-5-5
fuseraft settings set --project repl.disabledTools "Shell,git_push"
fuseraft settings set --project repl.safeMode ""     # remove a setting
```

```json
{
  "provider": { "modelId": "claude-haiku-5-5" },
  "repl": { "disabledTools": ["Shell", "git_push"] }
}
```

**Settings that cost money, send data somewhere or lift a protection wait for your approval.** The file arrives with a clone, so headers, models, plugins, an approval policy and `security.denyCredentialFiles` are used only once you've seen them:

```bash
fuseraft settings trust            # shows what the file sets, and asks
fuseraft settings trust --yes      # approves without asking, e.g. in a script
fuseraft settings trust --revoke   # stops using them
```

`fuseraft repl` at a terminal asks the same question when it starts in a project whose settings you haven't approved. Elsewhere (VS Code, fuseraft-web, `fuseraft run`, a bot's wake), they're left out, with a warning saying to run `fuseraft settings trust`.

An approval is for exactly the settings that need it. If they change (a pull switches the model, or adds a header), they stop being used until you approve the file again, the same rule as [enabling a bot](bots.md#enabling-a-bot). They're used wherever the same settings turn up, such as another clone of the project or a bot's worktree. Your own `fuseraft settings set --project` keeps a file you'd approved (or one that needed no approval) approved. Approvals are kept in `~/.fuseraft/trusted-settings.json`, and a bot can't write that file, the global config or a bot file.

**MCP servers** use the same fields as in a [team file](mcp.md#mcpserverconfig-fields), and you add them by editing the file:

```json
{
  "mcpServers": [
    { "name": "docs", "command": "npx", "args": ["-y", "@acme/docs-mcp"] },
    { "name": "tickets", "transport": "http", "url": "https://mcp.acme.example/mcp" }
  ]
}
```

A server runs its command on your machine, as you, so the approval prompt shows each one's full command line or URL, with its environment, headers and working directory, and any change to them needs a new approval. Values are literal: `${VAR}` and `oauth.clientSecret` are refused, so a server that needs a secret belongs in your own config (`/mcp add`). A project server doesn't replace one of yours or the launcher's with the same name. `/mcp` marks it "from this project", and `/mcp remove` disconnects it for the chat; it's back next time unless you take it out of the file or run `fuseraft settings trust --revoke`.

**Settings that only restrict always apply.** A project can turn safe mode on, ask for the container sandbox, turn tools off, add deny rules, lower the turn's token cap and turn the approval policy off, but never the reverse: `repl.safeMode: false` and `repl.sandbox: path` are refused. They hold even with `repl.yolo` saved. Only what you choose yourself overrides them: `--yolo` for this run skips the project's safe mode, `--sandbox path` its container, and `/tools enable` turns a tool back on for the chat. `/tools save` doesn't copy the project's disabled tools or plugins into your global defaults, and `/tools reset` keeps them as the project set them. A bot ignores a project's approval policy, as it does yours.

**What never comes from a project:** your keys, endpoint and provider, how the REPL looks, `repl.yolo`, and turning approvals off. The file holds literal values only (`${VAR}` is refused, so a cloned project can't make fuseraft read your environment), and anything else in it is reported and ignored.

What wins, from strongest: flags for this run (`--model`, `--sandbox`, `--yolo`, and a bot's own `model`), then the project's settings, then your global config. `fuseraft settings show` lists the project's settings in their own section, and whether they're approved. Team files run with `fuseraft run` name their own models, tools and `security:`, so only a project's headers apply there. A project's team file also adds its `security:` deny rules and shell policy to chats, but its `denyCredentialFiles: false` doesn't apply to them.

---

## Running commands yourself: the `!` shell escape

The safety model above exists to gate what the *model* does unsupervised. It doesn't apply to you — prefix any line with `!` to run a real shell command directly, without leaving the REPL for another terminal:

```
1> !git status
On branch main
nothing to commit, working tree clean

1> !npm test
...(live output, streams as it runs)...
```

In the full-screen REPL the command's output is written into the conversation, and the command gets no input, so run interactive programs (`less`, `vim`, `ssh`, an installer prompt) from `fuseraft --plain`. There the child process inherits your terminal's stdio directly (no buffering, no redirection), so they work exactly as they would in a real terminal. Either way, Ctrl+C interrupts just that command without ending the session.

```
1> !cd src            # tracks a working directory that persists across ! commands
1> !pwd
/repo/src
1> !cd -              # back to the previous directory
1> !!                 # repeat the last ! command
```

Deliberately **not** sandboxed and **not** gated by `/hitl` — you typed it, not the model — and the command and its output are never added to conversation history, so the model never sees it. It's meant to feel like a second terminal, not a tool call. See [CLI Reference — Shell](cli-reference.md#fuseraft-repl) for the full command table.

---

## Skills

If [skills](skills.md) are installed, invoke one directly with `$<skill-name>`:

```
1> $commit
1> $review check @src/app.py --strict
```

Whatever follows the name goes to the model after the skill's instructions, and `@` mentions in it attach files and images as in any message. Tab-completes after typing `$`. The model can also load skills itself via the `load_skill` tool without you naming one — `$skill` is just the fast path when you already know which one you want.

---

## Deliberate multi-step work: `/plan` and `/execute`

`/plan <task>` asks the model to produce a structured plan — no tool calls yet — that you can review before anything runs. `/execute` then drives each step as its own turn, verifying postconditions (the expected tool was called, an expected file exists) and halting on failure instead of plowing ahead:

```
1> /plan create a Hello World C# console app in ./hello
  Plan (3 steps). Review, then run /execute.
  1. Create the project directory      tool: CreateDirectory
  2. Write Program.cs                  tool: WriteFile
  3. Write hello.csproj                tool: WriteFile

2> /execute
  ✓ Step 1 complete.  2 steps remaining.
  ...
```

When a step halts, `/resume` retries it as-is; `/recover` retries it with a context block telling the model what was expected versus what actually happened, so it can self-correct. See [CLI Reference — Plan / execute workflow](cli-reference.md#fuseraft-repl) for the full walkthrough, including recovery examples.

---

## Subagents and getting unstuck

`/explore <query>` and `/locate <symbol>` hand a read-only investigation off to an isolated subagent and return a prose summary or a `path:line` result — useful when you want an answer without polluting the main conversation with a long tool-call chain. `/delegate <task>` does the same for a self-contained subtask that needs to actually make changes (files, shell, git).

Need a specialist — a reviewer, a test writer, a docs agent — with its own instructions, tools and even model? Define it as a Markdown file in `.fuseraft/agents/` and the model can call it (or you can, with `/agent <name> <task>`). See [Subagents](subagents.md).

When a session has stalled (repeating a mistake, stuck in a loop, drifted off-task), say what's going wrong in your next message: the model sees every tool call and result, so "you've run the same failing test three times; read the error first" is usually enough. `/rewind` drops the turns that went wrong, and `/retry` runs the last one again.

### Working until it's really done: `/goal`

Ask for something with several parts and a turn can end with the agent confidently saying "done" while a part is missing. `/goal` adds an independent check:

```
1> /goal make every test in tests/ pass and add a Usage section to the README
```

The agent works on it as an ordinary turn. When it stops, a **second, tool-less model call** — which sees only the transcript, never the agent's own system prompt — audits it against the objective. It looks for evidence in what the tools actually returned (file contents, command output, test results); an agent merely *saying* "tests pass" does not count. If something is unverified, the agent is re-prompted with exactly what is missing, and the cycle repeats.

It ends in one of seven ways:

| Outcome | Meaning |
|---------|---------|
| `✓ complete` | The audit found every requirement provably met. |
| `? paused` | The agent needs something only you can give (a decision, a credential, an approval you denied). Control returns to you instead of guessing; your next message continues the goal. |
| `⚠ not verified` | The audit budget ran out (default 5, `--max N` up to 50). |
| `⚠ stalled` | The same work was reported missing three audits running — the agent is stuck, not progressing. |
| `⚠ interrupted` | You pressed Ctrl+C. |
| `⚠ audit could not run` | The provider failed during the audit. It never assumes success on a failed check. |
| `⚠ token budget` | The goal's turns used `goal.maxTokenBudget` input and output tokens. It's checked after each turn, before the next audit. |

*Added in v1.52.0:* three settings change the defaults. `goal.maxIterations` is the audit budget when you don't pass `--max`. `goal.maxTokenBudget` stops a goal once its turns have used that many tokens. `goal.judgeModel` audits on another model, such as a cheaper one, instead of the chat's. The audit only reads the transcript, so it doesn't need the strongest model.

**Answering a paused goal.** When a goal pauses, just reply — no `/goal` needed. Your next plain message is the answer: it continues the same goal (same budget) and is audited like any other turn. The agent is free to push back. If your answer doesn't settle the question, it asks again, the audit reads that as paused, and control comes back to you. To leave a paused goal alone and do something else, run `/goal drop` first; otherwise the next message is treated as the answer. (`/image` and other slash commands don't count as an answer. `/goal resume` continues a paused goal without a reply, for when you fixed the blocker yourself.)

Everything except `complete` can be picked up with `/goal resume` (a fresh budget of the same size, same objective; `/goal resume --max N` changes the size). The last goal is saved with the session, so it survives a restart: after `fuseraft repl --resume <id>` or `/switch`, an unfinished goal is announced and `/goal resume` picks it up. A goal that was still running when the process died comes back as `interrupted`. `/goal drop` forgets the last goal, so a later message is an ordinary turn. `--max 8` sets the budget: `/goal --max 8 <objective>`. HITL, the sandbox and safe mode apply to every turn exactly as usual, and Ctrl+C stops the loop. Each audit is recorded as a `goal_audit` event.

Each round is a full agent turn plus one audit call, so a goal costs more than a single message — that is what it is for.

### Images

Attach a screenshot, diagram or photo to a message with `/image`, or mention it inline:

```
1> /image screenshot.png why is the Retry button misaligned?
  attached: screenshot.png (image/png, 240 KB)

2> compare @before.png with @"after v2.png" and list what changed
```

`/image <path>… [message]` attaches every leading path that names an image and sends the rest as the message (quote a path that contains spaces; with no message it asks the model to describe the image). An `@path` inside an ordinary message attaches the file **if it exists and is an image** — `@someone` or `@missing.png` are left alone as plain text. PNG, JPEG, GIF and WebP are supported; the file's *contents*, not its extension, decide (a text file renamed `.png` is refused with a reason). Up to 8 images per message, 20 MB each — providers cap lower (Anthropic: 5 MB), and a rejected message says so and suggests `/model`.

You need a **vision-capable model**. If the provider refuses a message with an image, the image is dropped from history (so it is not resent every turn) and you get a hint rather than a bare `400`.

Images are kept in context sparingly: only the **4 most recent** stay attached; older ones become a one-line text placeholder (`[image omitted from context: shot.png, image/png, 240 KB]`) so a long session does not resend — and pay for — every screenshot it ever saw. Each attached image counts as roughly 1,600 tokens toward the context budget. `/retry` resends the image with the message.

Images survive `--resume`: session files store a short reference and keep the bytes once, content-addressed, in `~/.fuseraft/repl-sessions/images/`. The event log records only *how many* images a turn carried — never their bytes. In the VS Code panel, paste a screenshot straight into the message box, or attach an image file with the paperclip.

### Loop and failure guards

A turn has no fixed cap on tool-call rounds — a long run of *successful* calls is fine — so the REPL watches for a turn that is going nowhere instead. Each guard first nudges the model inside the tool result it is about to read, then stops the turn if it carries on. Progress made so far is always kept; send a follow-up to try a different approach.

| Pattern | Nudge | Turn stops |
|---------|-------|-----------|
| The **same call** (same tool, same arguments) repeated back to back | on the 3rd | on the 5th |
| Two calls **alternating** — `read a` / `run tests` / `read a` / `run tests` … — with nothing changing in between | after 6 calls | after 10 calls |
| Consecutive tool **failures** (an `[ERROR]`, `[DENIED]`, non-zero exit, or thrown error) | on the 2nd | on the 3rd |

Any call with different arguments — a different `patch_file` body, a different path — breaks a repeat or alternation, so a genuine edit-and-verify cycle never trips them, and a single success resets the failure count. Each nudge fires once per streak. In `fuseraft run`, orchestration agents get the same repeat and alternation checks and record them as `tool_loop_warning` events (`kind`: `soft` or `hard`; `pattern`: `identical` or `alternating`).

---

## A second opinion: adversarial mode

`/adversarial on` adds a critic agent that reviews every `/execute` step and every free-form response, checking that claims are grounded in actual tool output rather than fabricated. A rejected `/execute` step halts like a postcondition failure would; a rejected free-form response gets one automatic correction turn. It costs an extra LLM call per turn, so it's off by default.

---

## Memory

The REPL keeps a persistent memory store, scoped to the working directory it was created in. At session start, the memories saved for this directory are injected into the system prompt (up to an 8,000-character budget, highest-priority types first: `feedback`, `project`, `user`, `reference`). Saving new ones is up to you: run `/memory save`, or turn on `memory.autoSave` to have the model extract them when the session ends.

```
1> /memory
  [user_role] (user): Senior engineer working on fuseraft-cli
  [feedback_terse] (feedback): Prefers concise responses without trailing summaries

1> /memory save     # capture facts now, without waiting for exit
```

See [CLI Reference — Memory commands](cli-reference.md#fuseraft-repl) for scoping rules and file locations.

---

## Managing context

`/context` shows how full the context is against the model's budget and how close auto-compaction is, what's in it, its largest tool results, and how well the prompt cache is doing. When something is worth doing it says so, with the command: a large result nothing uses any more to drop, a file that keeps being re-read to pin (see [The /context view](context-management.md#the-context-view)). `/context pin <path>` keeps a file's tool results from being trimmed (compaction can still summarize them), and `/context drop <path>` takes them out of what the model sees (see [Adaptive context policy](context-management.md#adaptive-context-policy)). `/compact` summarizes everything older than a recent verbatim tail into a handoff document and resets history on top of it — the same thing fires automatically once usage crosses 75% of budget (tunable with `repl.autoCompactThreshold`), so a long session doesn't need to be babysat. Facts the model stated without a backing tool call are tombstoned as `[UNVERIFIED ASSUMPTION: ...]` during compaction rather than carried forward as established truth. See [CLI Reference — Compacting a session](cli-reference.md#fuseraft-repl) for the full mechanics.

---

## Sessions: resuming, forking, rewinding, undo

Every session auto-saves and can be resumed with `--resume <id>` or picked up mid-conversation with `/switch`. Resuming re-displays the last few turns so you can see where you left off (`/replay [n|all]` shows more, and `repl.resumeReplayTurns` sets the default; the VS Code panel shows them as ordinary chat messages). `/fork` branches the conversation off to a new session ID without disturbing the original — handy for trying two approaches from the same starting point. `/rewind` truncates conversation history to an earlier turn; `/undo` is its filesystem counterpart, reverting whatever files the most recent turn wrote, patched, moved, or deleted.

This is covered in full in [Sessions — REPL sessions](sessions.md#repl-sessions), including the session file format and how forking/rewinding interact.

---

## Connecting MCP servers

`/mcp add` walks through connecting a stdio or HTTP MCP server interactively; its tools become available to the model on the next turn and the connection persists across future sessions unless you pass `--session-only`. See [MCP Integration](mcp.md).

---

## VS Code

The [Fuseraft VS Code extension](https://github.com/fuseraft/fuseraft-vscode) hosts the same REPL in a chat panel over a JSON bridge protocol — same commands, same safety model, streamed into the editor instead of a terminal. It draws a turn the way the full-screen REPL does: thinking that folds into one line, a line per tool call that counts up while it runs and turns ✓ or ✗ with how long it took (click it for the arguments and output, or press Ctrl+O for the viewer), a subagent's calls nested under it, and `✎ path +added -removed` for each changed file, with the same status line underneath. You can type while a turn runs: a message or `/command` waits for the work to end as a chip above the prompt, whose send arrow (or Ctrl+Enter) hands a message to the model at its next call without stopping it, and whose pencil takes it back. `@` suggests paths, ↑/↓ and Ctrl+R recall what you've sent, Alt+↑/↓ jump between your messages, a long paste folds into `[pasted #1 · 40 lines]`, Ctrl+G opens the draft in an editor tab, Ctrl+F finds text in the conversation, `!` commands stream their output into the panel, and `/copy` puts the reply on the VS Code clipboard. `/theme` and `/dock` don't apply there: the panel follows your VS Code theme.

---

## See also

- [CLI Reference — `fuseraft repl`](cli-reference.md#fuseraft-repl) — every flag, slash command, and prompt example
- [Serve (Daemon Mode)](serve.md) — a resident, dispatchable alternative when a task shouldn't wait for you to launch a session
- [Getting Started](getting-started.md) — installation and first-time setup
- [Sessions](sessions.md) — resuming, forking, rewinding, session file format
- [Skills](skills.md) — installing and writing skill packages
- [Security & Sandbox](security.md) — API key storage, sandbox details
- [MCP Integration](mcp.md) — connecting external tool servers
