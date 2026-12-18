#!/usr/bin/env python3
"""Check that each caller's requests are append-only: every request starts with the previous one.

Usage: prefix_check.py requests.jsonl [--by system|header:NAME]

Requests are grouped by caller: by default the system message's text (one agent = one system
prompt); --by header:x-session-id groups by a request header instead. For each request after a
group's first, it reports whether the system prompt, tools and tool_choice are unchanged and
whether the earlier messages are a prefix of this request's messages. A break names the first
message index that differs and shows both versions, shortened.
"""
import argparse
import hashlib
import json
from collections import OrderedDict

parser = argparse.ArgumentParser()
parser.add_argument("log")
parser.add_argument("--by", default="system")
args = parser.parse_args()


def canon(obj):
    return json.dumps(obj, sort_keys=True, ensure_ascii=False)


def short(obj, n=160):
    s = canon(obj)
    return s if len(s) <= n else s[:n] + "…"


def system_text(messages):
    return "".join(canon(m.get("content")) for m in messages if m.get("role") in ("system", "developer"))


groups = OrderedDict()
with open(args.log, encoding="utf-8") as f:
    for line in f:
        rec = json.loads(line)
        body = rec["body"]
        msgs = body.get("messages", [])
        if args.by.startswith("header:"):
            name = args.by.split(":", 1)[1].lower()
            key = next((v for k, v in rec.get("headers", {}).items() if k.lower() == name), "(none)")
        else:
            key = hashlib.sha256(system_text(msgs).encode()).hexdigest()[:10]
        groups.setdefault(key, []).append(rec)

breaks = 0
for key, recs in groups.items():
    print(f"== caller {key}: {len(recs)} requests")
    prev = None
    for rec in recs:
        body = rec["body"]
        if prev is not None:
            problems = []
            if canon(prev.get("tools")) != canon(body.get("tools")):
                problems.append("tools changed")
            if canon(prev.get("tool_choice")) != canon(body.get("tool_choice")):
                problems.append(f"tool_choice {short(prev.get('tool_choice'), 40)} -> {short(body.get('tool_choice'), 40)}")
            pm, cm = prev.get("messages", []), body.get("messages", [])
            first_diff = next((i for i, (a, b) in enumerate(zip(pm, cm)) if canon(a) != canon(b)), None)
            if first_diff is None and len(cm) < len(pm):
                first_diff = len(cm)
            if first_diff is not None:
                was = pm[first_diff] if first_diff < len(pm) else None
                now = cm[first_diff] if first_diff < len(cm) else None
                problems.append(f"messages differ at index {first_diff} of {len(pm)}\n"
                                f"      was: {short(was)}\n      now: {short(now)}")
            status = "ok (extends previous)" if not problems else "BREAK: " + "; ".join(problems)
            if problems:
                breaks += 1
            print(f"  #{rec['n']}: {len(body.get('messages', []))} messages, {status}")
        else:
            print(f"  #{rec['n']}: {len(body.get('messages', []))} messages (first)")
        prev = body

print(f"\n{breaks} prefix break(s) across {sum(len(r) for r in groups.values())} requests in {len(groups)} caller(s)")
