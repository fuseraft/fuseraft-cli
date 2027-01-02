using System.Text.Json;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Storage;

/// <summary>Who holds a session: the process, its host, when it took the session and what it runs.</summary>
public sealed record SessionOwner(int Pid, string Host, DateTimeOffset Since, string Command)
{
    public string Describe() =>
        $"process {Pid} on {Host}, since {Since.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({Command})";
}

/// <summary>
/// The one process that may drive a session: an exclusive lock on the session's <c>owner.lock</c>, held until disposed.
/// The operating system drops it when the process exits, a crash or kill included, so a dead owner never blocks the
/// session. Who holds it is in <c>owner.json</c> beside it. See docs/concurrency.md.
/// </summary>
public sealed class SessionLease : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly FileStream _lock;
    private readonly string _ownerPath;

    public string SessionId { get; }

    private SessionLease(string sessionId, FileStream lockStream, string ownerPath)
    {
        SessionId  = sessionId;
        _lock      = lockStream;
        _ownerPath = ownerPath;
    }

    /// <summary>Takes <paramref name="sessionId"/>, or returns null with the current owner (when it could be read) in <paramref name="owner"/>.</summary>
    public static SessionLease? TryAcquire(string sessionId, string projectSlug, string command, out SessionOwner? owner)
    {
        var lockPath  = FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionOwnerLock, sessionId, projectSlug);
        var ownerPath = FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionOwner, sessionId, projectSlug);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        FileStream? stream = null;
        // A moment's retry: IsHeld takes the lock for an instant to check it, and that must not refuse a real start.
        for (var attempt = 1; stream is null; attempt++)
        {
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5) { Thread.Sleep(20 * attempt); continue; }
                owner = ReadOwner(ownerPath);
                return null;
            }
        }

        owner = new SessionOwner(Environment.ProcessId, Environment.MachineName, DateTimeOffset.UtcNow, command);
        try
        {
            AtomicFile.WriteAllText(ownerPath, JsonSerializer.Serialize(owner, JsonOpts));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return new SessionLease(sessionId, stream, ownerPath);
    }

    /// <summary>Takes the session or throws <see cref="SessionOwnedException"/> naming its owner.</summary>
    public static SessionLease Acquire(string sessionId, string projectSlug, string command) =>
        TryAcquire(sessionId, projectSlug, command, out var owner) ?? throw new SessionOwnedException(sessionId, owner);

    /// <summary>True when a live process holds <paramref name="sessionId"/>. Taking and releasing the lock is the check.</summary>
    public static bool IsHeld(string sessionId, string projectSlug)
    {
        var lockPath = FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionOwnerLock, sessionId, projectSlug);
        if (!File.Exists(lockPath)) return false;
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static SessionOwner? ReadOwner(string ownerPath)
    {
        try { return JsonSerializer.Deserialize<SessionOwner>(File.ReadAllText(ownerPath), JsonOpts); }
        catch { return null; }
    }

    public void Dispose()
    {
        // The owner record goes first: once the lock is released a new owner may write its own.
        try { File.Delete(_ownerPath); } catch { /* best effort: the lock, not this record, decides ownership */ }
        _lock.Dispose();
    }
}

/// <summary>Another live process drives the session.</summary>
public sealed class SessionOwnedException(string sessionId, SessionOwner? owner)
    : InvalidOperationException(
        $"Session {sessionId} is already running" + (owner is null ? "" : $" in {owner.Describe()}") + ". " +
        "Only one process can drive a session: wait for it to finish or stop it, then resume it again.")
{
    public string SessionId { get; } = sessionId;
    public SessionOwner? Owner { get; } = owner;
}
