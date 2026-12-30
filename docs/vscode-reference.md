---
title: "VS Code Reference"
description: "Every view, command, keybinding, and setting in the fuseraft VS Code extension, plus troubleshooting."
---

The fuseraft extension's sidebar views, commands, keybindings, and settings, and what to do when something doesn't work. For a tour, start with [VS Code Extension](vscode.md).

---

## The sidebar

The fuseraft icon in the activity bar opens four views.

![The fuseraft sidebar: two chats, two memories (money_math and test_command), two skills (release-notes and sql-review), and two MCP servers, orders and linear, which is off](src/assets/vscode-sidebar.png)

**Chats** lists your chats in this workspace, newest first: those started in one of its folders, from the panel or from `fuseraft repl` in a terminal.

- **Click** one to go to its tab, or to resume it in a new tab if it isn't open. Its last few turns are replayed. Open chats are marked **open**.
- **Names:** each chat is named from its first prompt and reply (`fuseraft settings set repl.autoTitle false` turns that off). Rename one with **F2**, the right-click menu, or `/title <name>` in the chat. An empty name goes back to the generated one.
- **Right-click** for **Rename Chat**, **Export to Markdown…**, and **Delete Chat**. The export saves your messages and each reply with the tools it used, and leaves out the system prompt, tool output, and code the panel attached.
- **The title bar** has **+** (New Chat) and refresh. Its **…** menu has **Update CLI** and **Configure fuseraft**.

