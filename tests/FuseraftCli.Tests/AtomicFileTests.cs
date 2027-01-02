using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_atomic_{Guid.NewGuid():N}");
    private string FilePath => Path.Combine(_dir, "store.json");

    public AtomicFileTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task WriteAllTextAsync_ReplacesTheFile_AndLeavesNoTempFile()
    {
        await AtomicFile.WriteAllTextAsync(FilePath, "one");
        await AtomicFile.WriteAllTextAsync(FilePath, "two");

        Assert.Equal("two", await File.ReadAllTextAsync(FilePath));
        Assert.Equal(["store.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    // A write stopped part way must leave what was there: the old in-place write left an empty or half file.
    [Fact]
    public async Task WriteAllTextAsync_Cancelled_KeepsThePreviousContent()
    {
        await AtomicFile.WriteAllTextAsync(FilePath, "saved");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AtomicFile.WriteAllTextAsync(FilePath, new string('x', 1_000_000), new CancellationToken(canceled: true)));

        Assert.Equal("saved", await File.ReadAllTextAsync(FilePath));
        Assert.Equal(["store.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task WriteAllTextAsync_CreatesTheFolder()
    {
        var nested = Path.Combine(_dir, "a", "b", "c.json");
        await AtomicFile.WriteAllTextAsync(nested, "{}");
        Assert.Equal("{}", await File.ReadAllTextAsync(nested));
    }

    [Fact]
    public async Task WriteAllTextAsync_OwnerOnly_IsReadableByTheOwnerAlone()
    {
        if (OperatingSystem.IsWindows()) return;
        await AtomicFile.WriteAllTextAsync(FilePath, "secret", ownerOnly: true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public async Task LockAsync_IsHeldUntilDisposed()
    {
        var first = await AtomicFile.LockAsync(FilePath);
        var second = AtomicFile.LockAsync(FilePath, TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.False(second.IsCompleted);

        first.Dispose();
        (await second).Dispose();
    }

    [Fact]
    public async Task LockAsync_TimesOut_WhenNeverReleased()
    {
        using var held = await AtomicFile.LockAsync(FilePath);
        await Assert.ThrowsAsync<IOException>(() => AtomicFile.LockAsync(FilePath, TimeSpan.FromMilliseconds(200)));
    }

    // Many writers, each adding one line under the lock: none lost, which an unlocked read-modify-write can't promise.
    [Fact]
    public async Task LockAsync_SerialisesReadModifyWrite()
    {
        await File.WriteAllTextAsync(FilePath, "");
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
        {
            using var _ = await AtomicFile.LockAsync(FilePath);
            var text = await File.ReadAllTextAsync(FilePath);
            await AtomicFile.WriteAllTextAsync(FilePath, text + i + "\n");
        })));

        Assert.Equal(40, (await File.ReadAllLinesAsync(FilePath)).Length);
    }

    [Fact]
    public async Task Quarantine_MovesTheFileAside_KeepingWhatWasInIt()
    {
        await File.WriteAllTextAsync(FilePath, "{ not json");

        var aside = AtomicFile.Quarantine(FilePath, null, "test");

        Assert.False(File.Exists(FilePath));
        Assert.NotNull(aside);
        Assert.Contains("store.json.corrupt-", aside);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(aside!));
    }

    [Fact]
    public void Quarantine_OfAMissingFile_ReturnsNull() =>
        Assert.Null(AtomicFile.Quarantine(FilePath, null, "test"));

    // Windows won't replace a file a reader holds open without FileShare.Delete, as File.ReadAllText opens it; POSIX
    // replaces it under the reader. Either way a replace waits out a short read, and a reader that never lets go
    // leaves the old text whole, never a part of either or a temp file beside it.
    [Fact]
    public async Task WriteAllTextAsync_WhileAReaderHoldsTheFile_WaitsItOut_OrKeepsTheOldTextWhole()
    {
        await AtomicFile.WriteAllTextAsync(FilePath, "old");

        var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var writing = AtomicFile.WriteAllTextAsync(FilePath, "new");
        await Task.Delay(50);
        reader.Dispose();
        await writing;
        Assert.Equal("new", await File.ReadAllTextAsync(FilePath));

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Record.ExceptionAsync(() => AtomicFile.WriteAllTextAsync(FilePath, "newer"));
            Assert.True(failure is null or IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Equal(failure is null ? "newer" : "new", await File.ReadAllTextAsync(FilePath));
        }
        Assert.Equal(["store.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    // Another process's lock is an open handle on the lock file; so is another store's in this process.
    [Fact]
    public async Task LockAsync_IsExclusiveAcrossHandles_AndFreedWhenItsHolderCloses()
    {
        var held = await AtomicFile.LockAsync(FilePath);
        var waiting = AtomicFile.LockAsync(FilePath, TimeSpan.FromSeconds(30));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        (await waiting).Dispose();
    }
}
