using fuseraft.Core;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>
/// Unit tests for <see cref="FileSystemManagementOps"/> — the directory/file-management and
/// read-only inspection tools split off <see cref="FileSystemPlugin"/>'s tool surface.
/// <c>_ops</c> is constructed from <c>_plugin</c> (see <see cref="FileSystemManagementOps"/>'s
/// constructor) so the two share the same per-turn state, mirroring how they're paired in
/// production via <c>PluginRegistry.RegisterAdditional</c>.
/// </summary>
[Collection("FuseraftHomeEnv")] // save_file_summary writes under FUSERAFT_HOME
public sealed class FileSystemManagementOpsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home;
    private readonly string _dir;
    private readonly FileSystemPlugin _plugin;
    private readonly FileSystemManagementOps _ops;

    public FileSystemManagementOpsTests()
    {
        _dir    = Path.Combine(Path.GetTempPath(), "fuseraft_fsmo_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _home   = Path.Combine(Path.GetTempPath(), "fuseraft_fsmo_home_" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        _plugin = new FileSystemPlugin(sandboxRoot: _dir);
        _ops    = new FileSystemManagementOps(_plugin, sandboxRoot: _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_dir, recursive: true);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private string TempPath(string filename) => Path.Combine(_dir, filename);

    // -----------------------------------------------------------------------
    // GrepFileAsync
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GrepFile_FileNotFound_ReturnsError()
    {
        var result = await _ops.GrepFileAsync(TempPath("missing.txt"), "pattern");
        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task GrepFile_Directory_PointsToSearchContent()
    {
        var dir = TempPath("docs");
        Directory.CreateDirectory(dir);
        var result = await _ops.GrepFileAsync(dir, "needle");
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("is a directory", result);
        Assert.Contains("search_content(query: \"needle\"", result);
        Assert.DoesNotContain("File not found", result);
    }

    [Fact]
    public async Task GrepFile_NoMatches_ReturnsInfo()
    {
        await File.WriteAllTextAsync(TempPath("grep.txt"), "line one\nline two\n");
        var result = await _ops.GrepFileAsync(TempPath("grep.txt"), "zzznomatch");
        Assert.StartsWith("[INFO]", result);
        Assert.Contains("No matches", result);
    }

    [Fact]
    public async Task GrepFile_MatchFound_ReturnsMatchWithLineNumber()
    {
        await File.WriteAllTextAsync(TempPath("grep2.txt"), "alpha\nbeta\ngamma\n");
        var result = await _ops.GrepFileAsync(TempPath("grep2.txt"), "beta", contextLines: 0);
        Assert.Contains("2", result);     // line number
        Assert.Contains("beta", result);
        Assert.DoesNotContain("alpha", result); // context=0, so no surrounding lines
    }

    [Fact]
    public async Task GrepFile_ContextLines_IncludesSurroundingLines()
    {
        await File.WriteAllTextAsync(TempPath("ctx.txt"), "before\ntarget\nafter\n");
        var result = await _ops.GrepFileAsync(TempPath("ctx.txt"), "target", contextLines: 1);
        Assert.Contains("before", result);
        Assert.Contains("target", result);
        Assert.Contains("after", result);
    }

    [Fact]
    public async Task GrepFile_InvalidRegex_ReturnsError()
    {
        await File.WriteAllTextAsync(TempPath("re.txt"), "content");
        var result = await _ops.GrepFileAsync(TempPath("re.txt"), "[unclosed");
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("Invalid pattern", result);
    }

    [Fact]
    public async Task GrepFile_MaxMatchesCap_TruncatesResults()
    {
        // 10 matching lines, cap at 3.
        var lines = string.Join("\n", Enumerable.Range(1, 10).Select(i => $"match {i}"));
        await File.WriteAllTextAsync(TempPath("many.txt"), lines);
        var result = await _ops.GrepFileAsync(TempPath("many.txt"), "match", contextLines: 0, maxMatches: 3);
        Assert.Contains("capped", result, StringComparison.OrdinalIgnoreCase);
        // Only 3 matches shown — "match 4" through "match 10" should not appear.
        Assert.DoesNotContain("match 4", result);
    }

    [Fact]
    public async Task GrepFile_BinaryFile_ReturnsErrorInsteadOfReadingAsText()
    {
        // A NUL byte (never legal in text) alongside readable ASCII, like a symbol name
        // embedded in a compiled assembly's metadata — see SearchPluginTests for the incident
        // this mirrors: File.ReadAllLines/StreamReader don't throw on binary content, so
        // without this guard the "match" would be read and returned as if it were text.
        var bytes = new List<byte>();
        bytes.AddRange("needle-marker"u8.ToArray());
        bytes.Add(0);
        bytes.AddRange(new byte[4000]);
        await File.WriteAllBytesAsync(TempPath("binary.dll"), bytes.ToArray());

        var result = await _ops.GrepFileAsync(TempPath("binary.dll"), "needle-marker");
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("binary", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GrepFile_AbnormallyLongLine_IsBounded()
    {
        var longLine = "needle-marker " + new string('x', 5000);
        await File.WriteAllTextAsync(TempPath("longline.txt"), longLine);

        var result = await _ops.GrepFileAsync(TempPath("longline.txt"), "needle-marker");
        Assert.Contains("col 1: needle-marker", result);
        Assert.True(result.Length < MatchExcerpt.MaxLineLength + 500, $"Expected a bounded result, got {result.Length} chars.");
    }

    [Fact]
    public async Task GrepFile_MatchPastTheLineCap_IsFoundAndShown()
    {
        // The line used to be cut to 500 characters before matching, so anything later on a
        // one-line XML export was reported as "No matches" even though it was in the file.
        var longLine = new string('x', 20_000) + "<Entry name=\"EffectiveDate\" dataType=\"datetime\"/>" + new string('y', 18_000);
        await File.WriteAllTextAsync(TempPath("map.xml"), longLine);

        var result = await _ops.GrepFileAsync(TempPath("map.xml"), "EffectiveDate");
        Assert.Contains("[1 match(s)", result);
        Assert.Contains("col 20014:", result);
        Assert.Contains("name=\"EffectiveDate\" dataType=\"datetime\"", result);
        Assert.True(result.Length < MatchExcerpt.MaxLineLength + 500, $"Expected a bounded result, got {result.Length} chars.");
    }

    // -----------------------------------------------------------------------
    // DeleteFile
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeleteFile_FileDoesNotExist_ReturnsInfo()
    {
        var result = await _ops.DeleteFileAsync(TempPath("ghost.txt"));
        Assert.StartsWith("[INFO]", result);
        Assert.Contains("does not exist", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteFile_ExistingFile_DeletesAndReturnsOk()
    {
        await File.WriteAllTextAsync(TempPath("del.txt"), "bye");
        var result = await _ops.DeleteFileAsync(TempPath("del.txt"));
        Assert.StartsWith("[OK]", result);
        Assert.False(File.Exists(TempPath("del.txt")));
    }

    [Fact]
    public async Task DeleteFile_SandboxDenial_ReturnsDenial()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"outside_{Guid.NewGuid():N}.txt");
        var result = await _ops.DeleteFileAsync(outside);
        Assert.StartsWith("[DENIED]", result);
    }

    // Regression guard: ReplCommand.cs previously constructed FileSystemManagementOps as
    // `new FileSystemManagementOps(fsPluginForCategory)` — no sandboxRoot argument, so it
    // defaulted to null and list_files/grep_file/get_file_info/get_file_summary/copy_file/
    // move_file/create_directory/delete_directory/set_permissions were completely unsandboxed
    // in the REPL regardless of --yolo. This pins the fixed call shape: sandboxRoot must be
    // passed explicitly, matching FileSystemPlugin's own sandboxRoot (not left to default).
    [Fact]
    public async Task ConstructedWithoutExplicitSandboxRoot_IsUnsandboxed_DocumentingWhySandboxRootMustAlwaysBePassed()
    {
        var unsandboxedOps = new FileSystemManagementOps(_plugin);
        var outside = Path.Combine(Path.GetTempPath(), $"outside_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outside, "should be unreachable");
        try
        {
            var result = unsandboxedOps.GetFileInfoAsync(outside);
            Assert.DoesNotContain("[DENIED]", await result);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    // -----------------------------------------------------------------------
    // ListFiles
    // -----------------------------------------------------------------------

    [Fact]
    public void ListFiles_DirectoryNotFound_ReturnsError()
    {
        var result = _ops.ListFiles(TempPath("no_such_dir"));
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("not found", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListFiles_ReturnsMatchingFiles()
    {
        await File.WriteAllTextAsync(TempPath("a.kiwi"), "");
        await File.WriteAllTextAsync(TempPath("b.kiwi"), "");
        await File.WriteAllTextAsync(TempPath("c.py"),   "");
        var result = _ops.ListFiles(_dir, "*.kiwi");
        Assert.Contains("a.kiwi", result);
        Assert.Contains("b.kiwi", result);
        Assert.DoesNotContain("c.py", result);
    }

    [Fact]
    public async Task ListFiles_NoMatchingFiles_ReturnsInfo()
    {
        await File.WriteAllTextAsync(TempPath("only.py"), "");
        var result = _ops.ListFiles(_dir, "*.rb");
        Assert.StartsWith("[INFO]", result);
        Assert.Contains("No files matched", result);
    }

    [Fact]
    public async Task ListFiles_MoreMatchesThanMaxResults_TruncatesAndExplainsWhy()
    {
        for (var i = 0; i < 5; i++)
            await File.WriteAllTextAsync(TempPath($"f{i}.kiwi"), "");

        var result = _ops.ListFiles(_dir, "*.kiwi", maxResults: 3);
        Assert.Contains("TRUNCATED", result);
        Assert.Contains("first 3", result);
        // Guidance should point at narrowing scope, not just raising the cap blindly —
        // this is the multi-repo/large-tree blind spot the cap can't see past.
        Assert.Contains("Narrow with", result);
    }

    [Fact]
    public async Task ListFiles_Truncated_ListsShallowFilesFirst_AndNamesTheTopLevelFolders()
    {
        // A big subtree the walk might enter first must not use up the cap before SQLTester is reached.
        Directory.CreateDirectory(TempPath(Path.Combine("AModel", "Generated")));
        for (var i = 0; i < 20; i++)
            await File.WriteAllTextAsync(TempPath(Path.Combine("AModel", "Generated", $"E{i}.cs")), "");
        Directory.CreateDirectory(TempPath("SQLTester"));
        await File.WriteAllTextAsync(TempPath(Path.Combine("SQLTester", "Program.cs")), "");
        Directory.CreateDirectory(TempPath("bin"));

        var result = _ops.ListFiles(_dir, "*.cs", maxResults: 5);

        Assert.Contains(Path.Combine("SQLTester", "Program.cs"), result);
        Assert.Contains("TRUNCATED", result);
        Assert.Contains("Top-level folders", result);
        Assert.Contains("SQLTester" + Path.DirectorySeparatorChar, result);
        Assert.DoesNotContain("bin" + Path.DirectorySeparatorChar, result);
    }

    [Fact]
    public async Task ListFiles_MaxResultsAboveHardCap_IsClamped()
    {
        await File.WriteAllTextAsync(TempPath("only.kiwi"), "");
        var result = _ops.ListFiles(_dir, "*.kiwi", maxResults: 100_000);
        Assert.Contains("only.kiwi", result);
        Assert.DoesNotContain("TRUNCATED", result);
    }

    [Fact]
    public async Task ListFiles_FewerMatchesThanDefault_NotTruncated()
    {
        await File.WriteAllTextAsync(TempPath("a.kiwi"), "");
        var result = _ops.ListFiles(_dir, "*.kiwi");
        Assert.DoesNotContain("TRUNCATED", result);
    }

    // -----------------------------------------------------------------------
    // GetFileInfoAsync
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetFileInfo_PathNotFound_ReturnsError()
    {
        // No dedicated existence-check tool remains (path_exists was folded in here) —
        // a not-found result from get_file_info is the way to check existence now.
        var result = await _ops.GetFileInfoAsync(TempPath("ghost.txt"));
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("not found", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetFileInfo_File_ReportsSizeAndUntrackedVersion()
    {
        await File.WriteAllTextAsync(TempPath("info.txt"), "hello");
        var result = await _ops.GetFileInfoAsync(TempPath("info.txt"));
        Assert.Contains("Type:     file", result);
        Assert.Contains("Size:", result);
        // No version store was passed to this test fixture's plugin instance.
        Assert.Contains("Version:  NOT_TRACKED", result);
    }

    [Fact]
    public async Task GetFileInfo_Directory_HasNoVersionLine()
    {
        var result = await _ops.GetFileInfoAsync(_dir);
        Assert.Contains("Type:     directory", result);
        Assert.DoesNotContain("Version:", result);
    }

    // -----------------------------------------------------------------------
    // GetFileSummaryAsync / SaveFileSummaryAsync
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SaveFileSummary_EmptySummary_ReturnsError()
    {
        await File.WriteAllTextAsync(TempPath("src.py"), "content");
        var result = await _ops.SaveFileSummaryAsync(TempPath("src.py"), "   ");
        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task SaveAndGetFileSummary_ReturnsCachedSummary()
    {
        await File.WriteAllTextAsync(TempPath("sum.py"), "content");
        await _ops.SaveFileSummaryAsync(TempPath("sum.py"), "This file does X.");
        var result = await _ops.GetFileSummaryAsync(TempPath("sum.py"));
        Assert.Contains("This file does X.", result);
        Assert.Contains("Cached summary", result, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_dir, ".fuseraft")));
        Assert.True(Directory.Exists(FuseraftPaths.FileSummariesDir(_dir)));
        Assert.StartsWith(_home, FuseraftPaths.FileSummariesDir(_dir));
    }

    [Fact]
    public async Task GetFileSummary_NoSavedSummary_ReturnsAutoPreview()
    {
        await File.WriteAllTextAsync(TempPath("auto.py"), "line one\nline two\nline three\n");
        var result = await _ops.GetFileSummaryAsync(TempPath("auto.py"));
        Assert.Contains("line one", result);
        Assert.Contains("Full file", result);
    }

    [Fact]
    public async Task GetFileSummary_LargeFile_AutoPreviewShowsFirst30Lines()
    {
        var lines = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"L{i}"));
        await File.WriteAllTextAsync(TempPath("large.py"), lines);
        var result = await _ops.GetFileSummaryAsync(TempPath("large.py"));
        Assert.Contains("L30", result);
        Assert.DoesNotContain("L31", result);
        Assert.Contains("Auto-preview", result);
    }

    [Fact]
    public async Task GetFileSummary_FileNotFound_ReturnsError()
    {
        var result = await _ops.GetFileSummaryAsync(TempPath("ghost.py"));
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("not found", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetFileSummary_BinaryFile_ReturnsErrorInsteadOfReadingAsText()
    {
        // Neither File.ReadAllLines nor StreamPreviewLinesAsync throws on binary content, so
        // without this guard a "first 30 lines" auto-preview of a compiled file could come back
        // as one huge line spanning most of the file — see SearchPluginTests for the incident.
        var bytes = new List<byte>();
        bytes.AddRange("needle-marker"u8.ToArray());
        bytes.Add(0);
        bytes.AddRange(new byte[4000]);
        await File.WriteAllBytesAsync(TempPath("binary.dll"), bytes.ToArray());

        var result = await _ops.GetFileSummaryAsync(TempPath("binary.dll"));
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("binary", result, StringComparison.OrdinalIgnoreCase);
    }

    // -----------------------------------------------------------------------
    // Cross-object shared per-turn state: an invalidation from _ops must be visible
    // to _plugin's read/write pipeline, since both share the same HashSet instances.
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeleteFile_InvalidatesPluginReadCacheForSamePath()
    {
        await File.WriteAllTextAsync(TempPath("shared.txt"), "original");
        await _plugin.ReadFileAsync(TempPath("shared.txt")); // warms _plugin's per-turn read cache

        await _ops.DeleteFileAsync(TempPath("shared.txt"));
        await File.WriteAllTextAsync(TempPath("shared.txt"), "recreated");

        // If the delete hadn't invalidated the shared _readThisTurn entry, this would
        // return a stale "already read this turn" cache-hit instead of fresh content.
        var result = await _plugin.ReadFileAsync(TempPath("shared.txt"));
        Assert.DoesNotContain("[INFO]", result);
        Assert.Contains("recreated", result);
    }

    // -----------------------------------------------------------------------
    // approveAction — borrowed from the owning FileSystemPlugin (see
    // FileSystemPlugin.ApproveAction) so /hitl on and `fuseraft run --hitl` gate this
    // class's mutating tools the same way they gate write_file/patch_file. Each test builds
    // its own plugin+ops pair since _plugin/_ops in the fixture have no approver attached.
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeleteFile_ApproveActionReturnsFalse_BlocksAndDoesNotDelete()
    {
        await File.WriteAllTextAsync(TempPath("keep.txt"), "content");
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.DeleteFileAsync(TempPath("keep.txt"));

        Assert.Contains("[DENIED]", result);
        Assert.True(File.Exists(TempPath("keep.txt")));
    }

    [Fact]
    public async Task DeleteDirectory_ApproveActionReturnsFalse_BlocksAndDoesNotDelete()
    {
        Directory.CreateDirectory(TempPath("keepdir"));
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.DeleteDirectoryAsync(TempPath("keepdir"));

        Assert.Contains("[DENIED]", result);
        Assert.True(Directory.Exists(TempPath("keepdir")));
    }

    [Fact]
    public async Task CopyFile_ApproveActionReturnsFalse_BlocksAndDoesNotCopy()
    {
        await File.WriteAllTextAsync(TempPath("copysrc.txt"), "content");
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.CopyFileAsync(TempPath("copysrc.txt"), TempPath("copydst.txt"));

        Assert.Contains("[DENIED]", result);
        Assert.False(File.Exists(TempPath("copydst.txt")));
    }

    [Fact]
    public async Task MoveFile_ApproveActionReturnsFalse_BlocksAndDoesNotMove()
    {
        await File.WriteAllTextAsync(TempPath("movesrc.txt"), "content");
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.MoveFileAsync(TempPath("movesrc.txt"), TempPath("movedst.txt"));

        Assert.Contains("[DENIED]", result);
        Assert.True(File.Exists(TempPath("movesrc.txt")));
        Assert.False(File.Exists(TempPath("movedst.txt")));
    }

    [Fact]
    public async Task CreateDirectory_ApproveActionReturnsFalse_BlocksAndDoesNotCreate()
    {
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.CreateDirectoryAsync(TempPath("newdir"));

        Assert.Contains("[DENIED]", result);
        Assert.False(Directory.Exists(TempPath("newdir")));
    }

    [Fact]
    public async Task SaveFileSummary_ApproveActionReturnsFalse_BlocksAndDoesNotSave()
    {
        await File.WriteAllTextAsync(TempPath("summarized.py"), "code");
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(false));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.SaveFileSummaryAsync(TempPath("summarized.py"), "A summary.");

        Assert.Contains("[DENIED]", result);
    }

    [Fact]
    public async Task DeleteFile_ApproveActionReturnsTrue_DeletesNormally()
    {
        await File.WriteAllTextAsync(TempPath("gone.txt"), "content");
        var plugin = new FileSystemPlugin(sandboxRoot: _dir, approveAction: (_, _) => Task.FromResult(true));
        var ops    = new FileSystemManagementOps(plugin, sandboxRoot: _dir);

        var result = await ops.DeleteFileAsync(TempPath("gone.txt"));

        Assert.Contains("Deleted", result);
        Assert.False(File.Exists(TempPath("gone.txt")));
    }

    [Fact]
    public async Task DeleteFile_NoApproveAction_ExecutesWithoutBlocking()
    {
        // Default fixture _ops has no approver — /hitl off (or never enabled) must keep
        // working unprompted, same contract as ShellPluginTests' no-approver coverage.
        await File.WriteAllTextAsync(TempPath("unprompted-del.txt"), "content");

        var result = await _ops.DeleteFileAsync(TempPath("unprompted-del.txt"));

        Assert.Contains("Deleted", result);
    }
}
