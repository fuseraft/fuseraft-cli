using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Storage;
using Microsoft.Extensions.AI;

namespace fuseraft.Core.Skills;

/// <summary>
/// Shared plumbing for wiring up Microsoft.Agents.AI's Agent Skills feature
/// (<see cref="AgentFileSkillsSource"/>/<see cref="AgentSkillsProvider"/>) — the single
/// implementation both the REPL (<c>fuseraft repl</c>) and orchestration (<c>fuseraft run</c>)
/// use for skill discovery, frontmatter parsing/validation, and progressive disclosure. Nothing
/// in this file parses or validates SKILL.md content; that is entirely Microsoft's
/// <see cref="AgentFileSkillsSource"/>/<see cref="AgentSkillFrontmatter"/>. This file only
/// supplies the two things the library deliberately leaves to the host: where to search, and
/// how to execute a script file on this OS.
/// </summary>
public static class FuseraftSkillsSources
{
    /// <summary>
    /// Priority-ordered directories both the REPL and orchestration scan for skills
    /// (project-native → project cross-client → user-native → user cross-client).
    /// Non-existent directories are skipped by <see cref="AgentFileSkillsSource"/> itself.
    /// Deduplicated by resolved path — when <c>cwd</c> is the home directory (e.g. running
    /// <c>fuseraft repl</c> from <c>~</c>), the project and user <c>.agents/skills</c> entries
    /// are the same directory on disk, and scanning it twice would make
    /// <see cref="AgentFileSkillsSource"/> report every skill in it as a duplicate.
    /// </summary>
    public static string[] GetDefaultSearchDirs()
    {
        var cwd  = Directory.GetCurrentDirectory();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] dirs =
        [
            Path.Combine(cwd,  ".fuseraft", "skills"),
            Path.Combine(cwd,  ".agents",   "skills"),
            fuseraft.Core.FuseraftPaths.GlobalSkills,
            Path.Combine(home, ".agents",   "skills"),
            .. fuseraft.Core.Extensions.ExtensionStore.SkillDirs(),
        ];

