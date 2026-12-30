using System.Reflection;
using fuseraft.Core;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli;

/// <summary>
/// Warns a person at a terminal about an option the command doesn't know (<c>--modle</c>), which would otherwise be
/// ignored without a word. Not an error: a newer client passing an option an older CLI lacks must keep working.
/// </summary>
internal sealed class UnknownOptionWarning : ICommandInterceptor
{
    public void Intercept(CommandContext context, CommandSettings settings)
    {
        if (Console.IsInputRedirected || Console.IsErrorRedirected) return;
        foreach (var line in Warnings(context.Remaining.Parsed.Select(g => g.Key), settings.GetType()))
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(line)}[/]");
    }

    /// <summary>One line per unknown option, naming the closest real one when there is one.</summary>
    internal static IEnumerable<string> Warnings(IEnumerable<string> unknown, Type settingsType)
    {
        var known = OptionNames(settingsType).ToList();
        foreach (var key in unknown)
        {
            var name  = key.TrimStart('-');
            var typed = key.StartsWith('-') ? key : name.Length == 1 ? $"-{name}" : $"--{name}";
            yield return NearMiss.Suggest(name, known) is { } near
                ? $"Ignoring unknown option {typed}: did you mean --{near}?"
                : $"Ignoring unknown option {typed}. See --help for the options this command takes.";
        }
    }

    private static IEnumerable<string> OptionNames(Type settingsType) =>
        settingsType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.GetCustomAttribute<CommandOptionAttribute>())
            .OfType<CommandOptionAttribute>()
            .SelectMany(a => a.LongNames);
}
