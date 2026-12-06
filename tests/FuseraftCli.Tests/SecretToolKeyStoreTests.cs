using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

public sealed class SecretToolKeyStoreTests
{
    [Fact]
    public void ParseSearchAccounts_ReadsAccountLinesOnly_NeverTheSecret()
    {
        // secret-tool search prints each item's path, label and secret on stdout and its attributes on stderr.
        const string output = """
            [/org/freedesktop/secrets/collection/login/17]
            label = fuseraft API key
            secret = sk-live-123
            created = 2026-11-01 10:00:00
            [/org/freedesktop/secrets/collection/login/10]
            label = fuseraft API key
            secret = {"access_token":"t"}

            attribute.account = provider:https://api.x.ai:443
            attribute.service = fuseraft-cli
            attribute.account = mcp-oauth-LiveOAuth-1fcb1e31
            attribute.service = fuseraft-cli
            """;

        var accounts = SecretToolKeyStore.ParseSearchAccounts(output);

        Assert.Equal(["provider:https://api.x.ai:443", "mcp-oauth-LiveOAuth-1fcb1e31"], accounts);
        Assert.DoesNotContain(accounts, a => a.Contains("sk-live"));
    }

    [Fact]
    public void ParseSearchAccounts_IsEmptyWhenNothingMatched() =>
        Assert.Empty(SecretToolKeyStore.ParseSearchAccounts(""));

    [Fact]
    public async Task A_lookup_that_never_answers_is_stopped_and_reported()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir    = Directory.CreateTempSubdirectory("fuseraft-secret-tool-");
        var script = Path.Combine(dir.FullName, "secret-tool");
        // A locked keyring: the lookup waits on an unlock prompt nobody answers.
        File.WriteAllText(script, "#!/bin/sh\nsleep 60\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var store = new SecretToolKeyStore(program: script, timeout: TimeSpan.FromMilliseconds(300));

            var ex = await Assert.ThrowsAsync<TimeoutException>(() => store.RetrieveAsync("provider:https://example.test:443"));

            Assert.Contains("keyring is locked", ex.Message);
            await Task.Delay(200);
            Assert.False(Running(script), "the hung lookup was left running");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static bool Running(string script) =>
        Directory.EnumerateDirectories("/proc").Any(d =>
        {
            try { return File.ReadAllText(Path.Combine(d, "cmdline")).Contains(script); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        });
}
