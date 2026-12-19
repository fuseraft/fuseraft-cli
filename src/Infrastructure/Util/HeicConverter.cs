using System.Diagnostics;

namespace fuseraft.Infrastructure.Util;

/// <summary>
/// Turns a HEIC photo (the iPhone's format, which model providers don't accept) into a JPEG with a converter the
/// machine already has: macOS's sips, libheif's heif-dec or heif-convert, or ImageMagick. Nothing is installed.
/// </summary>
public static class HeicConverter
{
    private static readonly string[] Brands = ["heic", "heix", "hevc", "hevx", "heim", "heis", "mif1", "msf1"];

    /// <summary>Finds a program by name on PATH; tests replace it.</summary>
    internal static Func<string, string?> FindTool = FindOnPath;

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static bool IsHeic(ReadOnlySpan<byte> head) =>
        head.Length >= 12 && head[4..8].SequenceEqual("ftyp"u8)
        && Brands.Contains(System.Text.Encoding.ASCII.GetString(head[8..12]));

    /// <summary>What to say when no converter was found.</summary>
    public const string NoConverter =
        "Model providers don't accept HEIC, and converting it needs macOS, or heif-dec (libheif) or ImageMagick with HEIC support. " +
        "Ask for the photo as a JPEG instead.";

    /// <summary>The JPEG for the HEIC at <paramref name="path"/>, or why it couldn't be made.</summary>
    public static (byte[]? Jpeg, string? Problem) ToJpeg(string path) => ToJpeg(File.ReadAllBytes(path));

    /// <summary>
    /// The JPEG for <paramref name="heic"/>. The converter only ever sees a copy with a name of ours, so nothing in the
    /// original name can read as an option or as one of ImageMagick's <c>format:</c> prefixes.
    /// </summary>
    public static (byte[]? Jpeg, string? Problem) ToJpeg(byte[] heic)
    {
        var dir = Path.Combine(Path.GetTempPath(), "fuseraft-heic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "photo.heic");
        var output = Path.Combine(dir, "photo.jpg");
        var failures = new List<string>();
        try
        {
            File.WriteAllBytes(input, heic);
            foreach (var (tool, args) in Commands(input, output))
            {
                if (FindTool(tool) is not { } exe) continue;
                var problem = Run(exe, args);
                if (problem is null && File.Exists(output) && new FileInfo(output).Length > 0) return (File.ReadAllBytes(output), null);
                failures.Add($"{tool}: {problem ?? "no picture came out"}");
            }
            return (null, failures.Count == 0 ? NoConverter : $"Converting it failed ({string.Join("; ", failures)}). {NoConverter}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<(string Tool, string[] Args)> Commands(string input, string output)
    {
        if (OperatingSystem.IsMacOS())
            yield return ("sips", ["-s", "format", "jpeg", "-s", "formatOptions", "80", "-Z", "2048", input, "--out", output]);
        yield return ("heif-dec", ["-q", "80", input, output]);
        yield return ("heif-convert", ["-q", "80", input, output]);
        yield return ("magick", [input, "-auto-orient", "-resize", "2048x2048>", "-quality", "80", output]);
    }

    private static string? Run(string exe, string[] args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        if (process is null) return "it didn't start";
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(Timeout))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return $"it took longer than {Timeout.TotalSeconds:0} seconds";
        }
        if (process.ExitCode == 0) return null;
        var error = stderr.Wait(TimeSpan.FromSeconds(2)) ? stderr.Result.Trim() : "";
        return error.Length > 0 ? error.Split('\n')[0] : $"exit code {process.ExitCode}";
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        var names = OperatingSystem.IsWindows() ? [name + ".exe", name] : new[] { name };
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var candidate in names)
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full)) return full;
            }
        return null;
    }
}
