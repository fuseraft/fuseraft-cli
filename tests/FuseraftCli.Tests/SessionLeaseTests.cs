using fuseraft.Core;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

[Collection("ProcessWide")]
public sealed class SessionLeaseTests : IDisposable
{
    private const string Slug = "lease-project";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft_lease_{Guid.NewGuid():N}");
    private readonly string? _home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);

    public SessionLeaseTests() => Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _root);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TryAcquire_WhileHeld_IsRefused_NamingTheOwner()
    {
        using var first = SessionLease.Acquire("s1", Slug, "fuseraft run");

        Assert.Null(SessionLease.TryAcquire("s1", Slug, "fuseraft run", out var owner));
        Assert.NotNull(owner);
        Assert.Equal(Environment.ProcessId, owner!.Pid);
        Assert.Equal("fuseraft run", owner.Command);
    }

    [Fact]
    public void Acquire_WhileHeld_ThrowsWithWhoHoldsIt()
    {
        using var first = SessionLease.Acquire("s1", Slug, "fuseraft serve");

        var ex = Assert.Throws<SessionOwnedException>(() => SessionLease.Acquire("s1", Slug, "fuseraft run"));
        Assert.Contains("already running", ex.Message);
        Assert.Contains($"process {Environment.ProcessId}", ex.Message);
    }

    [Fact]
    public void Dispose_ReleasesTheSession()
    {
        SessionLease.Acquire("s1", Slug, "fuseraft run").Dispose();

        using var again = SessionLease.Acquire("s1", Slug, "fuseraft run");
        Assert.Equal("s1", again.SessionId);
    }

    [Fact]
    public void Dispose_RemovesTheOwnerRecord()
    {
        var owner = FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionOwner, "s1", Slug);
        var lease = SessionLease.Acquire("s1", Slug, "fuseraft run");
        Assert.True(File.Exists(owner));

        lease.Dispose();
        Assert.False(File.Exists(owner));
    }

    [Fact]
    public void OtherSessions_AreNotBlocked()
    {
        using var first = SessionLease.Acquire("s1", Slug, "fuseraft run");
        using var second = SessionLease.Acquire("s2", Slug, "fuseraft run");
        using var otherProject = SessionLease.Acquire("s1", "other-project", "fuseraft run");
    }

    [Fact]
    public void IsHeld_FollowsTheLease()
    {
        Assert.False(SessionLease.IsHeld("s1", Slug));
        var lease = SessionLease.Acquire("s1", Slug, "fuseraft run");
        Assert.True(SessionLease.IsHeld("s1", Slug));
        lease.Dispose();
        Assert.False(SessionLease.IsHeld("s1", Slug));
    }

    // A crashed owner leaves owner.lock behind; the lock on it went with the process, so the file alone holds nothing.
    [Fact]
    public void ALeftoverLockFile_DoesNotHoldTheSession()
    {
        var lockPath = FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionOwnerLock, "s1", Slug);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        File.WriteAllText(lockPath, "");

        Assert.False(SessionLease.IsHeld("s1", Slug));
        using var lease = SessionLease.Acquire("s1", Slug, "fuseraft run");
    }
}
