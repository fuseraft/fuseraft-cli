using System.Diagnostics;

namespace fuseraft.Infrastructure.KeyStore;

// macOS: Keychain via the security CLI.
internal sealed class MacOsKeychainStore : IApiKeyStore
{
    private readonly string _service;

    public MacOsKeychainStore() : this("fuseraft-cli") { }

    internal MacOsKeychainStore(string service) => _service = service;

    public string StoreName => "macOS Keychain";

    public bool IsAvailable => OperatingSystem.IsMacOS();

    public async Task<string?> RetrieveAsync(string account = "default")
    {
        var (exit, stdout, _) = await RunAsync(
            "find-generic-password", "-s", _service, "-a", account, "-w");
        return exit == 0 && !string.IsNullOrEmpty(stdout) ? stdout.Trim() : null;
    }

    public async Task StoreAsync(string apiKey, string account = "default")
    {
        var (exit, _, stderr) = await RunWithInputAsync(StoreCommand(_service, account, apiKey), "-i");
        // `security -i` doesn't reliably report a failed command in its exit code, so read the key back.
        if (exit != 0 || await RetrieveAsync(account) != apiKey)
            throw new InvalidOperationException($"security store failed: {stderr.Trim()}");
    }

    public async Task DeleteAsync(string account = "default")
    {
        await RunAsync("delete-generic-password", "-s", _service, "-a", account);
    }

    public async Task<IReadOnlyList<string>> ListAccountsAsync()
    {
        // Without -d this prints attributes only: no secrets, and no keychain password prompt.
        var (exit, stdout, stderr) = await RunAsync("dump-keychain");
        if (exit != 0) throw new InvalidOperationException($"security dump-keychain failed: {stderr.Trim()}");
        return ParseDumpAccounts(stdout, _service);
    }

    /// <summary>The <c>acct</c> of every generic-password item whose <c>svce</c> is <paramref name="service"/> in <c>security dump-keychain</c> output.</summary>
    internal static IReadOnlyList<string> ParseDumpAccounts(string dump, string service)
    {
        var accounts = new List<string>();
        string? account = null, itemService = null;
        var generic = false;

        void Flush()
        {
            if (generic && itemService == service && !string.IsNullOrEmpty(account) && !accounts.Contains(account))
                accounts.Add(account);
            account = itemService = null;
            generic = false;
        }

        foreach (var raw in dump.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("keychain: ", StringComparison.Ordinal)) { Flush(); continue; }
            if (line == "class: \"genp\"") generic = true;
            else if (line.StartsWith("\"acct\"<blob>=", StringComparison.Ordinal)) account = Quoted(line);
            else if (line.StartsWith("\"svce\"<blob>=", StringComparison.Ordinal)) itemService = Quoted(line);
        }
        Flush();
        return accounts;

        // `"acct"<blob>="value"`; a value with non-printable bytes is hex instead, and isn't one fuseraft wrote.
        static string? Quoted(string line)
        {
            var eq = line.IndexOf("=\"", StringComparison.Ordinal);
            return eq < 0 || !line.EndsWith('"') ? null : line[(eq + 2)..^1];
        }
    }

    /// <summary>The <c>security -i</c> line that stores the key, hex-encoded, so it never appears in an argument list <c>ps</c> shows.</summary>
    internal static string StoreCommand(string service, string account, string apiKey)
    {
        foreach (var value in new[] { service, account })
            if (value.IndexOfAny(['"', '\\', '\n', '\r']) >= 0)
                throw new ArgumentException($"A Keychain service or account can't contain quotes, backslashes or line breaks: {value}");
        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(apiKey));
        // -U updates the entry if it already exists.
        return $"add-generic-password -U -s \"{service}\" -a \"{account}\" -X {hex}\n";
    }

    private static Task<(int Exit, string Stdout, string Stderr)> RunAsync(params string[] args) =>
        RunWithInputAsync(null, args);

    private static async Task<(int Exit, string Stdout, string Stderr)> RunWithInputAsync(string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo("security")
        {
            RedirectStandardInput  = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p   = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start security.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close();
        }
        // Read stdout and stderr concurrently to prevent pipe-buffer deadlocks.
        var stdoutTask = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = p.StandardError.ReadToEndAsync(cts.Token);
        await Task.WhenAll(stdoutTask, stderrTask);
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
