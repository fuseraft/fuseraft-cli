using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using fuseraft.Core.Skills;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>What each skill says about its arguments (<c>argument-hint</c>, <c>arguments</c>), read once per change to its SKILL.md.</summary>
internal static class ReplSkillHints
{
    private static readonly ConcurrentDictionary<string, (DateTime Stamp, SkillArguments.Spec Spec)> Cache = new(StringComparer.Ordinal);

    public static SkillArguments.Spec SpecOf(AgentSkill skill)
    {
        var metadata = skill.Frontmatter.Metadata is { } m ? m.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") : null;
        if (skill is not AgentFileSkill file)
            return SkillArguments.Read(null, metadata);
        var path = Path.Combine(file.Path, "SKILL.md");
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                return cached.Spec;
            var spec = SkillArguments.Read(File.ReadAllText(path), metadata);
            Cache[path] = (stamp, spec);
            return spec;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return SkillArguments.Read(null, metadata);
        }
    }

    public static string? For(AgentSkill skill) => SpecOf(skill).Hint;

    /// <summary>The skill named <paramref name="name"/>'s hint, for completion.</summary>
    public static string? For(ReplSessionContext ctx, string name) =>
        ctx.Skills.FirstOrDefault(s => s.Frontmatter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } skill ? For(skill) : null;
}
