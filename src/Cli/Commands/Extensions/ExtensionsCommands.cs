using System.ComponentModel;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Extensions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands.Extensions;

/// <summary>Installs, updates and removes extensions, and approves what they run.</summary>
internal static class ExtensionInstaller
{
    /// <summary>A git URL (any forge) rather than a folder.</summary>
    internal static bool IsGit(string source) =>
        source.StartsWith("https://", StringComparison.Ordinal) || source.StartsWith("http://", StringComparison.Ordinal)
        || source.StartsWith("ssh://", StringComparison.Ordinal) || source.StartsWith("git@", StringComparison.Ordinal)
        || source.StartsWith("file://", StringComparison.Ordinal) || source.EndsWith(".git", StringComparison.Ordinal) && !Directory.Exists(source);

    /// <summary>Fetches <paramref name="source"/> into a new temp folder; null with an error when it can't.</summary>
    internal static string? Fetch(string source, string? reference, out string? error)
    {
        error = null;
        var tmp = Path.Combine(FuseraftPaths.SystemTempRoot, $"ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(FuseraftPaths.SystemTempRoot);
        if (IsGit(source))
        {
            var args = new List<string> { "clone", "--quiet", "--depth", "1" };
            if (!string.IsNullOrWhiteSpace(reference)) args.AddRange(["--branch", reference]);
            args.AddRange(["--", source, tmp]);
            if (ReplCommands.Git(FuseraftPaths.SystemTempRoot, [.. args]).Exit != 0)
            {
                error = $"git clone {source}{(reference is null ? "" : $" ({reference})")} failed.";
                return null;
            }
            try { Directory.Delete(Path.Combine(tmp, ".git"), recursive: true); } catch { }
            return tmp;
        }
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(source.StartsWith('~')
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), source.TrimStart('~', '/'))
            : source));
        if (!Directory.Exists(full)) { error = $"{source} is neither a folder nor a git URL."; return null; }
        Copy(full, tmp);
        return tmp;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, dir);
            if (rel == ".git" || rel.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(Path.Combine(to, rel));
        }
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, file);
            if (rel.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            File.Copy(file, Path.Combine(to, rel), overwrite: true);
        }
    }

    /// <summary>Asks to approve the MCP servers and hooks; returns the hash to record, or null to leave them off.</summary>
    internal static string? Approve(string name, string dir, bool yes)
    {
        var hash = ExtensionStore.RunnablesHash(dir);
        if (hash.Length == 0) return null;
        var lines = ExtensionStore.DescribeRunnables(dir);
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(name)}[/] wants to run these programs:");
        foreach (var line in lines) AnsiConsole.MarkupLine($"  [yellow]•[/] {Markup.Escape(line)}");
        if (yes) return hash;
        if (Console.IsInputRedirected || !AnsiConsole.Profile.Capabilities.Interactive)
        {
            AnsiConsole.MarkupLine($"[dim]Not approved: they stay off. Approve them with fuseraft extensions approve {Markup.Escape(name)}.[/]");
            return null;
        }
        if (AnsiConsole.Confirm("Allow them to run in your chats?", defaultValue: false)) return hash;
        AnsiConsole.MarkupLine($"[dim]They stay off; the rest of {Markup.Escape(name)} works. fuseraft extensions approve {Markup.Escape(name)} turns them on.[/]");
        return null;
    }

    internal static void Report(string name, string dir)
    {
        string[] parts = ["skills", "agents", "commands", "styles"];
        var found = parts.Where(p => Directory.Exists(Path.Combine(dir, p)))
            .Select(p => $"{Directory.EnumerateFileSystemEntries(Path.Combine(dir, p)).Count()} {p}").ToList();
        if (File.Exists(Path.Combine(dir, ExtensionStore.McpFile))) found.Add("MCP servers");
        if (File.Exists(Path.Combine(dir, ExtensionStore.HooksFile))) found.Add("hooks");
        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(name)}: {Markup.Escape(found.Count == 0 ? "nothing to add (no skills/, agents/, commands/, styles/, mcp.json or hooks.json)" : string.Join(", ", found))}[/]");
    }
}

public sealed class ExtensionsAddSettings : CommandSettings
{
    [CommandArgument(0, "<SOURCE>")]
    [Description("A git URL (any host) or a folder")]
    public string Source { get; set; } = "";

