---
title: "Your First Hour"
description: "From a first chat to a first team: the commands most chats need, in the order you'll want them."
---

This page takes you from a first chat to a first team of agents, in the order you'll need things. Each step is a few lines; the links go to the full story. You need fuseraft installed ([Getting Started](getting-started.md#install)) and a project to try it on.

## 1. Start a chat

Run `fuseraft` in your project's folder.

- If a provider key is already in your environment (`ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `XAI_API_KEY`, `GOOGLE_AI_API_KEY`, `MISTRAL_API_KEY` or `DEEPSEEK_API_KEY`), the chat starts with that provider's recommended model.
- Otherwise setup asks for the provider's URL, your key and a model, and saves them. `/provider setup` runs it again later.

`/model` shows or switches the model. Then run `/init`: it explores the project and writes an `AGENTS.md`, so every later chat starts out knowing how the project builds, tests and is laid out.

## 2. Ask about your code

Type a question and press Enter. Name a file with `@` to attach it: `what does @src/parser.py do?` Tab completes the path.

## 3. Let it change things, and take them back

Ask for a change: `fix the failing test`. Approvals are on by default, so each edit shows its diff and each shell command its text, and asks `Allow? [y]es [n]o [a]lways`. "Always" covers that kind of call for the rest of the session.

- `/diff` shows everything uncommitted.
- `/undo` puts back the files the last turn changed; run it again to walk back further.
- `/rewind -1` drops the last turn from the conversation but leaves the files alone.
- Asked too often? `/hitl smart` lets through calls a built-in rule finds safe and still asks about the rest. See [the safety model](repl.md#the-safety-model).

## 4. Hand it a bigger job

`/goal add pagination to the orders API, with tests` keeps working until an independent audit confirms the goal is met (five audits at most; `--max N` changes that). If it stops to ask you something, your next message answers it. `/goal resume` continues an unfinished one.

## 5. Use a skill

A skill is a set of instructions for one kind of task. You run one with `$` and its name, not `/`: `$commit`, or `$commit the tax fix` to pass it words. `/skills` lists the ones you have. To start with fuseraft's own:

```bash
fuseraft skills add https://github.com/fuseraft/skills.git --path commit
```

From inside a chat, put `!` in front to run it as a shell command; the chat picks up the new skill without a restart. See [Skills](skills.md).

## 6. Ask a subagent

A subagent works in its own context and reports back, so your chat's context stays small.

- `/explore where is the retry logic?` reads and searches, then summarises.
- `/delegate rename UserDto to UserRecord everywhere` makes the change itself and reports what it did.
- `/review` reviews your uncommitted changes.

See [Subagents](subagents.md).

## 7. Come back tomorrow

Every chat is saved after each turn.

- `fuseraft --resume` continues the last chat in this folder.
- From inside a chat, `/sessions` lists them and `/switch <id>` continues one. (`/resume` is something else: it continues a halted `/plan`.)
- `/clear` starts a new chat; the old one stays saved.
- A long chat? `/compact` summarises it to free up context.

## 8. Your first team

A team is several agents with a flow between them, and checks on each handoff, written in a team file.

```bash
fuseraft init                       # pick Solo Agent to start
fuseraft run "Add input validation to the signup form"
```

`init` writes the team file; `fuseraft validate <file>` checks it, and `fuseraft config <file>` shows its agents and flow. When one agent isn't enough, run `init` again and pick the Software Engineering Team. Read [Configuration](configuration.md) to write your own, and [Writing Effective Tasks](writing-tasks.md) to get more out of every run.

## When you're stuck

- `/help` shows the everyday commands, `/help <topic>` a group of them, and `/help <command>` one command. A mistyped command suggests the one you meant.
- `fuseraft --help` groups the CLI's commands by purpose; `fuseraft <command> --help` explains one.
- `fuseraft doctor` checks your settings, key, endpoint and tools.
- The first time a feature would have helped, the chat shows a one-line tip, once. `fuseraft settings set repl.tips false` turns them off.
