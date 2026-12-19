namespace fuseraft.Cli.Templates;

/// <summary>A template that can't be found, read or rendered; the message says what to fix.</summary>
public sealed class TemplateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Where a template was found. Project shadows user, which shadows built-in.</summary>
public enum TemplateSource { Builtin, User, Project, Path }

/// <summary>A variable a template declares; one with no default is required.</summary>
public sealed record TemplateVariable(string Name, string? Description, string? Default)
{
    public bool Required => Default is null;
}

/// <summary>One file a template writes, at a <c>/</c>-separated path relative to the template folder.</summary>
public sealed record TemplateFile(string RelativePath, string Content);

/// <summary>A loaded template: what it is, where it came from, and the files it writes.</summary>
public sealed record TeamTemplate(
    string Name,
    string Title,
    string Description,
    TemplateSource Source,
    string Location,
    string TeamFile,
    IReadOnlyList<TemplateVariable> Variables,
    IReadOnlyList<TemplateFile> Files)
{
    /// <summary>The template's team file.</summary>
    public TemplateFile Team => Files.First(f => f.RelativePath == TeamFile);

    /// <summary>Every file other than the team file, written next to it.</summary>
    public IEnumerable<TemplateFile> OtherFiles => Files.Where(f => f.RelativePath != TeamFile);

    public string SourceLabel => Source switch
    {
        TemplateSource.Builtin => "built-in",
        TemplateSource.User    => "user",
        TemplateSource.Project => "project",
        _                      => "path",
    };
}

/// <summary>The fields of <c>template.yaml</c>. Loaded strictly, like a team file.</summary>
public sealed record TemplateManifest
{
    public string? Name        { get; init; }
    public string? Title       { get; init; }
    public string? Description { get; init; }
    public string? TeamFile    { get; init; }
    public Dictionary<string, TemplateVariableSpec> Variables { get; init; } = [];
}

/// <summary>One entry under <c>variables:</c> in <c>template.yaml</c>.</summary>
public sealed record TemplateVariableSpec
{
    public string? Description { get; init; }
    public string? Default     { get; init; }
}
