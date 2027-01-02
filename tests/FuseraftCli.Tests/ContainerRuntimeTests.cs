using fuseraft.Infrastructure.Plugins;
using static FuseraftCli.Tests.ContainerOwnersTests;

namespace FuseraftCli.Tests;

/// <summary>The reaper removes a container only when its owner is provably a dead fuseraft of this host; anything else stays.</summary>
[Collection("ProcessWide")]
public sealed class ContainerRuntimeTests : IDisposable
{
    private const string Label = "fuseraft.sandbox";

    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-reap-").FullName;
    private readonly Dictionary<string, ProcessResult> _inspect = [];
    private readonly List<string> _listed = [];

    public void Dispose()
    {
        foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        Directory.Delete(_root, recursive: true);
    }

    private string Registry => Path.Combine(_root, "owners");

    private ContainerOwners Owners(string? host = Host) => new(Registry, host);

    private void Container(string name, string label) => Container(name, new ProcessResult(label + "\n", "", 0));

    private void Container(string name, ProcessResult inspect)
    {
        _listed.Add(name);
        _inspect[name] = inspect;
    }

    private FakeContainerCli Cli(Func<IReadOnlyList<string>, ProcessResult?>? rm = null, ProcessResult? ps = null) => new("podman")
    {
        Respond = a => a[0] switch
        {
            "ps"      => ps ?? new(string.Join("\n", _listed) + "\n", "", 0),
            "inspect" => _inspect.TryGetValue(a[^1], out var r) ? r : new("", "no such container", 125),
            "rm"      => rm?.Invoke(a),
            _         => null,
        },
    };

    private static async Task<IReadOnlyList<string>> ReapAsync(FakeContainerCli cli, ContainerOwners owners) =>
        await (await ContainerRuntime.PickAsync(cli, null)).ReapAsync(Label, owners);

    private static List<string> Removed(FakeContainerCli cli) => [.. cli.Of("rm").Select(a => a[^1])];

    private static string LabelOf(string id, string host = Host) => $"2:{id}:{host}";

