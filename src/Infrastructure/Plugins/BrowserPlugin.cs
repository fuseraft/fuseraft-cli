using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Browser;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Drives a headless Chromium to test a web app: open a page, click, type, read its text and console, and take a
/// screenshot the model sees. Every request the page makes goes through <see cref="BrowserHostPolicy"/>.
/// </summary>
public sealed class BrowserPlugin(BrowserConfig? config, Func<string, string, Task<bool>>? approveAction = null) : IAsyncDisposable
{
    const int MaxPageText = 4000;

    readonly BrowserHostPolicy _policy = new(config?.AllowLocalhost == true);
    readonly SemaphoreSlim _lock = new(1, 1);
    CdpBrowser? _browser;

    [Description("Open a URL in the browser (http or https) and wait for it to load. Returns the page's title, its visible text " +
                 "(shortened) and the links, buttons and fields on it, which browser_click and browser_type can name. Pages on " +
                 "private addresses are blocked; localhost only when the user allows it.")]
    public async Task<string> Open([Description("The URL to open.")] string url, CancellationToken cancellationToken = default)
    {
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        if (await _policy.CheckAsync(url).ConfigureAwait(false) is { } denial) return PluginResult.Denied($"{denial}.");
        if (approveAction is not null && !await approveAction("browser_open", url).ConfigureAwait(false))
            return PluginResult.Denied("The user declined opening this page.");
        return await WithBrowserAsync(async browser =>
        {
            browser.TakeLog();
            if (await browser.NavigateAsync(url, cancellationToken).ConfigureAwait(false) is { } error)
                return PluginResult.Error($"Couldn't open {url}: {error}{BlockedNote(browser)}");
            return await PageSummaryAsync(browser, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    [Description("Click an element on the open page: a CSS selector (\"#save\", \"button[type=submit]\") or the visible text, label " +
                 "or aria-label of a link or button (\"Sign in\"). Clicks like a user, then waits for the page to settle.")]
    public Task<string> Click([Description("CSS selector, or the element's visible text.")] string target, CancellationToken cancellationToken = default) =>
        WithBrowserAsync(async browser =>
        {
            var found = await FindAsync(browser, target, typing: false, cancellationToken).ConfigureAwait(false);
            if (found is null) return NotFound(target);
            if (approveAction is not null && !await approveAction("browser_click", $"{Describe(found)} on {await UrlAsync(browser, cancellationToken)}").ConfigureAwait(false))
                return PluginResult.Denied("The user declined the click.");
            await browser.ClickAsync(found["x"]!.GetValue<double>(), found["y"]!.GetValue<double>(), cancellationToken).ConfigureAwait(false);
            await browser.SettleAsync(cancellationToken).ConfigureAwait(false);
            return $"Clicked {Describe(found)}. Now at {await UrlAsync(browser, cancellationToken)} — {await TitleAsync(browser, cancellationToken)}{LogNote(browser)}";
        }, cancellationToken);

    [Description("Type into a field on the open page, replacing what's in it: a CSS selector, or the field's label, placeholder, " +
                 "aria-label or name. submit presses Enter afterwards.")]
    public Task<string> Type(
        [Description("CSS selector, or the field's label, placeholder or name.")] string target,
        [Description("The text to type.")] string text,
        [Description("Press Enter after typing (submits most forms).")] bool submit = false,
        CancellationToken cancellationToken = default) =>
        WithBrowserAsync(async browser =>
        {
            var found = await FindAsync(browser, target, typing: true, cancellationToken).ConfigureAwait(false);
            if (found is null) return NotFound(target);
            if (submit && approveAction is not null && !await approveAction("browser_type", $"{Describe(found)} + Enter on {await UrlAsync(browser, cancellationToken)}").ConfigureAwait(false))
                return PluginResult.Denied("The user declined submitting the form.");
            await browser.InsertTextAsync(text, cancellationToken).ConfigureAwait(false);
            if (submit)
            {
                await browser.PressEnterAsync(cancellationToken).ConfigureAwait(false);
                await browser.SettleAsync(cancellationToken).ConfigureAwait(false);
            }
            return $"Typed {text.Length} characters into {Describe(found)}{(submit ? $" and pressed Enter. Now at {await UrlAsync(browser, cancellationToken)} — {await TitleAsync(browser, cancellationToken)}" : ".")}{LogNote(browser)}";
        }, cancellationToken);

    [Description("Read the open page's visible text again (after clicks or typing), or one element's text by CSS selector.")]
    public Task<string> Text([Description("A CSS selector, or empty for the whole page.")] string? selector = null, CancellationToken cancellationToken = default) =>
        WithBrowserAsync(async browser =>
        {
            if (string.IsNullOrWhiteSpace(selector)) return await PageSummaryAsync(browser, cancellationToken).ConfigureAwait(false);
            var text = await browser.EvaluateAsync($"(() => {{ const e = document.querySelector({Js(selector)}); return e ? (e.innerText ?? e.textContent ?? '') : null; }})()", cancellationToken).ConfigureAwait(false);
            return text is null ? NotFound(selector) : Cap(text.ToString().Trim(), MaxPageText);
        }, cancellationToken);

    [Description("Take a screenshot of the open page, shown to you as an image: the visible part, or the whole page.")]
    public Task<string> Screenshot([Description("Capture the whole scrollable page, not just what's visible.")] bool fullPage = false, CancellationToken cancellationToken = default) =>
        WithBrowserAsync(async browser =>
        {
            var bytes = await browser.ScreenshotAsync(fullPage, "png", cancellationToken).ConfigureAwait(false);
            var mediaType = "image/png";
            if (bytes.Length > ToolImages.MaxBytes)
            {
                bytes = await browser.ScreenshotAsync(fullPage, "jpeg", cancellationToken).ConfigureAwait(false);
                mediaType = "image/jpeg";
            }
            if (bytes.Length > ToolImages.MaxBytes) return PluginResult.Error("The page is too big to screenshot whole; try without fullPage.");
            return $"Screenshot of {await UrlAsync(browser, cancellationToken)} ({bytes.Length / 1024} KB).\n" + ToolImages.Remember(new DataContent(bytes, mediaType));
        }, cancellationToken);

    [Description("The page's console messages, uncaught errors, failed loads and blocked requests since the last call.")]
    public Task<string> Console(CancellationToken cancellationToken = default) =>
        WithBrowserAsync(browser =>
        {
            var lines = browser.TakeLog();
            return Task.FromResult(lines.Count == 0 ? "Nothing logged since the last check." : string.Join('\n', lines));
        }, cancellationToken);

    [Description("Close the browser. The next browser_open starts a fresh one, with no cookies or storage.")]
    public async Task<string> Close(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_browser is null) return "The browser isn't open.";
            await _browser.DisposeAsync().ConfigureAwait(false);
            _browser = null;
            return "Closed the browser.";
        }
        finally { _lock.Release(); }
    }

    async Task<string> WithBrowserAsync(Func<CdpBrowser, Task<string>> action, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_browser is { Exited: true })
            {
                await _browser.DisposeAsync().ConfigureAwait(false);
                _browser = null;
            }
            if (_browser is null)
            {
                var executable = ChromeLocator.Find(config?.Executable);
                if (executable is null)
                    return PluginResult.Error(config?.Executable is { } configured
                        ? $"browser.executable is {configured}, which doesn't exist."
                        : "No Chrome, Chromium or Edge found. Install one, run `npx playwright install chromium`, or set browser.executable.");
                _browser = await CdpBrowser.LaunchAsync(executable, _policy, config?.Headed == true, ct).ConfigureAwait(false);
            }
            return await action(_browser).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Net.WebSockets.WebSocketException or IOException)
        {
            return PluginResult.Error($"Browser: {ex.Message}");
        }
        finally { _lock.Release(); }
    }

