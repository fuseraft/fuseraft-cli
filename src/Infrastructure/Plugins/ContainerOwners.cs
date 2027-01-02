using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Who owns a fuseraft container, so one a crashed fuseraft left behind can be removed and no other ever is. Each process
/// that starts a container registers under <c>~/.fuseraft/run/owners/&lt;id&gt;/</c>: an exclusive lock on <c>owner.lock</c>,
/// held for its whole life (the operating system drops it when the process dies), then <c>owner.json</c>. Its containers are
/// labelled with its random id and this host's key. A reaper removes a container only when the label names this host, the
/// owner's folder is in this registry and agrees, and the reaper can take the owner's lock. Anything else is kept.
/// </summary>
internal sealed partial class ContainerOwners : IDisposable
{
    private const string LabelVersion = "2";

    private static readonly Lazy<ContainerOwners> DefaultOwners = new(() =>
    {
        var owners = new ContainerOwners(Path.Combine(FuseraftPaths.GlobalRunRoot, "owners"), HostKey());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => owners.Dispose();
        return owners;
    });

    private readonly string _root;
    private readonly Lazy<FileStream?> _registration;
    private int _disposed;

    /// <summary>This user's registry, for this process.</summary>
    public static ContainerOwners Default => DefaultOwners.Value;

