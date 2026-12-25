#!/usr/bin/env python3
"""A scripted, OpenAI-compatible model for the factory end-to-end test (tests/e2e/factory.sh).

It answers POST /v1/chat/completions, streamed or not. Each bot's script is chosen by the E2E-ROLE line in its
system prompt, and the next step by the tools it has already called in the conversation, so the run is the same
every time. A request with no tools is the /goal judge, and is told the goal is met.

Usage: fake_model.py <port> <log file>
"""
import json
import re
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT, LOG = int(sys.argv[1]), sys.argv[2]


def log(line):
    with open(LOG, "a", encoding="utf-8") as f:
        f.write(line + "\n")


def text_of(message):
    content = message.get("content")
    if isinstance(content, list):
        return "".join(part.get("text", "") for part in content if isinstance(part, dict))
    return content or ""


def called(messages):
    """The tools the assistant has called so far, in order."""
    return [c["function"]["name"] for m in messages if m.get("role") == "assistant" for c in m.get("tool_calls") or []]


def builder(system, done):
    lane = re.search(r"work item (w[0-9a-f]+) only", system)
    if not lane:
        return ("text", "No lane named in my prompt, so nothing to build.")
    item = lane.group(1)
    script = [
        ("work_take", {"id": item}),
        ("work_update", {"id": item, "state": "building", "note": "Writing the change."}),
        ("write_file", {"path": f"src/feature-{item}.txt", "content": f"built {item}\n", "raw": True}),
        ("git_add", {"paths": "."}),
        ("git_commit", {"message": f"Build {item}"}),
        ("work_pass", {"id": item, "station": "reviewer", "note": f"Built on bots/builder-{item}."}),
    ]
    return script[len(done)] if len(done) < len(script) else ("text", f"Built {item} and passed it to reviewer.")


def reviewer(system, done):
    items = list(dict.fromkeys(re.findall(r"^- (w[0-9a-f]+)\b", system, re.M)))
    if not items:
        return ("text", "Nothing queued at my station.")
    script = [step for item in items for step in (
        ("work_take", {"id": item}),
        ("work_update", {"id": item, "state": "done", "note": "Reviewed: the change matches the item."}),
    )]
    return script[len(done)] if len(done) < len(script) else ("text", f"Reviewed {', '.join(items)}: done.")


ROLES = {"builder": builder, "reviewer": reviewer}


def decide(body):
    messages = body.get("messages") or []
    if not body.get("tools"):
        return ("text", json.dumps({"score": 1.0, "complete": True, "blocked": False, "missing": ""}))
    system = "\n".join(text_of(m) for m in messages if m.get("role") in ("system", "developer"))
    role = re.search(r"E2E-ROLE: (\w+)", system)
    if not role or role.group(1) not in ROLES:
        return ("text", "I'm not part of the test.")
    tools = {t.get("function", {}).get("name") for t in body["tools"]}
    step = ROLES[role.group(1)](system, called(messages))
    if step[0] != "text" and step[0] not in tools:
        return ("text", f"[e2e] the tool {step[0]} isn't offered: {sorted(tools)}")
    return step


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path.rstrip("/").endswith("/models"):
            return self.reply({"object": "list", "data": [{"id": "fake-factory", "object": "model"}]})
        self.send_error(404)

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("content-length", 0))) or b"{}")
        if not self.path.rstrip("/").endswith("/chat/completions"):
            log(f"unexpected POST {self.path}")
            return self.send_error(404)
        name, arg = decide(body)
        log(f"{'tool ' + name + ' ' + json.dumps(arg) if name != 'text' else 'text ' + arg[:120]}")
        usage = {"prompt_tokens": 100, "completion_tokens": 10, "total_tokens": 110}
        if name == "text":
            message, finish = {"role": "assistant", "content": arg}, "stop"
        else:
            call = {"id": f"call_{abs(hash((name, json.dumps(arg)))) % 10**8}", "type": "function",
                    "function": {"name": name, "arguments": json.dumps(arg)}}
            message, finish = {"role": "assistant", "content": None, "tool_calls": [call]}, "tool_calls"
        if not body.get("stream"):
            return self.reply({"id": "chatcmpl-e2e", "object": "chat.completion", "created": 0, "model": body.get("model"),
                               "choices": [{"index": 0, "message": message, "finish_reason": finish}], "usage": usage})
        delta = dict(message)
        if "tool_calls" in delta:
            delta["tool_calls"] = [dict(delta["tool_calls"][0], index=0)]
        chunks = [
            {"choices": [{"index": 0, "delta": delta, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {}, "finish_reason": finish}]},
            {"choices": [], "usage": usage},
        ]
        self.send_response(200)
        self.send_header("content-type", "text/event-stream")
        self.end_headers()
        for chunk in chunks:
            chunk.update({"id": "chatcmpl-e2e", "object": "chat.completion.chunk", "created": 0, "model": body.get("model")})
            self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
        self.wfile.write(b"data: [DONE]\n\n")

    def reply(self, obj):
        data = json.dumps(obj).encode()
        self.send_response(200)
        self.send_header("content-type", "application/json")
        self.send_header("content-length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
