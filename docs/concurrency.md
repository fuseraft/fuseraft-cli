---
title: "Concurrent Team Runs"
description: "How fuseraft keeps many team runs, processes and agents working on one project apart: execution identity, what each scope may see, how state is stored, and who owns a session."
---

Many team runs can work on one project at the same time: several `fuseraft run` processes, a `fuseraft serve` daemon, bot runs, scheduled jobs, evaluation cases, and the bridge processes `fuseraft-web` starts for each session. This page describes how fuseraft keeps them apart, and what they deliberately share.

*Added in v1.65.0.* Earlier releases assumed one active run per project. See [Upgrading](#upgrading) for what changed on disk.

## The assumption this replaces

Before v1.65.0, several parts of fuseraft assumed that a project had one active run:

- The change log and evidence graph were one file per project (`~/.fuseraft/state/<project>/changes.json` and `evidence.json`). Several gate checks picked "this run's" records by reading the file's `activeSessionId`, which named whichever run started last ([#413](https://github.com/fuseraft/fuseraft-cli/issues/413)).
- Compaction, diagnostic corrections and the `Changes` plugin read that shared file without scoping it to the run ([#414](https://github.com/fuseraft/fuseraft-cli/issues/414)).
- The stores were rewritten in place under a lock that only one process could see, and a file that failed to parse was treated as empty ([#415](https://github.com/fuseraft/fuseraft-cli/issues/415)).
- `fuseraft serve` resolved session paths once, at startup, to a session named `default` ([#416](https://github.com/fuseraft/fuseraft-cli/issues/416)).
- The file ledger, which records which files an agent has seen, was one instance per process, keyed only by path ([#417](https://github.com/fuseraft/fuseraft-cli/issues/417)).
- Nothing stopped two processes from driving the same session ([#418](https://github.com/fuseraft/fuseraft-cli/issues/418)).
- An audit chain linked to the tip of another session's chain, which moves while that session runs ([#419](https://github.com/fuseraft/fuseraft-cli/issues/419)).
- Every record ever made in a project was read and rewritten on each write ([#420](https://github.com/fuseraft/fuseraft-cli/issues/420)).

## Execution identity

| Identity | What it is | Created | Lifetime | Carried by |
|---|---|---|---|---|
| **Project** | The working directory's slug (`{project_slug}`) | Derived from the working directory | Permanent | `FuseraftPaths.ProjectSlug` |
| **Session** | One team run: its task, conversation, evidence and audit trail (`{session_id}`) | At `fuseraft run`, a `serve` task, an eval case or an A2A call | Until completed; resumable across processes, with one owner at a time | `ChangeTracker`, `EvidenceStore`, `IntentLog`, `ContractEngine`, `AgentOrchestrator`, each reader's own session id |
| **Team run** | The team executing in a session. A session runs one team, so the team run is identified by the session id and the team's name | With the session | With the session | `OrchestrationConfig.Name` with the session id |
| **Agent** | One agent of the team | At the team's build, from its name | The team run | The agent name, and its DID `did:fuseraft:<name>` for governance |
| **Branch** | One branch of a parallel or fan-out batch: the batch id and the branch's number | When a batch starts | Until the branch's reply is saved | `ChangeTracker.CurrentBranch` (flows with the branch's async context) |
| **Tool invocation** | One tool call | When the model calls a tool | The call | The provider's call id, qualified by session and branch (see below) |

**Session ownership.** A session is driven by the process holding its lease: `~/.fuseraft/sessions/<project>/<session>/owner.lock`, opened exclusively for the life of the run. Who holds it is written beside it, in `owner.json`. The operating system releases the lock when the owning process exits for any reason, a crash or `kill -9` included. So ownership can't go stale, and no timeout needs to guess whether an owner is alive. A second process that tries to run the same session (`--resume`, a `serve` restore, an eval case) is refused, with the owner's pid, host and start time. It never reconciles, writes evidence for, or checkpoints that session.

**Tool-invocation identity.** Providers give tool calls ids, but not all of them keep those ids unique. Some local servers number calls `call_0`, `call_1` within each reply. fuseraft therefore never uses a call id alone as a key across units of work. The change tracker keys a call by its branch and call id. Tool-result evictions belong to one agent in one session, and are dropped when the orchestrator moves to another session.

## What each scope may see

| Information | Scope | Where it lives |
|---|---|---|
| Change log (commands, writes, their output) | Session | `~/.fuseraft/sessions/<project>/<session>/changes.json` |
| Evidence graph | Session | `…/<session>/evidence.json` |
| Intent log, events, audit chain | Session | `…/<session>/intents.json`, `events.jsonl`, `audit-chain.jsonl` |
| Execution state, investigation log | Session | `…/<session>/execution-state.json`, `investigation-log.json` |
| Artifacts that use `{session_id}` (briefs, recon files) | Session | Wherever the team file puts them |
| Work-folder deliverables (`write_file_audit_findings`, `…_research_findings`, `…_ops_plan` and the like) | Project, like the source files | Under the sandbox path |
| Gate decisions and corrections | Session. A gate reads only its own session's records | — |
| Compaction inputs | Session, and bounded | — |
| What an agent has seen of a file (stale-write protection) | Agent, within a branch | The run's file ledger |
| Which tool call a file change belongs to | Branch | The change tracker |
| File version counters (`baseVersion` on `write_file`) | Project: they guard the project's files, whoever writes them | `~/.fuseraft/state/<project>/file_versions.json` |
| Session index (`fuseraft sessions`) | Project | `~/.fuseraft/sessions/index.json` |
| Code interpreter REPL sessions (`repl_start`) | Project, keyed by a random REPL id | `~/.fuseraft/state/<project>/code-repl-sessions.json` |
| The `Changes` plugin in the REPL | Project, on purpose: it lists recent team-run changes for the person working on the project | Reads each session's change log |
| Memory, skills, objectives | Project, on purpose | Unchanged |

A team run never reads another session's change log, evidence graph, intents, execution state or audit entries. Information is shared across sessions only through the project-scoped stores in the table, and each of those is shared deliberately.

## Storage strategy

State is **partitioned by owner**. Each session's records are in its own folder, and only the session's owner writes them. So:

- concurrent runs never write the same session file, and no lock between them is needed for their records;
- a run reads and rewrites only its own history, whatever else has happened in the project;
- a reader can't pick up another run's records by mistake, because they are in another file.

Every store writes through one primitive, `AtomicFile`. It writes to a temporary file beside the target, flushes it, and moves it over the target. A reader sees either the previous complete file or the new one, never a torn write. A process stopped in the middle of a save leaves the last complete file.

Every read-modify-write also holds a lock on a `.lock` file beside the store, which every process respects, for that one update only. For a session's own files only its owner ever takes it, so it is never contended; it matters for the stores that are project-scoped by design (file versions, the session index, code interpreter sessions), which can have writers in several processes.

A file that genuinely fails to parse is **never silently replaced**. It's moved aside as `<name>.corrupt-<timestamp>`, a warning is logged, and the store starts again from empty. The data stays on disk for inspection. The session index is a cache of the checkpoints, so it's rebuilt from them instead.

**Alternatives considered:**

- *One shared file per project with a cross-process lock.* Correct, but every write by every run would serialize on one lock and rewrite every run's history. It doesn't scale and would couple unrelated runs' performance. Rejected as the primary design; kept only for the small project-scoped stores.
- *SQLite.* It would give transactions and indexes, but adds a native library to each platform's build, single-file publishing concerns, and known locking problems on network file systems. Nothing here needs queries across sessions, which is its main advantage. Not needed now. Partitioned files can move to it later without a format change for readers, because every reader goes through the stores.
- *Append-only JSONL logs.* Good for the event and audit logs, which already work that way. The change log and evidence graph are rewritten by resume reconciliation, so whole-file atomic replace suits them better.
- *A process-wide or project-wide lock around runs.* Rejected: it serializes independent runs, which is exactly what must not happen.

## Lifecycle and recovery

- **Start.** A new session creates its folder and takes its lease before it records anything.
- **Resume.** `--resume` takes the lease first. Only while holding it does the run reconcile the session's evidence with its checkpoint (dropping a stopped try's records). A resume can therefore never delete evidence from a live run.
- **Stop, crash or kill.** The lease goes with the process. Evidence and checkpoints are written atomically, so the next owner finds the last complete state.
- **`fuseraft serve`.** Each dispatched task and each A2A call is its own session. Before the task runs, the daemon takes that session's lease and moves every session-scoped component to the task's session: the change log, evidence graph, intent log, events, execution state, investigation log, a new audit chain, the recon artifact writers, the read cache and tool-result store, agent instructions that name `{session_id}`, the build's file ledger (cleared) and the orchestrator's per-session caches (tool-result tombstones, context anchors). Session paths stay templates (`{session_id}`) until a task binds them, and nothing is written before one does. Nothing falls back to a shared `default` session.
- **`fuseraft eval`.** Each case is its own session, with its own build, lease and file ledger.
- **Cleanup.** `fuseraft sessions --cleanup`, `--prune` and `--delete` take a session's lease while they delete it, as a run does, and skip a session whose lease another process holds (`--delete <id>` refuses). So cleanup can't remove a live run, and a resume can't start on a session part way through its deletion.
- **Resume.** `fuseraft run --resume` reads the session again once it holds the lease, and goes on from that. Its owner may have saved more turns or finished between the first read and the lease; a session that finished meanwhile isn't run again.
- **Artifacts in a `serve` build.** Paths that name `{session_id}` (an artifact, the test report) are resolved for each task's session when its run starts: the test-report gate reads that session's report, and the artifact write guard checks that session's files.

### Processes in a `serve` daemon

A `serve` daemon builds its team once and runs every task through that build. What a task starts ends with the task, whether it succeeded, failed, hit its turn limit or stopped on an error, and before its result is reported. The programs that stay are the ones worth keeping warm, and the daemon owns them. Added in v1.65.0.

| What | Owned by | Starts | Ends | Across tasks |
|------|----------|--------|------|--------------|
| MCP servers (`mcpServers`) | the daemon | when it starts | when it stops | One set for every task, on purpose. A server that keeps state between calls keeps it between tasks too. |
| ACP agents (`acpAgent`) | the run | the agent's first turn | when the task ends; a run restarted after compaction stops the last one first | One per task, never inherited |
| Shell commands (`shell_run`, `shell_run_script`) | the call | each call | when it returns; a timeout kills the command and its children | Per call |
| Background jobs (`shell_run_background`) | the session | the call | `shell_kill_job`, or when the task ends (with their children) | Never inherited |
| Variables set with `shell_set_env` | the session | the call | when the task ends | Reach only the session's shell commands: not fuseraft itself, MCP servers, ACP agents or the next task |
| The session temp folder | the session | first use | when the task ends (deleted) | A new folder per task |
| The shell container (`sandbox.shell`) | the daemon | its first command | when it stops; a daemon that starts removes containers a stopped one left | One container, on purpose. Its temp folder is emptied per task; files written elsewhere in it stay. |
| Code execution (`code_run`) | the call | each call (a `--rm` container) | when it returns | Per call. Its REPL sessions are code saved for the project and replayed, not running processes. |

An A2A call is its own session and releases the same way, before it answers. ACP agents aren't hosted over A2A.

**Stopping a daemon.** `SIGTERM` or Ctrl+C stops the running task, then everything in the table: ACP agents get their input closed and, after three seconds, are killed with their children; background jobs and a running command are killed with their children, including ones that ignore `SIGTERM`; MCP servers and the container stop. A daemon killed with `SIGKILL`, or one that crashes, runs none of that. An MCP server or ACP agent that reads its input exits when the input closes, but shell commands and background jobs run detached from the daemon and keep running, as does an agent that stops reading. Stop a daemon with `SIGTERM`; after a crash, look for the commands its last task was running.

## Audit chains

Each session's governance audit chain is its own hash chain. When a session starts, its first entry links to another session's chain by naming that session and the hash of an entry in it. `fuseraft log audit --verify` confirms that the named session's chain **contains** that entry. It doesn't require the entry to still be the chain's last one. So the link verifies whether the other session was still running when the link was made, or was resumed later. A hash that isn't in any sibling chain is still reported.

Entries are appended to a session's chain one at a time, in the order they were hashed, however many threads (parallel branches, governance events, reasoning hooks) log at once. A resume continues the same file: its first entry names the hash of the last entry before it. If a process died part way through writing a line, the resume moves the partial line to `audit-chain.jsonl.torn-<time>` and records a `TornWriteSetAside` entry naming its size and SHA-256, so the chain verifies and the fragment is kept.

Which chain a new session links to is the one most recently written in the project. With sessions running at once that is whichever wrote last, so it isn't deterministic; it is verifiable, because the link names the hash it follows. A fixed order would need a project-wide record every session start writes to, which is the shared state the rest of this design removes.

What the chain doesn't prove:

- There is no anchor outside the machine. Someone who can write `~/.fuseraft` can rewrite a whole chain consistently, or cut entries off its end, and it still verifies.
- A link to a session that was deleted (by `--cleanup`, say) can't be confirmed. `--verify` reports it as unconfirmed, not as a failure.

## Retention

Each session's records live in its own folder, so a run's cost depends only on its own history: a run never reads or rewrites another session's records, however many there are. So nothing has to be pruned for a run to stay fast, and fuseraft deletes nothing on its own.

Removing old sessions is up to you. `fuseraft sessions --cleanup --older-than <age>` removes sessions last updated before the cutoff, folder and all, as in earlier releases, including incomplete ones you have abandoned. It never removes a live session: one whose lease a process holds.

## Invariants

These are checked by tests, several of them across real processes (`ConcurrentSessionsTests`, and `ServeHostSessionRebindTests`, which runs two tasks through one `fuseraft serve`):

1. Two sessions in one project can't see or change each other's evidence, change records, intents, execution state or audit entries.
2. One session's passing command never satisfies another session's gate, and never hides a session's own evidence.
3. Concurrent writers to a project-scoped store never lose a committed update.
4. A write stopped at any point leaves the previous complete file. A file that won't parse is preserved, never silently emptied.
5. At most one process drives a session. A second one is refused before it reads or changes the session's state, and a dead owner's lease is released by the operating system.
6. Within a run, an agent's stale-write protection isn't cleared by another agent or branch touching the same file, and a file change is attributed only to the branch whose call made it. Two runs in one process share no file ledger.
7. Context, compaction and diagnostic messages contain only the current session's records.
8. A `serve` task reads and writes only its own session's state.
9. An audit link verifies after the linked session appends more entries, and a forged link doesn't.
10. A single run on its own behaves as it did before.

## Upgrading

Records written before v1.65.0 are in the project-level `~/.fuseraft/state/<project>/changes.json` and `evidence.json`. When a session from an earlier release is resumed, its own records are copied from those files into its session folder, and the run goes on from there. The old files are no longer written, and `fuseraft sessions --cleanup` leaves them alone. You can delete them once you no longer need to resume sessions from before the upgrade.

## Limitations

- **Filesystems.** The session lease and the stores' read-modify-write lock are operating-system file locks on `owner.lock` and `<file>.lock`: share modes on Windows, `flock` on Linux and macOS. They are released when the holding process exits, however it exits, so a killed owner never needs cleaning up; `owner.json` only says who held the lease last and decides nothing, so a reused process id can't keep a session. Supported: `~/.fuseraft` on a local disk, used by processes on one machine. Not supported: a `~/.fuseraft` shared between machines. On NFS, `flock` works only where the server's lock manager does (and never with `nolock`); on SMB from Linux or macOS, locks may be local to each client. On those, two hosts could both believe they own a session.
- **Windows.** A file can't be replaced while any process has it open, even one that shares it for deletion. A store write, a checkpoint save included, waits out a short read (about a second) and otherwise fails, leaving the previous file whole. Something holding a session's files open for longer (a file indexer, an editor with a lock) makes that session's saves fail.
- **Mixed versions.** A release before v1.65.0 takes no lease and writes the project-level files. Don't run one on a session a newer release is driving.
- **Serve and compaction.** A `serve` build doesn't yet adapt its context policy or reuse cached requests for compaction, as `fuseraft run` does.
- **Serve and shared servers.** A `serve` daemon's MCP servers and shell container serve every task. fuseraft keeps a task's records and processes apart, but not what a server or the container holds.
- Agents of concurrent runs still share the project's working tree. fuseraft keeps their records, gates and context apart, but it doesn't stop two runs from editing the same source file. Use a sandbox path per run, or git worktrees (`fuseraft repl --worktree`, bot worktrees), when runs must not touch each other's files.