        return [.. dirs.Select(Path.GetFullPath).Distinct()];
    }

    /// <summary>
    /// Source options every <see cref="AgentFileSkillsSource"/> fuseraft builds must use, so
    /// discovery, <c>fuseraft skills list/validate/add</c>, and the skill tools agree on which
    /// files a skill has. The library's own default search depth (2: the skill root plus one
    /// subdirectory) hides grouped references such as <c>references/components/*.md</c> —
    /// <c>read_skill_resource</c> reports them as not found while they sit on disk.
    /// </summary>
    public static AgentFileSkillsSourceOptions CreateSourceOptions(SkillsConfig? config) => new()
    {
        SearchDepth = Math.Clamp(config?.SearchDepth ?? SkillsConfig.DefaultSearchDepth, 1, SkillsConfig.MaxSearchDepth),
    };

    /// <summary><see cref="CreateSourceOptions(SkillsConfig?)"/> using the <c>skills</c> section of <c>~/.fuseraft/settings.json</c>.</summary>
    public static AgentFileSkillsSourceOptions CreateSourceOptions() =>
        CreateSourceOptions(UserConfigStore.Load().Config?.Skills);

    /// <summary>
    /// Applies the provider options fuseraft needs regardless of caller: fuseraft has no
    /// <c>Microsoft.Agents.AI</c> <c>ToolApprovalAgentOptions</c> pipeline wired up anywhere —
    /// neither the REPL (which drives <see cref="IChatClient"/> directly via
    /// <c>UseFunctionInvocation()</c>, a plain <c>Microsoft.Extensions.AI</c> concept with no
    /// approval semantics) nor orchestration (which has its own, unrelated
    /// <c>IHumanApprovalService</c> for shell commands, never wired to skill tools). Leaving
    /// <see cref="AgentSkillsProvider"/>'s default (approval required for all three tools) would
    /// make <c>load_skill</c>/<c>read_skill_resource</c>/<c>run_skill_script</c> silently
    /// non-functional rather than "safely gated" — a model's attempt to call them would come
    /// back as an unresolved approval request that nothing in fuseraft ever grants.
    /// </summary>
    public static void DisableApproval(AgentSkillsProviderOptions options)
    {
        options.DisableLoadSkillApproval        = true;
        options.DisableReadSkillResourceApproval = true;
        options.DisableRunSkillScriptApproval    = true;
    }

    /// <summary>
    /// Runs a file-based skill script as a local subprocess. Ported from Microsoft's own
    /// reference implementation (<c>samples/02-agents/AgentSkills/SubprocessScriptRunner.cs</c>
    /// in the agent-framework repo, referenced directly from <see cref="AgentSkillsProviderBuilder"/>'s
    /// own XML doc example) rather than reimplemented, since the framework does not ship a
    /// default script runner — <see cref="AgentFileSkillScriptRunner"/> is an intentional
    /// extension point the host must supply.
    /// </summary>
    public static async Task<object?> RunScriptAsync(
        AgentFileSkill skill,
        AgentFileSkillScript script,
        JsonElement? arguments,
        IServiceProvider? serviceProvider,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(script.FullPath))
            return $"Error: Script file not found: {script.FullPath}";

        var (fileName, leadingArgs) = ResolveCommand(script.FullPath, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

        var startInfo = new ProcessStartInfo
        {
            FileName               = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            WorkingDirectory       = Path.GetDirectoryName(script.FullPath) ?? ".",
        };
        foreach (var arg in leadingArgs)
            startInfo.ArgumentList.Add(arg);
        fuseraft.Infrastructure.Plugins.ProcessHelper.PreferUtf8(startInfo);

        if (arguments is { ValueKind: JsonValueKind.Array } json)
        {
            foreach (var element in json.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException(
                        $"File-based skill scripts only accept string CLI arguments but received a JSON element of kind '{element.ValueKind}'.");
                startInfo.ArgumentList.Add(element.GetString()!);
            }
        }
        else if (arguments is { ValueKind: JsonValueKind.Object } obj && TryFlattenArgumentsObject(obj, out var flattened))
        {
            foreach (var arg in flattened)
                startInfo.ArgumentList.Add(arg);
        }
        else if (arguments is not null && arguments.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            throw new InvalidOperationException(
                $"Expected a JSON array of CLI arguments but received {arguments.Value.ValueKind}.");
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
                return $"Error: Failed to start process for script '{script.Name}'.";

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask  = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            var output = await outputTask.ConfigureAwait(false);
            var error  = await errorTask.ConfigureAwait(false);

            if (!string.IsNullOrEmpty(error))
                output += $"\nStderr:\n{error}";
            if (process.ExitCode != 0)
                output += $"\nScript exited with code {process.ExitCode}";

            return string.IsNullOrEmpty(output) ? "(no output)" : output.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            process?.Kill(entireProcessTree: true);
            throw;
        }
        catch (Exception ex)
        {
            return $"Error: Failed to execute script '{script.Name}': {ex.Message}";
        }
        finally
        {
            process?.Dispose();
        }
    }

    // Discovery lists .cs by default, so it must be runnable; the "--" keeps a script's own
    // --flags from being parsed by `dotnet run` itself. On Windows a .ps1 falls back to Windows
    // PowerShell 5.1 when pwsh isn't installed; 5.1 needs an explicit -File (its default is
    // -Command) and -ExecutionPolicy Bypass (client SKUs default to Restricted).
    internal static (string FileName, string[] LeadingArgs) ResolveCommand(
        string scriptPath, bool isWindows, string? windowsPowerShell = null) =>
        Path.GetExtension(scriptPath) switch
        {
            ".py"  => (isWindows ? "python" : "python3", [scriptPath]),
            ".js"  => ("node", [scriptPath]),
            ".sh"  => ("bash", [scriptPath]),
            ".ps1" when isWindows => (
                windowsPowerShell ?? fuseraft.Infrastructure.Plugins.ProcessHelper.WindowsPowerShellPath.Value,
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath]),
            ".ps1" => ("pwsh", ["-NoProfile", "-NonInteractive", "-File", scriptPath]),
            ".cs"  => ("dotnet", ["run", scriptPath, "--"]),
            _      => (scriptPath, []),
        };

    // Recovers the dominant real-world RunScriptAsync failure mode: a model passing CLI
    // arguments as a flag/value object (e.g. {"--type":"Bug","--verbose":true}) instead of the
    // flat string array the tool actually expects, presumably by analogy to named-parameter
    // tool-calling conventions used elsewhere. Flattens each property into "--flag value" pairs
    // using CLI boolean-flag conventions (true → bare flag, false → omitted); refuses to guess
    // on nested objects/arrays/null so a genuinely malformed payload still surfaces the original
    // "expected an array" error instead of silently producing a wrong command line.
    internal static bool TryFlattenArgumentsObject(JsonElement obj, out List<string> args)
    {
        args = [];
        foreach (var property in obj.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    args.Add(property.Name);
                    args.Add(property.Value.GetString()!);
                    break;
                case JsonValueKind.Number:
                    args.Add(property.Name);
                    args.Add(property.Value.GetRawText());
                    break;
                case JsonValueKind.True:
                    args.Add(property.Name);
                    break;
                case JsonValueKind.False:
                    break;
                default:
                    args = [];
                    return false;
            }
        }
        return true;
    }
}
