---
title: "Governing Other Agents"
description: "Run Claude Code, Codex, Gemini CLI or any ACP agent as a member of a fuseraft team, under fuseraft's policy, gates and audit log."
---

*Added in v1.56.0.* A fuseraft team can include agents fuseraft didn't build. Claude Code, Codex, Gemini CLI or anything else that speaks the [Agent Client Protocol](https://agentclientprotocol.com) (ACP) joins a team as an [`acpAgent`](configuration.md#acpagent). It keeps its own model and tools, and fuseraft governs it the way it governs its own agents: the same sandbox, deny rules and shell policy decide what it may do, its work counts as evidence only when the evidence is real, and every refusal is in the [audit log](governance.md#audit-log).

```yaml
version: 1
team: Governed Claude Code

agents:
  Coder:
    role: Fixes the bug with Claude Code.
    instructions: Make the tests pass. Don't run them; a check does.
    acpAgent:
      command: claude-agent-acp
      sessionMeta:
        claudeCode:
          options:
            settingSources: []
  Tests:
    role: Runs the tests.
    check:
      run: npm test

flow:
  start: Coder
  steps:
    Coder:
      - to: Tests
        requires: [anyFileWritten]
    Tests:
      - to: end
        when: passed
        requires:
          - commandSucceeded: npm test
      - to: Coder
        when: failed

security:
  fileSystemSandboxPath: .
```

Install the program the team names. For Claude Code, that's its ACP adapter: `npm install -g @agentclientprotocol/claude-agent-acp`. It uses your Claude Code login. `fuseraft validate` warns when the command isn't on `PATH`.

## How it's governed

An outside agent acts in three ways, and fuseraft has a say in each.

**It asks.** When the agent wants to do something it needs permission for, it sends a permission request. fuseraft answers it with its own policy, in this order:

