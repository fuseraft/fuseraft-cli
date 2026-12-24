using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public class WebSearchPluginTests
{
    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            if (request.Content is not null) RequestBody = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static Func<string, string?> Env(params (string Key, string Value)[] vars) =>
        key => vars.FirstOrDefault(v => v.Key == key).Value;

    [Fact]
    public void Resolve_Auto_PrefersBraveThenTavilyThenSearxng()
    {
        var url = new WebSearchConfig { Url = "http://sx/" };
        Assert.Equal("brave",   WebSearchBackend.Resolve(url, Env(("BRAVE_API_KEY", "b"), ("TAVILY_API_KEY", "t")))!.Provider);
        Assert.Equal("tavily",  WebSearchBackend.Resolve(url, Env(("TAVILY_API_KEY", "t")))!.Provider);
        var sx = WebSearchBackend.Resolve(url, Env());
        Assert.Equal("searxng", sx!.Provider);
        Assert.Equal("http://sx", sx.Url);
        Assert.Null(WebSearchBackend.Resolve(null, Env()));
    }

    [Fact]
    public void Resolve_ExplicitProviderNeedsItsKey()
    {
        Assert.Null(WebSearchBackend.Resolve(new WebSearchConfig { Provider = "tavily" }, Env(("BRAVE_API_KEY", "b"))));
        Assert.Null(WebSearchBackend.Resolve(new WebSearchConfig { Provider = "off" }, Env(("BRAVE_API_KEY", "b"))));
        Assert.Contains("TAVILY_API_KEY", WebSearchBackend.Missing(new WebSearchConfig { Provider = "tavily" }));
    }

    [Fact]
    public async Task Brave_SendsKeyAndParsesResults()
    {
        var handler = new FakeHandler(HttpStatusCode.OK,
            """{"web":{"results":[{"title":"A <strong>b</strong>","url":"https://a.test","description":"x &amp; y"}]}}""");
        var plugin = new WebSearchPlugin(new("brave", "KEY", null), new HttpClient(handler));

        var result = await plugin.WebSearchAsync("dotnet 10", 3);

        Assert.Equal("KEY", handler.Request!.Headers.GetValues("X-Subscription-Token").Single());
        Assert.Contains("q=dotnet%2010", handler.Request.RequestUri!.Query);
        Assert.Contains("count=3", handler.Request.RequestUri.Query);
        Assert.Contains("1. A b", result);
        Assert.Contains("https://a.test", result);
        Assert.Contains("x & y", result);
    }

    [Fact]
    public async Task Tavily_PostsQueryWithBearerKey()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """{"results":[{"title":"T","url":"https://t.test","content":"c"}]}""");
        var plugin = new WebSearchPlugin(new("tavily", "TK", null), new HttpClient(handler));

        var result = await plugin.WebSearchAsync("q");

        Assert.Equal("Bearer TK", handler.Request!.Headers.Authorization!.ToString());
        Assert.Contains("\"query\":\"q\"", handler.RequestBody);
        Assert.Contains("https://t.test", result);
    }

    [Fact]
    public async Task Searxng_CapsResults()
    {
        var items = string.Join(",", Enumerable.Range(1, 5).Select(i => $$"""{"title":"r{{i}}","url":"https://r{{i}}.test","content":""}"""));
        var handler = new FakeHandler(HttpStatusCode.OK, $$"""{"results":[{{items}}]}""");
        var plugin = new WebSearchPlugin(new("searxng", null, "http://sx"), new HttpClient(handler));

        var result = await plugin.WebSearchAsync("q", 2);

        Assert.StartsWith("http://sx/search?q=q&format=json", handler.Request!.RequestUri!.ToString());
        Assert.Contains("https://r2.test", result);
        Assert.DoesNotContain("https://r3.test", result);
    }

    [Fact]
    public async Task HttpError_IsReportedNotThrown()
    {
        var plugin = new WebSearchPlugin(new("brave", "K", null), new HttpClient(new FakeHandler(HttpStatusCode.Unauthorized, "bad key")));
        var result = await plugin.WebSearchAsync("q");
        Assert.StartsWith("[ERROR] brave search failed", result);
        Assert.Contains("401", result);
    }

    [Fact]
    public async Task EmptyQueryAndNoResults()
    {
        var plugin = new WebSearchPlugin(new("searxng", null, "http://sx"), new HttpClient(new FakeHandler(HttpStatusCode.OK, """{"results":[]}""")));
        Assert.StartsWith("[ERROR]", await plugin.WebSearchAsync("  "));
        Assert.StartsWith("No results", await plugin.WebSearchAsync("q"));
    }

    [Fact]
    public void Resolve_AnthropicChat_UsesItsOwnSearch_WhenNothingElseIsSet()
    {
        Assert.Equal("anthropic", WebSearchBackend.Resolve(null, Env(), "anthropic")!.Provider);
        Assert.Equal("brave", WebSearchBackend.Resolve(null, Env(("BRAVE_API_KEY", "b")), "anthropic")!.Provider);
        Assert.Null(WebSearchBackend.Resolve(new WebSearchConfig { Provider = "anthropic" }, Env(), "openai"));
    }

    [Fact]
    public void HostedMarker_IsFoundThroughWrappers_AndOnlyForAnthropic()
    {
        AIFunction wrapped = new Wrapper(new Wrapper(new HostedWebSearchFunction()));
        Assert.True(HostedWebSearchFunction.Is(wrapped));
        Assert.False(HostedWebSearchFunction.Is(AIFunctionFactory.Create(() => "", "web_search")));
        Assert.True(HostedWebSearchFunction.Supports("Anthropic"));
        Assert.False(HostedWebSearchFunction.Supports("openai"));
    }

    private sealed class Wrapper(AIFunction inner) : DelegatingAIFunction(inner);

    [Fact]
    public void ToolIsNamedWebSearch() =>
        Assert.Equal("web_search", Assert.Single(PluginRegistry.DescribeTools(typeof(WebSearchPlugin))).Name);
}
