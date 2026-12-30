namespace fuseraft.Core;

/// <summary>Finds what someone most likely meant when a name they typed doesn't exist.</summary>
internal static class NearMiss
{
    /// <summary>The one candidate closest to <paramref name="typed"/>, or null when none is close or two are equally close.</summary>
    internal static string? Suggest(string typed, IEnumerable<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var t = typed.Trim().ToLowerInvariant();

        string? best = null;
        var bestDistance = int.MaxValue;
        var tie = false;
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var c = candidate.ToLowerInvariant();
            if (c == t) return candidate;

            var distance = Distance(t, c);
            // Short names tolerate one slip; longer ones two, never more than a third of the name.
            if (distance > Math.Min(2, Math.Max(1, c.Length / 3))) continue;
            if (distance < bestDistance) { best = candidate; bestDistance = distance; tie = false; }
            else if (distance == bestDistance) tie = true;
        }
        return tie ? null : best;
    }

    /// <summary>Optimal-string-alignment distance: insertions, deletions, substitutions and adjacent swaps each cost 1.</summary>
    internal static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }
}
