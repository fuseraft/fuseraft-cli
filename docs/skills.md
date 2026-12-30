---
title: "Skills"
description: "Skills give agents specialized knowledge and step-by-step procedures for specific types of tasks, following the Agent Skills specification. At session start fuseraft scans your skill directories…"
---

Skills give agents specialized knowledge and step-by-step procedures for specific types of tasks, following the [Agent Skills specification](https://agentskills.io/specification). At session start fuseraft scans your skill directories, injects a catalog of available skills into the system prompt, and exposes tools the model can call to use them. Discovery, frontmatter parsing/validation, and the skill tools themselves all come from the [Microsoft Agent Framework](https://github.com/microsoft/agent-framework)'s `AgentFileSkillsSource`/`AgentSkillsProvider` — the REPL and `fuseraft run` team runs share the exact same implementation, so a skill is treated identically in both.

---

## Where skills come from

fuseraft loads skills from four locations, in precedence order (earlier entries win when two skills share the same name):

| Scope | Path |
|-------|------|
| Project (fuseraft) | `<project>/.fuseraft/skills/` |
| Project (shared) | `<project>/.agents/skills/` |
| User (fuseraft) | `~/.fuseraft/skills/` |
| User (shared) | `~/.agents/skills/` |

---

## How skills work in the REPL

fuseraft uses a progressive-disclosure pattern to keep context lean:

1. **Catalog injection** — At session start, the names and descriptions of all discovered skills are appended to the system prompt so the model knows what is available without loading every full body.
2. **On-demand load** — When the model decides a skill is relevant, it calls `load_skill("<slug>")` to retrieve the full `SKILL.md` content, then follows those step-by-step instructions using its other tools.
3. **Resource reading** — If a skill ships supplementary reference material (e.g. under `references/`), the model reads it with `read_skill_resource("<slug>", "<path>")`, e.g. `read_skill_resource("craft-orchestration", "references/schema-cheatsheet.md")`.
4. **Script execution** — If a skill bundles executable scripts alongside its `SKILL.md`, the model can run them with `run_skill_script("<slug>", "scripts/<file>")` — the script is named by its path relative to the skill directory. See [Bundled scripts](#bundled-scripts).
5. **Direct invocation** — Type `$<slug>` at the REPL prompt to invoke a skill immediately without describing what you want. The `SKILL.md` content is loaded directly into the turn so the model applies the skill right away. Words after the slug are the skill's arguments: `$commit fix typo in readme`, `$review @src/app.py`. See [Passing arguments](#passing-arguments). Tab completion cycles through matching skill slugs. Skills start with `$`, not `/`: typing `/commit` when no command has that name answers `Unknown command: /commit (did you mean $commit? Skills start with $)`.

At startup, the skill count appears in the compact info line alongside the active tool categories (e.g. `… · 3 skills · …`). Run `/tools` at any time to list all active tools by category, including the `Skills` category.

### Skills added during a chat

A skill installed, edited or removed while a chat is open is used without restarting it (added in v1.50.0). Before each message, and whenever a skill tool runs, fuseraft checks the four skill folders for changes and scans them again if any changed. Then:

- The model gets a note after your message naming the new, updated and removed skills. The system prompt isn't rewritten, so the cached start of the conversation stays cached.
- `load_skill`, `read_skill_resource` and `run_skill_script` use the latest scan. An edited `SKILL.md` gives its new text, and the model can load a skill it installed itself on the same turn, which also tells it what changed.
- A chat that started with no skills gets the skill tools once the first skill appears.
- `$<name>` completes the new skill's name, and the REPL prints a line such as `Skills: new triage · updated commit` before the prompt.
- A new chat (`/clear`, `/switch`) lists the current skills in its system prompt.

`/skills` lists the skills the chat can use; `/skills reload` scans the folders now. So the model, or you with `!`, can run `fuseraft skills add <git URL>` and use the skill straight away.

`fuseraft run` scans for skills once, when the run starts.

| Tool | Description |
|------|-------------|
| `load_skill` | Load the full `SKILL.md` for a skill by slug. |
| `read_skill_resource` | Read a supplementary file bundled with a skill (e.g. a file under `references/`), by path relative to the skill directory. |
| `run_skill_script` | Run a script bundled with a skill (`.py`, `.js`, `.sh`, `.ps1`, `.cs`) — see [Bundled scripts](#bundled-scripts). |

`read_skill_resource` and `run_skill_script` reject a path that resolves outside the skill directory, including via a symlinked file or subdirectory planted inside it.

If `--no-tools` is passed, skills are disabled for that session.

`fuseraft run` team runs use the same four discovery locations and the same three tools (`load_skill`, `read_skill_resource`, `run_skill_script`), wired onto every agent automatically whenever at least one skill directory exists — there is no need to add `Skills` to an agent's `Plugins:` list, though doing so as a declaration of intent is harmless. This is the same discovery pipeline the REPL uses, not a separate implementation — a skill either works identically in both, or (if its frontmatter is invalid) in neither.

### Bundled scripts

`run_skill_script` takes a skill slug, a script name, and an optional list of arguments:

- **Script name** — the script's path relative to the skill directory: `scripts/md2docx.cs`, not `md2docx.cs`. A bare filename for a script that lives in a subdirectory is reported as not found.
- **Arguments** — a JSON array of strings, each passed as one command-line argument (there is no shell parsing, so no quoting is needed). The script runs with its own directory as the working directory, so pass absolute paths for any file it should read or write. If a model sends a flag/value object such as `{"--type": "Bug", "--verbose": true}` instead, it is flattened into `--type Bug --verbose` (`false` is dropped; nested values are rejected).
- **Interpreter** — chosen by file extension:

| Extension | Run as |
|-----------|--------|
| `.py` | `python3` (`python` on Windows) |
| `.js` | `node` |
| `.sh` | `bash` |
| `.ps1` | `pwsh` |
| `.cs` | `dotnet run <file> --` — a single-file C# app; needs the .NET 10 SDK, and the first run restores its NuGet packages |
| anything else that is discovered (for example `.csx`) | executed directly, so it needs a shebang and the executable bit |

- **Result** — the script's standard output, followed by a `Stderr:` block if it wrote to standard error and a `Script exited with code N` line if the exit code was non-zero. A script that prints nothing returns `(no output)`.

Scripts run as your OS user with the session's environment and there is no approval step, so read [Security — Skills execution trust model](security.md#skills-execution-trust-model) before installing skills you did not write.

---

## fuseraft skills

The fuseraft repository includes the following skills under [`skills/`](https://github.com/fuseraft/fuseraft-cli/tree/main/skills), all specific to building and operating fuseraft itself. They are not bundled with fuseraft — install the ones you want.

### `craft-orchestration`

Guides the agent through building a valid, runnable team file from scratch. Triggers when the user asks to create or scaffold a fuseraft config, set up a multi-agent pipeline, or convert a described workflow into a runnable config.

The skill gathers requirements (agent roles, model, routing strategy, plugins, validators), picks the right skeleton, generates the YAML, validates it with `fuseraft validate`, and writes it to disk ready to run.

---

### `debug-session`

Diagnoses a failing, stuck, or unexpectedly terminated `fuseraft run` session. Triggers when a session looped without progress, raised a `ValidatorStuckException`, hit the iteration cap, crashed, or stopped with a budget or circuit-breaker error.

The skill reads the session checkpoint, events log, and crash dumps, maps the symptoms to a root cause (stuck validator, missing keyword, context loss after compaction, API failures, sandbox denial), and recommends the exact config or instruction fix.

---

### `config-audit`

Reviews an existing team file for correctness before running it. Triggers when the user wants to validate a config, when `fuseraft validate` passes but the run still fails, or when a config was recently written or modified.

The skill runs `fuseraft validate`, then performs a deeper semantic audit: routing keyword alignment, plugin prerequisites, validator dependency chains, termination safety, failure handling, instruction quality, and model alias consistency. Findings are grouped by severity (error / warning / suggestion).

---

### `mcp-setup`

Connects a fuseraft config to an MCP server and wires its tools to agents. Triggers when the user wants to add an MCP server (npm package, Python module, or HTTP endpoint), or when an existing `mcpServers` block is failing at startup.

The skill verifies the server command or endpoint, adds the `mcpServers` entry to the config, wires the plugin name to the right agents, validates the result, and runs a one-turn dry-run to confirm the connection and tool registration.

---

### `skill-author`

Guides the agent through writing a new fuseraft skill from scratch. Triggers when the user wants to create a skill, capture a reusable procedure, or understand how to structure a `SKILL.md` file.

The skill gathers requirements (what it does, when it triggers, where it lives), writes the frontmatter and body, decides whether reference files or bundled scripts are needed, installs the skill at the chosen scope, and verifies it appears in the catalog.

---

### `repl-tmux-driver`

Drives an interactive `fuseraft repl` session from outside via tmux, for live-testing REPL changes against a real model instead of relying on unit tests alone. Triggers when the user wants to dogfood the REPL agent on a real task, reproduce a REPL bug interactively, or verify `/safe-mode`, `/tools`, `/hitl`, or similar mode toggles against real agent-visible behavior.

The skill covers launching the line-based REPL (`--plain`) in a detached tmux session, injecting single- or multi-line input (via `/paste` plus `tmux load-buffer`/`paste-buffer` for anything with embedded newlines), polling for the idle prompt with a wait loop instead of blind sleeps, capturing pane output to a file for review, and cleaning up with `/exit` so session-end bookkeeping runs.

---

### `launchpad`

Cuts a fuseraft release. Triggers only when the user asks to release, cut or tag a version of fuseraft-cli, fuseraft-web or the VS Code extension.

The skill picks the version from what's in the range, waits for green CI on the exact commit, tags it signed and annotated (the CLI and web are tag-driven; the extension releases from a version-bump PR), watches the release run, verifies the downloaded artifact's `--version` and the feature it ships, and adds curated release notes above the generated PR list.

---

### `wiretap`

Shows exactly what fuseraft sends to the model. Triggers when investigating prompt-cache misses, or verifying a trimming, compaction or context change on the wire.

The skill runs a real `fuseraft repl` or `fuseraft run` in an isolated home against a bundled fake OpenAI-compatible server (`scripts/fake_openai.py`) that records every request, then checks with `scripts/prefix_check.py` that each caller's requests are append-only: the same system prompt, tools and `tool_choice`, with earlier messages as a prefix. Breaks are reported with the first message that differs.

---

### `ripple`

Carries a CLI change out to the VS Code extension and fuseraft-web. Triggers after changing bridge events, `--json` output, `serve`/`attach`, commands or settings a client reads, or when a client has drifted from the CLI.

The skill lists every client-visible change, keeps it additive under [the protocol's versioning rules](protocol.md#versioning), finds each client's consumers (including replay paths), gates on the CLI version where an older CLI would misbehave, and live-tests each client against the real CLI build in an isolated home.

---

### `pain-points`

Reviews what slowed down a fuseraft session (a REPL chat, a team run or a bot wake) and reports the product gaps to fuseraft's maintainers. Triggers when the user asks what hurt, what was hard, or to report session friction.

The skill works from what the session recorded (the transcript, `fuseraft log`, the change log, a bot's log and audit), traces each point to the fuseraft code behind it, and separates fuseraft bugs, prompt wording that led the model wrong, and settings from model mistakes. It lists the issues it would open in fuseraft-cli, fuseraft-vscode or fuseraft-web and files them, using each repository's issue templates, only once the user agrees. A vulnerability goes to a private security advisory, never a public issue.

---

### Installing these skills

Clone the fuseraft repository and install any of them globally with `fuseraft skills add`:

```bash
fuseraft skills add path/to/fuseraft/skills/craft-orchestration
```

General-purpose productivity skills (not specific to fuseraft) live in the separate [fuseraft/skills](https://github.com/fuseraft/skills) repository — e.g. `commit`, `sandbox-test`, `build-docx`, `datamap`, `dbconnect`, `terminal-screenshot`, `azure-devops`, and the planning and verification skills `mise-en-plan`, `service`, `receipts`, `canary`, and `mutant-hunt`. Clone that repo and install from it the same way:

```bash
fuseraft skills add path/to/skills/commit
```

See [Installing skills](#installing-skills) for project-scoped installs and what `fuseraft skills add` does.

---

## Installing skills

### For a single project

Place a skill directory under `.fuseraft/skills/` in your working directory:

```
my-project/
└── .fuseraft/
    └── skills/
        └── my-skill/
            └── SKILL.md
```

Use `.agents/skills/` instead if you want the skill available to other Agent Skills–compatible tools (Claude Code, Cursor, Copilot) running in the same directory.

To share a skill with your team, commit the skill directory. `.agents/skills/` is the recommended location for shared skills.

> **Trust warning:** Skills travel with the repository. Treat `.fuseraft/skills/` and `.agents/skills/` the same as a `Makefile` or postinstall script — only run fuseraft in directories you trust. See [Security — Skills execution trust model](security.md#skills-execution-trust-model).

### For all your projects

Use `fuseraft skills add` to copy a skill into `~/.fuseraft/skills/` and register it in the global search index:

```bash
fuseraft skills add ../skills/productivity/handoff
fuseraft skills add ~/my-skills/triage
```

Or install from a git repository, on any host, by its URL (added in v1.50.0). `--path` picks one skill from a repository that holds several, and `--ref` a branch or tag:

```bash
fuseraft skills add https://github.com/fuseraft/skills.git --path commit
fuseraft skills add git@gitlab.example.com:team/skills.git --path triage --ref v2.0.0
```

fuseraft makes a shallow clone with your `git`, installs the skill and deletes the clone. Symbolic links in the repository are left out, so a repository can't link to a file elsewhere on your machine and have it copied in. Read a skill before installing it from a source you don't know: its scripts run on your machine.

The command accepts a path to a skill directory (containing `SKILL.md`) or directly to a `SKILL.md` file. The slug is derived from the `name:` field in the frontmatter; if no `name:` field is present, the directory name is used. If a skill with the same slug already exists it is updated in place — the installed copy is made to mirror the source exactly, so files removed or renamed at the source are pruned from the installed copy too, and directories left empty by that pruning are removed. The whole skill directory is copied (`references/`, `scripts/`, and any other bundled files) except for a `.git` directory or `.git` file, which is never copied; pointing at a bare `SKILL.md` file copies only that file.

You can also install skills by placing them directly under `~/.fuseraft/skills/` without using the CLI. Skills are found in that directory however they got there, including while a chat is open (see [Skills added during a chat](#skills-added-during-a-chat)).

`fuseraft skills add` canonicalizes the frontmatter as it installs: if the raw `name:` field doesn't already equal the slug it's being installed under (e.g. it had spaces or uppercase letters), the installed copy's `name:` line is rewritten to match. This guarantees an installed skill's `name:` and directory always agree, which orchestration requires (see below).

---

## Writing a skill

Create a directory named after your skill and add a `SKILL.md` file:

```bash
mkdir -p .fuseraft/skills/my-skill
```

```markdown
---
name: my-skill
description: What this skill does and when to use it.
---

# Instructions

Step-by-step guidance for the agent...
```

fuseraft follows the [Agent Skills specification](https://agentskills.io/specification) for `SKILL.md` frontmatter:

| Field | Required | Notes |
|-------|----------|-------|
| `name` | Yes | Lowercase letters, digits, and single hyphens only (no leading/trailing/double hyphens); max 64 characters; must match the parent directory name exactly. |
| `description` | Yes | 1–1024 characters. What fuseraft uses to decide whether the skill is relevant to the current task — write it so it covers both what the skill does and the kinds of tasks that should trigger it. |
| `license` | No | License name, or a reference to a bundled license file. |
| `compatibility` | No | Max 500 characters. Environment requirements (e.g. `Requires docker and jq`) — shown in the REPL's skill catalog as a `[requires: ...]` hint. |
| `metadata` | No | Arbitrary string-to-string map for your own bookkeeping (author, version, etc.). Not surfaced to the model. |
| `allowed-tools` | No | Space-separated list of pre-approved tools (experimental, per spec — fuseraft parses but does not currently act on this field). |
| `argument-hint` | No | What the skill takes after its name, such as `<pr-number>`, shown in `/skills` and completion; see [Passing arguments](#passing-arguments). Not part of the spec; can go under `metadata` instead. *Added in v1.63.0.* |
| `arguments` | No | Names for the skill's arguments, in order (`[issue, branch]`), used as `$issue` and `$branch`; see [Passing arguments](#passing-arguments). Not part of the spec; can go under `metadata` instead. *Added in v1.63.0.* |

### Passing arguments

Everything typed after `$name` is the skill's arguments. Files named with `@` in them are attached as in any message (`$review check @src/app.py`), and so are images; the skill's own text is never scanned for them.

*Added in v1.63.0:* arguments work the way they do in [Claude Code skills](https://code.claude.com/docs/en/skills), so a skill written for one works the same in the other:

| In the skill | Becomes |
|--------------|---------|
| `$ARGUMENTS` | Everything typed after the name, exactly as typed. |
| `$ARGUMENTS[N]`, or `$N` for short | One word, counted from 0: `$0` is the first, `$1` the second. Quotes group words, so `$compare "old api" new` makes `$0` `old api`. |
| `$issue` | With `arguments: [issue, branch]` in the frontmatter, the word at that name's place: `$issue` is the first, `$branch` the second. |

- An index with no word for it stays as written, so `$2` with one word stays `$2`, and "costs $5" stays as is. A named placeholder with no word becomes empty.
- A placeholder after a backslash isn't filled: `\$1` reaches the model as written, which it reads as a literal `$1`.
- When no placeholder takes the words (the skill has none, or only indexes past the last word), they're added after the skill as `ARGUMENTS: <what you typed>`, so they always reach the model.
- When the model loads a skill itself, or an agent in `fuseraft run` does, nobody typed arguments: `$ARGUMENTS` and named placeholders are empty, and `$0`, `$1`… stay as written.
- Codex skills have no placeholders: the words after `$name` simply stay in the message. A skill without placeholders behaves alike in all three, because the words reach the model either way.

```markdown
---
name: fix-issue
description: Fix a GitHub issue by number, with a test that reproduces it first.
argument-hint: <issue-number> [notes]
arguments: [issue]
---

Fix issue #$issue. Read it with `gh issue view $issue`, write a failing test, then make it pass.
Everything the user typed: $ARGUMENTS
```

`$fix-issue 42 "keep the API"` makes `$issue` `42`, and `$ARGUMENTS` `42 "keep the API"`. The `argument-hint` shows next to the name in `/skills` and in completion.

`argument-hint` and `arguments` aren't in the Agent Skills specification. Claude Code reads them at the top of the frontmatter, as fuseraft does; fuseraft also reads them under `metadata` (`arguments` there as a space-separated string), for a skill that must pass a strict spec check, such as claude.ai's skill upload.

**Flags.** fuseraft doesn't parse `--flags`, and neither does Claude Code: they are words like any other, so they're part of `$ARGUMENTS`. Say in the skill what each one means and let the model read them:

```markdown
---
name: review-file
description: Review one file for bugs and risky changes.
argument-hint: "[--strict] [--base <branch>] <file>"
---

Review the file named in: $ARGUMENTS
- With `--strict`, treat every warning as a finding.
- With `--base <branch>`, review only what changed since that branch; otherwise since `main`.
```

`$review-file --strict --base dev @src/app.py` attaches the file and leaves the model to read the two flags. Don't mix flags with `$0`–`$9` or named placeholders: a flag counts as a word, so `--strict` would become `$0`. Use indexes and names for arguments with a fixed shape, and `$ARGUMENTS` when flags may appear. When a skill needs exact parsing, have it pass `$ARGUMENTS` to one of its [bundled scripts](#bundled-scripts), which gets them as real command-line arguments.

If your instructions are long, move reference material into a `references/` subdirectory inside the skill folder. The agent loads those files on demand — with `read_skill_resource` — rather than all at once. `scripts/` and `assets/` are supported the same way.

Resources and scripts may sit in nested subdirectories (`references/components/map_component.md` is read as `read_skill_resource("<slug>", "references/components/map_component.md")`), up to five levels below the skill root counting the root itself. A file deeper than that is not discovered, and `read_skill_resource` reports it as not found. Raise the limit (up to `10`) with `fuseraft settings set skills.searchDepth <n>`, or the `skills` section of `~/.fuseraft/settings.json`:

```json
{
  "skills": {
    "searchDepth": 6
  }
}
```

The setting applies to the REPL, `fuseraft run`, and `fuseraft skills list`/`validate`/`add`.

**If two installed skills share the same name**, the one in the higher-precedence location wins.

> **`name:` must match the directory name exactly.** Both the REPL and `fuseraft run` require `name:` to match its parent directory name **exactly** (case-sensitive), to be valid lowercase kebab-case, and require a non-empty, correctly-sized `description:` — they use the identical discovery pipeline, so there is no REPL-specific leniency here. A skill that violates any of these is silently excluded from the catalog in **both** surfaces, with the reason logged as a warning or error (visible by default — no `--verbose` needed). Run `fuseraft skills validate [path]` to check a skill (or every installed skill) against the full specification before relying on it. The one exception is `fuseraft skills add`, which stays deliberately lenient — see [Installing skills](#for-all-your-projects) above.

---

## Automatic skill generation

When skill curation is enabled, fuseraft automatically creates or updates a skill at the end of qualifying sessions. If the session produced a reusable procedure — a debugging workflow, a multi-step pattern, a problem-solving approach — fuseraft writes it to `~/.fuseraft/skills/` so future sessions can benefit from it.

In the REPL, a chat is curated when you leave fuseraft, and, from v1.50.0, in the background when `/clear` starts a new chat. A skill curated from the chat you just ended is ready in the next one, without restarting.

Trivial or highly project-specific sessions typically produce no output. If a skill with the same slug already exists it is updated in place, so the procedure is refined over time rather than duplicated.

### Enabling curation for REPL sessions

Quickest way: `fuseraft settings set skillCuration.enabled true` (see [CLI Reference — `fuseraft settings`](cli-reference.md#fuseraft-settings)). Or add a `skillCuration` block to `~/.fuseraft/settings.json` directly:

```json
{
  "provider": { "modelId": "claude-sonnet-5-5" },
  "skillCuration": {
    "enabled": true
  }
}
```

All the standard knobs are supported (`minTurns`, `digestTurns`, `model`, `libraryPath`, `indexTopN`, `logPath`) — `fuseraft settings set` only exposes the `enabled` toggle so far, so set these by editing the file directly. Note that skill injection at session start (surfacing relevant skills before the first turn) is only available in `fuseraft run` sessions — the REPL has no upfront task description to query against.

### Enabling curation for `fuseraft run` sessions

Set `skillCuration.enabled: true` in your team file. See [Configuration → Skill curation](configuration.md#skill-curation) for the full field reference, start-of-session skill injection, and the curation log format.
