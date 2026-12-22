using System.Text.Json;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Models.Session;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ReplChatsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private const string Cwd = "/work/project";
    private const string SharedImage = "aaaaaaaaaaaaaaaaaaaaaaaa.png";
    private const string OwnImage    = "bbbbbbbbbbbbbbbbbbbbbbbb.png";

    public ReplChatsTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private static string Folder(string id) =>
        FuseraftPaths.ExpandTilde(FuseraftPaths.ExpandSessionPaths("~/.fuseraft/sessions/{project_slug}/{session_id}", id, FuseraftPaths.ProjectSlug(Cwd)))!;

    private static string Log(string id) =>
        FuseraftPaths.ExpandTilde(FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalReplEventsLog, id, FuseraftPaths.ProjectSlug(Cwd)))!;

    // A saved chat with its folder, log and images, last used daysAgo days ago.
    private static void Chat(string id, int daysAgo, params string[] images)
    {
        Directory.CreateDirectory(FuseraftPaths.GlobalReplSessions);
        var snapshot = new ReplSessionSnapshot { SessionId = id, ModelId = "m", Cwd = Cwd, LastUpdatedAt = DateTime.UtcNow.AddDays(-daysAgo) };
        var json = JsonSerializer.Serialize(snapshot);
        File.WriteAllText(ReplSessionSnapshot.PathFor(id), json.Insert(json.Length - 1, $",\"Images\":\"{string.Join(",", images)}\""));
        Directory.CreateDirectory(Path.Combine(Folder(id), "tool-results"));
        File.WriteAllText(Path.Combine(Folder(id), "tool-results", "1.txt"), "secret tool output");
        Directory.CreateDirectory(Path.GetDirectoryName(Log(id))!);
        File.WriteAllText(Log(id), "{\"type\":\"user_message\"}\n");
        Directory.CreateDirectory(ReplImageStore.Root);
        foreach (var image in images) File.WriteAllText(Path.Combine(ReplImageStore.Root, image), "png");
        Directory.CreateDirectory(ReplReasoningStore.Root);
        File.WriteAllText(ReplReasoningStore.PathFor(id), "{\"anchor\":\"call:c1\",\"text\":\"secret thought\"}\n");
    }

    [Fact]
    public async Task Delete_RemovesEverythingTheChatLeft_ButKeepsSharedImages()
    {
        Chat("chat1", 0, SharedImage, OwnImage);
        Chat("chat2", 0, SharedImage);

        Assert.True(await ReplChats.DeleteAsync("chat1"));

        Assert.False(File.Exists(ReplSessionSnapshot.PathFor("chat1")));
        Assert.False(Directory.Exists(Folder("chat1")));
        Assert.False(File.Exists(Log("chat1")));
        Assert.False(File.Exists(ReplReasoningStore.PathFor("chat1")));
        Assert.True(File.Exists(ReplReasoningStore.PathFor("chat2")));
        Assert.False(File.Exists(Path.Combine(ReplImageStore.Root, OwnImage)));
        Assert.True(File.Exists(Path.Combine(ReplImageStore.Root, SharedImage)));
        Assert.True(File.Exists(Log("chat2")));
    }

    [Theory]
    [InlineData("../chat1")]
    [InlineData("chat1/..")]
    [InlineData("")]
    public async Task Delete_RefusesAnythingButAnId(string id)
    {
        Chat("chat1", 0);

        Assert.False(await ReplChats.DeleteAsync(id));
        Assert.True(File.Exists(ReplSessionSnapshot.PathFor("chat1")));
    }

    [Fact]
    public async Task DeleteOlderThan_KeepsRecentChatsAndTheCurrentOne()
    {
        Chat("old", 40);
        Chat("current", 40);
        Chat("recent", 2);

        var deleted = await ReplChats.DeleteOlderThanAsync(DateTime.UtcNow.AddDays(-30), keep: "current");

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(ReplSessionSnapshot.PathFor("old")));
        Assert.False(File.Exists(Log("old")));
        Assert.False(File.Exists(ReplReasoningStore.PathFor("old")));
        Assert.True(File.Exists(ReplReasoningStore.PathFor("current")));
        Assert.True(File.Exists(ReplSessionSnapshot.PathFor("current")));
        Assert.True(File.Exists(ReplSessionSnapshot.PathFor("recent")));
    }

    [Fact]
    public async Task DeleteOlderThan_AlsoClearsOldLogsOfChatsThatWereNeverSaved()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Log("unsaved"))!);
        File.WriteAllText(Log("unsaved"), "{}");
        File.SetLastWriteTimeUtc(Log("unsaved"), DateTime.UtcNow.AddDays(-40));

        await ReplChats.DeleteOlderThanAsync(DateTime.UtcNow.AddDays(-30));

        Assert.False(File.Exists(Log("unsaved")));
    }

    [Fact]
    public async Task DeleteOlderThan_AlsoClearsOldReasoningOfChatsThatWereNeverSaved()
    {
        Directory.CreateDirectory(ReplReasoningStore.Root);
        File.WriteAllText(ReplReasoningStore.PathFor("unsaved"), "{}");
        File.SetLastWriteTimeUtc(ReplReasoningStore.PathFor("unsaved"), DateTime.UtcNow.AddDays(-40));

        await ReplChats.DeleteOlderThanAsync(DateTime.UtcNow.AddDays(-30));

        Assert.False(File.Exists(ReplReasoningStore.PathFor("unsaved")));
    }

    [Fact]
    public void Settings_SaveChatsAndKeepDays()
    {
        var config = new UserConfig();
        Assert.Null(SettingsSetCommand.Apply(config, "repl.saveChats", "false"));
        Assert.Null(SettingsSetCommand.Apply(config, "repl.keepChatsDays", "30"));
        Assert.Equal((false, 30), (config.Repl.SaveChats!.Value, config.Repl.KeepChatsDays!.Value));

        SettingsSetCommand.Apply(config, "repl.saveChats", "true");
        Assert.Null(config.Repl.SaveChats);
        Assert.NotNull(SettingsSetCommand.Apply(config, "repl.keepChatsDays", "0"));
    }
}
