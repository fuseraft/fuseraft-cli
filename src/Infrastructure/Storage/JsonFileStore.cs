using System.Text.Json;
using Microsoft.Extensions.Logging;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Storage;

/// <summary>
/// A JSON document on disk read and updated as a whole: <c>ChangeTracker</c>, <c>IntentLog</c>, <c>EvidenceStore</c>
/// and <c>FileVersionStore</c>. Saves are atomic (<see cref="AtomicFile"/>); an update holds a lock every process
/// respects; a file that won't parse is moved aside before anything is written over it. See docs/concurrency.md.
/// </summary>
internal sealed class JsonFileStore<T>(
    string path,
    JsonSerializerOptions jsonOpts,
    ILogger? logger,
    string storeName) where T : new()
{
    private readonly string path = FuseraftPaths.ExpandTilde(path);
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>The file this store reads and writes.</summary>
    public string Path => path;

    /// <summary>
    /// The saved document, or an empty one when there's none. A file that won't parse reads as empty with a warning
    /// and is left where it is: only an update moves it aside, so a reader never changes the disk.
    /// </summary>
    public async Task<T> LoadAsync(CancellationToken ct = default)
    {
        var (value, _) = await TryLoadAsync(ct).ConfigureAwait(false);
        return value;
    }

    public Task SaveAsync(T value, CancellationToken ct = default) =>
        AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(value, jsonOpts), ct);

    /// <summary>Read-only access under this process's lock. A save is atomic, so no reader in any process sees half of one.</summary>
    public async Task<TResult> ReadAsync<TResult>(Func<T, TResult> read, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return read(await LoadAsync(ct).ConfigureAwait(false));
        }
        finally { _lock.Release(); }
    }

    /// <summary>Load → mutate → save, holding the store's lock in this process and across processes.</summary>
    public async Task<TResult> WithLockAsync<TResult>(
        Func<T, Task<(T Updated, TResult Result)>> mutate,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var crossProcess = await AtomicFile.LockAsync(path, ct: ct).ConfigureAwait(false);
            var (current, corrupt) = await TryLoadAsync(ct).ConfigureAwait(false);
            if (corrupt is not null)
                AtomicFile.Quarantine(path, logger, storeName, corrupt);
            var (updated, result) = await mutate(current).ConfigureAwait(false);
            await SaveAsync(updated, ct).ConfigureAwait(false);
            return result;
        }
        finally { _lock.Release(); }
    }

    private async Task<(T Value, Exception? Corrupt)> TryLoadAsync(CancellationToken ct)
    {
        string raw;
        try
        {
            if (!File.Exists(path)) return (new T(), null);
            raw = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return (new T(), null); }
        catch (DirectoryNotFoundException) { return (new T(), null); }

        try
        {
            return (JsonSerializer.Deserialize<T>(raw, jsonOpts) ?? new T(), null);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "{Store}: '{Path}' doesn't parse; reading it as empty.", storeName, path);
            return (new T(), ex);
        }
    }
}
