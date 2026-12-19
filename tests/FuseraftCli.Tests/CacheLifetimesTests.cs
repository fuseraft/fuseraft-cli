using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class CacheLifetimesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-tests", Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "cache-lifetimes.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Unknown_IsTheDefault()
    {
        var l = new CacheLifetimes();
        Assert.Equal(ContextPolicy.DefaultCacheTtl, l.TtlFor("m"));
        Assert.False(l.For("m").Learned);
    }

    [Fact]
    public void WarmPastTheDefault_RaisesTheTtl_OnceSeenTwice()
    {
        var l = new CacheLifetimes();
        Assert.False(l.Observe("m", TimeSpan.FromMinutes(50), warm: true));
        Assert.True(l.Observe("m", TimeSpan.FromMinutes(20), warm: true));
        Assert.Equal(TimeSpan.FromMinutes(20), l.TtlFor("m"));
        Assert.Equal(TimeSpan.FromMinutes(5), l.TtlFor("other"));
    }

    [Fact]
    public void Cold_CountsOnlyOnceTheModelWasSeenToCache()
    {
        var l = new CacheLifetimes();
        Assert.False(l.Observe("m", TimeSpan.FromMinutes(3), warm: false));
        Assert.False(l.Observe("m", TimeSpan.FromMinutes(3), warm: false));
        Assert.Null(l.For("m").ColdAfter);

        l.Observe("m", TimeSpan.FromSeconds(5), warm: true);
        Assert.False(l.Observe("m", TimeSpan.FromMinutes(3), warm: false));
        Assert.True(l.Observe("m", TimeSpan.FromMinutes(3), warm: false));
        Assert.Equal(TimeSpan.FromMinutes(3), l.TtlFor("m"));
    }

    [Fact]
    public void ShortPauseMiss_TeachesNothing()
    {
        var l = new CacheLifetimes();
        l.Observe("m", TimeSpan.FromSeconds(5), warm: true);
        l.Observe("m", TimeSpan.FromSeconds(30), warm: false);
        l.Observe("m", TimeSpan.FromSeconds(40), warm: false);
        Assert.Null(l.For("m").ColdAfter);
    }

    [Fact]
    public void NewerMisses_LowerAnOlderRaisedTtl()
    {
        var l = new CacheLifetimes();
        l.Observe("m", TimeSpan.FromMinutes(50), warm: true);
        l.Observe("m", TimeSpan.FromMinutes(40), warm: true);
        Assert.Equal(TimeSpan.FromMinutes(40), l.TtlFor("m"));

        l.Observe("m", TimeSpan.FromMinutes(10), warm: false);
        Assert.Equal(ContextPolicy.DefaultCacheTtl, l.TtlFor("m"));
        l.Observe("m", TimeSpan.FromMinutes(3), warm: false);
        l.Observe("m", TimeSpan.FromMinutes(3), warm: false);
        Assert.Equal(TimeSpan.FromMinutes(3), l.TtlFor("m"));
    }

    [Fact]
    public void Learned_SurvivesANewProcess()
    {
        new CacheLifetimes(FilePath).Observe("m", TimeSpan.FromMinutes(45), warm: true);
        new CacheLifetimes(FilePath).Observe("m", TimeSpan.FromMinutes(45), warm: true);
        Assert.Equal(TimeSpan.FromMinutes(45), new CacheLifetimes(FilePath).TtlFor("m"));
    }

    [Fact]
    public void TwoProcesses_KeepEachOthersModels()
    {
        var a = new CacheLifetimes(FilePath);
        var b = new CacheLifetimes(FilePath);
        a.TtlFor("x");
        b.TtlFor("y");
        a.Observe("x", TimeSpan.FromMinutes(30), warm: true);
        b.Observe("y", TimeSpan.FromMinutes(30), warm: true);
        a.Observe("x", TimeSpan.FromMinutes(30), warm: true);
        b.Observe("y", TimeSpan.FromMinutes(30), warm: true);

        var fresh = new CacheLifetimes(FilePath);
        Assert.Equal(TimeSpan.FromMinutes(30), fresh.TtlFor("x"));
        Assert.Equal(TimeSpan.FromMinutes(30), fresh.TtlFor("y"));
    }

    [Fact]
    public void DamagedFile_IsRelearned()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        var l = new CacheLifetimes(FilePath);
        Assert.Equal(ContextPolicy.DefaultCacheTtl, l.TtlFor("m"));
        l.Observe("m", TimeSpan.FromMinutes(30), warm: true);
        Assert.True(l.Observe("m", TimeSpan.FromMinutes(30), warm: true));
    }
}
