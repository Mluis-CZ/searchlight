using System.Text;
using Searchlight.Core.Localization;
using Searchlight.Core.Models;

namespace Searchlight.Core.Search;

/// <summary>
/// A typed query split into its search text and its filters: <c>ext:dwg</c> / <c>ext:.dwg,pdf</c>
/// (only those extensions), <c>in:Name</c> / <c>in:"Name with spaces"</c> (only that location) and
/// <c>text:</c> (search only inside files: <c>text:invoice 2024</c>), <c>changed:</c> (newest changes
/// first) and <c>dupes:</c> (files with the same name and size in several places), <c>size:</c>
/// (<c>size:&gt;10MB</c>, <c>size:&lt;500KB</c>, <c>size:1MB-20MB</c>) and <c>modified:</c>
/// (<c>today</c>, <c>week</c>, <c>month</c>, <c>year</c>).
/// Keywords are case-insensitive; everything else is the normal search text.
/// </summary>
public sealed record SearchQuery(string Text, IReadOnlyList<string> Extensions, IReadOnlyList<string> Locations)
{
    public const string ExtKeyword = "ext:";
    public const string InKeyword = "in:";
    public const string TextKeyword = "text:";
    public const string ChangedKeyword = "changed:";
    public const string DuplicatesKeyword = "dupes:";
    public const string SizeKeyword = "size:";
    public const string ModifiedKeyword = "modified:";

    public long? MinSize { get; init; }
    public long? MaxSize { get; init; }

    /// <summary><c>modified:</c> typed: overrides the "date modified" dropdown for this search.</summary>
    public ModifiedWithin? Modified { get; init; }

    /// <summary><c>changed:</c> / <c>dupes:</c>: a browse view; the text (optional) narrows it by name.</summary>
    public SearchView View { get; init; }

    /// <summary><c>text:</c> was typed: match the text inside files only, not names.</summary>
    public bool ContentOnly { get; init; }

    public bool HasFilters => Extensions.Count > 0 || Locations.Count > 0 || MinSize is not null || MaxSize is not null || Modified is not null;

    /// <summary>An <c>ext:</c>/<c>in:</c> keyword was typed, even without a value yet ("pump ext:").</summary>
    public bool HasKeywords { get; init; }

