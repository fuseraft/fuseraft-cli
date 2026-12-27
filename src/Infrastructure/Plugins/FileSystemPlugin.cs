using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Core;
using fuseraft.Infrastructure;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Gives agents read/write access to the local filesystem via the read/patch/write pipeline
/// (<see cref="ReadFileAsync"/>, <see cref="PatchFileAsync"/>, <see cref="WriteFileAsync"/>).
/// The directory-management and read-only inspection half of the "FileSystem" tool surface
/// (list/delete/copy/move/grep/summarize) lives on the sibling <see cref="FileSystemManagementOps"/>,
/// registered as a second object under the same "FileSystem" name (see
/// <c>PluginRegistry.RegisterAdditional</c>) — it borrows this class's per-turn
/// read/write/patch state by reference (<see cref="ReadThisTurnState"/> and friends) so
/// invalidations on either object stay consistent, and a single
/// <see cref="ITurnResettable.BeginTurn"/> resets both. Cross-cutting sandbox/cache logic used by both classes lives in the
/// stateless <see cref="FileSystemSandbox"/>; pure patch/write text-diffing helpers used only
/// by this class's pipeline live in <see cref="FilePatchDiffing"/>.
///
/// When <paramref name="sandboxRoot"/> is provided (recommended for production), all path
/// arguments are resolved to their absolute canonical form and rejected if they fall outside
/// the sandbox tree. This prevents path-traversal attacks and accidental access to sensitive
/// files such as SSH keys or environment files.
///
/// <paramref name="exemptedPaths"/> lists path prefixes that bypass the sandbox check.
/// Used to allow fuseraft's own runtime state directory (<c>~/.fuseraft/</c>) even when
/// a project sandbox is active, so agents can write session artifacts (briefs, events, etc.)
/// without those paths being denied.
/// </summary>
public sealed class FileSystemPlugin : ITurnResettable
{
    // Canonical form of the sandbox root, or null when unrestricted.
    private readonly string? _sandboxRoot;
    // Absolute path prefixes that are always accessible even when sandboxed.
    // Used to allow fuseraft's own runtime state dir (~/.fuseraft/) regardless of the project sandbox.
    private readonly IReadOnlyList<string> _exemptedPrefixes;
    // Session-wide additional allowed roots (--include, plus any HITL-approved sandbox-escape
    // grants) — shared by reference with every other sandboxed plugin. See IncludedRootsState.
    private readonly IncludedRootsState _includedRoots;
    private readonly int     _readFileSizeLimit;
    private readonly string  _summaryDir;
    private readonly FileVersionStore?  _versionStore;
    private readonly SessionReadCache?  _sessionCache;
    private readonly FileLedger?        _ledger;
    private readonly Action?            _onCacheHit;
    private readonly UndoSnapshotStore  _undoStore = new();
    private readonly Func<string, string, Task<bool>>? _approveAction;
    // Diff-aware approval hook for write_file/patch_file specifically — carries the actual
    // before/after content (action, path, oldContent, newContent) so the approver can render
    // a diff instead of just the bare path _approveAction gets. Fired once the final content
    // is known (post-normalization), right before the write lands on disk.
    private readonly Func<string, string, string, string, Task<bool>>? _approveWrite;

    // Glob patterns that are hard-denied for every FileSystem operation (read, write, and
    // metadata alike) — matched in FileSystemSandbox.ResolveSafe before any other check, so
    // these paths never reach the model's context regardless of what tool is used to reach
    // them. Null when no deny patterns are configured.
    private readonly Matcher? _denyMatcher;

    // Per-turn read cache: cleared at the start of each agent turn so re-reading the same
    // file within a single turn is caught and short-circuited before dumping redundant
    // content into the model's context.
    private readonly HashSet<string> _readThisTurn = new(StringComparer.OrdinalIgnoreCase);

    // Paths whose last read_file answer was a cache hint ("already read — content is in
    // context") rather than the content. Neither cache can see whether that earlier content
    // is still in context: compaction may have replaced it with an [ELIDED …] placeholder,
    // and the model is then told it has content it doesn't. So the hint is given once; asking
    // for the same file again reads it for real.
    private readonly HashSet<string> _cacheHinted = new(StringComparer.OrdinalIgnoreCase);

    // Paths that were successfully patch_file'd this turn. A write_file to any of these
    // paths is blocked: the write is derived from the agent's stale mental model, not the
    // current disk state, so it would silently clobber the patch that was just applied.
    private readonly HashSet<string> _patchedThisTurn = new(StringComparer.OrdinalIgnoreCase);

    // Paths written via write_file this turn. Used in CheckSessionCache to suppress the
    // session-level cache hit for the first within-turn read after a write, so agents can
    // still read back and verify what they just wrote. Cleared by BeginTurn().
    private readonly HashSet<string> _writtenThisTurn = new(StringComparer.OrdinalIgnoreCase);

    // Per-turn cumulative read budget (chars). Prevents individual tool calls from
    // individually respecting the per-call size limit while still collectively flooding
    // the in-turn context with hundreds of thousands of chars of file content — the
    // primary cause of 400k+ input-token turns. Cleared by BeginTurn().
    // Default: 150,000 chars ≈ 37,500 tokens, or whatever SetReadBudgetSource's callback says —
    // the REPL sizes it from the model's context budget. Agents making >N large file reads per
    // turn receive a "budget exhausted" error and must proceed with the context they have.
    private int _readBudgetUsed;
    private readonly int _readBudgetPerTurn;
    private Func<int>? _readBudgetSource;

