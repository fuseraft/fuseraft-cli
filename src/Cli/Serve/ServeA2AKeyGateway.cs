using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using fuseraft.Infrastructure.Http;

namespace fuseraft.Cli.Serve;

/// <summary>
/// Keeps the team's keys out of one A2A caller's container. The container has a placeholder for each key and sends a request
/// that carries one here, over a Unix socket only it has. The real key goes in only when the address, header and model
/// are ones the team file uses that key for, and is taken out of whatever comes back.
/// </summary>
internal sealed class ServeA2AKeyGateway : IAsyncDisposable
{
    private const int MaxBodyBytes = 128 * 1024 * 1024;

    // A shorter value would turn up in ordinary text.
    private const int MinScrubbedLength = 8;

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        KeyGatewayHandler.TargetHeader, "Host", "Connection", "Keep-Alive", "Proxy-Authorization", "Proxy-Connection", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Expect", "Content-Length",
        // A compressed or partial reply could carry a key past the scrubbing.
        "Accept-Encoding", "Range",
    };

    private static readonly HashSet<string> NotReturned = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Trailer", "Transfer-Encoding", "Upgrade", "Content-Length", "Set-Cookie",
    };

    private readonly WebApplication _app;
    private readonly HttpClient _http;
    private readonly ServeA2AKeys _keys;
    private readonly ILogger _logger;
    private readonly Dictionary<string, (string Variable, string Value)> _byPlaceholder;
    private readonly IReadOnlyList<(byte[] Secret, byte[] Placeholder)> _scrub;

    private ServeA2AKeyGateway(string socket, ServeA2AKeys keys, ILogger logger, HttpMessageHandler? upstream)
    {
        _keys   = keys;
        _logger = logger;
        _http   = new HttpClient(upstream ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _byPlaceholder = keys.Variables.ToDictionary(
            _ => KeyGatewayHandler.PlaceholderPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            v => (v, Environment.GetEnvironmentVariable(v)!));
        Placeholders = _byPlaceholder.ToDictionary(p => p.Value.Variable, p => p.Key);
        _scrub = [.. _byPlaceholder.Where(p => p.Value.Value.Trim().Length >= MinScrubbedLength)
            .Select(p => (Encoding.UTF8.GetBytes(p.Value.Value.Trim()), Encoding.UTF8.GetBytes(p.Key)))];

        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxBodyBytes;
            k.ListenUnixSocket(socket);
        });
        _app = builder.Build();
        _app.Run(ForwardAsync);
    }

    /// <summary>What the container gets for each key's variable.</summary>
    public IReadOnlyDictionary<string, string> Placeholders { get; }

    public static async Task<ServeA2AKeyGateway> StartAsync(string socket, ServeA2AKeys keys, ILogger logger, HttpMessageHandler? upstream = null)
    {
        var gateway = new ServeA2AKeyGateway(socket, keys, logger, upstream);
        try
        {
            await gateway._app.StartAsync();
            return gateway;
        }
        catch { await gateway.DisposeAsync(); throw; }
    }

    private async Task ForwardAsync(HttpContext ctx)
    {
        var raw = ctx.Request.Headers[KeyGatewayHandler.TargetHeader].ToString();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https") || target.UserInfo.Length > 0
            || HidesPath(target.AbsolutePath))
        {
            await RefuseAsync(ctx, "The address isn't one a key can be sent to.");
            return;
        }

        using var body = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
        var method = new HttpMethod(ctx.Request.Method);
        var model  = ModelOf(body.GetBuffer().AsMemory(0, (int)body.Length), target);

        using var request = new HttpRequestMessage(method, target);
        if (body.Length > 0 || ctx.Request.ContentType is not null)
            request.Content = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
        var used = false;
        foreach (var (name, values) in ctx.Request.Headers)
        {
            if (NotForwarded.Contains(name)) continue;
            foreach (var value in values)
            {
                var sent = value ?? string.Empty;
                if (sent.Contains(KeyGatewayHandler.PlaceholderPrefix, StringComparison.Ordinal))
                {
                    foreach (var (placeholder, key) in _byPlaceholder)
                    {
                        if (!sent.Contains(placeholder, StringComparison.Ordinal)) continue;
                        if (!_keys.Rules.Any(r => r.Allows(key.Variable, name, target, method, model)))
                        {
                            _logger.LogWarning("Refused a contained caller's request to send {Variable} to {Method} {Address} (model {Model})",
                                key.Variable, method, target.GetLeftPart(UriPartial.Path), model ?? "none");
                            await RefuseAsync(ctx, $"{key.Variable} isn't used for {method} {target.GetLeftPart(UriPartial.Path)}" +
                                (model is null ? "" : $" with the model '{model}'") + " by this team.");
                            return;
                        }
                        sent = sent.Replace(placeholder, key.Value.Trim(), StringComparison.Ordinal);
                        used = true;
                    }
                }
                if (!request.Headers.TryAddWithoutValidation(name, sent)) request.Content?.Headers.TryAddWithoutValidation(name, sent);
            }
        }
        // With no key to add, the container can send it itself.
        if (!used)
        {
            await RefuseAsync(ctx, "The request carries none of this container's keys.");
            return;
        }

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            if (response.Content.Headers.ContentEncoding.Count > 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                await ctx.Response.WriteAsync("The server compressed its reply without being asked to, so it can't be checked for keys.");
                return;
            }
            ctx.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
                if (!NotReturned.Contains(name))
                    ctx.Response.Headers[name] = values.Select(Scrub).ToArray();
            await using var reply = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);
            await CopyScrubbedAsync(reply, ctx.Response.Body, _scrub, ctx.RequestAborted);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _logger.LogWarning(ex, "A contained caller's request to {Address} failed", target.GetLeftPart(UriPartial.Path));
            if (ctx.Response.HasStarted) { ctx.Abort(); return; }
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            await ctx.Response.WriteAsync($"Couldn't reach {target.GetLeftPart(UriPartial.Authority)}.");
        }
    }

    // A server may decode these after the rules were checked against the path as written.
    private static bool HidesPath(string path) =>
        path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
        || path.Contains("%5c", StringComparison.OrdinalIgnoreCase) || path.Contains("%25", StringComparison.Ordinal);

    private static async Task RefuseAsync(HttpContext ctx, string why)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync("fuseraft key gateway: " + why);
    }

    /// <summary>
    /// The one model a request calls, named in its body or, for Azure, its path; null when there isn't exactly one. A body a
    /// provider could read as naming another (<c>Model</c>, a <c>models</c> list to fall back on) has none.
    /// </summary>
    internal static string? ModelOf(ReadOnlyMemory<byte> body, Uri target)
    {
        var models = new HashSet<string>(StringComparer.Ordinal);
        if (body.Length > 0)
        {
            try
            {
                using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
                foreach (var field in json.RootElement.EnumerateObject())
                {
                    if (field.Name == "model" && field.Value.ValueKind == JsonValueKind.String) models.Add(field.Value.GetString()!);
                    else if (field.Name.ToLowerInvariant() is "model" or "models" or "fallbacks") return null;
                }
            }
            catch (JsonException) { return null; }
        }
        var segments = target.AbsolutePath.Split('/');
        for (var i = 0; i + 1 < segments.Length; i++)
            if (segments[i].Equals("deployments", StringComparison.OrdinalIgnoreCase)) models.Add(Uri.UnescapeDataString(segments[i + 1]));
        return models.Count == 1 ? models.Single() : null;
    }

    private string Scrub(string text)
    {
        foreach (var (secret, placeholder) in _scrub)
            text = text.Replace(Encoding.UTF8.GetString(secret), Encoding.UTF8.GetString(placeholder), StringComparison.Ordinal);
        return text;
    }

    /// <summary>
    /// Copies a stream as it arrives with every secret replaced. Only bytes that could be the start of a secret wait for
    /// the next read, so a streamed reply isn't held up.
    /// </summary>
    internal static async Task CopyScrubbedAsync(
        Stream from, Stream to, IReadOnlyList<(byte[] Secret, byte[] Placeholder)> scrub, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var pending = Array.Empty<byte>();
        int read;
        while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            byte[] data = [.. pending, .. buffer.AsSpan(0, read)];
            var (ready, rest) = Replace(data, scrub);
            pending = rest;
            if (ready.Length == 0) continue;
            await to.WriteAsync(ready, cancellationToken);
            await to.FlushAsync(cancellationToken);
        }
        if (pending.Length > 0) await to.WriteAsync(pending, cancellationToken);
    }

    private static (byte[] Ready, byte[] Pending) Replace(byte[] data, IReadOnlyList<(byte[] Secret, byte[] Placeholder)> scrub)
    {
        using var ready = new MemoryStream(data.Length);
        var i = 0;
        while (i < data.Length)
        {
            var rest = data.AsSpan(i);
            var next = rest.Length;
            foreach (var (secret, _) in scrub)
                if (rest.IndexOf(secret[0]) is >= 0 and var at && at < next) next = at;
            ready.Write(rest[..next]);
            i += next;
            if (i == data.Length) break;

            rest = data.AsSpan(i);
            var found = false;
            foreach (var (secret, placeholder) in scrub)
            {
                if (rest.StartsWith(secret))
                {
                    ready.Write(placeholder);
                    i += secret.Length;
                    found = true;
                    break;
                }
            }
            if (found) continue;
            foreach (var (secret, _) in scrub)
                if (rest.Length < secret.Length && secret.AsSpan().StartsWith(rest)) return (ready.ToArray(), rest.ToArray());
            ready.WriteByte(data[i++]);
        }
        return (ready.ToArray(), []);
    }

    public async ValueTask DisposeAsync()
    {
        using (var now = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            try { await _app.StopAsync(now.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
        _http.Dispose();
    }
}
