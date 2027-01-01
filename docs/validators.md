---
title: "Gates"
description: "Gates are deterministic checks that block a handoff until real evidence exists on disk. This page covers what each check verifies, the file formats they expect, and what happens when an agent gets stuck."
---

A **gate** blocks a handoff until real evidence exists: a brief on disk, a test report backed by commands that actually ran, every planned file written. Gates read files and the run's recorded actions; they never call a model. The same inputs always give the same answer.

You declare gates on edges with `requires:`. The full list of checks, with their arguments, is in [Configuration → Gates](configuration.md#gates). This page goes deeper on what each one verifies and the formats they expect.

```yaml
flow:
  start: Developer
  steps:
    Developer:
      - to: Tester
        requires:
          - filesWritten: brief.files_to_change
          - commandSucceeded: brief.verify_command
```

When a gate fails, the agent gets a correction message naming exactly what's missing, and runs again. It never sees the next agent's turn until every gate on the edge passes.

---

## Where evidence comes from

Every run records each file write, shell command (with exit code) and git commit in the change log and the evidence graph (see [What every run records](configuration.md#what-every-run-records)). Gates read those records rather than the agent's prose, so "I ran the tests" only counts if a test command actually ran and exited 0.

A file the agent changed without naming it, say through `sed` in `shell_run`, is still recorded if the agent has read or written that file before. So is such a file found changed between tool calls, by an editor or a background job; it counts toward freshness but not as a file written.

### How commands are recorded

Each execution is one record in the change log (`commandsRun`) and one `CommandRun` node in the evidence graph. Both carry the command, its exit code and its output (all of it up to 4096 characters, else its first and last 2048, so a verdict printed last is kept), plus the agent, turn and session. A parallel branch's record also has its batch and branch number. A record is kept only when the checkpoint saved the turn or branch that ran it.

| How it ran | Recorded command | Exit code | `via` |
|------------|------------------|-----------|-------|
| `shell_run`, a check step, an ACP agent's command run through fuseraft's terminal | The command | Its own | none |
| `shell_run_script` | The script body, as it ran (it runs from a temporary file) | The script's | `script` |
| `shell_run_background` | The command, under `commandsStarted` and a `CommandStarted` node | none: only the start is known | `background` |

A command that was denied, timed out or couldn't start has no exit code. Commands run inside a script have no record of their own: the shell reports only the script's exit status. Commands an ACP agent runs with its own tools are logged as events, not recorded as evidence.

**A command is its whole text.** Every gate that matches a command against these records (`commandSucceeded`, `testReport` and `acceptanceCriteriaPassed`) compares the same way:

- The whole recorded command, as it was invoked: for `shell_run_script`, the whole body.
- Equal after every run of whitespace (spaces, tabs, line breaks) becomes one space and the ends are trimmed. Whitespace inside quotes is collapsed too.
- Case-sensitive, and never part of a command: `echo pytest` and `pytest --lf` aren't `pytest`, and `Pytest` isn't either.
- From this session, as saved: runs from an earlier session, and runs a stopped try made before it was saved, don't count. Runs in the branches of a parallel step count at the join.
- Never from free text: a report's `evidence` or `output`, or an agent's message, can't stand in for a run.
- A background launch records no exit status, so it is never a completed command. A line inside a script isn't a command of its own.
- The last run decides. A command that passed and then failed (or never finished) on a later run isn't passing; run it again after the fix. This holds for a negative test's expected failure too.

### A pass goes stale when the files change

A passing run shows the files as they were when it ran. `commandSucceeded`, `testReport` (both its `PASS` rows and its negative tests) and `acceptanceCriteriaPassed` count a run only while the files it depends on are as they were when it started. A run that passed, followed by an edit to a file it depends on, fails the gate with "`src/calc.py` changed after it ran", until the command runs again after the last change.

- **Order.** Every shell run and file change gets a place in one order for the session. A run takes its place when it starts; a file change when it's made. Files a command changes itself (a formatter, `sed -i`) share its place, so a run's own edits never void it, unless another file-changing tool call ran alongside it (a parallel branch) or a background job has been started this session: then its changes can't be told from theirs and count as after it, and a second run, which changes nothing, passes. Parallel branches share one working tree and one order, so an edit in one branch after a test in another makes that test stale at the join.
- **Content, not just order.** Each change records the file's SHA-256 before and after. A file that changed and was put back exactly as it was is the state the run saw, so the run stays fresh. A file created after the run and removed again doesn't count either. A change whose content before or after isn't known counts as a change.
- **Which files: `dependsOn`.** `dependsOn` on `commandSucceeded` and `testReport`, and `depends_on` in an acceptance criterion, name the files a pass depends on, and fuseraft reads them itself: when each shell run starts and finishes it hashes every file the globs match, whether or not a tool ever opened it, and the gate hashes them again. A file any process edited, created, renamed or deleted (a shell command, a background job, an editor, a stopped try) makes the pass stale. So does a glob fuseraft can't read in full, when the run started or finished or at the gate: one that matches no file, a file it can't read, a file over 256 MB, more than 2 GB of files, or more than 100,000 files in the folder it walks. So does a run recorded before the gate named the glob (a glob added to the team file before a resume, say). Ignored and untracked files count like any other; `.git/`, `.fuseraft/`, the team's artifacts and the change log never do. *Added in v1.64.0.*
- **Which files: without `dependsOn`.** Only files fuseraft saw change count: ones written through the file tools, and ones the agent had read or written that changed while a tool ran or between tool calls (see [Where evidence comes from](#where-evidence-comes-from)). That check compares size and timestamp first and hashes files up to 4 MB, so a change that keeps both (`touch -d`, `rsync -t`) isn't seen, and a larger file that changed counts as changed whatever it now holds. A file no tool opened and that a shell command or another process changed is invisible, so a pass can't go stale through it. Declare `dependsOn` for a check that must not miss one.
- **Globs.** `*` (any name) and `**` (any folders), relative to the work folder (the sandbox root when there is one, otherwise the folder fuseraft runs in), rooted, or under `~/`; a glob with no wildcard names one file. `?`, `[...]`, `{a,b}` and a leading `!` mean nothing here: the team file fails to load, and a criterion fails, rather than match them as names. A glob is read from the folder before its first wildcard, so `src/**` walks only `src/`; symlinked folders aren't followed. The team's `dependsOn` may name files outside the work folder; a brief's `depends_on` may not, since an agent writes the brief, and a criterion that tries fails. A brief's `depends_on` that isn't a glob or a list of globs fails its criterion too.
- **Cost.** Every read hashes every matched file: no hash is remembered by size and timestamp, since a file swapped with both kept would then record the content it replaced. Each shell run reads each declared glob as it starts and again as it finishes, and each gate check reads the glob it names once more. On this repository, with 8 cores, `src/**` (260 MB) takes about 120 ms a read, `src/**/*.cs` about 60 ms, and `**` (13,000 files, 890 MB) about 700 ms; a folder of many small files costs more in the walk than in the hashing. Name the folders a check needs rather than `**`.
- **Resume and compaction.** The order, the contents and each run's dependency digests are saved in the change log (`seq` and `inputs` on each command, `fileStates` on each entry) and in the graph (`seq`, `contentHash`, `priorHash`, `inputs`), so they survive a checkpoint, a compaction and a resume. A stopped try's records are dropped on resume but its edits are still on disk: each file it left different from the saved record gets one change after everything saved, and a `dependsOn` glob it changed no longer matches the saved run's digest. A file it put back as it was doesn't count.
- **What it can't see.** fuseraft doesn't work out what a command reads. A change made while a run is in progress by something fuseraft doesn't track (an editor, a process it didn't start) is taken as the run's own, and a change after the gate passed can't void it. Check steps' and ACP agents' terminal runs record their dependency digests like any run, but the files they change are found at the next tool call and count as after them. Records written before v1.64.0 carry no order or contents: their file changes never make a run stale, and their runs order before anything recorded since, so a change made after upgrading does. `relatedTestsPass` and check steps run their command when they're checked, so they're always fresh. `reviewJudgement` reads the reviewer's verdict and isn't checked against later changes.

Commands are matched by their text, not by an id: a gate's command is written before the run (by the team or in a brief), and the shell tools show the agent no run id to cite. No record or checkpoint changes. A team whose `commandSucceeded` pattern matched part of a longer command, or matched in another case, now fails until the agent runs the command exactly as written; the failure names the run that came closest.

**A pass needs an exit status that can show a failure.** `commandSucceeded` and `testReport` read each command that exited 0 (a script's body, for `shell_run_script`) and sort it three ways:

| Verdict | Means | Counts |
|---------|-------|--------|
| Safe | A failure of any program in it reaches its exit status | Yes |
| Unsafe | Some failure can still end in exit 0, or it can exit 0 without running its programs | No: "exits 0 even when it fails", with the construct |
| Indeterminate | What it does to its status can't be worked out from its text | No: "can't be checked", with what to change |

The analyzer follows bash's rules for the shell it reads. It tries each program in the command failing while everything else succeeds (its first run, and its second when it's in a loop, a function or substituted text), and each condition both ways. A pass is safe only when no such run exits 0, and no run that succeeds exits 0 having skipped every program.

- **Programs** are the commands that can fail the work: anything but builtins and common utilities, which are taken to succeed (`echo`, `cd`, `export`, `cat`, `mkdir`, `rm`, `sed`, `sleep`, `kill`, …).
- **Tests** (`test`, `[`, `[[`, `((`, `grep`, `read`, …) go either way where they guard other work: an `if`, `while` or `until` condition, or the left of `&&`. Anywhere else they count as checks. In a command made only of tests, the tests are the check.

It reads: lists (`;`, newlines, `&&`, `||`), pipelines, `!`, subshells and `{ }` groups, `if`, `case`, `for`, `while`, `until`, functions (a function named like a program runs instead of it), `set -e`/`-o pipefail`/`+e`, `shopt -s inherit_errexit`, `$( )` and backticks, `<( )`/`>( )`, `&` with `wait`, `exit`/`return` with a literal, `$?`, a saved `$?` or `${PIPESTATUS[n]}`, `eval` and `bash -c` with literal text, `exec`, `command`, `env`, redirections, heredocs and comments.

**Unsafe** (not counted):

- A fallback that can end in 0: `|| true`, `|| :`, `|| echo …`, `|| exit 0`, a retry (`pytest || pytest --last-failed`), `[ -d build ] || mkdir build`. `|| exit 1` keeps the failure; use `mkdir -p build && …`.
- Programs one after another without `set -e`: `npm ci; npm test`, `pytest; echo done`. Join them with `&&` or start with `set -e`.
- Where bash ignores `set -e`: the left of `&&` or `||` (`set -e; pytest a && pytest b; echo done`), an `if` or `while` condition, a function or subshell called from one (`f || exit 1`), and a command substitution unless `shopt -s inherit_errexit` is set.
- A command substitution whose status is dropped: `echo "$(pytest)"`, `local out=$(pytest)`, `export OUT=$(pytest)`. A bare assignment, `out=$(pytest)`, keeps it.
- A process substitution, `diff <(pytest) expected.txt`: nothing collects its status.
- A pipe without `set -o pipefail`: the status is the last stage's.
- A background job not collected with `wait $!` (or `pid=$!` … `wait $pid`). A bare `wait` exits 0 whatever the job returned, and a subshell can't wait for its parent's job.
- An `if` with no `else` or a `case` with no `*)`, which can run nothing; a `for` over an expansion that can be empty; a loop whose status is only its last pass's.
- `exit 0` or `return 0` after the failure.

**Indeterminate** (not counted either): `eval "$cmd"` or `bash -c "$CMD"` with a built string, `source "$FILE"` from a variable, a `trap` whose action could exit (anything but plain utilities like `rm`, `kill` and `echo`), `exit $code` with a value it can't follow, `wait` on several jobs or on a pid it can't follow, `;;&`, `coproc`, a command with too many paths to check, and syntax it can't read: an unclosed quote, a heredoc with `$( )` in it, `$( case … ) … )`, or text in `$(( ))` that isn't arithmetic. These can be fine, but nothing in their text shows it. Run the test as a plain command instead.

`! cmd` is unsafe too: it exits 0 whenever `cmd` fails, for any reason, including a crash, a kill or a command that couldn't start (exit 127). `if ! cmd; then exit 1; fi` is safe, because the failure still reaches the exit status. A test that expects a failure is written as a [negative test](#negative-tests) instead.

**Accepted**: `cmd || exit 1`, `set -euo pipefail`, `wait $!`, `rc=$?; …; exit $rc`, `exit ${PIPESTATUS[0]}`, `eval '…'` and `bash -c '…'` with literal text (read as a fresh shell), `source file && cmd`, `trap 'rm -f tmp' EXIT`, `for f in tests/*.py` (an unmatched glob still makes one pass), and functions called where `set -e` applies.

What it can't see:

- It trusts each program's own exit status: a test runner that exits 0 on failure, or `xargs` or `find -exec` swallowing one, isn't caught.
- It takes conditions as independent. It doesn't know two tests ask the same thing, so it can reject a command whose contradictory paths never run.
- It assumes a sourced file only sets up the environment: no traps, options or functions named like programs.
- It reads bash. A container image without bash runs the command with `sh`, which may differ: no `pipefail` in older `dash`, no process substitution.

### What each gate asks

Gates answer one of two questions, and each reads only the sources for its question.

- **What exists now** (artifact state): the repository as it is, whoever made it and when. A file from before the run, or one a stopped try wrote, counts, because it's there. Resuming never undoes changes to files.
- **What this run did** (execution evidence): the change log and evidence graph, holding only work the session saved. A stopped try's records are dropped when the run resumes (see [Execution evidence](design.md)), so its effects don't count even though its files remain. The agent does the work again, or the gate stops it.

| Gate | Asks | Reads |
|------|------|-------|
| `fileExists`, artifact shapes | What exists now | The file on disk |
| `relatedTestsPass` | What exists now | Runs the tests against the current files (the latest saved turn's writes pick which tests) |
| `filesWritten`, `checklistComplete` | What this run did | Files written this run: writes, patches, copies, moves, and files a tool changed that the agent had read |
| `commandSucceeded` | What this run did | Commands run this run, with their exit codes |
| `acceptanceCriteriaPassed`, `noRepeatedShellFailures` | What this run did | Commands and their output from the change log |
| `testReport` | Both | The report on disk; each `PASS` cites a command this run ran that exited 0 |
| `anyFileWritten`, `sessionContextWritten`, `reviewJudgement` | What this run did | The agent's saved turns in its current visit (`anyFileWritten` also takes earlier work from the change log) |

None of them ask which agent or branch did the work: "this run" is the whole session. Each record still names its agent, turn and, for a parallel branch, its batch and branch number.

**No evidence yet is not the same as no evidence system.** Every team run records evidence: the evidence graph is always on and the change log has a default path. Before the run has done anything the record is empty, and a "what this run did" gate fails the way it would for any missing work ("not written this run", "never ran this run"). A gate built with no record configured at all, which no team run does, fails with a configuration error that says the run records no evidence. It never falls back to what's on disk.

---

## Artifacts and shapes

Naming an artifact in `requires` checks that its file exists and, when the artifact declares a `shape`, that the file parses as JSON and matches it.

```yaml
artifacts:
  review:
    path: .fuseraft/artifacts/review.json
    shape:
      verdict: approved|revision_needed
      feedback: string
```

A mismatch lists each problem, for example:

```
'.fuseraft/artifacts/review.json' doesn't match its declared shape.
  - $.verdict: expected one of approved, revision_needed, found 'ok'.
  - $.feedback: missing.
```

Extra fields are allowed, so a shape states the minimum the next agent relies on.

---

## `filesWritten`

`filesWritten: brief.files_to_change` passes when every path listed in that field of the artifact was written this run, in this turn or an earlier one. Entries can be strings or objects with a `path` field:

```json
"files_to_change": [
  "src/api/users.py",
  { "path": "tests/test_users.py", "reason": "Add pagination tests" }
]
```

Paths match case-insensitively, ignoring a leading `./`. Every listed file must be written, including ones that already exist: listing a file is a commitment to change it. If a file turns out not to need changes, the agent should remove it from the brief and hand off again.

The gate reads what this run wrote, not what's on disk. A listed file that was already there and that the agent never touched doesn't pass. Neither does one written by a try that a stop interrupted before it was saved: the file stays, but the resumed agent has to write it again. A file changed through a shell command counts if the agent had read it. Earlier versions also passed any listed file that existed.

`checklistComplete: brief.execution_checklist` applies the same rule to file-writing steps in a checklist, catching a path that appears only in the checklist and never in `files_to_change`.

---

## `commandSucceeded`

`commandSucceeded: brief.verify_command` reads the command from the artifact and passes when that command ran and exited 0 this run (see [A command is its whole text](#how-commands-are-recorded)). Reading the command from the brief keeps the gate language-agnostic: the Planner writes `dotnet test`, `cargo test` or `pytest`, and the gate checks that one.

`commandSucceeded: "go build|go test"` uses a literal pattern instead: the whole pattern, or any part between single `|`s, must be a command that ran (`||` doesn't separate parts). `fallback` gives a pattern to use when the field is empty, read the same way. A command read from an artifact field is one command and isn't split: `make test | tee log` needs that pipeline. A part written with `...` never matches; write the command out. `&&` doesn't split either: `cd app && pytest` needs that command, since separate runs start separate shells.

A pass counts only while no file it depends on has changed since it ran (see [A pass goes stale](#a-pass-goes-stale-when-the-files-change)). `dependsOn: ["src/**", "tests/**"]` names those files, and fuseraft hashes them itself, opened by a tool or not; without it, any file fuseraft saw change but the team's artifacts counts. A glob with anything but `*` and `**` is a load error. With several commands between `|`s, one fresh pass is enough. *`dependsOn` added in v1.64.0.*

A command run in the background with `shell_run_background` doesn't count; the check needs the exit code. Neither does one whose exit status can't show a failure, such as `pytest || true` or `pytest | tail` without `set -o pipefail`, or one whose effect on its status can't be worked out, such as `eval "$cmd"` (see [How commands are recorded](#how-commands-are-recorded)). A line inside a script isn't the script. The failure message says when the command ran but didn't count, and why: it failed, it can't show a failure, it only started in the background, it ran inside a longer command or script, or a run differed only by more text or case.

---

## `testReport`

`testReport: testResults` checks the test report artifact:

1. The file exists and has at least one result.
2. With `noFailures` (default `true`): no result has `status: FAIL`.
3. With `hasAssertions` (default `true`): every `PASS` result names a `command`, and that command ran in this session and exited 0, or, for a [negative test](#negative-tests), failed the way the result says.
   - **Exact.** The cited command must be one that ran, compared after collapsing whitespace, with case kept. Part of a command doesn't count: `pytest tests/` isn't backed by `python -m pytest tests/ -v`, by `echo pytest tests/`, or by `pytest tests/ || true`. The free-text `evidence` field never stands in for `command`.
   - **Exit 0.** A command that ran and failed can't back a `PASS`, unless the result is a [negative test](#negative-tests). `! cmd` doesn't work: it exits 0 when `cmd` crashes or can't start. A `FAIL` result may cite a failed command, but the command must still have run.
   - **This session, as saved.** Commands from an earlier session in the same change log or graph don't count. A command run by a try that a stop interrupted was dropped when the run resumed, so a report it wrote fails until the command runs again.
   - **Not empty.** A `PASS` with no command fails.
   - **Fresh.** The command's last run started after the last change to a file it depends on (see [A pass goes stale](#a-pass-goes-stale-when-the-files-change)); `dependsOn` names those files. Writing the report itself never counts as a change. *`dependsOn` added in v1.64.0.*
   - **Shows a failure.** The command's exit status must be able to show one: not `pytest || true`, not `pytest | tail` without `set -o pipefail`, not `npm ci; npm test`, and not `eval "$cmd"`, whose effect can't be checked. A background job never counts. A script is cited whole, as it ran. A line from inside it isn't a command that ran, because only the script has an exit status (see [How commands are recorded](#how-commands-are-recorded)).

   The failure names each result and why it failed ("names no command", "never ran this run", "ran but didn't exit 0", "exited 127, not 1", "doesn't contain", "exits 0 even when it fails", "can't be checked", "only started in the background", "ran inside a longer script or command"), with numbered steps. Earlier versions matched any part of a command, accepted any exit code, skipped results with no command, and skipped the check when nothing had run. A raw line break the agent pasted into a string (a multi-line command, say) is read as an escaped one rather than failing the parse. The agent is told to copy each command verbatim, to repeat one command on every result it covered rather than invent a narrower one, and to cite a command that exited 0.

### Test report format

```json
{
  "results": [
    {
      "criterion": "The add command stores a task and returns a non-zero ID",
      "status": "PASS",
      "command": "cargo test test_add_command -- --nocapture",
      "exit_code": 0
    }
  ]
}
```

| Field | Description |
|-------|-------------|
| `results` | One entry per acceptance criterion. |
| `results[].criterion` | The criterion text from the brief. |
| `results[].status` | `PASS` or `FAIL`. |
| `results[].command` | The exact shell command that verified this criterion. Required for `PASS`. If one command verified several criteria, repeat it verbatim on each row rather than inventing a narrower one. |
| `results[].exit_code` | The exit code. Informational. |
| `results[].output` | Relevant output for a `FAIL`, so the next agent can diagnose without re-running. |

| `results[].expected_exit_code` | For a negative test: the exit code the expected failure returns, 1–125. |
| `results[].expected_output` | For a negative test: text the expected failure prints (stdout or stderr), such as its error message. |

Declare this as the artifact's `shape` so the Tester is told the format and a malformed report is caught early.

### Negative tests

A test that passes when the program fails (an unknown city is rejected, a bad flag is refused) is a `PASS` row that cites the program's command as it ran, without `!`, and gives both fields:

```json
{
  "criterion": "An unknown city is rejected",
  "status": "PASS",
  "command": "python weather.py Atlantis",
  "expected_exit_code": 1,
  "expected_output": "city not found"
}
```

The row passes when a run of exactly that command, this session, exited with `expected_exit_code` and printed `expected_output`, and the command's exit status is the program's own (the same rule as any other pass, so not `make setup; python weather.py Atlantis`). An exit code alone doesn't show the expected failure, so both are needed:

| What happened | Exit | Passes? | Why |
|---------------|------|---------|-----|
| Fails for the expected reason | 1, prints "city not found" | Yes | |
| Crashes for another reason | 1, prints a traceback | No | "doesn't contain \"city not found\"" |
| Can't start (wrong path, missing interpreter) | 127 | No | "exited 127, not 1: the command couldn't start" |
| Killed, or the test harness kills it | 137 | No | "killed by a signal" |
| Times out | none | No | "never finished with an exit code" |
| Succeeds | 0 | No | "the failure it tests didn't happen" |

`expected_exit_code` must be 1–125: 126 and 127 mean the command couldn't start, and 128 and above mean a signal. `expected_output` is matched exactly, case included, in the output the run recorded (its first and last 2048 characters when it's longer than 4096), after the shell tool's `[EXIT n]` line. Choose text only the expected failure prints. For a tool whose failure exit code also covers its errors, assert on its output: `grep -c ERROR app.log` with `expected_exit_code: 1` and `expected_output: "0"` (grep exits 2 when it can't read the file). When neither code nor output tells the outcomes apart, write a small test script that asserts the failure and exits 0, and cite that as a plain `PASS`. Earlier versions accepted `! cmd`.

---

## `relatedTestsPass`

`relatedTestsPass` runs the tests itself instead of reading history:

1. It reads the files changed this run from the change log.
2. It runs `advanced.testSelector.findRelatedCommand` once per changed file (`{file}` substituted); each output line is a test target.
3. It appends the targets to `fullSuiteCommand` and runs it, or runs the full suite when discovery found nothing.

It passes when that command exits 0. Use it on brownfield projects to enforce coverage of what changed without running everything on every turn. See [Test selector](configuration.md#test-selector).

---

## `acceptanceCriteriaPassed`

`acceptanceCriteriaPassed: brief` makes acceptance criteria machine-checkable. A criterion with an `expected_output_contains` field is verified only by its own `test_command`: the last saved run of exactly that command this session (matched as [a whole command](#how-commands-are-recorded)) exited 0, with an exit status that can show a failure, and its output contains the text, case kept:

```json
"acceptance_criteria": [
  {
    "criterion": "include 'lib/math'; x.sqrt(16) prints 4.0",
    "test_command": "kiwi test_include.ki",
    "expected_output_contains": "4.0"
  },
  "Response includes total_count and has_next fields"
]
```

The gate reads runs; it doesn't run `test_command` itself. A criterion's evidence is tied to it only by that command: output from any other command never counts, whatever it prints. Without that tie, `cat` of the brief (which holds every expected text), an `echo`, or another criterion's test satisfied a criterion, so an `expected_output_contains` criterion without a `test_command` fails with a message asking for one.

| Criterion | How it's checked |
|-----------|------------------|
| `test_command` and `expected_output_contains` | The last run of that command exited 0, can show a failure, and printed the text |
| `expected_output_contains` without `test_command` | Fails: add the command whose output shows it |
| A plain string, or an object without `expected_output_contains` | Left to the reviewer (`reviewJudgement`), who may cite any evidence |

A criterion's pass counts only while the files it depends on are unchanged since the run (see [A pass goes stale](#a-pass-goes-stale-when-the-files-change)). `"depends_on": ["src/**"]` (a glob or a list, under the work folder) names those files, and fuseraft hashes them itself, opened by a tool or not; without it, any file fuseraft saw change but the team's artifacts counts. *`depends_on` added in v1.64.0.*

Several criteria may name the same `test_command` when one run shows them all; each needs its own text in that run's output. A criterion about the repository rather than a run, such as a file's text, is either a reviewer criterion or names a command that inspects it: `"test_command": "grep -F -- '--verbose' README.md"` with `"expected_output_contains": "--verbose"`. Going through the shell keeps the FileSystem deny rules and output masking in force; a gate that read files itself would answer pass or fail about a denied file like `.env`.

What doesn't count, and what the failure says:

| What happened | Message |
|---------------|---------|
| Another command printed the text | "its test_command never ran this run" (naming a run that contained it or differed only in case) |
| The command failed, couldn't start, or never finished | "ran but didn't exit 0 (it exited 1)" |
| It passed, then failed on a later run | "passed earlier, but its last run didn't exit 0" |
| It exits 0 even when it fails (`make test; echo OK`) | "exits 0 even when it fails" |
| Only started in the background, or only as a line of a script | "only started in the background", "ran inside a longer script" |
| It passed, but the text is missing or in another case | "doesn't contain", "only in another case" |
| It passed, then a file it depends on changed | "changed after it ran": run it again after the last change |
| A stopped try ran it before it was saved | "never ran this run": the resumed agent runs it again |

Runs in every saved branch of a parallel step count at the join: the branches share one working tree, so a run in any branch shows the same code. Earlier versions counted output from any command that exited 0, ignored `test_command`, matched the text in any case, and read only the first 4096 characters of output.

---

## `reviewJudgement`

`reviewJudgement` requires the agent's latest reply in its current visit (its text, or the `report` argument of its `handoff` call) to hold a structured verdict, typically on a Reviewer's edge to `end`:

````
```json
{
  "review": [
    { "criterion": "<criterion text>", "verdict": "PASS", "evidence": "<what you ran or read>" },
    { "criterion": "<another>",        "verdict": "FAIL", "evidence": "<what you found>" }
  ]
}
```
````

It passes when:

1. the block exists, and every entry has a criterion, a `PASS` or `FAIL` verdict, and evidence;
2. no verdict is `FAIL`, because a failing review should go back for revision, not approve;
3. when the team has a `brief` artifact (or `reviewJudgement: <brief>` names one), there is an entry for every acceptance criterion;
4. if any verdict is `PASS`, a shell command succeeded during the agent's current visit, because reading code alone isn't verification.

A **visit** runs from the moment the agent took over to now. Corrections don't end it: when a gate sends the agent back, the commands it already ran and the block it already wrote still count, so a retry that only calls `handoff` again is judged on them.

A run stopped before the check ran (Ctrl-C, a crash) checks it on resume against the same things: the agent's whole replies, its handoff's `report` and which of its commands succeeded are saved with each turn, and a compaction on resume keeps the turns of a visit whose handoff is still to be checked.

The agent must write the block as text in the same reply as its handoff call. fuseraft tells the agent this format, and these rules, in its Team protocol, so its own instructions don't need to repeat them.

---

## `anyFileWritten`, `noRepeatedShellFailures`, `sessionContextWritten`

| Check | Passes when |
|-------|-------------|
| `anyFileWritten` | The agent wrote at least one file (`write_file`, `patch_file`, or a commit) during its current visit. With `fallback: "npm install\|go mod tidy"`, a successful matching shell command also counts, for fixes that are only a command. Code in a reply is not a file. |
| `noRepeatedShellFailures: <pattern>` | Matching commands haven't failed several turns in a row. When they have, the agent is told to stop retrying and hand off for replanning. |
| `sessionContextWritten` | The agent called `session_context_write` during its current visit, so the next agent can pick up from its summary. |

A run stopped before one of these checks ran (Ctrl-C, a crash) decides it the same way on resume. Each turn is saved with the tools it called and, for a shell call, its whole command, so `anyFileWritten` (its `fallback` included) and `sessionContextWritten` read the same calls they read before the stop. `noRepeatedShellFailures`, `acceptanceCriteriaPassed`, `commandSucceeded` and `filesWritten` read the change log or the evidence graph. A resumed run first drops what both hold for a turn, or a parallel branch, its session never saved. That work runs again, and its commands are counted once. `filesWritten` also accepts a listed file that exists on disk, so a file the interrupted try wrote still counts.

---

## Brief format

The checks that read a brief expect this shape. Declare it as the `brief` artifact's `shape` (with the fields your team uses) so the Planner is told the format:

```json
{
  "goal": "Add a pagination endpoint to the user list API",
  "files_to_change": [
    { "path": "src/api/users.py",    "reason": "Add pagination parameters" },
    { "path": "tests/test_users.py", "reason": "Tests for paginated responses" }
  ],
  "acceptance_criteria": [
    "GET /users?page=2&limit=10 returns the correct slice of results",
    "Invalid page or limit values return 400 with a descriptive error"
  ],
  "constraints": ["Do not add new dependencies"],
  "verify_command": "pytest tests/test_users.py"
}
```

---

## When an agent gets stuck

Each failure is classified as **missing evidence**, **invalid transition**, **conflicting evidence** (fabricated or inconsistent results) or **no progress** (handing off again without calling any tool). Each kind has its own correction message and its own threshold; when consecutive failures of one kind reach it, the run stops with a stuck error rather than looping. Defaults: 3, or 2 for conflicting evidence. Tune them with [`advanced.failureHandling`](configuration.md#failure-handling).

Two optional backstops close the remaining gaps: `maxConsecutiveContractFailures` caps failures on one edge across all kinds, and `maxConsecutiveTurnsWithoutSignal` stops an agent that keeps finishing turns without handing off at all.

An edge's `onStuck` agent is called in after two consecutive failures on that edge, with the failure and the change log, and told to fix the problem and hand back.

---

## Gates and instructions

Gates are the guarantee; instructions are how you avoid needing them. fuseraft already tells every agent which routes it has and what each one checks (see [Generated prompt text](configuration.md#generated-prompt-text)), so the agent knows the bar before it tries. Gates catch the turns where a model ignores that anyway.