    [Fact]
    public async Task ADeadLocalOwnersContainers_AreRemoved_AndItsRegistrationRetired()
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead);
        Container("dead-1", LabelOf(dead));
        Container("dead-2", LabelOf(dead));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Equal(["dead-1", "dead-2"], Removed(cli));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task ALiveOwnersContainer_IsKept()
    {
        using var live = Owners();
        Container("live", live.Label);
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
        Assert.True(File.Exists(Path.Combine(Registry, live.SelfId, "owner.json")));
    }

    [Fact]
    public async Task ItsOwnContainer_IsKept()
    {
        using var owners = Owners();
        Container("mine", owners.Label);
        var cli = Cli();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("<no value>")]
    [InlineData("2:0123456789abcdef:0123456789abcdef")]
    [InlineData("2:0123456789ABCDEF0123456789ABCDEF:0123456789abcdef")]
    [InlineData("2:{id}:0123456789abcdef:extra")]
    [InlineData("2:{id}:unknown")]
    [InlineData("3:{id}:0123456789abcdef")]
    public async Task AContainerWithAnUnreadableLabel_IsKept_EvenWhenADeadOwnerMatchesPartOfIt(string label)
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("odd", label.Replace("{id}", dead));
        var cli = Cli();
        using var owners = Owners();

        var old = await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
        Assert.Empty(old);
        Assert.True(Directory.Exists(Path.Combine(Registry, dead)));
    }

    [Fact]
    public async Task AnOlderFuseraftsContainer_IsKept_AndNamedForItsUser()
    {
        Container("legacy", "12345:638712345678901234");
        Container("legacy-dead-pid", "999999999:1");
        var cli = Cli();
        using var owners = Owners();
        var runtime = await ContainerRuntime.PickAsync(cli, null);

        var old = await runtime.ReapAsync(Label, owners);

        Assert.Empty(Removed(cli));
        Assert.Equal(["legacy", "legacy-dead-pid"], old);
        Assert.Contains("podman rm -f legacy legacy-dead-pid", runtime.OldFormatNotice(old));
        Assert.Null(runtime.OldFormatNotice([]));
    }

    [Fact]
    public async Task AContainerLabelledForAnotherHostOrNamespace_IsKept_EvenWithADeadOwnerOfThatIdHere()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("foreign", LabelOf(dead, OtherHost));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task AnOwnerWhoseRecordNamesAnotherHost_IsKept()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead, host: OtherHost);
        Container("shared-home", LabelOf(dead));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task AnOwnerThatIsntInThisRegistry_IsKept()
    {
        Container("elsewhere", LabelOf(NewId()));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Theory]
    [InlineData("{ not json", true)]
    [InlineData("""{"Id":"00000000000000000000000000000000","Host":"0123456789abcdef","Pid":1}""", true)]
    [InlineData(null, false)]
    public async Task ACorruptRegistryEntry_IsKept(string? record, bool lockFile)
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead, record: record, lockFile: lockFile);
        Container("corrupt", LabelOf(dead));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task AnOwnerFolderWithoutItsRecord_IsKept()
    {
        var dead = NewId();
        File.Delete(Path.Combine(WriteDeadOwner(Registry, dead), "owner.json"));
        Container("half-registered", LabelOf(dead));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task AnUnavailableRegistry_KeepsEverything()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        var cli = Cli();
        File.WriteAllText(Path.Combine(_root, "not-a-folder"), "");

        await ReapAsync(cli, new ContainerOwners(Path.Combine(_root, "missing"), Host));
        await ReapAsync(cli, new ContainerOwners(Path.Combine(_root, "not-a-folder"), Host));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Registry, UnixFileMode.None);
            await ReapAsync(cli, Owners());
        }

        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task WhenThisHostCantBeTold_NothingIsEvenListed()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        var cli = Cli();

        await ReapAsync(cli, Owners(host: null));

        Assert.Empty(cli.Of("ps"));
        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task AFailedListing_RemovesNothing()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        var cli = Cli(ps: new ProcessResult("dead\n", "cannot connect", 125));
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    [Fact]
    public async Task AContainerThatCantBeInspected_IsKept()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("flaky", new ProcessResult(LabelOf(dead) + "\n", "inspect failed", 125));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Empty(Removed(cli));
    }

    // One inspect for every container printed a line each, and an empty label's line was dropped: every later label then
    // belonged to the container before it, and a live container could be judged by a dead one's label.
    [Fact]
    public async Task EachContainerIsJudgedByItsOwnLabel()
    {
        using var live = Owners();
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("unlabelled", "");
        Container("live", live.Label);
        Container("dead", LabelOf(dead));
        var cli = Cli();
        using var owners = Owners();

        await ReapAsync(cli, owners);

        Assert.Equal(["dead"], Removed(cli));
    }

    [Fact]
    public async Task AFailedRemoval_KeepsTheRegistration_SoALaterReaperFinishes()
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead);
        Container("stuck", LabelOf(dead));
        Container("gone", LabelOf(dead));
        using var owners = Owners();

        await ReapAsync(Cli(rm: a => a[^1] == "stuck" ? new ProcessResult("", "device busy", 1) : null), owners);
        Assert.True(File.Exists(Path.Combine(folder, "owner.json")));

        var retry = Cli();
        await ReapAsync(retry, owners);
        Assert.Equal(["stuck", "gone"], Removed(retry));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task AContainerAlreadyGone_CountsAsRemoved()
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead);
        Container("vanished", LabelOf(dead));
        using var owners = Owners();

        await ReapAsync(Cli(rm: _ => new ProcessResult("", "Error: no such container \"vanished\"", 1)), owners);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task RemovingAStartedContainer_ClearsItOnlyWhenItsGone()
    {
        using var owners = Owners();
        _ = owners.Label;
        var runtime = await ContainerRuntime.PickAsync(Cli(rm: a => a[^1] == "stuck" ? new ProcessResult("", "device busy", 1) : null), null);
        owners.Started("stuck");
        owners.Started("fine");

        await runtime.RemoveAsync("stuck", owners);
        await runtime.RemoveAsync("fine", owners);
        owners.Dispose();

        Assert.True(File.Exists(Path.Combine(Registry, owners.SelfId, "owner.json")));
    }

    [Fact]
    public async Task ARemovalThatThrows_KeepsTheRegistration_SoALaterReaperFinishes()
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        using var owners = Owners();

        await ReapAsync(Cli(rm: _ => throw new InvalidOperationException("runtime went away")), owners);
        Assert.True(File.Exists(Path.Combine(folder, "owner.json")));

        var retry = Cli();
        await ReapAsync(retry, owners);
        Assert.Equal(["dead"], Removed(retry));
        Assert.False(Directory.Exists(folder));
    }

    // A container that couldn't be inspected may be any owner's: retiring one would leave it a label no registration answers.
    [Fact]
    public async Task AContainerThatCouldntBeInspected_KeepsEveryRegistration_UntilAPassThatSeesItAll()
    {
        var dead = NewId();
        var folder = WriteDeadOwner(Registry, dead);
        Container("readable", LabelOf(dead));
        Container("flaky", new ProcessResult("", "inspect timed out", 125));
        using var owners = Owners();

        var first = Cli();
        await ReapAsync(first, owners);
        Assert.Equal(["readable"], Removed(first));
        Assert.True(File.Exists(Path.Combine(folder, "owner.json")));

        _listed.Remove("readable");
        _inspect["flaky"] = new ProcessResult(LabelOf(dead) + "\n", "", 0);
        var second = Cli();
        await ReapAsync(second, owners);
        Assert.Equal(["flaky"], Removed(second));
        Assert.False(Directory.Exists(folder));
    }

    // While one reaper holds a dead owner's lock and removes its containers, another finds the lock held and removes nothing.
    [Fact]
    public async Task TwoReapersAtOnce_RemoveEachContainerOnce()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        var firstRemoving = new TaskCompletionSource();
        var secondDone = new TaskCompletionSource();
        var first = Cli();
        first.Delay = async (a, _) =>
        {
            if (a[0] != "rm") return;
            firstRemoving.TrySetResult();
            await secondDone.Task;
        };
        var second = Cli();
        using var a = Owners();
        using var b = Owners();

        var reaping = ReapAsync(first, a);
        await firstRemoving.Task;
        await ReapAsync(second, b);
        secondDone.SetResult();
        await reaping;

        Assert.Equal(["dead"], Removed(first));
        Assert.Empty(Removed(second));
    }

    [Fact]
    public async Task AReaperAfterTheFirst_FindsNothingLeftToClaim()
    {
        var dead = NewId();
        WriteDeadOwner(Registry, dead);
        Container("dead", LabelOf(dead));
        using var owners = Owners();
        await ReapAsync(Cli(), owners);

        var later = Cli();
        await ReapAsync(later, owners);

        Assert.Empty(Removed(later));
    }

    [Fact]
    public async Task ManyOwners_OnlyTheProvablyDeadLocalOnesContainersGo()
    {
        var deadA = NewId();
        var deadB = NewId();
        WriteDeadOwner(Registry, deadA);
        WriteDeadOwner(Registry, deadB);
        var foreignRecord = NewId();
        WriteDeadOwner(Registry, foreignRecord, host: OtherHost);
        var corrupt = NewId();
        WriteDeadOwner(Registry, corrupt, record: "{");
        using var live = Owners();
        using var owners = Owners();

        Container("a-1", LabelOf(deadA));
        Container("live", live.Label);
        Container("b-1", LabelOf(deadB));
        Container("foreign-label", LabelOf(deadA, OtherHost));
        Container("foreign-record", LabelOf(foreignRecord));
        Container("corrupt", LabelOf(corrupt));
        Container("unregistered", LabelOf(NewId()));
        Container("legacy", "4242:638712345678901234");
        Container("garbage", "garbage");
        Container("mine", owners.Label);
        Container("uninspectable", new ProcessResult("", "gone", 125));
        Container("a-2", LabelOf(deadA));
        var cli = Cli();

        var old = await ReapAsync(cli, owners);

        Assert.Equal(["a-1", "a-2", "b-1"], Removed(cli).Order());
        Assert.Equal(["legacy"], old);
    }
}
