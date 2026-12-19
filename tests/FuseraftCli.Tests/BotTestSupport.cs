using fuseraft.Core;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

/// <summary>A temp project and a temp <c>FUSERAFT_HOME</c> for bot tests; classes using it join the FuseraftHomeEnv collection.</summary>
internal sealed class BotTestHome : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft-bot-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public BotTestHome()
    {
        Project = Path.Combine(_root, "project");
        Directory.CreateDirectory(BotDefinitionLoader.Directory(Project));
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
    }

    public string Project { get; }

    /// <summary>Writes <c>.fuseraft/bots/&lt;name&gt;.md</c> and returns the loaded bot, enabled unless <paramref name="enable"/> is off.</summary>
    public BotDefinition Bot(string name, string extraFrontmatter = "", string description = "Keeps things tidy", string goal = "Everything is tidy",
        bool enable = true)
    {
        var path = Path.Combine(BotDefinitionLoader.Directory(Project), $"{name}.md");
        File.WriteAllText(path, $"---\ndescription: {description}\ngoal: {goal}\n{extraFrontmatter}\n---\nTidy up.\n");
        var problems = new List<string>();
        Assert.True(BotDefinitionLoader.TryLoad(path, out var bot, problems), string.Join("\n", problems));
        if (enable) Store(name).Enable(bot!, DateTimeOffset.UtcNow, "tester");
        return bot!;
    }

    public BotStore Store(string name) => new(Project, name);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Delete(_root);
    }

    /// <summary>Deletes a test folder, git repositories included: on Windows git's object files are read-only.</summary>
    public static void Delete(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            if (OperatingSystem.IsWindows())
                foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
