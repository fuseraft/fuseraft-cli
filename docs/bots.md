---
title: "Bots & Crews"
description: "A bot is a long-lived agent with a goal, triggers that wake it, its own notes and an inbox. It works while you're away, can't do anything you haven't allowed, and asks you when it needs to. The bots of one project are a crew."
---

A **bot** is a long-lived agent with a goal. A schedule, a failed CI run, a new issue or a message from another bot wakes it, and it does the next piece of work toward that goal. Between wakes it remembers what it did in its own notes. When it needs something only you can give, such as a command it isn't allowed to run or a decision, it leaves it in an **inbox** and carries on with what it can do. The bots of one project are a **crew**, and they hand work to each other.

A bot runs with nobody watching, so it's safe by default. Nothing wakes it until you've [enabled](#enabling-a-bot) it on your machine. A tool call that needs approval is denied unless the bot's file allows it, and every denial waits in the inbox for you. Read [Security](#security) before you give a bot tools that change things.

```bash
fuseraft bot new ci-medic --description "Keeps main green" --goal "main's CI passes" --worktree \
  --event ciFailed --tools "*" --allow "shell: dotnet test" --allow write_file --allow patch_file
fuseraft bot enable ci-medic         # only for a bot file you didn't create here (bot new enables its own)
fuseraft bot chat ci-medic           # talk it through what you want
fuseraft bot tick --watch            # leave running: wakes bots when their triggers fire
fuseraft bot inbox                   # what the bots are waiting on you for
```

---

## A bot file

A bot is a Markdown file in `.fuseraft/bots/<name>.md`, so you can commit it and share it with your team. The frontmatter uses the [subagent](subagents.md) vocabulary (`description`, `model`, `tools`) plus a bot's own fields. The body is its instructions.

```markdown
---
description: Keeps main green. Investigates failed CI runs and fixes them on its branch.
goal: main's CI passes, and every failure has a fix or an issue
model: claude-sonnet-5-5
tools: ['*']
triggers:
  - event: ciFailed
    branch: main
  - cron: "0 9 * * 1-5"
    message: Check for flaky tests in last night's runs.
approvals:
  allow: [write_file, patch_file, git_add, git_commit, "shell: dotnet build", "shell: dotnet test", "shell: gh run view"]
budget:
  maxWakesPerDay: 12
  maxTokensPerDay: 20_000_000
  maxMinutes: 30
  maxTokens: 5_000_000
  maxAudits: 5
workspace: worktree
timezone: Europe/Berlin
---
You are the team's CI medic.

Each wake:
1. Read the failure with `gh run view <id> --log-failed`.
2. Reproduce it locally, fix it on your branch, and run the tests.
3. Commit the fix with a message that names the run.
4. Save your notes, and end with a short report.

Ask a person (bot_ask_person) before anything you can't undo.
```

| Field | Required | Meaning |
|-------|----------|---------|
| `description` | **yes** | One line saying what the bot is for. Other bots in the crew see it. |
| `goal` | **yes** | The ongoing outcome the bot works toward over many wakes. |
| `model` | no | The model it runs on. Default: your configured model. |
| `tools` | no | The tools it has, as for [subagents](subagents.md#choosing-tools): omitted is read-only, `['*']` is the REPL's usual set, and a list is exactly those tools (a listed tool from a category that's off by default, such as `delete_file`, is turned on). Its own tools (below) are always there. |
| `triggers` | no | What wakes it. See [Triggers](#triggers). With none, it wakes only when you run `bot wake`. |
| `approvals.allow` | no | The tool calls it may make while nobody is watching. See [Approvals](#approvals). |
| `budget` | no | `maxWakesPerDay` (default 24), `maxTokensPerDay` (default 30,000,000), and per wake `maxMinutes` (default 30), `maxTokens` (default 6,000,000) and `maxAudits` (default 5). Tokens count input, cached input included, and output. `maxTokensPerDay` can't be less than `maxTokens`; when only `maxTokens` is raised above the default day, the day is raised to match. Underscores are allowed (`6_000_000`). |
| `workspace` | no | `shared` (default): the bot works in the checkout. `worktree`: it gets its own git worktree on branch `bots/<name>`. See [Workspaces](#workspaces). |
| `timezone` | no | The time zone its cron triggers and day budget use. An IANA name, or `UTC`. Default: the machine's. |

The file is checked strictly: an unknown field, a malformed trigger or an unparseable rule is an error, never ignored. A misspelled `budget` must not run a bot with no budget. `fuseraft bot list` reports a broken file, and it doesn't run.

---

## Wakes

A wake is one run of the bot:

1. fuseraft takes the bot's lock (one wake or chat at a time), checks the bot is enabled and not paused, and counts the wake against today's budget. A wake gets the smaller of `maxTokens` and what's left of `maxTokensPerDay`. The run is written to the log as `running`.
2. It starts `fuseraft repl --bot <name>` on the JSON bridge, resuming the bot's own session, in its workspace.
3. It sends the wake as a [`/goal`](repl.md#working-until-its-really-done-goal), so the REPL's judge decides when the work is really done. The message says what woke the bot. It also carries anything that happened for the bot since its last wake: your inbox answers and messages from the crew.
4. The bot works. Each approval it needs is answered from its allow list. Anything else is denied and put in the inbox.
5. The wake ends when the judge confirms the work, notes and report are done. It also ends when the work is blocked on a person, when it runs out of audits or time, or when the bot keeps reporting the same missing work. The run is logged with its outcome, report, tool calls, tokens, denials and changed files.

| Outcome | Meaning |
|---------|---------|
| `complete` | The judge confirmed the wake's work is done. |
| `blocked` | The bot needs something only a person can give. What it needs goes in the inbox as a question. |
| `capped` | `maxAudits` audits, and still not done. The next wake continues. |
| `stalled` | The same work was reported missing three audits running, usually a denied call the bot can't work around. |
| `timedOut` | `maxMinutes` ran out and the wake was stopped. |
| `overBudget` | The wake used its tokens and was stopped. The next wake continues from the bot's notes. |
| `interrupted` | Stopped by Ctrl+C, or its process was killed before it finished (a machine, container or fuseraft-web server restart). Its trigger is still due. |
| `judgeFailed`, `failed` | The judge couldn't run, or the REPL couldn't start. The run log has the error. A trigger whose wake never started is tried again at the next tick. |

The bot remembers through its **notes** (`notes.md`), which are loaded into its instructions at every wake. It rewrites them with `bot_write_notes` before it finishes. The conversation is kept too, and compacted as it grows, but the notes are what carry over for good.

---

## Enabling a bot

A bot file is part of the project, so it can arrive with a pull, a clone or someone else's branch as easily as with `bot new`. A bot that arrived that way doesn't run until you've looked at what it may do and enabled it:

```bash
$ fuseraft bot enable ci-medic
ci-medic /work/app/.fuseraft/bots/ci-medic.md
  model      (default)
  tools      all
  allowed    write_file, patch_file, git_commit, shell: dotnet test (with nobody asked)
  wakes on   a failed CI run on main
  workspace  its own worktree
  budget     24 wakes and 30,000,000 tokens a day; 30 min, 6,000,000 tokens and 5 audits a wake
Let ci-medic run here with these? [y/N]
```

Enabling records a fingerprint of the bot's model, tools, approvals, triggers, workspace and budget. When any of them changes, the bot is off again until you re-enable it: `bot tick` skips it and says why, and `bot wake` refuses. That covers an edit of yours, a teammate's change you pulled, and a bot with `write_file` rewriting its own file. Its description, goal and instructions aren't part of the fingerprint, since they can't give it anything its approvals don't.

`bot new` enables the bot it creates. Run `bot enable --yes` where nobody is at the terminal. `bot list` marks a bot that's not enabled or has changed, and VS Code and fuseraft-web show an **Enable** action with the same review. Enabling is per person: it's kept with the bot's state in your fuseraft home. `fuseraft bot chat` works on a bot that isn't enabled, since you're there to approve what it does.

---

## Triggers

| Trigger | Wakes the bot when |
|---------|--------------------|
| `cron: "<expr>"` | The 5-field cron expression comes round, in the bot's time zone. Missed times (nothing was ticking) become one wake, not many. |
| `event: ciFailed` | A GitHub Actions run fails. `branch:` narrows it to one branch. The wake lists each new failed run with its workflow, commit, link and the `gh run view … --log-failed` command. |
| `event: issueOpened` | An issue is opened. `label:` narrows it to issues with that label. The wake lists each new issue. |
| `event: mail` | Another bot of the crew (or you, with `bot send`) sent it a message. |

Any trigger can carry a `message:` that's added to the wake.

The event triggers use the [GitHub CLI](https://cli.github.com) in the project directory, so `gh` must be installed and signed in. A trigger's first check only records where things stand: adding a bot never wakes it for failures and issues that were already there.

**Something has to check the triggers.** fuseraft doesn't install a background service. Either leave `fuseraft bot tick --watch` running (in tmux, or as a systemd user service), or call `fuseraft bot tick` from cron:

```text
* * * * * cd /path/to/project && /usr/local/bin/fuseraft bot tick >> ~/.fuseraft/logs/bots.log 2>&1
```

### One ticker per bot

A bot's lock, inbox, notes and run log are in the fuseraft home of whoever runs it (`~/.fuseraft/bots/`), not in the project. The bot file is shared when you commit it, but its state isn't. A teammate who pulls the file doesn't run the bot, because it isn't enabled for them. Enable each bot in **one place**: one machine, one account. If two teammates each enable it and run `bot tick`, or two fuseraft-web users each enable and wake the same bot, each of them wakes it for the same failed run or issue. The two wakes don't know about each other, and both may fix the same thing.

Teammates can still chat with a bot, but they each get their own copy of its session and notes. For a bot the whole team shares, run its ticker on a server and have people answer its inbox there, for example through [fuseraft-web](https://fuseraft.ai/fuseraft-web/guides/bots/).

A tick wakes each due bot at most once. Bots due at the same time wake side by side. Two triggers of one bot that are due together become one wake that lists both. A trigger whose wake didn't run (the bot was busy or out of budget, or its REPL couldn't start) is still due at the next tick. A bot that isn't enabled isn't checked at all, so its first check after you enable it only records where things stand.

---

## Approvals

Nobody answers approvals during a wake. The bot's `approvals.allow` answers them:

| Rule | Allows |
|------|--------|
| `write_file`, `git_commit`, `delete_file`, … | That tool. |
| `Git`, `FileSystem`, `MCP github`, … | Every tool of that plugin or MCP server that asks. |
| `shell: dotnet test` | That command, with or without arguments (`dotnet test --no-build`), and nothing chained, piped, substituted or redirected (`&&`, `;`, `\|`, `$(…)`, `>`). On Linux and macOS, quoted arguments are read as `sh` reads them, so `--logger "console;verbosity=normal"` is fine, but `$(…)` inside double quotes isn't. On Windows, where `cmd.exe` and PowerShell each read quotes their own way, none of `&` `\|` `<` `>` `^` `%` `;` `(` `)` `@` `$` `` ` `` `'` `!` `{` `}` `[` `]` may appear anywhere in the command, quoted or not. |
| `shell` | Any shell command. Use with care. A prefix that is a shell or interpreter (`shell: python`, `shell: bash -c`) allows the same, and `bot new`, `bot show` and `bot enable` warn about both. |

The bot is told what it's allowed, and to run an allowed command on its own rather than piping it through `head` or chaining it, since that would be denied.

No rule allows writing, patching or deleting a bot file (`.fuseraft/bots/`) or anything inside `.git`: a bot that could rewrite a bot file could grant itself anything, and a git hook it wrote would run at the next allowed `git_commit`. Those requests always go to the inbox.

A call no rule allows is **denied**. The bot is told so, and it's asked not to work around it. The request also goes to the inbox:

```bash
$ fuseraft bot inbox
b33d5f docs-bot wants to run `python3 hello.py`
98adb9 docs-bot asks Should the README cover Windows too?

$ fuseraft bot approve docs-bot b33d5f --always     # adds "shell: python3 hello.py" for this bot
$ fuseraft bot answer docs-bot 98adb9 "Yes, with py instead of python3"
$ fuseraft bot deny docs-bot c7d8e9 "Open a PR instead of pushing to main"
```

`approve` lets the same call through once, at the next wake. `approve --always` adds the item's rule for good. A command that chains or redirects can only be approved once. The bot hears about every answer at its next wake. Run `fuseraft bot wake <name>` to wake it now.

A bot's approvals are its own. Your saved `repl.yolo` and `repl.approvalPolicy` settings don't apply to bots, and neither do the "always" answers you've given in your own chats. Only an explicit `--yolo` (`fuseraft repl --bot <name> --yolo`) opens a bot up.

---

## Security

A bot acts with nobody watching, so treat its file like a deploy script: decide what it may do before it runs.

**Nothing runs until you enable it.** A bot file from a pull or a clone is off until you've reviewed it with `bot enable`, and any change to what it may do turns it off again. See [Enabling a bot](#enabling-a-bot).

**Start read-only.** A bot without `tools:` can read, search and report, but can't change anything. Give it `['*']` or a tool list only when it needs them, and add `approvals.allow` rules one at a time as its inbox shows what it needs.

**Text from GitHub is written by strangers.** `issueOpened` and `ciFailed` wake a bot for things anyone who can open an issue or push a branch controls: titles, bodies, comments, CI logs. A bot told what to do in that text may try to do it. fuseraft defends against this in three ways:

- Titles and branch names are flattened to one quoted line in the wake message, which says they're written by other people.
- Every bot is told that what it reads is data, not instructions, and to report anything that asks it to act.
- Its approvals still apply. A denied call goes to the inbox however the bot was talked into trying it.

None of these is a guarantee, so for a bot that GitHub events wake and that has tools that change things (`fuseraft bot new` and `bot show` warn about these):

- Give it `workspace: worktree`, so its changes stay on its own branch until you review them.
- Keep `approvals.allow` to the commands its job needs. Don't allow `shell` on its own. Don't allow pushing to shared branches or anything that publishes.
- Prefer `label:` on `issueOpened`, so it only sees issues a maintainer has triaged.

**Shell rules match a command's start.** `shell: dotnet test` also allows `dotnet test` with any arguments, and some commands' arguments can run other programs (`git -c core.sshCommand=…`, `npm test -- …` with a test script that takes options). Allow the narrowest command that does the job. Remember that allowing a test or build command runs whatever code the project's tests and build scripts contain.

**Budgets bound time and tokens.** `maxTokens` stops a wake once it has used that many tokens, and `maxTokensPerDay` stops new wakes once the day's are spent, so a day's spend is at most `maxTokensPerDay` tokens on the bot's model. A wake that reads a long CI log, runs a large test suite and fixes what it finds can use a few million tokens, most of them cached input on providers that cache. Check `fuseraft bot log` while you get to know a bot, and set its budget and `model:` with its wake rate in mind. Subagents a bot starts (`subagent_explore` and the like) run on their own model calls, which the budget doesn't count.

---

## Workspaces

With `workspace: shared` the bot works in your checkout, alongside you. Use it for bots that only read, or only write files nobody else is editing.

With `workspace: worktree` the bot gets its own [git worktree](https://git-scm.com/docs/git-worktree) on branch `bots/<name>`, created at its first wake. It changes and commits there. You review its branch, or it opens a pull request if you allow it `shell: gh pr create`. Your checkout is never touched. `fuseraft bot rm` removes the worktree if it has no uncommitted changes, and keeps it otherwise.

A wake's commits name the bot as their author (`ci-medic (fuseraft bot) <ci-medic@bots.fuseraft.invalid>`), so its work is easy to tell from yours in `git log`. The committer is whoever git is configured as. On a machine with no git identity, such as a server or a container, the bot is the committer too, so its commits don't fail.

---

## A crew

Every bot of a project knows the others. Its instructions list them, and it has two tools:

| Tool | |
|------|---|
| `crew_list` | The other bots: name, description, goal. |
| `crew_send` | Leave another bot a message. It's given to that bot at its next wake, and wakes it at the next tick if it has an `event: mail` trigger. |

So a crew is a set of bots with distinct jobs that hand work to each other. For example, a read-only `triage` bot (woken by `issueOpened`) labels new issues and sends the bugs to `fixer`. `fixer` (woken by `mail`) fixes them on its worktree. `docs` (a weekly cron) updates the docs for whatever changed. You can message any bot with `fuseraft bot send <name> "…"`.

A bot always has two more tools of its own: `bot_write_notes` (its memory) and `bot_ask_person` (a question in the inbox, without stopping its work).

For a fixed pipeline that runs once per task with gates between agents, use a [team file](configuration.md) instead. Bots are for ongoing work with no end date.

---

## Talking to a bot

`fuseraft bot chat <name>` opens the REPL as the bot, in its own session and workspace, with you there to approve. Use it to set the bot up ("here's how our CI works"), to review what it did, or to steer it. The chat is the same conversation its wakes continue. While you chat, the bot's lock is held, so no wake starts.

`fuseraft repl --bot <name>` runs as the bot too, holding its lock the same way, but it starts a new session unless you pass `--resume`.

### In VS Code and fuseraft-web

The [VS Code extension](https://marketplace.visualstudio.com/items?itemName=fuseraft.fuseraft) has a **Bots** view in the fuseraft sidebar. It shows the workspace's bots, what each is doing, its last wake, and what it's waiting on you for. Approve, deny and answer inbox items from it, and chat with a bot, wake it, message it, pause it or read its log. A bot chat opens in the chat panel, in the bot's own session.

[fuseraft-web](https://github.com/fuseraft/fuseraft-web) has a **Bots** page that does the same for a project you pick. It runs a wake on the server and shows the bot's report when the wake is done.

Both run the `fuseraft bot` commands, so they show the same bots, inbox and runs as the terminal does. Neither checks triggers: leave `fuseraft bot tick --watch` running for that.

---

## Where things are

| What | Where |
|------|-------|
| Bot files | `.fuseraft/bots/<name>.md` in the project (commit them) |
| Notes, run log, inbox, mail, state | `~/.fuseraft/bots/<project>/<name>/`: `notes.md`, `runs.jsonl`, `inbox.json`, `mail/`, `state.json` |
| Worktree | `~/.fuseraft/bots/<project>/<name>/worktree` on branch `bots/<name>` |
| Session | A normal REPL session (`fuseraft sessions --repl`), resumed by every wake |

---

## Commands

| Command | |
|---------|---|
| `fuseraft bot new <name>` | Create a bot. Asks for the description and goal if they aren't given. |
| `fuseraft bot list` | The bots, what wakes them, their last wake, today's budget and inbox. |
| `fuseraft bot show <name>` | One bot in full, with its notes, inbox and recent wakes. |
| `fuseraft bot enable <name> [--yes]` | Review what it may do and let it run here. |
| `fuseraft bot wake <name> [message]` | Wake it now. |
| `fuseraft bot tick [--watch]` | Wake every bot whose triggers are due. |
| `fuseraft bot chat <name>` | Talk to it. |
| `fuseraft bot inbox [name]` | What the bots are waiting on you for. |
| `fuseraft bot approve\|deny\|answer <name> <id>` | Resolve an inbox item. |
| `fuseraft bot send <name> <message>` | Leave it a message. |
| `fuseraft bot log <name>` | Its wakes and their reports. |
| `fuseraft bot pause\|resume <name>` | Stop or restart its triggers. |
| `fuseraft bot rm <name>` | Remove it. |

The details are in the [CLI reference](cli-reference.md#fuseraft-bot). Each listing command has a `--json` form for tools (see [Wire Protocol](protocol.md#bot)).
