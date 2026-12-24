using System.Net;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Browser;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class BrowserPluginTests
{
    private static BrowserHostPolicy Policy(bool localhost, params string[] resolvesTo) =>
        new(localhost, _ => Task.FromResult(resolvesTo.Select(IPAddress.Parse).ToArray()));

    [Theory]
    [InlineData("https://example.com/", false, null)]
    [InlineData("file:///etc/passwd", false, "only http and https")]
    [InlineData("chrome://settings", false, "only http and https")]
    [InlineData("http://localhost:3000/", false, "browser.allowLocalhost")]
    [InlineData("http://127.0.0.1:3000/", false, "loopback")]
    [InlineData("http://localhost:3000/", true, null)]
    [InlineData("http://[::1]:3000/", true, null)]
    [InlineData("http://app.localhost/", true, null)]
    [InlineData("http://10.0.0.1/", true, "private")]
    [InlineData("http://192.168.1.5/", true, "private")]
    [InlineData("http://169.254.169.254/latest/meta-data", true, "private")]
    [InlineData("http://100.64.0.1/", false, "private")]
    [InlineData("http://0.0.0.0:8080/", true, "private")]
    [InlineData("http://[fd00::1]/", false, "private")]
    [InlineData("about:blank", false, null)]
    [InlineData("data:text/html,hi", false, null)]
    public async Task Policy_AllowsPublicHosts_AndLocalhostOnlyWhenAsked(string url, bool localhost, string? denial)
    {
        var result = await Policy(localhost, "93.184.216.34").CheckAsync(url);
        if (denial is null) Assert.Null(result);
        else Assert.Contains(denial, result);
    }

    [Fact]
    public async Task Policy_ChecksWhatANameResolvesTo()
    {
        Assert.Contains("private", await Policy(true, "10.1.2.3").CheckAsync("http://intranet.example/"));
        Assert.Contains("private", await Policy(true, "93.184.216.34", "10.1.2.3").CheckAsync("http://rebind.example/"));
        Assert.Null(await Policy(true, "127.0.0.1").CheckAsync("http://dev.example/"));
        Assert.Contains("loopback", await Policy(false, "127.0.0.1").CheckAsync("http://dev.example/"));
        Assert.Contains("doesn't resolve", await Policy(false).CheckAsync("http://nowhere.example/"));
    }

    [Fact]
    public void Playwright_PrefersTheNewestHeadlessShell()
    {
        var cache = Directory.CreateTempSubdirectory("fuseraft-pw-").FullName;
        try
        {
            var (shell, full) = OperatingSystem.IsWindows()
                ? ("chrome-headless-shell-win64/chrome-headless-shell.exe", "chrome-win64/chrome.exe")
                : OperatingSystem.IsMacOS()
                ? ("chrome-headless-shell-mac-arm64/chrome-headless-shell", "chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing")
                : ("chrome-headless-shell-linux64/chrome-headless-shell", "chrome-linux64/chrome");
            foreach (var path in new[] { $"chromium-1300/{full}", $"chromium_headless_shell-1200/{shell}", $"chromium_headless_shell-1226/{shell}", "firefox-1522/firefox" })
            {
                var file = Path.Combine(cache, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "");
            }
            string? Env(string name) => name == "PLAYWRIGHT_BROWSERS_PATH" ? cache : null;
            Assert.Equal(Path.Combine(cache, "chromium_headless_shell-1226", shell), ChromeLocator.Playwright(Env));
            Directory.Delete(Path.Combine(cache, "chromium_headless_shell-1226"), true);
            Directory.Delete(Path.Combine(cache, "chromium_headless_shell-1200"), true);
            Assert.Equal(Path.Combine(cache, "chromium-1300", full), ChromeLocator.Playwright(Env));
        }
        finally { Directory.Delete(cache, true); }
    }

    [Fact]
    public void Locator_UsesTheConfiguredBrowserOnlyIfItExists() =>
        Assert.Null(ChromeLocator.Find("/no/such/chrome"));

    [Fact]
    public async Task Tools_ExplainAMissingBrowser()
    {
        await using var plugin = new BrowserPlugin(new BrowserConfig { Executable = "/no/such/chrome" });
        Assert.Contains("browser.executable is /no/such/chrome", await plugin.Open("https://example.com"));
        Assert.Equal("The browser isn't open.", await plugin.Close());
    }

    [Fact]
    public async Task Open_RefusesBlockedUrlsBeforeStartingABrowser()
    {
        var asked = false;
        await using var plugin = new BrowserPlugin(new BrowserConfig { Executable = ChromeLocator.Find(null) ?? "/no/such/chrome" }, (_, _) => { asked = true; return Task.FromResult(true); });
        var result = await plugin.Open("file:///etc/passwd");
        if (ChromeLocator.Find(null) is null) Assert.Contains("browser.executable", result);
        else Assert.Contains("only http and https", result);
        Assert.False(asked);
    }

    [Fact]
    public void Screenshots_ReachTheModelAsImages()
    {
        var marker = ToolImages.Remember(new DataContent(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 }, "image/png"));
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "browser_screenshot")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Screenshot of http://x/ (1 KB).\n" + marker)]),
        ];
        var sent = ToolImages.WithToolImages(history).ToList();
        Assert.Equal(3, sent.Count);
        Assert.Contains(sent[2].Contents, c => c is DataContent { MediaType: "image/png" });
    }
}
