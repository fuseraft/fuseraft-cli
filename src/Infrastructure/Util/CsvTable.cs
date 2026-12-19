using System.Text;

namespace fuseraft.Infrastructure.Util;

/// <summary>Reads CSV and TSV files: quoted fields, embedded line breaks, and a delimiter guessed from the first lines.</summary>
public static class CsvTable
{
    /// <summary>The rows of <paramref name="path"/>; a .tsv is tab-delimited, a .csv is whichever of , ; tab | its first lines use consistently.</summary>
    public static List<List<string>> Read(string path)
    {
        var text = ReadText(path);
        var delimiter = Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : SniffDelimiter(text);
        return Parse(text, delimiter);
    }

    /// <summary>A file's text: UTF-8 unless a byte-order mark says otherwise, or Windows-1252 when it isn't valid UTF-8.</summary>
    internal static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var probe = new MemoryStream(bytes);
        using var reader = new StreamReader(probe, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        try
        {
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
        }
    }

    internal static char SniffDelimiter(string text)
    {
        var lines = text.Split('\n', 11).Take(10).Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count == 0) return ',';
        char best = ',';
        var bestScore = 0;
        foreach (var candidate in new[] { ',', ';', '\t', '|' })
        {
            var counts = lines.Select(l => CountOutsideQuotes(l, candidate)).ToList();
            if (counts[0] == 0) continue;
            // A delimiter that splits every line the same way beats one that only shows up often.
            var score = counts.Count(c => c == counts[0]) * 1000 + counts[0];
            if (score > bestScore) (best, bestScore) = (candidate, score);
        }
        return best;
    }

    private static int CountOutsideQuotes(string line, char delimiter)
    {
        var count = 0;
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') quoted = !quoted;
            else if (c == delimiter && !quoted) count++;
        }
        return count;
    }

    internal static List<List<string>> Parse(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var fieldStarted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(c);
                continue;
            }

            if (c == '"' && field.Length == 0) { quoted = true; fieldStarted = true; }
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); fieldStarted = false; }
            else if (c == '\r') { }
            else if (c == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
                if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
                row = [];
            }
            else { field.Append(c); fieldStarted = true; }
        }

        if (fieldStarted || field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
        }
        return rows;
    }

    /// <summary>Rows <paramref name="start"/> (1-based) onward, at most <paramref name="max"/> of them (0 = all), as pipe-delimited lines.</summary>
    public static string Format(IReadOnlyList<List<string>> rows, int start, int max) =>
        string.Join("\n", rows.Skip(Math.Max(0, start - 1)).Take(max > 0 ? max : int.MaxValue)
            .Select(r => string.Join(" | ", r.Select(f => f.ReplaceLineEndings(" ").Trim()))));
}
