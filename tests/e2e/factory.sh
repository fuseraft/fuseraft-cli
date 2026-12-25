#!/usr/bin/env bash
# End-to-end test of a software factory, with the real fuseraft binary and a scripted model (fake_model.py):
#
#   two work items queued at builder (maxParallel 2, a worktree per item)
#     -> builder writes and commits each in its own lane, and passes it to reviewer
#     -> reviewer marks each done
#
# Everything runs in a temporary FUSERAFT_HOME and project; nothing touches ~/.fuseraft. Needs git and python3.
#
#   tests/e2e/factory.sh [path to fuseraft]     (default: bin/fuseraft, which ./build.sh writes)
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FUSERAFT="$(cd "$(dirname "${1:-$HERE/../../bin/fuseraft}")" && pwd)/$(basename "${1:-fuseraft}")"
[[ -x "$FUSERAFT" ]] || { echo "✗ no fuseraft binary at $FUSERAFT: run ./build.sh first, or pass its path" >&2; exit 1; }

WORK="$(mktemp -d "${TMPDIR:-/tmp}/fuseraft-e2e-XXXXXX")"
MODEL_PID=""
cleanup() {
  local code=$?
  [[ -n "$MODEL_PID" ]] && kill "$MODEL_PID" 2>/dev/null || true
  if [[ $code -ne 0 ]]; then
    echo "--- model log"; cat "$WORK/model.log" 2>/dev/null || true
    echo "--- tick log"; cat "$WORK/tick.log" 2>/dev/null || true
    echo "--- left in $WORK for a look"
  else
    rm -rf "$WORK"
  fi
  exit $code
}
trap cleanup EXIT

fail() { echo "✗ $*" >&2; exit 1; }

PORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
python3 "$HERE/fake_model.py" "$PORT" "$WORK/model.log" &
MODEL_PID=$!
for _ in $(seq 1 50); do python3 - "$PORT" <<'EOF' 2>/dev/null && break || sleep 0.1
import socket, sys; socket.create_connection(("127.0.0.1", int(sys.argv[1])), 1)
EOF
done

export FUSERAFT_HOME="$WORK/home" FAKE_E2E_KEY="not-a-real-key"
export GIT_AUTHOR_NAME=e2e GIT_AUTHOR_EMAIL=e2e@example.invalid GIT_COMMITTER_NAME=e2e GIT_COMMITTER_EMAIL=e2e@example.invalid
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
mkdir -p "$FUSERAFT_HOME"
cat > "$FUSERAFT_HOME/settings.json" <<EOF
{ "provider": { "type": "openai", "modelId": "fake-factory", "endpoint": "http://127.0.0.1:$PORT/v1", "apiKeyEnvVar": "FAKE_E2E_KEY" } }
EOF

PROJECT="$WORK/project"
mkdir -p "$PROJECT/.fuseraft/bots" "$PROJECT/src"
cd "$PROJECT"
git init -q -b main
echo "# e2e" > README.md
cat > .fuseraft/bots/builder.md <<'EOF'
---
description: Builds each work item on its own branch, then hands it to reviewer.
goal: every item queued here is built and passed to reviewer
tools: ['*']
triggers:
  - event: work
workspace: worktree
approvals:
  allow: [write_file, create_directory, git_add, git_commit]
budget:
  maxWakesPerDay: 10
  maxMinutes: 5
  maxParallel: 2
---
E2E-ROLE: builder
Take the item, build it, commit it, and pass it to reviewer.
EOF
cat > .fuseraft/bots/reviewer.md <<'EOF'
---
description: Reviews each built item and marks it done.
goal: every built item is reviewed
tools: ['*']
triggers:
  - event: work
approvals:
  deny: [write_file, patch_file, git_commit]
budget:
  maxWakesPerDay: 10
  maxMinutes: 5
---
E2E-ROLE: reviewer
Take the item, review it, and mark it done.
EOF
git add -A && git commit -qm "Start"

"$FUSERAFT" bot enable builder --yes >/dev/null
"$FUSERAFT" bot enable reviewer --yes >/dev/null
"$FUSERAFT" work add "Add feature one" --station builder >/dev/null
"$FUSERAFT" work add "Add feature two" --station builder >/dev/null

items_json() { "$FUSERAFT" work list --all --json; }
count_state() { items_json | python3 -c "import json,sys; d=json.load(sys.stdin); d=d.get('items',d) if isinstance(d,dict) else d; print(sum(1 for i in d if i['state']=='$1'))"; }

# Each tick runs every wake that's due and waits for them: builder's two lanes, then reviewer's.
for round in 1 2 3 4 5 6; do
  echo "tick $round" >> "$WORK/tick.log"
  "$FUSERAFT" bot tick >> "$WORK/tick.log" 2>&1 || true
  [[ "$(count_state done)" == 2 ]] && break
done

# --- what must be true
[[ "$(count_state done)" == 2 ]] || fail "both items should be done; they are: $(items_json)"

for id in $(items_json | python3 -c "import json,sys; d=json.load(sys.stdin); d=d.get('items',d) if isinstance(d,dict) else d; print(' '.join(i['id'] for i in d))"); do
  branch="bots/builder-$id"
  git rev-parse --verify -q "$branch" >/dev/null || fail "no lane branch $branch"
  [[ "$(git show "$branch:src/feature-$id.txt")" == "built $id" ]] || fail "$branch doesn't have the file its lane wrote"
done

# A lane's writes are its own work: nothing may have gone to an inbox or been refused.
for bot in builder reviewer; do
  pending="$("$FUSERAFT" bot inbox "$bot" --json 2>/dev/null | python3 -c "import json,sys; d=json.load(sys.stdin); d=d.get('items',d) if isinstance(d,dict) else d; print(sum(1 for i in d if i.get('status','pending')=='pending'))" 2>/dev/null || echo 0)"
  [[ "$pending" == 0 ]] || fail "$bot left $pending request(s) in its inbox: $("$FUSERAFT" bot inbox "$bot" 2>&1)"
done
if grep -q '"protected path"\|"refused"' "$FUSERAFT_HOME"/bots/*/*/audit.jsonl 2>/dev/null; then
  fail "a bot's request was refused: $(grep -h 'protected path\|refused' "$FUSERAFT_HOME"/bots/*/*/audit.jsonl)"
fi

[[ "$(grep -c '^tool write_file' "$WORK/model.log")" == 2 ]] || fail "builder should have written twice"
echo "✓ factory: 2 items built in parallel lanes, committed on their branches, reviewed and done"