    // Pre-read byte threshold: if the file exceeds this, stream just the first 30 lines +
    // a line count for the preview instead of allocating a full string array. Internal so
    // FileSystemManagementOps.GetFileSummaryAsync can apply the same threshold.
    internal const int LargeFileByteThreshold = 25_000;
    // maxLines values larger than this are treated as cold reads — an agent passing
    // maxLines: 99999 is asking for everything and should be gated the same as omitting it.
    private const int LargeFileColdReadLines  = 500;

    public FileSystemPlugin(string? sandboxRoot = null, int readFileSizeLimit = 20_000, int readBudgetPerTurn = 150_000, FileVersionStore? versionStore = null, SessionReadCache? sessionCache = null, Action? onCacheHit = null, IReadOnlyList<string>? exemptedPaths = null, Func<string, string, Task<bool>>? approveAction = null, Func<string, string, string, string, Task<bool>>? approveWrite = null, IncludedRootsState? includedRoots = null, IReadOnlyList<string>? denyPatterns = null, FileLedger? ledger = null)
    {
        _ledger            = ledger;
        _sandboxRoot       = sandboxRoot is not null ? FuseraftPaths.ExpandPath(sandboxRoot) : null;
        _exemptedPrefixes  = (exemptedPaths ?? [])
            .Select(p => FuseraftPaths.ExpandPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToList();
        _includedRoots     = includedRoots ?? IncludedRootsState.Empty;
        _readFileSizeLimit = readFileSizeLimit > 0 ? readFileSizeLimit : 20_000;
        _readBudgetPerTurn = readBudgetPerTurn > 0 ? readBudgetPerTurn : 150_000;
        var baseDir        = _sandboxRoot ?? Directory.GetCurrentDirectory();
        _summaryDir        = FuseraftPaths.FileSummariesDir(baseDir);
        _versionStore      = versionStore;
        _sessionCache      = sessionCache;
        _onCacheHit        = onCacheHit;
        _approveAction     = approveAction;
        _approveWrite      = approveWrite;
        _denyMatcher       = FileSystemSandbox.BuildDenyMatcher(denyPatterns);
    }

    /// <inheritdoc cref="ITurnResettable.BeginTurn"/>
    void ITurnResettable.BeginTurn()
    {
        _readThisTurn.Clear();
        _patchedThisTurn.Clear();
        _writtenThisTurn.Clear();
        _readBudgetUsed = 0;
        _undoStore.BeginTurn();
    }

    // Exposed so FileSystemManagementOps (registered as "FileSystem"'s second backing object,
    // see PluginRegistry.RegisterAdditional) shares the exact same per-turn HashSet instances —
    // InvalidatePathAsync calls from either object must clear entries the other one added.
    internal HashSet<string> ReadThisTurnState    => _readThisTurn;

    /// <summary>
    /// Sizes the per-turn read budget from <paramref name="source"/>, asked on every read so a
    /// model switch mid-session takes effect at once. A non-positive answer falls back to the
    /// budget given to the constructor.
    /// </summary>
    internal void SetReadBudgetSource(Func<int> source) => _readBudgetSource = source;

    private int ReadBudgetPerTurn =>
        _readBudgetSource?.Invoke() is > 0 and var chars ? chars : _readBudgetPerTurn;

    // The read record, cache hints, and budget in effect for the current call: a subagent's own
    // (see ReadScope) when one is running, otherwise the turn's.
    private HashSet<string> ReadSet   => ReadScope.Current?.Read ?? _readThisTurn;
    private HashSet<string> HintedSet => ReadScope.Current?.Hinted ?? _cacheHinted;
    private int ReadBudgetUsed
    {
        get => ReadScope.Current?.BudgetUsed ?? _readBudgetUsed;
        set
        {
            if (ReadScope.Current is { } scope) scope.BudgetUsed = value;
            else _readBudgetUsed = value;
        }
    }
    internal HashSet<string> WrittenThisTurnState => _writtenThisTurn;
    internal HashSet<string> PatchedThisTurnState => _patchedThisTurn;

    // REPL's /undo command. Disabled (no-op) until EnableUndoSnapshots is called — the session
    // ID needed to resolve a snapshot directory isn't known yet when this plugin is constructed
    // (see ReplCommand.cs, where FileSystemPlugin is built ~70 lines before the session ID is).
    internal UndoSnapshotStore UndoStore => _undoStore;
    internal void EnableUndoSnapshots(string snapshotDir) => _undoStore.Enable(snapshotDir);

    // Shared with FileSystemManagementOps so its own mutating ops (delete/copy/move/etc.) are
    // gated by the same --hitl approval hook as this class's write_file/patch_file, without
    // requiring every caller that constructs both objects to remember to pass it twice.
    internal Func<string, string, Task<bool>>? ApproveAction => _approveAction;

    /// <summary>The diff-aware approval prompt write_file goes through, or null when writes run without asking.</summary>
    internal Func<string, string, string, string, Task<bool>>? WriteApprover => _approveWrite;

    // Exposed so FileSystemManagementOps enforces the exact same deny policy as this class's
    // own read/write/patch pipeline, from one configured instance rather than two.
    internal Matcher? DenyMatcher => _denyMatcher;

    /// <summary>The denial an access to <paramref name="path"/> gets under this plugin's sandbox and deny patterns, or null when it's allowed.</summary>
    /// <summary>The refusal when <paramref name="path"/> falls under a deny rule (a secrets file), ignoring the sandbox.</summary>
    internal string? DenyRuleDenial(string path)
    {
        var resolved = FileSystemSandbox.ResolveAgainstRoot(path, _sandboxRoot);
        return FileSystemSandbox.MatchesDenyRule(_denyMatcher, resolved, _sandboxRoot) ? FileSystemSandbox.DenyRuleDenial(resolved) : null;
    }

    internal string? PathDenial(string path) =>
        FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out _, _denyMatcher);

