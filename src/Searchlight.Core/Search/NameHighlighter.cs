namespace Searchlight.Core.Search;

/// <summary>
/// Which parts of a file name the typed words matched, so the row can show them in bold
/// (like Windows search). Case- and accent-insensitive; filter keywords (ext:, in:…) are ignored.
/// </summary>
public static class NameHighlighter
{
    /// <summary>Sorted, non-overlapping (start, length) ranges of <paramref name="name"/> to emphasise.</summary>
    public static IReadOnlyList<(int Start, int Length)> Ranges(string? name, string? query)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }
        var text = SearchQuery.Parse(query).Text;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => TextFold.Fold(w.Trim('*', '?', '"')))
            .Where(w => w.Length > 0)
            .Distinct()
            .ToList();
        if (words.Count == 0)
        {
            return [];
        }
        var folded = TextFold.Fold(name);
        var marked = new bool[name.Length];
        foreach (var word in words)
        {
            // Prefer a match at a word start ("pump" in "Hydro_Pump.dwg"), else the first one anywhere
            var index = -1;
            for (var i = folded.IndexOf(word, StringComparison.Ordinal); i >= 0; i = folded.IndexOf(word, i + 1, StringComparison.Ordinal))
            {
                if (index < 0)
                {
                    index = i;
                }
                if (i == 0 || !char.IsLetterOrDigit(folded[i - 1]))
                {
                    index = i;
                    break;
                }
            }
            if (index >= 0)
            {
                Array.Fill(marked, true, index, word.Length);
            }
        }
        var ranges = new List<(int, int)>();
        for (var i = 0; i < marked.Length; i++)
        {
            if (!marked[i])
            {
                continue;
            }
            var start = i;
            while (i < marked.Length && marked[i])
            {
                i++;
            }
            ranges.Add((start, i - start));
        }
        return ranges;
    }
}
