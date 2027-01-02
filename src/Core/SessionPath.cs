namespace fuseraft.Core;

/// <summary>
/// Resolves a path that may name a session (<c>{session_id}</c>) for the session a component is working in. Components
/// keep the template and resolve it whenever their session changes, so a <c>fuseraft serve</c> task never writes
/// another task's files. See docs/concurrency.md.
/// </summary>
public static class SessionPath
{
    private const string Token = "{session_id}";

    public static bool NamesSession(string? template) =>
        template is not null && template.Contains(Token, StringComparison.Ordinal);

    /// <summary>The path for <paramref name="sessionId"/>; null when the template names a session and none is bound yet.</summary>
    public static string? Resolve(string? template, string? sessionId)
    {
        if (template is null) return null;
        if (!NamesSession(template)) return FuseraftPaths.ExpandSessionId(template, "");
        return sessionId is { Length: > 0 } ? FuseraftPaths.ExpandSessionId(template, sessionId) : null;
    }

    /// <summary>Like <see cref="Resolve"/>, for a writer: a template with no session bound is a fuseraft bug, reported as one.</summary>
    public static string Require(string template, string? sessionId, string what) =>
        Resolve(template, sessionId)
        ?? throw new InvalidOperationException($"{what}: '{template}' names a session, and none is bound yet.");
}
