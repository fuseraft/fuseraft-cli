using System.ComponentModel;
using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Core;
using fuseraft.Infrastructure;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Directory/file-management and read-only inspection tools for the "FileSystem" tool
/// surface — the stateless-per-turn half of what agents call alongside
/// <see cref="FileSystemPlugin"/>'s read/patch/write pipeline. Registered as a second object
/// under the "FileSystem" plugin name (see <c>PluginRegistry.RegisterAdditional</c>), so its
/// tool names stay unprefixed (<c>list_files</c>, not
/// <c>file_system_management_ops_list_files</c> — see <c>PluginRegistry.NoPrefixPlugins</c>).
///
/// Shares <see cref="FileSystemPlugin"/>'s per-turn read/write/patch <see cref="HashSet{T}"/>
/// instances by reference (constructor-injected from the owning instance) so
/// <see cref="FileSystemSandbox.InvalidatePathAsync"/> clears entries the read/write pipeline
/// added, and a single <c>FileSystemPlugin.BeginTurn()</c> resets both objects' view of
/// per-turn state together — this class does not implement <c>ITurnResettable</c> itself since
/// it owns no state, only borrowed references.
/// </summary>
internal sealed class FileSystemManagementOps
{
    private readonly string? _sandboxRoot;
    private readonly IReadOnlyList<string> _exemptedPrefixes;
    private readonly IncludedRootsState _includedRoots;
    private readonly string _summaryDir;
    private readonly SessionReadCache? _sessionCache;
    private readonly FileVersionStore? _versionStore;
    private readonly HashSet<string> _readThisTurn;
    private readonly HashSet<string> _writtenThisTurn;
    private readonly HashSet<string> _patchedThisTurn;
    private readonly UndoSnapshotStore _undoStore;
    private readonly Func<string, string, Task<bool>>? _approveAction;
    private readonly Matcher? _denyMatcher;

    internal FileSystemManagementOps(
        FileSystemPlugin owner,
        string? sandboxRoot = null,
        SessionReadCache? sessionCache = null,
        FileVersionStore? versionStore = null,
        IReadOnlyList<string>? exemptedPaths = null,
        IncludedRootsState? includedRoots = null)
    {
        _sandboxRoot      = sandboxRoot is not null ? FuseraftPaths.ExpandPath(sandboxRoot) : null;
        _exemptedPrefixes = (exemptedPaths ?? [])
            .Select(p => FuseraftPaths.ExpandPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToList();
        _includedRoots    = includedRoots ?? IncludedRootsState.Empty;
        var baseDir       = _sandboxRoot ?? Directory.GetCurrentDirectory();
        _summaryDir       = FuseraftPaths.FileSummariesDir(baseDir);
        _sessionCache     = sessionCache;
        _versionStore     = versionStore;
        _readThisTurn     = owner.ReadThisTurnState;
        _writtenThisTurn  = owner.WrittenThisTurnState;
        _patchedThisTurn  = owner.PatchedThisTurnState;
        _undoStore        = owner.UndoStore;
        _approveAction    = owner.ApproveAction;
        _denyMatcher      = owner.DenyMatcher;
    }

    [Description("Search one file (grep) with context lines. Cheaper than full read_file. To search a directory, use search_content.")]
    public async Task<string> GrepFileAsync(
        [Description("File path (one file, not a directory).")] string path,
        [Description("Text or regex pattern.")] string pattern,
        [Description("Context lines around match.")] int contextLines = 2,
        [Description("Max matches.")] int maxMatches = 30,
        CancellationToken cancellationToken = default)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "grep_file", _approveAction);
        if (denial is not null) return denial;

        // Models often reach for grep_file to search a folder; "File not found" for a folder
        // that exists reads as "it isn't there", so name the tool that does what they meant.
        if (Directory.Exists(resolved))
            return PluginResult.Error(
                $"'{resolved}' is a directory. grep_file searches one file. " +
                $"To search every file under it, call search_content(query: \"{pattern}\", directory: \"{resolved}\").");

        if (!File.Exists(resolved))
            return PluginResult.Error($"File not found: {resolved}");

