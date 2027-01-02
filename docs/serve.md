---
title: "Serve (Daemon Mode)"
description: "fuseraft run builds an agent team, drives one task to completion, and exits. fuseraft repl does the same but interactively. fuseraft serve is the third shape: it builds the agent team once and stays r…"
---

`fuseraft run` builds an agent team, drives one task to completion, and exits. `fuseraft repl` does the same but interactively. `fuseraft serve` is the third shape: it builds the agent team **once** and stays running, waiting to be dispatched into by a human or another agent, instead of exiting after a single task. It's what makes a fuseraft agent team a resident, addressable participant rather than something you have to re-launch every time there's work.

This page is a guided walkthrough of how the daemon works. For the exhaustive flag-by-flag and MCP-tool listing, see [CLI Reference — `fuseraft serve`](cli-reference.md#fuseraft-serve) and [`fuseraft attach`](cli-reference.md#fuseraft-attach).

---

## Starting a daemon

```bash
fuseraft serve
```

```
fuseraft serve — MyProject
  MCP (dispatch_task/get_status/get_result) → http://localhost:24601/mcp
  Attach socket → /home/user/.fuseraft/run/1f92641edb0442bd.sock  (fuseraft attach)
  Attach WebSocket → ws://localhost:24601/attach  (fuseraft attach --url)
  HTTP on localhost, no token (--bind)
  A2A: off (--a2a)
  Unattended mutating actions: denied (--unattended-policy)
  Auto-dispatch: off (--auto-objective)
  Idle — waiting for a task. Ctrl+C to stop.
```

The MCP port, like the attach socket path, defaults to one deterministically derived from the project's directory (`--http-port` to pin a specific one instead) — so two daemons for two different projects can both be started with no flags and never collide on the same default port.

One daemon serves one working directory and one team file for its whole lifetime — the agent team, MCP server connections, and governance state (circuit breaker, audit chain) are all built once at startup and reused for every task, rather than rebuilt per dispatch. A pidfile enforces one daemon per project: a second `fuseraft serve` in the same directory refuses to start while the first is alive. `Ctrl+C` shuts it down gracefully, finishing any in-flight task first.

Tasks are processed **one at a time** — every fuseraft orchestrator assumes a single shared conversation history, so there's no safe way to run two dispatched tasks concurrently against the same agent team. Blocking with nothing to do *is* the idle mode; a second dispatch while one is running simply queues behind it (see [Queue position](#queue-position)).

---

## Two ways in: MCP and attach

Every dispatched task — however it arrives — funnels through the same queue, the same approval gate, and the same checkpointing. The two front doors differ only in who's on the other end.

### Another agent, over MCP

`fuseraft serve` hosts an MCP server at `/mcp` (streamable HTTP, localhost-only unless you [bind it elsewhere with a token](#from-another-machine-over-websocket)) exposing three tools. Any MCP client — another fuseraft instance, Claude Code, anything that speaks the protocol — can call them directly:

```
dispatch_task(task: "Add input validation to the signup form")
# → { "sessionId": "58440fde", "status": "queued", "position": 0 }

get_status(sessionId: "58440fde")
# → { "status": "running", "turnCount": 2, "lastAgent": "Developer" }

get_result(sessionId: "58440fde")
# → { "status": "completed", "succeeded": true, "messages": [...] }
```

Dispatch is fire-and-forget by design: a task can take minutes, so `dispatch_task` returns immediately with a session ID and you poll for the outcome — the same pattern `fuseraft run --resume` already uses for checkpointed sessions, just over a live connection instead of disk.

### A human, over `fuseraft attach`

```bash
fuseraft attach
```

Connects to the daemon's Unix socket and lets you type tasks directly. Any number of people can attach concurrently — everyone sees the daemon's live progress for whatever's currently running, not just their own dispatch:

```
Attached → ~/.fuseraft/run/1f92641edb0442bd.sock. Type a task and press Enter. Ctrl+C to detach.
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

A second person attached at the same time sees the `agent_starting`/`tool_calling` lines scroll by live — but never the approval prompt for a task they didn't dispatch (see [The safety model](#the-safety-model)).

### From another machine, over WebSocket

The same attach protocol is also served as a WebSocket at `/attach`, on the MCP port. Use it when the Unix socket isn't reachable: from another machine, from a container, or from a host such as fuseraft-web.

```bash
# On the daemon's machine
export FUSERAFT_SERVE_TOKEN=$(openssl rand -hex 32)
fuseraft serve --bind 0.0.0.0

# Anywhere else
export FUSERAFT_SERVE_TOKEN=...   # the same value
fuseraft attach --url ws://build-box.lan:24601/attach
```

Each WebSocket text message is one line of the attach protocol, so a client sees exactly what a socket client sees, starting with `hello`. Over loopback no token is needed, as with the Unix socket. Binding beyond loopback (`--bind`) requires `FUSERAFT_SERVE_TOKEN`, and then both `/attach` and `/mcp` require `Authorization: Bearer <token>`. Browsers are refused: a handshake carrying an `Origin` header gets 403, so a web page you visit can't open the daemon's socket.

**Use TLS beyond a trusted network.** Without it, the token and every task and approval cross the network in the clear, and the daemon warns about it at startup. Give it a certificate and the same listener serves `https://` and `wss://`:

```bash
fuseraft serve --bind 0.0.0.0 --tls-cert /etc/fuseraft/serve.crt --tls-key /etc/fuseraft/serve.key
#   TLS certificate CN=build-box.lan, SHA-256 3A:9F:…
fuseraft attach --url wss://build-box.lan:24601/attach
# A self-signed certificate, pinned, as a client that can pick its task up again
fuseraft attach --url wss://build-box.lan:24601/attach --cert-sha256 3A:9F:… --client-id laptop
```

A certificate from a CA the client trusts needs nothing more. For a self-signed one, a client can pin the SHA-256 fingerprint the daemon prints: `fuseraft attach --cert-sha256`, or the fingerprint field in fuseraft-web. A TLS proxy in front of a loopback-bound daemon works too.

**One token per client.** `FUSERAFT_SERVE_TOKEN` is one secret everyone shares. To give each client its own, so one can be revoked without the others, list them in a file and pass `--tokens-file`:

```bash
# /etc/fuseraft/tokens  (chmod 600; the daemon refuses a file other users can read)
# name     token (16+ characters)   scope (optional: full, the default, or read)
web        3f9a...c2
laptop     81be...07
dashboard  d41c...9e                read
```

A `read` token watches: over `/attach` it sees every task's live progress, but the daemon refuses any task it sends, so nothing ever asks it to approve anything; over `/mcp` it can call `get_status` and `get_result`, but `dispatch_task` isn't listed and is refused. Use it for a dashboard, a status page, or someone who should see what the daemon is doing without being able to direct it.

The daemon re-reads the file when it changes. Delete a line and that token stops working at once, and connections that used it are closed within a few seconds. Changing a token's scope, or replacing the token under the same name, closes its connections the same way, so none outlive the old one. A file with no tokens in it lets nobody in, on `localhost` too. Client ids are kept per token, so a client holding one token can't pick up another token's tasks or approvals by sending the same `Fuseraft-Client-Id`. `FUSERAFT_SERVE_TOKEN` still works alongside the file, as the token named `default`.

**Reconnecting.** Pings every 15 seconds notice a peer that vanished without closing. A client that sends a `Fuseraft-Client-Id` header on the handshake keeps its tasks across connections: if the connection drops while its task waits for approval, the daemon waits `--reconnect-grace` (60 seconds by default) for the client to come back and asks again on the new connection. Results that finish while it's away are sent when it returns, and its `hello` says what's still running. fuseraft-web does this, and so survives restarts and network blips. `fuseraft attach --url ... --client-id <id>` does the same: attach again with the id and it picks up your running task, asks its approval again, and shows what finished meanwhile. A client without an id (the Unix socket, or `--url` without `--client-id`) keeps the old behavior: when it disconnects, its task's approvals go to `--unattended-policy` at once.

**Restarting the daemon.** The queue is saved to `~/.fuseraft/state/<project>/serve-queue.json` (readable only by you) whenever a task is queued, starts or finishes, along with results a named client hasn't collected yet. A daemon that's stopped, killed or crashes runs those tasks again when it starts: the one that was running resumes from its saved session, as `fuseraft run --resume` would, and the rest follow in order, each still belonging to the client that sent it. A tool call that was mid-way when the daemon died runs again, as with any resume. Stop the daemon with Ctrl+C or SIGTERM (what systemd and `podman stop` send): it denies a pending approval rather than waiting for it, and the task resumes and asks again on the next start. A task that's been interrupted more than 3 times is failed instead of resumed, so one that crashes the daemon can't do it forever. With `checkpoint.mode: memory` there's no saved session to resume from, so an interrupted task fails and says so; queued ones still run.

**Each task is its own session.** The daemon builds the team once but runs every task, and every A2A call, in a session of its own: its change log, evidence, intents, events, audit chain, execution state, investigation log and recon artifacts are in that session's folder, and its gates read only its own records. `fuseraft log audit --session <task id>` finds a task's chain. While a task runs, the daemon holds its session, so a `fuseraft run --resume` of it elsewhere is refused, and a task whose session another process holds fails with that process named. *Changed in v1.65.0:* earlier releases kept every task's records in one session named `default`. See [Concurrent team runs](concurrency.md).

---

## The safety model

**Unattended mutating actions deny by default.** A task with nobody attached — dispatched over MCP, or self-picked via [auto-dispatch](#objective-driven-auto-dispatch) — has any shell/write/git-push tool call denied unless `--unattended-policy allow` is set. This mirrors the REPL's own default-deny posture (`.env` access, the `--yolo`-gated sandbox); a task another agent asked for gets no more trust by default than one nobody's watching.

**Approval goes to whoever dispatched the task, never to a bystander.** With several people attached, live progress broadcasts to everyone, but a mutating tool call's approval prompt routes only to the client that actually dispatched that specific task (the same connection, or a reconnect under the same client id). Someone who's just watching cannot be prompted into approving a stranger's — or an agent's — action, no matter how many people happen to be attached.

Read the full trust-model writeup, including why the MCP endpoint has no authentication, in [Security — `fuseraft serve` trust model](security.md#fuseraft-serve-trust-model).

---

## What a task leaves behind

Nothing that runs. A task's ACP agents, background jobs, temp folder and `shell_set_env` variables end with it, before its result is reported, and the next task starts without them. MCP servers and the shell container stay up for every task, on purpose. [Concurrency — processes in a `serve` daemon](concurrency.md#processes-in-a-serve-daemon) lists each one, who owns it and when it ends, and what stopping or killing the daemon does.

---

## Queue position

Since only one task runs at a time, dispatching while another is in flight just queues it. `dispatch_task`, `get_status`, and the attach socket's `queued` acknowledgement all report a `position` — how many tasks are ahead of yours (the running one, plus anything queued earlier). `0` means yours runs next.

---

## Objective-driven auto-dispatch

Everything above is still reactive: the daemon only runs what it's told. `--auto-objective <id>` (repeatable) is the exception — when idle, the daemon checks the named [objective](cli-reference.md#fuseraft-objective)'s remaining tasks and runs the next one itself, with nobody dispatching anything:

```bash
fuseraft objective create --title "Backlog" \
  --tasks "Update the changelog,Add tests for the export command,Fix the flaky retry test"

fuseraft serve --auto-objective OBJ-0001 --unattended-policy allow
```

Left alone, the daemon works through the list — each self-picked task goes through the identical queue/approval/broadcast path as any other dispatch, distinguished only by an `auto_dispatched` event so anyone attached knows the daemon decided to do this on its own:

```
⚙ daemon self-dispatched from OBJ-0001: Update the changelog (session e36644f8)
→ Assistant is working...
✓ done
```

```bash
fuseraft objective status OBJ-0001
# Progress: 100% (3/3 tasks)
```

Two things keep this from being reckless:

- **No extra trust.** A self-picked task has no attach-connection origin, so it's gated by `--unattended-policy` exactly like an MCP-dispatched one — auto-dispatch is opt-in, not a bypass.
- **Failure-skip.** A task that fails 3 times in a row stops being auto-retried — it's still visible in the objective's remaining tasks for you to fix or re-run explicitly, but the daemon won't keep burning API calls on something that's clearly not going to succeed unattended.

An objective never runs on its own just because it exists, either — an old one sitting in `.fuseraft/knowledge/objectives/` from months ago doesn't start running just because a daemon happened to start in that directory. You have to name it explicitly.

---

## Hosting agents over A2A

MCP and attach hand the daemon a whole task. `--a2a` adds a third front door: each agent in the config gets its own [A2A](https://a2a-protocol.org) endpoint, so a fuseraft team on another machine can add it as a team member with `remoteAgent`:

```bash
export FUSERAFT_A2A_TOKEN=$(openssl rand -hex 32)
fuseraft serve --a2a --a2a-bind 0.0.0.0
```

```
  A2A (RemoteAgent.Url) on 0.0.0.0, bearer token from FUSERAFT_A2A_TOKEN:
    → http://localhost:24602/Developer
    → http://localhost:24602/Tester
```

On the other machine, use this machine's address in place of `localhost`:

```yaml
agents:
  Tester:
    instructions: Run the test suite and report failures.
    remoteAgent:
      url: http://build-box.lan:24602/Tester
      headers:
        Authorization: Bearer ${BUILD_BOX_A2A_TOKEN}
```

What a call does and doesn't include:

- **Just that agent.** A call runs the hosted agent with its own instructions and tools, in this daemon's working directory, and returns its reply. The calling team's routing, validators and termination run on the caller's side; this team's don't run at all.
- **The same approval rules.** A call has no attached dispatcher, so its mutating tool calls follow `--unattended-policy` like an MCP-dispatched task: denied by default, allowed with `--unattended-policy allow`.
- **One thing at a time.** A call waits for a running task to finish, and a task waits for a running call, because both use the same agents and working directory. Set the caller's `remoteAgent.timeoutSeconds` (default 120) high enough to cover a queued task.
- **Its own session.** Each call gets a fresh `a2a-xxxxxxxx` session ID for the change log and events. Anyone attached sees an `a2a_call` event when one starts.
- **Conversations are kept for a day.** A caller that reuses an A2A context ID continues that conversation. The daemon keeps it in memory for 24 hours after its last call and at most 1,000 conversations per agent and caller, forgetting the least recently used past that. A call to a forgotten context starts over. Nothing is kept across a restart.

**One token per caller.** Everyone holding `FUSERAFT_A2A_TOKEN` is the same caller, so one who learns another's context ID can continue that conversation. To keep callers apart, give each its own token in a file (the format `--tokens-file` uses, `chmod 600`) and pass `--a2a-tokens-file`:

```bash
# /etc/fuseraft/a2a-tokens
# name        token (16+ characters)
billing-team  3f9a...c2
docs-team     81be...07
```

Conversations belong to the token: the same context ID under another token is another conversation. The daemon re-reads the file when it changes, so a deleted line stops working on the next call. Replacing a token starts its caller's conversations over, even under the same name, so a reused name never hands one caller's conversations to another. `FUSERAFT_A2A_TOKEN` still works alongside the file, as the token named `default`. A token marked `read` gets 403, since every A2A call runs an agent. With a file, every call needs a token even on `localhost`. The 1,000-conversation limit counts each caller separately, so a busy one can't push out another's. Added in v1.51.0.

### A container per caller

Tokens keep callers' conversations apart, but their agents still work in the same folder. For callers who mustn't see each other's work, or yours, add `--a2a-isolate`:

```bash
fuseraft serve --a2a --a2a-bind 0.0.0.0 --a2a-tokens-file /etc/fuseraft/a2a-tokens --a2a-isolate
```

A caller's first call starts a container for it, with podman or docker, and its calls run there. Callers' calls no longer wait for each other or for the daemon's own tasks.

- **What it works on.** A clone of the project's current branch, as committed when the container started. Uncommitted and ignored files aren't in it, nor are other branches.
- **What it changes.** Only its clone. Nothing comes back to your project by itself. The daemon prints where the clones are kept (`~/.fuseraft/state/<project>/a2a-callers/<name>-<id>/work`); take a caller's commits with `git fetch <that folder> <branch>`, then review them. **Don't run git inside that folder**: the caller's agents can write its git configuration, which can name programs for git to run.
- **When it's refreshed.** A container that starts again takes your new commits, unless the caller has commits of its own or uncommitted edits to the project's files.
- **What else it can see.** Copies of the team file and the agent files it names, as they were when the daemon started, and your default model from the global settings.
- **Keys stay out of it.** The container gets a made-up placeholder for each key the team uses. fuseraft sends a request that carries one to the daemon, which puts the real key in and forwards it, and takes the key out of the reply if the server repeats it. It does so only for the address and header the team file uses that key for, and a model's key only for calls to the team's models. The daemon lists where each key may go when it starts, and logs a request it refuses.
- **Keys can still be used.** A caller's agents can make calls with a placeholder that the team could make, at your cost: any request to the team's models, or to an MCP server or API under its address. They can't take the key elsewhere or use it once the container stops. Give the team keys with a spending limit, and only the access it needs.
- **Network.** The container has one, since the agents call their models from it. It can reach what this machine can reach on the network.
- **After a crash.** A daemon that crashed leaves its callers' containers running. The next daemon removes them only if it can prove a dead fuseraft of this machine started them, as [the shell container](shell-container.md#lifecycle-and-failures) does. It never removes another daemon's, another user's or another machine's.
- **When it stops.** When its token is removed or replaced, even during a call; after 24 hours without a call; and when the daemon stops. The clone stays until you delete it.

`--a2a-image` chooses the image. It needs `git` and whatever your project builds with. Without it, the image is the one your dev container file names, or a general one with no language toolchains. fuseraft itself needn't be in the image.

It needs a Linux host, a git repository with a commit, and a token for each caller. A model served from this same machine can't be used, since `localhost` in a container is the container and podman's containers share this machine's address too. Keys saved in the OS keychain and model headers from your settings aren't used: name a key's variable with `apiKeyEnvVar`.

Some teams can't be served this way, because a key of theirs would have to be in the container. The daemon refuses to start with:

- a key written in the team file instead of named by its variable
- a `stdio` MCP server whose `env` uses a variable, since the server runs in the container: run it elsewhere as an `http` server
- an MCP server with `oauth`
- a key in a URL instead of a header

Values that aren't marked as keys are yours to check: agent instructions and committed files are copied as they are. Added in v1.51.0.

### Where it listens

The endpoints listen on `localhost` unless `--a2a-bind` says otherwise. Binding beyond loopback requires `FUSERAFT_A2A_TOKEN` or `--a2a-tokens-file`; every request, including the agent card, must then carry `Authorization: Bearer <token>`. The endpoints speak plain HTTP, so across an untrusted network put a TLS proxy in front (cards then name the address the proxy forwards, via `X-Forwarded-Proto`/`X-Forwarded-Host` from a proxy on the same machine, which is the address a caller's `remoteAgent` card check expects) or use an SSH tunnel. A proxy needs the token too: without one, the endpoints answer only requests whose `Host` is `localhost`, `127.0.0.1` or `[::1]`, and refuse calls from browsers. `--a2a-agent <name>` (repeatable) hosts only the named agents, and `--a2a-port` changes the port (default: the MCP port + 1).

See [Security — `fuseraft serve` trust model](security.md#fuseraft-serve-trust-model) for what the token does and doesn't protect.

---

## Not yet supported

One daemon serves one working directory — there's no multi-tenant mode for several projects behind a single process. `--a2a-isolate` gives A2A callers a clone each, of that one project. Results of MCP-dispatched tasks that finished before a restart aren't kept, so `get_result` for one returns unknown afterwards; its session history still has the outcome. The A2A endpoints host individual agents, not the whole team as one agent, and don't stream. `--socket` is Unix-domain only; there's no Windows named-pipe equivalent yet, so on Windows attach over `--url`. Browser clients can't attach directly, since they can't send the token and an `Origin` header is refused.

---

## See also

- [CLI Reference — `fuseraft serve`](cli-reference.md#fuseraft-serve) and [`fuseraft attach`](cli-reference.md#fuseraft-attach) — every flag and the full MCP tool signatures
- [Wire Protocol](protocol.md#live-sessions) — the attach socket's JSONL events, for building your own client
- [Security — `fuseraft serve` trust model](security.md#fuseraft-serve-trust-model) — the unauthenticated MCP endpoint, the A2A token, unattended policy, approval routing
- [Configuration — `remoteAgent`](configuration.md) — the caller's side of an A2A agent
- [Scripting & Automation — dispatch into a resident daemon](scripting.md#or-dispatch-into-a-resident-fuseraft-serve-daemon) — using `serve` instead of shelling out to `fuseraft run` per event
- [CLI Reference — `fuseraft objective`](cli-reference.md#fuseraft-objective) — creating and tracking the objectives `--auto-objective` runs
- [MCP Integration](mcp.md) — connecting fuseraft *out* to other MCP servers (the other direction from this page)
- [Design](design.md#18-the-fuseraft-serve-daemon) — architecture rationale: why the queue is serialized, why the socket path is hashed, why approval and broadcast are split
