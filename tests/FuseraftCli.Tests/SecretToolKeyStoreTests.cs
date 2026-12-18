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
        // A locked keyring: the lookup waits on an unlock prompt nobody answers.
        var script = FakeSecretTool(dir, "sleep 60\n");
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

    [Fact]
    public async Task Store_passes_the_key_on_stdin_not_the_command_line()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fuseraft-secret-tool-");
        try
        {
            var script = FakeSecretTool(dir, $"cat > '{dir.FullName}/stdin'\necho \"$@\" > '{dir.FullName}/args'\n");
            var store  = new SecretToolKeyStore(program: script);

            await store.StoreAsync("sk-fake-test-key", "provider:https://example.test:443");

            Assert.Equal("sk-fake-test-key", File.ReadAllText(Path.Combine(dir.FullName, "stdin")));
            var args = File.ReadAllText(Path.Combine(dir.FullName, "args"));
            Assert.Contains("account provider:https://example.test:443", args);
            Assert.DoesNotContain("sk-fake", args);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_store_the_keyring_refuses_is_reported_as_unavailable_with_its_reason()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fuseraft-secret-tool-");
        try
        {
            // No default keyring yet: secret-tool exits without reading the key.
            var script = FakeSecretTool(dir, "echo 'secret-tool: Object does not exist at path /org/freedesktop/secrets/collection/login' >&2\nexit 1\n");
            var store  = new SecretToolKeyStore(program: script);

            var ex = await Assert.ThrowsAsync<KeyStoreUnavailableException>(() => store.StoreAsync("sk-fake-test-key"));

            Assert.Contains("collection/login", ex.Message);
            Assert.Contains("default collection", ex.Message);
        }
        finally { dir.Delete(recursive: true); }
    }

    // Written by a child sh, not this process: a write handle here could be inherited by a process another test
    // forks at that moment, and running the script would fail with "Text file busy" until that child execs.
    private static string FakeSecretTool(DirectoryInfo dir, string body)
    {
        var script = Path.Combine(dir.FullName, "secret-tool");
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardInput = true };
        foreach (var arg in new[] { "-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", script })
            psi.ArgumentList.Add(arg);
        using var writer = System.Diagnostics.Process.Start(psi)!;
        writer.StandardInput.Write("#!/bin/sh\n" + body);
        writer.StandardInput.Close();
        writer.WaitForExit();
        Assert.Equal(0, writer.ExitCode);
        return script;
    }

    private static bool Running(string script) =>
        Directory.EnumerateDirectories("/proc").Any(d =>
        {
            try { return File.ReadAllText(Path.Combine(d, "cmdline")).Contains(script); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        });
}
