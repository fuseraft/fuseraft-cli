using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Commands;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Storage;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands;

public sealed class DoctorSettings : CommandSettings
{
    [CommandOption("--offline")]
    [Description("Don't contact the model's endpoint")]
    public bool Offline { get; set; }

    [CommandOption("--json")]
    [Description("Print the checks as JSON")]
    public bool Json { get; set; }
}

/// <summary>Checks what a chat needs: settings, model, key, endpoint, tools on PATH, hooks, MCP servers, skills and commands.</summary>
public sealed class DoctorCommand : AsyncCommand<DoctorSettings>
{
    internal enum Level { Ok, Info, Warn, Fail }

    internal sealed record Check(string Name, Level Level, string Detail, string? Fix = null);

    private static readonly HttpClient Http = new(fuseraft.Infrastructure.Http.KeyGatewayHandler.Wrap(new SocketsHttpHandler())) { Timeout = TimeSpan.FromSeconds(10) };

    public override async Task<int> ExecuteAsync(CommandContext context, DoctorSettings settings, CancellationToken cancellationToken)
    {
        var checks = await RunChecksAsync(Directory.GetCurrentDirectory(), settings.Offline, cancellationToken);
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = checks.All(c => c.Level != Level.Fail),
                checks = checks.Select(c => new { name = c.Name, level = c.Level.ToString().ToLowerInvariant(), detail = c.Detail, fix = c.Fix }),
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        else
        {
            foreach (var c in checks)
            {
                var (mark, color) = c.Level switch
                {
                    Level.Ok => ("✓", "green"), Level.Info => ("·", "dim"), Level.Warn => ("!", "yellow"), _ => ("✗", "red"),
                };
                AnsiConsole.MarkupLine($"[{color}]{mark}[/] [bold]{Markup.Escape(c.Name)}[/]  {Markup.Escape(c.Detail)}");
                if (c.Fix is not null) AnsiConsole.MarkupLine($"    [dim]→ {Markup.Escape(c.Fix)}[/]");
            }
            var fails = checks.Count(c => c.Level == Level.Fail);
            var warns = checks.Count(c => c.Level == Level.Warn);
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(fails > 0 ? $"[red]{fails} problem(s)[/]{(warns > 0 ? $", {warns} warning(s)" : "")}."
                : warns > 0 ? $"[yellow]{warns} warning(s)[/], nothing blocking." : "[green]Everything checks out.[/]");
        }
        return checks.Any(c => c.Level == Level.Fail) ? 1 : 0;
    }

