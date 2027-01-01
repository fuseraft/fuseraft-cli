using fuseraft.Orchestration.Validation;

namespace FuseraftCli.Tests;

public sealed class DependencySnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft_dep_{Guid.NewGuid():N}");

    public DependencySnapshotTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "deep"));
        File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "one");
        File.WriteAllText(Path.Combine(_root, "src", "deep", "b.cs"), "two");
        File.WriteAllText(Path.Combine(_root, "readme.md"), "docs");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string? Digest(string glob = "src/**") => DependencySnapshot.Take(glob, _root, _ => false).Digest;
    private string At(string relative) => Path.Combine(_root, relative);

    [Fact]
    public void TheSameFiles_GiveTheSameDigest_AndAFileOutsideTheGlobIsIgnored()
    {
        var before = Digest();
        File.WriteAllText(At("readme.md"), "other docs");
        Assert.NotNull(before);
        Assert.Equal(before, Digest());
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("create")]
    [InlineData("delete")]
    [InlineData("rename")]
    public void AnyChangeToTheMatchedFiles_ChangesTheDigest(string change)
    {
        var before = Digest();
        switch (change)
        {
            case "edit": File.WriteAllText(At("src/deep/b.cs"), "TWO"); break;
            case "create": File.WriteAllText(At("src/new.cs"), ""); break;
            case "delete": File.Delete(At("src/a.cs")); break;
            case "rename": File.Move(At("src/a.cs"), At("src/c.cs")); break;
        }
        Assert.NotEqual(before, Digest());
    }

    [Fact]
    public void AFilePutBackAsItWas_GivesTheSameDigest()
    {
        var before = Digest();
        File.WriteAllText(At("src/a.cs"), "changed");
        File.WriteAllText(At("src/a.cs"), "one");
        Assert.Equal(before, Digest());
    }

    // Every read hashes every file: a file swapped with its size and timestamp kept (touch -d, rsync -t, cp -p), just
    // after a hash or long after, is seen, and so is a swap back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileSwappedWithItsSizeAndTimestampKept_IsSeen(bool oldStamp)
    {
        if (oldStamp) File.SetLastWriteTimeUtc(At("src/a.cs"), DateTime.UtcNow.AddHours(-1));
        var stamp = File.GetLastWriteTimeUtc(At("src/a.cs"));
        var before = Digest();
        File.WriteAllText(At("src/a.cs"), "ONE");
        File.SetLastWriteTimeUtc(At("src/a.cs"), stamp);
        var swapped = Digest();
        File.WriteAllText(At("src/a.cs"), "one");
        File.SetLastWriteTimeUtc(At("src/a.cs"), stamp);
        Assert.NotEqual(before, swapped);
        Assert.Equal(before, Digest());
    }

    // A file over the limit, or files over the glob's total, leave no state and say why; a sparse file costs no disk.
    [Fact]
    public void AFileTooLargeToHash_LeavesNoDigest_AndSaysSo()
    {
        using (var big = File.Create(At("src/big.bin"))) big.SetLength(DependencySnapshot.MaxFileBytes + 1);
        var state = DependencySnapshot.Take("src/**", _root, _ => false);
        Assert.Null(state.Digest);
        Assert.Contains("over 256 MB", state.Problem);
        Assert.Contains("big.bin", state.Problem);

        File.Delete(At("src/big.bin"));
        using (var fits = File.Create(At("src/big.bin"))) fits.SetLength(DependencySnapshot.MaxFileBytes);
        Assert.NotNull(DependencySnapshot.Take("src/big.bin", _root, _ => false).Digest);
    }

    [Fact]
    public void FilesOverTheGlobsTotal_LeaveNoDigest()
    {
        Assert.NotNull(DependencySnapshot.Take("src/**", _root, _ => false, maxTotalBytes: 6).Digest);
        var state = DependencySnapshot.Take("src/**", _root, _ => false, maxTotalBytes: 5);
        Assert.Null(state.Digest);
        Assert.Contains("name a narrower folder", state.Problem);
    }

    // A glob that matches nothing can't show the check still holds: a typo would otherwise pass forever.
    [Theory]
    [InlineData("gen/**")]
    [InlineData("src/*.py")]
    [InlineData("src/missing.cs")]
    public void AGlobThatMatchesNoFile_LeavesNoDigest(string glob)
    {
        var state = DependencySnapshot.Take(glob, _root, _ => false);
        Assert.Null(state.Digest);
        Assert.Contains("matches no file", state.Problem);
    }

    // A glob has `*` and `**` only; anything another glob dialect means is refused rather than matched as a name.
    [Theory]
    [InlineData("src/**", null)]
    [InlineData("{session_id}/out/**", null)]
    [InlineData("", "is empty")]
    [InlineData("src/?.cs", "`?`")]
    [InlineData("src/[ab].cs", "`[`")]
    [InlineData("src/{a,b}/**", "`{`")]
    [InlineData("!src/gen/**", "`!`")]
    public void OnlyStarAndDoubleStar_AreGlobSyntax(string glob, string? why)
    {
        if (why is null)
            Assert.Null(DependencySnapshot.Unsupported(glob));
        else
        {
            Assert.Contains(why, DependencySnapshot.Unsupported(glob));
            Assert.Contains(why, DependencySnapshot.Take(glob, _root, _ => false).Problem);
        }
    }

    [Fact]
    public void AnUnreadableFile_LeavesNoDigest_AndSaysWhich()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        File.SetUnixFileMode(At("src/a.cs"), UnixFileMode.None);
        try
        {
            var state = DependencySnapshot.Take("src/**", _root, _ => false);
            Assert.Null(state.Digest);
            Assert.Contains("can't be read", state.Problem);
            Assert.Contains("a.cs", state.Problem);
        }
        finally { File.SetUnixFileMode(At("src/a.cs"), UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void ExcludedFiles_AndGitsFolder_AreLeftOut()
    {
        var scope = VerificationScope.For(["**"], [At("readme.md")], _root);
        var before = scope.Snapshot("**").Digest;
        File.WriteAllText(At("readme.md"), "changed");
        Directory.CreateDirectory(At(".git"));
        File.WriteAllText(At(".git/HEAD"), "ref");
        Directory.CreateDirectory(At(".fuseraft"));
        File.WriteAllText(At(".fuseraft/state.json"), "{}");
        Assert.Equal(before, scope.Snapshot("**").Digest);
    }

    [Fact]
    public void AGlobIsReadFromTheFolderBeforeItsFirstWildcard()
    {
        Assert.Equal((At("src"), "**"), DependencySnapshot.Split("src/**", _root));
        Assert.Equal((At("src/deep"), "*.cs"), DependencySnapshot.Split("src/deep/*.cs", _root));
        Assert.Equal((At("src"), "a.cs"), DependencySnapshot.Split(At("src/a.cs"), _root));
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "..", "lib")), DependencySnapshot.Split("../lib/**", _root).Base);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "lib"), DependencySnapshot.Split("~/lib/**", _root).Base);
    }

    [Fact]
    public void AGlobWithNoWildcard_NamesOneFile()
    {
        var before = Digest("src/a.cs");
        File.WriteAllText(At("src/deep/b.cs"), "changed");
        Assert.Equal(before, Digest("src/a.cs"));
        File.WriteAllText(At("src/a.cs"), "changed");
        Assert.NotEqual(before, Digest("src/a.cs"));
    }

    [Fact]
    public void AGlobOutsideTheWorkFolder_IsToldApart()
    {
        var scope = VerificationScope.For([], [], _root);
        Assert.False(scope.IsOutsideRoot("src/**"));
        Assert.True(scope.IsOutsideRoot("../elsewhere/**"));
        Assert.True(scope.IsOutsideRoot("/etc/**"));
        Assert.True(scope.IsOutsideRoot("~/**"));
    }
}
