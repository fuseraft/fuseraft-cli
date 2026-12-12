using System.Net;
using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>
/// Unit tests for <see cref="HttpPlugin"/> API-profile support: URL resolution,
/// header merging, timeout selection, unknown-profile errors, and allowlist enforcement.
///
/// A <see cref="FakeHandler"/> intercepts outbound HTTP calls so no network traffic
/// is generated. DNS resolution for the allowlist check still runs, so test hosts must
/// be real public hostnames (we use <c>example.com</c>, which is always resolvable).
/// </summary>
public sealed class HttpPluginTests : IDisposable
{
    // 203.0.113.1 is in the RFC 5737 TEST-NET-3 range: reserved for documentation/tests,
    // always public (passes the private-IP check), and parsed as a literal IP — so no DNS
    // lookup is needed. The FakeHandler intercepts before any real TCP connection is made.
    private const string TestHost    = "203.0.113.1";
    private const string TestBaseUrl = $"https://{TestHost}/api/v1";

    private readonly FakeHandler _handler;
    private readonly HttpClient  _client;

    public HttpPluginTests()
    {
        _handler = new FakeHandler();
        _client  = new HttpClient(_handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("fuseraft/1.0");
    }

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
    }

    // -----------------------------------------------------------------------
    // ResolveProfile — URL resolution
    // -----------------------------------------------------------------------

    [Fact]
    public void ResolveProfile_NoProfile_ReturnsInputsUnchanged()
    {
        var plugin = MakePlugin();
        var (url, hdrs, timeout, error) = plugin.ResolveProfile(
            "https://example.com/foo", "{\"X-Foo\":\"bar\"}", null, 45);

        Assert.Null(error);
        Assert.Equal("https://example.com/foo", url);
        Assert.Equal("{\"X-Foo\":\"bar\"}", hdrs);
        Assert.Equal(45, timeout);
    }

    [Fact]
    public void ResolveProfile_RelativePath_LeadingSlash_PrependsBaseUrl()
    {
        var plugin = MakePlugin(profileName: "snow");
        var (url, _, _, error) = plugin.ResolveProfile("/table/incident", null, "snow", 30);

        Assert.Null(error);
        Assert.Equal($"{TestBaseUrl}/table/incident", url);
    }

    [Fact]
    public void ResolveProfile_RelativePath_NoLeadingSlash_PrependsBaseUrl()
    {
        var plugin = MakePlugin(profileName: "snow");
        var (url, _, _, error) = plugin.ResolveProfile("table/incident", null, "snow", 30);

        Assert.Null(error);
        Assert.Equal($"{TestBaseUrl}/table/incident", url);
    }

    [Fact]
    public void ResolveProfile_AbsoluteUrl_UsedAsIs()
    {
        var plugin = MakePlugin(profileName: "snow");
        var absoluteUrl = "https://other.example.com/different/path";
        var (url, _, _, error) = plugin.ResolveProfile(absoluteUrl, null, "snow", 30);

        Assert.Null(error);
        Assert.Equal(absoluteUrl, url);
    }

    [Fact]
    public void ResolveProfile_UnknownProfile_ReturnsError()
    {
        var plugin = MakePlugin(profileName: "snow"); // "missing" is not registered
        var (_, _, _, error) = plugin.ResolveProfile("/foo", null, "missing", 30);

        Assert.NotNull(error);
        Assert.StartsWith("[ERROR]", error);
        Assert.Contains("missing", error);
    }

    [Fact]
    public void ResolveProfile_NullProfilesDictionary_ReturnsError()
    {
        var plugin = MakePlugin(); // no profiles at all
        var (_, _, _, error) = plugin.ResolveProfile("/foo", null, "snow", 30);

        Assert.NotNull(error);
        Assert.StartsWith("[ERROR]", error);
    }

    // -----------------------------------------------------------------------
    // ResolveProfile — header merging
    // -----------------------------------------------------------------------

    [Fact]
    public void ResolveProfile_ProfileDefaultHeaders_InjectedWhenNoPerCallHeaders()
    {
        var plugin = MakePlugin(
            profileName: "snow",
            headers: new() { ["Authorization"] = "Bearer token123", ["Accept"] = "application/json" });

        var (_, mergedJson, _, _) = plugin.ResolveProfile("/table/incident", null, "snow", 30);

        Assert.NotNull(mergedJson);
        var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(mergedJson!)!;
        Assert.Equal("Bearer token123", merged["Authorization"]);
        Assert.Equal("application/json", merged["Accept"]);
    }

