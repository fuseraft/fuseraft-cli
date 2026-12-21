using System.Text;
using fuseraft.Core;
using fuseraft.Core.Models.Config;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// The instructions a chat starts with: the user's own (<c>~/.fuseraft/AGENTS.md</c> and <c>instructions.text</c>), then
/// the project's instruction file in each folder from the repository's root down to the launch folder.
/// </summary>
internal static class ProjectInstructions
{
    /// <summary>The project's instruction files, root first, as full paths.</summary>
    public static List<string> Files(string cwd, InstructionsConfig? config)
    {
        var names = (config?.FileNames is { Count: > 0 } configured ? configured : [InstructionsConfig.DefaultFileName])
            .Where(n => InstructionsConfig.FileNameProblem(n) is null).ToList();
        var files = new List<string>();
        foreach (var folder in Folders(Path.GetFullPath(cwd)))
            if (names.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists) is { } found)
                files.Add(found);
        return files;
    }

    // From the repository's root down to cwd; just cwd outside a repository.
    private static List<string> Folders(string cwd)
    {
        var chain = new List<string>();
        for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
        {
            chain.Add(dir.FullName);
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                chain.Reverse();
                return chain;
            }
        }
        return [cwd];
    }

    /// <summary>The prompt block, or null when there's nothing to add.</summary>
    public static string? Block(string cwd, InstructionsConfig? config)
    {
        var sb = new StringBuilder();
        var personal = Read(Path.Combine(FuseraftPaths.GlobalRoot, InstructionsConfig.DefaultFileName));
        var text = config?.Text?.Trim();
        if (personal is not null || !string.IsNullOrEmpty(text))
        {
            sb.Append("# Your user's instructions\n\nThey apply to every project; a project's instructions below are more specific.");
            if (personal is not null) sb.Append("\n\n").Append(personal);
            if (!string.IsNullOrEmpty(text)) sb.Append("\n\n").Append(text);
        }

        var files = Files(cwd, config).Select(f => (Path: f, Text: Read(f))).Where(f => f.Text is not null).ToList();
        if (files.Count > 0)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            var root = Path.GetDirectoryName(files[0].Path)!;
            string Shown(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
            var budget = config?.MaxBytes ?? int.MaxValue;
            if (files.Count == 1)
                sb.Append($"# Project instructions (from {Shown(files[0].Path)})\n\n").Append(Cut(files[0].Text!, ref budget));
            else
            {
                sb.Append($"# Project instructions (from {string.Join(", ", files.Select(f => Shown(f.Path)))})\n\n" +
                          "Each file applies to its folder and those below it; where they differ, the later, more specific one wins.");
                foreach (var (path, content) in files)
                {
                    if (budget <= 0) break;
                    sb.Append($"\n\n## {Shown(path)}\n\n").Append(Cut(content!, ref budget));
                }
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    // Cuts at a line boundary once the budget's spent, and says so.
    private static string Cut(string content, ref int budget)
    {
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes <= budget) { budget -= bytes; return content; }
        var kept = new StringBuilder();
        foreach (var line in content.Split('\n'))
        {
            var size = Encoding.UTF8.GetByteCount(line) + 1;
            if (size > budget) break;
            kept.Append(line).Append('\n');
            budget -= size;
        }
        budget = 0;
        return kept.ToString().TrimEnd() + "\n\n[… the rest is cut: the instruction files are longer than instructions.maxBytes]";
    }

    private static string? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var content = File.ReadAllText(path).Trim();
            return content.Length > 0 ? content : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
