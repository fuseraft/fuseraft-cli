---
title: "Browser testing"
description: "Let the model open the web app it's building in a real browser: click through it, type into it, read its console and see screenshots."
---

*Added in v1.54.0.* `http_get` fetches a page's HTML. To test a web app, the model needs a real browser that runs the page's JavaScript, clicks through a flow, reads console errors and looks at the result. There are two ways to give it one.

| | Built-in Browser tools | Playwright MCP server |
|---|---|---|
| Setup | A Chrome, Chromium or Edge on the machine | Node.js; `/mcp add` |
| Tools | 7: open, click, type, text, screenshot, console, close | 25, including tabs, forms, file uploads, dialogs, drag and drop, and network requests |
| Host policy | fuseraft's: every request the page makes is checked (below) | The server's own (`--allowed-origins`, `--blocked-origins`) |
| Safe mode | Off with Http | MCP tools follow HITL; see [MCP](mcp.md) |

Use the built-in tools to check your own app as you build it. Use Playwright when you need more than they offer.

## Built-in Browser tools

Turn them on for a chat with `/tools enable Browser`, for every chat with `fuseraft settings set repl.plugins Browser` (add it to whatever's already there), or for one run with `--plugins Browser`. Chrome starts on the first `browser_` call, headless, with a new empty profile, and closes when the chat ends.

| Function | Parameters | Description |
|----------|-----------|-------------|
| `browser_open` | `url` | Loads the page and returns its title, its visible text (shortened), and its links, buttons and fields. |
| `browser_click` | `target` | Clicks a CSS selector, or the link or button with that text or label, as a user would, then waits for the page to settle. |
| `browser_type` | `target`, `text`, `submit` | Replaces what's in a field (by selector, label, placeholder or name); `submit` presses Enter. |
| `browser_text` | `selector` | The page's text again after interacting, or one element's. |
| `browser_screenshot` | `fullPage` | A screenshot the model sees as an image (with a model that accepts images). |
| `browser_console` | — | Console messages, uncaught errors, failed loads and blocked requests since the last call. |
| `browser_close` | — | Closes the browser; the next open starts fresh. |

**What pages may load.** Like `http_get`, pages load from public hosts only, over http or https. The check covers every request the page makes (redirects, scripts, images and the page's own `fetch` calls), not only the URL you open. A blocked request fails in the page and shows in `browser_console`, so a page can't reach your router, a cloud metadata address or anything else on your network. To test a dev server on this machine, allow loopback addresses (`localhost`, `127.0.0.1`, `::1`, `*.localhost`); other private addresses stay blocked:

```bash
fuseraft settings set browser.allowLocalhost true
```

**Approvals.** With HITL on, opening a page, clicking, and typing with `submit` ask first, since each can send something to a site. Reading text, the console and screenshots don't ask. Safe mode turns the tools off along with Http.

**Which browser.** fuseraft looks for one on PATH (`chromium`, `google-chrome`, `microsoft-edge` and others), then the usual install folders, then Playwright's downloads (`npx playwright install chromium`). To pick one, set `browser.executable` to its path. To watch what the model does, set `browser.headed` to `true`. `fuseraft doctor` shows which browser it found.

These settings are global (`~/.fuseraft/settings.json`); a project's `.fuseraft/settings.json` can't set them.

### Worked example

With a dev server on port 5173 and `browser.allowLocalhost` on:

```
1> Open http://localhost:5173, add the todo "buy milk", screenshot it, then check the console for errors.
↳ browser_open http://localhost:5173/
↳ browser_type New todo
↳ browser_screenshot
↳ browser_console
◆ The list shows "BUY MILK": the app uppercases new todos, which looks like a bug in addTodo.
  The screenshot shows the heading "Todos", an empty "New todo" field and the one item.
  The console has one blocked request: the page tries to fetch http://10.0.0.1/stats,
  a private address, on load.
```

## Playwright MCP server

[Playwright MCP](https://github.com/microsoft/playwright-mcp) is Microsoft's MCP server for Playwright. Add it once, and every chat can use it:

```
1> /mcp add
Add MCP server
Server name           › playwright
Transport             › stdio
Command               › npx
Arguments             › -y @playwright/mcp@latest --headless --isolated
Environment variables ›
Connecting to 'playwright'…
Connected 'playwright' — 25 tool(s) available.
```

Its tools are named `browser_navigate`, `browser_click`, `browser_snapshot` and so on, under the `mcp:playwright` category. With the built-in Browser tools on too, the names they share (`browser_click`, `browser_type`, `browser_close`) are offered as `playwright_browser_click` and so on, so the two sets never clash. It works from the page's accessibility tree, so the model clicks elements by the references a snapshot gives. To keep it to your own app, add `--allowed-origins "http://localhost:5173"`. The same worked example works with it: ask in the same words.

fuseraft's host policy doesn't apply to an MCP server, since the server makes its own requests. Use its origin flags to limit where it goes.
