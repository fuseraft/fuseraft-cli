using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands;

public sealed class UpdateSettings : CommandSettings
{
    [CommandOption("--check")]
    [Description("Check for a newer release without installing.")]
    public bool CheckOnly { get; set; }
}

public sealed class UpdateCommand : AsyncCommand<UpdateSettings>
{
    private const string Repo      = "fuseraft/fuseraft-cli";
    private const string ApiUrl    = $"https://api.github.com/repos/{Repo}/releases/latest";
    private const string UserAgent = "fuseraft-cli";
    private static readonly TimeSpan ApiTimeout   = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Downloads <paramref name="url"/>, failing only when no data arrives for <paramref name="stallTimeout"/>.</summary>
    internal static async Task<byte[]> DownloadAsync(
        HttpClient http, string url, TimeSpan stallTimeout, Action<long, long?>? progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(stallTimeout);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var body = await response.Content.ReadAsStreamAsync(stall.Token);
            using var buffer = total is > 0 and <= int.MaxValue ? new MemoryStream((int)total.Value) : new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, stall.Token)) > 0)
            {
                stall.CancelAfter(stallTimeout);
                buffer.Write(chunk, 0, read);
                progress?.Invoke(buffer.Length, total);
            }
            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no data arrived for {stallTimeout.TotalSeconds:0} seconds. Check your connection and try again.");
        }
    }

    // Appends 25% 50% 75% (or each 10 MB when the size is unknown) to the "Downloading…" line: nothing is redrawn,
    // so a line the terminal wrapped can't come out garbled.
    internal sealed class DownloadProgressLine(Action<string>? write = null)
    {
        private const long UnsizedStep = 10 * 1024 * 1024;
        private readonly Action<string> _write = write ?? (text => AnsiConsole.Markup($" [dim]{text}[/]"));
        private long _next = -1;

        public void Report(long received, long? total)
        {
            var step = total is > 0 ? Math.Max(1, total.Value / 4) : UnsizedStep;
            if (_next < 0) _next = step;
            while (received >= _next && (total is not > 0 || _next < total))
            {
                _write(total is > 0 ? $"{_next * 100 / total.Value}%" : $"{_next / (1024 * 1024)} MB");
                _next += step;
            }
        }
    }

    public override async Task<int> ExecuteAsync(
        CommandContext context, UpdateSettings settings, CancellationToken cancellationToken)
    {
        var currentVer = typeof(UpdateCommand).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "unknown";

        AnsiConsole.MarkupLine($"[dim]Current version:[/] {Markup.Escape(currentVer)}");
        AnsiConsole.Markup("[dim]Checking github.com/" + Repo + " for updates…[/]");

        string releaseJson;
        // No overall deadline: the release archive is 50-90 MB, and HttpClient's default 100 s ended slow downloads
        // that were still arriving. Each request bounds itself instead.
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        try
        {
            using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            apiCts.CancelAfter(ApiTimeout);
            releaseJson = await http.GetStringAsync(ApiUrl, apiCts.Token);
            AnsiConsole.MarkupLine(" [green]done[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[red]✗ Could not reach GitHub:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        string? tag, latestVersion;
        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            tag           = doc.RootElement.GetProperty("tag_name").GetString();
            latestVersion = tag?.TrimStart('v');
        }
        catch
        {
            AnsiConsole.MarkupLine("[red]✗ Could not parse GitHub release response.[/]");
            return 1;
        }

        if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(latestVersion))
        {
            AnsiConsole.MarkupLine("[red]✗ Could not determine the latest release tag.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine($"[dim]Latest release:[/]  {Markup.Escape(latestVersion)}");

        if (IsUpToDate(currentVer, latestVersion))
        {
            AnsiConsole.MarkupLine("[green]✓ Already up to date.[/]");
            return 0;
        }

        AnsiConsole.MarkupLine(
            $"[cyan]Update available:[/] {Markup.Escape(currentVer)} → {Markup.Escape(latestVersion)}");

        if (settings.CheckOnly) return 0;

        var rid = DetectRid();
        if (rid is null)
        {
            AnsiConsole.MarkupLine("[red]✗ Unsupported platform. Download manually from:[/]");
            AnsiConsole.MarkupLine($"[dim]  https://github.com/{Repo}/releases/tag/{Markup.Escape(tag)}[/]");
            return 1;
        }

        var ext         = rid.StartsWith("win", StringComparison.Ordinal) ? "zip" : "tar.gz";
        var archive     = $"fuseraft-{latestVersion}-{rid}.{ext}";
        var downloadUrl = $"https://github.com/{Repo}/releases/download/{tag}/{archive}";

        if (!releaseJson.Contains($"\"{archive}\""))
        {
            AnsiConsole.MarkupLine(
                $"[red]✗ Release asset '{Markup.Escape(archive)}' not found in release {Markup.Escape(tag)}.[/]");
            AnsiConsole.MarkupLine("[dim]The release may not have a build for this platform yet.[/]");
            return 1;
        }

        AnsiConsole.Markup($"[dim]Downloading {Markup.Escape(archive)}…[/]");
        byte[] archiveBytes;
        try
        {
            var progress = new DownloadProgressLine();
            archiveBytes = await DownloadAsync(http, downloadUrl, StallTimeout, progress.Report, cancellationToken);
            AnsiConsole.MarkupLine(" [green]done[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[red]✗ Download failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        if (releaseJson.Contains($"\"{ChecksumsFile}\""))
        {
            AnsiConsole.Markup("[dim]Checking its SHA-256…[/]");
            try
            {
                using var sumsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sumsCts.CancelAfter(ApiTimeout);
                var sums = await http.GetStringAsync($"https://github.com/{Repo}/releases/download/{tag}/{ChecksumsFile}", sumsCts.Token);
                if (ChecksumProblem(archiveBytes, sums, archive) is { } problem)
                {
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(problem)} Nothing was installed.[/]");
                    return 1;
                }
                AnsiConsole.MarkupLine(" [green]matches[/]");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine($"[red]✗ Could not read the release's checksums:[/] {Markup.Escape(ex.Message)} Nothing was installed.");
                return 1;
            }
        }
        else
            AnsiConsole.MarkupLine($"[yellow]This release has no {ChecksumsFile}, so the download wasn't checked.[/]");

        AnsiConsole.Markup("[dim]Extracting…[/]");
        byte[]? newBinary;
        try
        {
            newBinary = await ExtractBinaryAsync(archiveBytes, ext, cancellationToken);
            AnsiConsole.MarkupLine(" [green]done[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[red]✗ Extraction failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        if (newBinary is null)
        {
            AnsiConsole.MarkupLine("[red]✗ fuseraft binary not found in the archive.[/]");
            return 1;
        }

        var binaryPath = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
        {
            AnsiConsole.MarkupLine("[red]✗ Could not determine the path of the running binary.[/]");
            return 1;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return await InstallInPlaceAsync(newBinary, binaryPath, latestVersion, cancellationToken);

        // install.ps1 used to install only fuseraft.exe, so the updater may be missing; the release zip has it.
        var newUpdater = ext == "zip" ? ExtractFromZip(archiveBytes, UpdaterFileName) : null;
        return await InstallViaUpdaterAsync(newBinary, newUpdater, binaryPath, latestVersion, tag, cancellationToken);
    }

    // Linux / macOS: atomic rename works on a running binary.
    private static async Task<int> InstallInPlaceAsync(
        byte[] newBinary, string binaryPath, string latestVersion, CancellationToken ct)
    {
        var tmpPath = binaryPath + ".new";
        try
        {
            await File.WriteAllBytesAsync(tmpPath, newBinary, ct);
#pragma warning disable CA1416
            File.SetUnixFileMode(tmpPath,
                UnixFileMode.UserRead  | UnixFileMode.UserWrite  | UnixFileMode.UserExecute  |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
            File.Move(tmpPath, binaryPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            AnsiConsole.MarkupLine($"[red]✗ Install failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        AnsiConsole.MarkupLine($"[green]✓ fuseraft updated to {Markup.Escape(latestVersion)}.[/]");
        PruneRuntimeCache();
        return 0;
    }

    // Each release unpacks its native libraries into a folder of its own, and nothing else ever clears the old ones. This
    // build's folder stays for anything still running it; the new build unpacks its own on its first run.
    private static void PruneRuntimeCache()
    {
        var root = RuntimeCache.Root;
        var keep = RuntimeCache.Current(root);
        if (keep is null) return;

        var (count, bytes) = RuntimeCache.PruneExcept(root, keep);
        if (count > 0)
            AnsiConsole.MarkupLine($"[dim]Removed {count} older version{(count == 1 ? "" : "s")} of the runtime cache ({RuntimeCache.FormatBytes(bytes)}).[/]");
    }

    // Windows: can't overwrite a running executable. Write a pending binary then
    // hand off to fuseraft-update.exe which waits for all fuseraft instances to exit.
    private static async Task<int> InstallViaUpdaterAsync(
        byte[] newBinary, byte[]? newUpdater, string binaryPath, string latestVersion, string tag, CancellationToken ct)
    {
        var binaryDir   = Path.GetDirectoryName(binaryPath)!;
        var updaterPath = EnsureUpdater(binaryDir, newUpdater);

        if (updaterPath is null)
        {
            AnsiConsole.MarkupLine("[red]✗ fuseraft-update.exe not found alongside the running binary.[/]");
            AnsiConsole.MarkupLine($"[dim]Download it from https://github.com/{Repo}/releases/tag/{Markup.Escape(tag)}[/]");
            return 1;
        }

        // Write the new binary to a pending file in the same directory (same drive = fast atomic move).
        var pendingPath = Path.Combine(binaryDir, "fuseraft.exe.pending");
        try
        {
            await File.WriteAllBytesAsync(pendingPath, newBinary, ct);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Could not write pending binary:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        // Launch the updater in a new console window, then exit so it can replace this process's file.
        Process.Start(new ProcessStartInfo
        {
            FileName        = updaterPath,
            Arguments       = $"\"{pendingPath}\" \"{binaryPath}\"",
            UseShellExecute = true,
            CreateNoWindow  = false,
        });

        AnsiConsole.MarkupLine($"[cyan]Updater launched[/] [dim](fuseraft → {Markup.Escape(latestVersion)}).[/]");
        AnsiConsole.MarkupLine("[dim]Follow the instructions in the fuseraft-update window to complete the installation.[/]");
        return 0;
    }

    private static string? DetectRid()
    {
        string osTag;
        if      (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))   osTag = "linux";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))     osTag = "osx";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) osTag = "win";
        else return null;

        var archTag = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64   => "x64",
            Architecture.Arm64 => "arm64",
            _                  => null,
        };

        return archTag is null ? null : $"{osTag}-{archTag}";
    }

    private static bool IsUpToDate(string current, string latest)
    {
        var baseVer = StripMeta(current);
        return Version.TryParse(baseVer, out var cv) &&
               Version.TryParse(latest,  out var lv) &&
               cv >= lv;
    }

    private static string StripMeta(string v)
    {
        var i = v.IndexOf('+'); if (i >= 0) v = v[..i];
            i = v.IndexOf('-'); if (i >= 0) v = v[..i];
        return v.Trim();
    }

    internal const string UpdaterFileName = "fuseraft-update.exe";

    /// <summary>
    /// The updater's path in <paramref name="binaryDir"/>, writing it from <paramref name="fromArchive"/> first when it's
    /// missing; null when it's missing and can't be written.
    /// </summary>
    /// <summary>The release asset listing each archive's SHA-256, in <c>sha256sum</c>'s format.</summary>
    internal const string ChecksumsFile = "SHA256SUMS";

    /// <summary>Why <paramref name="data"/> isn't the <paramref name="archive"/> that <paramref name="sums"/> lists, or null when it is.</summary>
    internal static string? ChecksumProblem(byte[] data, string sums, string archive)
    {
        string? expected = null;
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == archive) { expected = parts[0]; break; }
        }
        if (expected is null) return $"{ChecksumsFile} doesn't list {archive}.";
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{archive} doesn't match its SHA-256 in {ChecksumsFile} (expected {expected}, got {actual}).";
    }

    internal static string? EnsureUpdater(string binaryDir, byte[]? fromArchive)
    {
        var updaterPath = Path.Combine(binaryDir, UpdaterFileName);
        if (File.Exists(updaterPath)) return updaterPath;
        if (fromArchive is null) return null;

        var tmpPath = updaterPath + ".new";
        try
        {
            File.WriteAllBytes(tmpPath, fromArchive);
            File.Move(tmpPath, updaterPath, overwrite: true);
            AnsiConsole.MarkupLine($"[dim]Restored {UpdaterFileName} from the release.[/]");
            return updaterPath;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return null;
        }
    }

    private static async Task<byte[]?> ExtractBinaryAsync(byte[] archiveBytes, string ext, CancellationToken ct)
    {
        if (ext.Equals("zip", StringComparison.OrdinalIgnoreCase))
            return ExtractFromZip(archiveBytes, "fuseraft.exe") ?? ExtractFromZip(archiveBytes, "fuseraft");

        return await ExtractFromTarGzAsync(archiveBytes, ct);
    }

    private static async Task<byte[]?> ExtractFromTarGzAsync(byte[] tarGzBytes, CancellationToken ct)
    {
        using var ms   = new MemoryStream(tarGzBytes);
        using var gzip = new GZipStream(ms, CompressionMode.Decompress);
        using var tar  = new TarReader(gzip);

        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync(cancellationToken: ct)) is not null)
        {
            var name = Path.GetFileName(entry.Name);
            if ((name.Equals("fuseraft",     StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("fuseraft.exe", StringComparison.OrdinalIgnoreCase)) &&
                entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile &&
                entry.DataStream is not null)
            {
                using var buf = new MemoryStream();
                await entry.DataStream.CopyToAsync(buf, ct);
                return buf.ToArray();
            }
        }

        return null;
    }

    /// <summary>The bytes of the entry named <paramref name="fileName"/> (in any folder) in a zip, or null.</summary>
    internal static byte[]? ExtractFromZip(byte[] zipBytes, string fileName)
    {
        using var ms      = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        var entry = archive.Entries.FirstOrDefault(e =>
            Path.GetFileName(e.FullName).Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;

        using var stream = entry.Open();
        using var buf    = new MemoryStream();
        stream.CopyTo(buf);
        return buf.ToArray();
    }
}
