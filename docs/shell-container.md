---
title: "Shell in a Container"
description: "Run every shell command the agent makes in a disposable podman or docker container, with your project mounted and no network, so a bad command can't reach the rest of your machine."
---

The REPL's sandbox keeps the file tools inside your project, but a shell command runs as you: `rm -rf ~`, a stray `curl | sh`, or a test that writes to `~/.config` can reach anything you can. With the shell in a container, every command the agent runs goes to a container that sees only your project.

```bash
fuseraft repl --sandbox container --sandbox-image mcr.microsoft.com/dotnet/sdk:10.0
```

```
│ Shell:    in a container · mcr.microsoft.com/dotnet/sdk:10.0 · no network │
```

## Without a container: `--sandbox os`

*Added in v1.54.0.* On Linux and macOS, `--sandbox os` (or `fuseraft settings set repl.sandbox os`) runs each shell command on your machine under the operating system's own sandbox, with no image to pull: bubblewrap (`bwrap`) on Linux, Seatbelt (`sandbox-exec`) on macOS.

```
│ Shell:    OS sandbox · bubblewrap · writes only here · no network │
```

- **Writes** go only to the project, `--include` folders and temp. Everything else is read-only (`touch ~/x` fails with "Read-only file system"). On Linux, `/tmp` is the command's own.
- **Secrets are hidden**: `~/.ssh`, `~/.gnupg`, `~/.aws`, `~/.azure`, `~/.config/gcloud`, `~/.kube`, `~/.docker`, `~/.config/gh`, `~/.password-store`, browser profiles and keyrings, plus `~/.netrc`, `~/.npmrc`, `~/.pypirc`, `~/.git-credentials` and fuseraft's own key and settings. On Linux the session bus is hidden too; on macOS, the keychain service is. Without them a command can't ask for stored keys.
- **No network** unless you add `--sandbox-network` (or `repl.sandboxNetwork`).
- Your tools, compilers and package caches are all there, read-only, so a build that doesn't need the network works as it does outside.
- A command is stopped when it times out or you cancel the turn. If fuseraft itself is killed, a command that's still running carries on, as it would without the sandbox.

It covers the same tools as the container (the next table) and is a second layer on top of the path sandbox, not a replacement for approvals. On Linux it needs the `bubblewrap` package; `fuseraft repl --sandbox os` says so if it's missing. It isn't available on Windows.

## What runs where

| In the container | On your machine |
|------------------|-----------------|
| `shell_run`, `shell_run_script`, `shell_run_background` | File tools (`read_file`, `write_file`, `patch_file`, …), still behind the path sandbox |
| Probe tools (`probe_code`, `assert_output`, …) | Git and Search tools |
| `shell_which`, `shell_set_env` / `shell_get_env` | `!command` typed by you in the REPL |
| Sub-agents' shell commands | MCP servers |

Your project is mounted at the same path inside the container, so paths in errors and test output match the ones on your machine, and files the commands write are owned by you. `--include` folders are mounted too. Anything else (your home directory, `~/.ssh`, other projects) doesn't exist in the container. `rm -rf ~` there removes the container's own home, `/tmp/fuseraft-home`.

The container has **no network** unless you ask for one with `--sandbox-network`. Without one, a build can use only what's already inside the project (`node_modules`, a virtualenv, `vendor/`) or the image. Package caches in your home directory, such as `~/.nuget/packages` or `~/.m2`, aren't mounted, so a build that restores from one needs `--sandbox-network` or an image that already has its packages.

Environment variables from your shell aren't passed in: API keys and tokens in your environment never reach a command. `shell_set_env` sets a variable for the session's later commands.

## The image

fuseraft doesn't guess your project's language. The image is, in order:

1. **The one you configure**: `--sandbox-image`, `repl.sandboxImage`, or `shellContainer.image` in a team file.
2. **Your project's dev container**: the `image` in `.devcontainer/devcontainer.json` (or `.devcontainer.json`), the file VS Code, Codespaces and JetBrains already use to describe a project's tools. A dev container built from a Dockerfile or Compose file isn't supported; configure an image instead.
3. **A general image**, `docker.io/library/buildpack-deps:bookworm`: git, make, a C compiler and common libraries, but no language toolchains such as a JDK, .NET or Node. The session says so when it starts, and `/sandbox` repeats it.

