using System.Text.Json;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Context;
using fuseraft.Cli.Commands.Eval;
using fuseraft.Core;
using fuseraft.Core.Events;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>A path given as <c>~/…</c> is written in the home folder, never in a folder named <c>~</c> in the project.</summary>
public sealed class TildePathTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void ExpandTilde_ChangesOnlyALeadingTilde()
    {
        Assert.Equal(Path.Combine(Home, "x", "y.md"), FuseraftPaths.ExpandTilde("~/x/y.md"));
        Assert.Equal("out/y.md", FuseraftPaths.ExpandTilde("out/y.md"));
        Assert.Equal("~backup", FuseraftPaths.ExpandTilde("~backup"));
        Assert.Null(FuseraftPaths.ExpandTilde(null));
    }

    [Fact]
    public void ATypedOutputPath_IsExpanded()
    {
        const string typed = "~/x/out.md";
        string?[] paths =
        [
            new SchemaSettings { Output = typed }.Output, new SessionsSettings { Output = typed }.Output,
            new EvalSettings { OutputPath = typed }.OutputPath, new EvalInitSettings { OutputPath = typed }.OutputPath,
            new RunSettings { OutputPath = typed }.OutputPath, new InitSettings { OutputPath = typed }.OutputPath,
        ];

        Assert.All(paths, p => Assert.Equal(Path.Combine(Home, "x", "out.md"), p));
        Assert.StartsWith(Path.Combine(Home, "x"), ContextHelpers.ResolveContextDir("~/x"));
    }

    [Fact]
    public async Task TheLogWriters_ExpandAPathNobodyElseDid()
    {
        var name = $"tilde-{Guid.NewGuid():N}";
        var real = FuseraftPaths.ExpandPath($"~/.fuseraft/{name}");
        try
        {
            await new EventEmitter($"~/.fuseraft/{name}/events.jsonl").EmitAsync("test");
            await new JsonFileStore<Dictionary<string, string>>($"~/.fuseraft/{name}/store.json", JsonSerializerOptions.Default, null, "test").SaveAsync([]);

            Assert.True(File.Exists(Path.Combine(real, "events.jsonl")));
            Assert.True(File.Exists(Path.Combine(real, "store.json")));
            Assert.False(Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "~", ".fuseraft", name)));
        }
        finally { if (Directory.Exists(real)) Directory.Delete(real, recursive: true); }
    }
}
