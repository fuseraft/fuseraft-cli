using fuseraft.Core.Exceptions;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.Logging;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>
/// The OS sandbox an outside agent runs in. Whatever tool it uses (a read, a search, a shell command) and whether or not it
/// asks first, it can't see the workspace files under a deny rule or the credential folders, and it writes only to the
/// workspace, its own state folders and <c>acpAgent.writable</c>. The network stays on: the agent calls its own model.
/// </summary>
public static class AcpSandbox
{
    /// <summary>Where the agents fuseraft knows keep their logins, sessions and caches, under home.</summary>
    internal static readonly string[] AgentStatePaths =
        [".claude", ".claude.json", ".claude.json.backup", ".codex", ".gemini", ".cache", ".npm", ".local/state"];

    /// <summary>The state folder each agent fuseraft knows needs, by a word in its command, made when it's missing.</summary>
    internal static readonly (string Word, string Folder)[] AgentStateFolders =
        [("claude", ".claude"), ("codex", ".codex"), ("gemini", ".gemini")];

    /// <summary>The most workspace entries checked against the deny rules when the sandbox starts.</summary>
    internal const int MaxEntries = 500_000;

    // Git's object store holds no plain files a deny rule names, and is often the largest folder.
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { ".git" };

    /// <summary>The sandbox for <paramref name="config"/>, or null when it runs unsandboxed (<c>sandbox: none</c>).</summary>
    /// <param name="artifacts">The artifact files the agent writes; their folders become writable.</param>
    public static OsSandbox? For(AcpAgentConfig config, string agentName, string cwd, SecurityConfig? security, ILogger? logger, string? home = null,
        IEnumerable<string>? artifacts = null)
    {
        if (config.Sandbox == "none") return null;
        if (OsSandbox.Unavailable() is { } missing)
            throw new AgentSetupException(
                $"Agent '{agentName}': acpAgent.sandbox is os, and {missing.Replace("--sandbox os", "it")} " +
                "To run the agent without the OS sandbox, set acpAgent.sandbox: none; fuseraft then governs it only through what it asks and its hook.");

        // The agent's home, which acpAgent.env may set apart from fuseraft's, holds its state.
        home ??= config.Env.TryGetValue("HOME", out var set) && AcpTransport.ExpandEnv(set) is { Length: > 0 } h
            ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        MakeStateFolder(config.Command, home, logger);
        var writable = AgentStatePaths.Select(p => Path.Combine(home, p))
            .Concat(config.Writable.Select(p => ExpandHome(p, home, cwd)))
            .Concat(ArtifactFolders(artifacts ?? [], cwd))
            .ToList();
        var hidden = DeniedFiles(cwd, security ?? new SecurityConfig(), logger);
        return new OsSandbox(cwd, network: true, () => writable, home, hidden: hidden);
    }

    // Only a path that exists can be bound writable, so on an account the agent never ran on, its sessions and settings
    // would otherwise go nowhere.
    internal static void MakeStateFolder(string command, string home, ILogger? logger)
    {
        var name = Path.GetFileName(command.Trim());
        foreach (var (word, folder) in AgentStateFolders)
        {
            if (!name.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
            var path = Path.Combine(home, folder);
            if (Directory.Exists(path) || File.Exists(path)) return;
            try
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
                else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning("Couldn't make {Folder} for the outside agent's state, so it isn't kept between runs: {Error}", path, ex.Message);
            }
            return;
        }
    }

    /// <summary>The files and folders in <paramref name="cwd"/> that fuseraft's deny rules refuse, such as <c>.env</c>.</summary>
    internal static List<string> DeniedFiles(string cwd, SecurityConfig security, ILogger? logger)
    {
        var files = ClaudeCodeHook.Plugins(new GovernPolicy { Security = security with { FileSystemSandboxPath = cwd } }, cwd)
            .TryGet("FileSystem", out var f) ? f as FileSystemPlugin : null;
        var denied = new List<string>();
        if (files is null) return denied;

        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(cwd));
        var seen = 0;
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (++seen > MaxEntries)
                {
                    logger?.LogWarning("The workspace has more than {Max} entries; files under a deny rule past them aren't hidden from the outside agent.", MaxEntries);
                    return denied;
                }
                var isDir = Directory.Exists(entry) && !new FileInfo(entry).Attributes.HasFlag(FileAttributes.ReparsePoint);
                if (files.DenyRuleDenial(entry) is not null) { denied.Add(entry); continue; }
                if (isDir && !Skip.Contains(Path.GetFileName(entry))) pending.Push(entry);
            }
        }
        return denied;
    }

    // A bind needs a folder that exists, and the artifact may not be written yet.
    private static IEnumerable<string> ArtifactFolders(IEnumerable<string> artifacts, string cwd)
    {
        foreach (var file in artifacts)
        {
            var full   = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(cwd, file));
            var folder = Path.GetDirectoryName(full);
            if (folder is null) continue;
            Directory.CreateDirectory(folder);
            yield return folder;
        }
    }

    private static string ExpandHome(string path, string home, string cwd)
    {
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal)) return Path.Combine(home, path[2..]);
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(cwd, path));
    }
}