**Memory** shows what the agent has remembered from your chats, grouped by type. Click an entry to open it; right-click to delete one or all of them. See [Context Management](context-management.md#layer-2-persistent-memory-pipeline-injected).

**Skills** lists reusable instructions the agent can load when it needs them. Click one to open its `SKILL.md`; **+** adds one and right-click removes it. See [Skills](skills.md).

**MCP Servers** lists the MCP servers every new chat connects, with each one's URL or command; a server that's switched off is shown as *off*. **+** runs `/mcp add` in the chat, which asks for the details. Each server's buttons and right-click menu run the chat's own `/mcp` commands for it: **Reconnect**, **Remove**, **Turn On** and **Turn Off**, **Log In** and **Log Out** for an OAuth server, and **Show Server Log** for one that runs as a command. A server listed as *provided by the launcher* comes from `FUSERAFT_MCP_SERVERS` in the environment VS Code was started with: it can be reconnected here, but not removed. See [MCP](mcp.md).

Chats, memories, skills, and MCP servers live in the fuseraft home directory, `~/.fuseraft` by default (see `fuseraft.homeDir` below).

---

## Commands

Most are in the Command Palette under **fuseraft:**. The ones marked _menu_ act on what you right-clicked, so they're only in menus.

| Command | What it does |
|---------|--------------|
| **Open Chat** | Show the chat that's waiting on you or the one you used last, or start one with the configured model |
| **New Chat** | Open a new chat in a tab of its own, beside the open ones |
| **Resume Chat** | Pick any saved chat, from any folder, and resume it |
| **Rename Chat** _(menu)_ | Rename a chat: right-click it in **Chats**, or press **F2** |
| **Delete Chat** _(menu)_ | Delete a saved chat |
| **Export to Markdown…** _(menu)_ | Save a chat as a Markdown file |
| **Add to Chat** | Add the editor's selection, or its file, to the message you're writing |
| **Add File to Chat** _(menu)_ | Attach files or folders: right-click them in the Explorer, or an editor tab |
| **Fix with fuseraft** _(quick fix)_ | On an error or warning: puts the problem and its surrounding code in the prompt |
| **Configure fuseraft** | Open the [setup screen](vscode-setup.md) |
| **Install CLI** / **Update CLI** | Install the CLI, or update it to the latest release, in a terminal |
| **Remove CLI** | Delete the CLI the extension runs, so you can install a fresh one. Your chats, settings and keys are kept |
| **Uninstall fuseraft…** | Remove the CLI, or the CLI and all its data, then optionally this extension. See [Uninstalling](vscode.md#uninstalling) |
| **Set Binary Path** | Point at a `fuseraft` that isn't on your `PATH` |
| **Set Home Directory** | Use a fuseraft home other than `~/.fuseraft` |
| **Refresh Chats** / **Refresh Memory** / **Refresh Skills** | Reload a sidebar view |
| **Delete Memory** / **Delete All Memories** | Delete one memory entry, or all of them |
| **Add Skill** / **Remove Skill** | Add or remove a skill |

## Keybindings

| Key | Command | Where |
|-----|---------|-------|
| **Ctrl+Shift+Alt+F** (**Cmd+Shift+Alt+F**) | Open the chat, or go back to your file from it | Anywhere |
| **Ctrl+Shift+Alt+A** (**Cmd+Shift+Alt+A**) | Add to Chat | The editor |
| **F2** | Rename Chat | The **Chats** view or the chat panel |

Change them in **Keyboard Shortcuts** by searching for `fuseraft`. The panel's own keys are listed in [Chat Panel — Keyboard shortcuts](vscode-chat.md#keyboard-shortcuts).

## Settings

| Setting | Default | Description |
|---------|---------|-------------|
| `fuseraft.binaryPath` | `fuseraft` | Path to the fuseraft binary. Set an absolute path if it isn't on your `PATH`. |
| `fuseraft.homeDir` | _(blank)_ | The fuseraft home directory; `~/.fuseraft` when blank. The same as the CLI's `FUSERAFT_HOME`. |
| `fuseraft.notifications` | `true` | Notify you when a reply finishes, or an approval or question is waiting, while you're away from the panel. |
| `fuseraft.includeActiveFile` | `true` | Name the file you're working in, and the lines you've selected, with each message. |

Everything else — model, provider, sampling, REPL behaviour, MCP servers — is the CLI's configuration, shared with the terminal. **fuseraft: Settings** edits it in a panel, including a **Tools** section for the tools new chats start with. See [`fuseraft settings`](cli-reference.md#fuseraft-settings).

![The Tools section of fuseraft settings: a switch for each tool category, with counts such as Git 9/9, and the optional Extended category off](src/assets/vscode-settings-tools.png)

---

## Troubleshooting

**"fuseraft CLI not found."** The notification offers **Install**, **Set Binary Path**, and **Check again**. If you installed it and it still isn't found, VS Code may have started before the installer updated your `PATH`: restart VS Code, or set `fuseraft.binaryPath` to the binary's full path.

**A new chat opens the setup screen.** No model is configured yet. Finish [setup](vscode-setup.md) and choose **Start a Chat**.

**The chat ends straight away with an error and an Open Setup button.** The CLI exited before the chat was ready, usually because of a missing API key or a CLI that can't be started. The error says which. For a key, use **Open Setup**; for the CLI, **fuseraft: Set Binary Path**.

**"No API key available for model …"** The CLI has no key for the server this chat is using. Since CLI 1.17.0, keys are kept per server, so after switching providers or pointing at a new endpoint, save a key for it on the setup screen, or from a terminal:

```bash
export FUSERAFT_API_KEY=<your key>
fuseraft keychain --set --endpoint <URL>
```

**Test connection says "Nothing answered at …".** Nothing is listening at that address. For Ollama, check that it's running (`ollama serve`).

**Test connection says the endpoint "doesn't list its models".** Some OpenAI-compatible servers only serve chat completions. Type the model ID and test again.

**Save fails with "Failed to store the API key in the OS keychain".** No keychain is available. On Linux, that usually means no Secret Service is running, or `secret-tool` isn't installed. Put the key in an environment variable and run `fuseraft settings set provider.apiKeyEnvVar <VAR>`. See [Security — API key storage](security.md#api-key-storage).

**The panel shows no thinking, tool lines, or status line.** The CLI is older than the extension expects. Run **fuseraft: Update CLI**.

**A chat is missing from the Chats view.** The view only lists chats started in this workspace's folders. **fuseraft: Resume Chat** offers every saved chat.

**Something else.** The **fuseraft** channel in the Output panel has the extension's log. Report problems on [GitHub](https://github.com/fuseraft/fuseraft-vscode/issues).

---

## Release notes

Each version's changes are in [`CHANGELOG.md`](https://github.com/fuseraft/fuseraft-vscode/blob/main/CHANGELOG.md), which the [Marketplace](https://marketplace.visualstudio.com/items?itemName=fuseraft.fuseraft) and [Open VSX](https://open-vsx.org/extension/fuseraft/fuseraft) listings also show.