    public static SearchQuery Parse(string? raw)
    {
        var text = new List<string>();
        var extensions = new List<string>();
        var locations = new List<string>();
        var hasKeywords = false;
        var contentOnly = false;
        var view = SearchView.Normal;
        long? minSize = null, maxSize = null;
        ModifiedWithin? modified = null;
        foreach (var token in Tokenize(raw ?? string.Empty))
        {
            if (token.StartsWith(SizeKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                if (TryParseSizeRange(Unquote(token[SizeKeyword.Length..]), out var min, out var max))
                {
                    minSize = min;
                    maxSize = max;
                }
            }
            else if (token.StartsWith(ModifiedKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                modified = ParseModified(Unquote(token[ModifiedKeyword.Length..])) ?? modified;
            }
            else if (token.StartsWith(ChangedKeyword, StringComparison.OrdinalIgnoreCase)
                || token.StartsWith(DuplicatesKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                var isChanged = token.StartsWith(ChangedKeyword, StringComparison.OrdinalIgnoreCase);
                view = isChanged ? SearchView.RecentlyChanged : SearchView.Duplicates;
                var value = Unquote(token[(isChanged ? ChangedKeyword : DuplicatesKeyword).Length..]).Trim();
                if (value.Length > 0)
                {
                    text.Add(value);
                }
            }
            else if (token.StartsWith(TextKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                contentOnly = true;
                var value = Unquote(token[TextKeyword.Length..]).Trim();
                if (value.Length > 0)
                {
                    text.Add(value);
                }
            }
            else if (token.StartsWith(ExtKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                foreach (var part in Unquote(token[ExtKeyword.Length..]).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var ext = "." + part.TrimStart('.').ToLowerInvariant();
                    if (ext.Length > 1 && !extensions.Contains(ext))
                    {
                        extensions.Add(ext);
                    }
                }
            }
            else if (token.StartsWith(InKeyword, StringComparison.OrdinalIgnoreCase))
            {
                hasKeywords = true;
                var name = Unquote(token[InKeyword.Length..]).Trim();
                if (name.Length > 0)
                {
                    locations.Add(name);
                }
            }
            else
            {
                text.Add(token);
            }
        }
        return new SearchQuery(string.Join(' ', text), extensions, locations)
        {
            HasKeywords = hasKeywords, ContentOnly = contentOnly, View = view,
            MinSize = minSize, MaxSize = maxSize, Modified = modified
        };
    }

    /// <summary>"&gt;10MB", "&gt;=1gb", "&lt;500KB", "1MB-20MB", "5MB" (= at least 5 MB). Units B/KB/MB/GB, 1024-based.</summary>
    public static bool TryParseSizeRange(string value, out long? min, out long? max)
    {
        min = max = null;
        value = value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        if (value.Length == 0)
        {
            return false;
        }
        var dash = value.IndexOf('-', 1);
        if (dash > 0)
        {
            if (TryParseBytes(value[..dash], out var a) && TryParseBytes(value[(dash + 1)..], out var b))
            {
                (min, max) = a <= b ? (a, b) : (b, a);
                return true;
            }
            return false;
        }
        var op = value.StartsWith(">=", StringComparison.Ordinal) || value.StartsWith("<=", StringComparison.Ordinal) ? value[..2]
            : value[0] is '>' or '<' ? value[..1] : ">";
        var number = value[0] is '>' or '<' ? value[op.Length..] : value;
        if (!TryParseBytes(number, out var bytes))
        {
            return false;
        }
        if (op.StartsWith('>'))
        {
            min = bytes;
        }
        else
        {
            max = bytes;
        }
        return true;
    }

    private static bool TryParseBytes(string value, out long bytes)
    {
        bytes = 0;
        var v = value.Trim().ToUpperInvariant();
        long unit = 1;
        foreach (var (suffix, factor) in new[] { ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10), ("G", 1L << 30), ("M", 1L << 20), ("K", 1L << 10), ("B", 1L) })
        {
            if (v.EndsWith(suffix, StringComparison.Ordinal))
            {
                unit = factor;
                v = v[..^suffix.Length];
                break;
            }
        }
        v = v.Replace(',', '.');
        if (!double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 0)
        {
            return false;
        }
        bytes = (long)Math.Round(n * unit);
        return true;
    }

    public static ModifiedWithin? ParseModified(string value) => value.Trim().ToLowerInvariant() switch
    {
        "today" or "dnes" => ModifiedWithin.Today,
        "week" or "7d" or "tyden" or "týden" => ModifiedWithin.Week,
        "month" or "30d" or "mesic" or "měsíc" => ModifiedWithin.Month,
        "year" or "365d" or "rok" => ModifiedWithin.Year,
        _ => null
    };

    /// <summary>The filter keywords typed in the box, each with a short label for a removable chip.</summary>
    public static IReadOnlyList<FilterToken> FilterTokens(string? raw)
    {
        var chips = new List<FilterToken>();
        foreach (var token in Tokenize(raw ?? string.Empty))
        {
            var lower = token.ToLowerInvariant();
            string? label = null;
            if (lower.StartsWith(ExtKeyword, StringComparison.Ordinal) && token.Length > ExtKeyword.Length)
            {
                label = Loc.F("Type: {0}", Unquote(token[ExtKeyword.Length..]));
            }
            else if (lower.StartsWith(InKeyword, StringComparison.Ordinal) && token.Length > InKeyword.Length)
            {
                label = Loc.F("In: {0}", Unquote(token[InKeyword.Length..]));
            }
            else if (lower.StartsWith(SizeKeyword, StringComparison.Ordinal)
                && TryParseSizeRange(Unquote(token[SizeKeyword.Length..]), out var min, out var max))
            {
                label = (min, max) switch
                {
                    ({ } a, { } b) => Loc.F("Size: {0} – {1}", FormatBytes(a), FormatBytes(b)),
                    ({ } a, null) => Loc.F("Size: over {0}", FormatBytes(a)),
                    (null, { } b) => Loc.F("Size: under {0}", FormatBytes(b)),
                    _ => null
                };
            }
            else if (lower.StartsWith(ModifiedKeyword, StringComparison.Ordinal)
                && ParseModified(Unquote(token[ModifiedKeyword.Length..])) is { } m)
            {
                label = Loc.T(m switch
                {
                    ModifiedWithin.Today => "Modified: today",
                    ModifiedWithin.Week => "Modified: last 7 days",
                    ModifiedWithin.Month => "Modified: last month",
                    _ => "Modified: last year"
                });
            }
            else if (lower.StartsWith(TextKeyword, StringComparison.Ordinal))
            {
                label = Loc.T("Inside files only");
            }
            if (label is not null)
            {
                chips.Add(new FilterToken(token, label));
            }
        }
        return chips;
    }

    /// <summary>The query with one typed token taken out (the chip's ✕); for text: the words stay as normal text.</summary>
    public static string RemoveToken(string? raw, string token)
    {
        var tokens = Tokenize(raw ?? string.Empty);
        var index = tokens.FindIndex(t => string.Equals(t, token, StringComparison.Ordinal));
        if (index < 0)
        {
            return raw ?? string.Empty;
        }
        if (token.StartsWith(TextKeyword, StringComparison.OrdinalIgnoreCase) && token.Length > TextKeyword.Length)
        {
            tokens[index] = token[TextKeyword.Length..];
        }
        else
        {
            tokens.RemoveAt(index);
        }
        return string.Join(' ', tokens);
    }

    /// <summary>
    /// Picker in the filters flyout: put <c>keyword:value</c> in the query, replacing any token with the
    /// same keyword (null / empty value just removes it). A value with spaces is quoted. Words stay.
    /// </summary>
    public static string SetFilter(string? raw, string keyword, string? value)
    {
        var tokens = Tokenize(raw ?? string.Empty)
            .Where(t => !t.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!string.IsNullOrWhiteSpace(value))
        {
            var v = value.Trim();
            tokens.Add(keyword + (v.Contains(' ') ? "\"" + v + "\"" : v));
        }
        return string.Join(' ', tokens);
    }

    /// <summary>The value typed after <paramref name="keyword"/> (unquoted), or null when it isn't there.</summary>
    public static string? FilterValue(string? raw, string keyword)
    {
        var token = Tokenize(raw ?? string.Empty).LastOrDefault(t => t.StartsWith(keyword, StringComparison.OrdinalIgnoreCase));
        return token is null ? null : Unquote(token[keyword.Length..]);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} B"
    };

    /// <summary>
    /// Root ids the <c>in:</c> filters name: null when there is no <c>in:</c>; empty when a name
    /// matches nothing (or is an ambiguous prefix). Exact (folded) name first, else a unique prefix.
    /// </summary>
    public static IReadOnlyList<long>? ResolveLocations(IReadOnlyList<string> names, IReadOnlyList<SearchRoot> roots)
    {
        if (names.Count == 0)
        {
            return null;
        }
        var ids = new List<long>();
        foreach (var name in names)
        {
            var folded = TextFold.Fold(name);
            var exact = roots.Where(r => TextFold.Fold(r.Name) == folded).ToList();
            var matches = exact.Count > 0 ? exact : roots.Where(r => TextFold.StartsWithFolded(r.Name, name)).ToList();
            if (matches.Count != 1)
            {
                return [];
            }
            if (!ids.Contains(matches[0].Id))
            {
                ids.Add(matches[0].Id);
            }
        }
        return ids;
    }

    /// <summary>The first <c>in:</c> name that <see cref="ResolveLocations"/> can't place (for the status line).</summary>
    public static string? FirstUnknownLocation(IReadOnlyList<string> names, IReadOnlyList<SearchRoot> roots) =>
        names.FirstOrDefault(n => ResolveLocations([n], roots) is { Count: 0 });

    /// <summary>Whitespace-separated tokens; a double-quoted part keeps its spaces (<c>in:"Photos"</c>).</summary>
    public static List<string> Tokenize(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in raw)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static string Unquote(string value) => value.Replace("\"", string.Empty, StringComparison.Ordinal);
}

/// <summary>A filter typed in the search box (<c>ext:pdf</c>), shown as a removable chip.</summary>
public sealed record FilterToken(string Token, string Label);
