using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>
/// A symlink inside the sandbox must not reach past it: the sandbox and the deny rules judge where a path
/// really leads, not just how it's spelled. A cloned repo can carry such links, and an agent with a shell can make them.
/// </summary>
public sealed class FileSystemSandboxSymlinkTests : IDisposable
{
    private readonly string _root;
    private readonly string _sandbox;
    private readonly string _outside;

    public FileSystemSandboxSymlinkTests()
    {
        _root    = Directory.CreateTempSubdirectory("fuseraft_symlink_").FullName;
        _sandbox = Directory.CreateDirectory(Path.Combine(_root, "sandbox")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "OUTSIDE-SECRET");
        File.WriteAllText(Path.Combine(_sandbox, ".env"), "API_KEY=hunter2");
        File.WriteAllText(Path.Combine(_sandbox, "readme.md"), "inside");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Creating a symlink needs a privilege on Windows that a test run may not have.
    private static bool TryLink(string path, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    private FileSystemPlugin Plugin(string? sandboxRoot = null) =>
        new(sandboxRoot: sandboxRoot ?? _sandbox, denyPatterns: ["**/.env"]);

    [Fact]
    public async Task ReadFile_ThroughALinkedDirectoryOutside_IsDenied()
    {
        if (!TryLink(Path.Combine(_sandbox, "link"), _outside, directory: true)) return;

        var result = await Plugin().ReadFileAsync("link/secret.txt");

        Assert.StartsWith("[DENIED]", result);
        Assert.DoesNotContain("OUTSIDE-SECRET", result);
    }

    [Fact]
    public async Task WriteFile_ThroughALinkedDirectoryOutside_IsDenied_AndWritesNothing()
    {
        if (!TryLink(Path.Combine(_sandbox, "link"), _outside, directory: true)) return;

        var result = await Plugin().WriteFileAsync("link/new.txt", "written outside");

        Assert.StartsWith("[DENIED]", result);
        Assert.False(File.Exists(Path.Combine(_outside, "new.txt")));
    }

    [Fact]
    public async Task ReadFile_ALinkToADenyRuledFile_IsDenied()
    {
        if (!TryLink(Path.Combine(_sandbox, "notes.txt"), Path.Combine(_sandbox, ".env"), directory: false)) return;

        var result = await Plugin().ReadFileAsync("notes.txt");

        Assert.StartsWith("[DENIED]", result);
        Assert.DoesNotContain("hunter2", result);
    }

    [Fact]
    public void ResolveSafe_ALinkedFileOutside_IsDenied()
    {
        if (!TryLink(Path.Combine(_sandbox, "secret.txt"), Path.Combine(_outside, "secret.txt"), directory: false)) return;

        var denial = FileSystemSandbox.ResolveSafe("secret.txt", _sandbox, [], [], out _);

        Assert.NotNull(denial);
        Assert.StartsWith("[DENIED]", denial);
    }

    [Fact]
    public async Task ReadFile_ALinkThatStaysInside_IsAllowed()
    {
        if (!TryLink(Path.Combine(_sandbox, "docs"), _sandbox, directory: true)) return;

        Assert.Equal("inside", (await Plugin().ReadFileAsync("docs/readme.md")).TrimEnd());
    }

    [Fact]
    public async Task ReadFile_ASandboxRootThatIsItselfALink_StillWorks()
    {
        // macOS's /tmp is a link to /private/tmp, so a root reached through a link is ordinary.
        var linkedRoot = Path.Combine(_root, "linked-sandbox");
        if (!TryLink(linkedRoot, _sandbox, directory: true)) return;

        Assert.Equal("inside", (await Plugin(linkedRoot).ReadFileAsync("readme.md")).TrimEnd());
    }

    [Fact]
    public void ResolveSafeDirectory_ALinkedDirectoryOutside_IsDenied()
    {
        if (!TryLink(Path.Combine(_sandbox, "link"), _outside, directory: true)) return;

        var denial = FileSystemSandbox.ResolveSafeDirectory(Path.Combine(_sandbox, "link"), _sandbox, [], out _);

        Assert.NotNull(denial);
        Assert.StartsWith("[DENIED]", denial);
    }
}
