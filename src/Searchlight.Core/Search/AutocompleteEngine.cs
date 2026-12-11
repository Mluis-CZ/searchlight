namespace Searchlight.Core.Search;

public enum AutocompleteSource { History, Keyword, Extension, Location, Name }

/// <summary>
/// A completion of the typed text: <see cref="Accepted"/> is what the query becomes on Tab / →,
/// <see cref="GhostSuffix"/> the grey text drawn after the caret.
/// </summary>
public sealed record AutocompleteSuggestion(string Accepted, string GhostSuffix, AutocompleteSource Source);

/// <summary>
/// Pure inline-autocomplete rules (no I/O). Sources in priority order: pinned/recent searches
/// (prefix of the whole query), filter keywords and values (<c>ext:</c>, <c>in:</c>), then an
/// indexed name for the last word (<see cref="NamePrefix"/> + <see cref="FromName"/>, looked up by the caller).
/// Matching is case- and diacritics-insensitive; the accepted text keeps the real spelling.
/// </summary>
public static class AutocompleteEngine
{
    public const int MinNamePrefixLength = 2;

    public static AutocompleteSuggestion? Suggest(
        string text,
        IReadOnlyList<string> history,
        IReadOnlyList<string> extensionsByCount,
        IReadOnlyList<string> locations)
    {
        if (string.IsNullOrEmpty(text) || char.IsWhiteSpace(text[^1]))
        {
            return null;
        }

        foreach (var entry in history)
        {
            if (entry.Length > text.Length && TextFold.StartsWithFolded(entry, text))
            {
                return new AutocompleteSuggestion(entry, entry[text.Length..], AutocompleteSource.History);
            }
        }

        var (word, inQuote) = LastWord(text);

        if (!inQuote && IsKeywordStart(word, SearchQuery.ExtKeyword))
        {
            var rest = SearchQuery.ExtKeyword[word.Length..];
            return new AutocompleteSuggestion(text + rest, rest, AutocompleteSource.Keyword);
        }
        if (!inQuote && word.Equals("in", StringComparison.OrdinalIgnoreCase))
        {
            return new AutocompleteSuggestion(text + ":", ":", AutocompleteSource.Keyword);
        }

        if (word.StartsWith(SearchQuery.ExtKeyword, StringComparison.OrdinalIgnoreCase))
        {
            var value = word[SearchQuery.ExtKeyword.Length..];
            var partial = value[(value.LastIndexOfAny([',', ';']) + 1)..].TrimStart('.');
            foreach (var ext in extensionsByCount)
            {
                if (ext.Length > partial.Length && TextFold.StartsWithFolded(ext, partial))
                {
                    return new AutocompleteSuggestion(text[..^partial.Length] + ext, ext[partial.Length..], AutocompleteSource.Extension);
                }
            }
            return null;
        }

        if (word.StartsWith(SearchQuery.InKeyword, StringComparison.OrdinalIgnoreCase))
        {
            var value = word[SearchQuery.InKeyword.Length..];
            var quoted = value.StartsWith('"');
            if (quoted && value.Length > 1 && value.EndsWith('"'))
            {
                return null; // closed quote: already complete
            }
            var partial = quoted ? value[1..] : value;
            foreach (var location in locations)
            {
                if (location.Length <= partial.Length || !TextFold.StartsWithFolded(location, partial))
                {
                    continue;
                }
                var needsQuotes = quoted || location.Any(char.IsWhiteSpace);
                var accepted = text[..^value.Length] + (needsQuotes ? "\"" + location + "\"" : location);
                var ghost = TextFold.StartsWithFolded(accepted, text)
                    ? accepted[text.Length..]
                    : location[partial.Length..]; // a quote was inserted before the typed part
                return new AutocompleteSuggestion(accepted, ghost, AutocompleteSource.Location);
            }
            return null;
        }

        return null;
    }

    /// <summary>The last word to look up as an indexed name, or null (too short, a filter, inside quotes, trailing space).</summary>
    public static string? NamePrefix(string text)
    {
        if (string.IsNullOrEmpty(text) || char.IsWhiteSpace(text[^1]))
        {
            return null;
        }
        var (word, inQuote) = LastWord(text);
        if (inQuote || word.Length < MinNamePrefixLength || word.Contains('"')
            || word.StartsWith(SearchQuery.ExtKeyword, StringComparison.OrdinalIgnoreCase)
            || word.StartsWith(SearchQuery.InKeyword, StringComparison.OrdinalIgnoreCase)
            || IsKeywordStart(word, SearchQuery.ExtKeyword)
            || word.Equals("in", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return word;
    }

    /// <summary>Completes the last word with an indexed name (real case and diacritics).</summary>
    public static AutocompleteSuggestion? FromName(string text, string realName)
    {
        var word = NamePrefix(text);
        if (word is null || realName.Length <= word.Length || !TextFold.StartsWithFolded(realName, word))
        {
            return null;
        }
        return new AutocompleteSuggestion(text[..^word.Length] + realName, realName[word.Length..], AutocompleteSource.Name);
    }

    /// <summary>"e", "ex", "ext" for "ext:" — a strict start of the keyword without its colon.</summary>
    private static bool IsKeywordStart(string word, string keyword) =>
        word.Length > 0 && word.Length < keyword.Length && keyword.StartsWith(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>The text after the last unquoted whitespace, and whether it ends inside an open quote.</summary>
    private static (string Word, bool InQuote) LastWord(string text)
    {
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && char.IsWhiteSpace(text[i]))
            {
                start = i + 1;
            }
        }
        var word = text[start..];
        // An open quote that started inside this word (in:"draw) is the word's own value, not a quoted phrase.
        var ownsQuote = quoted && word.IndexOf('"') > 0;
        return (word, quoted && !ownsQuote);
    }
}
