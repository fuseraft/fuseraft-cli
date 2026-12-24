namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// One <c>fuseraft exec</c> run: the task the REPL sends as its only message, and what the turn left behind for the
/// summary (its last reply, the files it changed, whether it failed).
/// </summary>
internal sealed class ExecRun(string task)
{
    public string Task { get; } = task;

    /// <summary>Set once the task has been sent; the REPL ends at its next prompt.</summary>
    public bool Sent { get; set; }

    public string? LastReply { get; set; }

    public bool Failed { get; set; }

    public string? Error { get; set; }

    public string? SessionId { get; set; }

    public (long Input, long Output, long Cached)? Usage { get; set; }
    public decimal? CostUsd { get; set; }

    private readonly List<(char Sigil, string Path)> _files = [];

    public IReadOnlyList<(char Sigil, string Path)> Files => _files;

    public void AddFiles(IEnumerable<(char Sigil, string Path)> changes)
    {
        foreach (var change in changes)
        {
            _files.RemoveAll(f => f.Path == change.Path);
            _files.Add(change);
        }
    }
}
