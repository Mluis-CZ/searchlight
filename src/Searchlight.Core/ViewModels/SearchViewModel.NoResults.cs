using Searchlight.Core.Models;
using Searchlight.Core.Search;

namespace Searchlight.Core.ViewModels;

/// <summary>
/// "No results" actions: each one undoes a filter that narrows the search, and is offered only
/// while that filter is set.
/// </summary>
public sealed partial class SearchViewModel
{
    /// <summary>The query carries ext:/in: filters besides its text.</summary>
    public bool CanRemoveQueryFilters
    {
        get
        {
            var parsed = SearchQuery.Parse(Query ?? string.Empty);
            return parsed.HasKeywords && parsed.Text.Length > 0;
        }
    }

    public bool CanClearDateFilter => SelectedModifiedWithin != ModifiedWithin.Any;

    public bool CanClearFileTypeFilter => SelectedFileTypeFilter != SearchFileTypeFilter.All;

    public bool CanSearchAllLocations => SelectedScope?.RootId is not null;

    /// <summary>Keeps the typed text, drops the ext:/in: filters.</summary>
    public void RemoveQueryFilters()
    {
        if (CanRemoveQueryFilters)
        {
            Query = SearchQuery.Parse(Query).Text;
        }
    }

    public void ClearDateFilter() => SelectedModifiedWithin = ModifiedWithin.Any;

    public void ClearFileTypeFilter() => SetFileTypeFilter(SearchFileTypeFilter.All);

    public void SearchAllLocations()
    {
        if (ScopeOptions.FirstOrDefault(s => s.RootId is null) is { } all)
        {
            SelectedScope = all;
        }
    }
}
