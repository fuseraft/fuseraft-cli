namespace fuseraft.Cli.Team;

/// <summary>
/// Where a project's team file lives when no path is given: <c>.fuseraft/config/team.yaml</c>, or the
/// <c>orchestration.yaml</c> (or <c>.json</c>) that projects made before v1.62.0 have.
/// </summary>
internal static class DefaultTeamFile
{
    public const string Relative = ".fuseraft/config/team.yaml";

    private static readonly string[] Earlier = ["orchestration.yaml", "orchestration.json"];

    /// <summary>The project's team file: team.yaml, else an earlier orchestration file that exists, else where team.yaml goes.</summary>
    public static string In(string root)
    {
        var dir = Path.Combine(root, ".fuseraft", "config");
        var team = Path.Combine(dir, "team.yaml");
        if (File.Exists(team))
            return team;
        return Earlier.Select(name => Path.Combine(dir, name)).FirstOrDefault(File.Exists) ?? team;
    }

    /// <summary><see cref="In"/> for the working directory, relative to it when given that way.</summary>
    public static string Here() => Path.GetRelativePath(Directory.GetCurrentDirectory(), In(Directory.GetCurrentDirectory())).Replace('\\', '/');
}