1. A command the shell policy refuses (`sudo`, a dangerous command, a `shellPolicy` deny), or a path outside the sandbox or under a deny rule, such as `.env` or `~/.ssh`, is refused.
2. Reads and searches inside the sandbox are allowed.
3. Anything else goes to the approvers the run has: a person at the terminal (`--hitl`), a client on the [bridge](protocol.md) such as Command, or a [bot's](bots.md) `deny` and `ask` rules. A file edit is shown as a diff.
4. With no approver, it's allowed.

fuseraft answers "allow once" or "reject once" whenever the agent offers them, so it asks again next time rather than remembering a yes. If the session starts in a mode that approves on its own (Claude Code starts in `auto`), fuseraft moves it to one that asks, unless `acpAgent.mode` says otherwise.

**It acts without asking.** Agents don't ask before every call: Claude Code reads files, searches and runs read-only commands on its own. Three layers cover those calls.

1. **The OS sandbox**, for every agent. fuseraft starts the agent's process inside the operating system's sandbox, so whatever tool it uses (a read, a search, `grep -r` in its shell, a script) and whether or not it asks, it can't read a file under a deny rule and can't write outside the workspace. See [the OS sandbox](#the-os-sandbox).
2. **A hook**, for Claude Code. fuseraft adds a hook to every Claude Code session it starts: [`fuseraft govern`](cli-reference.md#fuseraft-govern) runs before each of its tool calls and refuses one that the policy refuses, such as a command the shell policy blocks or a read outside the sandbox. Its refusals go into the run's events (`tool_blocked`, as `acp:hook:<Tool>`) and audit chain. Settings given as a file (`claudeCode.options.settings: "path.json"`) are read in and get the hook too; a settings file fuseraft can't read stops the agent.
3. **A check after each call**, for every agent. fuseraft checks every tool call the agent reports once it's done. A call the policy would have refused is a `policy_violation`: it's in the events and the audit chain, the run's log warns about it, and the turn's reply ends with a line naming it, so the next agent and the person reading the run both see it.

**It uses fuseraft's tools.** Listing `FileSystem` or `Shell` under the agent's `tools` lends it fuseraft's file and terminal access (ACP's `fs/*` and `terminal/*` requests). Those calls run through the plugins themselves, under the same policy, and are recorded as `write_file` and `shell_run` like any fuseraft agent's.

## The OS sandbox

With `acpAgent.sandbox: os`, the default, the agent's process and everything it starts run in the operating system's sandbox: bubblewrap on Linux, Seatbelt on macOS. It's the sandbox fuseraft's own shell uses with `--sandbox os`, set for an agent that calls its own model:

- **Secrets are hidden.** The workspace files that fuseraft's deny rules match when the agent starts (`.env`, keys, credential files and the team's own `fileSystemPermissions.deny`) read as empty or fail with "Permission denied", whatever reads them. So do the credential folders in home (`~/.ssh`, `~/.aws`, `~/.config/gh`, …) and the session keyring. fuseraft's own agents can't create such a file during the run: the same deny rules refuse the write.
- **Writes stay in the workspace.** The rest of the disk is read-only, apart from temp, the folders of the [artifacts](configuration.md#artifacts) its step `writes`, and the agent's own state folders (`~/.claude`, `~/.claude.json`, `~/.codex`, `~/.gemini`, `~/.cache`, `~/.npm`, `~/.local/state`). Add others with `acpAgent.writable`. A path is only writable if it exists, so on an account the agent has never run on, fuseraft makes its main state folder first (`~/.claude` for a command named like `claude-agent-acp`, likewise `~/.codex` and `~/.gemini`), so its sessions and settings are kept (*added in v1.56.0*). The agent is told about the sandbox in its instructions, so it doesn't mistake a read-only disk for a fault.
- **The network stays on**, since the agent calls its own model. Network commands are the shell policy's to refuse: through the agent's permission requests, and for Claude Code the hook.

The sandbox needs Linux with bubblewrap (`bwrap`, in the `bubblewrap` package) or macOS. On Windows, run fuseraft inside WSL. Where it can't run, the agent doesn't start, and the error says so; `fuseraft validate` warns ahead of time. `sandbox: none` runs the agent without it, governed by its permission requests, the hook and the check after each call.

## Tokens and cost

The agent's tokens count toward the run's totals and `limits.maxTokens`, from what it reports: ACP's `usage` on each prompt response (Claude Code's adapter sends it), or the per-model breakdown in its `_meta.quota`, or otherwise how far the running total in its `usage_update` notifications moved during the turn. An agent that reports none adds no tokens.

*Added in v1.56.0.* Its cache use and cost show beside every other agent's: the cache reads and writes in its `usage`, and what the turn cost, which is how far the dollar cost in its `usage_update` moved. Claude Code reports the cost it works out for its own calls (the figure its `/cost` shows), so it comes from the agent rather than from fuseraft's prices, and the run summary marks it `reported`. On a Claude subscription it is what the calls would cost at API prices, not a charge:

```
✓ Complete · Reviewer ended the flow  25.1s · 4 turns · 116k tokens · 86% of prompts from cache · $0.101 · 16 tool calls
  Planner 1× 23k $0.020   Coder 1× 58k $0.058 reported   Tests 1×   Reviewer 1× 35k $0.022
```

Command shows the same per turn and for the whole session. An agent that reports no cost adds none, and the summary says some turns are unpriced.

## What counts as evidence

Gates trust evidence, not claims. An outside agent's own tools don't report to fuseraft, so:

- **Files.** fuseraft snapshots the workspace before and after each of the agent's turns (git's tracked and unignored files in a repository; otherwise a walk that skips `node_modules`, `bin`, `obj` and similar folders) and records what changed as files written or deleted. `anyFileWritten`, `filesWritten` and `checklistComplete` see them.
- **Commands.** A command the agent runs with its own tools is shown in the run, not recorded as evidence. `commandSucceeded` and `testReport` need a command fuseraft ran: one the agent ran through a lent `Shell`, or a [`check`](configuration.md#check) step. A check step is the usual way: it runs the tests itself, and on failure sends the agent their output.

The agent's own tool calls show in its turn as `agent_edit`, `agent_read`, `agent_execute` and so on, in `fuseraft run`, on the bridge, and in Command, so its work is visible. They never pass for evidence.

## Bots and Command

A [bot](bots.md) runs a team with `fuseraft run --bridge`, so a team with an outside agent works there unchanged. The agent's permission requests come to the bot as approval requests, and the bot's `deny` and `ask` rules answer them. In Command, its tool calls appear in the run like any agent's and its approvals in the inbox.

## Claude Code on its own

The hook also works without a fuseraft run. Add it to Claude Code's settings (`.claude/settings.json` in the project, or `~/.claude/settings.json`):

```json
{
  "hooks": {
    "PreToolUse": [
      { "matcher": "*", "hooks": [{ "type": "command", "command": "fuseraft govern" }] }
    ]
  }
}
```

Without `--policy`, it enforces fuseraft's defaults with the project as the sandbox: deny rules protect `.env`, credentials and keys, and the shell policy blocks `sudo` and dangerous commands. Each refusal is appended to a hash-chain audit file at `~/.fuseraft/sessions/{project_slug}/claude-{session}/audit-chain.jsonl`, which `fuseraft log audit --verify` checks like a run's.