    // Finds an element and scrolls it into view; for typing, focuses it and selects what's in it so the text replaces it.
    static async Task<JsonObject?> FindAsync(CdpBrowser browser, string target, bool typing, CancellationToken ct)
    {
        var script = $$"""
            (() => {
              const t = {{Js(target)}}, typing = {{(typing ? "true" : "false")}};
              let el = null;
              try { el = document.querySelector(t); } catch {}
              if (!el) {
                const want = t.trim().toLowerCase();
                const sel = typing ? 'input:not([type=hidden]),textarea,select,[contenteditable=""],[contenteditable=true],label'
                                   : 'a,button,input[type=submit],input[type=button],input[type=checkbox],input[type=radio],summary,label,[role=button],[role=link],[role=tab],[role=menuitem],[role=checkbox],[onclick]';
                const label = e => {
                  const own = [e.innerText, e.getAttribute('aria-label'), e.getAttribute('placeholder'), e.getAttribute('title'), e.getAttribute('name'), e.type === 'submit' || e.type === 'button' ? e.value : null];
                  if (e.id) { const l = document.querySelector('label[for="' + CSS.escape(e.id) + '"]'); if (l) own.push(l.innerText); }
                  return own.filter(Boolean).map(s => s.trim().toLowerCase());
                };
                const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
                const all = [...document.querySelectorAll(sel)].filter(visible);
                el = all.find(e => label(e).includes(want)) || all.find(e => label(e).some(s => s.includes(want)));
                if (el && el.tagName === 'LABEL' && el.control) el = el.control;
              }
              if (!el) return null;
              el.scrollIntoView({ block: 'center', inline: 'center' });
              if (typing) {
                el.focus();
                if (typeof el.select === 'function') el.select();
                else if (el.isContentEditable) document.execCommand('selectAll');
              }
              const r = el.getBoundingClientRect();
              const text = (el.innerText || el.value || el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('name') || '').trim().replace(/\s+/g, ' ').slice(0, 60);
              return { x: r.left + r.width / 2, y: r.top + r.height / 2, tag: el.tagName.toLowerCase(), text };
            })()
            """;
        return await browser.EvaluateAsync(script, ct).ConfigureAwait(false) as JsonObject;
    }

