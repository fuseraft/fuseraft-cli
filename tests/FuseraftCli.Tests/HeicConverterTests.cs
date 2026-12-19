using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

[Collection(nameof(HeicConverterTests))]
public sealed class HeicConverterTests : IDisposable
{
    private readonly Func<string, string?> _original = HeicConverter.FindTool;
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-heic-");

    public void Dispose()
    {
        HeicConverter.FindTool = _original;
        _dir.Delete(recursive: true);
    }

    internal static byte[] Heic(string brand = "heic") => [0, 0, 0, 24, .. "ftyp"u8, .. System.Text.Encoding.ASCII.GetBytes(brand), 0, 0, 0, 0, .. "mif1heic"u8, .. new byte[64]];

    [Theory]
    [InlineData("heic", true)]
    [InlineData("mif1", true)]
    [InlineData("isom", false)]
    public void IsHeic_ReadsTheBrand(string brand, bool expected) => Assert.Equal(expected, HeicConverter.IsHeic(Heic(brand)));

    [Fact]
    public void WithNoConverter_ItSaysWhatWouldHelp()
    {
        HeicConverter.FindTool = _ => null;

        var (jpeg, problem) = HeicConverter.ToJpeg(Heic());

        Assert.Null(jpeg);
        Assert.Contains("Ask for the photo as a JPEG", problem);
    }

    [Fact]
    public void AConverterOnThePath_IsGivenACopy_AndItsJpegComesBack()
    {
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(_dir.FullName, "heif-dec");
        var seen = Path.Combine(_dir.FullName, "seen.txt");
        File.WriteAllText(script, $"#!/bin/sh\necho \"$3\" > '{seen}'\nprintf 'JPEGDATA' > \"$4\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        HeicConverter.FindTool = name => name == "heif-dec" ? script : null;

        var (jpeg, problem) = HeicConverter.ToJpeg(Heic());

        Assert.Null(problem);
        Assert.Equal("JPEGDATA"u8.ToArray(), jpeg);
        Assert.EndsWith("photo.heic", File.ReadAllText(seen).Trim());
    }

    [Fact]
    public void AConverterThatFails_IsReported_AndTheNextIsTried()
    {
        if (OperatingSystem.IsWindows()) return;
        var failing = Path.Combine(_dir.FullName, "heif-dec");
        File.WriteAllText(failing, "#!/bin/sh\necho 'no decoder for this file' >&2\nexit 3\n");
        File.SetUnixFileMode(failing, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        HeicConverter.FindTool = name => name is "heif-dec" or "heif-convert" ? failing : null;

        var (jpeg, problem) = HeicConverter.ToJpeg(Heic());

        Assert.Null(jpeg);
        Assert.Contains("heif-dec: no decoder for this file; heif-convert: no decoder", problem);
    }
}
