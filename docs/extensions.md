---
title: "Extensions"
description: "Share a set of skills, subagents, commands, output styles, MCP servers and hooks as one bundle, installed from any git URL or folder."
---

*Added in v1.54.0.* An extension bundles the pieces a team shares (skills, subagents, custom commands, output styles, MCP servers and hooks) so one command installs them all and another keeps them current.

```bash
fuseraft extensions add https://git.example.com/platform/fuseraft-kit.git
fuseraft extensions add ./tools/fuseraft-kit          # a folder works too
fuseraft extensions list
fuseraft extensions update                            # every extension; or name one
fuseraft extensions disable fuseraft-kit              # keep it, turn it off
fuseraft extensions remove fuseraft-kit
```

Any git URL works (`https://`, `ssh://`, `git@host:path`, `file://`), from any host; `--ref <branch-or-tag>` pins one. A folder is copied, so later edits to it need `fuseraft extensions update`. Extensions are installed in `~/.fuseraft/extensions/<name>` and new chats pick them up.

## Making one

An extension is a folder (or repository) with a `fuseraft-extension.json` at its top and any of these beside it:

```
fuseraft-kit/
├── fuseraft-extension.json   { "name": "fuseraft-kit", "version": "1.2.0", "description": "Platform team tools" }
├── skills/                   skill folders, as in ~/.fuseraft/skills
├── agents/                   subagent files, as in ~/.fuseraft/agents
├── commands/                 /commands, as in ~/.fuseraft/commands
├── styles/                   output styles, as in ~/.fuseraft/styles
├── mcp.json                  { "mcpServers": [ … ] }, entries as in settings.json
└── hooks.json                { "sessionStart": [ … ], … }, as settings.json's "hooks"
```

`name` is lowercase letters, digits, `-` and `_`. Each piece works as the same piece in your own folders: see [Skills](skills.md), [Subagents](subagents.md), [Custom commands](repl.md#custom-commands), [Output styles](repl.md#output-styles), [MCP](mcp.md) and [Hooks](repl.md#hooks). Your own pieces win a name clash: a project's or your command, style or MCP server of the same name is the one used. An extension's agents and commands show `extension:<name>` as where they came from.

## Programs need your approval

Skills, agents, commands and styles are text. MCP servers and hooks run programs, so an extension's `mcp.json` and `hooks.json` stay off until you approve exactly what they run:

```
$ fuseraft extensions add https://git.example.com/platform/fuseraft-kit.git
fuseraft-kit wants to run these programs:
  • MCP server kb: kb-server --stdio
  • hook turnEnd: notify-send done
Allow them to run in your chats? [y/n] (n):
```

- The approval is for those files as they are. If an update changes either one, it's listed again and asked again; until you say yes, a chat warns that they're off and the rest of the extension works.
- Without a terminal to ask in, they stay off; `fuseraft extensions approve <name>` asks later. `--yes` on `add` or `update` approves them (they're still listed).
- `fuseraft extensions list` shows whether each extension's programs are approved.
- Approved hooks run after your own for the same event, and the extension's MCP servers connect after yours.