        // StreamReader.ReadLineAsync doesn't throw on binary content (invalid UTF-8 just
        // becomes replacement characters), so a compiled .dll/.pdb would otherwise "match" and
        // return a single line spanning hundreds of KB if it lacks a newline byte for a long
        // stretch. Reject up front rather than read a possibly huge line into memory first.
        if (BinaryFileSniffer.LooksBinary(resolved))
            return PluginResult.Error($"'{resolved}' looks like a binary file — grep_file only searches text.");

        // Some models HTML-encode characters in tool arguments (e.g. &lt; for <), but XML
        // files also store "&lt;" literally — match either form.
        var regexPattern = HtmlEntityArtifacts.MatchEitherForm(pattern);

        System.Text.RegularExpressions.Regex regex;
        try
        {
            regex = new System.Text.RegularExpressions.Regex(
                regexPattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.Multiline,
                TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException ex)
        {
            return PluginResult.Error($"Invalid pattern '{pattern}': {ex.Message}");
        }

        var ctx        = Math.Max(0, contextLines);
        var sb         = new System.Text.StringBuilder();
        int matches    = 0;
        int lineNumber = 0;
        int lastOutput = -1;
        int postCtxLeft = 0;
        var preCtxBuf  = new Queue<(int Num, string Text)>();

        using (var reader = new StreamReader(resolved))
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;

                if (matches >= maxMatches) continue; // drain to count total lines

                // Match against the whole line, then render it through MatchExcerpt: a line
                // over the cap (one-line XML, a minified bundle) comes back as a window around
                // each match rather than a prefix that may not contain the match at all.
                var excerpts = MatchExcerpt.For(line, regex);
                if (excerpts.Count > 0)
                {
                    matches++;

                    // Separator if there is a gap before the pre-context window.
                    var firstPre = preCtxBuf.Count > 0 ? preCtxBuf.Peek().Num : lineNumber;
                    if (sb.Length > 0 && firstPre > lastOutput + 1)
                        sb.AppendLine("  ---");

                    foreach (var (n, t) in preCtxBuf)
                    {
                        sb.AppendLine($"{n,6}: {t}");
                        lastOutput = n;
                    }
                    preCtxBuf.Clear();

                    foreach (var excerpt in excerpts)
                        sb.AppendLine($"{lineNumber,6}: {excerpt}");
                    lastOutput  = lineNumber;
                    postCtxLeft = ctx;
                }
                else if (postCtxLeft > 0)
                {
                    sb.AppendLine($"{lineNumber,6}: {MatchExcerpt.Context(line)}");
                    lastOutput = lineNumber;
                    postCtxLeft--;
                }
                else
                {
                    preCtxBuf.Enqueue((lineNumber, MatchExcerpt.Context(line)));
                    if (preCtxBuf.Count > ctx) preCtxBuf.Dequeue();
                }
            }
        }

        if (matches == 0)
            return PluginResult.Info($"No matches for '{pattern}' in {resolved}");

        var header = $"[{matches} match(s) in {resolved} ({lineNumber} lines total)]\n";
        if (matches >= maxMatches)
            header += $"[Result capped at {maxMatches} matches — use a more specific pattern to narrow results.]\n";

        return header + sb.ToString().TrimEnd();
    }

    // Absolute ceiling on maxResults regardless of what the caller requests — keeps a single
    // call from dumping an unbounded listing into context in a very large tree.
    private const int ListFilesHardCap = 500;

    private const int MaxListedSubdirs = 50;

    // Level by level, so a capped listing covers the top of every subtree instead of exhausting
    // the cap inside whichever subdirectory the file system happens to return first (a vendored
    // dependency, a large model project) and never reaching the folder the user named. Excluded
    // trees (bin, obj, node_modules, …) are skipped without being entered, and a directory that
    // can't be read is skipped rather than ending the walk, and so is a link to one outside the sandbox.
    private IEnumerable<string> WalkBreadthFirst(string root, string pattern)
    {
        var includedRoots = _includedRoots.Snapshot();
        var pending = new Queue<string>([root]);
        while (pending.TryDequeue(out var dir))
        {
            foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(dir, pattern)))
                yield return file;
            foreach (var sub in SafeEnumerate(() => Directory.EnumerateDirectories(dir))
                         .Order(StringComparer.OrdinalIgnoreCase))
                if (!DirectoryFilters.IsExcluded(sub, root)
                    && (!FileSystemSandbox.IsLink(sub)
                        || FileSystemSandbox.ResolveSafe(sub, _sandboxRoot, _exemptedPrefixes, includedRoots, out _, _denyMatcher) is null))
                    pending.Enqueue(sub);
        }
    }

    private static List<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
    {
        try { return enumerate().ToList(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return []; }
    }

    [Description("List files recursively, shallowest first. A truncated listing says so and names the top-level folders.")]
    public string ListFiles(
        [Description("Directory path.")] string directory,
        [Description("Glob, e.g. '*.cs', or an exact filename to find a known file.")] string pattern = "*",
        [Description("Max results (up to 500).")] int maxResults = 100)
    {
        var denial = FileSystemSandbox.ResolveSafe(directory, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        if (denial is not null) return denial;

        if (!Directory.Exists(resolved))
        {
            if (File.Exists(resolved))
                return PluginResult.Error(
                    $"'{resolved}' is a file, not a directory. " +
                    $"Use read_file to read its content, or call list_files on its parent: " +
                    $"'{Path.GetDirectoryName(resolved) ?? resolved}'");
            return PluginResult.Error($"Directory not found: {resolved}");
        }

        var maxFiles = Math.Clamp(maxResults, 1, ListFilesHardCap);
        var files = WalkBreadthFirst(resolved, pattern).Take(maxFiles + 1).ToList();

        if (files.Count == 0)
            return PluginResult.Info("No files matched.");

        var truncated = files.Count > maxFiles;
        if (truncated) files.RemoveAt(files.Count - 1);

        var result = string.Join("\n", files);
        if (truncated)
        {
            result += $"\n\n[TRUNCATED — showing first {maxFiles} matches, shallowest first; more exist " +
                      "deeper down. Narrow with a more specific 'directory' or 'pattern' rather than only " +
                      "raising maxResults.]";
            var subdirs = SafeEnumerate(() => Directory.EnumerateDirectories(resolved))
                .Where(d => !DirectoryFilters.IsExcluded(d, resolved))
                .Select(d => Path.GetFileName(d) + Path.DirectorySeparatorChar)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (subdirs.Count > 0)
                result += $"\n[Top-level folders in {resolved}: " +
                          string.Join(", ", subdirs.Take(MaxListedSubdirs)) +
                          (subdirs.Count > MaxListedSubdirs ? $", … (+{subdirs.Count - MaxListedSubdirs} more)" : "") + "]";
        }

        return result;
    }

    [Description("Delete a file.")]
    public async Task<string> DeleteFileAsync([Description("File path.")] string path)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "delete_file", _approveAction);
        if (denial is not null) return denial;

        if (!File.Exists(resolved))
            return PluginResult.Info($"File does not exist: {resolved}");

        if (_approveAction is not null && !await _approveAction("delete_file", resolved))
            return PluginResult.Denied("File delete blocked by user.");

        await _undoStore.RecordBeforeMutationAsync(resolved);
        File.Delete(resolved);
        await FileSystemSandbox.InvalidatePathAsync(
            resolved, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
        return PluginResult.Ok($"Deleted: {resolved}");
    }

    [Description("File/directory metadata: size, timestamps, permissions, write version. Cheaper than read_file to check existence or staleness.")]
    public async Task<string> GetFileInfoAsync([Description("File or directory path.")] string path)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "get_file_info", _approveAction);
        if (denial is not null) return denial;

        var isFile = File.Exists(resolved);
        var isDir  = Directory.Exists(resolved);
        if (!isFile && !isDir)
            return PluginResult.Error($"Path not found: {resolved}");

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Path:     {resolved}");
        sb.AppendLine($"Type:     {(isDir ? "directory" : "file")}");

        if (isFile)
        {
            var fi = new FileInfo(resolved);
            sb.AppendLine($"Size:     {fi.Length:N0} bytes");
            sb.AppendLine($"Created:  {FormatUtcWithLocal(fi.CreationTimeUtc)}");
            sb.AppendLine($"Modified: {FormatUtcWithLocal(fi.LastWriteTimeUtc)}");

            var record = _versionStore is not null ? await _versionStore.StatAsync(resolved) : null;
            sb.AppendLine(record is not null
                ? $"Version:  {record.Version} (hash: {record.ContentHash ?? "(none)"})"
                : "Version:  NOT_TRACKED");
        }
        else
        {
            var di = new DirectoryInfo(resolved);
            sb.AppendLine($"Created:  {FormatUtcWithLocal(di.CreationTimeUtc)}");
            sb.AppendLine($"Modified: {FormatUtcWithLocal(di.LastWriteTimeUtc)}");
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode    = File.GetUnixFileMode(resolved);
                var octal   = Convert.ToString((int)mode & 0777, 8).PadLeft(3, '0');
                var rwx     = new char[9];
                rwx[0] = mode.HasFlag(UnixFileMode.UserRead)      ? 'r' : '-';
                rwx[1] = mode.HasFlag(UnixFileMode.UserWrite)     ? 'w' : '-';
                rwx[2] = mode.HasFlag(UnixFileMode.UserExecute)   ? 'x' : '-';
                rwx[3] = mode.HasFlag(UnixFileMode.GroupRead)     ? 'r' : '-';
                rwx[4] = mode.HasFlag(UnixFileMode.GroupWrite)    ? 'w' : '-';
                rwx[5] = mode.HasFlag(UnixFileMode.GroupExecute)  ? 'x' : '-';
                rwx[6] = mode.HasFlag(UnixFileMode.OtherRead)     ? 'r' : '-';
                rwx[7] = mode.HasFlag(UnixFileMode.OtherWrite)    ? 'w' : '-';
                rwx[8] = mode.HasFlag(UnixFileMode.OtherExecute)  ? 'x' : '-';
                sb.AppendLine($"Permissions: {new string(rwx)} ({octal})");
            }
            catch { /* best effort — some virtual filesystems don't support GetUnixFileMode */ }
        }

        return sb.ToString().TrimEnd();
    }

    [Description("Look at a file read_file can't open as text, judged by its contents. An image (PNG, JPEG, GIF, WebP, or an " +
                 "iPhone's HEIC when the machine can convert it) is attached for you to see, with its size in pixels; this needs " +
                 "a model that accepts images. A document (PDF, Word, Excel, PowerPoint, OpenDocument, RTF, HTML, CSV) gives its " +
                 "text; a scanned PDF's pages are attached as pictures to read. An email (.eml, Outlook .msg) gives its headers, " +
                 "body and attachments' text, with photos attached. An archive (zip, tar, tar.gz) lists its entries, and anything " +
                 "else gives its type, size and SHA-256. Read-only.")]
    public async Task<string> InspectFileAsync(
        [Description("File path.")] string path,
        [Description("For a PDF: the pages to show as pictures, like \"3\" or \"2-5\" (at most 4). Leave it out to see the scanned pages.")] string? pages = null)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "inspect_file", _approveAction);
        if (denial is not null) return denial;
        if (Directory.Exists(resolved)) return PluginResult.Error($"{resolved} is a directory. Use list_files.");
        if (!File.Exists(resolved)) return PluginResult.Error($"Path not found: {resolved}");

        try
        {
            return FileInspector.Inspect(resolved, pages).Text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PluginResult.Error($"Couldn't read {resolved}: {ex.Message}");
        }
    }

    // Pairs the UTC timestamp with local time so neither direction needs manual arithmetic
    // to reconcile against wall-clock times mentioned by the user or seen in other tools.
    private static string FormatUtcWithLocal(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return $"{utc:yyyy-MM-dd HH:mm:ss} UTC ({local:yyyy-MM-dd HH:mm:ss} local)";
    }

    [Description("Set Unix file permissions (chmod). No-op on Windows.")]
    public async Task<string> SetPermissionsAsync(
        [Description("File or directory path.")] string path,
        [Description("Octal mode, e.g. '755' or '644'.")] string mode)
    {
        if (OperatingSystem.IsWindows())
            return PluginResult.Info("SetPermissions is not supported on Windows.");

        if (string.IsNullOrWhiteSpace(mode) || !System.Text.RegularExpressions.Regex.IsMatch(mode, @"^[0-7]{3,4}$"))
            return PluginResult.Error($"Invalid mode '{mode}'. Supply a 3- or 4-digit octal string such as '755' or '0644'.");

        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "set_permissions", _approveAction);
        if (denial is not null) return denial;

        if (!File.Exists(resolved) && !Directory.Exists(resolved))
            return PluginResult.Error($"Path not found: {resolved}");

        if (_approveAction is not null && !await _approveAction("set_permissions", $"{resolved} → {mode}"))
            return PluginResult.Denied("Permission change blocked by user.");

        try
        {
            var unixMode = (UnixFileMode)Convert.ToInt32(mode, 8);
            File.SetUnixFileMode(resolved, unixMode);
            return PluginResult.Ok($"Permissions set to {mode} on '{resolved}'.");
        }
        catch (Exception ex)
        {
            return PluginResult.Error($"Failed to set permissions: {ex.Message}");
        }
    }

    [Description("Create a directory (including parents).")]
    public async Task<string> CreateDirectoryAsync([Description("Directory path.")] string path)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "create_directory", _approveAction);
        if (denial is not null) return denial;

        if (_approveAction is not null && !await _approveAction("create_directory", resolved))
            return PluginResult.Denied("Directory creation blocked by user.");

        Directory.CreateDirectory(resolved);
        return PluginResult.Ok($"Directory ready: {resolved}");
    }

    [Description("Delete a directory.")]
    public async Task<string> DeleteDirectoryAsync(
        [Description("Directory path.")] string path,
        [Description("Delete non-empty directories recursively.")] bool recursive = false)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "delete_directory", _approveAction);
        if (denial is not null) return denial;

        if (!Directory.Exists(resolved))
            return PluginResult.Info($"Directory does not exist: {resolved}");

        // Refuse to delete the sandbox root itself, or any configured included (--include) root —
        // an included root deserves the same protection as the primary one, otherwise --include
        // introduces a strictly-worse-than-before failure mode (a whole extra project root
        // becomes rm-able where the primary root never was).
        {
            var comparison    = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var resolvedCheck = resolved.TrimEnd(Path.DirectorySeparatorChar);
            var protectedRoots = (_sandboxRoot is not null ? [_sandboxRoot] : Array.Empty<string>())
                .Concat(_includedRoots.Snapshot());
            if (protectedRoots.Any(r => string.Equals(r.TrimEnd(Path.DirectorySeparatorChar), resolvedCheck, comparison)))
                return PluginResult.Denied("Cannot delete the sandbox root directory.");
        }

        if (_approveAction is not null && !await _approveAction("delete_directory", resolved))
            return PluginResult.Denied("Directory delete blocked by user.");

        // Enumerate all contained files before deletion so their state can be invalidated
        // after the directory tree is gone.
        var files = Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories).ToList();

        Directory.Delete(resolved, recursive);

        foreach (var file in files)
            await FileSystemSandbox.InvalidatePathAsync(
                file, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);

        return PluginResult.Ok($"Deleted directory: {resolved}");
    }

    [Description("Copy a file.")]
    public async Task<string> CopyFileAsync(
        [Description("Source path.")] string source,
        [Description("Destination path.")] string destination,
        [Description("Overwrite if destination exists.")] bool overwrite = false)
    {
        var srcDenial = FileSystemSandbox.ResolveSafe(source, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolvedSrc, _denyMatcher);
        srcDenial = await _includedRoots.DenyOrEscalateAsync(srcDenial, resolvedSrc, "copy_file", _approveAction);
        if (srcDenial is not null) return srcDenial;

        var dstDenial = FileSystemSandbox.ResolveSafe(destination, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolvedDst, _denyMatcher);
        dstDenial = await _includedRoots.DenyOrEscalateAsync(dstDenial, resolvedDst, "copy_file", _approveAction);
        if (dstDenial is not null) return dstDenial;

        if (!File.Exists(resolvedSrc))
            return PluginResult.Error($"Source not found: {resolvedSrc}");

        if (!overwrite && File.Exists(resolvedDst))
            return PluginResult.Error($"Destination already exists: {resolvedDst}. Set overwrite=true to replace it.");

        if (_approveAction is not null && !await _approveAction("copy_file", $"{resolvedSrc} → {resolvedDst}"))
            return PluginResult.Denied("File copy blocked by user.");

        var dir = Path.GetDirectoryName(resolvedDst);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Only the destination is mutated — the source is read-only for a copy.
        await _undoStore.RecordBeforeMutationAsync(resolvedDst);
        await Task.Run(() => File.Copy(resolvedSrc, resolvedDst, overwrite));
        await FileSystemSandbox.InvalidatePathAsync(
            resolvedDst, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
        _sessionCache?.RecordWrite(resolvedDst, new FileInfo(resolvedDst));
        return PluginResult.Ok($"Copied '{resolvedSrc}' → '{resolvedDst}'");
    }

    [Description("Move or rename a file or directory.")]
    public async Task<string> MoveFileAsync(
        [Description("Source path.")] string source,
        [Description("Destination path.")] string destination,
        [Description("Overwrite if destination file exists.")] bool overwrite = false)
    {
        var srcDenial = FileSystemSandbox.ResolveSafe(source, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolvedSrc, _denyMatcher);
        srcDenial = await _includedRoots.DenyOrEscalateAsync(srcDenial, resolvedSrc, "move_file", _approveAction);
        if (srcDenial is not null) return srcDenial;

        var dstDenial = FileSystemSandbox.ResolveSafe(destination, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolvedDst, _denyMatcher);
        dstDenial = await _includedRoots.DenyOrEscalateAsync(dstDenial, resolvedDst, "move_file", _approveAction);
        if (dstDenial is not null) return dstDenial;

        if (_approveAction is not null && !await _approveAction("move_file", $"{resolvedSrc} → {resolvedDst}"))
            return PluginResult.Denied("File move blocked by user.");

        if (Directory.Exists(resolvedSrc))
        {
            if (Directory.Exists(resolvedDst))
                return PluginResult.Error($"Destination directory already exists: {resolvedDst}");
            var dstParent = Path.GetDirectoryName(resolvedDst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
            // Enumerate files before the move so we have the source paths for invalidation
            // and so each file's pre-move state (at both its source and destination path) can
            // be snapshotted for /undo before Directory.Move makes that state unrecoverable.
            var movedFiles = Directory.EnumerateFiles(resolvedSrc, "*", SearchOption.AllDirectories).ToList();
            foreach (var srcFile in movedFiles)
            {
                await _undoStore.RecordBeforeMutationAsync(srcFile);
                var dstFile = Path.Combine(resolvedDst, Path.GetRelativePath(resolvedSrc, srcFile));
                await _undoStore.RecordBeforeMutationAsync(dstFile);
            }
            Directory.Move(resolvedSrc, resolvedDst);
            foreach (var srcFile in movedFiles)
            {
                await FileSystemSandbox.InvalidatePathAsync(
                    srcFile, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
                var dstFile = Path.Combine(resolvedDst, Path.GetRelativePath(resolvedSrc, srcFile));
                await FileSystemSandbox.InvalidatePathAsync(
                    dstFile, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
            }
            return PluginResult.Ok($"Moved directory '{resolvedSrc}' → '{resolvedDst}'");
        }

        if (File.Exists(resolvedSrc))
        {
            if (!overwrite && File.Exists(resolvedDst))
                return PluginResult.Error($"Destination already exists: {resolvedDst}. Set overwrite=true to replace it.");
            var dstParent = Path.GetDirectoryName(resolvedDst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
            // Record both sides before the move: the source snapshot lets /undo recreate the
            // file where it was, and the destination snapshot lets /undo either remove it
            // (if nothing was there before) or restore whatever it overwrote.
            await _undoStore.RecordBeforeMutationAsync(resolvedSrc);
            await _undoStore.RecordBeforeMutationAsync(resolvedDst);
            File.Move(resolvedSrc, resolvedDst, overwrite);
            await FileSystemSandbox.InvalidatePathAsync(
                resolvedSrc, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
            await FileSystemSandbox.InvalidatePathAsync(
                resolvedDst, _summaryDir, _readThisTurn, _writtenThisTurn, _patchedThisTurn, _sessionCache, _versionStore);
            return PluginResult.Ok($"Moved '{resolvedSrc}' → '{resolvedDst}'");
        }

        return PluginResult.Error($"Source not found: {resolvedSrc}");
    }

    [Description("Get a cached summary or auto-preview of a file. Use before read_file on large files.")]
    public async Task<string> GetFileSummaryAsync(
        [Description("File path.")] string path)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "get_file_summary", _approveAction);
        if (denial is not null) return denial;

        if (!File.Exists(resolved))
            return PluginResult.Error($"File not found: {resolved}");

        // Check for a cached summary.
        var summaryPath = FileSystemSandbox.SummaryPath(resolved, _summaryDir);
        if (File.Exists(summaryPath))
        {
            var cached = await File.ReadAllTextAsync(summaryPath);
            return $"[Cached summary for '{resolved}']\n{cached}";
        }

        // Same binary-content risk as ReadFileAsync/SearchPlugin: neither File.ReadAllLines
        // nor StreamPreviewLinesAsync throws on binary data, and a "first 30 lines" preview of
        // a compiled file with no newline byte for a long stretch would come back as one huge
        // line spanning most of the file.
        if (BinaryFileSniffer.LooksBinary(resolved))
            return PluginResult.Error($"'{resolved}' appears binary — cannot summarize as text. Use shell_run with 'file', 'strings', or 'xxd'.");

        // Auto-preview: first 30 lines + stats. For large files, stream rather than
        // allocating a full string array — same protection as ReadFileAsync's cold-read gate.
        var fileInfo = new FileInfo(resolved);
        string preview;
        string trailer;
        if (fileInfo.Length > FileSystemPlugin.LargeFileByteThreshold)
        {
            var (previewLines, totalLines, sizeBytes) = await FileSystemSandbox.StreamPreviewLinesAsync(resolved, 30);
            preview = string.Join('\n', previewLines);
            trailer = totalLines > 30
                ? $"\n\n[Auto-preview: showing first 30 of {totalLines:N0} lines ({sizeBytes:N0} bytes). " +
                  $"Use grep_file to locate specific content, or save_file_summary to store a " +
                  $"human-written summary for future turns.]"
                : $"\n\n[Full file — {totalLines} lines, {sizeBytes:N0} bytes.]";
        }
        else
        {
            var allLines  = await File.ReadAllLinesAsync(resolved);
            int lineCount = allLines.Length;
            long byteCount = fileInfo.Length;
            preview = string.Join('\n', allLines.Take(30));
            trailer = lineCount > 30
                ? $"\n\n[Auto-preview: showing first 30 of {lineCount} lines ({byteCount:N0} bytes). " +
                  $"Use grep_file to locate specific content, or save_file_summary to store a " +
                  $"human-written summary for future turns.]"
                : $"\n\n[Full file — {lineCount} lines, {byteCount:N0} bytes.]";
        }

        return preview + trailer;
    }

    [Description("Save a summary for future get_file_summary calls.")]
    public async Task<string> SaveFileSummaryAsync(
        [Description("File path.")] string path,
        [Description("Summary text.")] string summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
            return PluginResult.Error("summary must not be empty.");

        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, "save_file_summary", _approveAction);
        if (denial is not null) return denial;

        if (_approveAction is not null && !await _approveAction("save_file_summary", resolved))
            return PluginResult.Denied("Summary save blocked by user.");

        Directory.CreateDirectory(_summaryDir);
        var summaryPath = FileSystemSandbox.SummaryPath(resolved, _summaryDir);
        await File.WriteAllTextAsync(summaryPath, summary.Trim());

        return PluginResult.Ok($"Summary saved for '{resolved}' → {summaryPath}");
    }

    [Description("List files and subdirectories (non-recursive).")]
    public string ListDirectory(
        [Description("Directory path.")] string directory,
        [Description("Glob pattern, e.g. '*.cs'.")] string pattern = "*")
    {
        var denial = FileSystemSandbox.ResolveSafe(directory, _sandboxRoot, _exemptedPrefixes, _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        if (denial is not null) return denial;

        if (!Directory.Exists(resolved))
        {
            if (File.Exists(resolved))
                return PluginResult.Error(
                    $"'{resolved}' is a file, not a directory. " +
                    $"Use read_file to read its content, or call list_directory on its parent: " +
                    $"'{Path.GetDirectoryName(resolved) ?? resolved}'");
            return PluginResult.Error($"Directory not found: {resolved}");
        }

        const int maxEntries = 500;

        var dirs = Directory.EnumerateDirectories(resolved, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .Select(d => d + Path.DirectorySeparatorChar);

        var files = Directory.EnumerateFiles(resolved, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        var entries = dirs.Concat(files).Take(maxEntries + 1).ToList();

        if (entries.Count == 0)
            return PluginResult.Info("No entries matched.");

        var truncated = entries.Count > maxEntries;
        if (truncated) entries.RemoveAt(entries.Count - 1);

        var result = string.Join("\n", entries);
        if (truncated)
            result += $"\n\n[TRUNCATED — only first {maxEntries} entries shown. Use a more specific pattern to narrow results.]";

        return result;
    }
}
