---
title: "Flows"
description: "A team's Flow decides who works next: you draw it as steps, each agent's edges gated on evidence, with loops, parallel branches and fan-out over a list."
---

A team's `flow` decides who works next. You draw it as **steps**: each agent lists the edges it may take, and gates on each edge block a handoff until the evidence exists. Edges can loop back, run several agents in parallel, or run one agent once per item of a list the run produces.

A manager that picks who works next, a generate-and-critique loop, a panel of parallel experts and map-reduce over a list are all steps flows; see [Common shapes](#common-shapes).

The field reference is in [Configuration → Flow](configuration.md#flow).

---

## Steps

```yaml
flow:
  start: Planner
  steps:
    Planner:
      - to: Developer
        requires: [brief]
    Developer:
      - to: Tester
        requires:
          - filesWritten: brief.files_to_change
          - commandSucceeded: brief.verify_command
      - to: Planner
        when: the plan needs rethinking
    Tester:
      - to: Reviewer
        when: every criterion passes
        requires:
          - testReport: testResults
        onStuck: Developer
      - to: Developer
        when: a criterion fails
    Reviewer:
      - to: end
        when: the work is approved
        requires: [reviewJudgement]
      - to: Developer
        when: the code needs fixing
      - to: Planner
        when: the plan is fundamentally wrong
```

```
Planner ──[brief]──▶ Developer ──[files written, verify passed]──▶ Tester ──[report]──▶ Reviewer ──[judgement]──▶ end
   ▲                   │  ▲                                          │                     │
   └───── replan ──────┘  └──────────── a criterion fails ───────────┘                     │
   ▲                      ▲                                                                │
   └──────────────────────┴──────────────── needs fixing / replan ─────────────────────────┘
```

### How a run moves

1. The `start` agent runs first, with the task.
2. When it finishes its work, it calls `handoff` with one of its step's routes. The tool only accepts those routes, each described by its edge's `when`.
3. fuseraft runs the gates on that edge. If they all pass, the target agent runs next and receives the `goal`, `background` and `constraints` the agent passed to `handoff`.
4. If a gate fails, the same agent runs again with a correction naming what's missing.
5. If an agent finishes a turn without handing off, it runs again with a reminder listing its routes.
6. An edge to `end` finishes the run as soon as its gates pass.

Agents never pick a route that doesn't exist, and never skip a gate: the routing, not the model, decides what happens next. fuseraft writes the routes and their gates into each agent's prompt, so instructions only need to describe the work.

### Loops and escalation

Back-edges, such as `Tester → Developer` or `Reviewer → Planner`, are ordinary edges. Two fields keep loops honest:

- **`onStuck`** on an edge calls in a named agent after its gates fail twice in a row. A Tester that can't produce a passing report because the code is broken gets the Developer, not another retry.
- **`maxRevisits`** on a back-edge caps how often it may fire. After that, the earlier agent is told how many times it has received the same critique and shown the outstanding objections, taken from the first artifact the reviewing agent `writes`. After a further two escalations the run stops.

```yaml
PlannerCritic:
  - to: Developer
    when: the brief is approved
    requires: [brief]
  - to: Planner
    when: the brief has blocking problems
    maxRevisits: 3
```

### Human approval

`approve: true` on an edge puts a person in the loop. Once the edge's gates pass, fuseraft asks before the handoff goes through; a refusal sends the work back to the agent with a note to keep working. Use it on the edge to `end`, or before a step that publishes or deploys, instead of approving every turn with `--hitl`.

```yaml
Reviewer:
  - to: end
    requires: [reviewJudgement]
    approve: true
```

### Parallel branches

```yaml
Architect:
  - to: [Backend, Frontend, Migrations]
    join: Integrator
    merge: { strategy: Union }
```

Each branch agent runs one turn at the same time, with its own snapshot of the history. Their outputs are merged, then the `join` agent runs with the merged results and the run's task; the handoff that started the branches was addressed to them, so the join doesn't see it. Branch agents don't need their own `steps` entry.

### Fan-out over a list

```yaml
Splitter:
  - to: Mapper
    each: plan.items
    join: Reducer
    maxConcurrency: 4
```

`each` names a JSON list in an artifact: `plan.items` is the `items` field of the `plan` artifact, and `plan` alone means the file itself is the list. The edge runs `Mapper` once per item, at most `maxConcurrency` at a time (default 4; `0` is unlimited), then the `join` agent runs with every result, each labelled with its item.

- The edge's gates include the artifact's own (it exists and matches its `shape`) and a check that `each` points at a list, so a missing or malformed list sends the work back with a correction before anything runs.
- Each branch is told its item (`Work on item 2 of 5 from plan.items: ...`), with the handoff that started the fan-out as background. A string item is passed as is; any other item as JSON.
- An empty list runs no branches; the `join` agent still runs.
- However many items it runs, a fan-out counts as one turn toward `limits.maxTurns`.

### Stopping and resuming a batch

A parallel or fan-out batch is saved as it runs, so a batch stopped part way (Ctrl-C, a provider error, a crash) resumes where it stopped:

- Before any branch starts, the run saves what the batch runs with: its branches, each fan-out item, the merge and the handoff's goal. A resumed batch runs from that record. It isn't selected again, so it doesn't read the list again or ask for an approval twice.
- Each branch's reply is saved as soon as the branch finishes. A resumed batch runs only the branches whose reply wasn't saved, and the `join` agent gets every result once, under its own branch or item.
- Once every reply is saved, the branches are merged and the merged results are saved on their own. A batch stopped before that runs only the merge again. Once they're saved, the `join` agent gets them as they were, even from a `Ranked` or `SemanticDiff` merge whose agent would answer differently a second time. Nothing stops the run between the first branch and the saved merge, whether a compaction or a question for you.

**What runs twice.** A branch whose reply was saved never runs again, and saved merged results are never merged again. A branch that was still working when the run stopped runs again from the start, so whatever it had already done (files written, commands run, commits) can happen a second time. fuseraft can't tell how far an interrupted branch got: its tool calls are recorded when its turn ends. What the interrupted try did doesn't count as evidence: the resumed run drops whatever was recorded for a branch whose reply wasn't saved, so a gate reads only what the re-run does, and each branch's calls are recorded under that branch and no other. Give branches work that is safe to repeat: write whole files rather than appending, and check what exists before creating it. A merge agent stopped before its merge was saved is asked again, and the `join` agent gets the second answer.

**A stop before the batch starts.** No branch starts until the batch's record is saved. A run stopped between the handoff and that record (for instance, while waiting for an edge's approval) hasn't started the batch: the resumed run checks the handoff again, reads the fan-out list as it is then, and asks for the approval again. The branches still get the handoff's `goal`, `background` and `constraints`.

### When an agent gets stuck

Gate failures are classified and escalate per kind (missing evidence, conflicting evidence, no progress) after a threshold, 3 by default and 2 for conflicting evidence. The run stops with a stuck error rather than looping forever. See [Gates → When an agent gets stuck](validators.md#when-an-agent-gets-stuck) and [Failure handling](configuration.md#failure-handling).

### Designing a step flow

- **Name the artifacts first.** Ask what each agent must leave behind for the next one, declare it under `artifacts` with a `shape`, and gate the handoff on it.
- **Gate on evidence, not on claims.** `commandSucceeded` and `testReport` check what actually ran. "Tests pass" in a reply is not a gate.
- **Give every loop a way out.** Use `onStuck` where a different agent can fix the problem, and `maxRevisits` where two agents can disagree forever.
- **Keep agents on `sees: handoff`** unless one genuinely needs the discussion. Artifacts carry the facts; the handoff carries the instructions.

---

## Common shapes

Four shapes come up often enough to have a name. Each is an ordinary steps flow.

### A manager and workers

A Manager plans the work and hands each step to the right worker; every worker reports back to the Manager, which decides what happens next. Because the Manager keeps the default `sees: handoff`, it sees each worker's report (the `goal`, `background` and `constraints` of their handoff), never their transcripts. Its plan and progress live in an artifact it both reads and writes, so they survive compaction.

```yaml
artifacts:
  ledger: { path: "~/.fuseraft/sessions/{project_slug}/{session_id}/ledger.md" }

agents:
  Manager:
    reads: [ledger]
    writes: [ledger]
    instructions: |
      Keep the ledger: task, facts, a numbered plan naming who does each step, and progress.
      After each report, update it, then hand the next step to one worker, or finish.
      If two reports in a row make no progress on the same step, rewrite the plan.
  # Researcher, Developer, ...

flow:
  start: Manager
  steps:
    Manager:
      - { to: Researcher, when: the next step needs information gathered, requires: [ledger] }
      - { to: Developer,  when: the next step needs code written,         requires: [ledger] }
      - { to: end,        when: the task is complete,                     requires: [ledger] }
    Researcher: [{ to: Manager }]
    Developer:  [{ to: Manager }]
```

`limits.maxTurns` caps how long the Manager can keep going. Add `approve: true` to the edge to `end` to sign off on the result. Because every worker routes back to `start`, don't run this shape with `--no-replan`. The `manager` template (`fuseraft init --template manager`) is a full example.

### Generate and critique

A generator writes an artifact; a critic that sees only that artifact either sends it back with objections or passes it on. The critic keeps `sees: handoff` and `reads` the artifact, so it is never primed by the generator's reasoning. `maxRevisits` bounds the loop: once the critic has sent the work back that many times, the generator is shown the outstanding objections from the critic's own artifact, and after two more escalations the run stops.

```yaml
agents:
  Proposer:   { writes: [position], reads: [objections], instructions: ... }
  Challenger: { reads: [position], writes: [objections], instructions: ... }

flow:
  start: Proposer
  steps:
    Proposer:
      - { to: Challenger, requires: [position] }
    Challenger:
      - { to: Proposer, when: the position has objections, requires: [objections], maxRevisits: 3 }
      - { to: end,      when: the position holds up,       requires: [objections] }
```

Chain several generator-critic pairs to build a multi-stage pipeline. The `debate` template is a full example.

### Parallel experts

To get independent answers to the same question, send one handoff to several agents at once with a parallel edge, and let a `join` agent reconcile them. Each branch runs one turn with its own snapshot of the history.

```yaml
flow:
  start: Lead
  steps:
    Lead:
      - to: [LegalReviewer, TechnicalReviewer, BusinessReviewer]
        join: Synthesizer
        merge: { strategy: Union }
    Synthesizer:
      - to: end
```

### Map-reduce

One agent splits the work into a list, another handles each item in parallel, and a third combines the results. The Splitter writes the list to an artifact; an edge with `each` runs the Mapper once per item. See [Fan-out over a list](#fan-out-over-a-list) for how it behaves.

```yaml
artifacts:
  plan: { path: .fuseraft/artifacts/plan.json, shape: { items: [string] } }

agents:
  Splitter: { writes: [plan], instructions: List the documents to analyse, one path per item. }
  Mapper:   { tools: [FileSystem], instructions: Analyse the one document you are given and report its key findings. }
  Reducer:  { instructions: Combine the findings into one summary. }

flow:
  start: Splitter
  steps:
    Splitter:
      - { to: Mapper, each: plan.items, join: Reducer, maxConcurrency: 4 }
    Reducer:
      - to: end
```

---

## Choosing a flow

| You want | Use |
|----------|-----|
| A pipeline you can draw, with evidence at each handoff | Steps |
| One agent doing a task | Steps with a single `- to: end` |
| An agent to decide who works next, round by round | Steps: [a manager and workers](#a-manager-and-workers) |
| The same work done over many items | Steps: [map-reduce](#map-reduce) |
| Several independent opinions on one question | Steps: [parallel experts](#parallel-experts) |
| Drafts that must survive an independent critic | Steps: [generate and critique](#generate-and-critique) |
