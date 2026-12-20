using System.Net.Sockets;

namespace fuseraft.Infrastructure.Http;

/// <summary>
/// Inside an A2A caller's container, keys are placeholders. This sends a request that carries one to the host daemon's key
/// gateway, over a Unix socket, which puts the real key in and forwards it. Any other request goes out directly.
/// </summary>
internal sealed class KeyGatewayHandler : DelegatingHandler
{
    /// <summary>Set in the container: the gateway's socket.</summary>
    internal const string SocketVariable = "FUSERAFT_KEY_GATEWAY";
    internal const string PlaceholderPrefix = "fuseraft-key-";
    internal const string TargetHeader = "Fuseraft-Target";

    private static readonly Uri Gateway = new("http://key-gateway/");

    private readonly HttpMessageInvoker _gateway;

    internal KeyGatewayHandler(string socket, HttpMessageHandler direct) : base(direct) =>
        _gateway = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = async (_, ct) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await connection.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
                    return new NetworkStream(connection, ownsSocket: true);
                }
                catch { connection.Dispose(); throw; }
            },
        });

    /// <summary><paramref name="direct"/>, behind the gateway when this process runs in an A2A caller's container.</summary>
    public static HttpMessageHandler Wrap(HttpMessageHandler direct) =>
        Environment.GetEnvironmentVariable(SocketVariable) is { Length: > 0 } socket ? new KeyGatewayHandler(socket, direct) : direct;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { } target
            || !request.Headers.NonValidated.Any(h => h.Value.Any(v => v.Contains(PlaceholderPrefix, StringComparison.Ordinal))))
            return await base.SendAsync(request, cancellationToken);

        // Put back afterwards: the retry and redirect handlers above read where the request was going.
        request.Headers.TryAddWithoutValidation(TargetHeader, target.AbsoluteUri);
        request.RequestUri = Gateway;
        try { return await _gateway.SendAsync(request, cancellationToken); }
        finally
        {
            request.RequestUri = target;
            request.Headers.Remove(TargetHeader);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gateway.Dispose();
        base.Dispose(disposing);
    }
}
