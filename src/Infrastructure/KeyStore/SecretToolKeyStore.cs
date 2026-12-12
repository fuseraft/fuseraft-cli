using System.Diagnostics;

namespace fuseraft.Infrastructure.KeyStore;

// Linux: GNOME Keyring / libsecret via the secret-tool CLI.
internal sealed class SecretToolKeyStore(string service = "fuseraft-cli", string program = "secret-tool", TimeSpan? timeout = null) : IApiKeyStore
{
    private readonly string _service = service;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(15);

    public string StoreName => "GNOME Keyring (secret-tool)";

    public bool IsAvailable => _available ??= CheckAvailable();
    private bool? _available;

    public async Task<string?> RetrieveAsync(string account = "default")
    {
        var (exit, stdout, _) = await RunAsync(null, "lookup", "service", _service, "account", account);
        return exit == 0 && !string.IsNullOrEmpty(stdout) ? stdout.Trim() : null;
    }

    public async Task StoreAsync(string apiKey, string account = "default")
    {
        int exit; string stderr;
        try
        {
            (exit, _, stderr) = await RunAsync(apiKey, "store", "--label", "\"fuseraft API key\"", "service", _service, "account", account);
        }
        catch (TimeoutException ex) { throw new KeyStoreUnavailableException(ex.Message); }
        if (exit != 0)
            throw new KeyStoreUnavailableException(
                $"Your keyring refused the key ({stderr.Trim()}). Check that a Secret Service keyring (GNOME Keyring or KWallet) " +
                "is running and has a default collection, unlock it, and try again.");
    }

    public async Task DeleteAsync(string account = "default")
    {
        await RunAsync(null, "clear", "service", _service, "account", account);
    }

    public async Task<IReadOnlyList<string>> ListAccountsAsync()
    {
        // --unlock so entries in a locked keyring are listed too, not silently missed.
        var (exit, stdout, stderr) = await RunAsync(null, "search", "--all", "--unlock", "service", _service);
        if (exit != 0) throw new InvalidOperationException($"secret-tool search failed: {stderr.Trim()}");
        return ParseSearchAccounts(stdout + "\n" + stderr);
    }

    /// <summary>
    /// The <c>attribute.account</c> values in <c>secret-tool search</c> output. It prints attributes on stderr and each
    /// secret on stdout, so both streams are passed in; only account lines are read.
    /// </summary>
    internal static IReadOnlyList<string> ParseSearchAccounts(string output)
    {
        const string Prefix = "attribute.account = ";
        return output.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(l => l[Prefix.Length..])
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static bool CheckAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("secret-tool", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
            });
            return p?.WaitForExit(3000) == true;
        }
        catch { return false; }
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo(program, string.Join(' ', args))
        {
            RedirectStandardInput  = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        using var p   = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start secret-tool.");
        using var cts = new CancellationTokenSource(_timeout);
        try
        {
            if (stdin is not null)
            {
                await p.StandardInput.WriteAsync(stdin.AsMemory(), cts.Token);
                p.StandardInput.Close();
            }
            // Read stdout and stderr concurrently to prevent pipe-buffer deadlocks.
            var stdoutTask = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = p.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (OperationCanceledException)
        {
            // A locked keyring holds the lookup open on an unlock prompt; left running, each attempt adds another.
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException(
                $"The keychain didn't answer within {_timeout.TotalSeconds:0} seconds. If your login keyring is locked, unlock it and try again.");
        }
        catch (IOException) when (p.HasExited)
        {
            // It exited before reading its input; the exit code and stderr say why.
            await p.WaitForExitAsync(CancellationToken.None);
            return (p.ExitCode, await p.StandardOutput.ReadToEndAsync(), await p.StandardError.ReadToEndAsync());
        }
    }
}