    [Fact]
    public void ResolveProfile_PerCallHeaders_OverrideProfileDefaults()
    {
        var plugin = MakePlugin(
            profileName: "snow",
            headers: new() { ["Authorization"] = "Bearer default", ["Accept"] = "application/json" });

        var perCall = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer override",
        });

        var (_, mergedJson, _, _) = plugin.ResolveProfile("/table/incident", perCall, "snow", 30);

        Assert.NotNull(mergedJson);
        var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(mergedJson!)!;
        Assert.Equal("Bearer override",   merged["Authorization"]);  // overridden
        Assert.Equal("application/json", merged["Accept"]);           // kept from profile
    }

    [Fact]
    public void ResolveProfile_PerCallHeaders_MergedWithProfileDefaults_NonConflicting()
    {
        var plugin = MakePlugin(
            profileName: "snow",
            headers: new() { ["Authorization"] = "Bearer token123" });

        var perCall = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["X-Custom-Header"] = "my-value",
        });

        var (_, mergedJson, _, _) = plugin.ResolveProfile("/table/incident", perCall, "snow", 30);

        Assert.NotNull(mergedJson);
        var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(mergedJson!)!;
        Assert.Equal("Bearer token123", merged["Authorization"]);
        Assert.Equal("my-value",        merged["X-Custom-Header"]);
    }

    [Fact]
    public void ResolveProfile_EmptyProfileHeaders_NoPerCallHeaders_ReturnsNullMerged()
    {
        var plugin = MakePlugin(profileName: "snow"); // headers defaults to []
        var (_, mergedJson, _, _) = plugin.ResolveProfile("/table/incident", null, "snow", 30);

        Assert.Null(mergedJson);
    }

    // -----------------------------------------------------------------------
    // ResolveProfile — timeout selection
    // -----------------------------------------------------------------------

    [Fact]
    public void ResolveProfile_ProfileTimeout_UsedWhenCallerUsesDefault()
    {
        var plugin = MakePlugin(profileName: "snow", profileTimeout: 60);
        var (_, _, effectiveTimeout, _) = plugin.ResolveProfile("/foo", null, "snow", callerTimeout: 0);

        // Caller used the default (0 = unset), so the profile's 60s should win.
        Assert.Equal(60, effectiveTimeout);
    }

    [Fact]
    public void ResolveProfile_CallerTimeout_OverridesProfileTimeout()
    {
        var plugin = MakePlugin(profileName: "snow", profileTimeout: 60);
        var (_, _, effectiveTimeout, _) = plugin.ResolveProfile("/foo", null, "snow", callerTimeout: 10);

        // Caller explicitly specified 10, so 10 wins over the profile's 60s.
        Assert.Equal(10, effectiveTimeout);
    }

    [Fact]
    public void ResolveProfile_CallerTimeout_ExplicitThirtyOverridesProfile()
    {
        var plugin = MakePlugin(profileName: "snow", profileTimeout: 60);
        var (_, _, effectiveTimeout, _) = plugin.ResolveProfile("/foo", null, "snow", callerTimeout: 30);

        // Caller explicitly passed 30 — should win, not be confused with the old sentinel default.
        Assert.Equal(30, effectiveTimeout);
    }

    [Fact]
    public void ResolveProfile_NoProfile_CallerTimeoutReturnedUnchanged()
    {
        var plugin = MakePlugin();
        var (_, _, effectiveTimeout, _) = plugin.ResolveProfile("/foo", null, null, callerTimeout: 45);

        Assert.Equal(45, effectiveTimeout);
    }

    // -----------------------------------------------------------------------
    // GetAsync — end-to-end with profile (real DNS lookup, fake HTTP)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetAsync_WithProfile_SendsRequestToResolvedUrl()
    {
        var plugin = MakePlugin(
            allowedHosts: [TestHost],
            profileName: "snow",
            headers: new() { ["Authorization"] = "Bearer tok" });

        var result = await plugin.GetAsync("/table/incident", profile: "snow");

        Assert.Equal($"{TestBaseUrl}/table/incident", _handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer tok", _handler.LastRequest.Headers.GetValues("Authorization").First());
        Assert.Equal("fake body", result);
    }

    [Fact]
    public async Task GetAsync_UnknownProfile_ReturnsErrorWithoutHttpCall()
    {
        var plugin = MakePlugin(allowedHosts: [TestHost]);

        var result = await plugin.GetAsync("/table/incident", profile: "missing");

        Assert.Null(_handler.LastRequest); // no HTTP call made
        Assert.StartsWith("[ERROR]", result);
    }

    // -----------------------------------------------------------------------
    // PostAsync — end-to-end with profile
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PostAsync_WithProfile_SendsToResolvedUrl()
    {
        var plugin = MakePlugin(allowedHosts: [TestHost], profileName: "snow");

        await plugin.PostAsync("/table/incident", body: "{}", profile: "snow");

        Assert.Equal($"{TestBaseUrl}/table/incident", _handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
    }

    // -----------------------------------------------------------------------
    // PatchAsync — new method
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PatchAsync_WithProfile_SendsPatchToResolvedUrl()
    {
        var plugin = MakePlugin(
            allowedHosts: [TestHost],
            profileName: "snow",
            headers: new() { ["Content-Type"] = "application/json" });

        await plugin.PatchAsync("/table/incident/INC001", body: "{\"state\":\"6\"}", profile: "snow");

        Assert.Equal($"{TestBaseUrl}/table/incident/INC001", _handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Patch, _handler.LastRequest.Method);
    }

    [Fact]
    public async Task PatchAsync_WithoutProfile_SendsDirectUrl()
    {
        var plugin = MakePlugin(allowedHosts: [TestHost]);

        await plugin.PatchAsync($"https://{TestHost}/some/path", body: "{}");

        Assert.Equal($"https://{TestHost}/some/path", _handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Patch, _handler.LastRequest.Method);
    }

    // -----------------------------------------------------------------------
    // Allowlist enforcement is not bypassed by a profile
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetAsync_AllowlistConfigured_BlocksUnlistedHostEvenWithProfile()
    {
        // Profile resolves to example.com, but allowlist only allows other.example.com.
        var plugin = MakePlugin(
            allowedHosts: ["other.example.com"],
            profileName: "snow");

        var result = await plugin.GetAsync("/table/incident", profile: "snow");

        Assert.Null(_handler.LastRequest); // blocked before sending
        Assert.StartsWith("[DENIED]", result);
    }

    // -----------------------------------------------------------------------
    // ApiProfileConfig — model defaults
    // -----------------------------------------------------------------------

    [Fact]
    public void ApiProfileConfig_DefaultValues_AreCorrect()
    {
        var config = new ApiProfileConfig();

        Assert.Equal(string.Empty, config.BaseUrl);
        Assert.Empty(config.DefaultHeaders);
        Assert.Equal(30, config.TimeoutSeconds);
    }

    [Fact]
    public void ApiProfileConfig_CanBeInitialized_WithAllFields()
    {
        var config = new ApiProfileConfig
        {
            BaseUrl        = "https://mycompany.service-now.com/api/now",
            TimeoutSeconds = 45,
            DefaultHeaders = new() { ["Authorization"] = "Basic abc123" },
        };

        Assert.Equal("https://mycompany.service-now.com/api/now", config.BaseUrl);
        Assert.Equal(45, config.TimeoutSeconds);
        Assert.Equal("Basic abc123", config.DefaultHeaders["Authorization"]);
    }

    // -----------------------------------------------------------------------
    // approveAction — the HITL gate `/hitl on` (REPL) and `fuseraft run --hitl`
    // (orchestration) wire into the write-ish verbs (post/put/patch/delete), generalizing
    // ShellPlugin's approveCommand gate (see ShellPluginTests). get/head are never gated.
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PostAsync_ApproveActionReturnsFalse_BlocksAndDoesNotSend()
    {
        var plugin = new HttpPlugin(_client, allowedHosts: [TestHost], approveAction: (_, _) => Task.FromResult(false));

        var result = await plugin.PostAsync($"https://{TestHost}/api", body: "{}");

        Assert.Contains("[DENIED]", result);
        Assert.Null(_handler.LastRequest);
    }

    [Fact]
    public async Task PostAsync_ApproveActionReturnsTrue_SendsNormally()
    {
        var plugin = new HttpPlugin(_client, allowedHosts: [TestHost], approveAction: (_, _) => Task.FromResult(true));

        var result = await plugin.PostAsync($"https://{TestHost}/api", body: "{}");

        Assert.DoesNotContain("[DENIED]", result);
        Assert.NotNull(_handler.LastRequest);
    }

    [Fact]
    public async Task PostAsync_ApproveActionSeesActionNameAndResolvedUrl()
    {
        (string Action, string Detail)? seen = null;
        var plugin = new HttpPlugin(_client, allowedHosts: [TestHost], approveAction: (action, detail) =>
        {
            seen = (action, detail);
            return Task.FromResult(true);
        });

        await plugin.PostAsync($"https://{TestHost}/api", body: "{}");

        Assert.Equal("http_post", seen?.Action);
        Assert.Equal($"https://{TestHost}/api", seen?.Detail);
    }

    [Fact]
    public async Task DeleteAsync_ApproveActionReturnsFalse_BlocksAndDoesNotSend()
    {
        var plugin = new HttpPlugin(_client, allowedHosts: [TestHost], approveAction: (_, _) => Task.FromResult(false));

        var result = await plugin.DeleteAsync($"https://{TestHost}/api/1");

        Assert.Contains("[DENIED]", result);
        Assert.Null(_handler.LastRequest);
    }

    [Fact]
    public async Task GetAsync_ApproveActionNeverCalled_ReadsAreUngated()
    {
        var plugin = new HttpPlugin(_client, allowedHosts: [TestHost], approveAction: (_, _) => Task.FromResult(false));

        var result = await plugin.GetAsync($"https://{TestHost}/api");

        Assert.DoesNotContain("[DENIED]", result);
        Assert.NotNull(_handler.LastRequest);
    }

    [Fact]
    public async Task PostAsync_NoApproveAction_ExecutesWithoutBlocking()
    {
        var plugin = MakePlugin(allowedHosts: [TestHost]);

        var result = await plugin.PostAsync($"https://{TestHost}/api", body: "{}");

        Assert.DoesNotContain("[DENIED]", result);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Builds an <see cref="HttpPlugin"/> backed by the fake handler, with an optional
    /// named profile (registered under <paramref name="profileName"/>) and allowlist.
    /// </summary>
    private HttpPlugin MakePlugin(
        IReadOnlyList<string>? allowedHosts = null,
        string? profileName = null,
        string? baseUrl = null,
        Dictionary<string, string>? headers = null,
        int profileTimeout = 30)
    {
        IReadOnlyDictionary<string, ApiProfileConfig>? profiles = null;
        if (profileName is not null)
        {
            profiles = new Dictionary<string, ApiProfileConfig>(StringComparer.OrdinalIgnoreCase)
            {
                [profileName] = new ApiProfileConfig
                {
                    BaseUrl        = baseUrl ?? TestBaseUrl,
                    DefaultHeaders = headers ?? [],
                    TimeoutSeconds = profileTimeout,
                }
            };
        }
        return new HttpPlugin(_client, allowedHosts, profiles);
    }

    // -----------------------------------------------------------------------
    // http_get — an HTML page comes back as text
    // -----------------------------------------------------------------------

    private const string HtmlPage =
        "<html><head><title>Issue 12</title><script>tracker()</script></head>" +
        "<body><nav>menu</nav><main><h1>Crash on start</h1><p>It crashes.</p></main></body></html>";

    [Fact]
    public async Task Get_AnHtmlPage_ReturnsItsText_WithTheUrlAndTitle()
    {
        _handler.MediaType = "text/html";
        _handler.ResponseBody = HtmlPage;

        var result = await MakePlugin(allowedHosts: [TestHost]).GetAsync($"https://{TestHost}/issues/12");

        Assert.StartsWith($"[HTTP 200 OK] https://{TestHost}/issues/12 (HTML page", result);
        Assert.Contains("Title: Issue 12", result);
        Assert.Contains("# Crash on start", result);
        Assert.Contains("It crashes.", result);
        Assert.DoesNotContain("tracker()", result);
        Assert.DoesNotContain("menu", result);
    }

    [Fact]
    public async Task Get_RawTrue_ReturnsTheMarkup()
    {
        _handler.MediaType = "text/html";
        _handler.ResponseBody = HtmlPage;

        var result = await MakePlugin(allowedHosts: [TestHost]).GetAsync($"https://{TestHost}/issues/12", raw: true);

        Assert.Equal(HtmlPage, result);
    }

    [Fact]
    public async Task Get_ALongPage_IsCut_AndSaysHowMuch()
    {
        _handler.MediaType = "text/html";
        _handler.ResponseBody = "<main><p>" + new string('x', HttpPlugin.MaxPageChars + 500) + "</p></main>";

        var result = await MakePlugin(allowedHosts: [TestHost]).GetAsync($"https://{TestHost}/big");

        Assert.Contains($"[page cut at {HttpPlugin.MaxPageChars:N0} of {HttpPlugin.MaxPageChars + 500:N0} characters]", result);
    }

    [Fact]
    public async Task Get_Json_IsUnchanged()
    {
        _handler.MediaType = "application/json";
        _handler.ResponseBody = "{\"html\":\"<p>x</p>\"}";

        Assert.Equal("{\"html\":\"<p>x</p>\"}", await MakePlugin(allowedHosts: [TestHost]).GetAsync($"https://{TestHost}/x"));
    }

    /// <summary>
    /// Intercepts every outgoing <see cref="HttpRequestMessage"/> and returns a canned
    /// 200 OK response. No actual network traffic is generated.
    /// </summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string ResponseBody   { get; set; } = "fake body";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string MediaType      { get; set; } = "text/plain";

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(ResponseBody, System.Text.Encoding.UTF8, MediaType),
            });
        }
    }
}