    [CommandOption("--ref <REF>")]
    [Description("Branch or tag to install from a git URL")]
    public string? Ref { get; set; }

    [CommandOption("--yes")]
    [Description("Approve its MCP servers and hooks without asking (they're still listed)")]
    public bool Yes { get; set; }
}

public sealed class ExtensionsAddCommand : Command<ExtensionsAddSettings>
{
    public override int Execute(CommandContext context, ExtensionsAddSettings settings, CancellationToken cancellationToken)
    {
        if (ExtensionInstaller.Fetch(settings.Source, settings.Ref, out var error) is not { } tmp)
            return Fail(error!);
        try
        {
            if (ExtensionStore.ReadManifest(tmp, out error) is not { } manifest)
                return Fail($"{settings.Source} isn't a fuseraft extension: {error}.");
            var state = ExtensionStore.LoadState();
            var dest = Path.Combine(ExtensionStore.Root, manifest.Name);
            if (state.ContainsKey(manifest.Name) || Directory.Exists(dest))
                return Fail($"{manifest.Name} is already installed. fuseraft extensions update {manifest.Name} gets its latest version.");
            Directory.CreateDirectory(ExtensionStore.Root);
            Directory.Move(tmp, dest);
            var approved = ExtensionInstaller.Approve(manifest.Name, dest, settings.Yes);
            state[manifest.Name] = new ExtensionRecord
            {
                Source = ExtensionInstaller.IsGit(settings.Source) ? settings.Source : Path.GetFullPath(settings.Source),
                Ref = settings.Ref, Approved = approved,
            };
            ExtensionStore.SaveState(state);
            AnsiConsole.MarkupLine($"[green]✓[/] Installed {Markup.Escape(manifest.Name)}{(manifest.Version is null ? "" : $" {Markup.Escape(manifest.Version)}")}. New chats pick it up.");
            ExtensionInstaller.Report(manifest.Name, dest);
            return 0;
        }
        finally { if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { } }
    }

    internal static int Fail(string message)
    {
        AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(message)}");
        return 1;
    }
}

public sealed class ExtensionsListCommand : Command
{
    public override int Execute(CommandContext context, CancellationToken cancellationToken)
    {
        var all = ExtensionStore.All();
        if (all.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No extensions installed. fuseraft extensions add <git-url|folder> installs one.[/]");
            return 0;
        }
        foreach (var e in all)
        {
            var runs = ExtensionStore.RunnablesHash(e.Directory).Length == 0 ? ""
                : e.RunnablesApproved ? " · programs approved" : " · programs not approved";
            AnsiConsole.MarkupLine($"{(e.Record.Enabled ? "[green]●[/]" : "[dim]○[/]")} [bold]{Markup.Escape(e.Name)}[/]{(e.Manifest?.Version is { } v ? $" {Markup.Escape(v)}" : "")}"
                + $"[dim]{Markup.Escape(runs)}{(e.Record.Enabled ? "" : " · disabled")}[/]");
            if (e.Manifest?.Description is { } d) AnsiConsole.MarkupLine($"    {Markup.Escape(d)}");
            AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(e.Record.Source)}{(e.Record.Ref is null ? "" : $" @ {Markup.Escape(e.Record.Ref)}")}[/]");
        }
        return 0;
    }
}

public sealed class ExtensionNameSettings : CommandSettings
{
    [CommandArgument(0, "<NAME>")]
    public string Name { get; set; } = "";
}

public sealed class ExtensionsRemoveCommand : Command<ExtensionNameSettings>
{
    public override int Execute(CommandContext context, ExtensionNameSettings settings, CancellationToken cancellationToken)
    {
        var state = ExtensionStore.LoadState();
        if (!state.Remove(settings.Name)) return ExtensionsAddCommand.Fail($"{settings.Name} isn't installed.");
        var dir = Path.Combine(ExtensionStore.Root, settings.Name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        ExtensionStore.SaveState(state);
        AnsiConsole.MarkupLine($"[green]✓[/] Removed {Markup.Escape(settings.Name)}.");
        return 0;
    }
}

public sealed class ExtensionsUpdateSettings : CommandSettings
{
    [CommandArgument(0, "[NAME]")]
    [Description("The extension to update; all of them without one")]
    public string? Name { get; set; }