Commands run as your user, not root, so the agent can't install a missing toolchain with `apt-get`; choose an image that has what your project needs. The image needs `sh`, and `bash` is used when it has it. Short names are read as docker reads them: `node:20` is `docker.io/library/node:20`.

The image is pulled the first time it's needed, which can take a minute; the REPL says when a pull starts. The container starts in the background as the session opens, so it's usually ready by the first command.

## Commands

```bash
fuseraft repl --sandbox container                         # commands in a container, no network
fuseraft repl --sandbox container --sandbox-network       # with a network
fuseraft repl --sandbox container --sandbox-image node:20 # your own image
```

`/sandbox` shows what's confined and how:

```
› /sandbox
Files:  confined to /home/me/shop
Shell:  runs in a container, running (podman container fuseraft-sandbox-c04fd2fbec45)
  Image:   mcr.microsoft.com/devcontainers/dotnet:10.0 (.devcontainer/devcontainer.json)
  Network: off
  Mounted: /home/me/shop at the same paths; anything else is the container's own.
```

To make it the default for every session:

```bash
fuseraft settings set repl.sandbox container
fuseraft settings set repl.sandboxImage docker.io/library/node:22   # optional
fuseraft settings set repl.sandboxNetwork true                      # optional
fuseraft settings set repl.sandboxRuntime docker                    # optional: podman is tried first
```

`--yolo` turns off the approval prompts and the path sandbox, but not the container: commands still run in it.

Editors connected with [ACP](acp.md) take the same flags: `fuseraft acp --sandbox container`.

## Agent teams

In a team file, `security.shellContainer` puts every agent's shell in one container for the run:

```yaml
security:
  fileSystemSandboxPath: .
  shellContainer: {}            # the dev container's image, or the general one; no network
```

```yaml
security:
  shellContainer:
    image: docker.io/library/node:22
    network: true
    runtime: podman             # or docker; default: podman if installed, else docker
```

The workspace is `fileSystemSandboxPath`, or the folder the run starts in. Gates see the container's commands like any other: `commandSucceeded: npm test` passes when `npm test` exited 0 in the container, and `ChangeTracker` records the files they changed.

## Lifecycle and failures

- One container per session, started with the session and removed when it ends, along with anything still running in it.
- **A session that crashes leaves its container behind, and a later session removes it only if it can prove the container is one it may remove.** A fuseraft that starts a container registers in `~/.fuseraft/run/owners/` and holds a lock there until it exits. It labels the container with its registration and a key for this machine and its process namespace. A later session removes a container only when all of these hold:
  - the label names this machine and namespace;
  - the registration is in its own `~/.fuseraft`;
  - it can take that registration's lock, which only a dead owner releases.

  A fuseraft that exits without removing its container (the runtime refused, say) keeps its registration, so a later session removes that container the same way. It gives up its registration only when every container it started is gone.

  It never removes a container started on another machine, in another container sharing your container runtime, or by another user. It never removes one whose label it can't read. A container an older fuseraft started is named once for you to remove (`podman rm -f <name>`), since fuseraft can't tell whether it's still in use. *Changed in v1.65.0*: earlier releases removed any container whose owning process they couldn't find, including ones that belonged to a live fuseraft elsewhere.
- A timeout, Ctrl+C, or `shell_kill_job` stops the command inside the container, not just the client that started it.
- If the container can't start (no podman or docker, an image that can't be pulled), commands fail with the reason. **They never fall back to running on your machine.**
- Adding a folder with `--include` or a sandbox grant restarts the container with it mounted, once no command or background job is running.

The container has no memory or CPU limits; use your runtime's defaults or an image of your own if you need them.

## Requirements

- **podman** (rootless works) or **docker** on `PATH`. With podman, files keep your user id through `--userns=keep-id`; with docker, commands run as your user id.
- **Linux or macOS.** On Windows, run fuseraft in WSL; `--sandbox container` is an error on native Windows.
- SELinux hosts work without relabelling your files (the container runs with `label=disable`).

Workspace paths that contain `,` or `:` can't be mounted and are refused.

## See also

- [Security & Sandbox](security.md): the path sandbox, deny rules and shell policy, which still apply.
- [CodeExecution](security.md#docker-containment-codeexecution-plugin): a fresh container per snippet, for running code that doesn't need your project.
