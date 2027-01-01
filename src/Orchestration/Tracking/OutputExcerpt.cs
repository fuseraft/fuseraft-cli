namespace fuseraft.Orchestration.Tracking;

/// <summary>The part of a shell run's output that is saved as evidence: all of it when short, else its start and its end.</summary>
// A test run prints its verdict last ("BUILD SUCCEEDED", an error after pages of stdout), so the end is kept too.
public static class OutputExcerpt
{
    /// <summary>How many characters are kept from each end of a long output.</summary>
    public const int Half = 2048;

    /// <summary>The saved excerpt of <paramref name="output"/>.</summary>
    public static string Of(string output) =>
        output.Length <= 2 * Half
            ? output
            : $"{output[..Half]}\n[… {output.Length - 2 * Half} characters not kept …]\n{output[^Half..]}";
}