    [CommandOption("--yes")]
    [Description("Approve changed MCP servers and hooks without asking")]
    public bool Yes { get; set; }
}

public sealed class ExtensionsUpdateCommand : Command<ExtensionsUpdateSettings>
{
    public override int Execute(CommandContext context, ExtensionsUpdateSettings settings, CancellationToken cancellationToken)
    {
        var state = ExtensionStore.LoadState();
        var names = settings.Name is { } one ? [one] : state.Keys.ToList();
        if (settings.Name is not null && !state.ContainsKey(settings.Name)) return ExtensionsAddCommand.Fail($"{settings.Name} isn't installed.");
        var failed = 0;
        foreach (var name in names)
        {
            var record = state[name];
            if (ExtensionInstaller.Fetch(record.Source, record.Ref, out var error) is not { } tmp)
            {
                AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(name)}: {Markup.Escape(error!)}");
                failed++;
                continue;
            }
            try
            {
                var manifest = ExtensionStore.ReadManifest(tmp, out error);
                if (manifest is null || manifest.Name != name)
                {
                    AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(name)}: {Markup.Escape(manifest is null ? error! : $"its manifest now names {manifest.Name}")}");
                    failed++;
                    continue;
                }
                var dir = Path.Combine(ExtensionStore.Root, name);
                var changedRunnables = ExtensionStore.RunnablesHash(tmp) != ExtensionStore.RunnablesHash(dir);
                Directory.Delete(dir, recursive: true);
                Directory.Move(tmp, dir);
                var approved = record.Approved;
                if (changedRunnables)
                {
                    AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(name)}'s MCP servers or hooks changed.");
                    approved = ExtensionInstaller.Approve(name, dir, settings.Yes);
                }
                state[name] = record with { Approved = approved };
                AnsiConsole.MarkupLine($"[green]✓[/] Updated {Markup.Escape(name)}{(manifest.Version is null ? "" : $" to {Markup.Escape(manifest.Version)}")}.");
            }
            finally { if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { } }
        }
        ExtensionStore.SaveState(state);
        return failed > 0 ? 1 : 0;
    }
}

public sealed class ExtensionsEnableCommand : Command<ExtensionNameSettings>
{
    public override int Execute(CommandContext context, ExtensionNameSettings settings, CancellationToken cancellationToken) =>
        ExtensionsToggle.Set(settings.Name, enabled: true);
}

public sealed class ExtensionsDisableCommand : Command<ExtensionNameSettings>
{
    public override int Execute(CommandContext context, ExtensionNameSettings settings, CancellationToken cancellationToken) =>
        ExtensionsToggle.Set(settings.Name, enabled: false);
}

internal static class ExtensionsToggle
{
    public static int Set(string name, bool enabled)
    {
        var state = ExtensionStore.LoadState();
        if (!state.TryGetValue(name, out var record)) return ExtensionsAddCommand.Fail($"{name} isn't installed.");
        state[name] = record with { Enabled = enabled };
        ExtensionStore.SaveState(state);
        AnsiConsole.MarkupLine($"[green]✓[/] {(enabled ? "Enabled" : "Disabled")} {Markup.Escape(name)} for new chats.");
        return 0;
    }
}

public sealed class ExtensionsApproveCommand : Command<ExtensionNameSettings>
{
    public override int Execute(CommandContext context, ExtensionNameSettings settings, CancellationToken cancellationToken)
    {
        var state = ExtensionStore.LoadState();
        if (!state.TryGetValue(settings.Name, out var record)) return ExtensionsAddCommand.Fail($"{settings.Name} isn't installed.");
        var dir = Path.Combine(ExtensionStore.Root, settings.Name);
        if (ExtensionStore.RunnablesHash(dir).Length == 0)
        {
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(settings.Name)} has no MCP servers or hooks to approve.[/]");
            return 0;
        }
        var approved = ExtensionInstaller.Approve(settings.Name, dir, yes: false);
        if (approved is null) return 1;
        state[settings.Name] = record with { Approved = approved };
        ExtensionStore.SaveState(state);
        AnsiConsole.MarkupLine($"[green]✓[/] Approved. New chats run them.");
        return 0;
    }
}