    internal static async Task<List<Check>> RunChecksAsync(string cwd, bool offline, CancellationToken ct)
    {
        var checks = new List<Check>();
        var version = typeof(DoctorCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        checks.Add(new("fuseraft", Level.Info, $"{version.Split('+')[0]} on .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}"));

        // Settings
        var path = UserConfigStore.ConfigPath;
        UserConfig? cfg = null;
        try { cfg = UserConfigStore.Load().Config; } catch (Exception ex) { checks.Add(new("Settings", Level.Fail, $"{path}: {ex.Message}", "Fix the file, or move it aside and run fuseraft repl to set one up.")); }
        if (cfg is null && !checks.Any(c => c.Name == "Settings"))
            checks.Add(File.Exists(path)
                ? new("Settings", Level.Fail, $"{path} isn't valid JSON.", "Fix the file, or move it aside and run fuseraft repl to set one up.")
                : new("Settings", Level.Fail, $"No settings at {path}.", "Run fuseraft repl in a terminal to set up a model."));
        else if (cfg is not null)
            checks.Add(new("Settings", Level.Ok, path));

        checks.Add(Writable(FuseraftPaths.GlobalRoot));

        // Model, key, endpoint
        var keyStore = ApiKeyStoreFactory.Create();
        checks.Add(keyStore.IsAvailable
            ? new("Keychain", Level.Ok, keyStore.StoreName)
            : new("Keychain", Level.Warn, "No OS keychain: a key has to come from an environment variable.",
                OperatingSystem.IsLinux() ? "Install libsecret's secret-tool, or set provider.apiKeyEnvVar." : "Set provider.apiKeyEnvVar."));

        if (cfg is not null)
        {
            if (string.IsNullOrWhiteSpace(cfg.ModelId))
                checks.Add(new("Model", Level.Fail, "No model is set.", "fuseraft settings set provider.model <id>, or run fuseraft repl to set one up."));
            else
            {
                checks.Add(new("Model", Level.Ok, $"{cfg.ModelId}" + (string.IsNullOrWhiteSpace(cfg.Provider) ? "" : $" ({cfg.Provider})")
                    + (string.IsNullOrWhiteSpace(cfg.Endpoint) ? "" : $" at {cfg.Endpoint}")));
                var keyError = await ReplCommand.TryLoadKeyAsync(keyStore, cfg);
                var (keyCheck, key) = KeyCheck(cfg, keyError);
                checks.Add(keyCheck);
                if (!offline && keyCheck.Level != Level.Fail)
                    checks.Add(await ProbeAsync(cfg, key, ct));
            }
        }

        // Tools the agent reaches for
        checks.Add(OnPath("git") is { } git ? new("git", Level.Ok, git) : new("git", Level.Warn, "Not found on PATH: the Git tools and /review, /diff won't work.", "Install git."));
        checks.Add(OperatingSystem.IsWindows()
            ? (OnPath("pwsh") ?? OnPath("powershell")) is { } ps ? new("Shell", Level.Ok, ps) : new("Shell", Level.Fail, "Neither pwsh nor powershell is on PATH.", "Install PowerShell 7.")
            : (OnPath("bash") ?? OnPath("sh")) is { } sh ? new("Shell", Level.Ok, sh) : new("Shell", Level.Fail, "Neither bash nor sh is on PATH."));

        if (string.Equals(cfg?.Repl?.Sandbox, "container", StringComparison.OrdinalIgnoreCase))
        {
            var wanted = cfg!.Repl!.SandboxRuntime;
            var runtime = !string.IsNullOrWhiteSpace(wanted) ? OnPath(wanted) : OnPath("podman") ?? OnPath("docker");
            checks.Add(runtime is not null
                ? new("Container sandbox", Level.Ok, runtime)
                : new("Container sandbox", Level.Fail, $"repl.sandbox is container but {(string.IsNullOrWhiteSpace(wanted) ? "neither podman nor docker" : wanted)} is on PATH.", "Install podman or docker, or fuseraft settings set repl.sandbox path."));
        }

        if (string.Equals(cfg?.Repl?.Sandbox, "os", StringComparison.OrdinalIgnoreCase))
            checks.Add(fuseraft.Infrastructure.Plugins.OsSandbox.Unavailable() is { } osMissing
                ? new("OS sandbox", Level.Fail, osMissing.Replace("--sandbox os", "repl.sandbox os"), "Install it, or fuseraft settings set repl.sandbox path.")
                : new("OS sandbox", Level.Ok, OperatingSystem.IsMacOS() ? "/usr/bin/sandbox-exec" : OnPath("bwrap")!));

        // Only the Browser tools need one, and they're optional.
        checks.Add(fuseraft.Infrastructure.Browser.ChromeLocator.Find(cfg?.Browser?.Executable) is { } chrome
            ? new("Browser", Level.Ok, chrome)
            : cfg?.Browser?.Executable is { } missing
                ? new("Browser", Level.Fail, $"browser.executable is {missing}, which doesn't exist.", "Fix it, or fuseraft settings set browser.executable \"\" to look for one.")
                : new("Browser", Level.Info, "No Chrome, Chromium or Edge found; only the optional Browser tools need one.", "npx playwright install chromium"));

        // Things you configured that run programs
        checks.AddRange(HookChecks(cfg?.Hooks));
        checks.AddRange(McpChecks(cfg?.McpServers));
        checks.AddRange(LspChecks(cfg?.Lsp));

        // Project
        var instructions = ProjectInstructions.Files(cwd, cfg?.Instructions);
        checks.Add(instructions.Count > 0
            ? new("Project instructions", Level.Ok, string.Join(", ", instructions.Select(f => Path.GetRelativePath(cwd, f))))
            : new("Project instructions", Level.Info, "None here.", "Run /init in a chat to write an AGENTS.md."));

        var commands = CustomCommandLoader.Load(CustomCommandLoader.DefaultSearchDirs(cwd), ReplCommands.BuiltInNames);
        checks.Add(commands.Problems.Count > 0
            ? new("Custom commands", Level.Warn, $"{commands.Commands.Count} loaded; " + string.Join("; ", commands.Problems))
            : new("Custom commands", commands.Commands.Count > 0 ? Level.Ok : Level.Info, commands.Commands.Count > 0 ? $"{commands.Commands.Count}: " + string.Join(", ", commands.Commands.Select(c => "/" + c.Name)) : "None."));

        if (cfg?.Prices is null && cfg?.ModelId is { Length: > 0 } model && fuseraft.Infrastructure.Chat.ModelPricing.Find(model, null) is null)
            checks.Add(new("Prices", Level.Info, $"No price for {model}, so cost isn't shown.", "Add it under \"prices\" in settings.json (USD per million tokens)."));
        return checks;
    }

    internal static (Check Check, string? Key) KeyCheck(UserConfig cfg, string? keychainError)
    {
        if (keychainError is not null)
            return (new("API key", Level.Fail, $"The keychain didn't answer: {keychainError}", "Unlock your keyring, then try again."), null);
        var local = cfg.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase) || LocalEndpoint.IsLocal(cfg.Endpoint);
        var envVar = cfg.ApiKeyEnvVar.Trim();
        var fromEnv = envVar.Length > 0 ? Environment.GetEnvironmentVariable(envVar) : null;
        if (!string.IsNullOrEmpty(cfg.ApiKey)) return (new("API key", Level.Ok, "Stored in the keychain."), cfg.ApiKey);
        if (!string.IsNullOrEmpty(fromEnv)) return (new("API key", Level.Ok, $"From {envVar}."), fromEnv);
        if (local) return (new("API key", Level.Ok, "Not needed for a local model."), null);
        return (new("API key", Level.Fail, envVar.Length > 0 ? $"None stored, and {envVar} isn't set." : "None stored.",
            "FUSERAFT_API_KEY=<key> fuseraft keychain --set, or set the variable named by provider.apiKeyEnvVar."), null);
    }

