using System.Text.RegularExpressions;
using fuseraft.Core;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// A chat's own git worktree, on branch <c>fuseraft/&lt;name&gt;</c>, kept in the fuseraft home rather than the
/// project so the main checkout's searches never see a second copy of every file.
/// </summary>
internal static partial class ReplWorktrees
{
    /// <summary>A worktree: where it is, its branch, the commit it started from, and the repository it belongs to.</summary>
    internal sealed record Worktree(string Name, string Path, string Branch, string Base, string RepoRoot);

    public static string BranchFor(string name) => $"fuseraft/{name}";

    public static string? NameProblem(string name) =>
        NamePattern().IsMatch(name) ? null : $"'{name}' isn't a usable worktree name: lowercase letters, digits, '.', '-' and '_', up to 64.";

    /// <summary>Where this project's worktrees live.</summary>
    public static string Folder(string repoRoot) =>
        System.IO.Path.Combine(FuseraftPaths.GlobalRoot, "worktrees", FuseraftPaths.ProjectSlug(repoRoot));

    /// <summary>Creates the worktree <paramref name="name"/> from HEAD, or opens it when it exists.</summary>
    public static Worktree? Ensure(string cwd, string name, out string? error)
    {
        error = NameProblem(name);
        if (error is not null) return null;
        var top = ReplCommands.Git(cwd, "rev-parse", "--show-toplevel");
        if (top.Exit != 0) { error = "--worktree needs a git repository, and this folder isn't in one."; return null; }
        var repoRoot = System.IO.Path.GetFullPath(top.Out.Trim());
        var path = System.IO.Path.Combine(Folder(repoRoot), name);
        var baseFile = path + ".base";
        var branch = BranchFor(name);

        if (Directory.Exists(path) && ReplCommands.Git(path, "rev-parse", "--is-inside-work-tree").Exit == 0)
        {
            var known = File.Exists(baseFile) ? File.ReadAllText(baseFile).Trim() : ReplCommands.Git(repoRoot, "rev-parse", "HEAD").Out.Trim();
            return new(name, path, branch, known, repoRoot);
        }

        var head = ReplCommands.Git(repoRoot, "rev-parse", "--verify", "-q", "HEAD");
        if (head.Exit != 0) { error = "--worktree needs at least one commit to branch from."; return null; }
        Directory.CreateDirectory(Folder(repoRoot));
        var branchExists = ReplCommands.Git(repoRoot, "rev-parse", "--verify", "-q", $"refs/heads/{branch}").Exit == 0;
        var add = branchExists
            ? ReplCommands.Git(repoRoot, "worktree", "add", path, branch)
            : ReplCommands.Git(repoRoot, "worktree", "add", "-b", branch, path, "HEAD");
        if (add.Exit != 0 || !Directory.Exists(path))
        {
            error = $"Couldn't create the worktree at {path}{(branchExists ? $" (is {branch} checked out somewhere else?)" : "")}.";
            return null;
        }
        var baseSha = branchExists ? ReplCommands.Git(repoRoot, "merge-base", "HEAD", branch).Out.Trim() : head.Out.Trim();
        File.WriteAllText(baseFile, baseSha);
        return new(name, path, branch, baseSha, repoRoot);
    }

    /// <summary>The folder to work in: the same place inside the worktree as <paramref name="cwd"/> is in the repository.</summary>
    public static string Mirror(Worktree tree, string cwd)
    {
        var relative = System.IO.Path.GetRelativePath(tree.RepoRoot, System.IO.Path.GetFullPath(cwd));
        var inside = relative == "." || relative.StartsWith("..") ? tree.Path : System.IO.Path.Combine(tree.Path, relative);
        return Directory.Exists(inside) ? inside : tree.Path;
    }

    /// <summary>Uncommitted changes, or commits since it started: work that removing it would lose.</summary>
    public static bool HasWork(Worktree tree) =>
        ReplCommands.Git(tree.Path, "status", "--porcelain").Out.Trim().Length > 0
        || (int.TryParse(ReplCommands.Git(tree.Path, "rev-list", "--count", $"{tree.Base}..HEAD").Out.Trim(), out var ahead) && ahead > 0);

    /// <summary>Removes the worktree and its branch; without <paramref name="force"/>, only when it has no work.</summary>
    public static string? Remove(Worktree tree, bool force)
    {
        if (!force && HasWork(tree)) return $"{tree.Path} has work on {tree.Branch}, so it was kept.";
        var rm = ReplCommands.Git(tree.RepoRoot, "worktree", "remove", "--force", tree.Path);
        if (rm.Exit != 0) return $"git worktree remove {tree.Path} failed.";
        ReplCommands.Git(tree.RepoRoot, "branch", "-D", tree.Branch);
        try { File.Delete(tree.Path + ".base"); } catch { }
        return null;
    }

    /// <summary>Everything the worktree changed since it started, committed or not, new files included.</summary>
    public static string Diff(Worktree tree, bool stat = false)
    {
        // Staging writes the new files' blobs to the shared object store, so the main checkout can apply them 3-way.
        ReplCommands.Git(tree.Path, "add", "-A");
        return stat
            ? ReplCommands.Git(tree.Path, "diff", "--cached", "--stat", tree.Base).Out
            : ReplCommands.Git(tree.Path, "diff", "--cached", "--binary", tree.Base).Out;
    }

    /// <summary>Applies the worktree's changes to <paramref name="target"/>'s working tree, uncommitted. Returns an error, or null.</summary>
    public static string? ApplyTo(Worktree tree, string target)
    {
        var diff = Diff(tree);
        if (diff.Trim().Length == 0) return "it changed nothing.";
        var patch = System.IO.Path.Combine(FuseraftPaths.SystemTempRoot, $"apply-{Guid.NewGuid():N}.patch");
        Directory.CreateDirectory(FuseraftPaths.SystemTempRoot);
        File.WriteAllText(patch, diff);
        try
        {
            var check = ReplCommands.Git(target, "apply", "--3way", "--whitespace=nowarn", patch);
            return check.Exit == 0 ? null : "git apply --3way couldn't apply it cleanly; resolve the conflicts it left, or merge the branch yourself.";
        }
        finally { try { File.Delete(patch); } catch { } }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex NamePattern();
}
