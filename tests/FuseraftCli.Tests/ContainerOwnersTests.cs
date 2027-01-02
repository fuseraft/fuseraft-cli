using System.Diagnostics;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

[Collection("ProcessWide")]
public sealed class ContainerOwnersTests : IDisposable
{
    internal const string Host = "0123456789abcdef";
    internal const string OtherHost = "fedcba9876543210";

    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-owners-").FullName;

    public void Dispose()
    {
        foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        Directory.Delete(_root, recursive: true);
    }

    private string Registry => Path.Combine(_root, "owners");

    /// <summary>The folder a crashed owner leaves: its record and an unlocked lock file.</summary>
    internal static string WriteDeadOwner(string registry, string id, string host = Host, string? record = null, bool lockFile = true)
    {
        var folder = Path.Combine(registry, id);
        Directory.CreateDirectory(folder);
        if (lockFile) File.WriteAllText(Path.Combine(folder, "owner.lock"), "");
        File.WriteAllText(Path.Combine(folder, "owner.json"),
            record ?? $$"""{"Id":"{{id}}","Host":"{{host}}","Pid":1,"Created":"2026-12-01T00:00:00+00:00"}""");
        return folder;
    }

    internal static string NewId() => Guid.NewGuid().ToString("N");

    [Fact]
    public void Label_RegistersThisProcess_HoldingItsLockBeforeItsRecordExists()
    {
        using var owners = new ContainerOwners(Registry, Host);

        var label = owners.Label;

        Assert.Equal($"2:{owners.SelfId}:{Host}", label);
        var folder = Path.Combine(Registry, owners.SelfId);
        Assert.Contains($"\"Host\":\"{Host}\"", File.ReadAllText(Path.Combine(folder, "owner.json")));
        Assert.ThrowsAny<IOException>(() => new FileStream(Path.Combine(folder, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None));
    }

    [Fact]
    public void Dispose_RetiresTheRegistration()
    {
        var owners = new ContainerOwners(Registry, Host);
        _ = owners.Label;

        owners.Dispose();

        Assert.False(Directory.Exists(Path.Combine(Registry, owners.SelfId)));
    }

    [Fact]
    public void Dispose_WithAContainerNotRemoved_LeavesTheRegistrationForAReaper()
    {
        var owners = new ContainerOwners(Registry, Host);
        _ = owners.Label;
        owners.Started("kept");
        owners.Started("gone");
        owners.Removed("gone");

        owners.Dispose();

        Assert.True(File.Exists(Path.Combine(Registry, owners.SelfId, "owner.json")));
        using var reaper = new ContainerOwners(Registry, Host);
        using var claim = reaper.TryClaimDead(owners.SelfId);
        Assert.NotNull(claim);
    }

    [Fact]
    public void Dispose_OnceEveryContainerIsRemoved_RetiresTheRegistration()
    {
        var owners = new ContainerOwners(Registry, Host);
        _ = owners.Label;
        owners.Started("c");
        owners.Removed("c");

        owners.Dispose();

        Assert.False(Directory.Exists(Path.Combine(Registry, owners.SelfId)));
    }

    [Fact]
    public void ARegistryThatCantBeWritten_StillLabels_AndNothingCanClaimIt()
    {
        File.WriteAllText(Path.Combine(_root, "blocked"), "a file, not a folder");
        using var owners = new ContainerOwners(Path.Combine(_root, "blocked", "owners"), Host);

        Assert.Equal($"2:{owners.SelfId}:{Host}", owners.Label);
        using var other = new ContainerOwners(Path.Combine(_root, "blocked", "owners"), Host);
        Assert.Null(other.TryClaimDead(owners.SelfId));
    }

    [Fact]
    public void AnUnknownHost_LabelsWhatNoReaperReads()
    {
        using var owners = new ContainerOwners(Registry, host: null);

        Assert.Equal(ContainerOwners.LabelKind.Unreadable, ContainerOwners.Parse(owners.Label, out _, out _));
        Assert.False(File.Exists(Path.Combine(Registry, owners.SelfId, "owner.json")));
    }

    [Theory]
    [InlineData("2:0123456789abcdef0123456789abcdef:0123456789abcdef", ContainerOwners.LabelKind.Current)]
    [InlineData(" 2:0123456789abcdef0123456789abcdef:0123456789abcdef\n", ContainerOwners.LabelKind.Current)]
    [InlineData("12345:638712345678901234", ContainerOwners.LabelKind.OldFormat)]
    [InlineData("garbage", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("", ContainerOwners.LabelKind.Unreadable)]
    [InlineData(null, ContainerOwners.LabelKind.Unreadable)]
    [InlineData("<no value>", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("2:0123456789ABCDEF0123456789ABCDEF:0123456789abcdef", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("2:0123456789abcdef:0123456789abcdef", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("2:0123456789abcdef0123456789abcdef:0123456789abcdef:x", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("2:0123456789abcdef0123456789abcdef:unknown", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("3:0123456789abcdef0123456789abcdef:0123456789abcdef", ContainerOwners.LabelKind.Unreadable)]
    [InlineData("2:../../etc:0123456789abcdef", ContainerOwners.LabelKind.Unreadable)]
    internal void Parse_ReadsOnlyTheCurrentFormatAsAnOwner(string? label, ContainerOwners.LabelKind expected) =>
        Assert.Equal(expected, ContainerOwners.Parse(label, out _, out _));

    [Fact]
    public void TryClaimDead_ClaimsADeadLocalOwner_AndHoldsItsLock()
    {
        var id = NewId();
        var folder = WriteDeadOwner(Registry, id);
        using var owners = new ContainerOwners(Registry, Host);

        using var claim = owners.TryClaimDead(id);

        Assert.NotNull(claim);
        using var rival = new ContainerOwners(Registry, Host);
        Assert.Null(rival.TryClaimDead(id));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void TryClaimDead_RefusesALiveOwner()
    {
        using var live = new ContainerOwners(Registry, Host);
        _ = live.Label;
        using var owners = new ContainerOwners(Registry, Host);

        Assert.Null(owners.TryClaimDead(live.SelfId));
    }

    [Fact]
    public void TryClaimDead_RefusesItsOwnId()
    {
        using var owners = new ContainerOwners(Registry, Host);
        WriteDeadOwner(Registry, owners.SelfId);

        Assert.Null(owners.TryClaimDead(owners.SelfId));
    }

    [Fact]
    public void TryClaimDead_RefusesAnIdThatIsntOne()
    {
        // A record that names the path it was reached by: only the id's own format stops it.
        WriteDeadOwner(_root, "escaped", record: $$"""{"Id":"../escaped","Host":"{{Host}}","Pid":1,"Created":"2026-12-01T00:00:00+00:00"}""");
        using var owners = new ContainerOwners(Registry, Host);

        Assert.Null(owners.TryClaimDead("../escaped"));
        Assert.Null(owners.TryClaimDead("ABCDEF0123456789ABCDEF0123456789"));
    }

    [Fact]
    public void TryClaimDead_RefusesWhenThisHostIsUnknown()
    {
        var id = NewId();
        WriteDeadOwner(Registry, id);
        using var owners = new ContainerOwners(Registry, host: null);

        Assert.Null(owners.TryClaimDead(id));
    }

    // Both unknown would otherwise agree: a host that can't be told never matches, even a record that names none.
    [Fact]
    public void TryClaimDead_RefusesARecordWithoutAHost_WhenThisHostIsUnknownToo()
    {
        var id = NewId();
        WriteDeadOwner(Registry, id, record: $$"""{"Id":"{{id}}","Pid":1}""");
        using var owners = new ContainerOwners(Registry, host: null);

        Assert.Null(owners.TryClaimDead(id));
    }

    [Fact]
    public void TryClaimDead_RefusesWhenFileLockingIsSwitchedOff()
    {
        var id = NewId();
        WriteDeadOwner(Registry, id);
        using var owners = new ContainerOwners(Registry, Host);
        Environment.SetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING", "1");
        try
        {
            Assert.Null(owners.TryClaimDead(id));
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING", null); }
        using var claim = owners.TryClaimDead(id);
        Assert.NotNull(claim);
    }

    public static TheoryData<string, string?, bool> UnprovableRecords => new()
    {
        { "corrupt JSON", "{ not json", true },
        { "empty record", "", true },
        { "JSON null", "null", true },
        { "another owner's id", """{"Id":"00000000000000000000000000000000","Host":"0123456789abcdef","Pid":1,"Created":"2026-12-01T00:00:00+00:00"}""", true },
        { "another host", """{"Id":"{id}","Host":"fedcba9876543210","Pid":1,"Created":"2026-12-01T00:00:00+00:00"}""", true },
        { "no host", """{"Id":"{id}","Pid":1}""", true },
        { "no lock file", null, false },
    };

    [Theory]
    [MemberData(nameof(UnprovableRecords))]
    public void TryClaimDead_RefusesARecordThatDoesntProveTheOwner(string why, string? record, bool lockFile)
    {
        var id = NewId();
        WriteDeadOwner(Registry, id, record: record?.Replace("{id}", id), lockFile: lockFile);
        using var owners = new ContainerOwners(Registry, Host);

        Assert.True(owners.TryClaimDead(id) is null, why);
        Assert.Equal(lockFile, File.Exists(Path.Combine(Registry, id, "owner.lock")));
    }

    [Fact]
    public void TryClaimDead_RefusesAFolderWithoutItsRecord()
    {
        var id = NewId();
        var folder = WriteDeadOwner(Registry, id);
        File.Delete(Path.Combine(folder, "owner.json"));
        using var owners = new ContainerOwners(Registry, Host);

        Assert.Null(owners.TryClaimDead(id));
    }

    [Fact]
    public void TryClaimDead_RefusesARegistryItCantRead()
    {
        if (OperatingSystem.IsWindows()) return;
        var id = NewId();
        var folder = WriteDeadOwner(Registry, id);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        using var owners = new ContainerOwners(Registry, Host);

        Assert.Null(owners.TryClaimDead(id));
        Assert.Null(new ContainerOwners(Path.Combine(_root, "missing"), Host).TryClaimDead(id));
    }

    // Another process holds the lock, as a live fuseraft does: refused until the operating system drops it at that process's death.
    [Fact]
    public async Task TryClaimDead_RefusesAnOwnerAnotherProcessHolds_UntilThatProcessDies()
    {
        if (OperatingSystem.IsWindows()) return;
        var id = NewId();
        var folder = WriteDeadOwner(Registry, id);
        var ready = Path.Combine(_root, "ready");
        using var holder = Process.Start(new ProcessStartInfo("python3",
            ["-c", "import fcntl, sys, time\nf = open(sys.argv[1], 'r+')\nfcntl.flock(f, fcntl.LOCK_EX)\nopen(sys.argv[2], 'w').close()\ntime.sleep(600)",
             Path.Combine(folder, "owner.lock"), ready]) { UseShellExecute = false })!;
        try
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(30); !File.Exists(ready) && !holder.HasExited && DateTime.UtcNow < deadline;)
                await Task.Delay(20);
            Assert.True(File.Exists(ready), "the lock holder never took the lock");
            using var owners = new ContainerOwners(Registry, Host);

            Assert.Null(owners.TryClaimDead(id));

            holder.Kill();
            await holder.WaitForExitAsync();
            using var claim = owners.TryClaimDead(id);
            Assert.NotNull(claim);
        }
        finally { if (!holder.HasExited) holder.Kill(); }
    }

    [Fact]
    public void HostKey_IsStableOnThisMachine()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(ContainerOwners.HostKey());
            return;
        }
        var key = ContainerOwners.HostKey();
        if (OperatingSystem.IsLinux() && !File.Exists("/etc/machine-id") && !File.Exists("/var/lib/dbus/machine-id"))
        {
            Assert.Null(key);
            return;
        }
        Assert.Matches("^[0-9a-f]{16}$", key!);
        Assert.Equal(key, ContainerOwners.HostKey());
    }
}
