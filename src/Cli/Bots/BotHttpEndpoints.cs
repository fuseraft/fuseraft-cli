using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using fuseraft.Cli.Commands.Bot;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Serve;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Bots;

/// <summary>
/// A machine's bots over HTTP, for a dashboard such as fuseraft-web (docs/protocol.md#bot-serve): <c>GET /bots</c> says
/// what runs here and what's waiting; <c>POST /bots/{name}/inbox/{id}</c> answers an item; <c>POST /bots/{name}/wake</c>
/// wakes a bot. A read-only token can only look.
/// </summary>
internal static class BotHttpEndpoints
{
    public static void Map(WebApplication app, string root, Func<BotDefinition, BotStore, string?, CancellationToken, Task<BotRun?>> wake)
    {
        app.MapGet("/bots", async (HttpContext ctx) =>
        {
            var load = BotDefinitionLoader.LoadAll(root);
            var now  = DateTimeOffset.UtcNow;
            var crew = new BotCrew(root);
            var bots = load.Bots.Select(b => (Bot: b, Store: new BotStore(root, b.Name))).ToList();
            return Json(new
            {
                protocolVersion = WireProtocol.Version,
                machine  = await crew.LabelAsync(ctx.RequestAborted),
                project  = root,
                crew     = bots.Any(b => !b.Bot.Personal) ? WireCrew.From(await crew.StandingAsync(ctx.RequestAborted)) : null,
                bots     = bots.Select(b => WireBot.From(b.Bot, b.Store, now, withNotes: false)),
                inbox    = bots.SelectMany(b => b.Store.LoadInbox().Where(i => i.Status == BotInboxStatus.Pending)
                               .Select(i => WireBotInboxItem.From(b.Bot, i))).OrderBy(i => i.CreatedAt),
                problems = load.Problems,
            });
        });

        // The audit log, from a sequence number on, with the chain's check. A dashboard that keeps the head it last saw can
        // pass it back as ?expect= to learn whether the log was cut short or rewritten since.
        app.MapGet("/bots/{name}/audit", (string name, long? after, string? expect) =>
        {
            if (Find(root, name) is not var (bot, store)) return Error(404, $"No bot named '{name}' here.");
            var check = BotAudit.Verify(store, string.IsNullOrWhiteSpace(expect) ? null : expect.Trim());
            return Json(new
            {
                protocolVersion = WireProtocol.Version,
                check   = new WireBotAuditCheck(bot.Name, check.Intact, check.Lines, check.Head, check.Problem),
                entries = BotAudit.Read(store, Math.Max(0, after ?? 0)).TakeLast(500),
            });
        });

        app.MapPost("/bots/{name}/inbox/{id}", async (HttpContext ctx, string name, string id) =>
        {
            if (Refuse(ctx) is { } refused) return refused;
            if (await BodyAsync(ctx) is not { } body) return Error(400, "The body must be a JSON object.");
            if (Find(root, name) is not var (bot, store)) return Error(404, $"No bot named '{name}' here.");

            var action = Str(body, "action") ?? "";
            var item = BotInboxResolver.Resolve(bot, store, action, id, Str(body, "text"),
                body.TryGetProperty("always", out var a) && a.ValueKind == JsonValueKind.True, Who(ctx, body), out var error);
            return item is null
                ? Error(error!.StartsWith(bot.Name + " has no", StringComparison.Ordinal) ? 404 : 409, error)
                : Json(new { protocolVersion = WireProtocol.Version, item = WireBotInboxItem.From(bot, item) });
        });

        app.MapPost("/bots/{name}/wake", async (HttpContext ctx, string name) =>
        {
            if (Refuse(ctx) is { } refused) return refused;
            var body = await BodyAsync(ctx);
            if (Find(root, name) is not var (bot, store)) return Error(404, $"No bot named '{name}' here.");
            if (await BotCli.RunsElsewhereAsync(bot, root, ctx.RequestAborted) is { } elsewhere) return Error(409, elsewhere);
            if (store.WakeLockHolder() is { } holder) return Error(409, $"{bot.Name} is busy ({holder}).");

            var message = body is { } b ? Str(b, "message") : null;
            // The wake outlives the request; the dashboard sees it through GET /bots.
            _ = Task.Run(() => wake(bot, store, message, CancellationToken.None));
            return Results.Json(new { protocolVersion = WireProtocol.Version, item = new { bot = bot.Name, started = true } },
                WireProtocol.JsonOpts, statusCode: 202);
        });
    }

    // Changing anything takes a write token and a JSON request from a program, not a page: a browser always sends Origin,
    // and can't send application/json across origins without a preflight this host never answers.
    private static IResult? Refuse(HttpContext ctx)
    {
        if (ctx.Request.Headers.Origin.Count > 0) return Error(403, "Requests from web pages aren't accepted.");
        if (ServeTokens.IsReadOnly(ctx.User)) return Error(403, "This token is read-only: it can see the bots, but not answer or wake them.");
        if (ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return Error(415, "Send the body as application/json.");
        return null;
    }

    private static async Task<JsonElement?> BodyAsync(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static (BotDefinition, BotStore)? Find(string root, string name)
    {
        var bot = BotDefinitionLoader.LoadAll(root).Bots.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return bot is null ? null : (bot, new BotStore(root, bot.Name));
    }

    // The token is who this host knows; "by" is who the dashboard says it's answering for, which only the token vouches for.
    private static string Who(HttpContext ctx, JsonElement body)
    {
        var token  = ServeTokens.Of(ctx)?.Name;
        var person = Str(body, "by")?.Trim() is { Length: > 0 } p ? p[..Math.Min(p.Length, 100)] : null;
        return (person, token) switch
        {
            ({ } who, { } t) => $"{who} (token {t})",
            ({ } who, null)  => $"{who} (no token)",
            (null, { } t)    => $"token {t}",
            _                => "a client with no token",
        };
    }

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IResult Json(object value) => Results.Json(value, WireProtocol.JsonOpts);

    private static IResult Error(int status, string message) =>
        Results.Json(new { protocolVersion = WireProtocol.Version, error = message }, WireProtocol.JsonOpts, statusCode: status);
}
