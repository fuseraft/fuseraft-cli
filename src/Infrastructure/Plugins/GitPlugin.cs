using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Core;
using fuseraft.Infrastructure.Agents;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Gives agents access to common Git operations.
/// Requires <c>git</c> to be installed and available on PATH.
///
/// When <paramref name="sandboxRoot"/> is provided (recommended for production, and required
/// for parity with <see cref="FileSystemPlugin"/>/<see cref="ShellPlugin"/>), every method's
/// <c>repoPath</c>/<c>directory</c> argument is resolved to its absolute canonical form and
/// rejected if it falls outside the sandbox tree — including read-only queries, since
/// <c>git log</c>/<c>git show</c> against an arbitrary path outside the sandbox is an
/// information-disclosure concern, not just a write-safety one.
///
/// <para>
/// When <c>denyPatterns</c> are supplied (the same FileSystem deny globs the FileSystem plugin
/// enforces), the contents of a protected file never come back through Git either: patch output has
/// the body of a denied file's section replaced by a notice (<see cref="GitDeniedContentFilter"/>),
/// and <c>git_show</c> refuses <c>&lt;ref&gt;:&lt;path&gt;</c> for a denied path and a bare blob hash
/// (which has no path to check).
/// </para>
/// </summary>
public sealed class GitPlugin
{
    private readonly Func<string, string, Task<bool>>? _approveAction;
    private readonly string? _sandboxRoot;
    private readonly IncludedRootsState _includedRoots;
    private readonly Matcher? _denyMatcher;
    private readonly ConcurrentDictionary<string, string> _topLevels = new();

    public GitPlugin(
        Func<string, string, Task<bool>>? approveAction = null, string? sandboxRoot = null,
        IncludedRootsState? includedRoots = null, IReadOnlyList<string>? denyPatterns = null)
    {
        _approveAction = approveAction;
        _sandboxRoot   = sandboxRoot is not null ? FuseraftPaths.ExpandPath(sandboxRoot) : null;
        _includedRoots = includedRoots ?? IncludedRootsState.Empty;
        _denyMatcher   = FileSystemSandbox.BuildDenyMatcher(denyPatterns);
        KnownSecretFiles.Track(_sandboxRoot, denyPatterns, includeHomeCredentials: false);
    }

    // Validates that repoPath (or directory, for InitAsync) stays within the sandbox. When a
    // sandbox is active and no path is specified, defaults to the sandbox root so commands
    // never run against an uncontrolled directory. Applies to every method below, read-only
    // queries included — see the sandboxRoot doc comment above for why.
    // Returns a [DENIED] error string on violation, null when safe.
    private string? ValidateRepoPath(string? repoPath, out string? resolved) =>
        FileSystemSandbox.ResolveSafeDirectory(string.IsNullOrWhiteSpace(repoPath) ? null : repoPath, _sandboxRoot, _includedRoots.Snapshot(), out resolved);

    // Read-only queries

