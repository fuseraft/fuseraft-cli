---
name: ripple
description: Carry a fuseraft CLI change to its clients — find what the VS Code extension and fuseraft-web must follow when a bridge event, `--json` output, command, flag or setting changes, keep the wire change additive, gate on the CLI version where older CLIs behave differently, and live-test each client against the real CLI. Trigger after changing src/Cli/Protocol, the `repl --vscode` / `run --bridge` events, `serve`/`attach`, a `--json` command, or settings either client reads; or when a client shows drift from the CLI.
compatibility: Expects sibling checkouts of fuseraft-vscode and fuseraft-web next to fuseraft-cli.
---

# Ripple

The CLI is the engine; VS Code and fuseraft-web are clients of it over a versioned JSON protocol
(`docs/protocol.md`). A CLI change that clients don't follow is drift: it shows up later as a broken
panel, a lost message or a feature only the terminal has. This skill follows every change out to its
clients in the same piece of work.

## Arguments

Text after `$ripple`, for example `$ripple main..HEAD`:

| Argument | Meaning |
|---|---|
| `<range or PR>` | The CLI change to carry out: a commit range, a branch or a PR number. Default: the current branch against `main`. |

Without arguments, it works from the current branch's diff against `main`. Words that aren't listed here are context for the task, not errors.

## Workflow

### 1. Name what changed on the wire

From the CLI diff, list every client-visible change:

- Bridge events and their fields (`repl --vscode`, `run --bridge`, the serve socket and `/attach`).
- `--json` envelopes (`sessions`, `models`, `validate`, `config --list`, `settings`, ...).
- Commands, flags, exit codes, settings keys, files clients read directly under `~/.fuseraft`.
- Behaviour behind an unchanged shape (an `interrupt` that now closes open approvals, input accepted
  while a reply streams).

### 2. Keep it additive

Per `docs/protocol.md`: new fields, events and commands don't bump `protocolVersion`; removing,
renaming or changing the meaning of one does. Prefer an additive form. If a breaking change is truly
needed, stop and put it to the user: it needs a protocol version bump and a plan for old clients.

### 3. Find each client's consumers

```bash
grep -rn '<event or field name>' ../fuseraft-vscode/src ../fuseraft-web/Services ../fuseraft-web/Components
```

Typical homes: VS Code `src/replPanelProvider.ts` (bridge events, the webview), `src/settingsPanel.ts`,
the tree providers; fuseraft-web `Services/Cli/FuseraftCli.cs` (the CLI wrapper), `Services/ReplService.cs`,
`Services/SessionHostService.cs`, `Services/Daemons/`. Also check each client's replay path: a resumed or
reconnected session replays events, and a new event usually needs handling there too.

For each client decide: **must follow** (it would break or lose data), **should follow** (a feature
the terminal now has), or **unaffected**. Write the list down before changing anything.

### 4. Handle older CLIs

A client may run against an older CLI than the one just changed. Where the old behaviour is harmful
(not just missing), gate on the running binary's version (fuseraft-web: `FuseraftCli.VersionAsync`)
or on a capability the CLI advertises, and degrade to the old behaviour. Never assume the client and
CLI were released together.

### 5. Change and test each client

- Same feature, same words: a setting or command keeps its name across the terminal, VS Code and web.
- Unit tests in each repo (`npm test` in fuseraft-vscode; `dotnet test` in fuseraft-web).
- **Live-test against the real CLI build**, not a mock: the VS Code extension in an isolated
  extension-development host; fuseraft-web with `FUSERAFT_HOME` set to a scratch directory, a fake
  `secret-tool` first on `PATH`, then `find ~/.fuseraft -newer <marker>` to prove nothing touched the
  real home.
- After a mutation check, rebuild the CLI before the live test: a mutated build gives phantom bugs.

### 6. Ship in order

One PR per repo, cross-linked. The CLI release goes first; each client's changelog or notes names the
CLI version it needs, and fuseraft-web's `Dockerfile` CLI default moves to it. Releases themselves are
a separate ask (see the `launchpad` skill).

## Rules

- No wire change ships without the list from step 3, even if every client is "unaffected".
- Docs follow too: `docs/protocol.md` for the wire, each client's docs for what users see.
- Don't make a client read a CLI internal file when a `--json` command exists or can be added.
