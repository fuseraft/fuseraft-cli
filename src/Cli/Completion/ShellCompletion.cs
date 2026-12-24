using System.Xml.Linq;
using fuseraft.Core;

namespace fuseraft.Cli.Completion;

/// <summary>
/// Tab completion from the command model Spectre.Console.Cli reports (<c>fuseraft cli xmldoc</c>), so it can't drift
/// from the commands themselves. A shell's script calls <c>fuseraft __complete &lt;index&gt; &lt;words…&gt;</c>.
/// </summary>
internal static class ShellCompletion
{
    internal sealed record Option(string? Long, string? Short, bool TakesValue);

    internal sealed class Node
    {
        public required string Name { get; init; }
        public List<Node> Children { get; } = [];
        public List<Option> Options { get; } = [];
    }

    public const string Verb = "__complete";
    public static readonly string[] Shells = ["bash", "zsh", "fish", "powershell"];

    /// <summary>The model from Spectre's XML: the root holds the default command's options and every top-level command.</summary>
    public static Node Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = new Node { Name = "fuseraft" };
        foreach (var command in doc.Root!.Elements("Command"))
        {
            if ((string?)command.Attribute("IsDefault") == "true")
                AddOptions(root, command);
            else
                root.Children.Add(Build(command));
        }
        return root;
    }

    private static Node Build(XElement command)
    {
        var node = new Node { Name = (string)command.Attribute("Name")! };
        AddOptions(node, command);
        foreach (var child in command.Elements("Command"))
            node.Children.Add(Build(child));
        return node;
    }

    private static void AddOptions(Node node, XElement command)
    {
        foreach (var option in command.Element("Parameters")?.Elements("Option") ?? [])
        {
            static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Split(',')[0].Trim();
            var kind = (string?)option.Attribute("Kind");
            node.Options.Add(new(Blank((string?)option.Attribute("Long")), Blank((string?)option.Attribute("Short")),
                kind != "flag" && !string.IsNullOrEmpty((string?)option.Attribute("Value"))));
        }
    }

    /// <summary>
    /// The candidates for <c>words[index]</c>, where <c>words[0]</c> is the program. Empty when the shell should fall back to
    /// file names (an option's value, a command's argument).
    /// </summary>
    public static IEnumerable<string> Complete(Node root, IReadOnlyList<string> words, int index)
    {
        var current = index < words.Count ? words[index] : "";
        var node = root;
        for (var i = 1; i < Math.Min(index, words.Count); i++)
        {
            var word = words[i];
            if (word.StartsWith('-'))
            {
                if (!word.Contains('=') && Find(node, word) is { TakesValue: true }) i++;
                continue;
            }
            if (node.Children.FirstOrDefault(c => c.Name == word) is { } child) node = child;
        }

        if (index - 1 >= 1 && index - 1 < words.Count && words[index - 1].StartsWith('-') && !words[index - 1].Contains('=')
            && Find(node, words[index - 1]) is { TakesValue: true })
            return [];

        if (current.StartsWith('-'))
            return node.Options.SelectMany(o => new[] { o.Long is null ? null : "--" + o.Long, o.Short is null ? null : "-" + o.Short })
                .OfType<string>().Append("--help").Distinct()
                .Where(o => o.StartsWith(current, StringComparison.Ordinal)).Order(StringComparer.Ordinal);

        return node.Children.Select(c => c.Name).Where(n => n.StartsWith(current, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
    }

    private static Option? Find(Node node, string word)
    {
        var name = word.TrimStart('-');
        return word.StartsWith("--", StringComparison.Ordinal)
            ? node.Options.FirstOrDefault(o => o.Long == name)
            : node.Options.FirstOrDefault(o => o.Short == name);
    }

    /// <summary>Where this version's model is cached, so a Tab press doesn't build the whole app.</summary>
    public static string CachePath(string version) =>
        Path.Combine(FuseraftPaths.GlobalRoot, "cache", $"completion-{string.Concat(version.Split(Path.GetInvalidFileNameChars()))}.xml");

    /// <summary>Answers a <c>__complete</c> call from the cache; false when there's no cache yet.</summary>
    public static bool TryAnswerFromCache(string[] args, string version, TextWriter output)
    {
        string xml;
        try { xml = File.ReadAllText(CachePath(version)); } catch { return false; }
        return Answer(args, xml, output);
    }

    /// <summary>Prints the candidates for a <c>__complete &lt;index&gt; &lt;words…&gt;</c> call, one per line.</summary>
    public static bool Answer(string[] args, string xml, TextWriter output)
    {
        Node root;
        try { root = Parse(xml); } catch { return false; }
        if (args.Length < 2 || !int.TryParse(args[1], out var index)) return true;
        foreach (var candidate in Complete(root, args[2..], index)) output.WriteLine(candidate);
        return true;
    }

    public static void Save(string version, string xml)
    {
        try
        {
            var path = CachePath(version);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, xml);
        }
        catch { }
    }

    /// <summary>The script to load in <paramref name="shell"/>; null for a shell we don't know.</summary>
    public static string? Script(string shell) => shell switch
    {
        "bash" => """
            # fuseraft completion for bash. Load it with: eval "$(fuseraft completion bash)"
            _fuseraft() {
                local IFS=$'\n'
                COMPREPLY=($(fuseraft __complete "$COMP_CWORD" "${COMP_WORDS[@]}" 2>/dev/null))
            }
            complete -o default -o bashdefault -F _fuseraft fuseraft
            """,
        "zsh" => """
            #compdef fuseraft
            # fuseraft completion for zsh. Load it with: source <(fuseraft completion zsh)
            _fuseraft() {
                local -a candidates
                candidates=("${(@f)$(fuseraft __complete $((CURRENT - 1)) "${words[@]}" 2>/dev/null)}")
                if [[ -n "${candidates[1]}" ]]; then compadd -a candidates; else _files; fi
            }
            compdef _fuseraft fuseraft
            """,
        "fish" => """
            # fuseraft completion for fish. Load it with: fuseraft completion fish | source
            function __fuseraft_complete
                set -l words (commandline -opc) (commandline -ct)
                fuseraft __complete (math (count $words) - 1) $words 2>/dev/null
            end
            complete -c fuseraft -f -a '(__fuseraft_complete)'
            """,
        "powershell" => """
            # fuseraft completion for PowerShell. Load it with: fuseraft completion powershell | Out-String | Invoke-Expression
            Register-ArgumentCompleter -Native -CommandName fuseraft -ScriptBlock {
                param($wordToComplete, $commandAst, $cursorPosition)
                $words = @($commandAst.CommandElements | Where-Object { $_.Extent.StartOffset -lt $cursorPosition } | ForEach-Object { $_.ToString() })
                if ($wordToComplete -eq '') { $words += '' }
                $index = $words.Count - 1
                fuseraft __complete $index @words 2>$null | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
                }
            }
            """,
        _ => null,
    };
}
