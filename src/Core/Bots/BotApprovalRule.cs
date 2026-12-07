namespace fuseraft.Core.Bots;

/// <summary>One approval the REPL asked for during a wake, in the shape the bridge sends it.</summary>
/// <param name="Kind"><c>shell_command</c>, <c>tool_action</c> or <c>file_write</c>.</param>
/// <param name="Plugin">The plugin asking (<c>Git</c>, <c>FileSystem</c>, <c>MCP github</c>); null for a shell command.</param>
/// <param name="Action">The tool, such as <c>git_commit</c> or <c>write_file</c>; null for a shell command.</param>
/// <param name="Subject">The command, path or detail the request is about.</param>
public sealed record BotApprovalRequest(string Kind, string? Plugin, string? Action, string Subject)
{
    /// <summary>One line naming what was asked, for the inbox and the run log.</summary>
    public string Describe() => Kind switch
    {
        "shell_command" => $"run `{Subject}`",
        "file_write"    => $"{Action} {Subject}",
        _               => string.IsNullOrWhiteSpace(Subject) ? $"{Action}" : $"{Action} ({Subject})",
    };

    /// <summary>
    /// The narrowest rule that would allow this request, offered when it's approved "always". Null for a
    /// command that chains or redirects, which no prefix rule allows: it can only be approved once.
    /// </summary>
    public string? SuggestedRule() => Kind == "shell_command"
        ? BotApprovalRule.IsSimpleCommand(Subject) ? $"shell: {BotApprovalRule.CommandHead(Subject)}" : null
        : Action ?? Plugin ?? Kind;
}

/// <summary>
/// An entry of a bot's <c>approvals.allow</c>. Three forms: <c>shell</c> (any command),
/// <c>shell: &lt;prefix&gt;</c> (a command that is the prefix, or the prefix followed by arguments,
/// and chains nothing else on) and a tool or plugin name (<c>write_file</c>, <c>git_commit</c>,
/// <c>Git</c>, <c>MCP github</c>).
/// </summary>
public sealed record BotApprovalRule(string? ShellPrefix, bool AnyShell, string? Name, string? PathGlob = null)
{
    /// <summary>
    /// Parses a rule. With <paramref name="paths"/>, as for <c>deny</c> and <c>ask</c>, a fourth form is accepted:
    /// <c>path: &lt;glob&gt;</c>, a file the file tools write, move or delete (<c>infra/**</c>, <c>**/*.tf</c>).
    /// </summary>
    public static BotApprovalRule? Parse(string raw, bool paths = false)
    {
        var text = raw.Trim();
        if (text.Length == 0) return null;
        var pathColon = text.IndexOf(':');
        if (paths && pathColon > 0 && text[..pathColon].Trim().Equals("path", StringComparison.OrdinalIgnoreCase))
        {
            var glob = text[(pathColon + 1)..].Trim();
            return glob.Length == 0 ? null : new BotApprovalRule(null, false, null, glob);
        }
        if (text.Equals("shell", StringComparison.OrdinalIgnoreCase) || text.Equals("shell_run", StringComparison.OrdinalIgnoreCase))
            return new BotApprovalRule(null, true, null);

        var colon = text.IndexOf(':');
        if (colon > 0 && text[..colon].Trim().Equals("shell", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = NormalizeSpace(text[(colon + 1)..]);
            return prefix.Length == 0 || !IsSimpleCommand(prefix) ? null : new BotApprovalRule(prefix, false, null);
        }
        return text.Any(char.IsWhiteSpace) && !text.StartsWith("MCP ", StringComparison.OrdinalIgnoreCase)
            ? null
            : new BotApprovalRule(null, false, text);
    }

    public bool Allows(BotApprovalRequest request)
    {
        if (PathGlob is not null) return false;
        if (request.Kind == "shell_command")
        {
            if (AnyShell) return true;
            if (ShellPrefix is null) return false;
            var command = NormalizeSpace(request.Subject);
            if (!IsSimpleCommand(command)) return false;
            return command.Equals(ShellPrefix, StringComparison.Ordinal)
                || command.StartsWith(ShellPrefix + " ", StringComparison.Ordinal);
        }
        if (Name is null) return false;
        return Name.Equals(request.Action, StringComparison.OrdinalIgnoreCase)
            || Name.Equals(request.Plugin, StringComparison.OrdinalIgnoreCase);
    }

    public static bool AnyAllows(IEnumerable<string> rules, BotApprovalRequest request) =>
        rules.Select(r => Parse(r)).Any(r => r is not null && r.Allows(request));

    /// <summary>A program that runs whatever code its arguments hold.</summary>
    internal static bool IsInterpreter(string program) => Interpreters.Contains(program);

    /// <summary>The rule as it's written in a bot file.</summary>
    public override string ToString() =>
        PathGlob is not null ? $"path: {PathGlob}" : AnyShell ? "shell" : ShellPrefix is not null ? $"shell: {ShellPrefix}" : Name ?? "";

    // Programs that run whatever code their arguments hold: allowing one with any arguments allows anything.
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "ksh", "fish", "cmd", "pwsh", "powershell", "python", "python3", "py", "node", "deno", "bun",
        "ruby", "perl", "php", "lua", "env", "xargs", "eval", "exec", "sudo", "doas", "su", "nohup", "timeout", "nice", "time",
        "watch", "ssh", "docker", "podman", "kubectl", "npx", "uvx", "pipx", "busybox", "osascript", "wsl", "start", "invoke-expression", "iex",
    };

