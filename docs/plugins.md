---
title: "Plugins"
description: "Plugins are the tools agents can call. Each plugin is a named collection of functions. List plugin names in an agent's Tools to make them available."
---

Plugins are the tools agents can call. Each plugin is a named collection of functions. List plugin names in an agent's `tools` to make them available.

```yaml
agents:
  Developer:
    tools: [FileSystem, Shell, Git, Search]
```

Plugin names are case-insensitive.

---

## FileSystem

Read, write, and navigate the local filesystem.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `read_file` | `path`, `startLine` (default 1), `maxLines` (optional) | Read a text file. Returns up to `security.readFileSizeLimit` characters (default 20,000). Larger files are truncated with a notice. Rejects binary files. |
| `grep_file` | `path`, `pattern`, `contextLines` (default 2), `maxMatches` (default 30) | Case-insensitive text or regex search within a single file. Returns matching lines with surrounding context. A directory path is refused with a hint to use `search_content` instead. A line longer than 1,000 characters (one-line XML, a minified bundle) is shown as a window around each match, tagged with its column — see [Long lines](#search). |
| `get_file_summary` | `path` | Return a previously saved structural summary, or a character-count notice when no summary exists. |
| `save_file_summary` | `path`, `summary` | Persist a structural summary of a file so future agents can retrieve it cheaply via `get_file_summary`. |
| `list_files` | `directory`, `pattern` (default `"*"`), `maxResults` (default 100, clamped to 500) | List files recursively matching a glob pattern. Reports when the cap truncated results — in a large or multi-repo directory the matches beyond the cap may be concentrated in whichever subtree was walked first, so narrow with `directory`/`pattern` rather than only raising `maxResults`. |
| `get_file_info` | `path` | Returns metadata: type (file/directory), size, created/modified timestamps, Unix permissions (on Unix systems), and — for files — the write-version counter (`NOT_TRACKED` if the file exists but was never written through `write_file`). Cheaper than `read_file`, and doubles as an existence check: a "Path not found" result means the path doesn't exist. |
| `inspect_file` | `path`, `pages` (optional) | Look at a file `read_file` can't open as text, judged by its contents rather than its extension. An image (PNG, JPEG, GIF, WebP, up to 5 MB) is described with its size in pixels and shown to the model in a message after the tool result; this needs a model that accepts images, and only the 4 most recent images stay attached. Any document `document_extract_text` reads gives its text (first 20,000 characters). A zip, tar or tar.gz lists its entries (first 200), and anything else gives its type, size and SHA-256. Read-only; `read_file` points here when it meets a binary file.<br>Added in v1.50.0: a scanned PDF's pages (pictures with no text) are shown as images for the model to read: the scanned pages by default, or the ones `pages` names (`"3"`, `"2-5"`, at most 4 a call). An email shows its photos and the pages of a scanned PDF attached to it. An iPhone's HEIC photo is converted to JPEG with a converter the machine already has (macOS's `sips`, libheif's `heif-dec` or `heif-convert`, or ImageMagick), which runs on a copy; with none, the model is told to ask for a JPEG. |
| `write_file` | `path`, `content`, `raw` (default false), `baseVersion` (default 0) | Create or overwrite a file. Creates parent directories automatically. Unless `raw` is true, common model artifacts are repaired (code fences around `.json`, literal `\n` in single-line content, typographic quotes/dashes in source files). When `baseVersion > 0`, the write is rejected with `VERSION_MISMATCH` if the current stored version differs — use `get_file_info` first to read the version and detect concurrent writes. |
| `patch_file` | `path`, `oldText`, `newText` | Replace an exact block of text in a file. CRLF and LF line endings match each other. If `oldText` isn't found, the error names the line, column and first differing character (for example an em dash where `oldText` has `-`, a curly quote, or a trailing space). |
| `delete_file` | `path` | Delete a file if it exists. |
| `set_permissions` | `path`, `mode` | Set Unix file permissions (chmod). Accepts a 3- or 4-digit octal string such as `"755"` or `"0644"`. No-op on Windows. |
| `create_directory` | `path` | Create a directory and all intermediate parent directories. Safe to call when the directory already exists. |
| `delete_directory` | `path`, `recursive` (default false) | Delete a directory. Set `recursive=true` to remove a non-empty directory and all its contents. Refuses to delete the sandbox root. |
| `copy_file` | `source`, `destination`, `overwrite` (default false) | Copy a file to a new location. Creates the destination directory if needed. |
| `move_file` | `source`, `destination`, `overwrite` (default false) | Move or rename a file or directory. Creates the destination parent directory if needed. |
| `list_directory` | `directory`, `pattern` (default `"*"`) | List files and subdirectories in a single directory (non-recursive). Subdirectories are shown with a trailing `/`. Returns up to 500 entries. |

**Tip:** When `fileSystemSandboxPath` is configured, all paths are resolved to canonical form and rejected if they fall outside the sandbox root. See [Security](security.md).

**Write/delete approval:** When `fuseraft run --hitl` is active, every write or delete call (`write_file`, `patch_file`, `delete_file`, `delete_directory`, `copy_file`, `move_file`, `create_directory`, `set_permissions`, `save_file_summary`) pauses for approval before executing — `read_file`/`grep_file`/`list_files`/etc. are never gated. See [CLI Reference — Shell/FileSystem/Git/Http write approval](cli-reference.md#human-in-the-loop-controls). The REPL has the same gate behind its own `/hitl on`/`/hitl off` toggle.

---

## Shell

Execute shell commands and scripts.

Commands never reach fuseraft's terminal. Their input is closed, and on Linux each runs in a session of its own, so a program that asks on the terminal itself (ssh asking to trust a host, git or sudo asking for a password) fails at once instead of drawing over the REPL and waiting. Git is told not to prompt on every platform (`GIT_TERMINAL_PROMPT=0`, unless you've set it). Added in v1.53.0.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `shell_run` | `command`, `workingDirectory` (optional), `timeoutSeconds` (default 60), `quiet` (default false), `shell` (optional, Windows) | Run a shell command. Supports pipes, redirects, and chained commands. Captures stdout, stderr, and exit code. Pass `quiet: true` to get `OK` back on success instead of full output (e.g. scaffolding, `dotnet restore`, environment setup) — full output and exit code are still returned on failure regardless of `quiet`. |
| `shell_run_script` | `script`, `workingDirectory` (optional), `timeoutSeconds` (default 120), `shell` (optional, Windows) | Write a multi-line script to a temp file and execute it. Useful for complex multi-command workflows. On Windows it runs as a `.ps1` with `shell: "powershell"`, or when any line is plainly PowerShell (a `$variable =` assignment, a here-string, a cmdlet); otherwise as a `.cmd` batch file. |
| `shell_get_env` | `name` | Return an environment variable value (empty string if not set). The value of a secret-looking variable (`*_KEY`, `*_TOKEN`, `*_SECRET`, `*_PASSWORD`, …) is returned as `<secret-hidden>` — reference it as `$NAME` in a command instead. See [Security — Secret values in tool output](security.md#secret-values-in-tool-output). |
| `shell_set_env` | `name`, `value` | Set an environment variable for the current session. Inherited by all subsequent `shell_run` calls. Pass an empty string to clear a variable. |
| `shell_which` | `program` | Return the full path of a program (equivalent to `which` / `where`). |
| `shell_get_working_directory` | — | Return the effective working directory. Returns the sandbox root if a sandbox is configured. |
| `shell_get_session_temp_dir` | — | Return a session-scoped temporary directory. Created on first call; deleted automatically when the session ends. |
| `shell_run_background` | `command`, `workingDirectory` (optional), `shell` (optional, Windows) | Start a command without blocking and return a job ID. Use for long-running processes (dev servers, watchers, pipelines) where you need to continue working while the process runs. |
| `shell_get_job_status` | `jobId` | Check whether a background job is still running, has completed, or was killed. Includes a short tail of recent output. |
| `shell_get_job_output` | `jobId` | Return the full captured output of a background job so far (stdout + stderr combined, capped at 100 KB). |
| `shell_kill_job` | `jobId` | Terminate a running background job. |

The shell used is `/bin/bash` on Unix and `cmd.exe` on Windows. The shell binary is located from common system paths at startup.

**Windows: cmd.exe or PowerShell.** On Windows the three run tools take an optional `shell`: `"cmd"` or `"powershell"`. PowerShell runs `pwsh` if it's installed, otherwise the built-in Windows PowerShell 5.1.

- **`shell: "powershell"`** runs the command exactly as written. The script reaches PowerShell base64-encoded through `-EncodedCommand` (or, past the ~32K command-line limit, from a temp UTF-8 `.ps1`), so no command-line parser touches it. Neither cmd.exe's (which doesn't understand `\"` and splits on `|`, `&` and `>`) nor powershell.exe's own. Quote-heavy commands such as connection strings or JSON need no escaping.
- **`shell: "cmd"`** always uses cmd.exe.
- **No `shell`** uses cmd.exe, except for two kinds of command that go straight to PowerShell: an explicit `powershell`/`pwsh … -Command "…"` (its script is decoded with the same argument rules powershell.exe uses, so the `\"` escapes a model writes for cmd.exe come out as quotes), and plain PowerShell syntax: a cmdlet such as `Get-ChildItem` where a command starts, `$env:`, `$_`, `$LASTEXITCODE`, `[Type]::Member`, or a leading `&` call. Routing them up front means nothing cmd.exe would have run before failing runs twice. As a last resort, a command cmd.exe rejects with `'X' is not recognized as an internal or external command` is retried in PowerShell (for `shell_run_background`, within a short grace period, before the job ID is returned). If both fail, the cmd.exe error is returned.

The system prompt tells the model about `shell` on Windows.

**`sudo` protection:** `sudo` (and `doas`, `pkexec`, `sudoedit`) is always blocked, in any spelling — after pipes, `&&`, `;`, or newlines, behind `env`/`command`/`nice`, by full path or quoted, in `$(…)` or `bash -c`, and as the command `xargs` or `find -exec` runs — and rejected before execution. See [Security — `sudo` protection](security.md#sudo-protection). The denial message instructs the agent to use non-privileged alternatives (`pip install --user`, `pipx`, virtualenvs) or, if elevated access is truly required, to tell the user what to run so they can do it themselves.

**Shell command approval:** When `fuseraft run --hitl` is active, every `shell_run`, `shell_run_script`, and `shell_run_background` call pauses and shows the command for approval before executing. See [CLI Reference — Shell/FileSystem/Git/Http write approval](cli-reference.md#human-in-the-loop-controls). The REPL has the same gate behind its own `/hitl on`/`/hitl off` toggle (see [CLI Reference — `fuseraft repl`](cli-reference.md#fuseraft-repl)).

**Security note:** When `fileSystemSandboxPath` is set, the `workingDirectory` argument is hard-denied if it falls outside the sandbox. The `command` and `script` arguments are scanned for absolute paths escaping the sandbox; system binary prefixes (`/usr/`, `/bin/`, `/opt/`, `/nix/`, etc.) are exempted. Shell scanning is heuristic — for strict containment use `CodeExecution` (Docker) instead.

---

## Git

Read and write a Git repository.

**GitHub sign-in.** When the [GitHub CLI](https://cli.github.com) is logged in to github.com, git commands that the Git and Shell tools run use its login for `https://github.com` remotes (`gh auth git-credential`), in place of any other credential helper for github.com. It's passed to git in the command's environment, so your git config isn't changed, and the token goes from `gh` to git without passing through fuseraft. A push or pull that's still refused for credentials says what to check. Set `FUSERAFT_GH_CREDENTIALS=0` to turn this off. Added in v1.53.0.

**Read operations**

| Function | Parameters | Description |
|----------|-----------|-------------|
| `git_status` | `repoPath` (default `"."`) | Show working-tree status: staged, unstaged, and untracked files. |
| `git_diff` | `repoPath`, `staged` (default false), `maxLines` (default 200), `paths`, `range` | Show a unified diff. Pass `staged: true` for the index diff, `paths` (space-separated) to limit it to some files or directories, and `range` to compare commits (`main..HEAD`, `HEAD~3`, `abc123 def456`). |
| `git_log` | `repoPath`, `count` (default 10), `ref` (optional), `paths` | Show recent commit history with hashes, authors, and messages. `paths` keeps only the commits that touched those files or directories. |
| `git_show` | `commitRef`, `repoPath`, `maxLines` (default 300) | Show the content and diff of a specific commit. `<ref>:<path>` shows one file's contents at that ref. |
| `git_blame` | `path`, `startLine`, `endLine`, `ref`, `repoPath`, `maxLines` (default 300) | Show the commit, author and date that last changed each line, for the whole file or a line range, as of the working tree or `ref`. The path gets `read_file`'s checks: a file outside the sandbox or matching a deny rule is refused. |
| `git_branch_list` | `repoPath`, `includeRemotes` (default false) | List branches. |
| `git_stash_list` | `repoPath` | List all stashed changesets. |

**Protected files.** A diff is file content, so the Git read tools honour the same [FileSystem deny rules](security.md#a-deny-rule-is-never-a-prompt) as `read_file`: in `git_diff`, `git_show`, and any patch `git_log` is asked to print, the body of a protected file's section (a tracked `.env`, an SSH key, a [credentials file](security.md#credential-files), a configured `deny` glob) is replaced by `[content hidden: '<path>' matches a FileSystem deny rule]` — the `diff --git` header stays, so the agent still sees *that* it changed. `git_show <ref>:<path>` of a protected path is denied, and so is `git_show` of a bare blob hash, which has no path to check (use `<ref>:<path>` instead). See [Security — Git output](security.md#git-output).

**Options in `commitRef` / `ref`.** `git_show`'s `commitRef` and `git_log`'s `ref` take a commit, ref, or path plus display options — `--stat`, `-p`, `--name-only`, `--oneline`, `-U<n>`, `--pretty=…`, `--author=…`, `--since=…`, and similar. Any other option is refused with `[DENIED] git option '…' is not accepted here`: `--output=<file>` would otherwise make git write the unfiltered patch to a file of the agent's choosing, outside the sandbox if it liked, and `--ext-diff` runs a program. Each word reaches git as its own argument, and words after `--` are always pathspecs. `git_diff`'s `range` and `git_blame`'s `ref` take commits only, no options, and `paths` always reach git after `--`.
| `git_is_inside_work_tree` | `repoPath` (optional) | Returns `"true"` if the path is inside a git working tree, `"false"` otherwise (exit codes 128 or 129 map to `"false"`). Use this to guard git operations when the sandbox may not be a git repository. |
| `git_is_repo_root` | `repoPath` (optional) | Returns `"true"` only if the path is the top of its own git repository. A folder inside a work tree can belong to an unrelated parent repo (say, a home directory tracked for dotfiles), so check this before committing. |

**Write operations**

| Function | Parameters | Description |
|----------|-----------|-------------|
| `git_add` | `paths`, `repoPath` | Stage files: space-separated paths, or `"."` for everything. A path with spaces is staged whole when it exists, or can be put in double quotes. Every argument is a path, never an option. |
| `git_commit` | `message`, `repoPath`, `stageAll` (default false) | Commit staged changes. |
| `git_checkout` | `target`, `repoPath`, `createBranch` (default false) | Switch to a branch or restore files. |
| `git_create_branch` | `branchName`, `repoPath` | Create a new branch from HEAD. |
| `git_init` | `directory` (optional) | Initialize a new repository. |
| `git_push` | `remote` (optional), `branch` (optional), `setUpstream` (default false), `repoPath` | Push local commits to a remote. Omit `remote` and `branch` to push the current tracking branch. 120 s timeout. |
| `git_pull` | `remote` (optional), `branch` (optional), `repoPath` | Fetch and integrate changes from a remote. 120 s timeout. |
| `git_stash` | `message` (optional), `repoPath` | Save the current working-tree changes to the stash. |
| `git_stash_pop` | `repoPath` | Apply the most recent stash entry and remove it from the stash list. |
| `git_reset` | `mode` (default `"mixed"`), `ref` (default `"HEAD"`), `repoPath` | Reset HEAD. `soft`: moves HEAD only. `mixed`: unstages changes. `hard`: discards all uncommitted changes — use with caution. |
| `git_rebase` | `upstream` (optional), `onto` (optional), `control` (optional: `abort`/`continue`/`skip`), `repoPath` | Rebase the current branch onto `upstream`, or onto `onto` with `upstream` as the fork point. Pass `control` alone to manage a rebase already in progress. |

**Sandbox:** When `fileSystemSandboxPath` is configured, every function above — including the read-only ones — resolves `repoPath` (or `directory` for `git_init`) to canonical form and rejects it if it falls outside the sandbox root; an unspecified `repoPath` defaults to the sandbox root rather than the process's actual working directory. See [Security](security.md).

**Write approval:** When `fuseraft run --hitl` is active, every write operation above pauses for approval before executing — the read operations are never gated. See [CLI Reference — Shell/FileSystem/Git/Http write approval](cli-reference.md#human-in-the-loop-controls). The REPL has the same gate behind its own `/hitl on`/`/hitl off` toggle.

---

## Http

Make HTTP requests to external APIs.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `http_get` | `url`, `headers` (JSON, optional), `timeoutSeconds` (default 30), `profile` (optional), `raw` (default false) | GET request. Returns the response body as text. An HTML page comes back as its readable text instead of its markup: a first line with the status and the final URL after redirects, the page's title, then its headings, paragraphs, lists and code (from `<main>` or `<article>` when the page has one, without scripts, styles, menus or footers), cut at 20,000 characters. Pass `raw: true` for the markup. |
| `http_post` | `url`, `body`, `contentType` (default `"application/json"`), `headers`, `timeoutSeconds`, `profile` | POST request with body. |
| `http_put` | `url`, `body`, `contentType` (default `"application/json"`), `headers`, `timeoutSeconds`, `profile` | PUT request. |
| `http_patch` | `url`, `body`, `contentType` (default `"application/json"`), `headers`, `timeoutSeconds`, `profile` | PATCH request. Useful for partial updates (e.g. closing a ticket). |
| `http_delete` | `url`, `headers`, `timeoutSeconds` (default 30), `profile` | DELETE request. |
| `http_head` | `url`, `headers`, `timeoutSeconds` (default 30), `profile` | HEAD request. Returns response headers only, no body. |

**Redirects.** Redirects are followed by the plugin, not the HTTP client: each hop is re-checked against `httpAllowedHosts` and the private-address rules, credential headers are dropped once a hop leaves the original origin, an `https` → `http` redirect is refused, and a chain stops after 10 hops. Secret-looking environment variable values in a response body are replaced with `<secret-hidden>`. See [Security — Shell, Probe, and every other tool](security.md#shell-probe-and-every-other-tool).

**Write approval:** When `fuseraft run --hitl` is active, `http_post`/`http_put`/`http_patch`/`http_delete` pause for approval before sending — `http_get`/`http_head` are never gated. See [CLI Reference — Shell/FileSystem/Git/Http write approval](cli-reference.md#human-in-the-loop-controls). The REPL has the same gate behind its own `/hitl on`/`/hitl off` toggle.

### API profiles (`profile` parameter)

All HTTP functions accept an optional `profile` parameter. When provided, the plugin looks up that name in the `apiProfiles` config section and applies:

- **Base URL** — if `url` is a relative path (no `http://`/`https://` scheme), it is prepended with the profile's `baseUrl`. Absolute URLs are used as-is.
- **Default headers** — merged with any per-call `headers`. Per-call headers win on conflicts.
- **Timeout** — the profile's `timeoutSeconds` is used when the caller does not supply an explicit timeout (i.e. when `timeoutSeconds` equals the default of 30).

```yaml
# .fuseraft/config/team.yaml snippet
apiProfiles:
  snow:
    baseUrl: "https://mycompany.service-now.com/api/now"
    timeoutSeconds: 60
    defaultHeaders:
      Authorization: "Bearer ${SNOW_API_TOKEN}"
      Accept: "application/json"
```

```
# Agent can now call:
http_get(url="/table/incident", profile="snow")
# → GET https://mycompany.service-now.com/api/now/table/incident
#   Authorization: Bearer <value of $SNOW_API_TOKEN>
```

Header values in `defaultHeaders` support `${ENV_VAR}` token expansion — the token is replaced with the environment variable's value at startup. See [Configuration → ApiProfiles](configuration.md#apiprofiles) for the full reference.

**Security note:** When `httpAllowedHosts` is non-empty, only listed hostnames are permitted. The allowlist is enforced after profile resolution — a profile that resolves to an unlisted host is still denied. Private and loopback addresses (`127.x`, `10.x`, `172.16–31.x`, `192.168.x`, `169.254.x`, IPv6 loopback/link-local) are always blocked regardless of the allowlist.

---

## Notebooks

*Added in v1.54.0.* `read_file` on a Jupyter notebook (`.ipynb`) returns its cells, numbered, each with its type, source and outputs. Text outputs are cut at 2,000 characters, and images are named but not shown. `edit_notebook` changes one cell by index; it's one of the FileSystem tools, approved and undoable like `patch_file`:

| Parameter | Meaning |
|---|---|
| `path` | the notebook |
| `cellIndex` | 0-based; for `insert`, the new cell goes before it, and the cell count appends |
| `source` | the cell's new text (`replace`, `insert`) |
| `mode` | `replace` (default), `insert` or `delete` |
| `cellType` | `code`, `markdown` or `raw`: the new cell's type, or a new type for a replaced cell |

Replacing a code cell clears its outputs and execution count, since they belonged to the old code. Everything else in the file (metadata, cell ids, other cells' outputs) is kept, and the file is written in Jupyter's own layout so its diff stays small. In a team run, `ChangeTracker` records `edit_notebook` as a file write, so `filesWritten` gates see it. fuseraft doesn't run notebooks; use `shell_run` with `jupyter nbconvert --execute` for that.

## WebSearch

*Added in v1.54.0.* Search the web from the chat. In the REPL it's on whenever a search backend is available, and safe mode turns it off with Http.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `web_search` | `query`, `maxResults` (1–20, default 8) | Returns each result's title, URL and snippet. Open a result with `http_get` when Http is on. |

Where it searches is `webSearch.provider` in your settings:

| Value | Searches with | Needs |
|-------|---------------|-------|
| `auto` (default) | The first that's set up, in this order: Brave, Tavily, SearXNG, then the model's own search when you chat with an Anthropic model | — |
| `brave` | [Brave Search API](https://brave.com/search/api/) | `BRAVE_API_KEY` |
| `tavily` | [Tavily](https://tavily.com) | `TAVILY_API_KEY` |
| `searxng` | Your own [SearXNG](https://docs.searxng.org) server, with its JSON format turned on | `webSearch.url`, e.g. `http://localhost:8888` |
| `anthropic` | Anthropic's web search, run on Anthropic's side (billed per search by Anthropic) | An Anthropic model |
| `off` | Nothing: the tool isn't offered | — |

```bash
fuseraft settings set webSearch.provider searxng
fuseraft settings set webSearch.url http://localhost:8888
```

With none of these set up, the tool isn't offered at all, rather than offered and failing. Anthropic's search appears in the chat as a `web_search` tool line like any other, and its results stay in the history, so a later turn knows what it found. After `/model` switches to another provider it's no longer offered. To use a search service none of these cover, add its MCP server with `/mcp add`.

## Browser

*Added in v1.54.0.* Drives a headless Chrome to test a web app: `browser_open`, `browser_click`, `browser_type`, `browser_text`, `browser_screenshot` (the model sees it as an image), `browser_console` and `browser_close`. Optional: `/tools enable Browser` or `--plugins Browser`. Every request a page makes goes through `http_get`'s host policy, with `browser.allowLocalhost` to test a dev server. Safe mode turns it off with Http. See [Browser testing](browser.md), which also covers the Playwright MCP server.

## Lsp

*Added in v1.54.0.* Code intelligence from language servers: where a symbol is defined, where it's used, its type and docs, and a file's errors after an edit, without a build. In the REPL it's on whenever `lsp.servers` names a server. The tools only read, so safe mode and `/explore` subagents keep them.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `lsp_definition` | `path`, `line`, `symbol` | Where the symbol on that line is defined, as `path:line:column` with the line. |
| `lsp_references` | `path`, `line`, `symbol` | Every use of it across the workspace, its declaration included (up to 50 shown). |
| `lsp_hover` | `path`, `line`, `symbol` | Its type, signature and documentation. |
| `lsp_diagnostics` | `path` | The errors and warnings for the file as it is on disk now. |

`line` is 1-based and `symbol` is the name as written on that line, so the model needn't count columns. Add servers in `~/.fuseraft/settings.json`, each a language and the command that starts it on stdio:

```json
{
  "lsp": {
    "servers": {
      "python": ["pyright-langserver", "--stdio"],
      "typescript,javascript": ["typescript-language-server", "--stdio"],
      "csharp": ["csharp-ls"],
      "go": ["gopls"],
      "rust": ["rust-analyzer"],
      ".kiwi": ["kiwi-lsp", "--stdio"]
    }
  }
}
```

- A key is a language (`csharp`, `fsharp`, `typescript`, `javascript`, `python`, `go`, `rust`, `c`, `cpp`, `java`, `kotlin`, `ruby`, `php`, `lua`, `swift`, `zig`, `dart`, `elixir`, `haskell`, `scala`, `shellscript`, `html`, `css`, `json`, `yaml`), several joined with commas, or a file extension for any other language.
- Each server starts the first time a tool needs it, in the chat's working folder, and stops when the chat ends. One that exits is started again on the next call.
- A server finds its project its own way: typescript-language-server needs the project's `typescript` package (TypeScript 5; TypeScript 7 has no `tsserver.js`), and pyright reads `pyrightconfig.json` or `pyproject.toml`.
- Paths go through the FileSystem sandbox and deny rules, so a file `read_file` can't read can't be queried either. A result in such a file (a library outside the workspace, a `.env`) shows its path without its line.
- Language servers run as you, outside `--sandbox os` and the container sandbox, and some load project code or plugins. Configure only servers you trust. `lsp` is a global setting; a project's `.fuseraft/settings.json` can't set it.
- `fuseraft doctor` checks that each server's program is installed.

## Json

Parse, transform, and query JSON data.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `json_format` | `json` | Pretty-print a JSON string with indentation. |
| `json_minify` | `json` | Strip whitespace to produce compact output. |
| `json_get` | `json`, `path` | Get a nested value using dot-separated path notation, e.g. `"data.results.0.title"`. |
| `json_keys` | `json` | Return top-level keys of an object, or the length of an array. |
| `json_search` | `json`, `keyName` | Find all keys matching a search term (case-insensitive, deep search). |
| `json_merge` | `baseJson`, `patchJson` | Shallow-merge two JSON objects. Patch fields overwrite base fields. |
| `json_to_text` | `json`, `depth` (default 0) | Convert JSON to a human-readable summary suitable for feeding into a model prompt. |
| `json_validate` | `json` | Check whether a string is well-formed JSON. |

---

## Search

Search file contents and locate symbols. Files protected by a [FileSystem deny rule](security.md#a-deny-rule-is-never-a-prompt) — `.env` at any depth, [credential files](security.md#credential-files), and any configured `fileSystemPermissions.deny` glob — are skipped by every search tool, so a query for a secret's name or value can't return a line of a file `read_file` would refuse to open. Finding files by name is `list_files` in [FileSystem](#filesystem) — kept there rather than duplicated here since it's the one covered by sandbox path enforcement and the FileSystem capability map.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `search_content` | `query`, `directory` (default `"."`), `filePattern` (default `"*"`), `maxResults` (default 100), `caseSensitive` (default false) | Search file contents by regex or plain text (like grep). `filePattern` takes `*` and `?`, braces (`*.{cs,md}`) and a comma list (`*.cs,*.md`), searched in every folder below. A filter that matches no file says so, rather than reporting no matches. |
| `search_symbol` | `symbol`, `directory` (default `"."`), `extension` (default `""`), `maxResults` (default 50) | Find symbol definitions (class, function, interface, variable, etc.) using language-agnostic patterns. Results are automatically recorded as `SymbolDefinition` nodes in the evidence graph when `EvidenceStore` is configured. |
| `search_callers` | `symbol`, `directory` (default `"."`), `extension` (default `""`), `maxResults` (default 100) | Find call sites and usages of a symbol: invocations, constructor calls, type annotations, and inheritance declarations. Excludes definition lines so results contain only references. Results are automatically recorded as `SymbolReference` nodes in the evidence graph when `EvidenceStore` is configured; `TargetFile` is resolved from any existing `SymbolDefinition` nodes for the same symbol. |

**Directory exclusions:** all three functions skip `.git`, `node_modules`, `bin`, `obj`, `.vs`, `.idea`, `.nuget`, `.venv`, `__pycache__`, `.fuseraft`, and `vendor` — the same list `list_files` (FileSystem) uses. This matters most for `search_content`: without it, an unscoped query (`directory: "."`, `filePattern: "*"`) walks into compiled build output and can match inside a `.dll`/`.pdb` read as text, returning megabytes of garbage. Pass a narrower `directory` or `filePattern` (e.g. `*.cs`) to scope a search further. `directory` may also be a single file, which searches just that file (deny rules still apply).

**Long lines:** a matched line up to 1,000 characters is returned whole. A longer one — a one-line XML export such as a Boomi profile or map, a minified bundle, a JSON blob — is returned as a window of about 1,000 characters centred on each match, prefixed with the match's 1-based column (`col 20014: …<Entry name="EffectiveDate" dataType="datetime"/>…`), up to five windows per line with a count of any further matches. `grep_file` does the same. Matching always runs against the whole line, so a match far into a long line is never missed.

---

## Probe

Structured hypothesis testing and assertion utilities. Useful for Tester agents that need to verify behavior with evidence.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `probe_code` | `language`, `code`, `directory` (default `"."`), `timeoutSeconds` (default 30) | Execute a code snippet and return stdout/stderr/exit code. Supported languages: `bash`, `python`, `javascript`, `go`, `csharp`, `powershell`, `kiwi`. |
| `probe_assert_output` | `command`, `expected`, `matchType` (default `"contains"`), `directory`, `timeoutSeconds` | Run a command and assert its output. `matchType`: `contains`, `equals`, `regex`, `exitcode`. Returns PASS or FAIL with evidence. |
| `probe_compare_outputs` | `commandA`, `commandB`, `directory`, `timeoutSeconds` | Run two commands and return their outputs side-by-side for comparison. |
| `probe_run_hypothesis` | `hypothesis`, `command`, `expectedObservation`, `setupCommand` (optional), `directory`, `timeoutSeconds` | Given/When/Then structured test. |

Every command Probe starts goes through the same guard as `shell_run` — dangerous-command and `sudo` rules, `shellPolicy`, HITL approval, the sandbox working directory (`directory: "."` means the sandbox root) — and its output is masked for secret values and protected-file diffs. For a non-shell language only the credential-file rule, `shellPolicy`, and approval apply. See [Security — Shell, Probe, and every other tool](security.md#shell-probe-and-every-other-tool).

On Windows, `language: "powershell"` (or `"ps"`) resolves to `pwsh` if it's installed, otherwise falls back to the built-in Windows PowerShell 5.1 — it no longer fails outright on machines that only have the stock PowerShell.

---

## CodeExecution

Sandboxed code execution via Docker containers. Each run gets a fresh, isolated container with no network access and capped resources.

**Requirements:** Docker CLI and daemon must be running. Check with the `check_docker` function.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `code_execution_check_docker` | — | Verify Docker is available and the daemon is reachable. |
| `code_execution_sandbox_run` | `language`, `code`, `timeoutSeconds` (default 30) | Run code in a fresh Docker container. Supported languages: `python`, `node`, `bash`, `go`, `rust`. |
| `code_execution_repl_start` | `language` | Start a REPL session (Python or Node). Returns a session ID. |
| `code_execution_repl_exec` | `sessionId`, `code`, `timeoutSeconds` | Execute code in an active REPL session. Variables and functions persist between calls. |
| `code_execution_repl_reset` | `sessionId` | Clear accumulated code in a REPL session (session stays open). |
| `code_execution_repl_stop` | `sessionId` | Remove the REPL session and all accumulated state. |

**Container resource limits:** `--network none`, `--memory 256m`, `--cpus 0.5`

**Lifecycle.** Each call's container has a name of its own and is labelled as fuseraft's with the owner that started it, the same way as [the shell container](shell-container.md#lifecycle-and-failures). When the call ends, finishes, times out or is cancelled, fuseraft removes the container by name. On a timeout the agent is told its container was stopped. If the runtime won't remove it, the agent is told that too, with the command to remove it. The container also stops itself 10 seconds after the call's timeout, in case nothing is left to stop it. A fuseraft that crashed mid-call leaves its container behind. The first `sandbox_run` or `repl_exec` call of the next fuseraft removes it only if it can prove a dead fuseraft of this machine started it. *Changed in v1.65.0*: earlier releases left a timed-out call's container running.

**Docker images used:**

| Language | Image |
|----------|-------|
| Python | `python:3.12-slim` |
| Node | `node:20-slim` |
| Bash | `bash:5.2` |
| Go | `golang:1.23-alpine` |
| Rust | `rust:1-slim` |

---

## Scratchpad

Persistent per-agent key-value store that survives across sessions. Each agent that includes `"Scratchpad"` in its `tools` gets an isolated JSON file at `~/.fuseraft/scratchpad/{AgentName}.json`. A `global` scope (`~/.fuseraft/scratchpad/global.json`) is shared by all agents in the orchestration.

Files are stored outside the project directory so notes persist regardless of which project or config file is used.

**Typical usage pattern:**

```
At the start of a resumed session:  scratchpad_read_all()
When you make a key decision:       scratchpad_write("auth_decision", "Use JWT tokens", tags="auth")
When you want to find past notes:   scratchpad_search("auth")
Before ending the session:          scratchpad_write("session_summary", "Completed task X, left Y for next time")
```

| Function | Parameters | Description |
|----------|-----------|-------------|
| `scratchpad_write` | `key`, `value`, `tags` (optional), `scope` (default `"agent"`) | Store or update an entry. Tags are comma-separated keywords. |
| `scratchpad_read` | `key`, `scope` (default `"agent"`) | Retrieve a single entry by key. |
| `scratchpad_read_all` | `scope` (default `"agent"`) | Read all entries — call this at session start to restore context. |
| `scratchpad_search` | `query`, `scope` (default `"agent"`) | Case-insensitive substring search across keys, values, and tags. |
| `scratchpad_delete` | `key`, `scope` (default `"agent"`) | Remove an entry. |

**Scope values:**

| Scope | File | Visibility |
|-------|------|-----------|
| `agent` (default) | `~/.fuseraft/scratchpad/{AgentName}.json` | Private to this agent |
| `global` | `~/.fuseraft/scratchpad/global.json` | Shared by all agents |

**Note:** Unlike other plugins, `"Scratchpad"` is not shared between agents — each agent gets its own instance backed by its own file. This is handled automatically; no extra configuration is needed.

---

## Chatroom

Shared append-only message log for agent-to-agent coordination. All agents that include `"Chatroom"` in their `tools` share the same JSONL file, but each agent sends under its own name.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `chatroom_send` | `recipient`, `message` | Append a message to the log. `recipient` can be a specific agent name or `"All"` to broadcast. |
| `chatroom_read` | `count` (default `20`) | Read the most recent `count` messages from the log. |

**Typical usage:**

```
After completing a task:    chatroom_send("Tester", "Files are written and build passes.")
At the start of your turn:  chatroom_read()
Broadcasting a blocker:     chatroom_send("All", "Blocked on missing dependency — need shell access.")
```

**Note:** Like `"Scratchpad"`, `"Chatroom"` is instantiated per-agent (so each instance knows the sender's name), but all instances write to the same file so messages are visible across the team.

---

## Changes

Read-only view of the session change log written automatically by the orchestrator's `ChangeTracker`. Records which files were written, which commands ran, and which git commits were made — turn by turn — so downstream agents (Tester, Reviewer) know exactly what happened without having to infer it from the chat history.

**Availability:** Every team run records changes, so `Changes` is always available to agents that list it. See [What every run records](configuration.md#what-every-run-records).

| Function | Parameters | Description |
|----------|-----------|-------------|
| `changes_read` | — | Return the full session change log: every agent turn that wrote files, ran commands, or made git commits. |
| `changes_read_latest` | `count` (default `1`) | Return the `count` most-recent change entries. Use this before deciding what to test or review. |

**Typical usage:**

```
Tester, before writing tests:   changes_read_latest()
Reviewer, at session start:     changes_read()
```

Each entry shows the agent name, turn index, timestamp, files written/deleted, commands run (with pass/fail status), and git commits.

---

## Investigation

Durable investigation memory: records hypotheses, rejected paths, and confirmed root causes so future agents never re-run the same dead-end investigation. All writes go to the session's own `~/.fuseraft/sessions/{project_slug}/{session_id}/investigation-log.json`. The log survives compaction and is injected into every agent's context via the `investigation_log` context source.

**Availability:** Available to any team agent that lists it. Used by the `brownfield` init template.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `investigation_create_hypothesis` | `hypothesis` | Record a new hypothesis for investigation. Returns an assigned ID (`H-001`, `H-002`, ...). |
| `investigation_reject_hypothesis` | `id`, `reason`, `evidence` (optional, one item per line) | Mark a hypothesis as rejected with the reason and disproving evidence. Also emits an `AttemptFailedEvent` to the event sink. |
| `investigation_confirm_hypothesis` | `id`, `evidence` (optional, one item per line) | Mark a hypothesis as confirmed with supporting evidence. |
| `investigation_record` | `summary`, `conclusion` | Log a completed investigation with its summary and conclusion. |
| `investigation_identify_root_cause` | `cause` | Append a confirmed root cause to the log. No-ops if the same cause is already recorded. |

**Typical usage:**

```
Investigate a lead:      investigation_create_hypothesis("Race condition in the cache invalidation path")
Dead end:                investigation_reject_hypothesis("H-001", "Cache writes are already mutex-guarded", evidence="Checked FileSystemPlugin.cs:120-140")
Confirmed:               investigation_confirm_hypothesis("H-002", evidence="Reproduced with concurrent write_file calls")
Wrap up:                 investigation_record("Checked cache invalidation for races", "Not the cause — see H-003")
Root cause found:        investigation_identify_root_cause("SessionReadCache does not invalidate on write_file with baseVersion=0")
```

---

## Session

REPL-only tools for the agent's own session: its context budget, and its session metadata and diagnostic logs. Not given to `fuseraft run` teams.

The chat model gets only `repl_session_get_context_status`. The four diagnostic tools can read another session's full event log, so no REPL model is given them (until v1.62.0, `/assist`'s diagnosis was). The plugin also defines `repl_session_compact_context`, but no agent is given it: fuseraft compacts between turns on its own, and `/compact` does it on demand.

| Function | Parameters | Who gets it | Description |
|----------|-----------|-------------|-------------|
| `repl_session_get_context_status` | — | the chat model | Return the current context budget: `estimated_tokens`, `budget`, `pct_used`, `tokens_remaining`, and `turn`. Call before a multi-file investigation or whenever you want to check how much headroom remains. |
| `repl_session_current` | — | no model | Return the current session's ID, model, start time, working directory, snapshot path, and log file locations. |
| `repl_session_list` | — | no model | List all saved REPL sessions newest-first. The active session is marked with `◄ current`. |
| `repl_session_read_event_log` | `targetSessionId` (optional), `maxLines` (default 50) | no model | Read entries from that session's `repl_events/{session_id}.jsonl`. Defaults to the current session; accepts a full ID or unique prefix for another session. |
| `repl_session_read_log` | `logName` (default `"repl_events"`), `maxLines` (default 100) | no model | Read the tail of a named diagnostic log. Valid names: `repl_events`, `events`, `provider_errors`, `app`. |

**Session context in system prompt:** The current session ID, start time, snapshot path, and event log path are injected into the system prompt automatically — the agent always knows its session without needing to call a tool first.

---

## Todo

Self-directed todo list the model uses to plan and track its own multi-step work within a single REPL session. In-memory only — scoped to the session, not persisted to disk. Always available in the REPL when tools are enabled (i.e. unless `fuseraft repl --no-tools` is used); not applicable to `fuseraft run` orchestrations and not added via an agent's `tools`.

Unlike [Scratchpad](#scratchpad) (free-form key/value notes), Todo holds one ordered checklist that is always replaced wholesale on write — the model writes the full plan up front, then rewrites the full list after each step to flip statuses, rather than patching individual entries.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `todo_write` | `itemsJson` | Replace the current todo list. Pass a JSON array of items, e.g. `[{"content":"Read entry point","status":"completed"},{"content":"Map request flow","status":"in_progress"}]`. `status` is one of `pending`, `in_progress`, `completed`. Always pass the complete list, not just the changed item — this call replaces the whole list. |
| `todo_read` | — | Read the current todo list. |

When the model ends a turn with items it wrote during the current request still open (and its answer doesn't end in a question), the REPL sends it a follow-up asking it to finish them — up to `repl.maxTodoNudges` times (default 2; 0 turns this off). A list left over from an earlier request doesn't trigger these, and `/clear` empties the list.

---

## Ask

Lets the model ask you a multiple-choice question when it's blocked on a decision that is genuinely yours — a preference, or intent the request and the code don't settle. REPL only: it's offered in an interactive terminal and in the VS Code extension's REPL panel, but not when stdin is piped, where no one can answer, and never to subagents. Not given to `fuseraft run` teams.

In the terminal the question shows as a picker: move with ↑/↓ and press Enter. Unless `allow_other` is false, a "Something else" entry lets you type your own answer. "Skip" dismisses the question, and the model continues on its own judgment and says what it assumed. Ctrl+C cancels the turn as usual. In the VS Code panel it shows above the composer as a row of buttons, with a text field for your own answer.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `ask_user` | `question`, `options`, `allow_other` (default `true`) | Ask one question with 2 to 8 options, the recommended one first. Returns the chosen or typed answer, or a note that you dismissed it. |

---

## Settings

*Added in v1.52.0.* Lets the model read and change your global settings (`~/.fuseraft/settings.json`) when you ask in plain words: "use the light theme, give /explore 40 rounds and turn off auto-titles". It takes the same keys and values as [`fuseraft settings set`](cli-reference.md#fuseraft-settings), checked the same way. REPL only; never given to subagents, and not offered when stdin is piped, where no one can approve.

Hooks (`hooks`) can't be set this way: they run programs, so only you set them, by editing the file. Every change needs your approval, even with `/hitl off` or `--yolo`, because it lasts beyond the chat. The prompt lists each key with its old and new value, and marks the ones that loosen a protection or change where requests go (`repl.yolo`, `repl.approvalPolicy`, `repl.sandbox`, `provider.endpoint`, headers, `telemetry.otlpEndpoint`, …). There's no "always" answer. API keys can't be set this way, and a header's value is never shown to the model.

Settings the chat reads as it goes (compaction, turn limits, `repl.contextBudget`, `repl.autoTitle`, `memory.*`, `goal.*`) apply at once. So do a saved MCP server's `mcp.<server>.*` keys ("turn off my github MCP server", "hide its delete_repo tool"): the server is reconnected, or stopped, and its tools change from the next turn. Turning a server on or offering more of its tools is marked in the prompt; turning one off or hiding a tool isn't. The rest (provider, theme, sandbox, subagent settings, plugins, …) apply the next time fuseraft starts, and the tool tells the model which is which.

With `scope: project`, both tools work on the project's `.fuseraft/settings.json` in the folder the chat started in instead, with the same keys and rules as [`fuseraft settings set --project`](repl.md#project-settings). The prompt names the project file and marks the keys that wait for approval of the file. Approving an edit to a file you'd already approved, or one that needed no approval, keeps it approved, as your own `settings set --project` does. An edit to a file you haven't approved leaves it unapproved until you run `fuseraft settings trust`. In your home folder there's no project scope, because there the project file is your global one.

Four project keys also apply to the running chat, from its next turn: `repl.safeMode` turned on (unless the chat started with `--yolo`), tools newly added to `repl.disabledTools`, `repl.maxTurnInputTokens`, and `memory.model` once the file is approved. Turning project safe mode off, or taking a tool off `repl.disabledTools`, leaves the current chat as it is: `/safe-mode off` and `/tools enable` are still yours to run. The rest (`provider.modelId`, headers, `repl.sandbox`, the `security.*` deny lists, `repl.approvalPolicy`, `repl.plugins`, `subagent.model`) apply the next time fuseraft starts in the folder, because they're fixed when the chat's tools and connection are set up, and a half-applied deny list would be worse than one that clearly waits. The tool tells the model which keys applied.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `settings_list` | `filter`, `scope` (both optional) | Each setting with its current value, default, allowed values and description. |
| `settings_set` | `changesJson`, `scope` (`global` by default, or `project`) | A JSON object of key to value, e.g. `{"repl.theme":"light"}`; `""` resets a key. Every key is checked before you're asked. If any is wrong, nothing is saved. |

---

## Compaction

Lets an agent request a history compaction flush on demand — the same path as the automatic
turn-count and token-budget triggers, using whatever compaction mode is configured.

**Availability:** Only effective when `advanced.compaction` is set in the team file.
Calling `compact_conversation` without a configured compactor is a no-op.

```yaml
tools: [Compaction]
```

```
# In agent instructions:
When your context is growing large and you need to free up space, call compact_conversation().
```

| Function | Parameters | Description |
|----------|-----------|-------------|
| `compact_conversation` | — | Compact conversation history using the configured compaction mode. |

**How it works:** The tool returns immediately. The runner detects the call at the end of the
turn and triggers `ApplyCompactionAsync` before the next stream starts — identical to the
automatic threshold trigger.

---

## Handoff

Provides the `handoff` tool agents use to finish their turn and pass the work on. You don't list it: every agent in a `steps` flow gets it automatically.

The tool's `route_keyword` only accepts the routes of the agent's current step, so a model can't name a route that doesn't exist. fuseraft also writes each route, when to take it and the gates it checks into the agent's prompt.

When `handoff` is called, fuseraft ends the agent's tool loop immediately, so the handoff is always the last action of the turn.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `handoff` | `route_keyword`, `goal`, `background`, `constraints`, `report` | Finish the turn on one of this step's routes. `goal`, `background` and `constraints` become the next agent's directive, which is all an agent with `sees: handoff` gets besides its artifacts. `report` carries a block a gate reads from the reply, such as the `reviewJudgement` JSON, for an agent that hands off without writing reply text. |

---

## Subagent

Exposes two lightweight subagent tools that keep the caller's context window clean. Instead of reading many files directly, the parent agent delegates work to a focused loop that returns only a distilled result.

Both tools share the same tool set, timeout (8 minutes), and cancellation behaviour — the parent agent's cancellation token is linked so interrupts propagate immediately. The subagent's current working directory is automatically injected into its system prompt so it never wastes a tool call discovering it.

**Default tool set (read-only):** `read_file`, `list_files`, `grep_file`, `get_file_summary`, `get_file_info`, `inspect_file`, `search_content`, `search_symbol`, `shell_run`, `shell_get_env`, `shell_which`, `git_status`, `git_diff`, `git_log`, `git_show`, `git_branch_list`, `git_stash_list`. The subagent is instructed never to implement, edit, delete, commit, or push anything.

```yaml
tools: [Subagent]
```

| Tool | Parameters | Description |
|------|-----------|-------------|
| `subagent_explore` | `query`, `format` | Multi-hop exploration. Returns a prose summary (≤600 words) or a bulleted file list depending on `format`. Up to 20 rounds by default. |
| `subagent_explore_many` | `queries`, `format` | Runs up to 4 explorations **at the same time** (`subagent.maxParallelExplores` sets the number in the REPL, 1–128), one per query, and returns every report in order. Strictly read-only (no `shell_run`), and anything that would need a HITL approval — including a sandbox-escape grant — is refused instead of asked, so parallel runs never stack prompts or widen the sandbox. Their `subagent_*` events carry `run` and `label` (`explore 1`, `explore 2`, …). |
| `subagent_locate` | `target` | Single-target lookup. Finds where a symbol, type, method, interface, or file is defined. Returns `path:line — description`. Capped at 5 rounds and 512 output tokens — much cheaper than explore for targeted lookups. |

**`format` values for `subagent_explore`:**

| Value | Output |
|-------|--------|
| `"prose"` (default) | Narrative summary, ≤600 words |
| `"file_list"` | Markdown bullet list of relevant file paths, each with a one-line role description |

**Tool selection inside the subagent loop (enforced by system prompt):**

> `search_symbol` → `list_files` → `search_content` → `get_file_summary` → `grep_file` → `read_file` → `shell_run`

The model is instructed to prefer earlier options when they suffice, reserving `read_file` for when a summary is insufficient and `shell_run` only for verifying a specific hypothesis (build, test) — not for browsing.

**Typical usage:**

```
# Broad question — use explore
subagent_explore("Which files in src/Parsing/ handle string interpolation and how do they interact?")

# Need a list of paths — use file_list format
subagent_explore("What files does AgentFactory depend on?", format="file_list")

# Single target — use locate (5 rounds, much cheaper)
subagent_explore_many(["How does auth issue tokens?", "How does billing charge a plan?", "How do sessions expire?"])
subagent_locate("IOrchestrationHook")
subagent_locate("AgentFactory.Create")
subagent_locate("EventEmitter.cs")
```

### Subagent model override (`subagentModel`)

By default the subagent inherits the parent agent's model. Set `subagentModel` to run it on a cheaper model for cost control:

```yaml
agents:
  Developer:
    model: claude-opus-5-5
    tools: [FileSystem, Shell, Subagent]
    advanced:
      subagentModel: claude-haiku-5-5   # exploration on a cheaper model
```

Any model alias or provider model ID accepted by the `models` config section can be used here.

### Subagent round cap (`subagentMaxToolCalls`)

Controls the maximum number of rounds inside the `subagent_explore` loop. A round is one model call in the subagent's loop: tool calls it fires in parallel count once, so a run can make more tool calls than it has rounds. `subagent_locate` always uses a hard cap of 5.

```yaml
agents:
  Archaeologist:
    tools: [Subagent]
    advanced:
      subagentMaxToolCalls: 30   # allow deeper exploration for this agent
```

`0` (default) uses the built-in default of 20. A subagent that runs out of rounds returns a `stopped after N rounds without finishing` notice (with any partial output) rather than an answer, and its `subagent_end` event records `outcome: iteration_limit`.

### Custom subagent plugin list (`subagentPlugins`)

To give the subagent a different set of plugins from the default, list them under `subagentPlugins`. Capability filters from `capabilities` apply to subagent plugins the same way they apply to the parent. Unknown plugin names raise an error at session startup (they are not silently ignored).

```yaml
agents:
  Developer:
    tools: [FileSystem, Shell, Subagent]
    advanced:
      subagentPlugins: [FileSystem, Search, Git]
      capabilities:
        Git: [read]
```

**Note:** `Subagent` is instantiated per-agent by `AgentFactory`. The stub registered in `PluginRegistry` is only used by `fuseraft plugins` for enumeration.

---

## Document

Read rich document formats as plain text. All operations are read-only. Sandbox rules apply when `fileSystemSandboxPath` is configured, and so do the [FileSystem deny rules](security.md#a-deny-rule-is-never-a-prompt) — a deny-ruled document is refused like any other protected file.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `document_extract_text` | `path` | Extract full plain text from a PDF, DOCX, PPTX, or XLSX file. Returns a format/size header followed by the extracted text. Added in v1.50.0: OpenDocument (`.odt`, `.ods`, `.odp`); email, `.eml` and Outlook `.msg`, with headers, body (plain, HTML or Outlook's compressed RTF) and each attachment's text, nested emails included; RTF; HTML pages as readable text; and CSV/TSV, which gives the row and column counts and the first 100 rows (quoted fields and line breaks kept, the delimiter `,` `;` tab or `\|` guessed, Windows-1252 read when the file isn't UTF-8). A PDF says which pages are scans with no text, for `inspect_file` to show. Old binary Office formats (`.doc`, `.xls`, `.ppt`) aren't read. |
| `document_get_info` | `path` | Return format metadata (page/sheet count, file size, extracted character count) without returning the full text. Cheaper than `extract_text` for planning. |
| `document_list_sheets` | `path` | List sheet names in an Excel file (`.xlsx` only). |
| `document_get_sheet` | `path`, `sheetName`, `maxRows` (default 0 = all), `startRow` (default 1) | Extract one sheet from an Excel file as a pipe-delimited text table. Added in v1.50.0: also reads CSV and TSV files; `startRow` pages through a large sheet or file; an empty `sheetName` means the first sheet; the header says which rows of how many it shows. |

**Supported formats:** `.pdf`, `.docx`, `.pptx`, `.xlsx`

**Context store integration:** When you run `fuseraft context add` on a supported document, the text is automatically extracted and stored as a `.txt` file at import time. Agents can then access it via `read_file` without needing the `Document` plugin. Use `Document` when you need on-demand extraction inside a session (e.g. processing documents found during a task, or working with individual Excel sheets).

### Writing documents (chat only)

In `fuseraft repl`, the `Documents` tool group (on in `--profile work`, else `--plugins Documents`) adds three writers to the readers above. They're built with OpenXml, so nothing has to be installed, and each write is approved like `write_file`, the approval showing the document's text before and after. They aren't in a team file's tool groups. Added in v1.50.0.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `write_docx` | `path`, `markdown` | A Word document from Markdown: headings, paragraphs, **bold**, *italic*, `code`, web and mail links, bullet and numbered lists (two spaces nest), quotes, tables, code blocks, rules and images; a new line inside a paragraph is a line break. `![alt text](charts/sales.png "Caption")` on its own line is centered with its caption below; inside a sentence it sits in the text. Size one with `{width=50%}`, `{width=3in}` or `{width=8cm}` right after it; without one it keeps its own size, at most the page's width and 4.5 inches tall. Reading the file back names each picture as `[image: alt text]`. Images are PNG, JPEG, GIF or BMP files (up to 25 MB) in the workspace, found from the working folder or the document's folder, checked against the sandbox and deny rules like any read, and scaled to fit the page; a web address isn't fetched. Images added in v1.50.0. |
| `write_xlsx` | `path`, `sheets` (`[{name, rows, header?, formats?}]`) | A workbook. Cells are JSON values: strings such as `"$1,234.50"`, `"12%"`, `"1,200"` and `"2026-03-31"` become currency, percentages, numbers and dates, `"=SUM(B2:B9)"` is a formula, and a leading zero stays text. `formats` sets each column's number format: `currency` (or `currency:€`, `currency:£`), `percent`, `number`, `integer`, `date`, `text` (kept exactly as typed) or `general`. The first row is a bold, frozen header unless `header` is false, and a printed sheet fits one page wide. `document_get_sheet` shows a formula the file hasn't calculated as `=SUM(B2:B9)`. |
| `write_pptx` | `path`, `slides` (`[{title, bullets?, subtitle?, image?, caption?}]`) | A 16:9 deck; two leading spaces nest a bullet. A slide with an `image` shows it beside the bullets, or large under the title when there are none, with its `caption` below. Without bullets or an image, a slide is a title slide. Images are found and checked like `write_docx`'s, fit their space without being enlarged, and read back as `[image: caption]`. Images added in v1.50.0. |

---

## Objective

Long-horizon objective tracking — record multi-session goals, attach tasks, and track progress across team runs.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `objective_create` | `title`, `description` (optional), `tasks` (optional) | Create a new objective. `tasks` is a comma-separated list of remaining task descriptions. Returns the assigned ID (`OBJ-NNNN`). |
| `objective_read` | `id` | Fetch a single objective by ID with full detail: description, status, completed/remaining tasks, linked sessions, and timestamps. |
| `objective_update` | `id`, `title` (optional), `description` (optional), `status` (optional) | Update an objective's title, description, or status. `status` accepts `Active`, `Paused`, `Completed`, or `Abandoned`. |
| `objective_list` | `status` (optional) | List all objectives. Filter by status (`Active`, `Paused`, `Completed`, `Abandoned`). Shows title, status, and completion percentage. |
| `objective_link_task` | `id`, `task`, `completed` (default `true`), `sessionId` (optional) | Add a task to an objective or mark an existing task as completed. When `completed=false`, the task is added to the remaining list. Tracks the current session ID when provided. |

---

## SessionContext

Shared writable context summary for the current team run. Agents write a plain-text summary before handing off; the successor reads it to catch up without re-reading every source file. The summary is stored at `~/.fuseraft/sessions/{project_slug}/{session_id}/context_summary.md` — each `session_context_write` call replaces the previous content so the file always reflects current state.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `session_context_read` | — | Read the context summary written by the previous agent. Returns a truncation notice if the file exceeds 8,000 characters. Call this at the start of every turn before reading source files. |
| `session_context_write` | `summary` | Write or replace the session context summary. Overwrites any previous summary. Call this before every handoff. Bullet-point format works well — include what was accomplished, which files changed, and any open issues the next agent should know about. |

---

## Artifact

Fixed-target-path artifact writers for recon and planning-style agents (e.g. the `swe` template's Preflight, Planner and PlannerCritic, the `brownfield` template's Archaeologist and Planner, and the `research` template's Researcher and Critic). Each registered name below is the same underlying class bound at construction to exactly one file path, one required format, and one uniquely-named write tool — there is no path parameter, so a call can never be redirected at the project's own source files the way `write_file`/`patch_file` can. Pair with `capabilities: { FileSystem: [read] }` so the agent can examine the sandbox but can only persist findings through its one write tool.

Every instance validates `content` against its required format before writing (`json` parses with `System.Text.json`, `yaml` with YamlDotNet, `md` has no required structure), and creates parent directories automatically.

| Plugin name | Tool | Format | Default path |
|-------------|------|--------|--------------|
| `Conventions` | `write_file_conventions` | json | `~/.fuseraft/sessions/{project_slug}/{session_id}/conventions.json` |
| `DiscoveryBrief` | `write_file_discovery_brief` | json | `~/.fuseraft/sessions/{project_slug}/{session_id}/brief.brownfield.json` |
| `Preflight` | `write_file_preflight` | json | `~/.fuseraft/sessions/{project_slug}/{session_id}/preflight.json` |
| `Brief` | `write_file_brief` | json | `~/.fuseraft/sessions/{project_slug}/{session_id}/brief.json` |
| `BriefReview` | `write_file_brief_review` | json | `~/.fuseraft/sessions/{project_slug}/{session_id}/brief-review.json` |
| `AuditFindings` | `write_file_audit_findings` | json | `.fuseraft/artifacts/audit-findings.json` (sandbox-relative) |
| `RemediationPlan` | `write_file_remediation_plan` | json | `.fuseraft/artifacts/remediation-plan.json` (sandbox-relative) |
| `OpsPlan` | `write_file_ops_plan` | yaml | `.fuseraft/artifacts/ops-plan.yaml` (sandbox-relative) |
| `ResearchFindings` | `write_file_research_findings` | md | `.fuseraft/docs/research-findings.md` (sandbox-relative) |
| `ResearchReview` | `write_file_research_review` | json | `.fuseraft/docs/research-review.json` (sandbox-relative) |

Each write tool takes `content` (full file content) and `format` (must be exactly `md`, `json`, or `yaml` — and must match the instance's required format above).

When `write_file` or `patch_file` on one of these paths is refused by `security.fileSystemPermissions`, the error names the artifact's writer tool and says whether the file exists — see [Denial response](security.md#denial-response).

```yaml
agents:
  Auditor:
    tools: [FileSystem, Search, Shell, Investigation, AuditFindings]
    advanced:
      capabilities:
        FileSystem: [read]
```

**Note:** the `Conventions`/`DiscoveryBrief`/`Preflight`/`Brief`/`BriefReview` paths are session-scoped — one file per session, under the global `~/.fuseraft/sessions/` tree. The `AuditFindings`/`RemediationPlan`/`OpsPlan`/`ResearchFindings`/`ResearchReview` paths are fixed relative to the sandbox root (or the current directory when no `fileSystemSandboxPath` is set) — shared across sessions in the same project so a downstream agent's `read_file` call always finds them regardless of which session wrote them.

---

## Skills

Exposes installed skills as callable tools in the REPL. Only present when at least one skill is found at startup — see [Skills](skills.md) for how discovery works.

Unlike other plugins, Skills is not listed in an agent's `tools`. It is registered automatically by the REPL based on what is installed on the filesystem.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `load_skill` | `skillName` | Load the full `SKILL.md` body for a skill by slug. The model calls this when the catalog entry indicates the skill is relevant to the current task. |
| `read_skill_resource` | `skillName`, `resourceName` | Read a supplementary file bundled with a skill, by path relative to the skill directory (e.g. `references/schema.md`). |
| `run_skill_script` | `skillName`, `scriptName`, `arguments` (optional) | Run a script bundled with a skill. `scriptName` is its path relative to the skill directory (e.g. `scripts/transform.py`). `arguments` is a JSON array of strings, one per command-line argument. Supported extensions: `.py`, `.js`, `.sh`, `.ps1`, `.cs` — see [Bundled scripts](skills.md#bundled-scripts). |

---

## MCP plugins

In addition to the built-in plugins above, tools from any connected MCP server are available as plugins. The plugin name is the `name` field from `mcpServers` config.

```yaml
mcpServers:
  - name: MyTools
    transport: stdio
    command: npx
    args:
      - "-y"
      - my-mcp-server
agents:
  Developer:
    tools: [FileSystem, Shell, MyTools]
```

See [MCP Integration](mcp.md) for full detail.
