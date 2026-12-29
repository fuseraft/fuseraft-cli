# fuseraft

[![CI](https://github.com/fuseraft/fuseraft-cli/actions/workflows/ci.yml/badge.svg)](https://github.com/fuseraft/fuseraft-cli/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/fuseraft/fuseraft-cli)](https://github.com/fuseraft/fuseraft-cli/releases)
[![License: MIT](https://img.shields.io/github/license/fuseraft/fuseraft-cli)](LICENSE.md)
[![GitHub stars](https://img.shields.io/github/stars/fuseraft/fuseraft-cli?style=social)](https://github.com/fuseraft/fuseraft-cli/stargazers)

<img src="docs/.assets/fuseraft-banner.png" alt="fuseraft — model-agnostic coding agent">

**A coding agent for your terminal that works with any model, and asks before it changes anything.**

Run `fuseraft` and chat with a model that reads and edits your files, runs commands, searches your code and uses git. Bring your own key, or run a local model. When one agent isn't enough, run a team of them that has to prove its work before handing off.

```bash
curl -fsSL https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/install.sh | bash
fuseraft
```

**[Documentation](https://fuseraft.ai/fuseraft-cli/)** · [Getting started](https://fuseraft.ai/fuseraft-cli/getting-started/) · [Releases](https://github.com/fuseraft/fuseraft-cli/releases)

<img src="docs/.assets/fuseraft-demo.gif" alt="fuseraft working a support ticket: it reads the ticket and the code, finds a float-truncation bug that billed a customer a cent short, shows each edit as a diff for approval, adds a regression test, runs the tests, commits the fix with a written message, and the commit shows up in !git log">

## Why fuseraft

- **Your model, your key.** Anthropic, OpenAI, xAI, Google, Mistral, DeepSeek, Azure, Ollama, or any OpenAI-compatible endpoint. Switch mid-chat with `/model`. Keys live in your OS keychain, not a dotfile.
- **Asks before it acts.** Shell commands, file writes and git changes wait for your approval, with a diff for every edit, and the agent can't leave the directory you started in.
- **Teams that prove their work.** Define multi-agent teams in YAML, no code required. Before any handoff, deterministic gates check the evidence: files on disk, test exit codes, tool-call records. No model grades another model's homework.
- **One binary, no runtime.** Self-contained builds for Linux, macOS (Intel and Apple silicon) and Windows. `fuseraft update` keeps it current.
- **Wherever you work.** In the terminal, in [VS Code](https://marketplace.visualstudio.com/items?itemName=fuseraft.fuseraft) ([Open VSX](https://open-vsx.org/extension/fuseraft/fuseraft) too), in the browser with [fuseraft-web](https://fuseraft.ai/fuseraft-web/), or as a daemon other agents send work to over MCP.

Open source under MIT, built on [Microsoft Agent Framework](https://github.com/microsoft/agent-framework).

## Install

Prebuilt binaries are self-contained; you don't need .NET.

```bash
# Linux / macOS (end with `bash -s -- --system` to install to /usr/local/bin)
curl -fsSL https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/install.sh | bash
```

```powershell
# Windows
irm https://raw.githubusercontent.com/fuseraft/fuseraft-cli/main/install.ps1 | iex
```

Or download an archive from [Releases](https://github.com/fuseraft/fuseraft-cli/releases). `fuseraft update` keeps it current, and `fuseraft uninstall` removes it (add `--purge` to remove your data and saved keys too).

## Chat in your terminal

```bash
fuseraft              # start a chat in the current directory
fuseraft --resume     # pick up the last chat here
```

No config file needed: a setup wizard picks a provider and model on first run, and stores the key in your OS keychain.

- **Safe by default.** Commands, file writes and git changes ask first, with a diff for every edit, and the agent is confined to the directory you started in. `--yolo` turns both off.
- **Sessions you can come back to.** Every chat is saved; `/sessions` resumes one, `/fork` branches one, `/rewind` and `/undo` step back.
- **Plans, sub-agents and goals.** `/plan` and `/execute` for multi-step work, sub-agents for exploring the codebase, `/goal` to keep going until a goal is met.
- **Memory, skills and MCP.** It remembers what it learns across chats, loads portable skill packages, and connects to MCP servers (`/mcp add`). `fuseraft extensions add` installs a team's bundle of skills, commands and servers from a git URL.
- **Scripts and CI.** `fuseraft exec "fix the failing test"` runs one task and exits, with `--approve` deciding what may run unasked and `-o json` for pipelines. `fuseraft doctor` checks a setup.
- **Switch models mid-chat** with `/model`; `/help` lists every command.

More in the [REPL guide](https://fuseraft.ai/fuseraft-cli/repl/).

## Agent teams

`fuseraft run` drives a team of agents defined in YAML. Each one has its own model, instructions and tools, and gates block a handoff until the evidence exists: a brief on disk, the files the agent said it wrote, a passing test run.

```bash
fuseraft init --template swe         # Planner → Developer → Tester → Reviewer, gated on evidence
fuseraft run -c .fuseraft/config/orchestration.yaml "Add JWT auth to the API"
fuseraft run --resume                # continue the last unfinished session
```

```mermaid
flowchart LR
    Preflight --> Planner
    Planner -->|"brief written"| PlannerCritic
    PlannerCritic -->|"brief approved"| Developer
    PlannerCritic -.->|"brief rejected"| Planner
    Developer -->|"files written · verify passes"| Tester
    Tester -->|"test report"| Reviewer
    Tester -.->|"a test fails"| Developer
    Reviewer -.->|"needs fixing"| Developer
    Reviewer -->|"approved"| Done(["✓ Done"])
```

Teams run as a flow of gated steps: in sequence, with loops and parallel branches, under a manager agent that hands out the work, or as generator-and-critic pairs. Work over a list of items fans out, one agent per item, and joins. Every turn is checkpointed. `fuseraft init --list-templates` shows the other starting points: `solo`, `brownfield`, `research`, `debate`, `manager` and `governed-agent`. A team can include agents fuseraft didn't build, such as Claude Code, under fuseraft's policy, gates and audit log ([Governing other agents](https://fuseraft.ai/fuseraft-cli/external-agents/)).

### Build and share your own templates

A template is a folder with a team file in it, and with `{{model}}` and any variables you declare filled in when someone runs `fuseraft init`. Commit it to `.fuseraft/templates/` and everyone working in the repo sees it in the wizard, or share it as a git repo:

```bash
fuseraft templates validate ./review-team        # check that it renders and loads
fuseraft templates add ./review-team             # install it for yourself
fuseraft init --template review-team --var ticket=SHOP-12
```

See [Templates](https://fuseraft.ai/fuseraft-cli/templates/) for the format, and [Variables & Special Strings](https://fuseraft.ai/fuseraft-cli/variables/) for every placeholder fuseraft understands.

Start with [Configuration](https://fuseraft.ai/fuseraft-cli/configuration/), [Flows](https://fuseraft.ai/fuseraft-cli/strategies/) and [Gates](https://fuseraft.ai/fuseraft-cli/validators/).

## Run it as a daemon

`fuseraft serve` keeps an agent team running and waiting for work. Other agents dispatch tasks to it over MCP; people attach with `fuseraft attach`, locally or from another machine over TLS with per-client tokens. Approvals go to whoever sent the task, and unattended changes are denied unless you allow them.

```bash
fuseraft serve
fuseraft attach    # from another terminal
```

See [Serve (daemon mode)](https://fuseraft.ai/fuseraft-cli/serve/).

## Beyond the terminal

- **[fuseraft for VS Code](https://github.com/fuseraft/fuseraft-vscode)** puts the same chat in a panel beside your editor, with native diff tabs for approvals.
- **Zed, JetBrains IDEs and other ACP editors** run fuseraft chats through `fuseraft acp`, with approvals as permission prompts and edits as diffs. See [Editors (ACP)](https://fuseraft.ai/fuseraft-cli/acp/).
- **[fuseraft-web](https://fuseraft.ai/fuseraft-web/)** runs fuseraft in the browser for a team: an account per person, shared approvals, and daemons on other machines.

<img src="docs/src/assets/zed-approval.png" alt="fuseraft in Zed's agent panel, asking to apply a patch to receipts.py, with the diff and Allow, Always allow and Deny buttons">

All three drive the CLI through its versioned [wire protocol](https://fuseraft.ai/fuseraft-cli/protocol/), which you can use from your own scripts too (see [Scripting](https://fuseraft.ai/fuseraft-cli/scripting/)).

## Building from source

Requires the [.NET 10 SDK](https://dot.net).

```bash
./build.sh      # Linux / macOS; builds, runs the tests, and puts the binary in ./bin/
.\build.ps1     # Windows
```

## Contributing

Bug fixes, plugins, config examples and docs are all welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), or pick up a [good first issue](https://github.com/fuseraft/fuseraft-cli/labels/good%20first%20issue).

If fuseraft is useful to you, a ⭐ on this repo is the easiest way to help other people find it.

## License

[MIT](LICENSE.md)