    /// <param name="root">The registry folder.</param>
    /// <param name="host">This host's key; null when it can't be told, which makes every container foreign.</param>
    internal ContainerOwners(string root, string? host)
    {
        _root = root;
        Host  = host;
        _registration = new(Register, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>This host's key, or null when it can't be established.</summary>
    public string? Host { get; }

    /// <summary>This process's owner id.</summary>
    public string SelfId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The <c>fuseraft.owner</c> label value for a container this process starts. Registers this process first.</summary>
    public string Label
    {
        get
        {
            _ = _registration.Value;
            return $"{LabelVersion}:{SelfId}:{Host ?? "unknown"}";
        }
    }

    /// <summary>What a <c>fuseraft.owner</c> label says.</summary>
    internal enum LabelKind { Current, OldFormat, Unreadable }

    /// <summary>Reads a label: the current format gives its owner id and host key.</summary>
    internal static LabelKind Parse(string? label, out string id, out string host)
    {
        id = host = "";
        var value = label?.Trim() ?? "";
        if (CurrentLabel().Match(value) is { Success: true } m)
        {
            id   = m.Groups["id"].Value;
            host = m.Groups["host"].Value;
            return LabelKind.Current;
        }
        return OldLabel().IsMatch(value) ? LabelKind.OldFormat : LabelKind.Unreadable;
    }

    /// <summary>
    /// Takes the lock of owner <paramref name="id"/> when it is provably a dead owner of this host in this registry, or
    /// returns null. Held until disposed, so no other reaper acts on the same owner meanwhile.
    /// </summary>
    public DeadOwner? TryClaimDead(string id)
    {
        if (Host is null || !OwnerId().IsMatch(id) || id == SelfId || FileLockingDisabled()) return null;
        var folder = Path.Combine(_root, id);
        try
        {
            // The record is written only once its owner holds the lock: a folder without one is never claimed.
            var record = JsonSerializer.Deserialize<OwnerRecord>(File.ReadAllText(Path.Combine(folder, "owner.json")));
            if (record is null || record.Id != id || record.Host != Host) return null;
            var lockStream = new FileStream(Path.Combine(folder, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return new DeadOwner(folder, lockStream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // With .NET's file locking switched off every lock "succeeds", so a live owner would look dead.
    internal static bool FileLockingDisabled() =>
        (AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled) ||
        Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING") is { } value &&
            (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private FileStream? Register()
    {
        var folder = Path.Combine(_root, SelfId);
        FileStream? lockStream = null;
        try
        {
            Directory.CreateDirectory(folder);
            lockStream = new FileStream(Path.Combine(folder, "owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            if (Host is not null)
                AtomicFile.WriteAllText(Path.Combine(folder, "owner.json"),
                    JsonSerializer.Serialize(new OwnerRecord(SelfId, Host, Environment.ProcessId, DateTimeOffset.UtcNow)), ownerOnly: true);
            return lockStream;
        }
        catch (Exception)
        {
            // Unregistered, this process's containers can't be reaped after a crash: a leak, never a wrong removal.
            lockStream?.Dispose();
            return null;
        }
    }

    private readonly ConcurrentDictionary<string, byte> _started = new(StringComparer.Ordinal);

    /// <summary>Notes a container about to start under this owner's label.</summary>
    public void Started(string name) => _started[name] = 0;

    /// <summary>Notes that a container this owner started is gone.</summary>
    public void Removed(string name) => _started.TryRemove(name, out _);

    /// <summary>Removes this process's registration if its containers are gone; otherwise releases it for a later reaper.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1 || !_registration.IsValueCreated || _registration.Value is not { } lockStream) return;
        if (_started.IsEmpty) Retire(Path.Combine(_root, SelfId), lockStream);
        else lockStream.Dispose();
    }

    // The record goes first, so a reaper that finds the folder without it leaves it. Windows won't delete the lock file
    // while it's open, so that happens once it's released: without the record, nothing can claim it meanwhile.
    private static void Retire(string folder, FileStream lockStream)
    {
        try { File.Delete(Path.Combine(folder, "owner.json")); } catch (Exception) { }
        try { File.Delete(Path.Combine(folder, "owner.lock")); } catch (Exception) { }
        lockStream.Dispose();
        try { File.Delete(Path.Combine(folder, "owner.lock")); } catch (Exception) { }
        try { Directory.Delete(folder); } catch (Exception) { }
    }

    /// <summary>A dead owner whose lock is held: its containers may be removed, then its registration retired.</summary>
    internal sealed class DeadOwner(string folder, FileStream lockStream) : IDisposable
    {
        private bool _retire;

        /// <summary>Removes the owner's registration when disposed: every container of it that was found is gone.</summary>
        public void RetireOnDispose() => _retire = true;

        public void Dispose()
        {
            if (_retire) Retire(folder, lockStream);
            else lockStream.Dispose();
        }
    }

    private sealed record OwnerRecord(string Id, string Host, int Pid, DateTimeOffset Created);

    /// <summary>
    /// A hash of this machine's id, its host name and, on Linux, this process's PID namespace, so another host, or a container
    /// sharing this one's runtime, never has the same key. Null when the machine id or namespace can't be read.
    /// </summary>
    internal static string? HostKey()
    {
        try
        {
            string? machine, pidNamespace = "";
            if (OperatingSystem.IsLinux())
            {
                machine = new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" }
                    .Where(File.Exists).Select(p => File.ReadAllText(p).Trim()).FirstOrDefault(v => v.Length > 0);
                pidNamespace = new FileInfo("/proc/self/ns/pid").LinkTarget;
                if (string.IsNullOrEmpty(pidNamespace)) return null;
            }
            else if (OperatingSystem.IsMacOS())
            {
                var uuid = new byte[16];
                var wait = new Timespec { Seconds = 5 };
                machine = GetHostUuid(uuid, ref wait) == 0 ? Convert.ToHexString(uuid) : null;
            }
            else return null;
            if (string.IsNullOrEmpty(machine)) return null;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{machine}\n{Environment.MachineName}\n{pidNamespace}"));
            return Convert.ToHexStringLower(hash)[..16];
        }
        catch (Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Seconds; public long Nanoseconds; }

    [DllImport("libc", EntryPoint = "gethostuuid")]
    private static extern int GetHostUuid(byte[] id, ref Timespec wait);

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex OwnerId();

    [GeneratedRegex("^2:(?<id>[0-9a-f]{32}):(?<host>[0-9a-f]{16})$")]
    private static partial Regex CurrentLabel();

    [GeneratedRegex(@"^\d+:\d+$")]
    private static partial Regex OldLabel();
}
