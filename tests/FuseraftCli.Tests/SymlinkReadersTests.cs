using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>The tools that don't open a file through read_file's check: search, listings, documents and the escape prompt.</summary>
public sealed class SymlinkReadersTests : IDisposable
{
    private readonly string _root;
    private readonly string _sandbox;
    private readonly string _outside;

    public SymlinkReadersTests()
    {
        // The real path, so a temp folder that is itself behind a link (macOS) doesn't blur what's compared.
        var temp = Directory.CreateTempSubdirectory("fuseraft_readers_").FullName;
        _root    = FileSystemSandbox.TryGetRealPath(temp, out var real) ? real : temp;
        _sandbox = Directory.CreateDirectory(Path.Combine(_root, "sandbox")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(_outside, "secret.csv"), "name,NEEDLE-OUTSIDE\n");
        File.WriteAllText(Path.Combine(_sandbox, "inside.csv"), "name,NEEDLE-INSIDE\n");
        File.WriteAllText(Path.Combine(_sandbox, ".env"), "KEY=NEEDLE-ENV");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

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

    private SearchPlugin Search(IncludedRootsState? included = null) => new(_sandbox, included, ["**/.env"]);

    [Fact]
    public void SearchContent_SkipsFilesReachedThroughLinksOutOfTheSandbox()
    {
        if (!TryLink(Path.Combine(_sandbox, "dir"), _outside, directory: true)) return;
        if (!TryLink(Path.Combine(_sandbox, "file.csv"), Path.Combine(_outside, "secret.csv"), directory: false)) return;

        var result = Search().SearchContent("NEEDLE");

        Assert.Contains("NEEDLE-INSIDE", result);
        Assert.DoesNotContain("NEEDLE-OUTSIDE", result);
    }

    [Fact]
    public void SearchContent_SkipsALinkToADenyRuledFile()
    {
        if (!TryLink(Path.Combine(_sandbox, "notes.txt"), Path.Combine(_sandbox, ".env"), directory: false)) return;

        Assert.DoesNotContain("NEEDLE-ENV", Search().SearchContent("NEEDLE"));
        Assert.DoesNotContain("NEEDLE-ENV", Search().SearchContent("NEEDLE", "notes.txt"));
    }

    [Fact]
    public void SearchContent_FollowsLinksThatStayInside_OrLeadToAnIncludedRoot()
    {
        if (!TryLink(Path.Combine(_sandbox, "alias.csv"), Path.Combine(_sandbox, "inside.csv"), directory: false)) return;
        if (!TryLink(Path.Combine(_sandbox, "dir"), _outside, directory: true)) return;
        var included = new IncludedRootsState();
        included.TryAdd(_outside);

        var result = Search(included).SearchContent("NEEDLE");

        Assert.Contains("alias.csv", result);
        Assert.Contains("NEEDLE-OUTSIDE", result);
    }

    [Fact]
    public void ListFiles_DoesNotEnterALinkOutOfTheSandbox()
    {
        if (!TryLink(Path.Combine(_sandbox, "dir"), _outside, directory: true)) return;
        var plugin = new FileSystemPlugin(sandboxRoot: _sandbox);

        var result = new FileSystemManagementOps(plugin, _sandbox).ListFiles(".");

        Assert.Contains("inside.csv", result);
        Assert.DoesNotContain("secret.csv", result);
    }

    [Fact]
    public void DocumentTools_RefuseLinksOutOfTheSandbox_AndToDenyRuledFiles()
    {
        if (!TryLink(Path.Combine(_sandbox, "dir"), _outside, directory: true)) return;
        if (!TryLink(Path.Combine(_sandbox, "env.csv"), Path.Combine(_sandbox, ".env"), directory: false)) return;
        var plugin = new DocumentPlugin(_sandbox, ["**/.env"]);

        Assert.StartsWith("[DENIED]", plugin.ExtractText("dir/secret.csv"));
        Assert.StartsWith("[DENIED]", plugin.GetSheet("dir/secret.csv"));
        Assert.StartsWith("[DENIED]", plugin.GetInfo("dir/secret.csv"));
        Assert.StartsWith("[DENIED]", plugin.GetSheet("env.csv"));
        Assert.Contains("NEEDLE-INSIDE", plugin.GetSheet("inside.csv"));
    }

    // Approving must show and grant the real place. Granting the link's own name would let the agent point the
    // link somewhere else afterwards and keep the approval.
    [Fact]
    public async Task ApprovingALinkOutOfTheSandbox_NamesAndGrantsWhereItLeads()
    {
        var link = Path.Combine(_sandbox, "dir");
        if (!TryLink(link, _outside, directory: true)) return;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "secret.csv"), "OTHER-SECRET");
        var included = new IncludedRootsState();
        var prompts  = new List<string>();
        async Task<string?> Ask(bool answer)
        {
            var denial = FileSystemSandbox.ResolveSafe("dir/secret.csv", _sandbox, [], included.Snapshot(), out var resolved);
            return await included.DenyOrEscalateAsync(denial, resolved, "read_file", (_, detail) => { prompts.Add(detail); return Task.FromResult(answer); });
        }

        Assert.Null(await Ask(true));
        Assert.Contains(Path.Combine(_outside, "secret.csv"), Assert.Single(prompts));
        Assert.Contains(IncludedRootsState.EscapeMarker, prompts[0]);
        Assert.Equal([_outside], included.Snapshot());
        Assert.Null(await Ask(false));
        Assert.Single(prompts);

        Directory.Delete(link);
        Assert.True(TryLink(link, other, directory: true));
        Assert.NotNull(await Ask(false));
        Assert.Equal(2, prompts.Count);
    }
}
