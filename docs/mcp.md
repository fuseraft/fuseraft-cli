---
title: "MCP Integration"
description: "fuseraft-cli supports the Model Context Protocol (MCP). You can connect any MCP server at session startup, and its tools are registered as a plugin that any agent can call."
---

fuseraft-cli supports the [Model Context Protocol (MCP)](https://modelcontextprotocol.io). You can connect any MCP server at session startup, and its tools are registered as a plugin that any agent can call.

> **REPL users:** everything below configures MCP servers for `fuseraft run` via a YAML/JSON config. If you're in `fuseraft repl`, use `/mcp add` instead for an interactive wizard that connects a server on the spot and persists it for future sessions — see [CLI Reference — Connecting an MCP server](cli-reference.md#fuseraft-repl). A project can also list servers for everyone who works on it in `.fuseraft/settings.json`, used once you approve them (see [Project settings](repl.md#project-settings)). With HITL on, the REPL asks before each call to a tool the server doesn't mark read-only (MCP's `readOnlyHint`), showing the call's arguments; tools marked read-only run without asking, like built-in read-only tools.

> **Looking for the other direction?** Everything below is about fuseraft connecting *out* to MCP servers as a client. If you want fuseraft itself to be callable as an MCP server — so another agent can dispatch tasks into a running fuseraft process — see [CLI Reference — `fuseraft serve`](cli-reference.md#fuseraft-serve).

---

## How it works

1. MCP servers are declared in `mcpServers` in the config.
2. At session startup, the orchestrator connects to each server.
3. The server's tool list is fetched and registered as a named plugin under the server's `name`.
4. Agents reference the server name in their `Plugins` list exactly like a built-in plugin.
5. When an agent calls a tool from the MCP plugin, the call is routed to the connected server.
6. When the session ends the connection is closed and any stdio child process is terminated.

---

## McpServerConfig fields

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `name` | string | — | Plugin name exposed to agents. Must be unique. |
| `transport` | string | `"stdio"` | `"stdio"` or `"http"`. |
| `command` | string | — | **stdio only.** Executable to launch (e.g. `"npx"`, `"python"`, `"dotnet"`). |
| `args` | array | `[]` | **stdio only.** Arguments passed to `command`. |
| `env` | object | `{}` | **stdio only.** Additional environment variables for the child process. Values support `${ENV_VAR}` tokens. |
| `workingDirectory` | string | — | **stdio only.** Working directory for the child process. |
| `url` | string | — | **http only.** Endpoint URL (e.g. `"https://mcp.example.com/mcp"`). Supports `${ENV_VAR}` tokens. |
| `headers` | object | `{}` | **http only.** Extra HTTP headers sent with every request — e.g. a static API key or bearer token. Values support `${ENV_VAR}` tokens. |
| `transportMode` | string | `"auto"` | **http only.** `"auto"`, `"streamable-http"`, or `"sse"`. Pin this for a server that only implements one, or when auto-detection is unreliable behind a proxy. |
| `oAuth` | object | — | **http only.** Enables interactive OAuth 2.1 login. See [OAuth login](#oauth-login) below. |
| `enabled` | bool | `true` | `false` keeps the server configured without starting it. An agent that lists it runs without its tools. Added in v1.52.0. |
| `enabledTools` | array | — | Only these of the server's tools are offered, by the server's own tool names (case doesn't matter). Added in v1.52.0. |
| `disabledTools` | array | — | The server's tools that are never offered, applied after `enabledTools`. Added in v1.52.0. |
| `startupTimeoutSeconds` | integer | `60` | Seconds the server gets to start and finish the handshake, 1–3600. A first OAuth login gets at least 5 minutes. Added in v1.52.0. |
| `toolTimeoutSeconds` | integer | — | Seconds one tool call may take, 1–3600. A call that runs longer is abandoned, and the model gets an error saying so. Unset means no limit. Added in v1.52.0. |

A name in `enabledTools` or `disabledTools` that the server has no tool for is reported when it connects (a warning in the REPL, a log line in a run), since it's usually a typo. In the REPL, `/mcp disable <name>` and `/mcp enable <name>` switch a saved server off and on, and the settings tool changes these fields as `mcp.<server>.<field>`, for example `mcp.github.disabledTools`.

---

## Connecting to a production or hosted server

Most hosted MCP servers require authentication. fuseraft-cli supports the two common cases:

### Static header (API key / bearer token)

```yaml
mcpServers:
  - name: RemoteTools
    transport: http
    url: https://mcp.example.com/mcp
    headers:
      Authorization: "Bearer ${MY_SERVER_TOKEN}"
```

`${ENV_VAR}` tokens in `url` and `headers` values are expanded at connect time (same syntax as
`apiProfiles`), so the secret itself never has to live in the config file — set
`MY_SERVER_TOKEN` in your shell or a `.env` your process loads before running fuseraft.
`fuseraft validate` warns if a referenced env var isn't set in the current shell.

**Headers stay on the server's origin.** fuseraft follows HTTP redirects from an MCP server (for
example `/mcp` → `/mcp/`, or `http` → `https` on the same host), but a redirect to a *different*
origin (scheme, host, or port) is followed **without** your configured `headers` — nor
`Authorization`, `Proxy-Authorization`, or `Cookie` — so a compromised server or an open redirect
in front of it can't collect your API key. Once dropped, they aren't re-added if a later hop comes
back to the original origin. Redirects that would downgrade `https` to `http` aren't followed, and
at most 10 hops are followed.

### OAuth login

For a server that requires OAuth 2.1 (the MCP spec's native auth flow), set `oAuth` on the
server entry — most fields are optional, since fuseraft-cli requests dynamic client registration
automatically when the server supports it:

```yaml
mcpServers:
  - name: HostedMcp
    transport: http
    url: https://mcp.example.com/mcp
    oAuth: {}
```

The first time fuseraft connects, it opens your default browser to the server's consent page and
listens on `http://localhost:1179/callback` (configurable via `oAuth.callbackPort`) for the
redirect. Once you approve, the resulting tokens are cached in your OS keychain (macOS Keychain,
GNOME Keyring, or Windows Credential Manager — never plaintext on disk) keyed by server name, so
later sessions reconnect silently until the token is revoked or expires with no refresh token.

If no OS keychain is available, the login still works — the token just isn't persisted, so you'll
be prompted again next process run.

`McpOAuthConfig` fields, all optional:

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `clientId` | string | — | Pre-registered OAuth client ID. Omit to use dynamic client registration. |
| `clientSecret` | string | — | Pre-registered client secret, paired with `clientId`. Supports `${ENV_VAR}`. |
| `scopes` | array | `[]` | OAuth scopes to request. Omit to accept the server's default scopes. |
| `callbackPort` | int | `1179` | Loopback port for the local redirect callback. Change only if it collides with something else. |

In the REPL, `/mcp add` offers the same two options interactively — pick "Header" or "OAuth" when
prompted for authentication after entering the URL.

Once an OAuth server is saved, two more REPL commands manage its login state without needing to
remove and re-add it:

- `/mcp login <name>` — (re)connect it, e.g. after it failed to auto-connect at REPL startup.
  Reuses a still-valid cached token silently; it does not by itself force a new browser prompt.
- `/mcp logout <name>` — clears the cached token and disconnects it, without forgetting the saved
  config. Use this before `/mcp login <name>` to force a fresh browser authorization (for example
  after revoking access on the server side, or to switch which account you're authorized as).

---

## Stdio transport

The most common setup. fuseraft-cli spawns the MCP server as a child process and communicates over stdin/stdout.

```yaml
mcpServers:
  - name: Filesystem
    transport: stdio
    command: npx
    args:
      - "-y"
      - "@modelcontextprotocol/server-filesystem"
      - /home/user/projects
```

```yaml
mcpServers:
  - name: Puppeteer
    transport: stdio
    command: npx
    args:
      - "-y"
      - "@modelcontextprotocol/server-puppeteer"
```

```yaml
mcpServers:
  - name: MyPython
    transport: stdio
    command: python
    args:
      - "-m"
      - my_mcp_server
    workingDirectory: /home/user/my-mcp-server
    env:
      MY_CONFIG_PATH: /etc/myserver.yaml
```

---

## HTTP transport

Connect to a running MCP server over HTTP. By default fuseraft-cli probes the endpoint and picks
the right wire protocol automatically — modern Streamable HTTP or legacy SSE. Set `transportMode`
to pin one explicitly if a server only implements one or auto-detection is unreliable behind a
proxy.

```yaml
mcpServers:
  - name: RemoteTools
    transport: http
    url: http://localhost:8080/mcp
```

For a server that requires an API key, bearer token, or OAuth login, see
[Connecting to a production or hosted server](#connecting-to-a-production-or-hosted-server) above.

---

## Referencing MCP tools from agents

Add the server's `name` to an agent's `tools`:

```yaml
agents:
  Developer:
    tools: [FileSystem, Shell, Puppeteer]
    ...
```

The agent then sees all tools from the Puppeteer server alongside the built-in FileSystem and Shell tools.

Tool names have to be unique, or the provider rejects the request. When a server's tool has the same name as a
built-in tool or another server's tool, it's offered as `<server>_<tool>` instead, such as `Sql_query_database`.
Built-in tools always keep their names. This applies in `fuseraft repl` too.

---

## Deferred tools

Every tool's schema goes out with every request, so a server with dozens of tools costs thousands of tokens
per turn, and the model has to pick from a long list. When an agent's MCP servers bring more than 20 tools,
their schemas are sent only once the model asks for them. This works the same in `fuseraft repl` and for
orchestrated agents:

- The model gets one extra tool, `find_tools`, whose description says how many tools are waiting and on
  which servers. It searches them by keywords, or loads exact names with `select:name1,name2`.
- A loaded tool can be called in the same turn, and stays loaded for the rest of the chat. Resuming a chat
  loads again the tools it already called. `/clear` starts over.
- Built-in tools are never deferred.
- Loading a tool adds it at the end of the tool list, so the cached part of the request breaks once per
  load, not on every request.
- In the REPL, `/tools` marks the tools that are still deferred, and `/context` counts them.
- Approval, change tracking and the sandbox apply to a loaded tool as to any other.
- An orchestrated agent starts with the deferred tools its `instructions` name already loaded, so
  "file each bug with `create_issue`" works on the first call.

Set the threshold in the REPL with `fuseraft settings set repl.deferTools <n>`, and per agent in a team
file with `advanced.deferTools`. `0` always sends every schema.

---

## Servers provided by the launcher

A program that starts fuseraft can give it MCP servers of its own through the `FUSERAFT_MCP_SERVERS`
environment variable: a JSON array of the `McpServerConfig` fields above. fuseraft-web uses this for the
MCP servers an admin adds on its MCP servers page, which reach every account's chats and runs.

```sh
export SQL_MCP_TOKEN=...
export FUSERAFT_MCP_SERVERS='[{"Name":"Sql","Transport":"http","Url":"http://localhost:8080/mcp",
  "TransportMode":"streamable-http","Headers":{"Authorization":"Bearer ${SQL_MCP_TOKEN}"}}]'
```

Keep secrets in their own variables and refer to them with `${NAME}`, as above. Values of variables whose
names look like secrets (`..._TOKEN`, `..._KEY`) are masked in tool output; `FUSERAFT_MCP_SERVERS` itself isn't.

- **REPL**: each one connects at startup along with your saved servers, and `/mcp list` marks it *provided by
  the launcher*. A saved server with the same name is used instead. `/mcp remove` drops it for the session only.
- **Orchestration**: one connects only if an agent names it in `tools` and the config's own `mcpServers`
  doesn't use the name. If it can't connect, the run logs a warning and carries on without its tools, rather
  than failing as a server in `mcpServers` would.

Servers you saved in the REPL (`/mcp add`, kept in `~/.fuseraft/settings.json`) work the same way for `fuseraft run`:
an agent that names one in `tools` gets it without the team file declaring it, a team's own `mcpServers` entry
with the same name wins, and a saved server wins over a launcher-provided one.

---

## Building your own MCP server

Any MCP-compliant server works. For .NET, use the `ModelContextProtocol` NuGet package.

**Minimal .NET MCP server** (`Program.cs`):

```csharp
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;

var builder = Host.CreateApplicationBuilder(args);

// Keep stdio clean — logs would corrupt the MCP protocol stream.
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();   // discovers all [McpServerTool] methods

await builder.Build().RunAsync();
```

**Tool definition** (`MyTools.cs`):

```csharp
using ModelContextProtocol.Server;
using System.ComponentModel;

[McpServerToolType]
public sealed class MyTools
{
    [McpServerTool, Description("Echo a message back to the caller.")]
    public string Echo(string message) => message;

    [McpServerTool, Description("Return the current UTC time.")]
    public string GetUtcTime() => DateTime.UtcNow.ToString("O");
}
```

Build and reference it in the config:

```yaml
mcpServers:
  - name: MyServer
    transport: stdio
    command: dotnet
    args:
      - path/to/my-server.dll
```

This section is about building a *separate* MCP server for fuseraft to connect to as a client. If instead you want fuseraft itself to expose tools as an MCP server — no separate process to write — `fuseraft serve` already does this: it hosts `dispatch_task`/`get_status`/`get_result` over streamable HTTP so any MCP client (including another fuseraft instance) can hand it work. See [CLI Reference — `fuseraft serve`](cli-reference.md#fuseraft-serve).
