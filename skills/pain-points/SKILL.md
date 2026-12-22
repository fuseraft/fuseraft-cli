---
name: pain-points
description: >
  Review what slowed down a fuseraft session (a REPL chat, a team run or a bot
  wake), trace each point to the fuseraft code behind it, and, when the user
  agrees, report the product gaps to the right fuseraft repository. Trigger when
  the user asks what hurt, what was hard, friction, pain points, a
  retrospective on the session, or to report fuseraft friction as an issue.
---

# Pain Points

Turn friction from a fuseraft session into a short, verified list, say which part of fuseraft caused each point, and report the product gaps to fuseraft's maintainers once the user says to.

## When to Use

Use this skill when the user asks, about a fuseraft session:

- what hurt, what was hard, or what slowed it down
- for a retrospective on fuseraft's tools, prompts, approvals or flow
- to report that friction to the fuseraft maintainers

Do **not** use it to:

- list generic model complaints that did not happen in the session
- review a project that merely uses fuseraft (that project's own tracker is not covered here)
- open a pull request, unless the user asked for a fix

## Workflow

### Step 1: Gather the session's evidence

Work from what the session recorded, not from memory of it:

| Session | Evidence |
|---|---|
| This REPL chat | The conversation itself; `/context` for token use; `/save` writes the transcript with every tool call |
| An earlier REPL chat | `fuseraft sessions` to find it, `fuseraft sessions --export <id>` for the transcript, `fuseraft log repl --session <id>` for its events |
| A team run (`fuseraft run`) | `fuseraft log events --session <id>`, and the change log (`.fuseraft/changes.json`) for what each turn wrote and ran |
| A bot wake | `fuseraft bot log <bot>` for each wake's outcome, denials and report; `fuseraft bot audit <bot>` for every call its rules allowed, asked about or refused |

If a run looped, stopped early or hit a gate it shouldn't have, use the `debug-session` skill for the diagnosis and come back here to report it.

### Step 2: Keep to what cost time

List only what cost time in that session, most costly first: a tool call that failed or returned something misleading, a retry, an approval that blocked work that should have passed, a gate correction, a hang, context lost to compaction. For each, note the tool and arguments, the error or output, and the workaround, if any. Say in one sentence what worked fine, so the list doesn't read as everything that happened.

### Step 3: Find the fuseraft code behind each point

Read the code before you claim anything about it, and cite the file and method you read. Where to start:

| What hurt | Where it lives |
|---|---|
| A tool's result (files, shell, git, search, http…) | `src/Infrastructure/Plugins/<Name>Plugin.cs`; parameters and limits are in `docs/plugins.md` |
| How a command was launched (terminal, environment, credentials) | `src/Infrastructure/Plugins/ProcessHelper.cs` |
| What the REPL told the model to do | `src/Cli/Commands/Repl/SystemPromptBuilder.cs`; per-plugin tool rules in `AgentGuidance` |
| An approval prompt or denial | the approval policy (`docs/cli-reference.md`, approvals), bot rules in `docs/bots.md` |
| A gate, route or correction in a team run | `src/Cli/Team/TeamChecks.cs`, `src/Orchestration/Strategies/StateMachineSelectionStrategy.cs` |
| Compaction or a context limit | `src/Orchestration/ConversationCompactor.cs`, `src/Orchestration/ToolResultWindowTrimmer.cs` |
| The terminal UI | `src/Cli/Tui/` |
| The VS Code chat panel | the fuseraft-vscode repository |
| The web app (accounts, bots page, daemons) | the fuseraft-web repository |

A tool list in one session isn't the product: a tool can be turned off in that chat (`/tools`), or blocked by its settings. Check `fuseraft settings show` and the project's `.fuseraft/settings.json` before calling something missing. Say "unverified" for any point you can't tie to a tool call, an error or code you read, or drop it.

### Step 4: Sort each point

| Kind | Report it? |
|---|---|
| fuseraft bug: a wrong result, a misleading empty result, a hang, a failure while the setup was right | Yes: bug |
| A capability fuseraft doesn't have | Yes: feature request |
| A prompt fuseraft wrote that led the model wrong (an unclear or contradictory rule in `SystemPromptBuilder` or a template) | Yes: bug, quoting the rule |
| The user's settings or environment (a tool turned off, a missing login) | Only if fuseraft should have caught it or said so. Say which it is. |
| The model ignored a clear rule fuseraft already gives | No. Say so in chat. |

### Step 5: Tell the user, then ask

Give the list in chat: what happened, the code behind it, and what would have avoided it. Then name the issues you would open, one per gap with the repository for each, and **ask before filing**. A public issue needs the user's yes. "What were the pain points?" asks for the list, not for issues.

**Security:** if a point is a vulnerability (a sandbox escape, a secret in output or a log, an approval that can be bypassed), don't propose a public issue, and keep reproduction detail out of chat beyond what the user already has. Point them at the private route in `.github/SECURITY.md`: a GitHub security advisory on the repository.

### Step 6: File what the user agreed to

1. Pick the repository: `fuseraft/fuseraft-cli` for the CLI, REPL, tools, team runs and bots; `fuseraft/fuseraft-vscode` for the VS Code panel; `fuseraft/fuseraft-web` for the web app.
2. Look for an existing issue first:
   ```bash
   gh issue list --repo fuseraft/<repo> --state all --limit 30 --search '<distinctive phrase>'
   ```
   If an open one covers it, add the new reproduction as a comment instead of opening another.
3. Follow the repository's template in `.github/ISSUE_TEMPLATE/`. In fuseraft-cli that is `bug_report.md` (title `bug: …`, label `bug`) or `feature_request.md` (title `feat: …`, label `enhancement`). Include what `CONTRIBUTING.md` (Reporting bugs) asks for:
   - the tool call or command, and the team file or settings involved, with secrets removed
   - expected and actual behaviour, with the error text
   - OS, `dotnet --version`, `fuseraft --version`, and the model and provider
   - the file and method you read, so the report starts from the code
4. Write the body to a temporary file, create the issue, then delete the file:
   ```bash
   gh issue create --repo fuseraft/<repo> --title '<title>' --label <label> --body-file <file>
   ```

### Step 7: Report back

Give the URL of each issue you opened or commented on, and name any point you didn't report, with why.
