---
title: "Editors (ACP)"
description: "fuseraft acp serves the Agent Client Protocol over stdio, so Zed, JetBrains IDEs and other ACP editors can run fuseraft chats."
---

`fuseraft acp` lets an editor that speaks the [Agent Client Protocol](https://agentclientprotocol.com) (ACP) run fuseraft. Zed and JetBrains IDEs are examples. The editor starts `fuseraft acp` and talks to it over stdio. Each thread you open in the editor is a fuseraft REPL chat, with the same tools, approvals, sandbox, memory, skills and MCP servers as `fuseraft repl` and the VS Code panel.

![fuseraft in Zed's agent panel, asking to apply a patch to receipts.py, with the diff and Allow, Always allow and Deny buttons](src/assets/zed-approval.png)

fuseraft needs a model set up first: run `fuseraft repl` once in a terminal, which asks for a provider, key and model if none are set.

## Zed

In Zed, open the Agent settings, go to **External Agents**, choose **Add Agent**, then **Add Custom Agent**. Or add the entry to `settings.json` yourself:

```json
{
  "agent_servers": {
    "fuseraft": {
      "type": "custom",
      "command": "fuseraft",
      "args": ["acp"],
      "env": {}
    }
  }
}
```

Start a thread with fuseraft from the Agent Panel's new-thread menu. To see the messages between Zed and fuseraft, run **dev: open acp logs** from the command palette.

## JetBrains IDEs

In the AI Chat tool window, open the **⋯** menu and choose **Add Custom Agent**. This opens `~/.jetbrains/acp.json`. Add fuseraft under `agent_servers`:

```json
{
  "agent_servers": {
    "fuseraft": {
      "command": "/full/path/to/fuseraft",
      "args": ["acp"]
    }
  }
}
```

Use the full path to `fuseraft` (`which fuseraft` shows it), because the IDE may not start fuseraft with your shell's `PATH`. Restart the IDE if fuseraft doesn't appear in the list of agents.

## Options

Options after `acp` apply to every chat the editor opens. Put them in `args`:

| Option | |
|--------|---|
| `--model <id>` | The model to use instead of the configured default. |
| `--plugins <list>` | Optional plugins to turn on, as for `fuseraft repl --plugins`. |
| `--yolo` | No approval prompts and no sandbox. Not recommended in an editor. |

For example, `"args": ["acp", "--model", "claude-sonnet-4-6"]`.

## What the editor shows

| In fuseraft | In the editor |
|-------------|---------------|
| The reply and the model's reasoning | Streamed message and thinking |
| A tool call and its output | A tool card with its kind (read, edit, execute, search, …), its input and the files it touches |
| `write_file` and `patch_file` | The tool card shows the edit as a diff |
| The `todo_write` list, or a `/plan` | The thread's plan |
| An approval prompt | A permission request (see below) |
| Slash commands | The editor's `/` command menu |
| Warnings and errors | Quoted lines in the reply |

![A finished fuseraft turn in Zed: the test run, the patch shown as a diff, and the reply explaining the fix, with the edited file open beside it](src/assets/zed-done.png)

### Approvals

When fuseraft would ask before a shell command, a file write, or another tool call that changes something, the editor shows a permission request. A file write shows its diff. When an [approval policy](cli-reference.md#approval-policy-hitl-smart-hitl-policy) asked instead of letting the call through, its reason is shown too.

| Option | Same as answering in the REPL |
|--------|-------------------------------|
| Allow | yes |
| Always allow | always (shown only when fuseraft offers it) |
| Deny | no |
| Never allow | never (shown only when fuseraft offers it) |

"Always" and "never" answers are saved the same way as in the REPL, so they also apply in the terminal and in VS Code. `/approvals` lists and clears them.

### MCP servers

MCP servers the editor passes when it opens a thread are added to that chat for the session, the same as servers from `FUSERAFT_MCP_SERVERS` ([MCP](mcp.md)). stdio, HTTP and SSE servers are all supported. They're never saved. Your saved servers (`/mcp add`) connect as well.

### Reopening a thread

When the editor reopens a thread, fuseraft resumes that chat, as `fuseraft repl --resume <id>` does. It sends back the whole conversation, with each message and tool call, so the editor can show it again. The thread's ID is the fuseraft session ID, so the chat also appears in `fuseraft sessions --repl`.

### Stopping

The editor's stop button cancels the turn the same way Ctrl+C does in the REPL. If an approval is waiting when you stop, it's denied.

## Limits

- **One editor thread is one chat.** `/clear`, `/switch`, `/fork switch`, `/exit` and `/quit` would move the thread to a different chat or end it, so they aren't available. Start a new thread instead. `/fork` without `switch` still works.
- **No questions.** ACP v1 can't ask you a question with a list of answers, so the model isn't given the `ask_user` tool. If a command asks a question anyway, it's skipped and the reply says so.
- **One prompt at a time per thread.** A second prompt sent while one is running is refused. Messages you type during a turn aren't added to it, as they would be in the VS Code panel.
- The editor's own file system and terminal aren't used. fuseraft reads and writes files and runs commands itself, inside its sandbox, the same as in the REPL.

## Troubleshooting

- **The thread fails to start with "The keychain didn't answer within 15 seconds".** fuseraft reads your API key from the system keychain, and a locked login keyring holds the lookup until it's unlocked. Unlock it, or run `fuseraft repl` once in a terminal to see what it asks for, then retry the thread.
- **Any other start failure.** Run `fuseraft repl` in the same folder: the editor starts the same REPL. In Zed, **dev: open acp logs** shows each message, and fuseraft's own logs are in the editor's agent logs.

## How it works

`fuseraft acp` doesn't have its own chat loop. For each thread it starts `fuseraft repl --vscode`, the same process the VS Code panel and fuseraft-web run, and translates between ACP and that process's [JSON bridge](protocol.md#live-sessions). Each thread runs in its own process, so threads don't share state. A thread's process ends when the editor disconnects, and its chat is saved.

fuseraft speaks ACP protocol version 1. Errors and logs go to stderr, which the editor keeps in its agent logs.
