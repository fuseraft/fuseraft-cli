using fuseraft.Infrastructure.Acp;
using System.ComponentModel;
using System.Text;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Acp;

/// <summary>Settings for <c>fuseraft acp</c>: the ones passed on to each session's REPL.</summary>
public sealed class AcpSettings : CommandSettings
{
    [CommandOption("--model <id>")]
    [Description("Model for every session, instead of the configured default.")]
    public string? Model { get; init; }

    [CommandOption("--plugins <list>")]
    [Description("Comma-separated optional plugins to enable, as for fuseraft repl.")]
    public string? Plugins { get; init; }

    [CommandOption("--yolo")]
    [Description("No approval prompts and no sandbox, as for fuseraft repl. Not recommended.")]
    public bool Yolo { get; init; }

    [CommandOption("--sandbox <MODE>")]
    [Description("Where shell commands run: path (the default) or container, as for fuseraft repl.")]
    public string? Sandbox { get; init; }

    [CommandOption("--sandbox-network")]
    [Description("Give the shell container a network. Needs --sandbox container.")]
    public bool SandboxNetwork { get; init; }

    [CommandOption("--sandbox-image <IMAGE>")]
    [Description("Image for the shell container. Needs --sandbox container.")]
    public string? SandboxImage { get; init; }

    internal IReadOnlyList<string> ReplArgs()
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(Sandbox))      args.AddRange(["--sandbox", Sandbox]);
        if (SandboxNetwork)                           args.Add("--sandbox-network");
        if (!string.IsNullOrWhiteSpace(SandboxImage)) args.AddRange(["--sandbox-image", SandboxImage]);
        if (!string.IsNullOrWhiteSpace(Model))   args.AddRange(["--model", Model]);
        if (!string.IsNullOrWhiteSpace(Plugins)) args.AddRange(["--plugins", Plugins]);
        if (Yolo) args.Add("--yolo");
        return args;
    }
}

/// <summary>
/// <c>fuseraft acp</c>: an Agent Client Protocol server over stdio, for editors such as Zed and JetBrains IDEs.
/// Each session is a <c>fuseraft repl</c> on the JSON bridge, so it behaves exactly as the VS Code panel does.
/// </summary>
public sealed class AcpCommand : AsyncCommand<AcpSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, AcpSettings settings, CancellationToken cancellationToken)
    {
        // stdout carries only JSON-RPC; anything else written to it would break the client's parser.
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
        var stdin  = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        Console.SetOut(Console.Error);

        var connection = new AcpConnection(stdin, stdout);
        await using var agent = new AcpAgent(connection, AcpReplProcess.Launcher(settings.ReplArgs()));
        await connection.RunAsync();
        await connection.DrainAsync(TimeSpan.FromSeconds(2));
        return 0;
    }
}