    /// <summary>
    /// The rule lets the bot run any code: <c>shell</c>, or a prefix that is a shell or interpreter on its own
    /// (<c>shell: python</c>) or with its code flag (<c>shell: bash -c</c>). Said when the bot is set up and enabled.
    /// </summary>
    public bool RunsAnyCode
    {
        get
        {
            if (AnyShell) return true;
            if (ShellPrefix is null) return false;
            var words   = ShellPrefix.Split(' ');
            var program = Path.GetFileNameWithoutExtension(words[0].Trim('"', '\''));
            return Interpreters.Contains(program) &&
                   (words.Length == 1 || words[1] is "-c" or "-e" or "/c" or "/k" or "-Command" or "-command" or "-EncodedCommand" or "--eval" or "-");
        }
    }

    /// <summary>
    /// A command with nothing chained, piped, substituted or redirected: the only kind a prefix rule allows. Read as
    /// the shell reads it, so <c>--logger "console;verbosity=normal"</c> is one argument: inside single quotes nothing
    /// is special, and inside double quotes only substitution (<c>$(…)</c>, backticks) still runs anything.
    /// </summary>
    public static bool IsSimpleCommand(string command) => IsSimpleCommand(command, OperatingSystem.IsWindows());

    // cmd.exe and PowerShell, which run a Windows bot's commands, read quotes differently from sh and from each other: cmd
    // has no single quotes and no \" escape, and PowerShell runs (…) and @(…) in an argument and ends a command at \;. So on
    // Windows none of their special characters may appear anywhere, quoted or not.
    private const string WindowsSpecial = "&|<>^%;()@$`'!{}[]\r\n";

    public static bool IsSimpleCommand(string command, bool windows)
    {
        if (windows) return command.IndexOfAny(WindowsSpecial.ToCharArray()) < 0 && command.Count(c => c == '"') % 2 == 0;
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c is '\n' or '\r') return false;
            if (quote == '\'')
            {
                if (c == '\'') quote = '\0';
                continue;
            }
            if (c == '\\')
            {
                i++;
                if (i < command.Length && command[i] is '\n' or '\r') return false;
                continue;
            }
            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '(')) return false;
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                continue;
            }
            if (c is '\'' or '"') quote = c;
            else if (c is ';' or '|' or '&' or '<' or '>') return false;
        }
        return quote == '\0';
    }

    /// <summary>The program and its first argument (<c>dotnet test</c>), the usual unit a person means to allow.</summary>
    internal static string CommandHead(string command)
    {
        var words = NormalizeSpace(command).Split(' ');
        return string.Join(' ', words.Take(words.Length > 1 && !words[1].StartsWith('-') ? 2 : 1));
    }

    private static string NormalizeSpace(string s) =>
        string.Join(' ', s.Trim().Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
}