    private static async Task<Check> ProbeAsync(UserConfig cfg, string? key, CancellationToken ct)
    {
        var model = ReplFactory.BuildModelConfig(cfg.ModelId, cfg);
        using var request = ApiKeyValidator.BuildProbe(model, key ?? "none");
        if (request is null) return new("Endpoint", Level.Warn, "Couldn't work out the model's endpoint to check it.");
        foreach (var (name, value) in cfg.Headers) request.Headers.TryAddWithoutValidation(name, value);
        var origin = request.RequestUri!.GetLeftPart(UriPartial.Authority);
        try
        {
            using var response = await Http.SendAsync(request, ct);
            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new("Endpoint", Level.Fail, $"{origin} rejected the key (HTTP {(int)response.StatusCode}).", "Check the key is current: fuseraft keychain --set with a new one."),
                _ when response.IsSuccessStatusCode => new("Endpoint", Level.Ok, $"{origin} accepted the key."),
                // Some gateways don't serve /v1/models; reaching them is still worth knowing.
                _ => new("Endpoint", Level.Warn, $"{origin} answered HTTP {(int)response.StatusCode} to GET /v1/models; chat may still work."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new("Endpoint", Level.Fail, $"Couldn't reach {origin}: {ex.Message}", "Check the endpoint, your network, or a proxy (HTTPS_PROXY).");
        }
    }

    private static Check Writable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".doctor-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return new("Home folder", Level.Ok, dir);
        }
        catch (Exception ex)
        {
            return new("Home folder", Level.Fail, $"Can't write to {dir}: {ex.Message}", "Fix its permissions, or point FUSERAFT_HOME somewhere writable.");
        }
    }

    internal static IEnumerable<Check> HookChecks(HooksConfig? hooks)
    {
        if (hooks is null || hooks.IsEmpty) yield break;
        var all = new (string Event, List<HookCommand>? List)[]
        {
            ("preToolUse", hooks.PreToolUse), ("postToolUse", hooks.PostToolUse), ("turnEnd", hooks.TurnEnd),
            ("approvalRequested", hooks.ApprovalRequested), ("userPromptSubmit", hooks.UserPromptSubmit),
            ("sessionStart", hooks.SessionStart), ("sessionEnd", hooks.SessionEnd), ("preCompact", hooks.PreCompact),
            ("subagentStop", hooks.SubagentStop),
        };
        foreach (var (evt, list) in all)
            foreach (var hook in list ?? [])
            {
                var program = hook.Command.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(program))
                    yield return new($"Hook {evt}", Level.Fail, "Has no command.");
                else if (Resolve(program) is null)
                    yield return new($"Hook {evt}", Level.Fail, $"{program} isn't on PATH or doesn't exist.", "Fix the hook's command in settings.json.");
                else
                    yield return new($"Hook {evt}", Level.Ok, string.Join(' ', hook.Command));
            }
    }

    internal static IEnumerable<Check> McpChecks(List<McpServerConfig>? servers)
    {
        foreach (var server in servers ?? [])
        {
            var name = $"MCP {server.Name}";
            if (server.Enabled == false) { yield return new(name, Level.Info, "Disabled."); continue; }
            if (!string.IsNullOrWhiteSpace(server.Url)) { yield return new(name, Level.Ok, server.Url!); continue; }
            if (string.IsNullOrWhiteSpace(server.Command)) { yield return new(name, Level.Fail, "No command or url."); continue; }
            yield return Resolve(server.Command!) is { } found
                ? new(name, Level.Ok, found)
                : new(name, Level.Fail, $"{server.Command} isn't on PATH.", $"Install it, or fix mcpServers.{server.Name}.command.");
        }
    }

    internal static IEnumerable<Check> LspChecks(LspConfig? lsp)
    {
        foreach (var (languages, command) in lsp?.Servers ?? [])
        {
            var name = $"LSP {languages}";
            if (command is not { Count: > 0 }) { yield return new(name, Level.Fail, "No command.", $"Set lsp.servers.{languages} to the command that starts the server."); continue; }
            yield return Resolve(command[0]) is { } found
                ? new(name, Level.Ok, string.Join(' ', [found, .. command.Skip(1)]))
                : new(name, Level.Fail, $"{command[0]} isn't on PATH.", $"Install it, or fix lsp.servers.{languages}.");
        }
    }

    private static string? Resolve(string program) =>
        program.Contains('/') || program.Contains('\\')
            ? File.Exists(Environment.ExpandEnvironmentVariables(program.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), program.TrimStart('~', '/')) : program)) ? program : null
            : OnPath(program);

    internal static string? OnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;
        var names = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';').Select(e => name + e.ToLowerInvariant()).Prepend(name).ToArray()
            : [name];
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var candidate in names)
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full)) return full;
            }
        return null;
    }
}