    [Description("Get working-tree status.")]
    public async Task<string> StatusAsync([Description("Repo path.")] string repoPath = "")
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        var result = await Git("status --short --branch", resolved);
        return result.ToPluginOutput();
    }

    [Description("Show a diff: working tree, staged, or between commits, optionally limited to some paths.")]
    public async Task<string> DiffAsync(
        [Description("Repo path.")] string repoPath = "",
        [Description("Show staged diff.")] bool staged = false,
        [Description("Max output lines.")] int maxLines = 200,
        [Description("Only these paths (space-separated files or directories).")] string? paths = null,
        [Description("Commits to compare: 'main..HEAD', 'HEAD~3', or 'abc123 def456'. Omit for uncommitted changes.")] string? range = null)
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        if (!TryParseRevisions(range, out var revisions, out var refused))
            return RefusedOption(refused!);

        List<string> args = ["diff", .. staged ? ["--cached"] : Array.Empty<string>(), .. revisions, .. Pathspecs(paths)];
        var result = await Git(args, resolved);
        return TruncateLines(result.ToPluginOutput(), maxLines);
    }

    [Description("Show commit history, optionally only the commits that touched some paths.")]
    public async Task<string> LogAsync(
        [Description("Repo path.")] string repoPath = "",
        [Description("Max commits.")] int count = 10,
        [Description("Branch or ref.")] string? @ref = null,
        [Description("Only commits touching these paths (space-separated files or directories).")] string? paths = null)
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        if (!TryParseRevisionArguments(@ref, out var refArgs, out var refused))
            return RefusedOption(refused!);

        var pathArgs = Pathspecs(paths);
        if (refArgs.Contains("--") && pathArgs.Count > 0) pathArgs.RemoveAt(0);
        var result = await Git(["log", "--oneline", "--decorate", "-n", count.ToString(), .. refArgs, .. pathArgs], resolved);
        return result.ToPluginOutput();
    }

    [Description("Show who last changed each line of a file, and in which commit.")]
    public async Task<string> BlameAsync(
        [Description("File path, relative to the repo path.")] string path,
        [Description("First line (1-based). Omit for the whole file.")] int? startLine = null,
        [Description("Last line. Omit for the end of the file.")] int? endLine = null,
        [Description("Blame the file as of this commit or ref instead of the working tree.")] string? @ref = null,
        [Description("Repo path.")] string repoPath = "",
        [Description("Max output lines.")] int maxLines = 300)
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;
        if (string.IsNullOrWhiteSpace(path)) return PluginResult.Error("path is required.");
        if (startLine is < 1 || endLine is < 1 || (startLine is { } s && endLine is { } e && e < s))
            return PluginResult.Error("startLine and endLine are 1-based, and endLine can't come before startLine.");

        if (!TryParseRevisions(@ref, out var revisions, out var refused))
            return RefusedOption(refused!);
        if (revisions.Count > 1)
            return PluginResult.Error("ref takes one commit or ref.");

        // Blame prints the file's lines, so it gets read_file's checks: inside the sandbox, and no deny rule.
        string full;
        try { full = Path.GetFullPath(Path.Combine(resolved ?? Directory.GetCurrentDirectory(), path.Trim())); }
        catch (ArgumentException) { return PluginResult.Error($"Invalid path: {path}"); }
        var fileDenial = FileSystemSandbox.ResolveSafe(full, _sandboxRoot, [], _includedRoots.Snapshot(), out _, _denyMatcher);
        if (fileDenial is not null) return fileDenial;

        List<string> args = ["blame", "--date=short"];
        if (startLine is not null || endLine is not null)
            args.Add($"-L{startLine ?? 1},{(endLine is { } end ? end.ToString() : string.Empty)}");
        args.AddRange(revisions);
        args.AddRange(["--", path.Trim()]);

        var result = await Git(args, resolved);
        return TruncateLines(result.ToPluginOutput(), maxLines);
    }

    [Description("Show a specific commit.")]
    public async Task<string> ShowAsync(
        [Description("Commit hash or ref.")] string commitRef,
        [Description("Repo path.")] string repoPath = "",
        [Description("Max output lines.")] int maxLines = 300)
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        if (!TryParseRevisionArguments(commitRef, out var showArgs, out var refused))
            return RefusedOption(refused!);

        var blobDenial = await CheckShowTargetsAsync(commitRef, resolved);
        if (blobDenial is not null) return blobDenial;

        var result = await Git(["show", .. showArgs], resolved);
        return TruncateLines(result.ToPluginOutput(), maxLines);
    }

    [Description("List branches.")]
    public async Task<string> BranchListAsync(
        [Description("Repo path.")] string repoPath = "",
        [Description("Include remote-tracking branches.")] bool includeRemotes = false)
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        var args = includeRemotes ? "branch -a" : "branch";
        var result = await Git(args, resolved);
        return result.ToPluginOutput();
    }

    // Write operations

    // Called before every write operation below in --hitl mode. Returns a [DENIED] string
    // when the user blocks the action, or null to proceed — mirrors ShellPlugin's
    // approveCommand gate, generalized across Git's write surface.
    private async Task<string?> CheckApprovalAsync(string action, string detail)
    {
        if (_approveAction is not null && !await _approveAction(action, detail))
            return PluginResult.Denied("Git operation blocked by user.");
        return null;
    }

    [Description("Stage files for commit.")]
    public async Task<string> AddAsync(
        [Description("File path(s), space-separated, or '.' for everything. Put a path with spaces in double quotes.")] string paths,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_add", paths);
        if (approvalDenial is not null) return approvalDenial;

        var args = new[] { "add", "--" }.Concat(SplitPaths(paths, resolved));
        // No unstaging of .fuseraft/: it holds team files, skills and bots people commit; runtime data lives in ~/.fuseraft.
        var result = await ProcessHelper.RunAsync("git", args, resolved);
        return result.ToPluginOutput();
    }

    // "src/ tests/" is two paths, but "My Docs/a.md" is one when it exists; double quotes group a path with spaces among others.
    internal static List<string> SplitPaths(string paths, string repoDir)
    {
        var whole = paths.Trim().Trim('"');
        if (whole.Contains(' ') && Path.Exists(Path.Combine(repoDir, whole)))
            return [whole];

        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in paths)
        {
            if (c == '"') quoted = !quoted;
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { parts.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(c);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }

    [Description("Create a commit.")]
    public async Task<string> CommitAsync(
        [Description("Commit message.")] string message,
        [Description("Repo path.")] string repoPath = "",
        [Description("Stage all tracked changes before commit.")] bool stageAll = false)
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        // grok-4.7 committed five fixes in a row with this note as the whole message, copied from older calls whose
        // arguments had been shortened to fit its context.
        if (ElisionMarkers.PlaceholderTail.IsMatch(message))
            return PluginResult.Error(
                "message is a context-trimming placeholder, not a commit message. Nothing was committed. " +
                "Write the real message: what the commit changes, in a short summary line.");

        var approvalDenial = await CheckApprovalAsync("git_commit", message);
        if (approvalDenial is not null) return approvalDenial;

        var args = stageAll
            ? new[] { "commit", "-a", "-m", message }
            : new[] { "commit", "-m", message };
        var result = await ProcessHelper.RunAsync("git", args, resolved);
        return result.ToPluginOutput();
    }

    [Description("Switch branch or restore files.")]
    public async Task<string> CheckoutAsync(
        [Description("Branch, commit, or file path.")] string target,
        [Description("Repo path.")] string repoPath = "",
        [Description("Create branch if it doesn't exist.")] bool createBranch = false)
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_checkout", target);
        if (approvalDenial is not null) return approvalDenial;

        var args = createBranch
            ? new[] { "checkout", "-b", target }
            : new[] { "checkout", target };
        var result = await ProcessHelper.RunAsync("git", args, resolved);
        return result.ToPluginOutput();
    }

    [Description("Create a new branch from HEAD.")]
    public async Task<string> CreateBranchAsync(
        [Description("Branch name.")] string branchName,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_create_branch", branchName);
        if (approvalDenial is not null) return approvalDenial;

        var result = await ProcessHelper.RunAsync("git", ["checkout", "-b", branchName], resolved);
        return result.ToPluginOutput();
    }

    [Description("Initialize a git repository.")]
    public async Task<string> InitAsync([Description("Directory path.")] string? directory = null)
    {
        var pathDenial = ValidateRepoPath(directory, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_init", resolved ?? "(cwd)");
        if (approvalDenial is not null) return approvalDenial;

        var result = await Git("init", resolved);
        return result.ToPluginOutput();
    }

    [Description("Returns 'true' if the path is inside a git working tree, 'false' otherwise. " +
                 "Note: this is also 'true' for a plain subdirectory of some ancestor repo that " +
                 "has no .git of its own — use is_repo_root instead when the question is whether " +
                 "it is safe to commit here as this project's own history.")]
    public async Task<string> IsInsideWorkTreeAsync(
        [Description("Repo path to check (defaults to CWD).")] string repoPath = "")
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        var result = await Git("rev-parse --is-inside-work-tree", resolved);
        return result.ExitCode is 128 or 129 ? "false"
             : result.Succeeded               ? "true"
             : "false";
    }

    [Description("Returns 'true' if this exact path is itself the root of a git working tree " +
                 "(has its own .git), 'false' if it is not a repo at all or is merely nested " +
                 "inside an ancestor repo's working tree. Prefer this over is_inside_work_tree " +
                 "before committing: a project directory can be 'inside a work tree' purely by " +
                 "being nested under some unrelated ancestor repo (e.g. a scratch folder under a " +
                 "dotfiles-tracked home directory) — committing there would land in that ancestor's " +
                 "history and be subject to its .gitignore, not this project's own.")]
    public async Task<string> IsRepoRootAsync(
        [Description("Directory to check (defaults to CWD).")] string repoPath = "")
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        var result = await Git("rev-parse --show-toplevel", resolved);
        if (!result.Succeeded) return "false";

        var toplevel = result.Stdout.Trim().TrimEnd('/', '\\');
        var target   = Path.GetFullPath(string.IsNullOrWhiteSpace(resolved)
            ? Directory.GetCurrentDirectory()
            : ProcessHelper.ExpandHome(resolved)).TrimEnd('/', '\\');

        return string.Equals(toplevel, target, StringComparison.Ordinal) ? "true" : "false";
    }

    [Description("Push commits to a remote.")]
    public async Task<string> PushAsync(
        [Description("Remote name.")] string? remote = null,
        [Description("Branch to push.")] string? branch = null,
        [Description("Set upstream tracking reference.")] bool setUpstream = false,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_push", $"{remote ?? "(default remote)"} {branch ?? ""}".Trim());
        if (approvalDenial is not null) return approvalDenial;

        var args = new List<string> { "push" };
        if (setUpstream) args.Add("--set-upstream");
        if (!string.IsNullOrWhiteSpace(remote)) args.Add(remote);
        if (!string.IsNullOrWhiteSpace(branch)) args.Add(branch);
        var result = await ProcessHelper.RunAsync("git", args, resolved, timeoutSeconds: 120);
        return result.ToPluginOutput() + AuthHint(result);
    }

    /// <summary>What to do about a push or pull the remote refused for credentials, which git's own message doesn't say.</summary>
    internal static string AuthHint(ProcessResult result)
    {
        if (result.Succeeded) return "";
        var text = result.Stderr + "\n" + result.Stdout;
        string[] https = ["Invalid username or token", "Authentication failed", "could not read Username", "terminal prompts disabled",
                          "Password authentication is not supported"];
        string[] ssh = ["Host key verification failed", "Permission denied (publickey"];
        if (https.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return "\n[HINT] The remote refused git's HTTPS credentials. For github.com, a logged-in GitHub CLI is used when there is one: " +
                   "check `gh auth status`, and ask the user to run `gh auth login` if it isn't logged in. Don't retry with other credentials or " +
                   "another protocol on your own; nobody can answer a prompt here.";
        if (ssh.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return "\n[HINT] SSH couldn't authenticate: the host isn't trusted yet (known_hosts) or no key is accepted. Nobody can answer " +
                   "ssh's questions here, so ask the user to connect once themselves (`ssh -T git@github.com`), or use the HTTPS remote.";
        return "";
    }

    [Description("Pull changes from a remote.")]
    public async Task<string> PullAsync(
        [Description("Remote name.")] string? remote = null,
        [Description("Branch to pull.")] string? branch = null,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_pull", $"{remote ?? "(default remote)"} {branch ?? ""}".Trim());
        if (approvalDenial is not null) return approvalDenial;

        var args = new List<string> { "pull" };
        if (!string.IsNullOrWhiteSpace(remote)) args.Add(remote);
        if (!string.IsNullOrWhiteSpace(branch)) args.Add(branch);
        var result = await ProcessHelper.RunAsync("git", args, resolved, timeoutSeconds: 120);
        return result.ToPluginOutput() + AuthHint(result);
    }

    [Description("Stash working-tree changes.")]
    public async Task<string> StashAsync(
        [Description("Stash message.")] string? message = null,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_stash", message ?? "(no message)");
        if (approvalDenial is not null) return approvalDenial;

        var args = string.IsNullOrWhiteSpace(message) ? "stash push" : $"stash push -m \"{message}\"";
        var result = await Git(args, resolved);
        return result.ToPluginOutput();
    }

    [Description("List stashed changesets.")]
    public async Task<string> StashListAsync(
        [Description("Repo path.")] string repoPath = "")
    {
        var denial = ValidateRepoPath(repoPath, out var resolved);
        if (denial is not null) return denial;

        var result = await Git("stash list", resolved);
        return result.ToPluginOutput();
    }

    [Description("Apply and remove the most recent stash.")]
    public async Task<string> StashPopAsync(
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_stash_pop", resolved ?? "(cwd)");
        if (approvalDenial is not null) return approvalDenial;

        var result = await Git("stash pop", resolved);
        return result.ToPluginOutput();
    }

    [Description("Reset HEAD. soft: moves HEAD; mixed: unstages; hard: discards all changes.")]
    public async Task<string> ResetAsync(
        [Description("Reset mode: 'soft', 'mixed', or 'hard'.")] string mode = "mixed",
        [Description("Target ref.")] string @ref = "HEAD",
        [Description("Repo path.")] string repoPath = "")
    {
        mode = mode.ToLowerInvariant();
        if (mode is not ("soft" or "mixed" or "hard"))
            return PluginResult.Error($"Invalid mode '{mode}'. Must be 'soft', 'mixed', or 'hard'.");

        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        var approvalDenial = await CheckApprovalAsync("git_reset", $"--{mode} {@ref}");
        if (approvalDenial is not null) return approvalDenial;

        var result = await Git($"reset --{mode} {@ref}", resolved);
        return result.ToPluginOutput();
    }

    [Description("Rebase the current branch onto an upstream ref, or control an in-progress rebase. " +
                 "For a simple rebase supply upstream. For --onto supply both onto and upstream. " +
                 "To abort, continue, or skip a rebase in progress, supply control only.")]
    public async Task<string> RebaseAsync(
        [Description("Upstream ref (branch, commit, or HEAD~N). Required unless using control.")] string? upstream = null,
        [Description("New base for --onto rebase. Requires upstream.")] string? onto = null,
        [Description("Control an in-progress rebase: 'abort', 'continue', or 'skip'.")] string? control = null,
        [Description("Repo path.")] string repoPath = "")
    {
        var pathDenial = ValidateRepoPath(repoPath, out var resolved);
        if (pathDenial is not null) return pathDenial;

        if (!string.IsNullOrWhiteSpace(control))
        {
            control = control.Trim().ToLowerInvariant();
            if (control is not ("abort" or "continue" or "skip"))
                return PluginResult.Error($"Invalid control value '{control}'. Must be 'abort', 'continue', or 'skip'.");

            var controlApprovalDenial = await CheckApprovalAsync("git_rebase", $"--{control}");
            if (controlApprovalDenial is not null) return controlApprovalDenial;

            var result = await ProcessHelper.RunAsync("git", ["rebase", $"--{control}"], resolved);
            return result.ToPluginOutput();
        }

        if (string.IsNullOrWhiteSpace(upstream))
            return PluginResult.Error("upstream is required when not using control.");

        var approvalDenial = await CheckApprovalAsync("git_rebase", onto is { Length: > 0 } ? $"--onto {onto} {upstream}" : upstream);
        if (approvalDenial is not null) return approvalDenial;

        if (!string.IsNullOrWhiteSpace(onto))
        {
            var result = await ProcessHelper.RunAsync("git", ["rebase", "--onto", onto.Trim(), upstream.Trim()], resolved);
            return result.ToPluginOutput();
        }
        else
        {
            var result = await ProcessHelper.RunAsync("git", ["rebase", upstream.Trim()], resolved);
            return result.ToPluginOutput();
        }
    }

    // Helpers

    // Every Git tool that shells out through here gets patch output scrubbed of denied files' contents,
    // whichever tool produced it (git_diff, git_show, or git_log given `-p` as its ref).
    private async Task<ProcessResult> Git(string args, string? workingDirectory = null) =>
        await HideDeniedContentAsync(await ProcessHelper.RunAsync("git", args, workingDirectory), workingDirectory);

    // Each element reaches git as its own argument, so nothing the model wrote can be re-split into an option.
    private async Task<ProcessResult> Git(IEnumerable<string> args, string? workingDirectory = null) =>
        await HideDeniedContentAsync(await ProcessHelper.RunAsync("git", args, workingDirectory), workingDirectory);

    private async Task<ProcessResult> HideDeniedContentAsync(ProcessResult result, string? workingDirectory)
    {
        if (_denyMatcher is null || !GitDeniedContentFilter.ContainsPatch(result.Stdout)) return result;

        var top = await TopLevelAsync(workingDirectory);
        return result with
        {
            Stdout = GitDeniedContentFilter.HideDeniedSections(result.Stdout, top, _denyMatcher, _sandboxRoot, out _),
        };
    }

    // Paths in a diff header, and in `<ref>:<path>`, are relative to the repository top-level.
    private async Task<string> TopLevelAsync(string? workingDirectory)
    {
        var key = workingDirectory ?? Directory.GetCurrentDirectory();
        if (_topLevels.TryGetValue(key, out var cached)) return cached;

        var result = await ProcessHelper.RunAsync("git", "rev-parse --show-toplevel", workingDirectory);
        var top = result.Succeeded && !string.IsNullOrWhiteSpace(result.Stdout) ? result.Stdout.Trim() : key;
        return _topLevels[key] = top;
    }

    // `git show HEAD:.env` prints a raw blob — no `diff --git` header for the filter to see — so the
    // path in a `<ref>:<path>` argument is checked up front. A bare blob hash (`git show 3f2a…`) has no
    // path at all, so it can't be checked and is refused; `git show HEAD:<path>` is the way to show one.
    // Arguments after `--` are pathspecs (they narrow a diff, whose output is filtered), and options
    // are skipped.
    private async Task<string?> CheckShowTargetsAsync(string commitRef, string? workingDirectory)
    {
        if (_denyMatcher is null) return null;

        var cwd = workingDirectory ?? Directory.GetCurrentDirectory();
        string? top = null;

        foreach (var token in commitRef.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "--") break;
            if (token.StartsWith('-')) continue;

            if (TryGetBlobPath(token, out var path))
            {
                top ??= await TopLevelAsync(workingDirectory);
                foreach (var baseDir in new[] { top, cwd })   // `HEAD:./x` is relative to the cwd, `HEAD:x` to the top-level
                {
                    string full;
                    try { full = Path.GetFullPath(Path.Combine(baseDir, path.Replace('\\', '/'))); }
                    catch (ArgumentException) { continue; }

                    if (FileSystemSandbox.MatchesDenyRule(_denyMatcher, full, _sandboxRoot))
                        return FileSystemSandbox.DenyRuleDenial(full);
                }
                continue;
            }

            var type = await ProcessHelper.RunAsync("git", ["cat-file", "-t", token], workingDirectory);
            if (type.Succeeded && type.Stdout.Trim() == "blob")
                return PluginResult.Denied(
                    "git show of a bare blob object can't be checked against FileSystem deny rules " +
                    "(a blob hash has no path). Show it by path instead, e.g. `git show HEAD:<path>`.");
        }
        return null;
    }

    // `HEAD:path`, `v1.0:dir/file`, `:path` and `:0:path` (index stages) name a blob by path.
    private static bool TryGetBlobPath(string token, out string path)
    {
        path = string.Empty;
        var colon = token.IndexOf(':');
        if (colon < 0) return false;

        var rest = token[(colon + 1)..];
        if (colon == 0 && Regex.Match(rest, @"^\d:(.*)$") is { Success: true } stage)
            rest = stage.Groups[1].Value;

        path = rest;
        return path.Length > 0;
    }

    // git_show's `commitRef` and git_log's `ref` are text the model wrote. They used to be spliced into the
    // command line, so `HEAD --output=leak.txt` made git write the UNFILTERED patch — deny-ruled files
    // included — to a file of the model's choosing (outside the sandbox, if it liked), which read_file could
    // then open. Options are therefore an allowlist of display/selection flags; anything else is refused.
    private static readonly HashSet<string> SafeRevisionOptions = new(StringComparer.Ordinal)
    {
        "--", "-p", "--patch", "-s", "--no-patch", "--stat", "--shortstat", "--numstat", "--raw", "--summary",
        "--name-only", "--name-status", "--oneline", "--decorate", "--no-decorate", "--graph", "--all",
        "--first-parent", "--merges", "--no-merges", "--reverse", "--no-color", "--follow", "--cc", "-m", "-c",
        "--full-history", "--date-order", "--topo-order", "--abbrev-commit", "--no-abbrev-commit",
        "--no-renames", "-M", "-C", "-n",
    };

    private static readonly Regex SafeRevisionOptionPattern = new(
        @"^(-U\d+|--unified=\d+|--max-count=\d+|-n\d+|--diff-filter=[A-Za-z]+|--pretty=.*|--format=.*|" +
        @"--author=.*|--grep=.*|--since=.*|--until=.*|--after=.*|--before=.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Splits on whitespace (a ref can't contain any) and refuses the first option that isn't allowlisted.
    // Tokens after `--` are pathspecs and are never options.
    private static bool TryParseRevisionArguments(string? text, out List<string> args, out string? refusedOption)
    {
        args = [];
        refusedOption = null;
        var pathspecs = false;

        foreach (var token in (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!pathspecs && token.StartsWith('-')
                && !SafeRevisionOptions.Contains(token) && !SafeRevisionOptionPattern.IsMatch(token))
            {
                refusedOption = token;
                return false;
            }
            if (token == "--") pathspecs = true;
            args.Add(token);
        }
        return true;
    }

    // A commit range or a single ref: commits only, never options, since `git diff` takes ones that write
    // files (--output) or run programs (--ext-diff).
    private static bool TryParseRevisions(string? text, out List<string> revisions, out string? refusedOption)
    {
        revisions = [.. (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
        refusedOption = revisions.FirstOrDefault(r => r.StartsWith('-'));
        return refusedOption is null;
    }

    // Words after `--` are always paths to git, so a path that starts with '-' can't become an option.
    private static List<string> Pathspecs(string? paths)
    {
        var parts = (paths ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? [] : ["--", .. parts];
    }

    private static string RefusedOption(string option) =>
        PluginResult.Denied(
            $"git option '{option}' is not accepted here — this argument takes a commit, ref, or path, plus display " +
            "options such as --stat, -p, --name-only or --oneline. An option that can write a file or run a program " +
            "(--output, --ext-diff, …) would get around the sandbox and the FileSystem deny rules.");

    private static string TruncateLines(string text, int maxLines)
    {
        if (maxLines <= 0) return text;
        var lines = text.Split('\n');
        if (lines.Length <= maxLines) return text;
        return string.Join('\n', lines[..maxLines]) + $"\n... [{lines.Length - maxLines} lines truncated]";
    }
}
