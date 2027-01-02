using Microsoft.Extensions.Logging;

namespace fuseraft.Infrastructure.Storage;

/// <summary>
/// Whole-file writes a reader in any process sees either complete or not at all, a cross-process lock for a
/// read-modify-write, and moving a file that won't parse aside instead of writing over it. See docs/concurrency.md.
/// </summary>
public static class AtomicFile
{
    private const int ReplaceAttempts = 20;

    /// <summary>Writes <paramref name="text"/> beside <paramref name="path"/> and moves it over it, so a stop part way leaves the previous file.</summary>
    public static async Task WriteAllTextAsync(string path, string text, CancellationToken ct = default, bool ownerOnly = false)
    {
        var temp = PrepareTemp(path);
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(text.AsMemory(), ct);
                await writer.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            await ReplaceAsync(temp, path, ownerOnly, ct);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <inheritdoc cref="WriteAllTextAsync"/>
    public static void WriteAllText(string path, string text, bool ownerOnly = false)
    {
        var temp = PrepareTemp(path);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            ReplaceAsync(temp, path, ownerOnly, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>
    /// Holds an exclusive lock on <c>&lt;path&gt;.lock</c> until disposed, against every process (and every other holder in
    /// this one). The operating system drops it when the holder exits, so a crash never leaves it held.
    /// </summary>
    public static async Task<IDisposable> LockAsync(string path, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var lockPath = path + ".lock";
        var dir = Path.GetDirectoryName(Path.GetFullPath(lockPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        for (var delay = 5; ; delay = Math.Min(delay * 2, 100))
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(delay, ct);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(delay, ct);   // Windows reports a file being deleted or held this way
            }
        }
    }

    /// <summary>
    /// Moves a file that won't parse to <c>&lt;path&gt;.corrupt-&lt;time&gt;</c> so a write can't replace it with less, and says so.
    /// Returns where it went, or null when it was gone already.
    /// </summary>
    public static string? Quarantine(string path, ILogger? logger, string storeName, Exception? why = null)
    {
        var aside = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}";
        try
        {
            File.Move(path, aside);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "{Store}: '{Path}' doesn't parse and couldn't be moved aside.", storeName, path);
            throw;
        }
        logger?.LogWarning(why, "{Store}: '{Path}' doesn't parse; moved it to '{Aside}' and started a new one. Nothing in it was deleted.",
            storeName, path, aside);
        return aside;
    }

    private static string PrepareTemp(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return $"{full}.{Guid.NewGuid():N}.tmp";
    }

    // On Windows any open handle on the target (FileShare.Delete or not) refuses the move for as long as it's open: try again.
    private static async Task ReplaceAsync(string temp, string path, bool ownerOnly, CancellationToken ct)
    {
        if (ownerOnly && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
            {
                await Task.Delay(5 * attempt, ct);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