    /// <summary>
    /// A file's raw text for an ACP agent's <c>fs/read_text_file</c>, under the same sandbox, deny patterns and binary check as
    /// <c>read_file</c>, without its paging, caching or line budget: the agent asked for the bytes, not a tool result.
    /// </summary>
    internal async Task<(string? Text, string? Denial)> ReadTextForClientAsync(string path, int? line, int? limit)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "read_file", _approveAction);
        if (denial is not null) return (null, denial);
        if (!File.Exists(resolved)) return (null, PluginResult.Error($"File not found: {resolved}"));
        if (BinaryFileSniffer.LooksBinary(resolved)) return (null, PluginResult.Error($"'{resolved}' appears binary."));

        var text = await File.ReadAllTextAsync(resolved);
        NoteSeen(resolved);
        if (line is null && limit is null) return (text, null);
        var lines = text.Split('\n');
        var start = Math.Clamp((line ?? 1) - 1, 0, lines.Length);
        var count = limit is > 0 ? Math.Min(limit.Value, lines.Length - start) : lines.Length - start;
        return (string.Join('\n', lines, start, count), null);
    }

    [Description("Read text file content. With no range, a file that fits in one call comes back whole; most do. Pass startLine+maxLines only for a file too big for that. Binary files rejected.")]
    public async Task<string> ReadFileAsync(
        [Description("File path.")] string path,
        [Description("1-based start line.")] int startLine = 1,
        [Description("Max lines to return.")] int maxLines = 0)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "read_file", _approveAction);
        if (denial is not null) return denial;

        if (!File.Exists(resolved))
            return PluginResult.Error($"File not found: {resolved}");

        // Compute FileInfo once — used by the session cache check and the cold-read gate.
        var fileInfo = new FileInfo(resolved);

        var cacheResult = CheckSessionCache(resolved, fileInfo, startLine, maxLines);
        if (cacheResult is not null) return cacheResult;

        // A notebook is JSON nobody reads as JSON: its cells, numbered for edit_notebook.
        if (startLine <= 1 && maxLines <= 0 && resolved.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase)
            && NotebookDocument.Parse(await File.ReadAllTextAsync(resolved), out _) is { } notebook)
        {
            NoteSeen(resolved);
            return notebook.Render(Path.GetFileName(resolved));
        }

        // Reject binary files early by sniffing the first few KB for null bytes.
        if (BinaryFileSniffer.LooksBinary(resolved))
            return PluginResult.Error(
                $"'{resolved}' appears binary — cannot read as text. Use inspect_file to look at it (images, documents, archives).");

        var effectiveStart = Math.Max(1, startLine);

        var largeFileResult = await GateLargeFileAsync(resolved, fileInfo, effectiveStart, maxLines);
        if (largeFileResult is not null) return largeFileResult;

        var allLines   = await File.ReadAllLinesAsync(resolved);
        var totalLines = allLines.Length;

        // An empty file (an __init__.py, say) has nothing to page through: any read of it is a successful empty read.
        if (totalLines == 0)
            effectiveStart = 1;
        else if (effectiveStart > totalLines)
            return PluginResult.Error(
                $"startLine {effectiveStart} exceeds file length ({totalLines} lines): {resolved}");

        // Slice to the requested range (convert to 0-based index).
        var slice = allLines.AsSpan(effectiveStart - 1);
        if (maxLines > 0 && slice.Length > maxLines)
            slice = slice[..maxLines];

        var budgetResult = ReadWithBudget(resolved, fileInfo, slice, effectiveStart, totalLines, startLine, maxLines, out var content);
        if (budgetResult is not null) return budgetResult;

        NoteSeen(resolved);
        return totalLines == 0 ? "(empty file)" : content!;
    }

    // A subagent's reads and writes aren't the parent's: the parent's own check around the subagent call reports what it changed.
    private void NoteSeen(string resolved)
    {
        if (ReadScope.Current is null) _ledger?.RecordSeen(resolved);
    }

    // A full rewrite built from a copy older than the file would quietly undo whatever changed it since.
    private string? StaleCopyDenial(string resolved) =>
        _ledger is not null && ReadScope.Current is null && _ledger.IsStale(resolved)
            ? PluginResult.Error(
                $"WRITE BLOCKED — '{resolved}' changed after you last read or wrote it, so content built from your copy " +
                "would undo that change. 1. Re-read it with read_file (startLine/maxLines for the part you need). " +
                "2. Then make the edit with patch_file, or write_file the full updated content.")
            : null;

    // Session-level read cache: if the file is in the cache and unchanged on disk
    // (matching mtime + size), return a hint instead of re-dumping the full content.
    // Only fires on cold reads (no startLine/maxLines override), same condition as the
    // per-turn cache below. After compaction the content may no longer be in context,
    // so agents can pass startLine/maxLines to force a targeted re-read.
    // Also handles the turn-level read cache — identical file reads within one agent turn
    // return a short reminder instead of re-dumping the full content into context. The cache
    // is cleared by ITurnResettable.BeginTurn() at the start of each agent turn.
    // Reads with a non-default range (startLine > 1 or maxLines > 0) bypass the cache
    // so agents can page through a file in sections.
    // Returns a result string when a cache hit is detected, or null to continue reading.
    private string? CheckSessionCache(string resolved, FileInfo fileInfo, int startLine, int maxLines)
    {
        // Asked again right after a hint: the content isn't in context after all.
        if (HintedSet.Remove(resolved)) return null;

        var hint = CacheHint(resolved, fileInfo, startLine, maxLines);
        if (hint is not null) HintedSet.Add(resolved);
        return hint;
    }

    private string? CacheHint(string resolved, FileInfo fileInfo, int startLine, int maxLines)
    {
        // A subagent's session-cache hint would point it at a read only the parent saw.
        if (startLine <= 1 && maxLines <= 0 && _sessionCache is not null && ReadScope.Current is null
            && !_writtenThisTurn.Contains(resolved)
            && _sessionCache.TryGetHit(resolved, fileInfo, out var cacheHit))
        {
            _onCacheHit?.Invoke();
            string hint;
            if (cacheHit!.ReadCount == 0)
            {
                var ago = FormatTimeAgo(DateTime.UtcNow - cacheHit.LastReadUtc);
                hint = $"'{resolved}' was written this session ({ago} ago) and has not changed " +
                       $"since. The content is in your conversation history via the write_file call " +
                       $"(unless compacted away). Use grep_file to search within it, or pass " +
                       $"startLine/maxLines to force a targeted re-read. If that content was " +
                       $"elided from your context, call read_file again to get it.";
            }
            else
            {
                var ago   = FormatTimeAgo(DateTime.UtcNow - cacheHit.LastReadUtc);
                var times = cacheHit.ReadCount == 1 ? "once" : $"{cacheHit.ReadCount} times";
                hint = $"'{resolved}' has not changed since it was last read this session " +
                       $"({times}, {ago} ago). Content from that read is in your conversation " +
                       $"history (unless compacted away). Use grep_file to locate a specific " +
                       $"section, or pass startLine/maxLines to force a targeted re-read. If that " +
                       $"content was elided from your context, call read_file again to get it.";
            }
            return PluginResult.Info(hint);
        }

        if (startLine <= 1 && maxLines <= 0 && ReadSet.Contains(resolved))
        {
            _onCacheHit?.Invoke();
            return PluginResult.Info(
                $"'{resolved}' already read this turn and unchanged since — work from that read, which is in context. " +
                $"If that content was elided from your context, call read_file again to get it.");
        }

        return null;
    }

    // Cold-read gate: fires when no meaningful maxLines cap is set ("give me everything"),
    // regardless of startLine — a large file requested from line 2 with no cap is just as
    // expensive as one from line 1. Byte pre-check avoids allocating a full string array
    // for a file we're about to redirect.
    // Returns a result string when the large-file gate fires (preview or budget error), or null to continue.
    private async Task<string?> GateLargeFileAsync(string resolved, FileInfo fileInfo, int effectiveStart, int maxLines)
    {
        bool isColdRead = maxLines <= 0 || maxLines > LargeFileColdReadLines;
        if (isColdRead && fileInfo.Length > LargeFileByteThreshold)
        {
            var (coldLines, coldLineCount, coldSizeBytes) = await FileSystemSandbox.StreamPreviewLinesAsync(resolved, 30);
            var preview = string.Join('\n', coldLines) +
                $"\n\n[Large file — {coldLineCount:N0} lines ({coldSizeBytes:N0} bytes). " +
                $"Cold-reading would flood your context. " +
                $"Use grep_file to locate the relevant section, then read_file with startLine/maxLines.]";
            if (ReadBudgetUsed + preview.Length > ReadBudgetPerTurn)
            {
                var remaining = ReadBudgetPerTurn - ReadBudgetUsed;
                if (remaining <= 0) return BudgetUsedUpResult();
                if (ReadBudgetUsed == 0)
                {
                    var allowed = Math.Max(1, Math.Min(preview.Length, ReadBudgetPerTurn));
                    preview = preview[..allowed] +
                              $"\n\n[Truncated to fit per-turn read budget of {ReadBudgetPerTurn:N0} chars. " +
                              $"Use grep_file or read_file with startLine/maxLines for narrower follow-up reads.]";
                }
                else
                {
                    var allowed = Math.Max(1, Math.Min(preview.Length, Math.Max(remaining, 1)));
                    preview = $"[Read budget nearly exhausted ({ReadBudgetUsed:N0}/{ReadBudgetPerTurn:N0} chars used this turn). " +
                              $"Returning a compact preview instead of failing so you can keep working. " +
                              $"Use grep_file/get_file_summary or narrow read_file ranges for any follow-up reads in this turn.]\n\n" +
                              preview[..allowed];
                }
            }
            // Not recorded as read: a 30-line preview isn't the file, and a later "already read"
            // hint would tell the model it has content it never saw.
            ReadBudgetUsed += preview.Length;
            return preview;
        }

        return null;
    }

    // Once the budget is fully spent, every further read this turn — any file, any range — would
    // come back empty. This used to return "nearly exhausted … use narrower read_file ranges"
    // plus a 1-char slice, which a model takes as advice and follows: in a live grok session it
    // spent 8 more full-context calls (~420k input tokens) on narrower reads, compaction and
    // context checks that could never succeed. So say plainly that nothing more can be read and
    // what to do instead. [DENIED] also counts toward the REPL's consecutive-failure cutoff, so a
    // model that keeps trying anyway is stopped within a few calls.
    private string BudgetUsedUpResult() =>
        $"[DENIED] This turn's read budget is used up ({ReadBudgetUsed:N0}/{ReadBudgetPerTurn:N0} chars). " +
        "No read_file call — any file, any line range — can return content again until the user's next message, " +
        "and compacting or checking context won't change that. Stop reading and answer now with what you already " +
        "have, naming the files or sections you didn't get to so the user can ask you to continue.";

    // Applies the character cap across the selected lines, checks the per-turn read budget,
    // appends a navigation hint when the output is a partial view, and records the read in
    // the session cache for full cold reads.
    // Returns an error string when the budget is exhausted, or null on success (content is set via out parameter).
    private string? ReadWithBudget(string resolved, FileInfo fileInfo, ReadOnlySpan<string> slice,
        int effectiveStart, int totalLines, int startLine, int maxLines, out string? content)
    {
        // Apply character cap across the selected lines.
        var sb = new System.Text.StringBuilder();
        int totalChars = 0;
        int linesIncluded = 0;
        bool charTruncated = false;

        foreach (var line in slice)
        {
            var lineWithNl = line + "\n";
            var available  = Math.Min(lineWithNl.Length, _readFileSizeLimit - totalChars);
            sb.Append(lineWithNl, 0, available);
            totalChars += available;
            linesIncluded++;
            if (totalChars >= _readFileSizeLimit) { charTruncated = true; break; }
        }

        var endLine = effectiveStart + linesIncluded - 1;
        var built   = sb.ToString();

        var budgetTrimmed = false;

        // Per-turn read budget: reject this read if adding its content would exceed the
        // cumulative char limit for this turn. Large numbers of file reads is the primary
        // driver of 400k+ input-token turns — once the budget is hit, the agent must
        // proceed with what it already has in context rather than reading more files.
        if (ReadBudgetUsed + built.Length > ReadBudgetPerTurn)
        {
            budgetTrimmed = true;
            if (ReadBudgetUsed == 0)
            {
                var allowed = Math.Max(1, Math.Min(built.Length, ReadBudgetPerTurn));
                built = built[..allowed] +
                        $"\n\n[Truncated to fit per-turn read budget of {ReadBudgetPerTurn:N0} chars. " +
                        $"Use grep_file/get_file_summary or narrow read_file ranges for follow-up reads.]";
            }
            else
            {
                var remaining = ReadBudgetPerTurn - ReadBudgetUsed;
                if (remaining <= 0)
                {
                    content = null;
                    return BudgetUsedUpResult();
                }
                var allowed = Math.Max(1, Math.Min(built.Length, remaining));
                built = $"[Read budget nearly exhausted ({ReadBudgetUsed:N0}/{ReadBudgetPerTurn:N0} chars used this turn). " +
                        $"Returning a compact slice instead of failing so you can keep working. " +
                        $"Use grep_file/get_file_summary or narrower read_file ranges for any follow-up reads in this turn.]\n\n" +
                        built[..allowed];
            }
        }

        ReadBudgetUsed += built.Length;

        built = AnnotateTypographicWarnings(built, effectiveStart, endLine, totalLines, startLine, maxLines, charTruncated);

        // Record reads that returned the whole file, so a later cold read of the same unchanged
        // file is short-circuited with an "already read" hint. Ranged reads aren't recorded —
        // agents requesting specific ranges are actively paging and should keep receiving
        // content — and neither is a cold read the char cap or read budget cut short: the
        // model has only part of the file, and the hint would say it has all of it.
        // A subagent's reads stay out of the session cache: the parent never saw that content.
        if (startLine <= 1 && maxLines <= 0 && !charTruncated && !budgetTrimmed)
        {
            ReadSet.Add(resolved);
            // The agent now has the patched content, so a write_file can't be stale.
            _patchedThisTurn.Remove(resolved);
            if (ReadScope.Current is null)
                _sessionCache?.RecordRead(resolved, fileInfo);
        }

        content = built;
        return null;
    }

    // Appends a navigation hint when the output is a partial view of the file.
    private static string AnnotateTypographicWarnings(string content, int effectiveStart, int endLine,
        int totalLines, int startLine, int maxLines, bool charTruncated)
    {
        bool lineTruncated = (maxLines > 0 && totalLines - effectiveStart + 1 > maxLines) || charTruncated;
        if (effectiveStart > 1 || lineTruncated)
        {
            var hint = charTruncated
                ? $"\n\n[TRUNCATED at char limit — showed lines {effectiveStart}–{endLine} of {totalLines}. " +
                  $"Use startLine={endLine + 1} to continue reading.]"
                : lineTruncated
                    ? $"\n\n[Showing lines {effectiveStart}–{endLine} of {totalLines}. " +
                      $"Use startLine={endLine + 1} to read the next section.]"
                    : $"\n\n[Showing lines {effectiveStart}–{endLine} of {totalLines}.]";
            content += hint;
        }
        return content;
    }

    [Description("Replace exact oldText with newText. oldText must occur exactly once in the file; include surrounding lines to make it unique. Preferred over write_file for edits.")]
    public async Task<string> PatchFileAsync(
        [Description("File path.")] string path,
        [Description("Exact text to replace.")] string oldText,
        [Description("Replacement text.")] string newText)
    {
        if (string.IsNullOrEmpty(oldText))
            return PluginResult.Error("oldText must not be empty.");

        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "patch_file", _approveAction);
        if (denial is not null) return denial;

        if (!File.Exists(resolved))
            return PluginResult.Error($"File not found: {resolved}");

        // Same binary-content risk as ReadFileAsync: File.ReadAllTextAsync doesn't throw on
        // binary data (invalid UTF-8 just becomes replacement characters), and a mismatch below
        // would hand the un-truncated, un-split "content" to ExtractExcerpt/FindFirstDifference,
        // which have no per-line cap of their own — a compiled file with no newline byte for a
        // long stretch would come back as one huge line in the mismatch hint.
        if (BinaryFileSniffer.LooksBinary(resolved))
            return PluginResult.Error($"'{resolved}' appears binary — cannot patch as text. Use shell_run with 'file', 'strings', or 'xxd'.");

        var encoding = DetectEncoding(resolved);
        var content = await File.ReadAllTextAsync(resolved, encoding);
        var ext     = Path.GetExtension(resolved).ToLowerInvariant();

        // Apply the same normalisations WriteFileAsync applies so that patch arguments are
        // consistent with what was actually written to disk.  Without this, over-escaped
        // quotes (\" instead of ") silently prevent the match even though the file and
        // oldText look identical when printed. An oldText that already occurs in the file
        // verbatim is taken as written; when it carries \" itself, so is newText — a
        // snippet such as \"1900-01-01\" from inside a correctly escaped Python string
        // must keep its escapes on both sides.
        var oldTextIsVerbatim = content.Replace("\r\n", "\n").Contains(oldText.Replace("\r\n", "\n"), StringComparison.Ordinal);
        var escapesAreReal    = oldTextIsVerbatim && oldText.Contains("\\\"");
        if (!oldTextIsVerbatim) oldText = FilePatchDiffing.NormalizePatchText(oldText, ext);
        if (!escapesAreReal)    newText = FilePatchDiffing.NormalizePatchText(newText, ext);

        // Normalise line endings in both the file content and the search text so that
        // \r\n / \n mismatches from tool-call JSON serialisation don't cause false misses.
        var normalContent = content.Replace("\r\n", "\n");
        var normalOld     = oldText.Replace("\r\n", "\n");
        var normalNew     = newText.Replace("\r\n", "\n");

        var elisionDenial = FilePatchDiffing.DetectElisionPlaceholder(normalNew);
        if (elisionDenial is not null) return elisionDenial;

        var idx = normalContent.IndexOf(normalOld, StringComparison.Ordinal);

        // An oldText copied from the end of a file usually carries a line break the file
        // doesn't end with. Match it at the end, and keep the file's missing final newline.
        if (idx < 0 && normalOld.EndsWith('\n'))
        {
            var trimmedOld = normalOld.TrimEnd('\n');
            if (trimmedOld.Length > 0 && normalContent.EndsWith(trimmedOld, StringComparison.Ordinal))
            {
                idx = normalContent.Length - trimmedOld.Length;
                for (var extra = normalOld.Length - trimmedOld.Length; extra > 0 && normalNew.EndsWith('\n'); extra--)
                    normalNew = normalNew[..^1];
                normalOld = trimmedOld;
            }
        }

        if (idx < 0)
        {
            // Release the write-once lock so write_file can serve as a recovery path.
            // Keeping the lock when oldText is not found leaves the agent with no valid
            // exit: patch_file cannot match, write_file is blocked, and the turn deadlocks.
            _patchedThisTurn.Remove(resolved);

            // Give the agent enough information to correct itself without a full re-read.
            var differenceHint = FilePatchDiffing.FindFirstDifference(normalContent, normalOld, out var differenceLine);
            var lineHint       = differenceHint.Length > 0 ? string.Empty : FilePatchDiffing.CountLines(normalContent, normalOld);
            var excerpt      = differenceLine > 0
                ? FilePatchDiffing.ExcerptAroundLine(normalContent, differenceLine, contextLines: 8)
                : FilePatchDiffing.ExtractExcerpt(normalContent, normalOld, contextLines: 8);
            var excerptNote  = excerpt.Length > 0
                ? $"\nNearest content in file:\n{excerpt}\n"
                : string.Empty;
            return PluginResult.Error(
                $"oldText not found in '{resolved}'. " +
                $"The text must match exactly, character for character, including whitespace and indentation " +
                $"(CRLF vs LF line endings don't matter; they're normalised). " +
                $"{differenceHint}" +
                $"{lineHint}" +
                $"{excerptNote}" +
                $"Read the file with read_file to get exact text before retrying patch_file.");
        }

        // Reject ambiguous matches — require the search string to be unique.
        var secondIdx = normalContent.IndexOf(normalOld, idx + 1, StringComparison.Ordinal);
        if (secondIdx >= 0)
        {
            // Say where, so the caller can widen oldText to be unique without re-reading the file.
            const int maxListed = 10;
            var where = FilePatchDiffing.OccurrenceLines(normalContent, normalOld, maxListed + 1);
            var listed = string.Join(", ", where.Take(maxListed));
            var more   = where.Count > maxListed ? ", …" : string.Empty;
            return PluginResult.Error(
                $"oldText appears more than once in '{resolved}' (matches start at lines {listed}{more}). " +
                $"Include more surrounding lines in oldText to make it unique.");
        }

        // Splice entirely in normalised (LF-only) space so that idx and normalOld.Length
        // stay in sync with the string being sliced.  Using the original CRLF content here
        // would drift: each \r\n before the match adds one extra character to content that
        // isn't present in normalContent, shifting the prefix/suffix boundaries and
        // corrupting the file.
        var patched = normalContent[..idx]
            + normalNew
            + normalContent[(idx + normalOld.Length)..];

        // Re-expand to CRLF when the file was originally Windows-style.
        if (content.Contains("\r\n"))
            patched = patched.Replace("\n", "\r\n");

        // Approval fires here — once `patched` (the exact content that will be written) is
        // known — rather than up front, so the approver sees the real diff and the user is
        // never prompted for a patch that would go on to fail oldText matching anyway.
        if (_approveWrite is not null && !await _approveWrite("patch_file", resolved, content, patched))
            return PluginResult.Denied("File patch blocked by user.");

        await _undoStore.RecordBeforeMutationAsync(resolved, knownContent: content);
        await File.WriteAllTextAsync(resolved, patched, encoding);
        NoteSeen(resolved);

        // Invalidate caches — content has changed.
        _readThisTurn.Remove(resolved);
        ReadScope.Current?.Read.Remove(resolved);
        _sessionCache?.Invalidate(resolved);
        var patchSp = FileSystemSandbox.SummaryPath(resolved, _summaryDir);
        if (File.Exists(patchSp)) File.Delete(patchSp);

        // Record that this path was patched so write_file can detect the pattern.
        _patchedThisTurn.Add(resolved);

        var oldLines = normalOld.Split('\n').Length;
        var newLines = normalNew.Split('\n').Length;
        return PluginResult.Ok(
            $"Patched '{resolved}': replaced {oldLines}-line block with {newLines}-line block " +
            $"at line {FilePatchDiffing.LineNumberAt(normalContent, idx)}.");
    }

    // Sniffs the file's byte-order mark so patch_file/write_file round-trip the same encoding
    // the file already had. File.ReadAllTextAsync/WriteAllTextAsync default to BOM-less UTF-8,
    // which silently strips a BOM (or mangles UTF-16/32 content) on every edit unless the
    // original encoding is detected and reused explicitly.
    private static System.Text.Encoding DetectEncoding(string path)
    {
        using var stream = File.OpenRead(path);
        // The default passed here is only used when no BOM is found, so it must be the
        // BOM-less UTF8 instance — Encoding.UTF8 is the BOM-emitting singleton, and using it
        // here would make DetectEncoding indistinguishable from "found a UTF-8 BOM", injecting
        // a BOM into every plain UTF-8 file this touches.
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true);
        reader.Peek();
        return reader.CurrentEncoding;
    }

    private static string FormatTimeAgo(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 60)  return $"{(int)elapsed.TotalSeconds}s";
        if (elapsed.TotalMinutes < 60)  return $"{(int)elapsed.TotalMinutes}m";
        return $"{elapsed.TotalHours:F1}h";
    }

    [Description("Create or overwrite a file. Prefer patch_file for edits on large files.")]
    public async Task<string> WriteFileAsync(
        [Description("File path.")] string path,
        [Description("File content.")] string content,
        [Description("Write verbatim. Otherwise fences around .json, literal \\n in one-line content, and smart quotes/dashes in source are repaired.")] bool raw = false,
        [Description("Fail with VERSION_MISMATCH if the file changed since this version (0 = no check).")] int baseVersion = 0)
    {
        if (content is null)
            return PluginResult.Error(
                "The 'content' parameter is required but was not provided. Pass the file text as 'content' separately.");

        var elisionDenial = FilePatchDiffing.DetectElisionPlaceholder(content);
        if (elisionDenial is not null) return elisionDenial;

        var (pathDenial, resolved) = await ValidateWritePathAsync(path);
        if (pathDenial is not null) return pathDenial;

        var staleDenial = StaleCopyDenial(resolved!);
        if (staleDenial is not null) return staleDenial;

        var versionDenial = await CheckVersionConflictAsync(resolved!, baseVersion);
        if (versionDenial is not null) return versionDenial;

        var truncationDenial = await FilePatchDiffing.EnsureFileExistsAsync(resolved!, content);
        if (truncationDenial is not null) return truncationDenial;

        var ext = Path.GetExtension(resolved!).ToLowerInvariant();

        var diffDenial = FilePatchDiffing.ComputeAndReportDiff(resolved!, content, ext, raw, out content, out bool normalised);
        if (diffDenial is not null) return diffDenial;

        // Approval fires here — once `content` is the exact, final, normalised text that will
        // be written — rather than up front, so the approver sees the real diff and the user is
        // never prompted for a write that would go on to fail version/truncation validation anyway.
        if (_approveWrite is not null)
        {
            var oldContent = File.Exists(resolved!)
                ? await File.ReadAllTextAsync(resolved!, DetectEncoding(resolved!))
                : string.Empty;
            if (!await _approveWrite("write_file", resolved!, oldContent, content))
                return PluginResult.Denied("File write blocked by user.");
        }

        return await CommitWriteAsync(resolved!, content, normalised);
    }

    [Description("Change one cell of a Jupyter notebook (.ipynb): replace its source, insert a new cell before index (index = cell count appends), or delete it. read_file shows the cells with their indexes. Replacing a code cell clears its outputs.")]
    public async Task<string> EditNotebookAsync(
        [Description("Notebook path.")] string path,
        [Description("0-based cell index.")] int cellIndex,
        [Description("The cell's new source (replace, insert).")] string? source = null,
        [Description("replace, insert or delete.")] string mode = "replace",
        [Description("code, markdown or raw: the new cell's type (insert), or a new type (replace). Default: code, or the cell's own.")] string? cellType = null)
    {
        var (pathDenial, resolved) = await ValidateWritePathAsync(path);
        if (pathDenial is not null) return pathDenial;
        if (!resolved!.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase))
            return PluginResult.Error($"{resolved} isn't a notebook (.ipynb). Use patch_file for other files.");
        if (!File.Exists(resolved))
            return PluginResult.Error($"File not found: {resolved}");

        var oldContent = await File.ReadAllTextAsync(resolved);
        if (NotebookDocument.Parse(oldContent, out var parseError) is not { } notebook)
            return PluginResult.Error($"{resolved} can't be edited as a notebook: {parseError}.");
        if (notebook.Edit(cellIndex, mode, source, cellType) is { } editError)
            return PluginResult.Error(editError);
        var content = notebook.Serialize();

        if (_approveWrite is not null && !await _approveWrite("edit_notebook", resolved, oldContent, content))
            return PluginResult.Denied("File write blocked by user.");
        await CommitWriteAsync(resolved, content, normalised: false);
        return $"{mode.Trim().ToLowerInvariant() switch { "insert" => "Inserted cell", "delete" => "Deleted cell", _ => "Replaced cell" }} {cellIndex} in {resolved}; it now has {notebook.Count} cell{(notebook.Count == 1 ? "" : "s")}.";
    }

    // Validates the path argument: checks for embedded newlines, resolves through the sandbox,
    // and blocks writes to paths that were already patch_file'd this turn.
    // Returns (denial, null) on failure, or (null, resolved) on success.
    private async Task<(string? Denial, string? Resolved)> ValidateWritePathAsync(string path)
    {
        // Guard against models that accidentally embed file content in the path argument
        // (e.g. passing "my/file.go\npackage main\n..." as the path). A valid path never
        // contains newline characters; anything after the first newline is almost certainly
        // file content that belongs in the content parameter instead.
        if (path.Contains('\n') || path.Contains('\r'))
            return (PluginResult.Error(
                "The 'path' argument contains a newline character, which is not valid in a " +
                "file path. Did you accidentally include file content in the path? " +
                "Pass the file path as 'path' and the file text as 'content' separately."), null);

        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "write_file", _approveAction);
        if (denial is not null) return (denial, null);

        // Block write_file on a path that was already patch_file'd this turn. The agent's
        // full-file content is derived from its pre-patch mental model and would silently
        // overwrite the patch that was just applied.
        if (_patchedThisTurn.Contains(resolved))
            return (PluginResult.Error(
                $"WRITE BLOCKED — '{resolved}' was already patched this turn. " +
                $"Calling write_file now would overwrite that patch with stale content. " +
                $"Use patch_file again for any additional edits."), null);

        return (null, resolved);
    }

    // Version conflict check: when baseVersion > 0, reject the write if the current
    // stored version differs so agents cannot silently overwrite concurrent changes.
    // Returns an error string on conflict, or null when the check passes.
    private async Task<string?> CheckVersionConflictAsync(string resolved, int baseVersion)
    {
        if (baseVersion > 0 && _versionStore is not null)
        {
            var currentVersion = await _versionStore.GetVersionAsync(resolved);
            if (currentVersion != baseVersion)
                return PluginResult.Error(
                    $"VERSION_MISMATCH: '{resolved}' is at version {currentVersion} " +
                    $"but baseVersion={baseVersion} was supplied. " +
                    $"Call get_file_info to read the current version, then reissue the write with the correct baseVersion.");
        }
        return null;
    }

    // Writes content to disk, invalidates caches, bumps the version store, and returns the
    // success result string.
    private async Task<string> CommitWriteAsync(string resolved, string content, bool normalised)
    {
        var dir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Preserve the existing file's encoding/BOM on overwrite so write_file never silently
        // strips a BOM the file had before this call. New files get plain BOM-less UTF-8.
        var encoding = File.Exists(resolved) ? DetectEncoding(resolved) : new System.Text.UTF8Encoding(false);
        await _undoStore.RecordBeforeMutationAsync(resolved);
        await File.WriteAllTextAsync(resolved, content, encoding);
        NoteSeen(resolved);

        // Allow a within-turn verification read by removing from the per-turn set.
        // Prime the session cache (ReadCount:0) so later-turn reads get a "was written"
        // hint instead of re-injecting the full content into context.
        // _writtenThisTurn suppresses the session-cache check for the first within-turn
        // read so agents can still verify the content they just wrote.
        _readThisTurn.Remove(resolved);
        ReadScope.Current?.Read.Remove(resolved);
        _writtenThisTurn.Add(resolved);
        _sessionCache?.RecordWrite(resolved, new FileInfo(resolved));

        // Bump the version store so get_file_info and future baseVersion checks stay accurate.
        int? newVersion = null;
        if (_versionStore is not null)
        {
            var hash = FileVersionStore.HashContent(content);
            newVersion = await _versionStore.BumpVersionAsync(resolved, hash);
        }

        var writeSp = FileSystemSandbox.SummaryPath(resolved, _summaryDir);
        if (File.Exists(writeSp)) File.Delete(writeSp);

        var note = normalised
            ? $" (content was normalised: code fences or over-escaped quotes were stripped)"
            : string.Empty;
        var versionNote = newVersion.HasValue ? $" [v{newVersion}]" : string.Empty;
        return PluginResult.Ok($"Written {content.Length} chars to {resolved}{note}{versionNote}");
    }

}
