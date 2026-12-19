using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// The REPL's file and shell protections: the built-in ones, plus what the project's team file and
/// <c>.fuseraft/settings.json</c> add. Both files come with a clone, so they can only add protection; letting chats read
/// credential files takes the settings file's <c>security.denyCredentialFiles: false</c>, which waits for your approval.
/// </summary>
internal sealed record ReplSecurity(ShellPolicy ShellPolicy, List<string> FileSystemDeny, bool DenyCredentialFiles)
{
    internal static ReplSecurity For(SecurityConfig? teamSecurity, ProjectSession project, List<string> warnings)
    {
        if (teamSecurity?.DenyCredentialFiles == false && project.DenyCredentialFiles)
            warnings.Add("The team file's security.denyCredentialFiles: false doesn't apply to chats: a project file can't " +
                         $"turn protection off by itself. To let chats here read credential files, set it in {ProjectSettings.FileName} " +
                         "(fuseraft settings set --project security.denyCredentialFiles false), which waits for your approval.");
        var denyCredentialFiles = project.DenyCredentialFiles;

        var shell = DefaultSecurityPolicy.MergeShellPolicy(teamSecurity?.ShellPolicy);
        shell = shell with { Deny = [.. shell.Deny.Concat(project.ShellDeny).Distinct(StringComparer.OrdinalIgnoreCase)] };

        var fileSystem = DefaultSecurityPolicy.MergeFileSystemDeny(teamSecurity?.FileSystemPermissions, denyCredentialFiles);
        return new(shell, [.. fileSystem.Concat(project.FileSystemDeny).Distinct(StringComparer.OrdinalIgnoreCase)], denyCredentialFiles);
    }
}
