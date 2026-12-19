using System.ComponentModel;
using Microsoft.Agents.AI;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Core;
using fuseraft.Core.Skills;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Commands.Skills;

// fuseraft skills add <source> [--path <dir>] [--ref <branch or tag>]

public sealed class SkillsAddSettings : CommandSettings
{
    [CommandArgument(0, "<source>")]
    [Description("A skill directory (containing SKILL.md), a SKILL.md file, or a git repository URL (https://, ssh://, git@host:path, file://).")]
    public string Source { get; set; } = string.Empty;

    [CommandOption("--path <dir>")]
    [Description("For a git repository: the skill's folder in it, when the repository holds more than one skill.")]
    public string? Path { get; set; }

    [CommandOption("--ref <name>")]
    [Description("For a git repository: the branch or tag to install from. Default: the repository's default branch.")]
    public string? Ref { get; set; }

    public override ValidationResult Validate()
    {
        if ((Path is not null || Ref is not null) && !SkillGitSource.IsGitUrl(Source))
            return ValidationResult.Error("--path and --ref are for a git repository URL.");
        return ValidationResult.Success();
    }
}

public sealed class SkillsAddCommand : AsyncCommand<SkillsAddSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SkillsAddSettings settings, CancellationToken cancellationToken)
    {
        if (SkillGitSource.IsGitUrl(settings.Source))
            return await AddFromGitAsync(settings, cancellationToken);
        if (SkillGitSource.IsUnencryptedUrl(settings.Source))
        {
            AnsiConsole.MarkupLine("[red]✗ Plain http:// and git:// aren't supported:[/] nothing checks what they bring back. Use the https:// or ssh address.");
            return 1;
        }

        var sourcePath = FuseraftPaths.ExpandPath(settings.Source);

        // sourceSkillDir is non-null only when settings.Source names a skill directory
        // (as opposed to a bare SKILL.md path) — only then do we know every file under it
        // belongs to the skill and is safe to copy alongside SKILL.md (references/, scripts/).
        string  skillMdPath;
        string? sourceSkillDir = null;
        if (File.Exists(sourcePath) && System.IO.Path.GetFileName(sourcePath).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            skillMdPath = sourcePath;
        else if (Directory.Exists(sourcePath))
        {
            skillMdPath    = System.IO.Path.Combine(sourcePath, "SKILL.md");
            sourceSkillDir = sourcePath;
            if (!File.Exists(skillMdPath))
            {
                AnsiConsole.MarkupLine($"[red]✗ No SKILL.md found in {Markup.Escape(sourcePath)}[/]");
                return 1;
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]✗ Path not found: {Markup.Escape(settings.Source)}[/]");
            return 1;
        }

        return await InstallAsync(skillMdPath, sourceSkillDir, fromDownload: false, cancellationToken);
    }

    internal static async Task<int> AddFromGitAsync(SkillsAddSettings settings, CancellationToken cancellationToken)
    {
        var clone = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fuseraft-skill-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            AnsiConsole.MarkupLine($"[dim]Cloning {Markup.Escape(settings.Source)}…[/]");
            if (await SkillGitSource.CloneAsync(settings.Source, settings.Ref, clone, cancellationToken) is { } cloneError)
            {
                AnsiConsole.MarkupLine($"[red]✗ Could not clone {Markup.Escape(settings.Source)}:[/] {Markup.Escape(cloneError)}");
                return 1;
            }

            var (skillDir, error) = SkillGitSource.FindSkill(clone, settings.Path);
            if (skillDir is null)
            {
                AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(error!)}");
                return 1;
            }

            var result = await InstallAsync(System.IO.Path.Combine(skillDir, "SKILL.md"), skillDir, fromDownload: true, cancellationToken);
            if (result == 0)
                AnsiConsole.MarkupLine("[dim]A skill's scripts run on your machine when it's used. Read what you installed if you don't know its source well.[/]");
            return result;
        }
        finally
        {
            SkillGitSource.DeleteClone(clone);
        }
    }

    private static async Task<int> InstallAsync(string skillMdPath, string? sourceSkillDir, bool fromDownload, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(skillMdPath, cancellationToken);
        var slug    = SkillsHelpers.ExtractSlug(content)
                      ?? SkillsHelpers.ToSlug(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(skillMdPath)) ?? "skill");

        if (string.IsNullOrWhiteSpace(slug))
        {
            AnsiConsole.MarkupLine("[red]✗ Could not derive a slug. Add a 'name:' field to the SKILL.md frontmatter.[/]");
            return 1;
        }

        // Guarantee the installed file's 'name:' field matches the directory it's installed
        // under — a raw name that needed slugifying (spaces, uppercase, ...) would otherwise
        // leave the two disagreeing, which works fine in the REPL's lenient loader but is
        // silently dropped by fuseraft's orchestration skills provider.
        content = SkillsHelpers.CanonicalizeName(content, slug);

        var destDir  = System.IO.Path.Combine(FuseraftPaths.GlobalSkills, slug);
        var destPath = System.IO.Path.Combine(destDir, "SKILL.md");
        var isUpdate = File.Exists(destPath);

        Directory.CreateDirectory(destDir);
        if (sourceSkillDir is not null)
        {
            // Copy the whole skill directory (SKILL.md plus references/, scripts/, and any
            // other bundled files) — copying SKILL.md alone silently strips everything a
            // skill's own instructions point to (load_skill/read_skill_resource/run_skill_script).
            DirectoryMirror.Mirror(sourceSkillDir, destDir, skipLinks: fromDownload);
        }
        // Write (or overwrite, if just copied) SKILL.md with the possibly name-canonicalized content.
        await File.WriteAllTextAsync(destPath, content, cancellationToken);

        await using var index = new SkillIndex();
        try
        {
            await index.IndexAsync(slug, destPath, content, cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("e_sqlite3") || ex.Message.Contains("SQLite"))
        {
            AnsiConsole.MarkupLine($"[red]✗ Skill index unavailable:[/] {Markup.Escape(ex.Message)}");
            // The skill file was already written; report partial success so the user isn't blocked.
            var verb2 = isUpdate ? "Updated" : "Added";
            AnsiConsole.MarkupLine($"[green]✓[/] {verb2} [bold]{Markup.Escape(slug)}[/] → {Markup.Escape(destPath)} [dim](index skipped)[/]");
            return 0;
        }

        var verb = isUpdate ? "Updated" : "Added";
        AnsiConsole.MarkupLine($"[green]✓[/] {verb} [bold]{Markup.Escape(slug)}[/] → {Markup.Escape(destPath)}");

        // Canonicalizing the name only guarantees name-matches-directory; description/
        // compatibility could still be missing or too long. Confirm with the same
        // AgentFileSkillsSource pipeline orchestration and the REPL actually use, rather than
        // re-deriving the answer here.
        var checkSource = new AgentFileSkillsSource(destDir, FuseraftSkillsSources.RunScriptAsync, FuseraftSkillsSources.CreateSourceOptions());
        var checkResult = await checkSource.GetSkillsAsync(
            new AgentSkillsSourceContext(SkillDiscoveryAgent.Create(), session: null), cancellationToken);
        if (checkResult.Count == 0)
            AnsiConsole.MarkupLine(
                $"[yellow]⚠[/] '{Markup.Escape(slug)}' does not fully conform to the Agent Skills specification " +
                $"(name matches its directory, but check description/compatibility). It will work in the REPL but " +
                $"'fuseraft run' orchestration sessions will silently drop it — run [bold]fuseraft skills validate {Markup.Escape(slug)}[/] for details.");

        return 0;
    }
}
