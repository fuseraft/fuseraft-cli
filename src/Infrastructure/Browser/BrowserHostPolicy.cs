using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace fuseraft.Infrastructure.Browser;

/// <summary>
/// What a browser page may load: http and https to public hosts, as with <c>http_get</c>; this machine's own addresses
/// too when <c>browser.allowLocalhost</c> is on. Checked for every request the page makes, not just the first URL.
/// </summary>
public sealed class BrowserHostPolicy(bool allowLocalhost, Func<string, Task<IPAddress[]>>? resolve = null)
{
    readonly Func<string, Task<IPAddress[]>> _resolve = resolve ?? (host => Dns.GetHostAddressesAsync(host));
    readonly ConcurrentDictionary<string, (string? Denial, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public bool AllowLocalhost { get; } = allowLocalhost;

    /// <summary>Null when the page may load <paramref name="url"/>; otherwise why not.</summary>
    public async Task<string?> CheckAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return $"'{url}' isn't a URL";
        if (uri.Scheme is "about" or "data" or "blob") return null; // in-page content, not a network request
        if (uri.Scheme is not ("http" or "https")) return $"{uri.Scheme}: URLs aren't allowed; only http and https";
        var host = uri.IdnHost.Trim('[', ']');
        if (_cache.TryGetValue(host, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1)) return cached.Denial;
        var denial = await ClassifyAsync(host).ConfigureAwait(false);
        _cache[host] = (denial, DateTime.UtcNow);
        return denial;
    }

    async Task<string?> ClassifyAsync(string host)
    {
        IPAddress[] addresses;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            addresses = [IPAddress.Loopback];
        else if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else
        {
            try { addresses = await _resolve(host).ConfigureAwait(false); }
            catch (SocketException) { return $"'{host}' doesn't resolve"; }
            if (addresses.Length == 0) return $"'{host}' doesn't resolve";
        }
        var kinds = addresses.Select(Classify).ToList();
        if (kinds.All(k => k == Kind.Public)) return null;
        if (AllowLocalhost && kinds.All(k => k == Kind.Loopback)) return null;
        return kinds.Contains(Kind.Private) || !AllowLocalhost
            ? $"'{host}' is a {(kinds.All(k => k == Kind.Loopback) ? "loopback" : "private")} address{(kinds.All(k => k == Kind.Loopback) ? "; browser.allowLocalhost lets pages load from this machine" : "")}"
            : $"'{host}' mixes loopback and other addresses";
    }

    enum Kind { Public, Loopback, Private }

    static Kind Classify(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return Kind.Loopback;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] >= 224
                ? Kind.Private : Kind.Public;
        }
        var v6 = ip.GetAddressBytes();
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (v6[0] & 0xFE) == 0xFC || ip.Equals(IPAddress.IPv6Any)
            ? Kind.Private : Kind.Public;
    }
}
