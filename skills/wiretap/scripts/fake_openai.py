#!/usr/bin/env python3
"""Fake OpenAI-compatible server that records every request body to a JSONL file.

Usage: fake_openai.py --log requests.jsonl [--port 8765] [--reply TEXT | --replies FILE]

Answers /v1/chat/completions with a text reply, streamed (SSE) when the request sets
"stream": true and as one JSON object otherwise. --replies cycles through the file's
non-empty lines, so an orchestration's agents can be given their handoff text in order.
Answers /v1/models with one model. Records headers too (minus authorization).
"""
import argparse
import itertools
import json
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Lock

parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, default=8765)
parser.add_argument("--log", required=True)
parser.add_argument("--reply", default="ok")
parser.add_argument("--replies")
args = parser.parse_args()

if args.replies:
    with open(args.replies, encoding="utf-8") as f:
        lines = [line.rstrip("\n") for line in f if line.strip()]
    replies = itertools.cycle(lines or [args.reply])
else:
    replies = itertools.repeat(args.reply)

lock = Lock()
counter = itertools.count(1)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def _json(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path.rstrip("/").endswith("/models"):
            self._json(200, {"object": "list", "data": [{"id": "fake-model", "object": "model"}]})
        else:
            self._json(404, {"error": {"message": "not found"}})

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length)
        try:
            body = json.loads(raw or b"{}")
        except json.JSONDecodeError:
            self._json(400, {"error": {"message": "bad json"}})
            return
        if not self.path.rstrip("/").endswith("/chat/completions"):
            self._json(404, {"error": {"message": "not found"}})
            return

        with lock:
            n = next(counter)
            text = next(replies)
            headers = {k: v for k, v in self.headers.items() if k.lower() != "authorization"}
            with open(args.log, "a", encoding="utf-8") as f:
                f.write(json.dumps({"n": n, "ts": time.time(), "path": self.path,
                                    "headers": headers, "body": body}) + "\n")

        model = body.get("model", "fake-model")
        usage = {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}
        if body.get("stream"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()

            def chunk(delta, finish=None, extra=None):
                obj = {"id": f"chatcmpl-{n}", "object": "chat.completion.chunk", "created": int(time.time()),
                       "model": model, "choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
                if extra:
                    obj.update(extra)
                self.wfile.write(f"data: {json.dumps(obj)}\n\n".encode())

            chunk({"role": "assistant", "content": text})
            chunk({}, "stop", {"usage": usage})
            self.wfile.write(b"data: [DONE]\n\n")
        else:
            self._json(200, {"id": f"chatcmpl-{n}", "object": "chat.completion", "created": int(time.time()),
                             "model": model,
                             "choices": [{"index": 0, "finish_reason": "stop",
                                          "message": {"role": "assistant", "content": text}}],
                             "usage": usage})


print(f"listening on http://127.0.0.1:{args.port}/v1, logging to {args.log}", file=sys.stderr, flush=True)
ThreadingHTTPServer(("127.0.0.1", args.port), Handler).serve_forever()
