using fuseraft.Cli;

namespace FuseraftCli.Tests;

/// <summary>
/// Tests for <see cref="DirectoryMirror.Mirror"/>, used by <c>fuseraft skills add</c>
/// to install a skill directory (SKILL.md plus any bundled references/scripts) into the global
/// skills library.
/// </summary>
public sealed class DirectoryMirrorTests : IDisposable
{
    private readonly string _root;
    private readonly string _sourceDir;
    private readonly string _destDir;

    public DirectoryMirrorTests()
    {
        _root      = Path.Combine(Path.GetTempPath(), "fuseraft_directory_mirror_tests_" + Guid.NewGuid().ToString("N")[..8]);
        _sourceDir = Path.Combine(_root, "source");
        _destDir   = Path.Combine(_root, "dest");
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Mirror_CopiesSkillMd()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "---\nname: my-skill\n---\nbody");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.Equal("---\nname: my-skill\n---\nbody", File.ReadAllText(Path.Combine(_destDir, "SKILL.md")));
    }

    [Fact]
    public void Mirror_CopiesReferencesSubdirectory()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        Directory.CreateDirectory(Path.Combine(_sourceDir, "references"));
        File.WriteAllText(Path.Combine(_sourceDir, "references", "guide.md"), "reference content");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        var copied = Path.Combine(_destDir, "references", "guide.md");
        Assert.True(File.Exists(copied));
        Assert.Equal("reference content", File.ReadAllText(copied));
    }

    [Fact]
    public void Mirror_CopiesScriptsSubdirectory()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        Directory.CreateDirectory(Path.Combine(_sourceDir, "scripts"));
        File.WriteAllText(Path.Combine(_sourceDir, "scripts", "run.py"), "print('hi')");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(File.Exists(Path.Combine(_destDir, "scripts", "run.py")));
    }

    [Fact]
    public void Mirror_NestedSubdirectories_PreservesStructure()
    {
        var nested = Path.Combine(_sourceDir, "references", "deep", "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "file.md"), "deep content");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.Equal("deep content",
            File.ReadAllText(Path.Combine(_destDir, "references", "deep", "nested", "file.md")));
    }

    [Fact]
    public void Mirror_ExistingDestFile_IsOverwritten()
    {
        Directory.CreateDirectory(_destDir);
        File.WriteAllText(Path.Combine(_destDir, "SKILL.md"), "old content");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "new content");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.Equal("new content", File.ReadAllText(Path.Combine(_destDir, "SKILL.md")));
    }

    [Fact]
    public void Mirror_CreatesDestDirectory_WhenMissing()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        Assert.False(Directory.Exists(_destDir));

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(Directory.Exists(_destDir));
    }

    [Fact]
    public void Mirror_FileRemovedFromSource_IsPrunedFromDest()
    {
        // Simulate re-running `fuseraft skills add` after the skill author deleted a
        // bundled reference doc: the stale copy must not survive the update, or
        // read_skill_resource keeps serving content the source no longer has.
        Directory.CreateDirectory(Path.Combine(_destDir, "references"));
        File.WriteAllText(Path.Combine(_destDir, "SKILL.md"), "old body");
        File.WriteAllText(Path.Combine(_destDir, "references", "removed.md"), "stale content");

        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "new body");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(File.Exists(Path.Combine(_destDir, "references", "removed.md")));
        Assert.Equal("new body", File.ReadAllText(Path.Combine(_destDir, "SKILL.md")));
    }

    [Fact]
    public void Mirror_FileStillInSource_SurvivesAlongsideRemovedOne()
    {
        Directory.CreateDirectory(Path.Combine(_destDir, "references"));
        File.WriteAllText(Path.Combine(_destDir, "SKILL.md"), "old body");
        File.WriteAllText(Path.Combine(_destDir, "references", "keep.md"), "old kept content");
        File.WriteAllText(Path.Combine(_destDir, "references", "removed.md"), "stale content");

        Directory.CreateDirectory(Path.Combine(_sourceDir, "references"));
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "new body");
        File.WriteAllText(Path.Combine(_sourceDir, "references", "keep.md"), "new kept content");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(File.Exists(Path.Combine(_destDir, "references", "removed.md")));
        Assert.Equal("new kept content", File.ReadAllText(Path.Combine(_destDir, "references", "keep.md")));
    }

    [Fact]
    public void Mirror_GitDirectory_IsNotCopied()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        Directory.CreateDirectory(Path.Combine(_sourceDir, ".git", "objects"));
        File.WriteAllText(Path.Combine(_sourceDir, ".git", "HEAD"), "ref: refs/heads/main");
        File.WriteAllText(Path.Combine(_sourceDir, ".git", "objects", "pack"), "blob");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(File.Exists(Path.Combine(_destDir, "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(_destDir, ".git")));
    }

    [Fact]
    public void Mirror_GitPointerFile_IsNotCopied()
    {
        // Worktrees and submodules have a .git *file* ("gitdir: ...") instead of a directory.
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        File.WriteAllText(Path.Combine(_sourceDir, ".git"), "gitdir: /elsewhere/.git/worktrees/x");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(File.Exists(Path.Combine(_destDir, ".git")));
    }

    [Fact]
    public void Mirror_NestedGitDirectory_IsNotCopied()
    {
        Directory.CreateDirectory(Path.Combine(_sourceDir, "references", "vendor", ".git"));
        File.WriteAllText(Path.Combine(_sourceDir, "references", "vendor", ".git", "HEAD"), "ref");
        File.WriteAllText(Path.Combine(_sourceDir, "references", "vendor", "doc.md"), "vendored doc");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(File.Exists(Path.Combine(_destDir, "references", "vendor", "doc.md")));
        Assert.False(Directory.Exists(Path.Combine(_destDir, "references", "vendor", ".git")));
    }

    [Fact]
    public void Mirror_GitIgnoreAndSimilarlyNamedFiles_AreStillCopied()
    {
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        File.WriteAllText(Path.Combine(_sourceDir, ".gitignore"), "bin/");
        File.WriteAllText(Path.Combine(_sourceDir, ".gitattributes"), "* text=auto");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(File.Exists(Path.Combine(_destDir, ".gitignore")));
        Assert.True(File.Exists(Path.Combine(_destDir, ".gitattributes")));
    }

    [Fact]
    public void Mirror_StaleGitDirectoryInDest_IsPruned()
    {
        // A skill installed before .git was excluded must lose its copy on the next `skills add`.
        Directory.CreateDirectory(Path.Combine(_destDir, ".git"));
        File.WriteAllText(Path.Combine(_destDir, ".git", "HEAD"), "ref");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(Directory.Exists(Path.Combine(_destDir, ".git")));
    }

    [Fact]
    public void Mirror_DirectoryEmptiedByPruning_IsRemoved()
    {
        // The whole references/ folder was deleted from the source skill.
        Directory.CreateDirectory(Path.Combine(_destDir, "references"));
        File.WriteAllText(Path.Combine(_destDir, "references", "old.md"), "stale");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(Directory.Exists(Path.Combine(_destDir, "references")));
    }

    [Fact]
    public void Mirror_NestedEmptiedDirectories_AreRemovedBottomUp()
    {
        var deep = Path.Combine(_destDir, "a", "b", "c");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "old.md"), "stale");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.False(Directory.Exists(Path.Combine(_destDir, "a")));
    }

    [Fact]
    public void Mirror_DirectoryStillHoldingSourceFile_IsKept()
    {
        Directory.CreateDirectory(Path.Combine(_destDir, "references", "sub"));
        File.WriteAllText(Path.Combine(_destDir, "references", "sub", "old.md"), "stale");
        Directory.CreateDirectory(Path.Combine(_sourceDir, "references"));
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        File.WriteAllText(Path.Combine(_sourceDir, "references", "keep.md"), "kept");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(File.Exists(Path.Combine(_destDir, "references", "keep.md")));
        Assert.False(Directory.Exists(Path.Combine(_destDir, "references", "sub")));
    }

    [Fact]
    public void Mirror_DestRoot_IsNeverRemoved()
    {
        Directory.CreateDirectory(_destDir);
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.True(Directory.Exists(_destDir));
    }

    [Fact]
    public void Mirror_SkipLinks_LeavesOutLinkedFilesAndFolders_AndCopiesTheRest()
    {
        if (OperatingSystem.IsWindows()) return;   // symlinks need extra rights there
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "private");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        File.CreateSymbolicLink(Path.Combine(_sourceDir, "leak.md"), Path.Combine(outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_sourceDir, "linked"), outside);

        DirectoryMirror.Mirror(_sourceDir, _destDir, skipLinks: true);

        Assert.True(File.Exists(Path.Combine(_destDir, "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(_destDir, "leak.md")));
        Assert.False(Directory.Exists(Path.Combine(_destDir, "linked")));
    }

    [Fact]
    public void Mirror_WithoutSkipLinks_CopiesWhatALinkPointsTo()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_root, "shared.md"), "shared");
        File.WriteAllText(Path.Combine(_sourceDir, "SKILL.md"), "body");
        File.CreateSymbolicLink(Path.Combine(_sourceDir, "shared.md"), Path.Combine(_root, "shared.md"));

        DirectoryMirror.Mirror(_sourceDir, _destDir);

        Assert.Equal("shared", File.ReadAllText(Path.Combine(_destDir, "shared.md")));
    }
}
