using fuseraft.Core;

namespace FuseraftCli.Tests;

public sealed class SessionPathTests
{
    [Fact]
    public void Resolve_PutsTheSessionIn() =>
        Assert.Equal("/x/s1/changes.json", SessionPath.Resolve("/x/{session_id}/changes.json", "s1"));

    [Fact]
    public void Resolve_WithNoSession_IsNull_ForATemplate() =>
        Assert.Null(SessionPath.Resolve("/x/{session_id}/changes.json", null));

    [Fact]
    public void Resolve_APathNamingNoSession_IsThatPath() =>
        Assert.Equal("/x/changes.json", SessionPath.Resolve("/x/changes.json", null));

    [Fact]
    public void Require_WithNoSession_SaysWhatHadNone() =>
        Assert.Contains("ChangeTracker", Assert.Throws<InvalidOperationException>(
            () => SessionPath.Require("/x/{session_id}/c.json", "", "ChangeTracker")).Message);
}
