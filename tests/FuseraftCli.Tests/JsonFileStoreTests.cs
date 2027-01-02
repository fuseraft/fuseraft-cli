using System.Text.Json;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

public sealed class JsonFileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_jfs_{Guid.NewGuid():N}");
    private string FilePath => Path.Combine(_dir, "store.json");

    public JsonFileStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    public sealed class Doc
    {
        public List<int> Items { get; set; } = [];
    }

    private JsonFileStore<Doc> Store() => new(FilePath, new JsonSerializerOptions(), null, "test");

    private static Task Add(JsonFileStore<Doc> store, int item) =>
        store.WithLockAsync(doc => { doc.Items.Add(item); return Task.FromResult((doc, true)); });

    // Two stores on one file (two runs, or two processes) used to overwrite each other's additions.
    [Fact]
    public async Task WithLockAsync_TwoStoresOnOneFile_LoseNothing()
    {
        var (a, b) = (Store(), Store());
        await Task.WhenAll(
            Task.Run(async () => { for (var i = 0; i < 40; i++) await Add(a, i); }),
            Task.Run(async () => { for (var i = 100; i < 140; i++) await Add(b, i); }));

        Assert.Equal(80, (await Store().LoadAsync()).Items.Count);
    }

    // A file that won't parse used to read as empty, and the next update wrote that emptiness over it.
    [Fact]
    public async Task WithLockAsync_OnAFileThatWontParse_MovesItAsideFirst()
    {
        await File.WriteAllTextAsync(FilePath, "{ \"Items\": [1, 2, ");

        await Add(Store(), 7);

        Assert.Equal([7], (await Store().LoadAsync()).Items);
        var aside = Assert.Single(Directory.GetFiles(_dir, "store.json.corrupt-*"));
        Assert.Equal("{ \"Items\": [1, 2, ", await File.ReadAllTextAsync(aside));
    }

    [Fact]
    public async Task LoadAsync_OnAFileThatWontParse_LeavesItWhereItIs()
    {
        await File.WriteAllTextAsync(FilePath, "not json");

        Assert.Empty((await Store().LoadAsync()).Items);
        Assert.Equal("not json", await File.ReadAllTextAsync(FilePath));
    }

    [Fact]
    public async Task SaveAsync_Cancelled_KeepsWhatWasSaved()
    {
        await Add(Store(), 1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Store().SaveAsync(new Doc { Items = [9] }, new CancellationToken(canceled: true)));

        Assert.Equal([1], (await Store().LoadAsync()).Items);
    }

    [Fact]
    public async Task LoadAsync_WithNoFile_IsEmpty() =>
        Assert.Empty((await Store().LoadAsync()).Items);

    // A save writes a new file and moves it over the old one: a reader part way through the old file still reads all
    // of it, never a truncated or half-new one. Windows refuses to replace a file any handle holds open (even one
    // shared for delete), so there a save that outlasts its wait fails instead, and the file stays the old one.
    [Fact]
    public async Task Save_ReplacesTheFile_SoAReaderPartWayThroughKeepsAWholeCopy()
    {
        var store = Store();
        var before = new Doc { Items = [.. Enumerable.Range(0, 20_000)] };
        await store.SaveAsync(before);

        using var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[16];
        Assert.Equal(16, reader.Read(head));
        var failure = await Record.ExceptionAsync(() => store.SaveAsync(new Doc { Items = [-1] }));
        using var rest = new StreamReader(reader);
        var old = System.Text.Encoding.UTF8.GetString(head) + rest.ReadToEnd();

        Assert.Equal(before.Items, JsonSerializer.Deserialize<Doc>(old)!.Items);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "the save replaced a file a reader held open");
            Assert.Equal(before.Items, (await store.LoadAsync()).Items);
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal([-1], (await store.LoadAsync()).Items);
        }
    }
}
