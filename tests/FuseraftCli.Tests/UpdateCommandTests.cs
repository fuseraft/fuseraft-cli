using System.IO.Compression;
using fuseraft.Cli.Commands;

namespace FuseraftCli.Tests;

/// <summary>
/// Tests for <see cref="UpdateCommand"/>'s Windows updater recovery: install.ps1 used to install only fuseraft.exe, so
/// <c>fuseraft update</c> found no fuseraft-update.exe next to it; the release zip has one to restore it from.
/// </summary>
public sealed class UpdateCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft-update-test-{Guid.NewGuid():N}");

    public UpdateCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
        return ms.ToArray();
    }

    [Fact]
    public void ExtractFromZip_FindsEachFileByName_InAnyFolder()
    {
        var zip = Zip(("fuseraft.exe", "cli"), ("bin/fuseraft-update.exe", "updater"));

        Assert.Equal("cli"u8.ToArray(), UpdateCommand.ExtractFromZip(zip, "fuseraft.exe"));
        Assert.Equal("updater"u8.ToArray(), UpdateCommand.ExtractFromZip(zip, UpdateCommand.UpdaterFileName));
        Assert.Null(UpdateCommand.ExtractFromZip(zip, "missing.exe"));
    }

    [Fact]
    public void EnsureUpdater_RestoresAMissingUpdaterFromTheRelease()
    {
        var path = UpdateCommand.EnsureUpdater(_dir, "updater"u8.ToArray());

        Assert.Equal(Path.Combine(_dir, UpdateCommand.UpdaterFileName), path);
        Assert.Equal("updater", File.ReadAllText(path!));
        Assert.False(File.Exists(path + ".new"));
    }

    [Fact]
    public void EnsureUpdater_LeavesAnExistingUpdaterAlone()
    {
        var existing = Path.Combine(_dir, UpdateCommand.UpdaterFileName);
        File.WriteAllText(existing, "installed");

        Assert.Equal(existing, UpdateCommand.EnsureUpdater(_dir, "from release"u8.ToArray()));
        Assert.Equal("installed", File.ReadAllText(existing));
    }

    [Fact]
    public void EnsureUpdater_IsNullWhenMissingAndTheReleaseHasNone() =>
        Assert.Null(UpdateCommand.EnsureUpdater(_dir, null));

    // A body that sends a chunk every interval, then either ends or goes quiet.
    private sealed class TrickleStream(int chunks, TimeSpan interval, bool stallAtEnd) : Stream
    {
        private int _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_sent == chunks)
            {
                if (!stallAtEnd) return 0;
                await Task.Delay(Timeout.Infinite, ct);
            }
            await Task.Delay(interval, ct);
            _sent++;
            buffer.Span[0] = (byte)_sent;
            return 1;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StreamHandler(Func<Stream> body, long? length) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(body());
            content.Headers.ContentLength = length;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task DownloadAsync_KeepsGoingPastTheStallLimit_WhileDataArrives()
    {
        using var http = new HttpClient(new StreamHandler(() => new TrickleStream(8, TimeSpan.FromMilliseconds(100), false), 8));
        var reports = new List<(long, long?)>();

        var bytes = await UpdateCommand.DownloadAsync(
            http, "https://example.test/a.tar.gz", TimeSpan.FromMilliseconds(400), (got, total) => reports.Add((got, total)), CancellationToken.None);

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, bytes);
        Assert.Equal((8L, (long?)8), reports[^1]);
    }

    [Fact]
    public async Task DownloadAsync_FailsWhenDataStopsArriving()
    {
        using var http = new HttpClient(new StreamHandler(() => new TrickleStream(2, TimeSpan.FromMilliseconds(10), true), null));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => UpdateCommand.DownloadAsync(
            http, "https://example.test/a.tar.gz", TimeSpan.FromMilliseconds(300), null, CancellationToken.None));
        Assert.Contains("no data arrived", ex.Message);
    }

    [Fact]
    public async Task DownloadAsync_CancelledByTheUser_IsACancellationNotATimeout()
    {
        using var http = new HttpClient(new StreamHandler(() => new TrickleStream(2, TimeSpan.FromMilliseconds(10), true), null));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCommand.DownloadAsync(
            http, "https://example.test/a.tar.gz", TimeSpan.FromSeconds(30), null, cts.Token));
    }

    [Fact]
    public void DownloadProgressLine_AppendsQuarters_OrTenMegabyteSteps_AndEndsOnTinyTotals()
    {
        var sized = new List<string>();
        var line = new UpdateCommand.DownloadProgressLine(sized.Add);
        foreach (var got in new long[] { 10, 30, 80, 100 }) line.Report(got, 100);
        Assert.Equal(["25%", "50%", "75%"], sized);

        var unsized = new List<string>();
        var open = new UpdateCommand.DownloadProgressLine(unsized.Add);
        open.Report(25L * 1024 * 1024, null);
        Assert.Equal(["10 MB", "20 MB"], unsized);

        var tiny = new List<string>();
        new UpdateCommand.DownloadProgressLine(tiny.Add).Report(3, 3);
        Assert.Equal(["33%", "66%"], tiny);
    }

    [Fact]
    public void An_archive_matching_its_listed_checksum_passes_and_any_other_is_refused()
    {
        var data = "fuseraft"u8.ToArray();
        var sum  = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        var sums = $"{new string('0', 64)}  fuseraft-1.0.0-linux-arm64.tar.gz\n{sum}  fuseraft-1.0.0-linux-x64.tar.gz\n";

        Assert.Null(UpdateCommand.ChecksumProblem(data, sums, "fuseraft-1.0.0-linux-x64.tar.gz"));
        Assert.Null(UpdateCommand.ChecksumProblem(data, sums.Replace("  fuseraft-1.0.0-linux-x64", " *fuseraft-1.0.0-linux-x64"), "fuseraft-1.0.0-linux-x64.tar.gz"));
        Assert.Contains("doesn't match", UpdateCommand.ChecksumProblem(data, sums, "fuseraft-1.0.0-linux-arm64.tar.gz"));
        Assert.Contains("doesn't list", UpdateCommand.ChecksumProblem(data, sums, "fuseraft-1.0.0-win-x64.zip"));
    }
}
