using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using fuseraft.Core.Skills;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>What each skill says it takes after <c>$name</c> (its <c>argument-hint</c>), read once per change to its SKILL.md.</summary>
internal static class ReplSkillHints
{
    private static readonly ConcurrentDictionary<string, (DateTime Stamp, string? Hint)> Cache = new(StringComparer.Ordinal);

    public static string? For(AgentSkill skill)
    {
        var metadata = skill.Frontmatter.Metadata is { } m ? m.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") : null;
        if (skill is not AgentFileSkill file)
            return SkillArguments.Hint(null, metadata);
        var path = Path.Combine(file.Path, "SKILL.md");
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                return cached.Hint;
            var hint = SkillArguments.Hint(File.ReadAllText(path), metadata);
            Cache[path] = (stamp, hint);
            return hint;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return SkillArguments.Hint(null, metadata);
        }
    }

    /// <summary>The skill named <paramref name="name"/>'s hint, for completion.</summary>
    public static string? For(ReplSessionContext ctx, string name) =>
        ctx.Skills.FirstOrDefault(s => s.Frontmatter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } skill ? For(skill) : null;
}