    static async Task<string> PageSummaryAsync(CdpBrowser browser, CancellationToken ct)
    {
        const string script = """
            (() => {
              const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
              const name = e => (e.innerText || e.value || e.getAttribute('aria-label') || e.getAttribute('placeholder') || e.getAttribute('name') || e.getAttribute('title') || '').trim().replace(/\s+/g, ' ').slice(0, 60);
              const controls = [...document.querySelectorAll('a[href],button,input:not([type=hidden]),textarea,select,[role=button]')]
                .filter(visible).slice(0, 40)
                .map(e => { const kind = e.tagName === 'A' ? 'link' : e.tagName === 'INPUT' ? 'input ' + (e.type || 'text') : e.tagName.toLowerCase(); return '[' + kind + '] ' + (name(e) || '(unnamed)'); });
              return { url: location.href, title: document.title, text: document.body ? document.body.innerText : '', controls };
            })()
            """;
        var page = await browser.EvaluateAsync(script, ct).ConfigureAwait(false);
        var output = new StringBuilder();
        output.AppendLine($"{page?["url"]} — {page?["title"]}");
        var text = page?["text"]?.ToString().Trim() ?? "";
        output.AppendLine(text.Length == 0 ? "(no visible text)" : Cap(text, MaxPageText));
        if (page?["controls"] is JsonArray { Count: > 0 } controls)
            output.AppendLine().AppendLine("Controls: " + string.Join(" · ", controls.Select(c => c?.ToString())));
        output.Append(LogNote(browser).TrimStart());
        return output.ToString().TrimEnd();
    }

    static async Task<string> UrlAsync(CdpBrowser browser, CancellationToken ct) =>
        (await browser.EvaluateAsync("location.href", ct).ConfigureAwait(false))?.ToString() ?? "";

    static async Task<string> TitleAsync(CdpBrowser browser, CancellationToken ct) =>
        (await browser.EvaluateAsync("document.title", ct).ConfigureAwait(false))?.ToString() ?? "";

    static string LogNote(CdpBrowser browser)
    {
        var log = browser.PeekLog();
        var errors = log.Count(l => l.StartsWith("uncaught", StringComparison.Ordinal) || l.StartsWith("error", StringComparison.Ordinal) || l.StartsWith("console.error", StringComparison.Ordinal));
        var blocked = log.Count(l => l.StartsWith("blocked", StringComparison.Ordinal));
        if (errors == 0 && blocked == 0) return "";
        var parts = new List<string>();
        if (errors > 0) parts.Add($"{errors} error{(errors == 1 ? "" : "s")}");
        if (blocked > 0) parts.Add($"{blocked} blocked request{(blocked == 1 ? "" : "s")}");
        return $"\n({string.Join(", ", parts)} in the console: browser_console shows them.)";
    }

    static string BlockedNote(CdpBrowser browser) =>
        browser.PeekLog().FirstOrDefault(l => l.StartsWith("blocked", StringComparison.Ordinal)) is { } b ? $" ({b})" : "";

    static string Describe(JsonObject found) =>
        $"<{found["tag"]}>{(found["text"]?.ToString() is { Length: > 0 } t ? $" \"{t}\"" : "")}";

    static string NotFound(string target) =>
        PluginResult.Error($"Nothing on the page matches '{target}'. browser_text lists the page's links, buttons and fields; or use a CSS selector.");

    static string Js(string value) => JsonSerializer.Serialize(value);

    static string Cap(string text, int max) => text.Length <= max ? text : text[..max] + $"\n… ({text.Length - max} more characters; browser_text with a selector reads a part)";

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync().ConfigureAwait(false);
        _browser = null;
    }
}
