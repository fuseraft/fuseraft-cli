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
  allow: [write_file, patch_file, create_directory, git_add, git_commit, "shell: dotnet build", "shell: dotnet test", "shell: gh"]
  ask: ["shell: gh pr merge"]
  deny: ["path: .github/workflows/**"]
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
| `approvals.ask` | no | Calls a person approves every time, even where `allow` covers them. See [Asking every time, and refusing](#asking-every-time-and-refusing). |
| `approvals.deny` | no | Calls refused outright: nobody is asked and no answer allows them. |
| `approvals.approvers` | no | Who may approve each `ask` rule, for a shared crew host to enforce. See [Who approves](#who-approves). |
| `budget` | no | `maxWakesPerDay` (default 24), `maxTokensPerDay` (default 30,000,000), and per wake `maxMinutes` (default 30), `maxTokens` (default 6,000,000) and `maxAudits` (default 5). With `teams`, `maxTeamMinutes` (default 120) limits each team run (added in v1.53.0). `maxItemMinutes` (default 120) is how long a [work item](#work-items) may sit with the bot unchanged before it's nudged, and `maxParallel` (default 1, at most 8) runs that many wakes side by side, one per work item (see [Parallel work](#parallel-work)). Both were added in v1.55.0. Tokens count input, cached input included, and output. `maxTokensPerDay` can't be less than `maxTokens`; when only `maxTokens` is raised above the default day, the day is raised to match. Underscores are allowed (`6_000_000`). |
| `teams` | no | Team files it may run with `bot_run_team`, as paths from the project root: `teams: [.fuseraft/config/swe.yaml]`. Each is named by its file name. See [Running a team](#running-a-team). Added in v1.53.0. |
| `escalate` | no | The user name or crew role a stuck [work item](#work-items) of this bot's goes to. Default: anyone. Added in v1.55.0. |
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

Enabling records a fingerprint of the bot's model, tools, approvals, triggers, workspace and budget, and of the content of each team file it may run and the markdown agent files those name. When any of them changes, the bot is off again until you re-enable it: `bot tick` skips it and says why, and `bot wake` refuses. That covers an edit of yours, a teammate's change you pulled, and a bot with `write_file` rewriting its own file. Its description, goal and instructions aren't part of the fingerprint, since they can't give it anything its approvals don't.

`bot new` enables the bot it creates. Run `bot enable --yes` where nobody is at the terminal. `bot list` marks a bot that's not enabled or has changed, and fuseraft-web shows an **Enable** action with the same review. Enabling is per person: it's kept with the bot's state in your fuseraft home. `fuseraft bot chat` works on a bot that isn't enabled, since you're there to approve what it does.

---

## Triggers

| Trigger | Wakes the bot when |
|---------|--------------------|
| `cron: "<expr>"` | The 5-field cron expression comes round, in the bot's time zone. Missed times (nothing was ticking) become one wake, not many. |
| `event: ciFailed` | A GitHub Actions run fails. `branch:` narrows it to one branch. The wake lists each new failed run with its workflow, commit, link and the `gh run view … --log-failed` command. |
| `event: issueOpened` | An issue is opened. `label:` narrows it to issues with that label. The wake lists each new issue. |
| `event: mail` | Another bot of the crew (or you, with `bot send`) sent it a message. |
| `event: work` | A [work item](#work-items) is queued at its station and ready (every item it depends on is done). It wakes again for an item sent back to it. Added in v1.55.0. |
| `event: poll` | `command:` lists items the bot hasn't seen. See [Polling any system](#polling-any-system). Added in v1.55.0. |

Any trigger can carry a `message:` that's added to the wake.

`ciFailed` and `issueOpened` read GitHub through the [GitHub CLI](https://cli.github.com) by default, so `gh` must be installed and signed in. `forge: gitlab` reads GitLab through [glab](https://gitlab.com/gitlab-org/cli) instead (failed pipelines with `--ref` for `branch:`, issues with `--label`), and `forge: azure` reads Azure DevOps through `az` with the azure-devops extension and its defaults set (`az devops configure --defaults organization=… project=…`): failed pipeline runs, and open work items, tagged `label:` when given. These were added in v1.55.0. The GitLab and Azure DevOps shortcuts are tested against those tools' documented JSON, not yet against live GitLab or Azure DevOps projects. For any other system, use a poll trigger.

A trigger's first check only records where things stand: adding a bot never wakes it for failures and issues that were already there.

### Polling any system

A poll trigger runs a command in the project, through the shell, and wakes the bot for the items in its output it hasn't seen:

```yaml
triggers:
  - event: poll
    command: ./scripts/open-tickets.sh
```

The command prints a JSON array. Each item needs an `id` (any text, unique in the list) and a `title`, and may have a `url` and a `detail`:

```json
[{"id": "OPS-214", "title": "Login button does nothing", "url": "https://tickets.example.com/OPS-214"}]
```

So anything with an API or a CLI can feed a bot: Jira, Linear, ServiceNow, a database query, a shared mailbox. The first check records the ids it sees. After that, an id that wasn't in the last output wakes the bot. An item that drops out of the list and comes back is new again. The command is part of what you enable, like every other trigger field. A command that fails or prints something that isn't a JSON array is reported at the tick, and wakes nobody. Titles are flattened to one line and marked as written by someone else, as issue titles are.

`queue: <bot>` on a `poll`, `ciFailed` or `issueOpened` trigger queues each new item as a [work item](#work-items) at that bot's station, instead of waking the bot the trigger belongs to. A bot that does nothing but feed the queue never spends a token:

```yaml
triggers:
  - event: poll
    command: ./scripts/open-tickets.sh
    queue: builder
```

Each item is queued once: its source (`<bot>:<trigger>:<id>`) is remembered.

**Something has to check the triggers.** fuseraft doesn't install a background service. Either leave `fuseraft bot tick --watch` running (in tmux, or as a systemd user service), or call `fuseraft bot tick` from cron:

```text
* * * * * cd /path/to/project && /usr/local/bin/fuseraft bot tick >> ~/.fuseraft/logs/bots.log 2>&1
```

### Crews across machines

A bot's lock, inbox, notes and run log are in the fuseraft home of whoever runs it (`~/.fuseraft/bots/`), not in the project. The bot file is shared when you commit it, but its state isn't. So when you and a teammate both enable a bot and both leave `bot tick --watch` running, or you run it on your laptop and on a desktop, something has to stop both machines waking it for the same failed run.

That's the **crew lease**. When the project has a git remote (`origin`), the first machine that ticks takes the project's crew, and every other machine stands by:

```text
$ fuseraft bot tick --watch                  # on the laptop
This machine runs the crew now. Other machines stand by; see fuseraft crew.

$ fuseraft bot tick --watch                  # on the desktop
The crew runs on sam on laptop. This machine stands by, and takes over if that stops (or run fuseraft crew take).
```

A machine's name in the crew is its git `user.name` and host name.

- The lease is a ref on the remote, `refs/fuseraft/crew/lease`, written with a conditional push, so two machines can't both take it. It holds no code and no branch: just who runs the crew, until when, and where each bot's triggers stand. The machine running the crew renews it every 10 minutes, and it lapses after 30.
- When it lapses (the laptop went to sleep), the next machine that ticks takes the crew over and carries each bot's triggers on from where the last machine left them, so nothing is woken twice and nothing is missed. A bot paused there stays paused.
- On top of that, each wake **claims** what it's woken for, a failed run, an issue or a cron time, with a ref that can only be created once (`refs/fuseraft/crew/claims/…`). Even two machines that both believe they run the crew wake a bot for one failure once. Claims are pruned once the triggers have moved past them.
- If the remote can't be reached, a machine wakes no shared bot until it can check again. It doesn't guess.
- Waking or chatting with a shared bot by hand (`bot wake`, `bot chat`) is refused on a machine that stands by, with the machine that runs the crew named.

`fuseraft crew` says where the crew runs. `fuseraft crew take` moves it to this machine (the other one stops at its next check), and `fuseraft crew release` hands it off before you shut a machine down. Your git credentials are what the lease uses: whoever can push to the repository can take the crew. In a project whose remote you can't push to, or if you'd rather not put refs on it, `fuseraft crew lease off` turns the lease off for this machine, and every machine running the bots then wakes them on its own, as before.

Without a remote there's nothing to coordinate through, so the crew simply runs where you run it.

### Personal bots

A bot that's only yours, such as a morning summary of your own PRs, shouldn't be in the repository or move between machines with the crew. Create it with `fuseraft bot new <name> --personal`. Its file goes in your fuseraft home (`~/.fuseraft/bots/<project>/.personal/<name>.md`) instead of the project. It knows the project's crew and can message it, but it runs on the machine it's defined on, standing by or not. A personal bot can't have the name of one of the project's bots.

### Every machine on one page

`fuseraft bot serve` is `bot tick --watch` with an API: it runs the project's bots on this machine and serves them (`GET /bots`) to a dashboard. In [fuseraft-web](https://fuseraft.ai/fuseraft-web/guides/bots/), add each machine's `bot serve` as a daemon. The Bots page then lists every machine you can use, with where its crew stands, its bots, and what they're waiting on you for, and you approve, answer and wake them from there.

```bash
FUSERAFT_SERVE_TOKEN=... fuseraft bot serve --bind 0.0.0.0 --tls-cert cert.pem --tls-key key.pem
```

It takes `fuseraft serve`'s security options: `127.0.0.1` unless you bind elsewhere, a token for anything else, `--tokens-file` for a token per client (a `read` token can look but not answer or wake), and TLS. Its API is in the [Wire Protocol](protocol.md#bot-serve).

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

$ fuseraft bot approve docs-bot b33d5f --always     # adds "shell: python3 hello.py" to its approvals.allow
$ fuseraft bot answer docs-bot 98adb9 "Yes, with py instead of python3"
$ fuseraft bot deny docs-bot c7d8e9 "Open a PR instead of pushing to main"
```

`approve` lets the same call through once, at the next wake. `approve --always` adds the item's rule for good, by writing it into the bot file's `approvals.allow`: commit that one-line change, so what the bot may do is reviewed with the code and the same on every machine. Since a person just approved that rule, the bot stays enabled. If the file was changed since the bot was loaded, or its `approvals` are written in a way the edit doesn't recognise, the rule is kept as a grant on this machine instead, and `bot show` lists it with the file's rules. A command that chains or redirects, or one an `ask` rule covers, can only be approved once. The bot hears about every answer at its next wake. Run `fuseraft bot wake <name>` to wake it now.

A bot's approvals are its own. Your saved `repl.yolo` and `repl.approvalPolicy` settings don't apply to bots, and neither do the "always" answers you've given in your own chats. Only an explicit `--yolo` (`fuseraft repl --bot <name> --yolo`) opens a bot up, and not past its `deny` rules.

### Asking every time, and refusing

A bot that may run `gh` shouldn't merge a pull request or cut a release on its own, and one that edits code shouldn't touch the deploy pipeline. Two more lists say so:

```yaml
approvals:
  allow: [write_file, patch_file, git_commit, "shell: gh", "shell: dotnet"]
  ask:   ["shell: gh pr merge", "shell: gh release", "shell: terraform apply"]
  deny:  ["shell: terraform destroy", "shell: kubectl delete", "path: .github/workflows/**", "path: infra/prod/**"]
```

- **`ask`**: the call goes to the inbox even though `allow` covers it, and a person approves it once. "Approve always" isn't offered for it: it's asked every time.
- **`deny`**: the call is refused. Nobody is asked, nothing goes to the inbox, and neither an approval nor `--yolo` lets it through. The run log records it with the rule that refused it. It holds in `bot chat` too, with you there.

Both take the rules `allow` does, plus `path: <glob>`: a file the file tools write, patch, move or delete (`infra/**`, `**/*.tf`). A path rule covers the file tools, not shell commands, so a bot that may run `shell` can still change those files with `sed`: deny the commands too, or don't allow `shell`.

They're also read more strictly than `allow`. `shell: terraform destroy` covers the command wherever it runs: in a chain (`cd infra && terraform destroy`), a pipe, `$(…)`, by its full path (`/usr/local/bin/terraform destroy`), and, where a command runs code that can't be read (`bash -c "…"`, `eval`), whenever it's named in it.

Every bot also has rules nothing turns off. They're refused like `deny`:

- A force, delete or mirror push (`--force`, `-f`, `--force-with-lease`, `+branch`, `:branch`, `--delete`, `--mirror`) to anything but the bot's own `bots/…` branch, or with no branch named.
- The cloud metadata endpoint (`169.254.169.254`, `metadata.google.internal`), which hands out the machine's credentials.

These come on top of what the shell tool refuses for everyone (wiping the filesystem or a home directory, writing a raw device, piping a download into a shell, `sudo`), and the credential files and `.env` the REPL's [default protections](security.md#credential-files) keep out of reach.

The bot is told its `ask` and `deny` rules and the built-in ones, so it doesn't spend a wake trying them. Changing `ask` or `deny` turns the bot off until it's enabled again, as a change to `allow` does.

### Who approves

When several people answer a crew's inbox, some calls should be answered by only some of them: a production deploy by whoever is on call, a release by its owner. `approvers` names them, per `ask` rule:

```yaml
approvals:
  ask: ["shell: gh release", "shell: terraform apply"]
  approvers:
    "shell: terraform apply": [owner, sam]
```

Each name is a person's user name or a crew role (`owner`, `operator`). The first `ask` rule that covers a call decides who approves it. An `ask` rule with no approvers can be answered by anyone who may answer the inbox. Every inbox item lists its approvers (`approvers` in [`bot inbox --json`](protocol.md#botinboxitem)), taken from the bot file as it is now, so a reviewed change to them applies to items already waiting.

fuseraft can't tell people apart at a terminal: whoever can run `fuseraft bot approve` in that home answers. A host that signs people in enforces `approvers`. [fuseraft-web's shared crews](https://fuseraft.ai/fuseraft-web/guides/crews/) refuse an answer from anyone not named, or not holding a named role, and record who answered in the [audit log](#the-audit-log). A change to `approvers` turns the bot off until it's enabled again, as a change to its rules does.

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

**Every decision is logged.** See [The audit log](#the-audit-log).

**Budgets bound time and tokens.** `maxTokens` stops a wake once it has used that many tokens, and `maxTokensPerDay` stops new wakes once the day's are spent, so a day's spend is at most `maxTokensPerDay` tokens on the bot's model. A wake that reads a long CI log, runs a large test suite and fixes what it finds can use a few million tokens, most of them cached input on providers that cache. Check `fuseraft bot log` while you get to know a bot, and set its budget and `model:` with its wake rate in mind. Subagents a bot starts (`subagent_explore` and the like) run on their own model calls, which the budget doesn't count.

---

## Workspaces

With `workspace: shared` the bot works in your checkout, alongside you. Use it for bots that only read, or only write files nobody else is editing.

With `workspace: worktree` the bot gets its own [git worktree](https://git-scm.com/docs/git-worktree) on branch `bots/<name>`, created at its first wake. It changes and commits there. You review its branch, or it opens a pull request if you allow it `shell: gh pr create`. Your checkout is never touched. `fuseraft bot rm` removes the worktree if it has no uncommitted changes, and keeps it otherwise.

A wake's commits name the bot as their author (`ci-medic (fuseraft bot) <ci-medic@bots.fuseraft.invalid>`), so its work is easy to tell from yours in `git log`. The committer is whoever git is configured as. On a machine with no git identity, such as a server or a container, the bot is the committer too, so its commits don't fail.

---

## Running a team

A bot can hand work to a [team](configuration.md): a flow such as plan → build → test → review, whose gates decide when the work is done. List the team files it may run, and in a wake it gets the `bot_run_team` tool:

```yaml
teams: [.fuseraft/config/swe.yaml]
budget:
  maxTokens: 8_000_000
  maxTeamMinutes: 90
```

`fuseraft bot new builder ... --team .fuseraft/config/swe.yaml --team-minutes 90` writes both for a new bot (added in v1.55.0).

The bot calls `bot_run_team` with the team's name (`swe`) and a task. The wake runs `fuseraft run --bridge` on the team file in the bot's workspace and waits for it to finish. The team run is held to the bot's limits:

- **Approvals.** Every shell command, file write and other mutating tool call the team's agents make is answered by the bot's approvals, exactly as the bot's own calls are: `allow` lets it through, `ask` and anything not allowed are denied and go to the inbox, `deny` is refused. The team file's own `security` still applies on top, so the narrower of the two wins. A flow edge with `approve: true` is denied, since nobody is there to approve it.
- **Tokens.** The team's tokens count against the wake's `maxTokens` and the day's `maxTokensPerDay`. The wake checks after each model call. A team run that reaches the budget is stopped, and so is the wake.
- **Time.** A team run has its own limit, `maxTeamMinutes`. The wake's `maxMinutes` clock stops while a team runs, so the bot still has time to read the report.
- **Evidence.** Each team run is logged with the wake: the team, the task, how it ended, its turns, tokens, denials, last message and session id (resumable with `fuseraft run --resume <id> -c <team file>`). The log is updated after each of the team's turns, so `bot log --json` shows a running team run's session, turn count, current agent and tokens (since 1.55.0). Every event the run sent (turns, gate corrections, approvals and their answers, the result) is kept in `runs/<run>/team-<n>.jsonl` in the bot's state folder. `bot log --json` shows them as `teamRuns`.

The tool tells the bot how the team run ended, what was denied, and the team's last message.

A team run that stops before it completes (it timed out, ran out of budget, was interrupted, or failed) keeps its checkpoint. The bot continues it with `bot_run_team`'s `resume`, the run's session id, instead of starting over, under the same approvals and budget (added in v1.55.0). Only a team run of the bot's own, of that team and not completed, can be resumed. To ask for it, message the bot or wake it with "Resume the swe run 9f3a…".

A team file the bot runs is part of what you enable: it chooses models and can start MCP servers. Changing it, or one of the agent files it names, turns the bot off until you enable it again. The wake also checks this before each team run, so a team file changed during a wake (by the bot, say) doesn't run.

A team run can't run in a shell container yet. In a wake started with `--sandbox container`, `bot_run_team` is refused rather than run outside the container. `bot chat` doesn't offer it, since only a wake holds a team to the bot's budget.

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

A crew whose build station runs a team is the start of a software factory: stations that take work in, build it with gates, repair CI and review requests, with people answering what matters. [Build a software factory](https://fuseraft.ai/fuseraft-web/guides/software-factory/) walks through four stations in fuseraft-web.

---

## Work items

A crew carries work as items. Each item is at one bot's station, and moves from station to station until it's done:

| State | |
|-------|---|
| `queued` | Waiting at its station. Ready once every item in its `dependsOn` is done. |
| `claimed`, `building`, `inReview` | A bot is working on it: its owner. |
| `waitingOnPerson` | In the exception queue: only a person can unblock it. |
| `done`, `failed`, `cancelled` | Finished. Kept, with their history, for 30 days. |

Every crew bot has the work tools (added in v1.55.0):

| Tool | |
|------|---|
| `work_list` | The items at its station, or the crew's with `all`; one item in full with its id. |
| `work_add` | Queue an item at a station, to break a request into items. `dependsOn` orders them. |
| `work_take` | Take a ready item at its station before working on it, so no other wake does. |
| `work_update` | Move its item to `building`, `inReview`, `done` or `failed`, with a note and its branch. |
| `work_pass` | Hand its item to another station, or back to an earlier one with what needs fixing. |
| `work_block` | Put an item in the exception queue, with what it waits on and, optionally, who should answer. |

An `event: work` trigger wakes a bot when an item is ready at its station. People and tools reach the same items with [`fuseraft work`](cli-reference.md#fuseraft-work): `add`, `list`, `show`, `resolve` (answer an item waiting on a person and queue it again), `pass`, `cancel` and `retry`. In fuseraft-web the Work page is the console for them.

Each item keeps its history (who moved it where, and why), its branch, the [gate reports](#gate-reports) of its team runs, how many times it was sent back to a station it had already been at (rework), and what it cost: each wake's tokens are shared between the items it changed.

**Stuck items.** An item a bot has had for its `maxItemMinutes` with no change is nudged: the bot gets a message saying so (which wakes it, with an `event: mail` trigger). Unchanged for as long again, the item goes to the exception queue for the bot's `escalate` person. The tick does this on the machine that runs the crew.

**Dropped items.** An item still queued at a station, unchanged, after the wake told about it has ended (it failed, was stopped at `maxMinutes`, or passed the item over) is offered again on the next tick. After three offers it goes to the exception queue for the bot's `escalate` person, saying how many wakes dropped it, so nothing waits unseen. Added in v1.55.1.

Items live in `~/.fuseraft/bots/<project>/items.json` and travel in the crew's lease, so the machine that takes the crew over carries on with them, and a machine standing by shows them.

### Gate reports

A team run started with `bot_run_team` writes what it proved to `.fuseraft/reports/<item>.json` in the bot's workspace (`<bot>-<run>-<n>.json` when it isn't for an item): every handoff its gates checked, those that blocked and were corrected, which agent ended the flow, and the gates on that last handoff. The bot is told to commit it with the change, so whoever reviews the branch or pull request sees which gates passed, whatever forge holds it. Pass `item` to `bot_run_team` to link the report to a work item. A resumed run adds to the report of the run it continues. Added in v1.55.0.

### Parallel work

A bot with `workspace: worktree`, an `event: work` trigger and `budget.maxParallel` above 1 works on that many items at once. Each ready item gets a wake of its own, in its own worktree on branch `bots/<name>-<item>`, holding a lock for that item (not `bots/<name>/<item>`: git can't have that next to the bot's own `bots/<name>`). A lane starts a conversation of its own rather than resuming the bot's, and its worktree is removed when the wake ends with nothing uncommitted; the branch stays. The bot's other triggers still wake it one at a time. Lanes share the bot's notes and budget: each lane is a wake against `maxWakesPerDay` and `maxTokensPerDay`. Added in v1.55.0.

---

## Organization policy

Platform engineering can set a policy that every bot and team on a machine follows, and that a project can tighten but not loosen: deny rules, ask rules and their approvers on top of every bot's own, budget ceilings, and gates every team's handoff to `end` must check. See [Organization policy](governance.md#organization-policy). Added in v1.55.0.

---

## Talking to a bot

`fuseraft bot chat <name>` opens the REPL as the bot, in its own session and workspace, with you there to approve. Use it to set the bot up ("here's how our CI works"), to review what it did, or to steer it. The chat is the same conversation its wakes continue. While you chat, the bot's lock is held, so no wake starts.

`fuseraft repl --bot <name>` runs as the bot too, holding its lock the same way, but it starts a new session unless you pass `--resume`.

### In fuseraft-web

[fuseraft-web](https://github.com/fuseraft/fuseraft-web) has a **Bots** page for a project you pick. It shows the project's bots, what each is doing, its last wake (with the team runs it started), and what it's waiting on you for. Approve, deny and answer inbox items from it, and wake a bot, message it, pause it or read its log. It runs a wake on the server and shows the bot's report when the wake is done. The VS Code extension doesn't manage bots.

It runs the `fuseraft bot` commands, so it shows the same bots, inbox and runs as the terminal does, marks personal bots, and says where the project's crew runs, with a button to take it over or hand it off. It doesn't check triggers: leave `fuseraft bot tick --watch` (or `bot serve`) running for that. It also shows the bots on other machines, through [`bot serve`](#every-machine-on-one-page).

### The audit log

Each bot keeps an audit log: every call its rules allowed, asked about or refused, with the rule that decided; every answer from the inbox, with who gave it; every call in `bot chat`; every wake; every `bot enable`, with what it allowed; and every pause, resume and message from a person, with who sent it. The waker writes it, outside the bot's model.

```bash
$ fuseraft bot audit ci-medic
12-07 09:00:02 woke: a failed CI run on main [wake 3f9a1c]
12-07 09:01:40 allowed run `dotnet test` (allow: shell: dotnet test) [wake 3f9a1c]
12-07 09:03:12 refused run `git push --force origin main` (built-in: a force, delete or mirror push …) [wake 3f9a1c]
12-07 09:03:30 asked run `gh pr merge 41` (ask: shell: gh pr merge) [wake 3f9a1c]
12-07 09:20:05 approved run `gh pr merge 41` (once) by alice (token web) [inbox 3f9a1c]

$ fuseraft bot audit ci-medic --verify
✓ 214 lines, chain intact. Head 9c41e07d2b5a (keep it somewhere else and check against it later with --expect)
```

The log is append-only and hash-chained: each line carries the SHA-256 of the line before it and of itself. Editing, inserting, removing or reordering a line breaks the chain from there on, and `--verify` names the line. A log cut short, or written again from the start, still has an intact chain: check it against a head you kept somewhere else with `--verify --expect <hash>`, which fails unless that line is still there. A dashboard reading [`GET /bots/{name}/audit`](protocol.md#bot-serve) can keep the head for you.

The log is in the bot's state folder, which no rule lets the bot's file tools write. Its shell runs as you, though, so for a bot that may run shell commands, run its wakes with `--sandbox container` (its shell then can't reach your home folder) or keep the heads off the machine.

---

## Where things are

| What | Where |
|------|-------|
| Bot files | `.fuseraft/bots/<name>.md` in the project (commit them) |
| Personal bot files | `~/.fuseraft/bots/<project>/.personal/<name>.md` |
| Where the crew runs | `refs/fuseraft/crew/lease` on `origin`; this machine's last check in `~/.fuseraft/bots/<project>/crew.json` |
| Notes, run log, audit log, inbox, mail, state | `~/.fuseraft/bots/<project>/<name>/`: `notes.md`, `runs.jsonl`, `audit.jsonl`, `inbox.json`, `mail/`, `state.json` |
| Which project a bot folder is for | `~/.fuseraft/bots/<project>/project.json`: the project's path, for tools that list bots by project. Added in v1.55.1 |
| Worktree | `~/.fuseraft/bots/<project>/<name>/worktree` on branch `bots/<name>`; a parallel lane's in `lanes/<item>` on `bots/<name>-<item>` |
| Work items | `~/.fuseraft/bots/<project>/items.json` |
| Gate reports | `.fuseraft/reports/` in the bot's workspace, committed with its change |
| Session | A normal REPL session (`fuseraft sessions --repl`), resumed by every wake |

---

## Commands

| Command | |
|---------|---|
| `fuseraft bot new <name> [--personal]` | Create a bot. Asks for the description and goal if they aren't given. `--personal` keeps it out of the project. |
| `fuseraft bot list` | The bots, what wakes them, their last wake, today's budget and inbox. |
| `fuseraft bot show <name>` | One bot in full, with its notes, inbox and recent wakes. |
| `fuseraft bot enable <name> [--yes]` | Review what it may do and let it run here. |
| `fuseraft bot wake <name> [message]` | Wake it now. |
| `fuseraft bot tick [--watch]` | Wake every bot whose triggers are due. |
| `fuseraft bot serve` | `tick --watch`, plus the API a dashboard reads. |
| `fuseraft bot chat <name>` | Talk to it. |
| `fuseraft bot inbox [name]` | What the bots are waiting on you for. |
| `fuseraft bot approve\|deny\|answer <name> <id>` | Resolve an inbox item. |
| `fuseraft bot send <name> <message>` | Leave it a message. |
| `fuseraft bot log <name>` | Its wakes and their reports. |
| `fuseraft bot audit <name> [--verify]` | Every decision about what it did, and who made it; `--verify` checks the log wasn't edited. |
| `fuseraft bot pause\|resume <name>` | Stop or restart its triggers. |
| `fuseraft bot rm <name>` | Remove it. |
| `fuseraft crew` | Which machine runs the project's crew. |
| `fuseraft crew take\|release` | Run the crew on this machine, or hand it off. |
| `fuseraft crew lease on\|off` | Coordinate through the remote, or not, on this machine. |
| `fuseraft work [list\|show\|add\|resolve\|pass\|cancel\|retry]` | The crew's work items. |
| `fuseraft policy` | The organization policy in force, and the team files that break it. |

The details are in the [CLI reference](cli-reference.md#fuseraft-bot). Each listing command has a `--json` form for tools (see [Wire Protocol](protocol.md#bot)).
