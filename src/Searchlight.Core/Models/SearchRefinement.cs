namespace Searchlight.Core.Models;

public enum SearchSortOrder
{
    Relevance,
    Name,
    NewestFirst,
    LargestFirst
}

public enum ModifiedWithin
{
    Any,
    Today,
    Week,
    Month,
    Year
}

/// <summary>Result ordering and "date modified" filter, applied in SQLite.</summary>
public sealed record SearchRefinement(
    SearchSortOrder Sort = SearchSortOrder.Relevance,
    ModifiedWithin Modified = ModifiedWithin.Any,
    IReadOnlyList<string>? Extensions = null)
{
    /// <summary>Size range in bytes from <c>size:</c> in the query (files only); null = no bound.</summary>
    public long? MinSize { get; init; }
    public long? MaxSize { get; init; }

    public bool HasSizeRange => MinSize is not null || MaxSize is not null;

    public static SearchRefinement Default { get; } = new();

    /// <summary>Only these extensions (".dwg", lowercase), from <c>ext:</c> in the query; null/empty = all.</summary>
    public bool HasExtensions => Extensions is { Count: > 0 };

    public bool IsDefault => Sort == SearchSortOrder.Relevance && Modified == ModifiedWithin.Any && !HasExtensions && !HasSizeRange;

    /// <summary>Lower bound for ModifiedUtc, using local calendar boundaries ("Today" = since local midnight).</summary>
    public DateTime? ModifiedSinceUtc(DateTime nowLocal) => Modified switch
    {
        ModifiedWithin.Today => nowLocal.Date.ToUniversalTime(),
        ModifiedWithin.Week => nowLocal.Date.AddDays(-7).ToUniversalTime(),
        ModifiedWithin.Month => nowLocal.Date.AddMonths(-1).ToUniversalTime(),
        ModifiedWithin.Year => nowLocal.Date.AddYears(-1).ToUniversalTime(),
        _ => null
    };

    /// <summary>ORDER BY for result rows aliased "f" with a Score column. Ids break ties for stable paging.</summary>
    public string OrderBySql => Sort switch
    {
        SearchSortOrder.Name => "f.Name COLLATE NOCASE ASC, f.Id ASC",
        SearchSortOrder.NewestFirst => "f.ModifiedUtc DESC NULLS LAST, f.Id ASC",
        SearchSortOrder.LargestFirst => "f.Size DESC NULLS LAST, f.Name COLLATE NOCASE ASC, f.Id ASC",
        _ => "Score DESC, f.Name ASC, f.Id ASC"
    };
}
